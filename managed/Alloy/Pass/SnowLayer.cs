using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using CX.Alloy.Db;
using CX.Alloy.Mdl;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;

namespace CX.Alloy;

/// <summary>
/// weather.snowlayer: lying snow as a surface of its own, standing on the walkable ground. The area's walkmesh -- the
/// faces the engine tests a step against, cell by cell (<see cref="WalkCells"/>) -- is rastered into a height map once
/// it settles; each frame a grid around the focus is raised over that height by the snow on the ground, carved by the
/// footprint field, and drawn lit after the deferred lights, as the grass is. Creatures still stand on the walkmesh,
/// so their feet stand in the snow.
/// </summary>
internal static unsafe class SnowLayer
{
    /// <summary>Height map texels per metre: a walkmesh face is planar, so a quarter metre holds its slope.</summary>
    internal const float GroundTexelsPerM = 4f;
    /// <summary>The inner ring, which prints carve: its cell and cells across (12 m at 5 cm).</summary>
    internal const float InnerCell = 0.05f;
    internal const int InnerCells = 240;
    /// <summary>The middle ring, carved too but coarser, so prints and furrows read out to 12 m: its cell and cells
    /// across (24 m at 10 cm). The inner ring's side is a whole number of these cells.</summary>
    internal const float MidCell = 0.1f;
    internal const int MidCells = 240;
    /// <summary>The outer ring, uncarved: its cell and cells across (64 m at half a metre). The middle ring's side is a
    /// whole number of these cells, so the outer ring leaves out exactly whole quads.</summary>
    internal const float OuterCell = 0.5f;
    internal const int OuterCells = 128;
    /// <summary>The rings, finest first: inner, middle, outer.</summary>
    internal const int Rings = 3;

    /// <summary>Ring <paramref name="k"/>'s cell, in metres.</summary>
    internal static float CellOf(int k) => k switch { 0 => InnerCell, 1 => MidCell, _ => OuterCell };

    /// <summary>Ring <paramref name="k"/>'s cells across.</summary>
    internal static int CellsOf(int k) => k switch { 0 => InnerCells, 1 => MidCells, _ => OuterCells };

    /// <summary>Whether prints carve ring <paramref name="k"/>: all but the outer one.</summary>
    internal static bool Carves(int k) => k < Rings - 1;
    /// <summary>How far a full print carves toward the ground: what is left under it is the snow it packed.</summary>
    private const float CarveShare = 0.85f;
    /// <summary>The bank a print or a furrow pushes up beside it, as a share of the depth, and how far out its near and
    /// far taps read: the near ring shapes a print's lip, the far one a wading body's banks.</summary>
    private const float RimShare = 1.0f, RimM = 0.08f, BankM = 0.26f;
    /// <summary>The thinnest layer drawn: under it the ground's own snow cover shading carries the look, and a layer
    /// this close to the ground would fight its mesh.</summary>
    private const float MinLayerM = 0.02f;
    /// <summary>Metres over which the depth thins to nothing toward ground snow does not lie on (a wall, water).</summary>
    private const float EdgeM = 0.75f;
    /// <summary>Seconds the walkmesh must hold still before it is rastered: an area's tiles file over several frames.</summary>
    private const double SettleSeconds = 0.5;
    /// <summary>Metres per centimetre, for the depth knob.</summary>
    private const float MPerCm = 0.01f;
    /// <summary>10 m cells across the largest area (32 tiles of 10 m).</summary>
    private const int MaxCells = 32;
    /// <summary>surfacemat.2da rows snow lies on: the ground a dry step sounds on (<see cref="Weather.DrySurfaces"/>),
    /// plus Mud 13 and Snow 19 -- a winter tileset's ground is the Snow row, which the step's set leaves out because it
    /// already sounds of snow. ponytail: stock row ids; read the <c>Label</c> column if a server renumbers.</summary>
    internal const ulong SnowSurfaces = Weather.DrySurfaces | (1UL << 13) | (1UL << 19);
    /// <summary>The walkmesh's tile cell, metres.</summary>
    private const float CellM = TileBuild.TileSize;

    /// <summary>The knobs, declared with the weather group's.</summary>
    internal sealed class SnowLayerKnobs
    {
        public Knob<bool> StandIn = null!;
        public Knob<float> StandDepthCm = null!;
        public Knob<float> BuildSec = null!;
        public Knob<int> ServerSlot = null!;
    }

    /// <summary>How far the layer has built toward its settled depth, 0..1: slower than the cover whitens.</summary>
    private sealed class SnowFillState
    {
        public float Fill;
        /// <summary>The server's depth as drawn, metres, easing toward what it says now.</summary>
        public float ServerM;
        /// <summary>When the player last arrived in an area (its load returned): the server's depth snaps, not eases,
        /// until <see cref="ServerSnapSec"/> after it.</summary>
        public long SnapTicks;
    }

    /// <summary>The deepest layer drawn, cm, whoever sets it.</summary>
    private const float MaxDepthCm = 40f;
    /// <summary>Seconds after an area load returns in which the server's depth is taken at once. Counted from the
    /// load's end, not its start: a load outlasts any short window, and the server's value for the new area can land
    /// after it, so starting at the load left the last area's depth easing away for minutes.</summary>
    private const float ServerSnapSec = 30f;
    /// <summary>How fast a change in the server's depth is drawn, metres a second: a centimetre over ten seconds.</summary>
    private const float ServerEaseMPerSec = 0.001f;
    /// <summary>The server's depth at which the ground is fully white, cm: thinner snow lies patchy.</summary>
    internal const float ServerCoverFullCm = 2f;

