//! What plugins ask of the device (the managed `cx.vulkan` service): instance and device extensions, a device
//! request limited to one GPU vendor and needing features, granted when the instance and the device are made.
//! Requests are taken before the probe; each is decided once, at the open that consumes it, and its grant read back
//! by id. A request whose vendor is not the device's, whose feature the device lacks, or none of whose names is
//! offered is dropped whole; otherwise the offered names are enabled and the rest named in its reason.

use alloc::ffi::CString;
use alloc::string::String;
use alloc::vec::Vec;
use core::fmt::Write;

use ash::vk;
use cx_host::platform::sync::SpinMutex;

use crate::device::probe::ext_listed;

/// `CX_VK_FEATURE_BUFFER_DEVICE_ADDRESS`: the device opens with `bufferDeviceAddress`.
pub const FEATURE_BUFFER_DEVICE_ADDRESS: u32 = 0x1;
/// Every feature bit a request may carry.
pub const KNOWN_FEATURES: u32 = FEATURE_BUFFER_DEVICE_ADDRESS;
/// The device's handles as `cx.vulkan` hands them to plugins (`CxVulkanDevice`, less its header).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct RawDevice {
    pub instance: u64,
    pub physical: u64,
    pub device: u64,
    pub queue: u64,
    pub family: u32,
    pub vendor: u32,
    pub api_version: u32,
    pub features: u32,
    /// `PFN_vkGetInstanceProcAddr` and `PFN_vkGetDeviceProcAddr`.
    pub gipa: u64,
    pub gdpa: u64,
}

/// Requests held at most, and names in one.
pub const MAX_REQUESTS: usize = 16;
pub const MAX_NAMES: usize = 32;

/// One request and, once an open decided it, its grant: names enabled (0 = dropped) and why some were not.
struct Want {
    device: bool,
    vendor: u32,
    features: u32,
    names: Vec<CString>,
    grant: Option<(i32, String)>,
}

/// The process's plugin requests, and whether the last device made opened with `bufferDeviceAddress` for one.
struct PluginState {
    wants: Vec<Want>,
    device_address: bool,
}

static PLUGIN: SpinMutex<PluginState> = SpinMutex::new(PluginState { wants: Vec::new(), device_address: false });

/// Notes whether the device being made opens with `bufferDeviceAddress`.
pub(crate) fn set_device_address(on: bool) {
    PLUGIN.lock().device_address = on;
}

/// The `CX_VK_FEATURE_*` the last device made was opened with.
pub fn device_features() -> u32 {
    if PLUGIN.lock().device_address { FEATURE_BUFFER_DEVICE_ADDRESS } else { 0 }
}

/// Takes a request: `names` NUL-separated in `blob`. Its id, or -1 when full, empty or carrying an unknown feature.
pub fn want(device: bool, vendor: u32, features: u32, blob: &[u8]) -> i32 {
    if features & !KNOWN_FEATURES != 0 || (!device && (vendor != 0 || features != 0)) {
        return -1;
    }
    let names: Vec<CString> = blob.split(|&c| c == 0).filter(|n| !n.is_empty()).filter_map(|n| CString::new(n).ok()).collect();
    if names.is_empty() || names.len() > MAX_NAMES {
        return -1;
    }
    let mut st = PLUGIN.lock();
    let w = &mut st.wants;
    if w.len() >= MAX_REQUESTS {
        return -1;
    }
    w.push(Want { device, vendor, features, names, grant: None });
    (w.len() - 1) as i32
}

/// A request's grant: names enabled (0 dropped), -1 for an unknown or undecided request; `why` takes the reason.
pub fn granted(id: i32, why: &mut String) -> i32 {
    let st = PLUGIN.lock();
    let w = &st.wants;
    match usize::try_from(id).ok().and_then(|i| w.get(i)).and_then(|x| x.grant.as_ref()) {
        Some((n, text)) => {
            why.push_str(text);
            *n
        }
        None => -1,
    }
}

/// Forgets every request (the managed self-check's reset).
pub fn forget() {
    PLUGIN.lock().wants.clear();
}

