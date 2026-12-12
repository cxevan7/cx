using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CX.Alloy;
using CX.Alloy.Db;
using CX.Alloy.Mdl;
using CX.Framework;

namespace CX.Services.Plugins.Host;

/// <summary>sdk/services/cx_snow.h <c>CxSnowTri</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CxSnowTri
{
    public Vector3 A, B, C;
    public int Surface, CellX, CellY;
}

/// <summary>sdk/services/cx_snow.h <c>CxSnowCell</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CxSnowCell
{
    public int X, Y;
}

/// <summary>sdk/services/cx_snow.h <c>CxSnowStrideCtx</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CxSnowStrideCtx
{
    public uint Id;
    public int Open, Printable;
    public float X, Y, Now, Wide, Span, FocusX, FocusY, TexelsPerM;
}

/// <summary>sdk/services/cx_snow.h <c>CxSnowService</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CxSnowTable
{
    public uint Version, Size;
    public delegate* unmanaged[Cdecl]<float, void> SetDepth;
    public delegate* unmanaged[Cdecl]<float, void> SetGrassBuried;
    public delegate* unmanaged[Cdecl]<int, delegate* unmanaged[Cdecl]<void*, float, float, float>, void*, int> Provide;
    public delegate* unmanaged[Cdecl]<float> Depth;
    public delegate* unmanaged[Cdecl]<float, float, float> DepthAt;
    public delegate* unmanaged[Cdecl]<long> GroundSerial;
    public delegate* unmanaged[Cdecl]<uint> GroundScene;
    public delegate* unmanaged[Cdecl]<float> GroundCell;
    public delegate* unmanaged[Cdecl]<CxSnowCell*, int, int> GroundCells;
    public delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, CxSnowTri*, void>, int> WalkFaces;
    public delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, CxSnowTri*, void>, int> TileTris;
    public delegate* unmanaged[Cdecl]<float*, void> Focus;
    public delegate* unmanaged[Cdecl]<int, int, float, float, float, float, int> TrackPress;
    public delegate* unmanaged[Cdecl]<float, float, float, float, float, float, void> TrackBounds;
}

/// <summary>The <c>cx.snow</c> service: the depth of lying snow other systems read (set by a plugin), the ground a
/// layer of it stands on (the walkmesh cells and the drawn tiles), and the footprint field a wading body ploughs,
/// with the <see cref="Stride"/> point fired at each new footfall.</summary>
internal sealed unsafe class SnowHost : IPluginHostService
{
    public string Name => "cx.snow";
    public uint Version => 1;

    private sealed class SnowHostState
    {
        public int Stride = -1;
        public float Depth, GrassBuried;
        public delegate* unmanaged[Cdecl]<void*, float, float, float> DepthFn;
        public void* DepthUser;
        public string DepthPlugin = "";
        public readonly List<(int Part, int Cx, int Cy)> Owners = [];
        public CxSnowTable* Table;
    }

    private static readonly SnowHostState _s = new();

    /// <summary>cx.snow.stride's id; -1 until the services are prepared.</summary>
    internal static int Stride => _s.Stride;
    /// <summary>The depth the layer draws at now, metres; 0 while no plugin sets it.</summary>
    internal static float Depth => _s.Depth;
    /// <summary>The share of the grass the layer has buried, 0..1.</summary>
    internal static float GrassBuried => _s.GrassBuried;

    /// <summary>Snow standing over (<paramref name="x"/>, <paramref name="y"/>), metres: the providing plugin's answer, or 0.</summary>
    internal static float DepthAt(float x, float y) => _s.DepthFn == null ? 0f : _s.DepthFn(_s.DepthUser, x, y);

    public void Prepare(HookService hooks, ExtenderLog log)
    {
        _s.Stride = HookPoints.DeclareHost("cx.snow.stride");
        CommandRegistry.Global.Register("/snowtop", "List the tile triangles over the focus (or /snowtop x y), highest first, and whether cx.snow hands each over",
            args => { string r = TopReport(args); log.Info(r); return r; });
    }

