using System;
using System.Diagnostics;
using System.Numerics;
using CX.Engine;
using CX.Framework;
using CX.Graphics;

namespace CX.Alloy;

/// <summary>Fork-owned: the furrow a body ploughs between its footfalls while wading deep snow, stamped into the same
/// track texture as the prints. Kept out of <c>Weather.Tracks.cs</c> so upstream merges meet two calls.</summary>
internal static unsafe partial class Weather
{
    /// <summary>Where each creature's body stood at its last footfall, beside <see cref="FootSideState"/>'s buckets.</summary>
    private sealed class WadeState
    {
        public readonly Vector2[] Last = new Vector2[SideBuckets];
        public readonly bool[] HasLast = new bool[SideBuckets];
    }
    private static readonly WadeState _wade = new();

    /// <summary>Widens <c>uTrackBounds</c> over a stamp from <paramref name="a"/> to <paramref name="b"/> padded by
    /// <paramref name="pad"/>: prints and furrows both land here, so neither is culled by the other's box.</summary>
    private static void GrowTrackBounds(Vector2 a, Vector2 b, float pad, float now)
    {
        _side.MinX = MathF.Min(_side.MinX, MathF.Min(a.X, b.X) - pad);
        _side.MinY = MathF.Min(_side.MinY, MathF.Min(a.Y, b.Y) - pad);
        _side.MaxX = MathF.Max(_side.MaxX, MathF.Max(a.X, b.X) + pad);
        _side.MaxY = MathF.Max(_side.MaxY, MathF.Max(a.Y, b.Y) + pad);
        _side.LastPrint = now;
    }

    /// <summary>Snow deeper than this is waded, not walked: a body ploughs a furrow between its footfalls.</summary>
    private const float WadeMinM = 0.04f;
    /// <summary>Two footfalls further apart than this in space or time are not one stride: no furrow joins them.</summary>
    private const float WadeGapM = 3f, WadeGapSec = 1.5f;
    /// <summary>A furrow's half-width as a multiple of the stamp's widest lobe, and its depth at the deepest wading:
    /// a share of the layer, under the print's own full carve so the prints still read inside it.</summary>
    private const float WadeWidth = 3.5f, WadeDepthMax = 0.8f;
    /// <summary>The layer depth at which the furrow reaches its full depth.</summary>
    private const float WadeFullM = 0.15f;

    /// <summary>A furrow from the creature's last footfall to this one, while the snow is deep enough to wade and the
    /// path is in range of the follow target.</summary>
    private static void Wade(Vector2 from, Vector2 to, float now, float halfWidth)
    {
        float layer = SnowLayer.Depth;
        Vector2 focus = FrameInputs.HasFocus ? new Vector2(FrameInputs.Focus.X, FrameInputs.Focus.Y) : to;
        if (_track == null || !Tracks.V || layer < WadeMinM || Vector2.Distance(to, focus) >= TrackRangeM) return;
        float depth = WadeDepthMax * Math.Clamp((layer - WadeMinM) / (WadeFullM - WadeMinM), 0.3f, 1f);
        Furrow(_track, from, to, halfWidth, depth, now, 1f / TrackFill.V, focus,
               ref _trackLo, ref _trackHi);
        GrowTrackBounds(from, to, halfWidth + 0.10f, now);
    }

    /// <summary>Where a creature last came down and when, read before <see cref="Footfall"/> moves the clock on.</summary>
    private readonly record struct Stride(bool Had, Vector2 Prev, float PrevAt);

    private static Stride LastStride(uint id)
    {
        int bit = (int)(id % SideBuckets);
        FootSideState fs = _side;
        return new Stride(fs.Id[bit] == id && _wade.HasLast[bit], _wade.Last[bit], fs.At[bit]);
    }

    /// <summary>Ploughs the furrow from <paramref name="st"/>'s footfall to this one when they make one stride, then
    /// files <paramref name="body"/> as the creature's last: both print paths end every footfall here.</summary>
    private static void EndStride(in Stride st, uint id, Vector2 body, float now, bool open, float halfWidth)
    {
        if (open && st.Had && now - st.PrevAt < WadeGapSec && Vector2.Distance(st.Prev, body) < WadeGapM)
            Wade(st.Prev, body, now, halfWidth);
        int bit = (int)(id % SideBuckets);
        _wade.Last[bit] = body;
        _wade.HasLast[bit] = true;
    }

