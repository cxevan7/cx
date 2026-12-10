// The wave field's rules: the window over the water, the substep clock, the sources, and a CPU twin of wake_cs.glsl's
// step that /wakecheck runs. The GPU runs the same arithmetic; a change to one is a change to both.
using System.Numerics;

namespace CX.Plugins.Wake;

internal static class Sim
{
    /// <summary>The state images' side, texels; the window spans <see cref="Span"/> metres whatever the quality.</summary>
    internal const int Side = 256;
    internal const float Span = 64f;
    /// <summary>Quality: 0 = 128 cells at 0.5 m, 1 = 256 at 0.25 m.</summary>
    internal const int QualityLow = 0, QualityHigh = 1;
    /// <summary>The compute stage's group side (local_size_x/y in wake_cs.glsl).</summary>
    internal const int Group = 16;

    /// <summary>A fixed substep, the most of them a frame runs, and the longest frame the clock takes in.</summary>
    internal const float SubDt = 1f / 60f;
    internal const int MaxSubsteps = 4;
    internal const float MaxFrameDt = 0.1f;

    /// <summary>Ripple speed, m/s: a footstep's ripples (tens of cm long) run at about this, so a walker at 1.3 m/s
    /// trails a V of arcsin(0.5 / 1.3) = 23 degrees a side, near the Kelvin 19.5, and a runner a narrow one.</summary>
    internal const float WaveSpeed = 0.5f;
    /// <summary>Velocity damping, per second: a ring is gone in several seconds.</summary>
    internal const float Damping = 0.2f;
    /// <summary>The absorbing rim: its width as a share of the cells, and the per-step keep at the outermost cell.</summary>
    internal const int SpongeDiv = 16;
    internal const float SpongeKeep = 0.85f;
    /// <summary>The highest a cell may stand, metres: a clamp against a runaway, never reached by the sources.</summary>
    internal const float MaxHeight = 0.25f;
    /// <summary>Ice over which the field is held flat; below it ice adds this damping per second per unit of calm.</summary>
    internal const float Frozen = 0.98f;
    internal const float IceDamping = 12f;
    /// <summary>The freeze where open water starts to calm: ice grows out from the banks, so the open water stays
    /// lively until the sheet nearly closes.</summary>
    internal const float CalmFrom = 0.6f;
    /// <summary>Seconds over which the field's level settles back to rest: the window is open to the rest of the water,
    /// so water a body heaps up or digs out drains away instead of floating the whole window.</summary>
    internal const float SettleSec = 2.5f;

    /// <summary>Foam the field keeps in its third channel: seconds it takes to fade to a third, the foam a churn of 1 m/s
    /// of forcing makes, how fast churn builds it (per second), the share each substep takes from its neighbours, and the
    /// crest heights (m) where a wave breaks white, as wake_field's CX_WAKE_FOAM_LO/HI.</summary>
    internal const float FoamLifeSec = 5f, FoamPerChurn = 2.3f, FoamBuild = 1.5f, FoamSpread = 0.08f;
    internal const float FoamCrestLo = 0.05f, FoamCrestHi = 0.11f;

    /// <summary>The foam's keep per substep.</summary>
    internal static float FoamKeep() => MathF.Exp(-SubDt / FoamLifeSec);

    /// <summary>The CPU twin of wake_cs.glsl's foam lines: one substep from the cell's foam, its neighbours' mean, the
    /// sources' churn there (|forcing| per second) and its height.</summary>
    internal static float FoamStep(float old, float nbMean, float churn, float h)
    {
        float kept = float.Lerp(old, nbMean, FoamSpread) * FoamKeep();
        float crest = SmoothStep(FoamCrestLo, FoamCrestHi, h);
        float gen = Math.Clamp(Math.Max(churn * FoamPerChurn, crest), 0f, 1f);
        return Math.Clamp(kept + gen * FoamBuild * SubDt, 0f, 1f);
    }

