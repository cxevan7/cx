// The water mask: the area's walkmesh rastered once it settles, world-fixed, a texel water where the highest face over
// it is open water (surfacemat Water 6 or DeepWater 17, the rows CX's own TileBuild.Water reads). The GPU holds the field
// flat off it; the CPU keeps the face heights too, to tell a body standing in the water from one on a bridge over it.
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CX.PluginSdk;

namespace CX.Plugins.Wake;

internal static unsafe class Mask
{
    /// <summary>Texels a metre and the mask's side: 640 at 0.5 m covers the largest area, 32 tiles of 10 m.</summary>
    internal const float TexelsPerM = 2f;
    internal const int Side = 640;
    /// <summary>surfacemat.2da rows that are open water: Water 6, DeepWater 17 (stock row ids).</summary>
    internal const ulong WaterSurfaces = (1UL << 6) | (1UL << 17);
    /// <summary>Seconds the walkmesh must hold still before it is rastered.</summary>
    internal const double SettleSeconds = 1.0;
    /// <summary>How far a body's feet may sit from the water face under it and still stand in the water, metres.</summary>
    internal const float StandReachM = 1f;

    internal sealed class MaskState
    {
        /// <summary>1 = water, 0 = not, uploaded as R32F; the highest face's height over each texel.</summary>
        public float[] Water = [], Top = [];
        /// <summary>The highest face's surfacemat row over each texel, for /wake's report.</summary>
        public byte[] Surf = [];
        public float OriginX, OriginY;
        public long BuiltFrom = -1, Pending = -1, PendingAt, Gen;
        public uint Scene;
        public int WaterTexels, Faces;
        /// <summary>CX's water surface map (cx.water v2), which sees water the walkmesh does not: placeables' pools. Its
        /// serial when last folded in, and the copy.</summary>
        public long CoverSerial = -1;
        public float[] CoverZ = [];
        public byte[] CoverKey = [];
        public int CoverSide;
        public float CoverX, CoverY, CoverTpm;
    }

    /// <summary>The mask a raster writes into, for the walk-face callback.</summary>
    private sealed class BuildState
    {
        public MaskState? Into;
        public float Cell;
    }

    private static readonly BuildState _b = new();

    internal static bool IsWater(int surface) => (uint)surface < 64 && ((WaterSurfaces >> surface) & 1UL) != 0;

    /// <summary>Once a frame: re-raster once the walkmesh changed and then held still. True on the frame it rastered.</summary>
    internal static bool Tick(MaskState m, CxSnowService* sn)
    {
        long serial = sn->GroundSerial();
        if (serial == m.BuiltFrom) return false;
        long now = Stopwatch.GetTimestamp();
        if (serial != m.Pending) { m.Pending = serial; m.PendingAt = now; return false; }
        if ((now - m.PendingAt) / (double)Stopwatch.Frequency < SettleSeconds) return false;
        m.BuiltFrom = serial;
        Build(m, sn);
        return true;
    }

    /// <summary>Rasters every live walkmesh cell's faces, from the cells' lower-left corner. Cold: once per area.</summary>
    private static void Build(MaskState m, CxSnowService* sn)
    {
        if (m.Water.Length == 0) { m.Water = new float[Side * Side]; m.Top = new float[Side * Side]; m.Surf = new byte[Side * Side]; }
        Clear(m);
        m.Scene = sn->GroundScene();
        int n = sn->GroundCells(null, 0);
        if (n > 0)
        {
            var cells = new CxSnowCell[n];
            fixed (CxSnowCell* p = cells) n = Math.Min(n, sn->GroundCells(p, n));
            int cx0 = int.MaxValue, cy0 = int.MaxValue;
            for (int i = 0; i < n; i++) { cx0 = Math.Min(cx0, cells[i].X); cy0 = Math.Min(cy0, cells[i].Y); }
            float cell = sn->GroundCell();
            m.OriginX = cx0 * cell;
            m.OriginY = cy0 * cell;
            _b.Into = m;
            _b.Cell = cell;
            sn->WalkFaces(null, &OnWalkFace);
            _b.Into = null;
        }
        Fold(m);
        m.WaterTexels = 0;
        foreach (float w in m.Water) if (w > 0.5f) m.WaterTexels++;
        m.Gen++;
        Cx.Log($"water mask {Side}x{Side} at {1f / TexelsPerM:F1} m from {n} walkmesh cell(s), {m.Faces} face(s), {m.WaterTexels} water texel(s)");
    }