    /// <summary>A furrow from <paramref name="a"/> to <paramref name="b"/>: a channel <paramref name="halfWidth"/> either side
    /// of the path, <paramref name="depth"/> deep at its middle and rounded to nothing at its banks -- what a body wading
    /// through deep snow ploughs between its footfalls. Texels take it under the same rules a print's do.</summary>
    internal static void Furrow(TrackTexel[] t, Vector2 a, Vector2 b, float halfWidth, float depth, float now, float rate, Vector2 focus,
                                ref int lo, ref int hi)
    {
        const float tpm = TrackSize / TrackPeriodM;
        Vector2 ab = b - a;
        float len2 = MathF.Max(ab.LengthSquared(), 1e-8f);
        int x0 = (int)MathF.Floor((MathF.Min(a.X, b.X) - halfWidth) * tpm), x1 = (int)MathF.Ceiling((MathF.Max(a.X, b.X) + halfWidth) * tpm);
        int y0 = (int)MathF.Floor((MathF.Min(a.Y, b.Y) - halfWidth) * tpm), y1 = (int)MathF.Ceiling((MathF.Max(a.Y, b.Y) + halfWidth) * tpm);
        for (int gy = y0; gy <= y1; gy++)
        for (int gx = x0; gx <= x1; gx++)
        {
            Vector2 p = new((gx + 0.5f) / tpm, (gy + 0.5f) / tpm);
            float s = Math.Clamp(Vector2.Dot(p - a, ab) / len2, 0f, 1f);
            // world-anchored noise, so strides join: the width wanders, the walls are ragged, the floor is lumpy
            float wide = halfWidth * (1f - FurrowWander * Lumps(p * FurrowWanderPerM));
            float across = (Vector2.Distance(p, a + ab * s) + FurrowRagM * (Lumps(p * FurrowRagPerM) - 0.5f)) / wide;
            float wall = Math.Clamp((1f - across) / FurrowWall, 0f, 1f);
            float floor = 1f - FurrowLumps * Lumps(p * FurrowLumpPerM + new Vector2(17.3f, 5.1f));
            Press(t, gx, gy, depth * floor * wall * wall * (3f - 2f * wall), now, rate, focus, ref lo, ref hi);
        }
    }

    /// <summary>A furrow's width lost to its wander (share), and the wander's scale (per metre).</summary>
    private const float FurrowWander = 0.3f, FurrowWanderPerM = 1.3f;
    /// <summary>Metres a furrow's wall juts in or out, and the jut's scale: clumps of kicked snow.</summary>
    private const float FurrowRagM = 0.07f, FurrowRagPerM = 9f;
    /// <summary>The floor's unevenness as a share of the depth, and its scale.</summary>
    private const float FurrowLumps = 0.35f, FurrowLumpPerM = 4f;
    /// <summary>The share of the half-width the wall slopes over: the rest is trampled floor.</summary>
    private const float FurrowWall = 0.45f;

    /// <summary>Smooth value noise at <paramref name="p"/>, 0..1, on the integer lattice.</summary>
    internal static float Lumps(Vector2 p)
    {
        int x = (int)MathF.Floor(p.X), y = (int)MathF.Floor(p.Y);
        float fx = p.X - x, fy = p.Y - y;
        fx = fx * fx * (3f - 2f * fx); fy = fy * fy * (3f - 2f * fy);
        float a = Corner(x, y), b = Corner(x + 1, y), c = Corner(x, y + 1), d = Corner(x + 1, y + 1);
        return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
    }

    private static float Corner(int x, int y) => (GrassField.Hash((uint)x * 0x8da6b343u ^ (uint)y * 0xd8163841u) >> 8) * (1f / 16777216f);

    /// <summary>One texel of a stamp: it takes depth <paramref name="d"/> where that is at least as deep as what it still
    /// shows of the same tile repeat, or where another repeat's print it holds has faded or lies farther from
    /// <paramref name="focus"/>. The rows touched widen <paramref name="lo"/>..<paramref name="hi"/>.</summary>
    private static void Press(TrackTexel[] t, int gx, int gy, float d, float now, float rate, Vector2 focus, ref int lo, ref int hi)
    {
        const float tpm = TrackSize / TrackPeriodM;
        if (d <= 0.01f) return;
        int tx = FloorDiv(gx), ty = FloorDiv(gy);
        int lx = gx - tx * TrackSize, ly = gy - ty * TrackSize;
        Span<TrackTexel> row = t.AsSpan(ly * TrackSize, TrackSize);
        ref TrackTexel e = ref row[lx];
        if (d < TexelShows(in e, tx, ty, now, rate)) return;
        if ((e.TileX != tx || e.TileY != ty) && TexelShows(in e, (int)e.TileX, (int)e.TileY, now, rate) > 0f)
        {
            Vector2 held = new(((int)e.TileX * TrackSize + gx - tx * TrackSize + 0.5f) / tpm,
                               ((int)e.TileY * TrackSize + gy - ty * TrackSize + 0.5f) / tpm);
            Vector2 mine = new((gx + 0.5f) / tpm, (gy + 0.5f) / tpm);
            if (Vector2.DistanceSquared(held, focus) <= Vector2.DistanceSquared(mine, focus)) return;
        }
        e = new TrackTexel { Depth = d, Stamp = now, TileX = tx, TileY = ty };
        lo = Math.Min(lo, gy); hi = Math.Max(hi, gy);
    }

    private static void WadeSelfCheck(Checker check)
    {
        var ft = new TrackTexel[TrackSize * TrackSize];
        int flo = int.MaxValue, fhi = int.MinValue;
        Vector2 fa = new(2f, 2f), fb = new(3f, 2f);
        Furrow(ft, fa, fb, 0.12f, 0.6f, 10f, 0.01f, fa, ref flo, ref fhi);
        float mid = TrackAt(ft, new Vector2(2.5f, 2f), 10f, 0.01f);
        check.Expect(mid > 0.6f * (1f - FurrowLumps) - 0.05f && mid <= 0.6f + 0.01f && TrackAt(ft, new Vector2(2.5f, 2.2f), 10f, 0.01f) == 0f
                     && TrackAt(ft, new Vector2(3.3f, 2f), 10f, 0.01f) == 0f,
            "a furrow is its lumpy depth along the path, worn to nothing at its banks, and ends where the stride does");
    }
}
