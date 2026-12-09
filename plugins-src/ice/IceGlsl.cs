// The plugin's GLSL, spliced into CX's cx.shader slots. Each text replaces the slot's default whole and defines the same
// functions (docs/spec/plugins/ice.md). Both read the param ice as CX_PLUG_ICE and stand down in a capture (uCapture).
namespace CX.Plugins.Ice;

internal static class IceGlsl
{
    /// <summary>Slot "ice", the owned water stage (glsl/ice_water.glsl): frost at the shore first, then an ice front
    /// creeping out over the water's thickness, stilling the waves; ice has no foam and its edge is crusted, not faded.
    /// Near full freeze the ice turns solid: opaque, cracked, with bubbles in it, its own sheen in place of the water's
    /// reflection, and the lying snow dusted over it with the footprints the field carries. What both stages share --
    /// the crack network, the bubbles, the snow -- is glsl/ice_solid.glsl, spliced in where each includes it.</summary>
    internal static string Water => Glsl.Stage("ice_water.glsl");

    /// <summary>Slot "icepaint", painted water in the lit stage (glsl/ice_paint.glsl): it has no depth to freeze in from
    /// its shore, so sheets grow in patches, frost on each sheet's growing edge, until the whole surface is iced over;
    /// near full freeze it turns solid as the owned water does, as far as an albedo, a normal and the film reach.</summary>
    internal static string Paint => Glsl.Stage("ice_paint.glsl");
}
