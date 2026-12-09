// /icecheck: the freeze integrator against its own rules, written out here.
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
        return failed.Count == 0 ? $"icecheck: passed ({total})" : $"icecheck: FAILED {failed.Count}/{total}: {string.Join("; ", failed)}";
    }
}
