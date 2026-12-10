// /wakecheck: the wave field's rules on state of its own, the live field untouched. Oracles: cells, heights and counts
// written out by hand, and the symmetry a ring from a centred source must have.
using System.Numerics;

namespace CX.Plugins.Wake;

internal static class Checks
{
    private sealed class CheckState
    {
        public readonly List<string> Failed = [];
        public int Passed;
    }

    private static readonly CheckState _c = new();

    private static void Expect(bool ok, string what)
    {
        if (ok) _c.Passed++;
        else _c.Failed.Add(what);
    }

    internal static string Run()
    {
        _c.Failed.Clear();
        _c.Passed = 0;
        Window();
        Clock();
        Stamping();
        Scroll();
        Ring();
        Walk();
        Held();
        Raster();
        Footfalls();
        Falls();
        Foam();
        return _c.Failed.Count == 0 ? $"wakecheck: passed ({_c.Passed} checks)"
            : $"wakecheck: FAILED {_c.Failed.Count} of {_c.Passed + _c.Failed.Count}: {string.Join("; ", _c.Failed)}";
    }

    /// <summary>A waterfall pounds without lifting the pool: its beat averages to zero over 10 s (both rates finish
    /// whole cycles: 23 and 37), peaks no higher than its forcing, and two falls beat out of step.</summary>
    private static void Falls()
    {
        double sum = 0;
        float peak = 0f, apart = 0f;
        const int N = 6000;
        for (int i = 0; i < N; i++)
        {
            float t = i * (10f / N), f = Sources.FallBeat(1f, t, 0);
            sum += f;
            peak = MathF.Max(peak, MathF.Abs(f));
            apart = MathF.Max(apart, MathF.Abs(f - Sources.FallBeat(1f, t, 1)));
        }
        Expect(Math.Abs(sum / N) < 0.01 * Sources.FallForcing, $"a fall's beat averages to zero (mean {sum / N:F4})");
        Expect(peak <= Sources.FallForcing * 1.0001f && peak > 0.5f * Sources.FallForcing, $"a fall's beat peaks at its forcing ({peak:F3})");
        Expect(apart > 0.5f * Sources.FallForcing, "two falls beat out of step");
        Expect(Sources.FallBeat(0f, 1.3f, 2) == 0f, "a fall of strength 0 is still");
    }

    /// <summary>The window snaps to whole cells: a move inside a cell leaves it, a cell's move scrolls it by one.</summary>
    private static void Window()
    {
        (int x, int y) = Sim.WindowCell(new Vector2(10.1f, -3.2f), 0.25f, 256);
        Expect(x == 40 - 128 && y == -13 - 128, $"the window is the focus cell less half the side ({x}, {y})");
        Expect(Sim.WindowCell(new Vector2(10.2f, -3.05f), 0.25f, 256) == (x, y), "a move inside the cell keeps the window");
        Expect(Sim.WindowCell(new Vector2(10.35f, -3.2f), 0.25f, 256) == (x + 1, y), "a cell's move scrolls it by one");
        Expect(Sim.Cells(Sim.QualityLow) * Sim.Dx(Sim.QualityLow) == Sim.Span && Sim.Cells(Sim.QualityHigh) * Sim.Dx(Sim.QualityHigh) == Sim.Span
               && Sim.Cells(Sim.QualityLow) % Sim.Group == 0, "both qualities span the same window in whole groups");
        Expect(Sim.Courant2(Sim.Dx(Sim.QualityHigh)) < 0.25f && Sim.Courant2(Sim.Dx(Sim.QualityLow)) < Sim.Courant2(Sim.Dx(Sim.QualityHigh)),
               "the step is well inside its stability limit at either cell");
    }

    /// <summary>The substep clock runs whole substeps, carries the rest, and drops a hitch's backlog past the cap.</summary>
    private static void Clock()
    {
        float acc = 0f;
        int n = Sim.Substeps(ref acc, 2.5f * Sim.SubDt);
        Expect(n == 2 && MathF.Abs(acc - 0.5f * Sim.SubDt) < 1e-5f, $"two and a half substeps run two and carry a half ({n}, {acc / Sim.SubDt:F2})");
        acc = 0f;
        n = Sim.Substeps(ref acc, 0.5f);
        Expect(n == Sim.MaxSubsteps && acc <= Sim.SubDt, $"a hitch runs the cap and drops the rest ({n}, {acc / Sim.SubDt:F2})");
        acc = 0f;
        Expect(Sim.Substeps(ref acc, 0.5f * Sim.SubDt) == 0 && Sim.Substeps(ref acc, 0.5f * Sim.SubDt + 1e-6f) == 1, "short frames add up to a substep");
    }

