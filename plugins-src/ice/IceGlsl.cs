// The plugin's GLSL, spliced into CX's cx.shader slots. Each text replaces the slot's default whole and defines the same
// functions (docs/spec/plugins/ice.md). Both read the freeze as CX_PLUG_ICE.x and stand down in a capture (uCapture).
namespace CX.Plugins.Ice;

internal static class IceGlsl
{
    /// <summary>Slot "ice", the owned water stage: frost at the shore first, then an ice front creeping out over the
    /// water's thickness, stilling the waves; ice has no foam and its edge is crusted, not faded.</summary>
    internal const string Water = """
        #include "cx_plug_params.glsl"
        // the ice front's reach into the water at full freeze (metres of thickness), the shore's frost crust, the colours
        const float CX_ICE_REACH = 4.0, CX_FROST_RIM = 0.3;
        const vec3 CX_ICE = vec3(0.72, 0.8, 0.86), CX_FROST = vec3(0.9, 0.93, 0.96);

        float CxIceAmount() { return uCapture != 0 ? 0.0 : CX_PLUG_ICE.x; }

        vec2 CxPlugIceCover(vec3 world, float depth)
        {
            float a = CxIceAmount();
            if (a <= 0.0) return vec2(0.0);
            float reach = a * CX_ICE_REACH + (texture(uNoise, world.xy * 0.35).r - 0.5) * 0.6;
            float ice = a >= 0.98 ? 1.0 : 1.0 - smoothstep(reach - 0.25, reach, depth);
            float frost = (1.0 - smoothstep(0.0, CX_FROST_RIM, depth)) * min(a * 3.0, 1.0) + ice * (1.0 - ice) * 3.0;
            frost = clamp(frost * smoothstep(0.3, 0.7, texture(uNoise, world.xy * 2.1).r + 0.3), 0.0, 1.0);
            return vec2(ice, frost);
        }

        float CxPlugIceShore() { return 1.0 - min(CxIceAmount() * 3.0, 1.0); }

        // pale, faintly clouded ice with the bed half seen through it and a dull sheen; frost is matte white over that
        vec3 CxPlugIceShade(vec3 lit, vec2 cover, vec3 refr, vec3 refl, float fresnel, vec3 shaded, vec3 light)
        {
            vec3 iceCol = mix(refr * 0.6, CX_ICE * light, 0.65) + refl * (fresnel * 0.3) + shaded * 0.2;
            lit = mix(lit, CxLitFloor(iceCol), cover.x);
            return mix(lit, CX_FROST * light, cover.y * 0.85);
        }

        """;

    /// <summary>Slot "icepaint", painted water in the lit stage: it has no depth to freeze in from its shore, so sheets
    /// grow in patches, frost on each sheet's growing edge, until the whole surface is iced over.</summary>
    internal const string Paint = """
        #include "cx_plug_params.glsl"
        const vec3 CX_ICE = vec3(0.72, 0.8, 0.86), CX_FROST = vec3(0.9, 0.93, 0.96);

        vec2 CxPlugIcePaintCover(vec3 world)
        {
            float a = uCapture != 0 ? 0.0 : CX_PLUG_ICE.x;
            if (a <= 0.0) return vec2(0.0);
            float n = CxWxNoise(world.xy * 2.0, 0.0).z;
            float ice = a >= 0.98 ? 1.0 : smoothstep(n - 0.12, n + 0.12, a * 1.25 - 0.1);
            return vec2(ice, ice * (1.0 - ice) * 4.0);
        }

        vec3 CxPlugIcePaintAlbedo(vec3 albedo, vec3 bed, vec2 cover)
        {
            albedo = mix(albedo, mix(bed * 0.5 + 0.12, CX_ICE, 0.55), cover.x);
            return mix(albedo, CX_FROST, cover.y * 0.8);
        }

        """;
}