    private static readonly SnowFillState _fill = new();

    internal static readonly SnowLayerKnobs K = new();

    /// <summary>One height map texel, as the GPU's RG32F reads it: the ground's height and the share of the depth snow
    /// holds there.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct GroundTexel
    {
        public float Z, Share;
    }

    /// <summary>The height map and its books: its texels, its size and world origin, the walkmesh serial it was
    /// rastered from, and a generation the GPU copy follows.</summary>
    internal sealed class SnowLayerState
    {
        public GroundTexel[] Ground = Array.Empty<GroundTexel>();
        public int W, H;
        public float OriginX, OriginY;
        public long BuiltFrom = -1, Pending = -1;
        public long PendingAt;
        public long Gen;
        public uint Scene;
        public int Faces, Snowable;
        public readonly List<(int Part, int Cx, int Cy)> Owners = new();
        public ExtenderLog? Log;
        public bool Said;
    }

    private static readonly SnowLayerState _s = new();

    internal static void DeclareKnobs(KnobGroup g)
    {
        g.Section("Snow you stand in");
        K.StandIn = g.Toggle("snowlayer", "Snow you stand in", true, Tier.Advanced,
                        help: "Lying snow has real depth: feet sink into it, prints and paths are dug through it, and it piles up "
                            + "beside them. It thins out toward walls, water and shelter. Off, snow is a coating on the ground.");
        K.StandDepthCm = g.Slider("snowlayerdepth", "Snow depth you stand in", 0f, MaxDepthCm, 1f, 15f, "cm", Tier.Advanced,
                             help: "How deep the snow lies once it has settled; it builds up to this as it falls. Small props and the "
                                 + "foot of a wall go under it at the same depth.");
        K.BuildSec = g.Slider("snowlayertime", "Snow depth build-up time", 60f, 7200f, 60f, 1200f, "s", Tier.Advanced,
                         help: "Seconds of full snowfall for the snow to reach its settled depth. Snow already falling when you "
                             + "enter an area is there at full depth.");
        K.ServerSlot = g.Slider("snowlayerslot", "Server snow depth slot", 0, AlloyRenderer.ScriptableSlots, 1, 0, "", Tier.ChatOnly,
                           help: "The SetShaderUniformInt slot a server sends the area's snow depth on, in cm. 0, the default, "
                               + "keeps the depth local. A server holds it with cx_policy; the depth knobs above then stand aside.");
    }

    /// <summary>The depth the server says lies here, cm, capped at <see cref="MaxDepthCm"/>; -1 when no slot is set or the
    /// table is not resolved.</summary>
    internal static float ServerDepthCm =>
        K.ServerSlot is { V: > 0 } s && AlloyRenderer.ScriptableInt(s.V) is int cm ? Math.Clamp(cm, 0, MaxDepthCm) : -1f;

    /// <summary>Eases the drawn depth toward the server's <paramref name="cm"/>, at once inside <see cref="ServerSnapSec"/>
    /// of an area edge.</summary>
    internal static void FollowServer(float dt, float cm, long now)
    {
        SnowFillState f = _fill;
        float target = cm * MPerCm;
        bool snap = (float)(now - f.SnapTicks) / Stopwatch.Frequency < ServerSnapSec;
        float step = ServerEaseMPerSec * dt;
        f.ServerM = snap ? target : f.ServerM + Math.Clamp(target - f.ServerM, -step, step);
    }

    /// <summary>Builds the layer under falling snow at <paramref name="density"/> and melts it at
    /// <paramref name="meltPerSec"/>; <paramref name="arrive"/> sets it settled, as the cover is on arrival.</summary>
    internal static void Accumulate(float dt, bool snowing, float density, float meltPerSec, bool arrive)
    {
        SnowFillState f = _fill;
        if (arrive) f.Fill = 1f;
        float rate = snowing ? density / MathF.Max(K.BuildSec?.V ?? 1200f, 1f) : -meltPerSec;
        f.Fill = Math.Clamp(f.Fill + rate * dt, 0f, 1f);
    }

    /// <summary>Clears the layer at an area edge or when weather is off.</summary>
    internal static void ClearFill()
    {
        _fill.Fill = _fill.ServerM = 0f;
        _fill.SnapTicks = Stopwatch.GetTimestamp();
    }

    /// <summary>Starts the server depth's snap window: the area load has returned.</summary>
    internal static void Arrived() => _fill.SnapTicks = Stopwatch.GetTimestamp();

    internal static void Init(ExtenderLog log) => _s.Log = log;

    /// <summary>The depth the layer draws at now, metres: the settled depth under how much snow lies on the ground.</summary>
    internal static float Depth => K.StandIn == null || !K.StandIn.V ? 0f
        : ServerDepthCm >= 0f ? _fill.ServerM * MathF.Min(1f, Weather.SnowShown)
        : K.StandDepthCm.V * MPerCm * MathF.Min(Weather.SnowShown, _fill.Fill * Weather.SnowStrength.V);