    /// <summary>A source is its forcing at its centre, nothing three radii out, and rides its velocity.</summary>
    private static void Stamping()
    {
        var a = new Vector4(4f, 2f, 0.5f, 0.01f);
        var b = new Vector4(1f, 0f, 0f, 0f);
        Expect(Sim.SourceAt(a, b, new Vector2(4f, 2f), 0f) == 0.01f, "a source is its forcing at its centre");
        Expect(Sim.SourceAt(a, b, new Vector2(5.6f, 2f), 0f) == 0f, "...nothing past three radii");
        Expect(MathF.Abs(Sim.SourceAt(a, b, new Vector2(3.5f, 2f), -0.5f) - 0.01f) < 1e-7f, "...and half a second back it was half a metre behind");
        Span<Vector4> into = stackalloc Vector4[Sim.ArrayLen];
        int count = 0;
        bool all = true;
        for (int i = 0; i < Sim.MaxSources; i++) all &= Sources.Add(into, ref count, new Vector2(i, 0f), 0.3f, 1f, Vector2.UnitX);
        Expect(all && !Sources.Add(into, ref count, Vector2.Zero, 0.3f, 1f, Vector2.Zero) && count == Sim.MaxSources,
               "the array takes its 32 sources and refuses the next");
        Expect(into[2] == new Vector4(1f, 0f, 0.3f, Sim.SubDt) && into[3] == new Vector4(1f, 0f, 0f, 0f), "a source packs (x, y, r, forcing x substep), (vx, vy)");
        Expect(Sources.Push(Sources.MinSpeed * 0.5f, 0.5f) == 0f && Sources.Push(2f, 0.5f) < 0f && Sources.Push(20f, 0.5f) == Sources.Push(Sources.MaxSpeed, 0.5f),
               "a still body pushes nothing, a moving one dips the water, up to the top speed");
    }

    private static Sim.StepArgs Args(int n, float dx = 0.25f, float c2 = -1f, float keep = 1f, float hold = 1f)
        => new() { Cells = n, Dx = dx, Courant2 = c2 < 0f ? Sim.Courant2(dx) : c2, Keep = keep, IceHold = hold, Origin = Vector2.Zero, TOff = 0f };

    /// <summary>A scrolled step reads each new cell from the old one under it: content stays put in the world.</summary>
    private static void Scroll()
    {
        const int N = 32;
        var src = new Vector2[N * N];
        var dst = new Vector2[N * N];
        src[10 * N + 10] = new Vector2(0.01f, 0.01f);
        Sim.StepArgs a = Args(N, c2: 0f);
        a.ShiftX = 1;
        Sim.Step(src, dst, a, [], 0, null);
        Expect(dst[10 * N + 9] == new Vector2(0.01f, 0.01f) && dst[10 * N + 10] == Vector2.Zero, "a window scrolled one cell east finds the bump one cell west");
        a.ShiftX = 0;
        a.ShiftY = -N;
        Sim.Step(src, dst, a, [], 0, null);
        bool empty = true;
        foreach (Vector2 v in dst) empty &= v == Vector2.Zero;
        Expect(empty, "a window scrolled past its side starts from still water");
    }

    private static float Energy(Vector2[] f)
    {
        float e = 0f;
        foreach (Vector2 v in f) e += v.X * v.X;
        return e;
    }

    /// <summary>A footfall at the centre rings out evenly in every direction at about the wave speed, and the rim and the
    /// damping take it away once it stops.</summary>
    private static void Ring()
    {
        const int N = 64, C = 32;
        const float Dx = 0.25f;
        var f = new Vector2[N * N];
        var g = new Vector2[N * N];
        Span<Vector4> src = stackalloc Vector4[2];
        var at = new Vector2((C + 0.5f) * Dx);
        Sim.StepArgs a = Args(N, Dx, keep: Sim.Keep(0f), hold: Sim.Settle());
        int steps = (int)(1f / Sim.SubDt);
        for (int i = 0; i < steps; i++)
        {
            float forcing = Sources.PulseForcing(Sources.StepForcing, i * Sim.SubDt);
            int count = 0;
            Sources.Add(src, ref count, at, 0.3f, forcing, Vector2.Zero);
            Sim.Step(f, g, a, src, count, null);
            (f, g) = (g, f);
        }
        float e = f[C * N + C + 6].X, w = f[C * N + C - 6].X, n = f[(C + 6) * N + C].X, s = f[(C - 6) * N + C].X;
        Expect(MathF.Abs(e - w) < 1e-6f && MathF.Abs(e - n) < 1e-6f && MathF.Abs(e - s) < 1e-6f && e != 0f,
               $"a centred ring is the same east, west, north and south ({e:E2}, {w:E2}, {n:E2}, {s:E2})");
        // the front, not the peak: a 2D ring trails a tail behind it
        float best = 0f;
        for (int k = 0; k < C - 2; k++) best = MathF.Max(best, MathF.Abs(f[C * N + C + k].X));
        int front = 0;
        for (int k = 0; k < C - 2; k++)
            if (MathF.Abs(f[C * N + C + k].X) > best * 0.02f) front = k;
        float metres = front * Dx;
        Expect(metres > 0.6f && metres < 2.4f, $"after a second the ring's front is about a wave speed out ({metres:F2} m)");
        float e1 = Energy(f);
        for (int i = 0; i < 600; i++) { Sim.Step(f, g, a, [], 0, null); (f, g) = (g, f); }
        Expect(e1 > 0f && Energy(f) < e1 * 0.05f, $"ten seconds on, the damping, the settling and the rim have taken it ({Energy(f) / e1:F3} of it left)");
    }

