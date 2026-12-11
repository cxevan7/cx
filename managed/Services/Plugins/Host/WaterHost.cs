using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CX.Framework;

namespace CX.Services.Plugins.Host;

/// <summary>sdk/services/cx_water.h <c>CxWaterTick</c>: one surface integration's weather, as the water reads it.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CxWaterTick
{
    public float Dt;
    public int Flags;
    public float Density, Snow, MeltSec;
    public int Frame;
}

/// <summary>sdk/services/cx_water.h <c>CxWaterService</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CxWaterTable
{
    public uint Version, Size;
    public delegate* unmanaged[Cdecl]<CxWaterTick*, void> State;
    public delegate* unmanaged[Cdecl]<int, float, void> SetIce;
    public delegate* unmanaged[Cdecl]<float> Ice;
    public delegate* unmanaged[Cdecl]<int, float, float, float, int, void> SetSurface;
    public delegate* unmanaged[Cdecl]<long> SurfaceSerial;
    public delegate* unmanaged[Cdecl]<float*, byte*, int, float*, int> SurfaceCover;
    public delegate* unmanaged[Cdecl]<float*, int, int> SurfaceFalls;
    public delegate* unmanaged[Cdecl]<float, float, float*, int> SurfaceFlow;
}

/// <summary>The <c>cx.water</c> service: the weather the area's standing water answers to, once per surface
/// integration (<see cref="Tick"/>), a point when the area's lying weather is cleared (<see cref="Reset"/>), and the
/// ice amount a plugin settles on, which CX only reports. The look itself is the plugin's, through cx.shader's
/// <c>ice</c> and <c>icepaint</c> slots.</summary>
internal sealed unsafe class WaterHost : IPluginHostService
{
    public string Name => "cx.water";
    public uint Version => 3;

    /// <summary>sdk/services/cx_water.h <c>CX_WATER_*</c> flag bits.</summary>
    internal const int FlagActive = 1, FlagRain = 2, FlagSnow = 4, FlagSettled = 8;

    private sealed class WaterHostState
    {
        public int Tick = -1, Reset = -1;
        public CxWaterTick Last;
        public float Ice;
        public CxWaterTable* Table;
        /// <summary>The moving surface's window as the plugin last asked for it: corner, metres a cell, cells a side.</summary>
        public System.Numerics.Vector4 Surface;
    }

    private static readonly WaterHostState _s = new();

    /// <summary><c>cx.water.tick</c>: after each surface integration, ctx <see cref="CxWaterTick"/>.</summary>
    internal static int Tick => _s.Tick;
    /// <summary><c>cx.water.reset</c>: the area's lying weather was cleared (area change, weather reset), ctx null.</summary>
    internal static int Reset => _s.Reset;
    /// <summary>What a plugin last froze the water to, 0..1; for the weather stats line.</summary>
    internal static float Ice => _s.Ice;
    /// <summary>The finest cell the moving surface may use at each alloy.watergrid level, metres, and the most cells.</summary>
    internal const float LowCellM = 0.5f;
    internal const int MaxSurfaceCells = 256;

    /// <summary>The moving surface's window this frame after the alloy.watergrid ceiling: corner xy, metres a cell, cells
    /// a side (0 = off). A coarsened window keeps its extent.</summary>
    internal static System.Numerics.Vector4 Surface => Clamp(_s.Surface, CX.Alloy.Renderer.WaterGrid.V);

    /// <summary>A plugin's ask under the ceiling: level 0 none, 1 no finer than <see cref="LowCellM"/>, 2 as asked.</summary>
    internal static System.Numerics.Vector4 Clamp(System.Numerics.Vector4 ask, int level)
    {
        if (level <= 0 || ask.W < 1f || !(ask.Z > 0f) || !float.IsFinite(ask.X) || !float.IsFinite(ask.Y)) return default;
        float span = ask.Z * ask.W, cell = level == 1 ? MathF.Max(ask.Z, LowCellM) : ask.Z;
        float cells = MathF.Min(MathF.Floor(span / cell), MaxSurfaceCells);
        if (cells < 1f) return default;
        cell = span / cells;
        // a coarsened corner snaps to its new cells, so each cell still sits on whole texels of the surface map
        return cell == ask.Z ? new System.Numerics.Vector4(ask.X, ask.Y, cell, cells)
                             : new System.Numerics.Vector4(MathF.Floor(ask.X / cell) * cell, MathF.Floor(ask.Y / cell) * cell, cell, cells);
    }

