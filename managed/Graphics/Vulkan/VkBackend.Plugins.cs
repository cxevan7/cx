using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CX.Framework;
using CX.Services.Plugins.Host;

namespace CX.Graphics.Rhi;

/// <summary>Fork-owned: the plugin services' bridge over <c>cx_vk</c>. cx.vulkan's extension requests go to Rust before
/// the probe and their grants come back with the device, whose raw handles plugins then get; a cx.upscale upscaler
/// takes the device's <c>Upscale</c> commands through Rust's record call. Kept out of the upstream files so a merge
/// meets four calls (the probe, the device made, the device going, FSR asked for).</summary>
internal sealed unsafe partial class VkBackend
{
    [DllImport(Lib)] private static extern int cxrs_vk_plugin_want(byte device, uint vendor, uint features, byte* names, nuint len);
    [DllImport(Lib)] private static extern int cxrs_vk_plugin_granted(int id, byte* why, nuint cap, nuint* whyLen);
    [DllImport(Lib)] private static extern void cxrs_vk_plugin_forget();
    [DllImport(Lib)] private static extern byte cxrs_vk_dev_raw(IntPtr dev, RawDeviceFfi* @out);
    [DllImport(Lib)] private static extern byte cxrs_vk_fx_upscale_plugin(IntPtr dev, delegate* unmanaged[Cdecl]<void*, CxUpscaleRecordData*, byte*, int, int> f, void* user);

    private const string Lib = "cxrs";   // VkNative.Lib, which is private there

    /// <summary><c>cx_vk::device::plugin::RawDevice</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct RawDeviceFfi
    {
        public ulong Instance, Physical, Device, Queue;
        public uint Family, Vendor, ApiVersion, Features;
        public ulong Gipa, Gdpa;
    }

    /// <summary>The Rust ids of cx.vulkan's requests, by request, once handed over (one process: requests close at init).</summary>
    private sealed class PlugWantState
    {
        public int[]? Ids;
    }

    private static readonly PlugWantState _plugWant = new();

    /// <summary>cx.vulkan's requests to Rust ahead of an instance (the probe's, the device's): handed again only when
    /// more were made since.</summary>
    private static void PlugWant()
    {
        PlugWantState s = _plugWant;
        var reqs = VulkanHost.Requests;
        if (s.Ids != null && s.Ids.Length == reqs.Count) return;
        cxrs_vk_plugin_forget();
        s.Ids = new int[reqs.Count];
        for (int i = 0; i < reqs.Count; i++)
        {
            VulkanHost.Request r = reqs[i];
            byte[] blob = Encoding.UTF8.GetBytes(string.Join('\0', r.Names) + "\0");
            fixed (byte* b = blob)
                s.Ids[i] = cxrs_vk_plugin_want(r.Device ? (byte)1 : (byte)0, r.Vendor, r.Features, b, (nuint)blob.Length);
        }
    }

    /// <summary>The device is whole: each request's grant back to cx.vulkan (and the log), then its handles to plugins and
    /// <c>vulkan.ready</c>. Cold: once per device.</summary>
    private void PlugUp()
    {
        int[] ids = _plugWant.Ids ?? [];
        var reqs = VulkanHost.Requests;
        byte* why = stackalloc byte[WhyCap];
        for (int i = 0; i < ids.Length && i < reqs.Count; i++)
        {
            nuint len = 0;
            int n = ids[i] < 0 ? 0 : cxrs_vk_plugin_granted(ids[i], why, WhyCap, &len);
            string text = ids[i] < 0 ? "refused before the device" : VkNative.Utf8(why, len < WhyCap ? len : WhyCap);
            VulkanHost.Grant(i, Math.Max(n, 0), text);
            VulkanHost.Request r = reqs[i];
            _log.Always($"VkBackend: plugin {r.Plugin}'s {(r.Device ? "device" : "instance")} extensions: {Math.Max(n, 0)} of {r.Names.Length} enabled"
                        + (text.Length > 0 ? $" -- {text}" : ""));
        }
        RawDeviceFfi d;
        if (cxrs_vk_dev_raw(_dev, &d) != 0) { _log.Always("VkBackend: the device's handles were refused -- plugins get no device"); return; }
        VulkanHost.Up(this, new CxVulkanDeviceInfo
        {
            Instance = (void*)d.Instance, PhysicalDevice = (void*)d.Physical, Device = (void*)d.Device, Queue = (void*)d.Queue,
            QueueFamily = d.Family, VendorId = d.Vendor, ApiVersion = d.ApiVersion, Features = d.Features,
            GetInstanceProcAddr = (void*)d.Gipa, GetDeviceProcAddr = (void*)d.Gdpa,
        });
    }

    /// <summary>The device is idle and still whole: <c>vulkan.lost</c>, then the plugin upscaler let go.</summary>
    private void PlugDown()
    {
        VulkanHost.Down(this);
        _plugUp.Active = -1;
        _plugUp.HandedTo = -1;
    }