    internal static float SmoothStep(float lo, float hi, float x)
    {
        float t = Math.Clamp((x - lo) / (hi - lo), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>Sources: two vec4 each in uWakeSrc[64] -- (x, y, radius, forcing x substep) and (vx, vy, 0, 0).</summary>
    internal const int MaxSources = 32;
    internal const int ArrayLen = MaxSources * 2;

    internal static int Cells(int quality) => quality == QualityLow ? Side / 2 : Side;

    internal static float Dx(int quality) => Span / Cells(quality);

    /// <summary>(c dt / dx)^2: the step's Laplacian weight.</summary>
    internal static float Courant2(float dx) => WaveSpeed * SubDt / dx * (WaveSpeed * SubDt / dx);

    /// <summary>How much <paramref name="ice"/> stills the open water, 0..1: nothing until <see cref="CalmFrom"/>, all of
    /// it at <see cref="Frozen"/>.</summary>
    internal static float Calm(float ice)
    {
        float t = Math.Clamp((ice - CalmFrom) / (Frozen - CalmFrom), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>The per-substep velocity keep under <paramref name="ice"/>.</summary>
    internal static float Keep(float ice) => MathF.Exp(-(Damping + IceDamping * Calm(ice)) * SubDt);

    /// <summary>The per-substep share of its height a cell keeps as the level settles (wake_cs's hold).</summary>
    internal static float Settle() => MathF.Exp(-SubDt / SettleSec);

    /// <summary>The window's lower-left cell, in whole cells of <paramref name="dx"/>: the focus's cell less half the
    /// window, so the field scrolls a whole cell at a time and never swims.</summary>
    internal static (int X, int Y) WindowCell(Vector2 focus, float dx, int cells)
        => ((int)MathF.Floor(focus.X / dx) - cells / 2, (int)MathF.Floor(focus.Y / dx) - cells / 2);

    /// <summary>The substep clock: takes in a frame of <paramref name="frame"/> seconds and says how many substeps run.
    /// A backlog past the cap is dropped, not carried: a hitch slows the water, it does not speed it up after.</summary>
    internal static int Substeps(ref float acc, float frame)
    {
        acc += Math.Clamp(frame, 0f, MaxFrameDt);
        int n = Math.Min((int)(acc / SubDt), MaxSubsteps);
        acc -= n * SubDt;
        if (acc > SubDt) acc = SubDt;
        return n;
    }

    /// <summary>One source's forcing at <paramref name="world"/> at <paramref name="tOff"/> seconds from the frame's
    /// sample: a Gaussian of its radius, carried along its velocity.</summary>
    internal static float SourceAt(Vector4 a, Vector4 b, Vector2 world, float tOff)
    {
        Vector2 p = new Vector2(a.X, a.Y) + new Vector2(b.X, b.Y) * tOff;
        float d2 = Vector2.DistanceSquared(world, p), r2 = a.Z * a.Z;
        return d2 > 9f * r2 ? 0f : a.W * MathF.Exp(-d2 / r2);
    }

    /// <summary>The step's knobs, as wake_cs.glsl's uniforms carry them.</summary>
    internal struct StepArgs
    {
        public int Cells, ShiftX, ShiftY;
        public float Dx, Courant2, Keep, IceHold, TOff;
        public Vector2 Origin;
        public bool Clear;
    }

    /// <summary>The CPU twin of wake_cs.glsl's main(): src and dst hold (h, h_prev) per cell, row-major,
    /// <paramref name="a"/>.Cells a side. <paramref name="water"/> answers whether a world point is water (null = all).</summary>
    internal static void Step(ReadOnlySpan<Vector2> src, Span<Vector2> dst, in StepArgs a, ReadOnlySpan<Vector4> sources,
                              int count, Func<Vector2, bool>? water)
    {
        int n = a.Cells;
        int sponge = Math.Max(n / SpongeDiv, 1);
        for (int y = 0; y < n; y++)
        for (int x = 0; x < n; x++)
        {
            int at = y * n + x;
            if (a.Clear) { dst[at] = Vector2.Zero; continue; }
            Vector2 world = a.Origin + (new Vector2(x, y) + new Vector2(0.5f)) * a.Dx;
            if (water != null && !water(world)) { dst[at] = Vector2.Zero; continue; }
            int ox = x + a.ShiftX, oy = y + a.ShiftY;
            Vector2 c = Old(src, n, ox, oy);
            float e = Old(src, n, ox + 1, oy).X, w = Old(src, n, ox - 1, oy).X;
            float nn = Old(src, n, ox, oy + 1).X, s = Old(src, n, ox, oy - 1).X;
            float ne = Old(src, n, ox + 1, oy + 1).X, nw = Old(src, n, ox - 1, oy + 1).X;
            float se = Old(src, n, ox + 1, oy - 1).X, sw = Old(src, n, ox - 1, oy - 1).X;
            float lap = (4f * (e + w + nn + s) + (ne + nw + se + sw) - 20f * c.X) / 6f;
            int edge = Math.Min(Math.Min(x, y), Math.Min(n - 1 - x, n - 1 - y));
            float keep = a.Keep * float.Lerp(SpongeKeep, 1f, Math.Clamp(edge / (float)sponge, 0f, 1f));
            float h = c.X + (c.X - c.Y) * keep + a.Courant2 * lap, push = 0f;
            for (int i = 0; i < count; i++) push += SourceAt(sources[2 * i], sources[2 * i + 1], world, a.TOff);
            // a source moves the surface this step; h_prev moves with it so it never builds into velocity
            h = Math.Clamp((h + push) * a.IceHold, -MaxHeight, MaxHeight);
            float prev = Math.Clamp((c.X + push) * a.IceHold, -MaxHeight, MaxHeight);
            dst[at] = new Vector2(h, prev);
        }
    }

    private static Vector2 Old(ReadOnlySpan<Vector2> src, int n, int x, int y)
        => (uint)x < (uint)n && (uint)y < (uint)n ? src[y * n + x] : Vector2.Zero;
}