    public void Prepare(HookService hooks, ExtenderLog log)
    {
        _s.Tick = HookPoints.DeclareHost("cx.water.tick");
        _s.Reset = HookPoints.DeclareHost("cx.water.reset");
    }

    public void* Table(string pluginId)
    {
        if (_s.Table != null) return _s.Table;
        var t = (CxWaterTable*)NativeMemory.AllocZeroed((nuint)sizeof(CxWaterTable));
        t->Version = Version;
        t->Size = (uint)sizeof(CxWaterTable);
        t->State = &HState;
        t->SetIce = &HSetIce;
        t->Ice = &HIce;
        t->SetSurface = &HSetSurface;
        t->SurfaceSerial = &HSurfaceSerial;
        t->SurfaceCover = &HSurfaceCover;
        t->SurfaceFalls = &HSurfaceFalls;
        t->SurfaceFlow = &HSurfaceFlow;
        _s.Table = t;
        return t;
    }

    /// <summary>Weather's seam, once per frame's integration: keeps the snapshot and fires the point. No allocation.</summary>
    internal static void Publish(float dt, int flags, float density, float snow, float meltSec, int frame)
    {
        _s.Last = new CxWaterTick { Dt = dt, Flags = flags, Density = density, Snow = snow, MeltSec = meltSec, Frame = frame };
        if (!HookPoints.Hooked(_s.Tick)) return;
        CxWaterTick ctx = _s.Last;
        HookPoints.Before(_s.Tick, &ctx);
        HookPoints.After(_s.Tick, &ctx);
    }

    /// <summary>Weather's seam when it clears the lying surface weather.</summary>
    internal static void Cleared()
    {
        _s.Ice = 0f;
        if (!HookPoints.Hooked(_s.Reset)) return;
        HookPoints.Before(_s.Reset, null);
        HookPoints.After(_s.Reset, null);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HState(CxWaterTick* out_)
    {
        if (out_ != null) *out_ = _s.Last;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HSetIce(int self, float amount) => _s.Ice = float.IsFinite(amount) ? Math.Clamp(amount, 0f, 1f) : 0f;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float HIce() => _s.Ice;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HSetSurface(int self, float x0, float y0, float cell, int cells)
        => _s.Surface = cells <= 0 ? default : new System.Numerics.Vector4(x0, y0, cell, Math.Min(cells, MaxSurfaceCells));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long HSurfaceSerial() => CX.Alloy.WaterSurface.Serial;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HSurfaceFalls(float* xyzw, int cap)
    {
        if (xyzw == null || cap <= 0) return 0;
        var into = (System.Numerics.Vector4*)xyzw;
        int n = Math.Min(cap, CX.Alloy.WaterSurface.FallCount);
        for (int i = 0; i < n; i++) into[i] = CX.Alloy.WaterSurface.FallAt(i);
        return n;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HSurfaceFlow(float x, float y, float* xyzw)
    {
        if (xyzw == null) return 0;
        bool on = CX.Alloy.WaterSurface.FlowAt(x, y, out System.Numerics.Vector4 f);
        *(System.Numerics.Vector4*)xyzw = f;
        return on ? 1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HSurfaceCover(float* z, byte* key, int cap, float* origin)
    {
        if (!CX.Alloy.WaterSurface.Ready) return 0;
        int side = CX.Alloy.WaterSurface.Side;
        if (z == null || key == null || origin == null || cap <= 0) return side;
        origin[0] = CX.Alloy.WaterSurface.OriginX; origin[1] = CX.Alloy.WaterSurface.OriginY; origin[2] = CX.Alloy.WaterSurface.TexelsPerM;
        if (cap < side * side) return side;
        for (int i = 0; i < side * side; i++) z[i] = CX.Alloy.WaterSurface.CoverZ(i, out key[i]);
        return side;
    }

    /// <summary>For the self-check: the snapshot and the amount back to nothing.</summary>
    internal static void ForgetSelfCheck()
    {
        _s.Last = default;
        _s.Ice = 0f;
        _s.Surface = default;
    }
}