    /// <summary>Does a part of draw class <paramref name="cls"/> stand as a surface: opaque or alpha-tested. A blended part
    /// (foliage cards, mostly clear), an additive glow or water is no surface to hang from or lift snow onto.</summary>
    internal static bool Solid(int cls) => cls is (int)AlloyClass.Opaque or (int)AlloyClass.Cutout;

    /// <summary>/snowtop: every tile triangle of the walk scene over a point, highest first, with its model, node and the
    /// flags <see cref="TileTris"/> filters on. Cold: a diagnostic.</summary>
    internal static string TopReport(string args)
    {
        Vector2 at = FocusNow;
        string[] w = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (w.Length == 2 && float.TryParse(w[0], System.Globalization.CultureInfo.InvariantCulture, out float x)
            && float.TryParse(w[1], System.Globalization.CultureInfo.InvariantCulture, out float y)) at = new Vector2(x, y);
        uint scene = WalkCells.Scene;
        var hits = new List<(float Z, string Say)>();
        for (int o = 0; o < SceneDb.MaxObjects; o++)
        {
            if (!SceneDb.Objects.LiveAt(o) || (SceneDb.ObjFlags[o] & ObjFlag.Tile) == 0 || SceneDb.ObjScene[o].Value != scene) continue;
            int first = SceneDb.ObjPartFirst[o], count = SceneDb.ObjPartCount[o];
            for (int p = first; p < first + count; p++)
            {
                ModelDef? m = SceneDb.PartModel[p];
                int node = SceneDb.PartNode[p];
                if (m == null || (uint)node >= (uint)m.Nodes.Length) continue;
                NodeDef nd = m.Nodes[node];
                if (nd.Kind != NodeKind.TriMesh || nd.Mesh is not { } mesh) continue;
                Matrix4x4 world = SceneDb.PartWorld[p];
                uint[] ix = mesh.Indices;
                uint n = (uint)mesh.Positions.Length;
                float best = float.NegativeInfinity;
                for (int k = 0; k + 2 < ix.Length; k += 3)
                {
                    if (ix[k] >= n || ix[k + 1] >= n || ix[k + 2] >= n) continue;
                    Vector3 a = Vector3.Transform(mesh.Positions[ix[k]], world), b = Vector3.Transform(mesh.Positions[ix[k + 1]], world);
                    Vector3 c = Vector3.Transform(mesh.Positions[ix[k + 2]], world);
                    float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
                    if (MathF.Abs(area) < 1e-8f) continue;
                    float wa = ((b.X - at.X) * (c.Y - at.Y) - (c.X - at.X) * (b.Y - at.Y)) / area;
                    float wb = ((c.X - at.X) * (a.Y - at.Y) - (a.X - at.X) * (c.Y - at.Y)) / area;
                    if (wa < 0f || wb < 0f || wa + wb > 1f) continue;
                    best = MathF.Max(best, wa * a.Z + wb * b.Z + (1f - wa - wb) * c.Z);
                }
                if (float.IsNegativeInfinity(best)) continue;
                int r = SceneDb.PartRecipe[p];
                bool kept = mesh.Render && SceneDb.PartEnabled[p] && SceneDb.PartMtl[p].Render && SceneDb.PartMtl[p].TileFade is not (1 or 2)
                            && !(r >= 0 && !Solid(DrawRecipe.Cls(r)));
                hits.Add((best, $"{best:F2} {m.Name}/{nd.Name} render {(mesh.Render ? 1 : 0)}{(SceneDb.PartMtl[p].Render ? 1 : 0)} enabled {(SceneDb.PartEnabled[p] ? 1 : 0)} "
                               + $"tilefade {SceneDb.PartMtl[p].TileFade} fade {SceneDb.PartFade[p]:F1} alpha {SceneDb.PartAlpha[p]:F1} class {(r >= 0 ? ((AlloyClass)DrawRecipe.Cls(r)).ToString() : "none")} "
                               + (kept ? "HANDED" : "left out")));
            }
        }
        hits.Sort((l, r) => r.Z.CompareTo(l.Z));
        return $"snowtop at ({at.X:F2}, {at.Y:F2}): " + (hits.Count == 0 ? "no tile triangle" : string.Join(" | ", hits.ConvertAll(h => h.Say).GetRange(0, Math.Min(6, hits.Count))));
    }

