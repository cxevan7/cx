using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CX.Framework;

namespace CX.Services.Plugins.Host;

/// <summary>cx.water as a plugin meets it: the table through its own function pointers, the tick point carrying the
/// integration's weather, the reset point, and the ice amount. Oracle: sdk/services/cx_water.h, written out here.</summary>
internal static unsafe class WaterHostSelfCheck
{
    private sealed class SeenState
    {
        public CxWaterTick Tick;
        public int Ticks, Resets;
    }

    private static readonly SeenState _seen = new();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnTick(void* user, void* ctx)
    {
        _seen.Tick = *(CxWaterTick*)ctx;
        _seen.Ticks++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnReset(void* user, void* ctx)
    {
        _seen.Resets++;
        return 0;
    }

    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static bool SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "WaterHost.SelfCheck");
        var svc = new WaterHost();
        svc.Prepare(null!, log);
        try
        {
            var t = (CxWaterTable*)svc.Table("selfcheck");
            check.Expect(t->Version == 3 && t->Size == (uint)sizeof(CxWaterTable), "cx.water says its version and size");
            check.Expect(WaterHost.Tick >= 0 && WaterHost.Reset >= 0 && WaterHost.Tick != WaterHost.Reset, "cx.water declares its two points");
            check.Expect(HookPoints.On(WaterHost.Tick, HookPoints.PhaseAfter, &OnTick, null, HookPoints.OwnerHost) == 0
                         && HookPoints.On(WaterHost.Reset, HookPoints.PhaseAfter, &OnReset, null, HookPoints.OwnerHost) == 0, "a plugin hooks them");
            WaterHost.Publish(0.1f, WaterHost.FlagActive | WaterHost.FlagSnow, 0.5f, 0.75f, 900f, 7);
            check.Expect(_seen.Ticks == 1 && _seen.Tick.Flags == (WaterHost.FlagActive | WaterHost.FlagSnow) && _seen.Tick.Density == 0.5f
                         && _seen.Tick.Snow == 0.75f && _seen.Tick.MeltSec == 900f && _seen.Tick.Frame == 7 && _seen.Tick.Dt == 0.1f,
                         "the tick point hands over the integration's weather");
            CxWaterTick polled = default;
            t->State(&polled);
            check.Expect(polled.Frame == 7 && polled.Snow == 0.75f, "state() returns the last tick");
            t->SetIce(0, 0.4f);
            check.Expect(t->Ice() == 0.4f && WaterHost.Ice == 0.4f, "set_ice is what CX reports");
            t->SetIce(0, 3f);
            check.Expect(WaterHost.Ice == 1f, "set_ice clamps to 0..1");
            t->SetIce(0, float.NaN);
            check.Expect(WaterHost.Ice == 0f, "a non-finite amount reads as open water");
            // the moving surface: 64 m at 25 cm asked; the setting caps it (oracle: the ceiling's three rows)
            var ask = new System.Numerics.Vector4(10f, 20f, 0.25f, 256f);
            check.Expect(WaterHost.Clamp(ask, 0) == default, "watergrid off turns the surface off");
            check.Expect(WaterHost.Clamp(ask, 1) == new System.Numerics.Vector4(10f, 20f, 0.5f, 128f), "low detail keeps the 64 m at 50 cm");
            check.Expect(WaterHost.Clamp(ask, 2) == ask, "full detail is the ask");
            check.Expect(WaterHost.Clamp(ask with { X = 10.25f, Y = 20.75f }, 1) == new System.Numerics.Vector4(10f, 20.5f, 0.5f, 128f),
                "a coarsened corner snaps to its 50 cm cells");
            check.Expect(WaterHost.Clamp(ask with { W = 0f }, 2) == default && WaterHost.Clamp(ask with { Z = float.NaN }, 2) == default,
                         "no cells or a bad cell is off");
            t->SetSurface(0, 1f, 2f, 0.5f, 999);
            check.Expect(t->SurfaceSerial != null && t->SurfaceCover != null && t->SurfaceFalls != null, "v2 serves the surface map and its falls");
            var flow = new System.Numerics.Vector4(7f);
            check.Expect(t->SurfaceFlow != null && t->SurfaceFlow(1e6f, 1e6f, (float*)&flow) == 0 && flow == default,
                         "v3's flow is zero and says so off the map");
            t->SetIce(0, 0.6f);
            WaterHost.Cleared();
            check.Expect(_seen.Resets == 1 && WaterHost.Ice == 0f, "a cleared surface fires reset and thaws the reported amount");
        }
        finally
        {
            _ = HookPoints.ResetForSelfCheck();
            WaterHost.ForgetSelfCheck();
        }
        log.Info(check.Ok ? "WaterHost.SelfCheck: passed" : "WaterHost.SelfCheck: FAILED");
        return check.Ok;
    }
}