    /// <summary>Once a frame, after <see cref="Tick"/>: take CX's water surface map again when it moved, and fold it into a
    /// built mask. True when the mask changed and wants uploading. Cold on the frame it copies.</summary>
    internal static bool TickCover(MaskState m, CxWaterService* wa)
    {
        if (wa->Version < 2 || wa->SurfaceSerial == null || m.Water.Length == 0) return false;
        long serial = wa->SurfaceSerial();
        if (serial == m.CoverSerial) return false;
        m.CoverSerial = serial;
        float* o = stackalloc float[3];
        int side = wa->SurfaceCover(null, null, 0, o);
        m.CoverSide = 0;
        if (side > 0)
        {
            if (m.CoverZ.Length < side * side) { m.CoverZ = new float[side * side]; m.CoverKey = new byte[side * side]; }
            fixed (float* z = m.CoverZ) fixed (byte* k = m.CoverKey) m.CoverSide = wa->SurfaceCover(z, k, m.CoverZ.Length, o);
            m.CoverX = o[0]; m.CoverY = o[1]; m.CoverTpm = o[2];
        }
        if (m.CoverSide <= 0) return false;
        int before = m.WaterTexels;
        Fold(m);
        m.WaterTexels = 0;
        foreach (float w in m.Water) if (w > 0.5f) m.WaterTexels++;
        if (m.WaterTexels == before) return false;
        m.Gen++;
        Cx.Log($"water mask: CX's surface map adds {m.WaterTexels - before} water texel(s) (placeables' pools)");
        return true;
    }

    /// <summary>CX's surface map into the mask: a texel is water where the map has water at or over the walkmesh's top,
    /// which then stands at the water's height so bodies wading a raised pool count as in it.</summary>
    private static void Fold(MaskState m)
    {
        if (m.CoverSide <= 0 || m.CoverTpm <= 0f) return;
        for (int ty = 0; ty < Side; ty++)
        for (int tx = 0; tx < Side; tx++)
        {
            float px = m.OriginX + (tx + 0.5f) / TexelsPerM, py = m.OriginY + (ty + 0.5f) / TexelsPerM;
            int cx = (int)MathF.Floor((px - m.CoverX) * m.CoverTpm), cy = (int)MathF.Floor((py - m.CoverY) * m.CoverTpm);
            if ((uint)cx >= (uint)m.CoverSide || (uint)cy >= (uint)m.CoverSide) continue;
            int c = cy * m.CoverSide + cx, at = ty * Side + tx;
            if (m.CoverKey[c] == 0 || !(m.CoverZ[c] >= m.Top[at] - StandReachM)) continue;
            m.Water[at] = 1f;
            m.Top[at] = MathF.Max(m.Top[at], m.CoverZ[c]);
        }
    }