    /// <summary>Frames a new size must hold before a plugin upscaler is readied for it (FSR's own wait, in frames).</summary>
    private const int PlugSettleFrames = 3;

    /// <summary>The device's plugin upscaler: the one <see cref="PluginUpscaleReady"/> last asked for (-1 when FSR was), the
    /// one Rust records with, the sizes it was readied for and a new size waiting to hold, and its refusal, which holds
    /// for the device's life.</summary>
    private sealed class PlugUpscaleState
    {
        public int Active = -1, Readied = -1, HandedTo = -1;
        public (int, int, int, int) Sizes, Pending;
        public int Held;
        public string? Refused;
    }

    private readonly PlugUpscaleState _plugUp = new();

    /// <summary>The plugin upscaler (or FSR, -1) Rust's <c>Upscale</c> commands go to from now on.</summary>
    private void PlugHandOff(int up)
    {
        PlugUpscaleState s = _plugUp;
        s.Active = up;
        if (s.HandedTo == up) return;
        if (cxrs_vk_fx_upscale_plugin(_dev, up >= 0 ? &PlugRecord : null, (void*)(nint)up) == 0) s.HandedTo = up;
    }

    /// <summary>Is plugin upscaler <paramref name="up"/> ready for frames up to <paramref name="maxW"/> x <paramref name="maxH"/>
    /// upscaled to <paramref name="displayW"/> x <paramref name="displayH"/>? Null when it is; otherwise why not, or
    /// <see cref="Settling"/> while a new size has not held.</summary>
    internal string? PluginUpscaleReady(int up, int maxW, int maxH, int displayW, int displayH)
    {
        if (!OnThread("PluginUpscaleReady")) return LastFault;
        PlugUpscaleState s = _plugUp;
        if (s.Refused != null) return s.Refused;
        PlugHandOff(up);
        var size = (maxW, maxH, displayW, displayH);
        if (s.Readied == up && s.Sizes == size) { s.Held = 0; return null; }
        if (s.Readied == up)
        {
            if (s.Pending != size) { s.Pending = size; s.Held = 0; }
            if (++s.Held < PlugSettleFrames) return Settling;
        }
        if (UpscaleHost.Ready(up, maxW, maxH, displayW, displayH, out string why) != 0)
        {
            s.Refused = why;
            _log.Always($"VkBackend: {UpscaleHost.Label(up)} refused: {why}");
            return why;
        }
        s.Readied = up;
        s.Sizes = size;
        s.Held = 0;
        return null;
    }

    /// <summary>The plugin upscaler refused at a record, for the post stack to stand it down and say why.</summary>
    internal string? PluginUpscaleRefusal => _plugUp.Refused;

    /// <summary>cx.upscale's retire: <paramref name="fn"/>(<paramref name="user"/>) once no submit recorded so far can reach
    /// what it frees. False off the device's thread.</summary>
    internal bool RetireForPlugin(delegate* unmanaged[Cdecl]<void*, void> fn, void* user)
    {
        if (!OnOwnThread) return false;
        PlugRetireState r = _plugRetire;
        int slot = r.Free.Count > 0 ? r.Free.Pop() : r.Calls.Count;
        if (slot == r.Calls.Count) r.Calls.Add(default);
        r.Calls[slot] = ((nint)fn, (nint)user);
        WhenPassed(FreeStamp, r.Run, slot);
        return true;
    }

    /// <summary>cx.upscale's retired calls by slot, and the slots free again.</summary>
    private sealed class PlugRetireState
    {
        public readonly System.Collections.Generic.List<(nint Fn, nint User)> Calls = [];
        public readonly System.Collections.Generic.Stack<int> Free = new();
        public readonly Action<int, bool> Run;
        public PlugRetireState() => Run = (slot, _) =>
        {
            (nint fn, nint user) = Calls[slot];
            Calls[slot] = default;
            Free.Push(slot);
            // a device gone first still runs it: the plugin frees what it made, on a device now idle
            if (fn != 0) ((delegate* unmanaged[Cdecl]<void*, void>)fn)((void*)user);
        };
    }

    private readonly PlugRetireState _plugRetire = new();

    /// <summary>Rust's record call for the upscaler in charge: the plugin records into the frame's command buffer. A
    /// stand-down is noted here (the frame keeps its unscaled colour, the next asks FSR) and answered 0; any other
    /// non-zero is the plugin's fault, which Rust logs with <paramref name="why"/>. Per frame: no allocation unless it refuses.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlugRecord(void* user, CxUpscaleRecordData* r, byte* why, int cap)
    {
        int up = (int)(nint)user;
        if (cap < UpscaleHost.WhyBytes || VulkanHost.Backend is not { } vk) return UpscaleHost.Refuse;
        int e = UpscaleHost.Record(up, r, why);
        if (e != UpscaleHost.Refuse) return e;
        PlugUpscaleState s = vk._plugUp;
        s.Refused = UpscaleHost.Why(why, e);
        vk._log.Always($"VkBackend: {UpscaleHost.Label(up)} refused: {s.Refused}");
        return 0;
    }
}