    /// <summary>The layer depth that buries the grass outright: a field thins from the thinnest drawn layer to this.</summary>
    private const float GrassBuryM = 0.1f;

    /// <summary>The share of the grass the layer has buried, by its depth: the grass culls that share of its blades by
    /// rank, as the snow cover thins it.</summary>
    internal static float GrassBuried => Math.Clamp((Depth - MinLayerM) / (GrassBuryM - MinLayerM), 0f, 1f);

    /// <summary>Is there a layer to draw this frame: snow deep enough, and a height map for this area.</summary>
    internal static bool Wanted => Depth >= MinLayerM && _s.W > 0 && _s.Scene == WalkCells.Scene && !FrameInputs.Interior;

    /// <summary>The height map's generation, and its pairs and size, for the GPU copy.</summary>
    internal static long Gen => _s.Gen;
    internal static ReadOnlySpan<GroundTexel> GroundTexels => _s.Ground;
    internal static int GroundW => _s.W;
    internal static int GroundH => _s.H;

    /// <summary>Once a frame, before the draw: re-raster the height map once the walkmesh has changed and then held
    /// still. Cold except on the frame it rasters.</summary>
    internal static void Tick()
    {
        SnowLayerState s = _s;
        if (K.StandIn == null || !K.StandIn.V) return;
        long serial = WalkCells.Serial;
        if (serial == s.BuiltFrom) return;
        long now = Stopwatch.GetTimestamp();
        if (serial != s.Pending) { s.Pending = serial; s.PendingAt = now; return; }
        if ((now - s.PendingAt) / (double)Stopwatch.Frequency < SettleSeconds) return;
        s.BuiltFrom = serial;
        Build(s);
    }

    /// <summary>Raster every cell's walkmesh into the height map: the highest face over a texel wins, and the texel
    /// holds snow when that face is ground snow lies on.</summary>
    private static void Build(SnowLayerState s)
    {
        long t0 = Stopwatch.GetTimestamp();
        WalkCells.Owners(s.Owners);
        s.Scene = WalkCells.Scene;
        if (s.Owners.Count == 0) { s.W = s.H = 0; s.Gen++; return; }
        int cx0 = int.MaxValue, cy0 = int.MaxValue, cx1 = int.MinValue, cy1 = int.MinValue;
        foreach (var o in s.Owners) { cx0 = Math.Min(cx0, o.Cx); cy0 = Math.Min(cy0, o.Cy); cx1 = Math.Max(cx1, o.Cx); cy1 = Math.Max(cy1, o.Cy); }
        // An area is at most 32x32 tiles; a wider span is a torn-down owner list, not ground to map.
        if (cx1 - cx0 >= MaxCells || cy1 - cy0 >= MaxCells || cx0 < 0 || cy0 < 0) { s.W = s.H = 0; s.Gen++; return; }
        int w = (int)((cx1 - cx0 + 1) * CellM * GroundTexelsPerM), h = (int)((cy1 - cy0 + 1) * CellM * GroundTexelsPerM);
        float ox = cx0 * CellM, oy = cy0 * CellM;
        var height = new float[w * h];
        var snow = new byte[w * h];
        Array.Fill(height, float.NegativeInfinity);
        int faces = 0;
        Span<Vector3> tri = stackalloc Vector3[3];
        foreach (var o in s.Owners)
        {
            ModelDef? m = SceneDb.PartModel[o.Part];
            int node = SceneDb.PartNode[o.Part];
            if (m == null || (uint)node >= (uint)m.Nodes.Length || m.Nodes[node].Mesh is not { } mesh) continue;
            Matrix4x4 world = SceneDb.PartWorld[o.Part];
            var cell = new Vector4(o.Cx * CellM, o.Cy * CellM, (o.Cx + 1) * CellM, (o.Cy + 1) * CellM);
            foreach (FaceDef f in mesh.Faces)
            {
                if ((uint)f.V0 >= (uint)mesh.Positions.Length || (uint)f.V1 >= (uint)mesh.Positions.Length || (uint)f.V2 >= (uint)mesh.Positions.Length) continue;
                tri[0] = Vector3.Transform(mesh.Positions[f.V0], world);
                tri[1] = Vector3.Transform(mesh.Positions[f.V1], world);
                tri[2] = Vector3.Transform(mesh.Positions[f.V2], world);
                bool holds = (uint)f.Surface < 64 && (SnowSurfaces & (1UL << f.Surface)) != 0;
                Raster(height, snow, w, h, ox, oy, GroundTexelsPerM, tri, holds, cell);
                faces++;
            }
        }
        int lifted = RaiseToTiles(s.Scene, height, w, h, ox, oy);
        var pairs = new GroundTexel[w * h];
        s.Snowable = Settle(height, snow, w, h, EdgeM * GroundTexelsPerM, pairs);
        s.Ground = pairs; s.W = w; s.H = h; s.OriginX = ox; s.OriginY = oy; s.Faces = faces;
        s.Gen++;
        s.Log?.Info($"SnowLayer: ground map {w}x{h} at {1f / GroundTexelsPerM:F2} m from {s.Owners.Count} walkmesh cell(s), {faces} face(s), "
                  + $"{lifted} texel(s) raised to the drawn ground, {s.Snowable} texel(s) snow lies on, in {(Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency} ms");
    }