    internal static void Clear(MaskState m)
    {
        Array.Clear(m.Water);
        Array.Fill(m.Top, float.NegativeInfinity);
        Array.Clear(m.Surf);
        m.Faces = m.WaterTexels = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWalkFace(void* user, CxSnowTri* t)
    {
        MaskState? m = _b.Into;
        if (m == null) return;
        float c = _b.Cell;
        var cell = new Vector4(t->CellX * c, t->CellY * c, (t->CellX + 1) * c, (t->CellY + 1) * c);
        Raster(m, new Vector3(t->Ax, t->Ay, t->Az), new Vector3(t->Bx, t->By, t->Bz), new Vector3(t->Cx, t->Cy, t->Cz),
               IsWater(t->Surface), cell, t->Surface);
        m.Faces++;
    }

    /// <summary>One face into the mask, clipped to <paramref name="cell"/> (min xy, max xy): each texel whose centre it
    /// covers takes its plane's height where that is the highest yet, and with it whether it is water.</summary>
    internal static void Raster(MaskState m, Vector3 a, Vector3 b, Vector3 c, bool water, Vector4 cell, int surface = -1)
    {
        float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        if (MathF.Abs(area) < 1e-8f) return;
        float x0 = MathF.Max(MathF.Min(a.X, MathF.Min(b.X, c.X)), cell.X), x1 = MathF.Min(MathF.Max(a.X, MathF.Max(b.X, c.X)), cell.Z);
        float y0 = MathF.Max(MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), cell.Y), y1 = MathF.Min(MathF.Max(a.Y, MathF.Max(b.Y, c.Y)), cell.W);
        int tx0 = Math.Max((int)MathF.Floor((x0 - m.OriginX) * TexelsPerM), 0), tx1 = Math.Min((int)MathF.Ceiling((x1 - m.OriginX) * TexelsPerM), Side - 1);
        int ty0 = Math.Max((int)MathF.Floor((y0 - m.OriginY) * TexelsPerM), 0), ty1 = Math.Min((int)MathF.Ceiling((y1 - m.OriginY) * TexelsPerM), Side - 1);
        for (int ty = ty0; ty <= ty1; ty++)
        for (int tx = tx0; tx <= tx1; tx++)
        {
            float px = m.OriginX + (tx + 0.5f) / TexelsPerM, py = m.OriginY + (ty + 0.5f) / TexelsPerM;
            if (px < cell.X || px >= cell.Z || py < cell.Y || py >= cell.W) continue;
            float w1 = ((px - a.X) * (c.Y - a.Y) - (c.X - a.X) * (py - a.Y)) / area;
            float w2 = ((b.X - a.X) * (py - a.Y) - (px - a.X) * (b.Y - a.Y)) / area;
            float w0 = 1f - w1 - w2;
            if (w0 < -1e-5f || w1 < -1e-5f || w2 < -1e-5f) continue;
            float z = w0 * a.Z + w1 * b.Z + w2 * c.Z;
            int at = ty * Side + tx;
            if (z <= m.Top[at]) continue;
            m.Top[at] = z;
            m.Water[at] = water ? 1f : 0f;
            if (m.Surf.Length > at) m.Surf[at] = (byte)Math.Clamp(surface, 0, 255);
        }
    }

    /// <summary>The texel over a world point, or -1 off the mask.</summary>
    internal static int TexelAt(MaskState m, float x, float y)
    {
        if (m.Water.Length == 0) return -1;
        int tx = (int)MathF.Floor((x - m.OriginX) * TexelsPerM), ty = (int)MathF.Floor((y - m.OriginY) * TexelsPerM);
        return (uint)tx < Side && (uint)ty < Side ? ty * Side + tx : -1;
    }

    /// <summary>/wake's report on the ground under a body's feet: the highest face's surfacemat row and height there, and
    /// the nearest water texel, metres (searched out to 20 m). Cold.</summary>
    internal static string Under(MaskState m, Vector3 feet)
    {
        int t = TexelAt(m, feet.X, feet.Y);
        if (t < 0) return $"the focus ({feet.X:F1}, {feet.Y:F1}, {feet.Z:F2}) are off the mask (origin {m.OriginX:F0}, {m.OriginY:F0})";
        int tx = t % Side, ty = t / Side, reach = (int)(20f * TexelsPerM);
        float best = float.PositiveInfinity;
        for (int y = Math.Max(ty - reach, 0); y <= Math.Min(ty + reach, Side - 1); y++)
        for (int x = Math.Max(tx - reach, 0); x <= Math.Min(tx + reach, Side - 1); x++)
            if (m.Water[y * Side + x] > 0.5f) best = MathF.Min(best, MathF.Sqrt((x - tx) * (x - tx) + (y - ty) * (y - ty)) / TexelsPerM);
        string near = float.IsFinite(best) ? $"{best:F1} m" : "none within 20 m";
        string top = float.IsFinite(m.Top[t]) ? $"{m.Top[t]:F2}" : "no face";
        int surf = m.Surf.Length > t ? m.Surf[t] : -1;
        return $"under the focus ({feet.X:F1}, {feet.Y:F1}, {feet.Z:F2}): surfacemat {surf}, face z {top}, "
             + $"{(m.Water[t] > 0.5f ? "water" : "not water")}; nearest water texel {near}";
    }

    /// <summary>Is the ground over (x, y) open water?</summary>
    internal static bool WaterAt(MaskState m, float x, float y)
    {
        int t = TexelAt(m, x, y);
        return t >= 0 && m.Water[t] > 0.5f;
    }

    /// <summary>Does a body whose feet are at (x, y, z) stand in the water: over it, and at its face's height, not on a
    /// bridge or a ledge above it.</summary>
    internal static bool StandsIn(MaskState m, float x, float y, float z)
    {
        int t = TexelAt(m, x, y);
        return t >= 0 && m.Water[t] > 0.5f && MathF.Abs(z - m.Top[t]) < StandReachM;
    }
}