    /// <summary>A body wading across for three seconds, footfalls and push, leaves centimetre ripples: a source moves the
    /// surface, it does not build up speed (v68 drove the field to its clamp and over the whole pool).</summary>
    private static void Walk()
    {
        const int N = 96;
        const float Dx = 0.25f, Speed = 1.8f;
        var f = new Vector2[N * N];
        var g = new Vector2[N * N];
        Span<Vector4> src = stackalloc Vector4[Sim.ArrayLen];
        var s = new Sources.SourceState();
        Sim.StepArgs a = Args(N, Dx, keep: Sim.Keep(0f));
        float walked = 0f, top = 0f;
        for (int i = 0; i < 180; i++)
        {
            float now = i * Sim.SubDt;
            var at = new Vector2(4f + Speed * now, N * Dx * 0.5f);
            walked += Speed * Sim.SubDt;
            if (walked >= Sources.StepLenM) { walked = 0f; Sources.Footfall(s, at, Sources.RefRadius, Speed, now); }
            int count = 0;
            Sources.AddPulses(s, src, ref count, now, 1f);
            Sources.AddBody(src, ref count, at, new Vector2(Speed, 0f), Sources.RefRadius, 1f);
            Sim.Step(f, g, a, src, count, null);
            (f, g) = (g, f);
            foreach (Vector2 v in f) top = MathF.Max(top, MathF.Abs(v.X));
        }
        Expect(top > 0.02f && top < 0.8f * Sim.MaxHeight, $"a walk across heaves the water, short of the clamp ({top * 100f:F1} cm)");
    }

    /// <summary>Off the water a cell stays flat whatever stirs next to it; full ice and a clear flatten everything.</summary>
    private static void Held()
    {
        const int N = 32;
        const float Dx = 0.25f;
        var f = new Vector2[N * N];
        var g = new Vector2[N * N];
        Span<Vector4> src = stackalloc Vector4[2];
        int count = 0;
        Sources.Add(src, ref count, new Vector2(4.1f, 4.1f), 0.5f, 5f, Vector2.Zero);
        Func<Vector2, bool> water = p => p.X >= 4f;
        Sim.StepArgs a = Args(N, Dx);
        for (int i = 0; i < 30; i++) { Sim.Step(f, g, a, src, count, water); (f, g) = (g, f); }
        bool flat = true, stirred = false;
        for (int y = 0; y < N; y++)
        for (int x = 0; x < N; x++)
        {
            if ((x + 0.5f) * Dx < 4f) flat &= f[y * N + x] == Vector2.Zero;
            else stirred |= f[y * N + x].X != 0f;
        }
        Expect(flat && stirred, "the field moves over water and stays flat off it");
        a.IceHold = 0f;
        Sim.Step(f, g, a, src, count, water);
        Expect(Energy(g) == 0f, "frozen water holds the field flat");
        a.IceHold = 1f;
        a.Clear = true;
        Sim.Step(f, g, a, src, count, water);
        Expect(Energy(g) == 0f, "a clear zeroes every cell");
        Expect(Sim.Keep(0.8f) < Sim.Keep(0.7f) && Sim.Keep(0.7f) < Sim.Keep(0f) && Sim.Keep(0f) < 1f, "ice damps the waves harder as it thickens");
        Expect(Sim.Keep(0.5f) == Sim.Keep(0f), "a freeze still at the banks leaves the open water lively");
        Expect(Sim.Settle() < 1f && Sim.Settle() > 0.99f, "the level settles over seconds, not a step");
    }