    public void* Table(string pluginId)
    {
        if (_s.Table != null) return _s.Table;
        var t = (CxSnowTable*)NativeMemory.AllocZeroed((nuint)sizeof(CxSnowTable));
        t->Version = Version;
        t->Size = (uint)sizeof(CxSnowTable);
        t->SetDepth = &HSetDepth;
        t->SetGrassBuried = &HSetGrassBuried;
        t->Provide = &HProvide;
        t->Depth = &HDepth;
        t->DepthAt = &HDepthAt;
        t->GroundSerial = &HGroundSerial;
        t->GroundScene = &HGroundScene;
        t->GroundCell = &HGroundCell;
        t->GroundCells = &HGroundCells;
        t->WalkFaces = &HWalkFaces;
        t->TileTris = &HTileTris;
        t->Focus = &HFocus;
        t->TrackPress = &HTrackPress;
        t->TrackBounds = &HTrackBounds;
        _s.Table = t;
        return t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HSetDepth(float m) => _s.Depth = float.IsFinite(m) ? MathF.Max(m, 0f) : 0f;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HSetGrassBuried(float share) => _s.GrassBuried = float.IsFinite(share) ? Math.Clamp(share, 0f, 1f) : 0f;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HProvide(int self, delegate* unmanaged[Cdecl]<void*, float, float, float> fn, void* user)
    {
        string id = NativeHost.InitializingId(self);
        if (id.Length == 0 || fn == null) return -1;
        if (_s.DepthFn != null && _s.DepthPlugin != id) return -4;   // one provider
        _s.DepthFn = fn;
        _s.DepthUser = user;
        _s.DepthPlugin = id;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float HDepth() => _s.Depth;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float HDepthAt(float x, float y) => DepthAt(x, y);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long HGroundSerial() => WalkCells.Serial;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint HGroundScene() => WalkCells.Scene;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float HGroundCell() => TileBuild.TileSize;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HGroundCells(CxSnowCell* cells, int cap)
    {
        WalkCells.Owners(_s.Owners);
        if (cells != null)
            for (int i = 0; i < Math.Min(_s.Owners.Count, cap); i++) cells[i] = new CxSnowCell { X = _s.Owners[i].Cx, Y = _s.Owners[i].Cy };
        return _s.Owners.Count;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HWalkFaces(void* user, delegate* unmanaged[Cdecl]<void*, CxSnowTri*, void> fn) => fn == null ? 0 : WalkFaces(user, fn);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HTileTris(void* user, delegate* unmanaged[Cdecl]<void*, CxSnowTri*, void> fn) => fn == null ? 0 : TileTris(user, fn);

    /// <summary>Each live walkmesh cell's own faces (the part the engine tests there), world space, with the cell. Cold.</summary>
    internal static int WalkFaces(void* user, delegate* unmanaged[Cdecl]<void*, CxSnowTri*, void> fn)
    {
        WalkCells.Owners(_s.Owners);
        int faces = 0;
        CxSnowTri tri = default;
        foreach (var o in _s.Owners)
        {
            ModelDef? m = SceneDb.PartModel[o.Part];
            int node = SceneDb.PartNode[o.Part];
            if (m == null || (uint)node >= (uint)m.Nodes.Length || m.Nodes[node].Mesh is not { } mesh) continue;
            Matrix4x4 world = SceneDb.PartWorld[o.Part];
            int n = mesh.Positions.Length;
            foreach (FaceDef f in mesh.Faces)
            {
                if ((uint)f.V0 >= (uint)n || (uint)f.V1 >= (uint)n || (uint)f.V2 >= (uint)n) continue;
                tri.A = Vector3.Transform(mesh.Positions[f.V0], world);
                tri.B = Vector3.Transform(mesh.Positions[f.V1], world);
                tri.C = Vector3.Transform(mesh.Positions[f.V2], world);
                tri.Surface = f.Surface;
                tri.CellX = o.Cx;
                tri.CellY = o.Cy;
                fn(user, &tri);
                faces++;
            }
        }
        return faces;
    }

    /// <summary>Every drawn triangle of the walk scene's tiles, world space, less what the engine hides, tilefade parts and what is not solid (blended, additive, water). Cold:
    /// once per area.</summary>
    internal static int TileTris(void* user, delegate* unmanaged[Cdecl]<void*, CxSnowTri*, void> fn)
    {
        uint scene = WalkCells.Scene;
        int tris = 0;
        CxSnowTri tri = default;
        tri.Surface = tri.CellX = tri.CellY = -1;
        for (int o = 0; o < SceneDb.MaxObjects; o++)
        {
            if (!SceneDb.Objects.LiveAt(o) || (SceneDb.ObjFlags[o] & ObjFlag.Tile) == 0 || SceneDb.ObjScene[o].Value != scene) continue;
            int first = SceneDb.ObjPartFirst[o], count = SceneDb.ObjPartCount[o];
            for (int p = first; p < first + count; p++)
            {
                ModelDef? m = SceneDb.PartModel[p];
                int node = SceneDb.PartNode[p];
                if (m == null || (uint)node >= (uint)m.Nodes.Length) continue;
                NodeDef nd = m.Nodes[node];
                if (nd.Kind != NodeKind.TriMesh || nd.Mesh is not { Render: true } mesh) continue;
                // what the engine hid (a disabled node, a material that does not render) or water draws as no surface
                if (!SceneDb.PartEnabled[p] || !SceneDb.PartMtl[p].Render) continue;
                // tilefade 1 (a part that fades when it blocks the camera) and 2 (its cap) vanish when you come near: no surface to hang from
                if (SceneDb.PartMtl[p].TileFade is 1 or 2) continue;
                if (SceneDb.PartRecipe[p] is int r and >= 0 && !Solid(DrawRecipe.Cls(r))) continue;
                Matrix4x4 world = SceneDb.PartWorld[p];
                uint[] ix = mesh.Indices;
                uint n = (uint)mesh.Positions.Length;
                for (int k = 0; k + 2 < ix.Length; k += 3)
                {
                    if (ix[k] >= n || ix[k + 1] >= n || ix[k + 2] >= n) continue;
                    tri.A = Vector3.Transform(mesh.Positions[ix[k]], world);
                    tri.B = Vector3.Transform(mesh.Positions[ix[k + 1]], world);
                    tri.C = Vector3.Transform(mesh.Positions[ix[k + 2]], world);
                    fn(user, &tri);
                    tris++;
                }
            }
        }
        return tris;
    }

    /// <summary>The camera's follow target, else the player.</summary>
    internal static Vector2 FocusNow => FrameInputs.HasFocus ? new Vector2(FrameInputs.Focus.X, FrameInputs.Focus.Y)
                                                             : new Vector2(AlloyRenderer.PlayerPos.X, AlloyRenderer.PlayerPos.Y);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HFocus(float* xy)
    {
        if (xy == null) return;
        Vector2 f = FocusNow;
        xy[0] = f.X;
        xy[1] = f.Y;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HTrackPress(int gx, int gy, float depth, float now, float fx, float fy)
        => float.IsFinite(depth) && Weather.PluginPress(gx, gy, Math.Clamp(depth, 0f, 1f), now, new Vector2(fx, fy)) ? 1 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HTrackBounds(float ax, float ay, float bx, float by, float pad, float now)
        => Weather.PluginTrackBounds(new Vector2(ax, ay), new Vector2(bx, by), pad, now);

    /// <summary>For the self-check: drops what it set and the provider it registered.</summary>
    internal static void ForgetSelfCheck()
    {
        _s.Depth = _s.GrassBuried = 0f;
        if (_s.DepthPlugin != "selfcheck") return;
        _s.DepthFn = null;
        _s.DepthUser = null;
        _s.DepthPlugin = "";
    }
}