    /// <summary>How far above the walkmesh the drawn ground may lift the map: a tile's drawn drifts and humps stand
    /// clear of its coarse walkmesh by this much, and anything higher (a wall top, a bridge) is not ground.</summary>
    internal const float TileRiseM = 0.5f;
    /// <summary>The steepest drawn face the snow follows, as the least up-share of its normal (60 degrees).</summary>
    private const float TileUpMin = 0.5f;

    /// <summary>Lift the walkmesh height to the area's DRAWN tile ground where that stands up to
    /// <see cref="TileRiseM"/> above it, so the layer covers the ground mesh rather than being pierced by it.
    /// Returns the texels lifted. Cold: once per area.</summary>
    private static int RaiseToTiles(uint scene, float[] height, int w, int h, float ox, float oy)
    {
        var drawn = new float[w * h];
        Array.Fill(drawn, float.NegativeInfinity);
        var none = new byte[w * h];
        var all = new Vector4(ox, oy, ox + w / GroundTexelsPerM, oy + h / GroundTexelsPerM);
        Span<Vector3> tri = stackalloc Vector3[3];
        for (int o = 0; o < SceneDb.MaxObjects; o++)
        {
            if (!SceneDb.Objects.LiveAt(o) || (SceneDb.ObjFlags[o] & ObjFlag.Tile) == 0 || SceneDb.ObjScene[o].Value != scene) continue;
            int first = SceneDb.ObjPartFirst[o], n = SceneDb.ObjPartCount[o];
            for (int p = first; p < first + n; p++)
            {
                ModelDef? m = SceneDb.PartModel[p];
                int node = SceneDb.PartNode[p];
                if (m == null || (uint)node >= (uint)m.Nodes.Length) continue;
                NodeDef nd = m.Nodes[node];
                if (nd.Kind != NodeKind.TriMesh || nd.Mesh is not { Render: true } mesh) continue;
                Matrix4x4 world = SceneDb.PartWorld[p];
                uint[] ix = mesh.Indices;
                for (int k = 0; k + 2 < ix.Length; k += 3)
                {
                    if (ix[k] >= (uint)mesh.Positions.Length || ix[k + 1] >= (uint)mesh.Positions.Length || ix[k + 2] >= (uint)mesh.Positions.Length) continue;
                    tri[0] = Vector3.Transform(mesh.Positions[ix[k]], world);
                    tri[1] = Vector3.Transform(mesh.Positions[ix[k + 1]], world);
                    tri[2] = Vector3.Transform(mesh.Positions[ix[k + 2]], world);
                    Vector3 nrm = Vector3.Cross(tri[1] - tri[0], tri[2] - tri[0]);
                    float len = nrm.Length();
                    // either winding: a face's up-share, not its sign, says whether snow lies on it
                    if (len < 1e-8f || MathF.Abs(nrm.Z) < TileUpMin * len) continue;
                    Raster(drawn, none, w, h, ox, oy, GroundTexelsPerM, tri, false, all);
                }
            }
        }
        return Lift(height, drawn, w, h);
    }

    /// <summary>Take each drawn height that stands above the walkmesh by no more than <see cref="TileRiseM"/>, as a lift
    /// widened one texel and softened over <see cref="LiftBlurPasses"/> box passes: a texel-by-texel lift stepped the
    /// layer in 25 cm blocks. Returns the texels lifted. Pure: the self-check drives it.</summary>
    internal static int Lift(float[] height, float[] drawn, int w, int h)
    {
        var lift = new float[w * h];
        for (int i = 0; i < lift.Length; i++)
        {
            float z = drawn[i], g = height[i];
            if (!float.IsNegativeInfinity(z) && !float.IsNegativeInfinity(g) && z > g && z - g <= TileRiseM) lift[i] = z - g;
        }
        var tmp = new float[w * h];
        // widen first, so the softening never lets a hump's crest back through
        Box(lift, tmp, w, h, max: true);
        for (int k = 0; k < LiftBlurPasses; k++) Box(lift, tmp, w, h, max: false);
        int lifted = 0;
        for (int i = 0; i < lift.Length; i++)
        {
            if (lift[i] <= 0f || float.IsNegativeInfinity(height[i])) continue;
            height[i] += lift[i];
            lifted++;
        }
        return lifted;
    }

    /// <summary>Box passes the lift is softened over: each spreads it a texel further.</summary>
    private const int LiftBlurPasses = 2;