    /// <summary>A water face marks the texels whose centres it covers; a bridge over it takes them back, and a body on the
    /// bridge does not stand in the water.</summary>
    private static void Raster()
    {
        var m = new Mask.MaskState { Water = new float[Mask.Side * Mask.Side], Top = new float[Mask.Side * Mask.Side] };
        Mask.Clear(m);
        var cell = new Vector4(0f, 0f, 10f, 10f);
        Mask.Raster(m, new(0f, 0f, 0f), new(5f, 0f, 0f), new(5f, 5f, 0f), true, cell);
        Mask.Raster(m, new(0f, 0f, 0f), new(5f, 5f, 0f), new(0f, 5f, 0f), true, cell);
        Expect(Count(m) == 100, $"a 5 m square of water at 0.5 m is 100 texels ({Count(m)})");
        Mask.Raster(m, new(2f, 0f, 1f), new(3f, 0f, 1f), new(3f, 5f, 1f), false, cell);
        Mask.Raster(m, new(2f, 0f, 1f), new(3f, 5f, 1f), new(2f, 5f, 1f), false, cell);
        Expect(Count(m) == 80, $"a 1 m bridge over it takes 20 back ({Count(m)})");
        Expect(Mask.StandsIn(m, 1f, 1f, 0.2f) && !Mask.StandsIn(m, 2.5f, 1f, 1f) && !Mask.StandsIn(m, 1f, 1f, 3f) && !Mask.StandsIn(m, 7f, 1f, 0f),
               "a body wades in the water, not on the bridge, above it or beside it");
        Mask.Raster(m, new(0f, 6f, 0f), new(20f, 6f, 0f), new(20f, 8f, 0f), true, cell);
        Expect(!Mask.WaterAt(m, 12f, 7.9f), "a face keeps to its own walkmesh cell");
        Expect(Mask.IsWater(6) && Mask.IsWater(17) && !Mask.IsWater(4) && !Mask.IsWater(64 + 6), "Water and DeepWater are water, Stone and a row past the table are not");
    }

    private static int Count(Mask.MaskState m)
    {
        int n = 0;
        foreach (float w in m.Water) if (w > 0.5f) n++;
        return n;
    }

    /// <summary>A footfall's ring train pushes down then up and ends; a run's is stronger; a body makes up its footfalls
    /// only while the stride point is quiet.</summary>
    private static void Footfalls()
    {
        float sum = 0f;
        for (int i = 0; i < 18; i++) sum += Sources.PulseForcing(1f, (i + 0.5f) * Sources.PulseSec / 18f);
        Expect(MathF.Abs(sum) < 1e-4f && Sources.PulseForcing(1f, Sources.PulseSec * 0.25f) < 0f && Sources.PulseForcing(1f, Sources.PulseSec) == 0f,
               "a ring train dips, lifts back and ends");
        var s = new Sources.SourceState();
        Sources.Footfall(s, Vector2.Zero, 0.5f, 1f, 0f);
        Sources.Footfall(s, Vector2.Zero, 0.5f, Sources.RunSpeed, 0f);
        Expect(s.Pulses[1].Forcing == s.Pulses[0].Forcing * Sources.RunScale && s.Pulses[1].Radius > s.Pulses[0].Radius, "a run splashes harder and wider");
        Expect(Sources.SizeScale(1f) == 2f && Sources.SizeScale(100f) == 3f && Sources.StirRadius(0.01f) == Sources.MinStir, "size scales the stir, within bounds");
        s.LastStride = 10f;
        Expect(!Sources.MadeUpStep(s, 7, Vector2.Zero, 0.5f, 11f), "a live stride point makes up no footfalls");
        Expect(!Sources.MadeUpStep(s, 7, Vector2.Zero, 0.5f, 20f) && !Sources.MadeUpStep(s, 7, new Vector2(0.5f, 0f), 0.5f, 20f)
               && Sources.MadeUpStep(s, 7, new Vector2(1f, 0f), 0.5f, 20f), "a quiet one: a body makes one up each stride it wades");
    }

    /// <summary>Foam builds under churn, lingers for seconds once it stops and is gone in a few lifetimes.</summary>
    private static void Foam()
    {
        const float walk = 0.26f;   // a body's push at walking pace, m/s of forcing
        float f = 0f;
        int half = (int)(0.5f / Sim.SubDt);
        for (int i = 0; i < half; i++) f = Sim.FoamStep(f, f, walk, 0f);
        Expect(f > 0.2f && f < 1f, $"half a second of wading churn builds foam ({f:F2})");
        float built = f;
        for (int i = 0; i < 2 * half * 3; i++) f = Sim.FoamStep(f, f, 0f, 0f);
        Expect(f > 0.4f * built, $"three seconds on it still shows ({f / built:F2} of it left)");
        for (int i = 0; i < 2 * half * 20; i++) f = Sim.FoamStep(f, f, 0f, 0f);
        Expect(f < 0.05f * built, $"twenty seconds more and it is gone ({f / built:F3} left)");
        Expect(Sim.FoamStep(0f, 0f, 0f, Sim.FoamCrestHi) > 0f && Sim.FoamStep(0f, 0f, 0f, Sim.FoamCrestLo) == 0f,
               "a breaking crest whitens and a low one does not");
        Expect(Sim.FoamStep(0f, 1f, 0f, 0f) > 0f, "foam spreads to a clear neighbour");
    }
}