/// The offered names of every instance request, deciding each; names already in `taken` are not repeated.
pub(crate) fn instance_names(offered: &[vk::ExtensionProperties], taken: &[&[u8]]) -> Vec<CString> {
    let mut out: Vec<CString> = Vec::new();
    let mut st = PLUGIN.lock();
    for x in st.wants.iter_mut().filter(|x| !x.device) {
        let (n, why) = take_offered(&x.names, offered, taken, &mut out);
        x.grant = Some((n, why));
    }
    out
}

/// What the device requests add on `vendor`'s device, deciding each: the offered names (not repeating `taken`) and
/// whether `bufferDeviceAddress` is to be enabled. `has_bda` is the device's own feature bit.
pub(crate) fn device_plan(vendor: u32, offered: &[vk::ExtensionProperties], taken: &[&[u8]], has_bda: bool) -> (Vec<CString>, bool) {
    let mut out: Vec<CString> = Vec::new();
    let mut bda = false;
    let mut st = PLUGIN.lock();
    for x in st.wants.iter_mut().filter(|x| x.device) {
        let mut why = String::new();
        if x.vendor != 0 && x.vendor != vendor {
            let _ = write!(why, "the GPU is vendor {vendor:#06x}, not {:#06x}", x.vendor);
            x.grant = Some((0, why));
            continue;
        }
        if x.features & FEATURE_BUFFER_DEVICE_ADDRESS != 0 && !has_bda {
            x.grant = Some((0, String::from("the device lacks bufferDeviceAddress")));
            continue;
        }
        let any = x.names.iter().any(|n| ext_listed(offered, n.to_bytes()));
        if !any {
            x.grant = Some((0, String::from("the device offers none of its extensions")));
            continue;
        }
        let (n, why) = take_offered(&x.names, offered, taken, &mut out);
        bda |= x.features & FEATURE_BUFFER_DEVICE_ADDRESS != 0;
        x.grant = Some((n, why));
    }
    (out, bda)
}

/// The offered of `names` into `out` (once each, skipping `taken`): how many were, and the rest named.
fn take_offered(names: &[CString], offered: &[vk::ExtensionProperties], taken: &[&[u8]], out: &mut Vec<CString>) -> (i32, String) {
    let mut n = 0i32;
    let mut why = String::new();
    for name in names {
        let b = name.to_bytes();
        if !ext_listed(offered, b) {
            let _ = write!(why, "{}{} not offered", if why.is_empty() { "" } else { ", " }, name.to_str().unwrap_or("?"));
            continue;
        }
        n += 1;
        if !taken.contains(&b) && !out.iter().any(|o| o.to_bytes() == b) {
            out.push(name.clone());
        }
    }
    (n, why)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn props(names: &[&str]) -> Vec<vk::ExtensionProperties> {
        names
            .iter()
            .map(|n| {
                let mut p = vk::ExtensionProperties::default();
                for (i, c) in n.bytes().enumerate() {
                    p.extension_name[i] = c as core::ffi::c_char;
                }
                p
            })
            .collect()
    }

    #[test]
    fn a_device_request_is_granted_per_vendor_and_feature() {
        forget();
        let nv = want(true, 0x10de, FEATURE_BUFFER_DEVICE_ADDRESS, b"VK_A\0VK_B\0");
        let any = want(true, 0, 0, b"VK_C\0");
        let bad = want(true, 0, 0x80, b"VK_D\0");
        assert_eq!((nv, any, bad), (0, 1, -1));
        let (names, bda) = device_plan(0x10de, &props(&["VK_A", "VK_C"]), &[], true);
        assert_eq!(names.iter().map(|n| n.to_bytes().to_vec()).collect::<Vec<_>>(), [b"VK_A".to_vec(), b"VK_C".to_vec()]);
        assert!(bda);
        let mut why = String::new();
        assert_eq!(granted(nv, &mut why), 1);
        assert!(why.contains("VK_B"));
        let (names, bda) = device_plan(0x1002, &props(&["VK_A", "VK_C"]), &[], true);
        assert_eq!((names.len(), bda), (1, false));
        assert_eq!(granted(nv, &mut String::new()), 0);
        forget();
    }
}