    /// <summary>One 3x3 pass over <paramref name="v"/> in place (<paramref name="tmp"/> is scratch of the same size): the
    /// neighbourhood's maximum, or its mean.</summary>
    private static void Box(float[] v, float[] tmp, int w, int h, bool max)
    {
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            float acc = 0f;   // a lift is never negative, so 0 seeds the maximum too
            int n = 0;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int xx = x + dx, yy = y + dy;
                if ((uint)xx >= (uint)w || (uint)yy >= (uint)h) continue;
                int at = yy * w + xx;
                float t = v[at];
                acc = max ? MathF.Max(acc, t) : acc + t;
                n++;
            }
            int here = y * w + x;
            tmp[here] = max ? acc : acc / n;
        }
        Array.Copy(tmp, v, v.Length);
    }

    /// <summary>Raster triangle <paramref name="tri"/> (world) into the map, clipped to its walkmesh cell
    /// <paramref name="cell"/> (min xy, max xy): each texel centre inside takes the plane's height where that is the
    /// highest yet, and with it whether snow lies there. Pure: the self-check drives it.</summary>
    internal static void Raster(float[] height, byte[] snow, int w, int h, float ox, float oy, float tpm,
                                ReadOnlySpan<Vector3> tri, bool holds, Vector4 cell)
    {
        Vector3 a = tri[0], b = tri[1], c = tri[2];
        float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        if (MathF.Abs(area) < 1e-8f) return;
        float minX = MathF.Max(MathF.Min(a.X, MathF.Min(b.X, c.X)), cell.X), maxX = MathF.Min(MathF.Max(a.X, MathF.Max(b.X, c.X)), cell.Z);
        float minY = MathF.Max(MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), cell.Y), maxY = MathF.Min(MathF.Max(a.Y, MathF.Max(b.Y, c.Y)), cell.W);
        int x0 = Math.Max((int)MathF.Floor((minX - ox) * tpm - 0.5f), 0), x1 = Math.Min((int)MathF.Ceiling((maxX - ox) * tpm - 0.5f), w - 1);
        int y0 = Math.Max((int)MathF.Floor((minY - oy) * tpm - 0.5f), 0), y1 = Math.Min((int)MathF.Ceiling((maxY - oy) * tpm - 0.5f), h - 1);
        float inv = 1f / area;
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            float px = ox + (x + 0.5f) / tpm, py = oy + (y + 0.5f) / tpm;
            if (px < cell.X || px > cell.Z || py < cell.Y || py > cell.W) continue;
            float wa = ((b.X - px) * (c.Y - py) - (c.X - px) * (b.Y - py)) * inv;
            float wb = ((c.X - px) * (a.Y - py) - (a.X - px) * (c.Y - py)) * inv;
            float wc = 1f - wa - wb;
            if (wa < -1e-5f || wb < -1e-5f || wc < -1e-5f) continue;
            float z = wa * a.Z + wb * b.Z + wc * c.Z;
            int i = y * w + x;
            if (z <= height[i]) continue;
            height[i] = z;
            snow[i] = holds ? (byte)1 : (byte)0;
        }
    }

    /// <summary>The map's final pairs: each texel's height (an empty one takes its nearest neighbour's, so filtering
    /// never reaches toward minus infinity) and the share of the depth it holds, thinned to nothing over
    /// <paramref name="edgeTexels"/> toward any texel snow does not lie on. The count of texels that hold any.</summary>
    internal static int Settle(float[] height, byte[] snow, int w, int h, float edgeTexels, GroundTexel[] pairs)
    {
        // empty texels take a neighbour's height, a ring at a time
        for (int pass = 0; pass < 8; pass++)
        {
            bool any = false;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (!float.IsNegativeInfinity(height[i])) continue;
                float best = float.NegativeInfinity;
                if (x > 0 && !float.IsNegativeInfinity(height[i - 1])) best = MathF.Max(best, height[i - 1]);
                if (x < w - 1 && !float.IsNegativeInfinity(height[i + 1])) best = MathF.Max(best, height[i + 1]);
                if (y > 0 && !float.IsNegativeInfinity(height[i - w])) best = MathF.Max(best, height[i - w]);
                if (y < h - 1 && !float.IsNegativeInfinity(height[i + w])) best = MathF.Max(best, height[i + w]);
                if (!float.IsNegativeInfinity(best)) { height[i] = best; any = true; }
            }
            if (!any) break;
        }
        float floor = float.PositiveInfinity;
        foreach (float z in height) if (!float.IsNegativeInfinity(z)) floor = MathF.Min(floor, z);
        if (float.IsPositiveInfinity(floor)) floor = 0f;
        // the distance to the nearest texel snow does not lie on, by a two-pass chamfer
        var dist = new float[w * h];
        const float Diag = 1.41421356f;
        for (int i = 0; i < dist.Length; i++) dist[i] = snow[i] != 0 ? float.PositiveInfinity : 0f;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = y * w + x;
            float d = dist[i];
            if (x > 0) d = MathF.Min(d, dist[i - 1] + 1f);
            if (y > 0) d = MathF.Min(d, dist[i - w] + 1f);
            if (x > 0 && y > 0) d = MathF.Min(d, dist[i - w - 1] + Diag);
            if (x < w - 1 && y > 0) d = MathF.Min(d, dist[i - w + 1] + Diag);
            dist[i] = d;
        }
        for (int y = h - 1; y >= 0; y--)
        for (int x = w - 1; x >= 0; x--)
        {
            int i = y * w + x;
            float d = dist[i];
            if (x < w - 1) d = MathF.Min(d, dist[i + 1] + 1f);
            if (y < h - 1) d = MathF.Min(d, dist[i + w] + 1f);
            if (x < w - 1 && y < h - 1) d = MathF.Min(d, dist[i + w + 1] + Diag);
            if (x > 0 && y < h - 1) d = MathF.Min(d, dist[i + w - 1] + Diag);
            dist[i] = d;
        }
        int holding = 0;
        for (int i = 0; i < w * h; i++)
        {
            float t = Math.Clamp((dist[i] - 0.5f) / MathF.Max(edgeTexels, 1f), 0f, 1f);
            float share = snow[i] != 0 ? t * t * (3f - 2f * t) : 0f;
            pairs[i] = new GroundTexel { Z = float.IsNegativeInfinity(height[i]) ? floor : height[i], Share = share };
            if (share > 0f) holding++;
        }
        return holding;
    }

    /// <summary>Ring <paramref name="k"/>'s grid: its world origin, its cell and its cells across, and the next finer
    /// ring's rect, which it leaves out (none for the inner one). Each snaps to the next coarser ring's cell, so the
    /// window a ring leaves out is whole quads of it.</summary>
    internal static (Vector4 Grid, Vector4 Hole) Ring(Vector2 focus, int k)
    {
        Vector2 o = RingOrigin(focus, k);
        var grid = new Vector4(o.X, o.Y, CellOf(k), CellsOf(k));
        if (k == 0) return (grid, default);
        Vector2 i = RingOrigin(focus, k - 1);
        float side = CellsOf(k - 1) * CellOf(k - 1);
        return (grid, new Vector4(i.X, i.Y, i.X + side, i.Y + side));
    }

    /// <summary>Ring <paramref name="k"/>'s corner, snapped to the next coarser ring's cell.</summary>
    private static Vector2 RingOrigin(Vector2 focus, int k)
    {
        float half = CellsOf(k) * CellOf(k) * 0.5f, snap = CellOf(Math.Min(k + 1, Rings - 1));
        return new Vector2(MathF.Floor((focus.X - half) / snap) * snap, MathF.Floor((focus.Y - half) / snap) * snap);
    }

    /// <summary>Vertices ring <paramref name="k"/> draws: six a quad.</summary>
    internal static int RingVertices(int k) => CellsOf(k) * CellsOf(k) * 6;

    /// <summary>Where the rings centre: the camera's follow target, else the player.</summary>
    internal static Vector2 Focus => FrameInputs.HasFocus ? new Vector2(FrameInputs.Focus.X, FrameInputs.Focus.Y)
                                                         : new Vector2(AlloyRenderer.PlayerPos.X, AlloyRenderer.PlayerPos.Y);

    /// <summary>The program's locations.</summary>
    internal sealed class Locs
    {
        public int Vp = -1, Grid = -1, Hole = -1, Ring = -1, GroundXf = -1, DepthP = -1, Rim = -1, Viz = -1, Shade = -1, Lit = -1;
        public int Weather = -1, WeatherLook = -1, CoverVp = -1, CoverLayer = -1, SnowLook = -1, SnowLight = -1, SnowPom = -1;
        public int WxEdge = -1, WxRun = -1, WxCache = -1, WxTrackBounds = -1, CoverEsm = -1, WxMapXf = -1, WxMapP = -1, SkyVp = -1, SkyTerm = -1, CubeCount = -1;
        public AlloyRenderer.FeatLoc Feat;
    }

    /// <summary>The locations of the program whose names are being resolved.</summary>
    internal static void Locate(Locs l)
    {
        l.Vp = LooseBlock.Loc("uVP"); l.Grid = LooseBlock.Loc("uSnowGrid"); l.Hole = LooseBlock.Loc("uSnowHole"); l.Ring = LooseBlock.Loc("uSnowRing");
        l.GroundXf = LooseBlock.Loc("uSnowGroundXf"); l.DepthP = LooseBlock.Loc("uSnowDepthP"); l.Rim = LooseBlock.Loc("uSnowRim");
        l.Viz = LooseBlock.Loc("uViz"); l.Shade = LooseBlock.Loc("uShade"); l.Lit = LooseBlock.Loc("uLit");
        l.Weather = LooseBlock.Loc("uWeather"); l.WeatherLook = LooseBlock.Loc("uWeatherLook");
        l.CoverVp = LooseBlock.Loc("uCoverVp"); l.CoverLayer = LooseBlock.Loc("uCoverLayer");
        l.SnowLook = LooseBlock.Loc("uSnowLook"); l.SnowLight = LooseBlock.Loc("uSnowLight"); l.SnowPom = LooseBlock.Loc("uSnowPom");
        l.WxEdge = LooseBlock.Loc("uWxEdge"); l.WxRun = LooseBlock.Loc("uWxRun"); l.WxCache = LooseBlock.Loc("uWxCache"); l.WxTrackBounds = LooseBlock.Loc("uTrackBounds");
        l.CoverEsm = LooseBlock.Loc("uCoverEsmP"); l.WxMapXf = LooseBlock.Loc("uWxMapXf"); l.WxMapP = LooseBlock.Loc("uWxMapP");
        l.SkyVp = LooseBlock.Loc("uSkyVp"); l.SkyTerm = LooseBlock.Loc("uSkyTerm"); l.CubeCount = LooseBlock.Loc("uLocalCubes");
        l.Feat = Programs.FeatLocs();
    }

    /// <summary>One ring's terms into the open capture: the camera and the shared lit terms (the pass block is staged
    /// inside), the weather's, the map's and the ring's own.</summary>
    internal static void Terms(Locs l, Matrix4x4* vp, int* viewport, float near, float far, bool lightingOn, int ring, float shade)
    {
        LooseBlock.Set(l.Vp, *vp);
        LooseBlock.Set(l.Viz, AlloyRenderer._lightViz);
        LooseBlock.Set(l.Shade, shade);
        LooseBlock.Set(l.Lit, lightingOn ? 1 : 0);
        AlloyRenderer.UploadFeatureTerms(l.Feat, viewport);
        AlloyRenderer.BindPass(l.CubeCount, viewport, near, far);
        Weather.UploadLit(l.Weather, l.WeatherLook, l.CoverVp, l.CoverLayer, l.SnowLook, l.SnowLight, l.SnowPom, l.WxEdge, l.WxRun, l.WxCache, l.WxTrackBounds, false);
        Weather.BindEsm(l.CoverEsm, false);
        Weather.UploadMap(l.WxMapXf, l.WxMapP, false);
        SkyView.UploadLit(l.SkyVp, l.SkyTerm, capturing: false);
        SnowLayerState s = _s;
        LooseBlock.Set(l.GroundXf, s.OriginX, s.OriginY, GroundTexelsPerM, s.W > 0 ? 1f : 0f);
        LooseBlock.Set(l.DepthP, Depth, CarveShare, RimShare, MinLayerM);
        LooseBlock.Set(l.Rim, RimM, BankM, 0f, 0f);
        (Vector4 grid, Vector4 hole) = Ring(Focus, ring);
        LooseBlock.Set(l.Grid, grid);
        LooseBlock.Set(l.Hole, hole);
        int next = Math.Min(ring + 1, Rings - 1);
        LooseBlock.Set(l.Ring, Carves(ring) ? 1f : 0f, CellOf(next), Carves(next) ? 1f : 0f, 0f);
    }

    /// <summary>The live line, once a session.</summary>
    internal static void SayLive(string how)
    {
        if (_s.Said) return;
        _s.Said = true;
        _s.Log?.Always($"SnowLayer: LIVE -- {how}; depth {Depth * 100f:F0} cm of {K.StandDepthCm.V:F0}");
    }

    /// <summary>The stats clause for the weather line.</summary>
    internal static string Stats() => (_s.W == 0 ? "snow layer: no ground map" :
        $"snow layer {(Wanted ? $"{Depth * 100f:F0} cm" : "idle")} over a {_s.W}x{_s.H} ground map ({_s.Snowable} texels hold snow)")
        + ServerStats();

    /// <summary>What the server holds: its slot, the raw value there and the depth drawn from it, so a stale value shows.</summary>
    private static string ServerStats() => K.ServerSlot is not { V: > 0 } s ? ", server depth: no slot (local snow)"
        : $", server slot {s.V} = {(AlloyRenderer.ScriptableInt(s.V) is int v ? $"{v} cm" : "unresolved")}, drawn {_fill.ServerM * 100f:F1} cm"
          + $", {(Stopwatch.GetTimestamp() - _fill.SnapTicks) / (float)Stopwatch.Frequency:F0} s since arrival";

    /// <summary>The self-check map's texel at column <paramref name="x"/>, row <paramref name="y"/>.</summary>
    private static int Texel(int x, int y) => y * CheckSide + x;
    private static int Texel(int x, int y, int w) => y * w + x;
    private const int CheckSide = 40;

    /// <summary>Off-device: the raster takes a face's plane where it is highest and keeps to its cell, the settle fills
    /// empty texels and thins the depth toward ground snow does not lie on, and the rings tile. Oracles: the
    /// heights, shares and rects written out by hand.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "SnowLayer.SelfCheck");
        const int W = CheckSide, Hh = CheckSide;
        var height = new float[W * Hh];
        var snow = new byte[W * Hh];
        Array.Fill(height, float.NegativeInfinity);
        var cell = new Vector4(0f, 0f, 10f, 10f);
        // a ramp from z 0 at x 0 to z 1 at x 10, snow on it
        Raster(height, snow, W, Hh, 0f, 0f, 4f, [new(0f, 0f, 0f), new(10f, 0f, 1f), new(10f, 10f, 1f)], true, cell);
        Raster(height, snow, W, Hh, 0f, 0f, 4f, [new(0f, 0f, 0f), new(10f, 10f, 1f), new(0f, 10f, 0f)], true, cell);
        int mid = 20 * W + 20;
        check.Expect(MathF.Abs(height[mid] - (20.5f / 4f) / 10f) < 1e-4f && snow[mid] == 1, $"a texel takes its face's plane ({height[mid]:F4})");
        // a stone slab 0.5 m above the left half, no snow
        Raster(height, snow, W, Hh, 0f, 0f, 4f, [new(0f, 0f, 0.5f), new(5f, 0f, 0.5f), new(5f, 10f, 0.5f)], false, cell);
        int under = 2 * W + 18;
        check.Expect(MathF.Abs(height[under] - 0.5f) < 1e-4f && snow[under] == 0, "a higher face takes the texel, and its no-snow with it");
        // a face reaching past its cell paints none of the next one
        Raster(height, snow, W, Hh, 0f, 0f, 4f, [new(0f, 0f, 9f), new(10f, 0f, 9f), new(0f, 10f, 9f)], true, new Vector4(0f, 0f, 2f, 2f));
        check.Expect(height[Texel(12, 3)] < 9f && height[Texel(3, 3)] == 9f, "a face is clipped to its walkmesh cell");
        var pairs = new GroundTexel[W * Hh];
        var hole = new float[W * Hh];
        var none = new byte[W * Hh];
        Array.Fill(hole, float.NegativeInfinity);
        hole[0] = 2f;
        Settle(hole, none, W, Hh, 3f, pairs);
        check.Expect(pairs[Texel(5, 5)].Z == 2f, "an empty texel takes a neighbour's height, never minus infinity");
        var flat = new float[W * Hh];
        var lies = new byte[W * Hh];
        Array.Fill(lies, (byte)1);
        lies[Texel(20, 20)] = 0;
        Settle(flat, lies, W, Hh, 3f, pairs);
        float at0 = pairs[Texel(20, 20)].Share, at1 = pairs[Texel(21, 20)].Share, at2 = pairs[Texel(22, 20)].Share, far = pairs[Texel(30, 20)].Share;
        check.Expect(at0 == 0f && at1 > 0f && at1 < at2 && at2 < 1f && far == 1f,
            $"the depth thins toward ground snow does not lie on ({at0:F2} {at1:F2} {at2:F2} {far:F2})");
        const int LW = 9;
        var walk = new float[LW * LW];
        var shown = new float[LW * LW];
        Array.Fill(walk, 1f);
        Array.Fill(shown, 0.5f);
        int hump = Texel(4, 4, LW);
        shown[hump] = 1.3f;                          // one hump a little over the walkmesh
        shown[0] = 1f + TileRiseM + 0.1f;            // a wall top, far over it
        Lift(walk, shown, LW, LW);
        int next = Texel(5, 4, LW), edge = Texel(8, 4, LW);
        float crest = walk[hump], beside = walk[next], away = walk[edge];
        check.Expect(crest > 1.15f && beside > 1f && beside < crest && away == 1f && walk[0] == 1f,
            $"a hump lifts the snow and its slope fades out over texels, not in one step; a wall top lifts nothing ({crest:F3} {beside:F3} {away:F3})");
        var at = new Vector2(103.3f, 51.7f);
        for (int k = 1; k < Rings; k++)
        {
            (Vector4 fine, _) = Ring(at, k - 1);
            (Vector4 g, Vector4 h) = Ring(at, k);
            float c = CellOf(k);
            check.Expect(fine.X == h.X && fine.Y == h.Y && MathF.Abs(h.Z - h.X - CellsOf(k - 1) * CellOf(k - 1)) < 1e-4f
                         && MathF.Abs((h.X - g.X) / c - MathF.Round((h.X - g.X) / c)) < 1e-3f
                         && MathF.Abs((h.Z - h.X) / c - MathF.Round((h.Z - h.X) / c)) < 1e-3f
                         && h.X > g.X && h.Z < g.X + CellsOf(k) * c,
                $"ring {k} leaves out ring {k - 1} as whole quads of its own, inside its own side");
        }
        check.Expect((SnowSurfaces & (1UL << 19)) != 0 && (SnowSurfaces & (1UL << 3)) != 0 && (SnowSurfaces & (1UL << 1)) != 0
                     && (SnowSurfaces & (1UL << 6)) == 0 && (SnowSurfaces & (1UL << 17)) == 0 && (SnowSurfaces & (1UL << 7)) == 0,
            "snow lies on snow, grass and dirt, never on water, deep water or nonwalkable ground");
        float kept = _fill.Fill;
        _fill.Fill = 0f;
        Accumulate(60f, true, 1f, 1f / 900f, false);
        check.Expect(_fill.Fill > 0f && _fill.Fill < 0.25f, $"a minute of snowfall builds a fraction of the depth, not all of it ({_fill.Fill:F3})");
        Accumulate(0.1f, true, 1f, 1f / 900f, true);
        check.Expect(_fill.Fill == 1f, "snow already falling at the area edge arrives at full depth");
        Accumulate(1000f, false, 0f, 1f / 900f, false);
        check.Expect(_fill.Fill == 0f, "the layer melts away once the snow stops");
        _fill.Fill = kept;
        float keptM = _fill.ServerM;
        long keptSnap = _fill.SnapTicks, t0 = Stopwatch.GetTimestamp();
        _fill.SnapTicks = t0;
        FollowServer(0.1f, 12f, t0);
        check.Expect(MathF.Abs(_fill.ServerM - 0.12f) < 1e-6f, "the server's depth is there at once when the player enters");
        FollowServer(0.1f, 0f, t0 + (long)(Stopwatch.Frequency * (ServerSnapSec - 10f)));
        check.Expect(_fill.ServerM == 0f, "a server depth that lands after the load still snaps: the last area's snow does not linger");
        FollowServer(0.1f, 12f, t0);
        long later = t0 + (long)(Stopwatch.Frequency * (ServerSnapSec + 1f));
        FollowServer(1f, 13f, later);
        check.Expect(_fill.ServerM > 0.12f && _fill.ServerM < 0.13f, "a centimetre more snow builds over seconds, not in a frame");
        FollowServer(100f, 13f, later);
        check.Expect(MathF.Abs(_fill.ServerM - 0.13f) < 1e-6f, "the drawn depth settles on the server's and does not overshoot it");
        _fill.ServerM = keptM; _fill.SnapTicks = keptSnap;
        log.Info(check.Ok ? "SnowLayer.SelfCheck: passed" : "SnowLayer.SelfCheck: FAILED");
    }
}
