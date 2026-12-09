// /icecheck: the freeze integrator against its own rules, the param's lanes and the slots' functions, written out here.
using CX.PluginSdk;

namespace CX.Plugins.Ice;

internal static class IceCheck
{
    private static CxWaterTick T(int flags, float density = 1f, float snow = 0f, float dt = 0.25f)
        => new() { Dt = dt, Flags = CxWaterFlags.Active | flags, Density = density, Snow = snow, MeltSec = 900f };

    internal static string Run()
    {
        var failed = new List<string>();
        int total = 0;
        void Expect(bool ok, string what) { total++; if (!ok) failed.Add(what); }
        static bool Near(float a, float b) => MathF.Abs(a - b) < 1e-6f;

        Expect(Plugin.Step(0.7f, new CxWaterTick { Dt = 0.25f, Flags = CxWaterFlags.Snow, Density = 1f }, 300f) == 0f,
               "no surface weather here is open water");
        Expect(Near(Plugin.Step(0f, T(CxWaterFlags.Snow), 300f), 0.25f / 300f), "full snowfall freezes at 1/freeze per second");
        Expect(Near(Plugin.Step(0f, T(CxWaterFlags.Snow, density: 0.5f), 300f), 0.125f / 300f), "a lighter fall freezes slower");
        Expect(Plugin.Step(0f, T(CxWaterFlags.Snow | CxWaterFlags.Settled), 300f) == 1f, "arriving into settled snow is frozen over");
        Expect(Plugin.Step(0.8f, T(CxWaterFlags.Rain | CxWaterFlags.Settled), 300f) == 0f, "arriving into settled rain is open");
        Expect(Plugin.Step(0.6f, T(0, snow: 0.6f), 300f) == 0.6f, "lying snow holds the ice once the fall stops");
        Expect(Near(Plugin.Step(0.6f, T(0, snow: 0.2f), 300f), 0.6f - 0.25f / 900f), "a dry thaw takes the melt time");
        Expect(Near(Plugin.Step(0.6f, T(CxWaterFlags.Rain, snow: 0.9f), 300f), 0.6f - Plugin.RainThaw * 0.25f / 900f),
               "rain thaws faster, even over lying snow");
        Expect(Plugin.Step(1f, T(CxWaterFlags.Snow), 300f) == 1f && Plugin.Step(0f, T(0), 300f) == 0f, "the freeze stays in 0..1");
        var shown = Plugin.Shown(0.8f, 0.5f, 0.7f, 0.3f, 1f);
        Expect(Near(shown.X, 0.4f) && Near(shown.Y, 0.7f) && Near(shown.Z, 0.3f) && Near(shown.W, 1f),
               "the param carries the freeze under its strength, the lying snow and the two look rows");
        shown = Plugin.Shown(2f, 1f, -1f, 3f, -2f);
        Expect(shown.X == 1f && shown.Y == 0f && shown.Z == 1f && shown.W == 0f, "every param lane stays in 0..1");
        Expect(Plugin.SnowOf(T(0, snow: 0.6f)) == 0.6f
               && Plugin.SnowOf(new CxWaterTick { Dt = 0.25f, Snow = 0.6f }) == 0f, "no surface weather here is no snow on the ice");
        foreach (string f in (ReadOnlySpan<string>)["vec2 CxPlugIceCover(vec3 world, float depth)", "float CxPlugIceShore()",
                     "vec3 CxPlugIceShade(vec3 lit, vec2 cover, vec3 refr, vec3 refl, float fresnel, vec3 shaded, vec3 light)"])
            Expect(IceGlsl.Water.Contains(f, StringComparison.Ordinal), $"the ice slot defines {f}");
        foreach (string f in (ReadOnlySpan<string>)["vec2 CxPlugIcePaintCover(vec3 world)",
                     "void CxPlugIcePaintSurface(vec3 world, vec2 cover, inout vec3 N, inout float film, inout float filmRough)",
                     "vec3 CxPlugIcePaintAlbedo(vec3 albedo, vec3 bed, vec2 cover)"])
            Expect(IceGlsl.Paint.Contains(f, StringComparison.Ordinal), $"the icepaint slot defines {f}");
        Expect(IceGlsl.Water.Contains("#ifdef CX_WX_TRACK", StringComparison.Ordinal),
               "the prints read the footprint field only where the stage carries it");
        return failed.Count == 0 ? $"icecheck: passed ({total})" : $"icecheck: FAILED {failed.Count}/{total}: {string.Join("; ", failed)}";
    }
}
