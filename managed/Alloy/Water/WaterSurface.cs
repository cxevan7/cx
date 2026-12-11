using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Alloy.Db;
using CX.Alloy.Mdl;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>The area's water surface map the water stage reads as <c>uWaterSurf</c> (cx_water_grid.glsl): per 0.5 m
/// texel the water's height, its key, metres to the nearest shore and that shore's sand share, and beside it in the
/// same image (the right half of each row) the way the water moves (<see cref="Flow"/>). Area-fixed, rebuilt
/// cold when the area's water or walkmesh changes; the per-frame path is a few integer compares and allocates nothing.</summary>
internal static class WaterSurface
{
    /// <summary>Texels a metre.</summary>
    internal const float TexelsPerM = 2f;

    /// <summary>Texels a side at most: 32 tiles of 10 m.</summary>
    internal const int MaxSide = 640;

    /// <summary>Tiles a side of the largest area.</summary>
    private const int MaxTiles = 32;

    /// <summary>Texels the surface height reaches past the shore, so a grid vertex just over it keeps a sane height.</summary>
    internal const int DilateTexels = 4;

    /// <summary>The farthest shore distance the map holds, metres.</summary>
    internal const float MaxShoreM = 32f;

    /// <summary>Ground this far over a water texel hides it: the shore is where the ground breaks the surface.</summary>
    internal const float CoverM = 0.02f;

    /// <summary>Ground higher over the water than this is a deck the water runs under, not a bank.</summary>
    internal const float DeckM = 2.5f;

    /// <summary>The least |n.z| share of a water triangle's normal that counts as surface; a waterfall's sheet is steeper.</summary>
    internal const float Level = 0.7f;

    /// <summary>surfacemat.2da's Sand row (stock numbering, as <see cref="Weather.DrySurfaces"/> reads it). ponytail:
    /// a server that renumbers surfacemat.2da moves it; read the <c>Label</c> column if one ever does.</summary>
    internal const int SandSurface = 20;

    /// <summary>Most keys one map holds: the plugin copy carries a key in a byte.</summary>
    internal const int MaxKeys = 255;

    /// <summary>Ticks between looks at the scene: a part's class is known only once its textures land.</summary>
    private const int LookEvery = 30;

    /// <summary>Most falls the map lists, the widest kept.</summary>
    internal const int MaxFalls = 16;

    /// <summary>Highest a falling sheet's foot may hang over the pool surface, metres.</summary>
    internal const float FallAboveM = 2f;

    /// <summary>Farthest a foot may land from a water texel, metres.</summary>
    internal const float FallReachM = 1f;

    /// <summary>Falls whose feet come nearer than this are one fall, metres.</summary>
    internal const float FallMergeM = 2f;

    /// <summary>A sheet this wide splashes at full strength, metres.</summary>
    internal const float FallFullM = 3f;

    /// <summary>A narrower foot is a sliver, not a sheet, metres.</summary>
    internal const float FallMinM = 0.25f;

    /// <summary>Vertices this close above a triangle's lowest are on its foot, metres.</summary>
    internal const float FootTolM = 0.1f;

    /// <summary>How far under the pool a splash emitter may sit, metres (tilesets sink a splash set into the pool);
    /// above it, its particles must fall to it.</summary>
    internal const float SplashBelowM = 2f;

    /// <summary>The most emitters a rebuild says it passed over by a pool, and why.</summary>
    private const int SplashSaidMax = 16;

    /// <summary>How far round an emitter its pool is looked for, and how near the traced landing the water must be, metres.</summary>
    internal const float SplashSeekM = 12f, SplashLandM = 1f;

    /// <summary>The engine's gravity on a particle of mass 1, m/s^2 (EmitterSim: <c>mass * -9.81</c>).</summary>
    internal const float ParticleG = 9.81f;

    /// <summary>The width a splash emitter stands for: it has no sheet to measure, so a middling splash.</summary>
    internal const float SplashWidthM = 1.5f;

    /// <summary>A falling sheet's foot: the xy segment its lowest vertices span, their height, the sheet's top and
    /// the width it splashes with.</summary>
    internal struct FallFoot
    {
        public Vector2 A, B;
        public float Z, Top, Width;
    }

    /// <summary>One fall being gathered: its foot's xy extent, width and landing texel (centre xy, surface z).</summary>
    internal struct Fall
    {
        public Vector2 A, B;
        public float Width;
        public Vector3 Land;
    }

    private sealed class WaterSurfaceState
    {
        public uint Scene;
        public int Ticks = LookEvery;
        /// <summary>What the last look saw: the water parts' fingerprint, the walkmesh serial and the area's tile extent.</summary>
        public ulong WaterHash;
        public long WalkSerial = -1;
        public int AreaW = -1, AreaH = -1;
        public bool Ready;
        public int Side;
        public float OriginX, OriginY;
        public long Serial;
        public float[] Z = [];
        public int[] Key = [];
        public Vector4[] Packed = [];
        public readonly List<TexId> Keys = [];
        public readonly List<(int Part, int Cx, int Cy)> Owners = [];
        /// <summary>The water parts' steep feet, held until the map's keys are whole.</summary>
        public readonly List<FallFoot> Feet = [];
        public readonly List<Fall> Gather = [];
        public readonly Vector4[] Falls = new Vector4[MaxFalls];
        public int FallCount;
    }

    /// <summary>The map's Vulkan image on one device, replaced whole with the device.</summary>
    private sealed class WaterSurfaceVkState
    {
        public VkBackend? Dev;
        public ImageId Img;
        public SamplerId Nearest;
        public int Side;
        public long Uploaded = -1;
        /// <summary>The rebuild whose upload was last tried: a refused one is not retried every frame.</summary>
        public long Tried = -1;
    }

    private static WaterSurfaceState _s = new();
    private static WaterSurfaceVkState _vk = new();

    /// <summary>The map holds water for the area this frame.</summary>
    internal static bool Ready => _s.Ready;

    /// <summary>Texels a side of the square map (0 before the first build).</summary>
    internal static int Side => _s.Side;

    /// <summary>The map's lower-left corner, world metres: the area's own corner.</summary>
    internal static float OriginX => _s.OriginX;
    internal static float OriginY => _s.OriginY;

    /// <summary>Bumped on every rebuild, the empty ones included.</summary>
    internal static long Serial => _s.Serial;

    /// <summary><c>uWaveMap</c>: the corner, texels a metre, and 1 when the map is built and uploaded on the device
    /// <see cref="VkImage"/> last answered for. Call after <see cref="VkImage"/> in the frame.</summary>
    internal static Vector4 MapUniform()
        => new(_s.OriginX, _s.OriginY, TexelsPerM, _s.Ready && _vk.Uploaded == _s.Serial && !_vk.Img.IsNull ? 1f : 0f);

    /// <summary>The key at world xy: 1-based into the water's texture table, 0 for no water or off the map.</summary>
    internal static int KeyAt(float x, float y)
    {
        WaterSurfaceState s = _s;
        if (!s.Ready) return 0;
        int i = (int)MathF.Floor((x - s.OriginX) * TexelsPerM), j = (int)MathF.Floor((y - s.OriginY) * TexelsPerM);
        return (uint)i < (uint)s.Side && (uint)j < (uint)s.Side ? s.Key[j * s.Side + i] : 0;
    }

    /// <summary>The flow at world xy: xy its movement (m/s), z the channel's width (m), w how much it is a channel;
    /// false (and zero) off the map or before it is built.</summary>
    internal static bool FlowAt(float x, float y, out Vector4 flow)
    {
        WaterSurfaceState s = _s;
        flow = default;
        if (!s.Ready) return false;
        int i = (int)MathF.Floor((x - s.OriginX) * TexelsPerM), j = (int)MathF.Floor((y - s.OriginY) * TexelsPerM);
        if ((uint)i >= (uint)s.Side || (uint)j >= (uint)s.Side) return false;
        flow = s.Packed[TexelIndex(s.Side + i, j, 2 * s.Side)];
        return true;
    }

    /// <summary>The registry id of key <paramref name="key"/>'s diffuse (<see cref="SceneDb.PartTex(int,int)"/> slot 0); null off the table.</summary>
    internal static TexId TexIdOfKey(int key)
        => key >= 1 && key <= _s.Keys.Count ? _s.Keys[key - 1] : default;

    /// <summary>Key <paramref name="key"/>'s diffuse as a water batch's <c>_gTex[g]</c> holds it: the owned name
    /// <see cref="TexRegistry.TryDrawable"/> resolves now, or the white texel's name while none has landed, as the
    /// stage does; 0 off the table.</summary>
    internal static int TexOfKey(int key)
    {
        TexId id = TexIdOfKey(key);
        if (id.IsNull) return 0;
        TexRegistry.TryDrawable(id, out uint name, out _);
        return name != 0 ? (int)name : OwnedTextures.WhiteName;
    }

    /// <summary>Cold, for the cx.water plugin service: copy the map's surface height (NaN where no water) and key per
    /// texel, row-major from the corner. Returns the side, 0 when the map is not ready or a span is shorter than Side*Side.</summary>
    internal static int CopyCover(Span<float> zOut, Span<byte> keyOut, out float originX, out float originY, out float texelsPerM)
    {
        WaterSurfaceState s = _s;
        originX = s.OriginX; originY = s.OriginY; texelsPerM = TexelsPerM;
        int n = s.Side * s.Side;
        if (!s.Ready || zOut.Length < n || keyOut.Length < n) return 0;
        for (int i = 0; i < n; i++)
        {
            int k = s.Key[i];
            zOut[i] = k > 0 ? s.Z[i] : float.NaN;
            keyOut[i] = (byte)k;
        }
        return s.Side;
    }

    /// <summary>Copy the falls: x, y = landing point (world m), z = the pool surface height there, w = strength
    /// 0..1 (from the falling sheet's width, 1 at <see cref="FallFullM"/> or wider). Returns the count. Allocates nothing.</summary>
    /// <summary>Texel (x, y)'s place in a row-major map <paramref name="side"/> wide.</summary>
    internal static int TexelIndex(int x, int y, int side) => y * side + x;

    /// <summary>The falls this map holds, for <see cref="FallAt"/>.</summary>
    internal static int FallCount => _s.Ready ? _s.FallCount : 0;

    /// <summary>Fall <paramref name="i"/> (below <see cref="FallCount"/>), as <see cref="CopyFalls"/> lays it.</summary>
    internal static Vector4 FallAt(int i) => _s.Falls[i];

    /// <summary>Texel <paramref name="i"/> of the map as <see cref="CopyCover"/> lays it: the surface height (NaN where
    /// no water) and the key. <paramref name="i"/> below Side*Side of a ready map.</summary>
    internal static float CoverZ(int i, out byte key)
    {
        int k = _s.Key[i];
        key = (byte)k;
        return k > 0 ? _s.Z[i] : float.NaN;
    }

    internal static int CopyFalls(Span<Vector4> into)
    {
        WaterSurfaceState s = _s;
        if (!s.Ready) return 0;
        int n = Math.Min(s.FallCount, into.Length);
        s.Falls.AsSpan(0, n).CopyTo(into);
        return n;
    }

    /// <summary>Once a frame before the water pass: every <see cref="LookEvery"/> ticks, or at once on a new scene,
    /// fingerprint the area's water and rebuild the map when it, the walkmesh or the tile extent moved.</summary>
    internal static void Tick()
    {
        WaterSurfaceState s = _s;
        uint scene = WalkCells.Scene;
        if (scene == s.Scene && ++s.Ticks < LookEvery) return;
        s.Ticks = 0;
        if (scene != s.Scene)
        {
            s.Scene = scene;
            s.Ready = false;
            s.WaterHash = 0; s.WalkSerial = -1; s.AreaW = s.AreaH = -1;
        }
        if (scene == 0) return;
        AreaTiles(scene, out int w, out int h);
        ulong hash = WaterHash(scene);
        long walk = WalkCells.Serial;
        if (hash == s.WaterHash && walk == s.WalkSerial && w == s.AreaW && h == s.AreaH) return;
        s.WaterHash = hash; s.WalkSerial = walk; s.AreaW = w; s.AreaH = h;
        Rebuild(scene, w, h);
    }

    /// <summary>The area's tile extent, from its non-border tiles; 0 for none.</summary>
    private static void AreaTiles(uint scene, out int w, out int h)
    {
        w = h = 0;
        for (int t = 1; t < SceneDb.Tiles.High; t++)
        {
            if (!SceneDb.Tiles.LiveAt(t) || SceneDb.TileScene[t].Value != scene || SceneDb.TileIsBorder[t]) continue;
            int gx = SceneDb.TileGridX[t], gy = SceneDb.TileGridY[t];
            if ((uint)gx >= MaxTiles || (uint)gy >= MaxTiles) continue;
            w = Math.Max(w, gx + 1);
            h = Math.Max(h, gy + 1);
        }
    }

    /// <summary>Part <paramref name="p"/> draws as water in the world of <paramref name="scene"/>: live, enabled and
    /// rendered, on a visible tile, placeable, door or other world object (not a creature, GUI control or skybox).</summary>
    private static bool IsWater(int p, uint scene, out MeshDef mesh)
    {
        mesh = null!;
        if (!SceneDb.Parts.LiveAt(p) || !SceneDb.PartEnabled[p] || !SceneDb.PartMtl[p].Render) return false;
        int r = SceneDb.PartRecipe[p];
        if (r < 0 || DrawRecipe.Cls(r) != (int)AlloyClass.Water) return false;
        if (SceneDb.PartMeshDef[p] is not { } m || m.Indices.Length < 3 || m.Positions.Length == 0) return false;
        if (!InWorld(p, scene)) return false;
        mesh = m;
        return true;
    }

    /// <summary>Part <paramref name="p"/> is live and enabled, on a visible world object of <paramref name="scene"/>
    /// that is not a creature, GUI control or skybox.</summary>
    private static bool InWorld(int p, uint scene)
    {
        if (!SceneDb.Parts.LiveAt(p) || !SceneDb.PartEnabled[p]) return false;
        DbId obj = SceneDb.PartObj[p];
        if (!SceneDb.Objects.Valid(obj)) return false;
        int o = obj.Index;
        if (SceneDb.ObjScene[o].Value != scene || !SceneDb.ObjVisible[o]) return false;
        return (SceneDb.ObjFlags[o] & (ObjFlag.Creature | ObjFlag.Gui | ObjFlag.Sky)) == 0;
    }

    /// <summary>Part <paramref name="p"/> is a falling sheet that is not water class: a rendered animmesh whose UVs
    /// scroll (<see cref="ScrollsUv"/>) and that draws see-through (<see cref="SeeThrough"/>).</summary>
    private static bool IsSheet(int p, uint scene, out MeshDef mesh)
    {
        mesh = null!;
        if (SceneDb.PartKindOf[p] != PartKind.AnimMesh || !InWorld(p, scene) || !SceneDb.PartMtl[p].Render) return false;
        int r = SceneDb.PartRecipe[p];
        if (r < 0 || !SeeThrough(DrawRecipe.Cls(r), DrawRecipe.Graded(r))) return false;
        if (SceneDb.PartMeshDef[p] is not { } m || m.Indices.Length < 3 || m.Positions.Length == 0) return false;
        if (!ScrollsUv(SceneDb.PartModel[p], SceneDb.PartNode[p])) return false;
        mesh = m;
        return true;
    }

    /// <summary>Does a part of this class draw see-through: blended or additive, or its diffuse's alpha grades
    /// (<see cref="DrawRecipe.Graded"/>)? Water is the raster's own, never a sheet here.</summary>
    internal static bool SeeThrough(int cls, bool graded)
        => cls != (int)AlloyClass.Water && (cls == (int)AlloyClass.Blended || cls == (int)AlloyClass.Additive || graded);

    /// <summary>Does an animation of <paramref name="m"/> drive node <paramref name="node"/> with a UV pool of two
    /// or more frames and no position frames -- the animtverts-only animmesh the morph scrolls
    /// (<see cref="DbAnim"/>'s <c>Morph</c>)? Bound by name, as the flat binding does.</summary>
    internal static bool ScrollsUv(ModelDef? m, int node)
    {
        if (m == null || (uint)node >= (uint)m.Nodes.Length) return false;
        foreach (AnimDef a in m.Anims)
            foreach (AnimNode an in a.Nodes)
                if (an.AnimMesh is { Positions.Length: 0, Uvs.Length: >= 2 } && m.Find(an.Name) == node) return true;
        return false;
    }

    /// <summary>Part <paramref name="p"/> is a tile's or a placed object's fountain emitter, at world <paramref name="at"/>:
    /// the splash set at a fall's base. Tiles and placeables only, so a spell's burst by a pool never rebuilds the map.</summary>
    private static bool IsSplash(int p, uint scene, out Vector3 at, out Vector3 axis)
    {
        at = default; axis = default;
        if (SceneDb.PartKindOf[p] != PartKind.Emitter || !InWorld(p, scene)) return false;
        if (!SplashOwner(SceneDb.ObjFlags[SceneDb.PartObj[p].Index])) return false;
        ModelDef? m = SceneDb.PartModel[p];
        int node = SceneDb.PartNode[p];
        // a fountain, or a single-mode stream; an explosion's burst or a lightning bolt is not a fall
        if (m == null || (uint)node >= (uint)m.Nodes.Length || m.Nodes[node].Emitter is not { UpdateMode: 0 or 1 }) return false;
        ref Matrix4x4 w = ref SceneDb.PartWorld[p];
        at = new Vector3(w.M41, w.M42, w.M43);
        // the particles launch along the emitter's Z (EmitterSim's Bz), the matrix's third row
        axis = new Vector3(w.M31, w.M32, w.M33);
        float len = axis.Length();
        axis = len > 1e-6f ? axis / len : Vector3.UnitZ;
        return true;
    }

    /// <summary>Where a particle launched at <paramref name="at"/> along <paramref name="axis"/> at <paramref name="speed"/>
    /// under <paramref name="mass"/>'s gravity crosses height <paramref name="surfaceZ"/> on its way down, ignoring spread
    /// and wind; false when it does not within <paramref name="life"/> (it dies in the air, or rises).</summary>
    internal static bool Drop(Vector3 at, Vector3 axis, float speed, float life, float mass, float surfaceZ, out Vector2 land)
    {
        land = default;
        float h = at.Z - surfaceZ, vz = speed * axis.Z, g = ParticleG * mass, t;
        if (h < -SplashBelowM || life <= 0f) return false;
        if (h <= 0f) t = 0f;
        else if (g > 1e-6f) t = (vz + MathF.Sqrt(vz * vz + 2f * g * h)) / g;   // z(t) = h + vz t - g t^2 / 2 = 0, the later root
        else if (g >= -1e-6f && vz < 0f) t = h / -vz;
        else return false;
        if (t > life) return false;
        land = new Vector2(at.X + speed * axis.X * t, at.Y + speed * axis.Y * t);
        return true;
    }

    /// <summary>A splash emitter's landing on the map: the nearest pool's height, the drop to it, the water at that drop,
    /// and the drop again to that water's own height. False when its particles reach no water.</summary>
    internal static bool SplashLanding(ReadOnlySpan<float> z, ReadOnlySpan<int> key, int side, float ox, float oy,
                                       Vector3 at, Vector3 axis, float speed, float life, float mass, out Vector3 land)
    {
        land = default;
        if (!Land(z, key, side, ox, oy, new Vector2(at.X, at.Y), SplashSeekM, out Vector3 near)) return false;
        float surf = near.Z;
        for (int k = 0; k < 2; k++)
        {
            if (!Drop(at, axis, speed, life, mass, surf, out Vector2 xy)) return false;
            if (!Land(z, key, side, ox, oy, xy, SplashLandM, out land)) return false;
            surf = land.Z;
        }
        return Drop(at, axis, speed, life, mass, surf, out _);
    }

    /// <summary>A fingerprint of the scene's water parts, falling sheets and splash emitters: each one's id (index and
    /// generation) and world placement, and a water part's recipe and diffuse. A part spawned, freed, reclassified,
    /// retextured or moved changes it.</summary>
    private static ulong WaterHash(uint scene)
    {
        ulong h = 1469598103934665603UL;
        int high = SceneDb.Parts.High;
        for (int p = 0; p < high; p++)
        {
            if (IsWater(p, scene, out _))
            {
                h = Mix(h, SceneDb.Parts.IdAt(p).Value);
                h = Mix(h, (uint)SceneDb.PartRecipe[p]);
                h = Mix(h, SceneDb.PartTex(p, 0).Value);
                h = MixWorld(h, ref SceneDb.PartWorld[p]);
            }
            else if (IsSheet(p, scene, out _))
            {
                h = Mix(h, SceneDb.Parts.IdAt(p).Value ^ 0x80000000u); // a sheet's id, apart from a water one's
                h = MixWorld(h, ref SceneDb.PartWorld[p]);
            }
            else if (IsSplash(p, scene, out Vector3 at, out _))
            {
                h = Mix(h, SceneDb.Parts.IdAt(p).Value ^ 0x40000000u);
                h = Mix(h, BitConverter.SingleToUInt32Bits(at.X)); h = Mix(h, BitConverter.SingleToUInt32Bits(at.Y));
                h = Mix(h, BitConverter.SingleToUInt32Bits(at.Z));
            }
        }
        return h;
    }

    private static ulong MixWorld(ulong h, ref Matrix4x4 m)
    {
        h = Mix(h, BitConverter.SingleToUInt32Bits(m.M11)); h = Mix(h, BitConverter.SingleToUInt32Bits(m.M12));
        h = Mix(h, BitConverter.SingleToUInt32Bits(m.M21)); h = Mix(h, BitConverter.SingleToUInt32Bits(m.M22));
        h = Mix(h, BitConverter.SingleToUInt32Bits(m.M33));
        h = Mix(h, BitConverter.SingleToUInt32Bits(m.M41)); h = Mix(h, BitConverter.SingleToUInt32Bits(m.M42));
        return Mix(h, BitConverter.SingleToUInt32Bits(m.M43));
    }

    private static ulong Mix(ulong h, uint v) => (h ^ v) * 1099511628211UL;

    /// <summary>Build the map from the scene's water parts and walkmesh. Cold: allocates its arrays when the side grows.</summary>
    private static void Rebuild(uint scene, int tilesW, int tilesH)
    {
        long t0 = Stopwatch.GetTimestamp();
        WaterSurfaceState s = _s;
        s.Serial++;
        s.Keys.Clear();
        s.Feet.Clear();
        s.FallCount = 0;
        s.Ready = false;
        int side = Math.Min(MaxSide, (int)(Math.Max(tilesW, tilesH) * TileBuild.TileSize * TexelsPerM));
        s.Side = side;
        s.OriginX = s.OriginY = 0f;
        if (side <= 0) return;
        int n = side * side;
        if (s.Z.Length != n)
        {
            s.Z = new float[n];
            s.Key = new int[n];
            s.Packed = new Vector4[2 * n];
        }
        Span<float> z = s.Z;
        Span<int> key = s.Key;
        z.Fill(float.NegativeInfinity);
        key.Clear();
        int high = SceneDb.Parts.High;
        for (int p = 0; p < high; p++)
        {
            if (!IsWater(p, scene, out MeshDef m)) continue;
            TexId tex = SceneDb.PartTex(p, 0);
            int k = s.Keys.IndexOf(tex) + 1;
            if (k == 0)
            {
                if (s.Keys.Count >= MaxKeys) continue;
                s.Keys.Add(tex);
                k = s.Keys.Count;
            }
            Matrix4x4 world = SceneDb.PartWorld[p];
            uint[] ix = m.Indices;
            int nv = m.Positions.Length;
            for (int i = 0; i + 2 < ix.Length; i += 3)
            {
                if (ix[i] >= (uint)nv || ix[i + 1] >= (uint)nv || ix[i + 2] >= (uint)nv) continue;
                Vector3 a = Vector3.Transform(m.Positions[ix[i]], world), b = Vector3.Transform(m.Positions[ix[i + 1]], world);
                Vector3 c = Vector3.Transform(m.Positions[ix[i + 2]], world);
                if (!Flat(a, b, c))
                {
                    if (SheetFoot(a, b, c, out FallFoot foot)) s.Feet.Add(foot);
                    continue;
                }
                RasterTop(z, key, side, s.OriginX, s.OriginY, a, b, c, k);
            }
        }
        int water = 0;
        for (int i = 0; i < n; i++)
            if (key[i] > 0) water++;
            else z[i] = 0f;
        SayBroadSurfaces(scene);
        if (water == 0)
        {
            AlloyRenderer._log?.Info($"WaterSurface: area {tilesW}x{tilesH} tiles holds no surface water ({Ms(t0):F1} ms)");
            return;
        }
        GatherFalls(s, scene, z, key, side);
        // the walkmesh's sand faces, topmost per texel; only the dry texels' flags are read
        var top = new float[n];
        var surf = new int[n];
        top.AsSpan().Fill(float.NegativeInfinity);
        surf.AsSpan().Fill(-1);
        WalkCells.Owners(s.Owners);
        foreach (var o in s.Owners)
        {
            ModelDef? md = SceneDb.PartModel[o.Part];
            int node = SceneDb.PartNode[o.Part];
            if (md == null || (uint)node >= (uint)md.Nodes.Length || md.Nodes[node].Mesh is not { } mesh) continue;
            Matrix4x4 world = SceneDb.PartWorld[o.Part];
            int nv = mesh.Positions.Length;
            foreach (FaceDef f in mesh.Faces)
            {
                if ((uint)f.V0 >= (uint)nv || (uint)f.V1 >= (uint)nv || (uint)f.V2 >= (uint)nv) continue;
                RasterTop(top, surf, side, s.OriginX, s.OriginY, Vector3.Transform(mesh.Positions[f.V0], world),
                          Vector3.Transform(mesh.Positions[f.V1], world), Vector3.Transform(mesh.Positions[f.V2], world), f.Surface);
            }
        }
        int covered = DryCovered(z, key, top, surf);
        var sandDry = new byte[n];
        int sandTexels = 0;
        for (int i = 0; i < n; i++)
            if (key[i] == 0 && surf[i] == SandSurface) { sandDry[i] = 1; sandTexels++; }
        var dist = new float[n];
        var near = new float[n];
        var share = new float[n];
        Dilate(z, key, side, DilateTexels, new sbyte[n]);
        Chamfer(key, sandDry, dist, near, side, TexelsPerM, MaxShoreM);
        Blur3(near, share, side);
        var flow = new Vector4[n];
        Flow(key, dist, side, TexelsPerM, flow);
        int flowing = 0;
        for (int i = 0; i < n; i++)
            if (flow[i].W > 0.5f) flowing++;
        // one image, the surface on the left half of each row and its flow on the right
        Span<Vector4> packed = s.Packed;
        for (int j = 0; j < side; j++)
        for (int i = 0; i < side; i++)
        {
            int at = j * side + i;
            packed[TexelIndex(i, j, 2 * side)] = new Vector4(z[at], key[at], dist[at], share[at]);
            packed[TexelIndex(side + i, j, 2 * side)] = flow[at];
        }
        s.Ready = true;
        AlloyRenderer._log?.Info($"WaterSurface: rebuilt {side}x{side} -- {water} water texels, {s.Keys.Count} keys, "
                               + $"{covered} under the ground, {flowing} flowing (north to south / west to east), {sandTexels} sand texels, {s.FallCount} falls ({Ms(t0):F1} ms)");
    }

    /// <summary>The falls onto the finished keys: the water parts' steep feet, the other falling sheets' and the
    /// tiles' splash emitters, merged and packed into <see cref="WaterSurfaceState.Falls"/>.</summary>
    private static void GatherFalls(WaterSurfaceState s, uint scene, ReadOnlySpan<float> z, ReadOnlySpan<int> key, int side)
    {
        List<Fall> falls = s.Gather;
        falls.Clear();
        int said = 0;
        float ox = s.OriginX, oy = s.OriginY;
        foreach (FallFoot f in s.Feet) AddFall(falls, z, key, side, ox, oy, f, FallReachM, FallAboveM, 0f);
        int high = SceneDb.Parts.High;
        for (int p = 0; p < high; p++)
        {
            if (IsSheet(p, scene, out MeshDef m))
            {
                Matrix4x4 world = SceneDb.PartWorld[p];
                uint[] ix = m.Indices;
                int nv = m.Positions.Length;
                for (int i = 0; i + 2 < ix.Length; i += 3)
                {
                    if (ix[i] >= (uint)nv || ix[i + 1] >= (uint)nv || ix[i + 2] >= (uint)nv) continue;
                    if (!SheetFoot(Vector3.Transform(m.Positions[ix[i]], world), Vector3.Transform(m.Positions[ix[i + 1]], world),
                                   Vector3.Transform(m.Positions[ix[i + 2]], world), out FallFoot f)) continue;
                    AddFall(falls, z, key, side, ox, oy, f, FallReachM, FallAboveM, 0f);
                }
            }
            else if (IsSplash(p, scene, out Vector3 at, out Vector3 axis))
            {
                if (!EmitterSim.RestLaunch(p, out float speed, out float life, out float mass)) { SplashSay(p, at, "no rest keys", ref said); continue; }
                if (SplashLanding(z, key, side, ox, oy, at, axis, speed, life, mass, out Vector3 land))
                    AddFall(falls, z, key, side, ox, oy, SplashFoot(land), 0f, SplashLandM, SplashBelowM);
                else if (Land(z, key, side, ox, oy, new Vector2(at.X, at.Y), SplashSeekM, out Vector3 near))
                    SplashSay(p, at, $"particles reach no water (pool {near.Z:F1} m, launch {speed:F1} m/s along z {axis.Z:F2}, "
                                   + $"life {life:F1} s, mass {mass:F2})", ref said);
            }
        }
        s.FallCount = PackFalls(falls, s.Falls);
    }

    /// <summary>A texture whose level sheets cover this much is broad enough to be a sea or a lake; the most textures
    /// a rebuild names; how far a part's flat faces may spread in height and still be one level sheet (not foliage).</summary>
    private const float BroadM2 = 100f, SheetSpreadM = 1f;
    private const int BroadSaidMax = 8;

    /// <summary>Cold, once a rebuild: the non-water textures covering the most ground in level sheets, by texture -- an
    /// ocean plane, or a sea painted onto every beach tile, is invisible to the water stage, and this names it.</summary>
    private static void SayBroadSurfaces(uint scene)
    {
        var by = new Dictionary<string, (float Area, int Parts, int Sample, float Lo, float Hi, int Cls)>(StringComparer.OrdinalIgnoreCase);
        int high = SceneDb.Parts.High;
        for (int p = 0; p < high; p++)
        {
            if (!InWorld(p, scene) || !SceneDb.PartMtl[p].Render || SceneDb.PartMeshDef[p] is not { } m) continue;
            int r = SceneDb.PartRecipe[p];
            if (r < 0 || DrawRecipe.Cls(r) == (int)AlloyClass.Water) continue;
            Matrix4x4 world = SceneDb.PartWorld[p];
            uint[] ix = m.Indices;
            int nv = m.Positions.Length;
            float a = 0f, lo = float.MaxValue, hi = float.MinValue;
            for (int i = 0; i + 2 < ix.Length; i += 3)
            {
                if (ix[i] >= (uint)nv || ix[i + 1] >= (uint)nv || ix[i + 2] >= (uint)nv) continue;
                Vector3 v0 = Vector3.Transform(m.Positions[ix[i]], world), v1 = Vector3.Transform(m.Positions[ix[i + 1]], world);
                Vector3 v2 = Vector3.Transform(m.Positions[ix[i + 2]], world);
                if (!Flat(v0, v1, v2)) continue;
                a += Vector3.Cross(v1 - v0, v2 - v0).Length() * 0.5f;
                lo = MathF.Min(lo, MathF.Min(v0.Z, MathF.Min(v1.Z, v2.Z)));
                hi = MathF.Max(hi, MathF.Max(v0.Z, MathF.Max(v1.Z, v2.Z)));
            }
            if (a <= 0f || hi - lo > SheetSpreadM) continue;
            string tex = SceneDb.PartTexName(p, 0);
            by.TryGetValue(tex, out var e);
            by[tex] = e.Parts == 0 ? (a, 1, p, lo, hi, DrawRecipe.Cls(r)) : (e.Area + a, e.Parts + 1, e.Sample, MathF.Min(e.Lo, lo), MathF.Max(e.Hi, hi), e.Cls);
        }
        var top = new List<KeyValuePair<string, (float Area, int Parts, int Sample, float Lo, float Hi, int Cls)>>(by);
        top.Sort(static (x, y) => y.Value.Area.CompareTo(x.Value.Area));
        for (int i = 0; i < top.Count && i < BroadSaidMax && top[i].Value.Area >= BroadM2; i++)
        {
            var (area, parts, sample, lo, hi, cls) = top[i].Value;
            ModelDef? md = SceneDb.PartModel[sample];
            int n = SceneDb.PartNode[sample];
            string node = md != null && (uint)n < (uint)md.Nodes.Length ? md.Nodes[n].Name : "?";
            AlloyRenderer._log?.Info($"WaterSurface: level sheets of texture '{top[i].Key}' cover {area:F0} m2 over {parts} part(s) at "
                                   + $"z {lo:F1}..{hi:F1}, drawn as {(AlloyClass)cls}, not water (e.g. {md?.Name ?? "?"}/{node})");
        }
    }

    /// <summary>Cold, once a rebuild: an emitter by a pool that this rebuild does not count as a fall, and why.</summary>
    private static void SplashSay(int p, Vector3 at, string why, ref int said)
    {
        if (said++ >= SplashSaidMax) return;
        ModelDef? m = SceneDb.PartModel[p];
        int n = SceneDb.PartNode[p];
        string node = m != null && (uint)n < (uint)m.Nodes.Length ? m.Nodes[n].Name : "?";
        AlloyRenderer._log?.Info($"WaterSurface: emitter {m?.Name ?? "?"}/{node} at ({at.X:F1}, {at.Y:F1}, {at.Z:F1}) is not a fall: {why}");
    }

    /// <summary>The foot of steep triangle abc: the segment its lowest vertices (within <see cref="FootTolM"/>)
    /// span. False for a near-horizontal or degenerate triangle.</summary>
    internal static bool SheetFoot(Vector3 a, Vector3 b, Vector3 c, out FallFoot foot)
    {
        foot = default;
        Vector3 up = Vector3.Cross(b - a, c - a);
        float len = up.Length();
        if (len <= 1e-8f || MathF.Abs(up.Z) > Level * len) return false;
        float lo = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
        foot.Z = lo;
        foot.Top = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
        bool any = false;
        Foot(ref foot, ref any, a, lo);
        Foot(ref foot, ref any, b, lo);
        Foot(ref foot, ref any, c, lo);
        foot.Width = Vector2.Distance(foot.A, foot.B);
        return true;
    }

    /// <summary>Widen the foot's segment to vertex <paramref name="v"/> when it is on the foot.</summary>
    private static void Foot(ref FallFoot f, ref bool any, Vector3 v, float lo)
    {
        if (v.Z > lo + FootTolM) return;
        var p = new Vector2(v.X, v.Y);
        if (!any) { f.A = f.B = p; any = true; return; }
        if (Vector2.DistanceSquared(f.A, p) > Vector2.DistanceSquared(f.A, f.B)) f.B = p;
        else if (Vector2.DistanceSquared(f.B, p) > Vector2.DistanceSquared(f.A, f.B)) f.A = p;
    }

    /// <summary>A splash emitter at <paramref name="at"/> as a foot of <see cref="SplashWidthM"/>.</summary>
    /// <summary>Does an object with <paramref name="f"/> set its splashes in pools: a tile or a placeable.</summary>
    internal static bool SplashOwner(ObjFlag f) => (f & (ObjFlag.Tile | ObjFlag.Placeable)) != 0 && (f & ObjFlag.Creature) == 0;

    internal static FallFoot SplashFoot(Vector3 at)
    {
        var p = new Vector2(at.X, at.Y);
        return new FallFoot { A = p, B = p, Z = at.Z, Top = at.Z, Width = SplashWidthM };
    }

    /// <summary>The water texel nearest <paramref name="at"/> (by distance to its square) within
    /// <paramref name="reachM"/>, ties to the nearer centre: its centre and surface height.</summary>
    internal static bool Land(ReadOnlySpan<float> z, ReadOnlySpan<int> key, int side, float ox, float oy, Vector2 at,
                              float reachM, out Vector3 land)
    {
        land = default;
        const float Half = 0.5f / TexelsPerM;
        int ci = (int)MathF.Floor((at.X - ox) * TexelsPerM), cj = (int)MathF.Floor((at.Y - oy) * TexelsPerM);
        int r = (int)MathF.Ceiling(reachM * TexelsPerM);
        float bestSq = reachM * reachM, bestC = float.MaxValue;
        int best = -1;
        for (int j = Math.Max(0, cj - r); j <= Math.Min(side - 1, cj + r); j++)
        for (int i = Math.Max(0, ci - r); i <= Math.Min(side - 1, ci + r); i++)
        {
            int t = j * side + i;
            if (key[t] <= 0) continue;
            float px = ox + (i + 0.5f) / TexelsPerM, py = oy + (j + 0.5f) / TexelsPerM;
            float dx = MathF.Max(0f, MathF.Abs(at.X - px) - Half), dy = MathF.Max(0f, MathF.Abs(at.Y - py) - Half);
            float sq = dx * dx + dy * dy, c = (at.X - px) * (at.X - px) + (at.Y - py) * (at.Y - py);
            if (sq > bestSq || (sq == bestSq && c >= bestC)) continue;
            bestSq = sq; bestC = c; best = t;
            land = new Vector3(px, py, z[t]);
        }
        return best >= 0;
    }

    /// <summary>Take foot <paramref name="f"/> as a fall when its midpoint lands within <paramref name="reachM"/> of a
    /// water texel, the foot hangs at most <paramref name="aboveM"/> over that surface and the top reaches at least
    /// <paramref name="belowM"/> under it; merge it with every fall nearer than <see cref="FallMergeM"/>.</summary>
    internal static bool AddFall(List<Fall> falls, ReadOnlySpan<float> z, ReadOnlySpan<int> key, int side, float ox, float oy,
                                 in FallFoot f, float reachM, float aboveM, float belowM)
    {
        if (!Land(z, key, side, ox, oy, (f.A + f.B) * 0.5f, reachM, out Vector3 land)) return false;
        if (f.Z > land.Z + aboveM || f.Top < land.Z - belowM) return false;
        var add = new Fall { A = f.A, B = f.B, Width = f.Width, Land = land };
        for (int k = 0; k < falls.Count;)
        {
            Fall o = falls[k];
            if (SegDist(add.A, add.B, o.A, o.B) >= FallMergeM) { k++; continue; }
            add = Merge(add, o, z, key, side, ox, oy);
            falls[k] = falls[^1];
            falls.RemoveAt(falls.Count - 1);
            k = 0; // the grown extent may now reach one already passed
        }
        falls.Add(add);
        return true;
    }

    /// <summary>Two falls as one: the farthest pair of their four ends, the wider width, landing at the new
    /// midpoint (the wider's landing when that midpoint is off the water).</summary>
    private static Fall Merge(Fall x, Fall y, ReadOnlySpan<float> z, ReadOnlySpan<int> key, int side, float ox, float oy)
    {
        Span<Vector2> e = stackalloc Vector2[4] { x.A, x.B, y.A, y.B };
        Vector2 a = x.A, b = x.B;
        float far = -1f;
        for (int i = 0; i < 4; i++)
        for (int j = i + 1; j < 4; j++)
        {
            float d = Vector2.DistanceSquared(e[i], e[j]);
            if (d > far) { far = d; a = e[i]; b = e[j]; }
        }
        var m = new Fall { A = a, B = b, Width = MathF.Max(MathF.Sqrt(far), MathF.Max(x.Width, y.Width)) };
        m.Land = Land(z, key, side, ox, oy, (a + b) * 0.5f, FallReachM, out Vector3 land) ? land
               : x.Width >= y.Width ? x.Land : y.Land;
        return m;
    }

    /// <summary>The least distance between segments ab and cd in xy.</summary>
    internal static float SegDist(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        if (Crosses(a, b, c, d)) return 0f;
        return MathF.Min(MathF.Min(PointSeg(a, c, d), PointSeg(b, c, d)), MathF.Min(PointSeg(c, a, b), PointSeg(d, a, b)));
    }

    private static float PointSeg(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float l2 = ab.LengthSquared();
        float t = l2 > 0f ? Math.Clamp(Vector2.Dot(p - a, ab) / l2, 0f, 1f) : 0f;
        return Vector2.Distance(p, a + ab * t);
    }

    private static bool Crosses(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        float d1 = Cross2(d - c, a - c), d2 = Cross2(d - c, b - c), d3 = Cross2(b - a, c - a), d4 = Cross2(b - a, d - a);
        return ((d1 > 0f && d2 < 0f) || (d1 < 0f && d2 > 0f)) && ((d3 > 0f && d4 < 0f) || (d3 < 0f && d4 > 0f));
    }

    private static float Cross2(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;

    /// <summary>The falls of at least <see cref="FallMinM"/>, widest first, into <paramref name="into"/>:
    /// (landing x, y, surface z, strength). Returns the count written.</summary>
    internal static int PackFalls(List<Fall> falls, Span<Vector4> into)
    {
        falls.Sort(static (x, y) => y.Width.CompareTo(x.Width));
        int n = 0;
        foreach (Fall f in falls)
        {
            if (n >= into.Length || f.Width < FallMinM) break;
            into[n++] = new Vector4(f.Land.X, f.Land.Y, f.Land.Z, MathF.Min(1f, f.Width / FallFullM));
        }
        return n;
    }

    private static double Ms(long t0) => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

    /// <summary>Is the triangle near-horizontal (|n.z| over <see cref="Level"/> of its normal)?</summary>
    internal static bool Flat(Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 up = Vector3.Cross(b - a, c - a);
        float len = up.Length();
        return len > 1e-8f && MathF.Abs(up.Z) > Level * len;
    }

    /// <summary>Raster triangle abc over the texel centres of a <paramref name="side"/>-square map cornered at
    /// (<paramref name="ox"/>, <paramref name="oy"/>): where its height tops <paramref name="top"/>, write the height
    /// and <paramref name="value"/> into <paramref name="tag"/>. Returns the texels written.</summary>
    internal static int RasterTop(Span<float> top, Span<int> tag, int side, float ox, float oy, Vector3 a, Vector3 b, Vector3 c, int value)
    {
        float det = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        if (MathF.Abs(det) < 1e-8f) return 0;
        float inv = 1f / det;
        float minX = MathF.Min(a.X, MathF.Min(b.X, c.X)), maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
        float minY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), maxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
        int i0 = Math.Max(0, (int)MathF.Ceiling((minX - ox) * TexelsPerM - 0.5f));
        int i1 = Math.Min(side - 1, (int)MathF.Floor((maxX - ox) * TexelsPerM - 0.5f));
        int j0 = Math.Max(0, (int)MathF.Ceiling((minY - oy) * TexelsPerM - 0.5f));
        int j1 = Math.Min(side - 1, (int)MathF.Floor((maxY - oy) * TexelsPerM - 0.5f));
        const float Eps = -1e-5f; // shared edges overlap rather than crack; the higher height wins either way
        int wrote = 0;
        for (int j = j0; j <= j1; j++)
        {
            float py = oy + (j + 0.5f) / TexelsPerM;
            for (int i = i0; i <= i1; i++)
            {
                float px = ox + (i + 0.5f) / TexelsPerM;
                float u = ((b.X - px) * (c.Y - py) - (c.X - px) * (b.Y - py)) * inv;
                float v = ((c.X - px) * (a.Y - py) - (a.X - px) * (c.Y - py)) * inv;
                float w = 1f - u - v;
                if (u < Eps || v < Eps || w < Eps) continue;
                float h = u * a.Z + v * b.Z + w * c.Z;
                int at = j * side + i;
                if (h <= top[at]) continue;
                top[at] = h;
                tag[at] = value;
                wrote++;
            }
        }
        return wrote;
    }

    /// <summary>Carry the water's height <paramref name="steps"/> texels into the dry texels (key 0), each step the
    /// mean of the 8-neighbours already holding one. <paramref name="stamp"/> is scratch of the map's size.</summary>
    /// <summary>Turn the water texels the walkmesh's <paramref name="top"/> covers into dry ground: a tileset's sea
    /// sheet runs on under the beach, and its shore is where the sand rises through it. Returns the texels turned.</summary>
    internal static int DryCovered(Span<float> z, Span<int> key, ReadOnlySpan<float> top, ReadOnlySpan<int> surf)
    {
        int turned = 0;
        for (int i = 0; i < key.Length; i++)
        {
            // a walkmesh face the area calls water is a bed you wade, however high it sits
            if (key[i] == 0 || TileBuild.Water(surf[i])) continue;
            float over = top[i] - z[i];
            if (over <= CoverM || over >= DeckM) continue;
            key[i] = 0;
            z[i] = 0f;
            turned++;
        }
        return turned;
    }

    internal static void Dilate(Span<float> z, ReadOnlySpan<int> key, int side, int steps, Span<sbyte> stamp)
    {
        int n = side * side;
        for (int i = 0; i < n; i++) stamp[i] = key[i] > 0 ? (sbyte)0 : (sbyte)-1;
        for (int k = 1; k <= steps; k++)
        {
            for (int j = 0; j < side; j++)
            for (int i = 0; i < side; i++)
            {
                int at = j * side + i;
                if (stamp[at] >= 0) continue;
                float sum = 0f;
                int cnt = 0;
                for (int dj = -1; dj <= 1; dj++)
                for (int di = -1; di <= 1; di++)
                {
                    int x = i + di, y = j + dj;
                    if ((uint)x >= (uint)side || (uint)y >= (uint)side) continue;
                    int nb = TexelIndex(x, y, side);
                    sbyte st = stamp[nb];
                    if (st < 0 || st >= k) continue;
                    sum += z[nb];
                    cnt++;
                }
                if (cnt == 0) continue;
                z[at] = sum / cnt;
                stamp[at] = (sbyte)k;
            }
        }
    }

    /// <summary>Two-pass chamfer over the water texels: <paramref name="dist"/> metres to the nearest dry texel
    /// (clamped to <paramref name="clampM"/>, 0 on dry texels) and <paramref name="sand"/> that texel's sand flag
    /// (a dry texel's own flag).</summary>
    internal static void Chamfer(ReadOnlySpan<int> key, ReadOnlySpan<byte> sandDry, Span<float> dist, Span<float> sand,
                                 int side, float texelsPerM, float clampM)
    {
        const float Far = float.MaxValue, Diag = 1.41421356f;
        int n = side * side;
        for (int i = 0; i < n; i++)
        {
            bool wet = key[i] > 0;
            dist[i] = wet ? Far : 0f;
            sand[i] = wet ? 0f : sandDry[i];
        }
        for (int j = 0; j < side; j++)
        for (int i = 0; i < side; i++)
        {
            int at = j * side + i;
            if (key[at] == 0) continue;
            Take(dist, sand, side, at, i - 1, j, 1f);
            Take(dist, sand, side, at, i - 1, j - 1, Diag);
            Take(dist, sand, side, at, i, j - 1, 1f);
            Take(dist, sand, side, at, i + 1, j - 1, Diag);
        }
        for (int j = side - 1; j >= 0; j--)
        for (int i = side - 1; i >= 0; i--)
        {
            int at = j * side + i;
            if (key[at] == 0) continue;
            Take(dist, sand, side, at, i + 1, j, 1f);
            Take(dist, sand, side, at, i + 1, j + 1, Diag);
            Take(dist, sand, side, at, i, j + 1, 1f);
            Take(dist, sand, side, at, i - 1, j + 1, Diag);
        }
        for (int i = 0; i < n; i++) dist[i] = MathF.Min(dist[i] / texelsPerM, clampM);
    }

    private static void Take(Span<float> dist, Span<float> sand, int side, int at, int x, int y, float w)
    {
        if ((uint)x >= (uint)side || (uint)y >= (uint)side) return;
        int from = y * side + x;
        if (dist[from] == float.MaxValue || dist[from] + w >= dist[at]) return;
        dist[at] = dist[from] + w;
        sand[at] = sand[from];
    }

    /// <summary>Metres across a channel (between two opposite banks) where water starts to flow and where it no longer
    /// does: a stream, a river; anything wider is a lake or the sea and makes waves instead.</summary>
    internal const float FlowNarrowM = 14f, FlowWideM = 24f;

    /// <summary>How much longer than wide a channel must be to flow (its banks' other pair over the near pair).</summary>
    internal const float FlowLongLo = 1.4f, FlowLongHi = 2.5f;

    /// <summary>The run (m) a channel needs along itself: a pond's corner is narrow but goes nowhere.</summary>
    internal const float FlowRunLoM = 8f, FlowRunHiM = 14f;

    /// <summary>The widths at 45 degrees over the narrowest, past which it is a corner of open water, not a channel
    /// (a straight channel's are 1.41).</summary>
    internal const float FlowSkewLo = 2f, FlowSkewHi = 2.6f;

    /// <summary>A current's speed (m/s) in the narrowest channel and the widest that still flows.</summary>
    internal const float FlowFastMps = 1.4f, FlowSlowMps = 0.5f;

    /// <summary>The surf's push (m/s) toward the shore at the water's edge, and how far out (m) it reaches.</summary>
    internal const float SurgeMps = 0.8f, SurgeReachM = 8f;

    // the four probe axes, each paired with its opposite; axis k's perpendicular is axis (k + 2) % 4
    private static readonly (int X, int Y)[] FlowAxes = { (1, 0), (1, 1), (0, 1), (-1, 1) };

    /// <summary>The way the water moves at each texel, from the keys and the shore distance: water with land on two
    /// opposite sides close in, and a longer run the other way, is a channel and flows along it; the rest is open
    /// water, which the surf pushes toward the nearest shore. xy the movement (m/s), z the channel's width (m, 0 when
    /// open), w how much the texel is a channel (0..1). A channel's sense is not in the area's data: it runs north to
    /// south, or west to east where it lies east-west.</summary>
    internal static void Flow(ReadOnlySpan<int> key, ReadOnlySpan<float> dist, int side, float texelsPerM, Span<Vector4> flow)
    {
        int n = side * side;
        flow[..n].Clear();
        // probed every metre, not every texel: the channels' scale is metres and the probes are the cost
        int stride = Math.Max(1, (int)MathF.Round(texelsPerM));
        int cs = (side + stride - 1) / stride;
        var coarse = new Vector4[cs * cs];
        var wet = new bool[cs * cs];
        int reach = (int)MathF.Ceiling(FlowWideM * texelsPerM);
        Span<float> width = stackalloc float[4];
        Span<bool> edge = stackalloc bool[4];
        for (int cj = 0; cj < cs; cj++)
        for (int ci = 0; ci < cs; ci++)
        {
            int x = Math.Min(ci * stride + stride / 2, side - 1), y = Math.Min(cj * stride + stride / 2, side - 1);
            if (key[TexelIndex(x, y, side)] <= 0) continue;
            wet[TexelIndex(ci, cj, cs)] = true;
            for (int a = 0; a < 4; a++)
            {
                (int ax, int ay) = FlowAxes[a];
                float m = MathF.Sqrt(ax * ax + ay * ay) / texelsPerM;
                int fore = Bank(key, side, x, y, ax, ay, reach), back = Bank(key, side, x, y, -ax, -ay, reach);
                width[a] = fore < 0 || back < 0 ? float.PositiveInfinity : (fore + back - 1) * m;
                edge[a] = fore == OffMap || back == OffMap;
            }
            int near = 0;
            for (int a = 1; a < 4; a++)
                if (width[a] < width[near]) near = a;
            float across = width[near];
            if (float.IsPositiveInfinity(across)) continue;
            int along = (near + 2) % 4;
            float run = width[along] / MathF.Max(across, 0.5f);
            // a probe that ran off the map says nothing (a channel leaving the area)
            float skew = MathF.Max(edge[(near + 1) % 4] ? 0f : width[(near + 1) % 4],
                                   edge[(near + 3) % 4] ? 0f : width[(near + 3) % 4]) / MathF.Max(across, 0.5f);
            float k = Smooth(FlowLongLo, FlowLongHi, run) * Smooth(FlowRunLoM, FlowRunHiM, width[along])
                    * (1f - Smooth(FlowSkewLo, FlowSkewHi, skew)) * (1f - Smooth(FlowNarrowM, FlowWideM, across));
            if (k <= 0f) continue;
            (int fx, int fy) = FlowAxes[along];
            // north to south (-y), or west to east (+x) when the channel lies east-west
            if (fy > 0 || (fy == 0 && fx < 0)) { fx = -fx; fy = -fy; }
            Vector2 dir = Vector2.Normalize(new Vector2(fx, fy));
            float speed = FlowFastMps + (FlowSlowMps - FlowFastMps) * Math.Clamp(across / FlowWideM, 0f, 1f);
            coarse[TexelIndex(ci, cj, cs)] = new Vector4(dir * (speed * k), across * k, k);
        }
        // the probes snap to eight headings: two box passes over the wet cells round the bends
        var tmp = new Vector4[cs * cs];
        for (int pass = 0; pass < 2; pass++)
        {
            for (int cj = 0; cj < cs; cj++)
            for (int ci = 0; ci < cs; ci++)
            {
                if (!wet[TexelIndex(ci, cj, cs)]) { tmp[TexelIndex(ci, cj, cs)] = default; continue; }
                Vector4 sum = default;
                int cnt = 0;
                for (int y = Math.Max(0, cj - 1); y <= Math.Min(cs - 1, cj + 1); y++)
                for (int x = Math.Max(0, ci - 1); x <= Math.Min(cs - 1, ci + 1); x++)
                    if (wet[TexelIndex(x, y, cs)]) { sum += coarse[TexelIndex(x, y, cs)]; cnt++; }
                tmp[TexelIndex(ci, cj, cs)] = sum / cnt;
            }
            (coarse, tmp) = (tmp, coarse);
        }
        for (int j = 0; j < side; j++)
        for (int i = 0; i < side; i++)
        {
            int at = j * side + i;
            if (key[at] <= 0) continue;
            Vector4 c = coarse[TexelIndex(Math.Min(i / stride, cs - 1), Math.Min(j / stride, cs - 1), cs)];
            float k = Math.Clamp(c.W, 0f, 1f);
            // the width was summed weighted by k; undo that so z reads in metres
            float across = k > 1e-3f ? c.Z / k : 0f;
            Vector2 move = new(c.X, c.Y);
            float d = dist[at];
            if (d < SurgeReachM && k < 1f)
            {
                // shoreward is down the distance field
                Vector2 g = new(Sample(dist, side, i + 1, j, d) - Sample(dist, side, i - 1, j, d),
                                Sample(dist, side, i, j + 1, d) - Sample(dist, side, i, j - 1, d));
                if (g.LengthSquared() > 1e-6f)
                    move -= Vector2.Normalize(g) * (SurgeMps * (1f - k) * (1f - Smooth(1f, SurgeReachM, d)));
            }
            flow[at] = new Vector4(move, across, k);
        }
    }

    private const int OffMap = -2;

    /// <summary>Texels from (x, y) along (ax, ay) to the first dry one; -1 when none lies within reach, and
    /// <see cref="OffMap"/> when the map ends first (an area's edge is no bank).</summary>
    private static int Bank(ReadOnlySpan<int> key, int side, int x, int y, int ax, int ay, int reach)
    {
        for (int s = 1; s <= reach; s++)
        {
            int px = x + ax * s, py = y + ay * s;
            if ((uint)px >= (uint)side || (uint)py >= (uint)side) return OffMap;
            if (key[TexelIndex(px, py, side)] <= 0) return s;
        }
        return -1;
    }

    private static float Sample(ReadOnlySpan<float> v, int side, int x, int y, float fallback)
        => (uint)x < (uint)side && (uint)y < (uint)side ? v[TexelIndex(x, y, side)] : fallback;

    private static float Smooth(float lo, float hi, float x)
    {
        if (float.IsPositiveInfinity(x)) return 1f;
        float t = Math.Clamp((x - lo) / (hi - lo), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>A 3x3 box mean of <paramref name="src"/> into <paramref name="dst"/>, over the in-map neighbours.</summary>
    internal static void Blur3(ReadOnlySpan<float> src, Span<float> dst, int side)
    {
        for (int j = 0; j < side; j++)
        for (int i = 0; i < side; i++)
        {
            float sum = 0f;
            int cnt = 0;
            for (int y = Math.Max(0, j - 1); y <= Math.Min(side - 1, j + 1); y++)
            for (int x = Math.Max(0, i - 1); x <= Math.Min(side - 1, i + 1); x++) { sum += src[TexelIndex(x, y, side)]; cnt++; }
            dst[TexelIndex(i, j, side)] = sum / cnt;
        }
    }

    /// <summary>The map's image on <paramref name="vk"/>, made and uploaded on the render thread when the map was
    /// rebuilt since; null while the map is not ready or the device refused it.</summary>
    internal static ImageId VkImage(VkBackend vk)
    {
        WaterSurfaceState s = _s;
        WaterSurfaceVkState v = _vk;
        if (v.Dev != vk) _vk = v = new WaterSurfaceVkState { Dev = vk };
        if (!s.Ready) return default;
        if (v.Uploaded == s.Serial && !v.Img.IsNull) return v.Img;
        if (v.Tried == s.Serial) return default;
        v.Tried = s.Serial;
        if (!v.Img.IsNull && v.Side != s.Side) { vk.Destroy(v.Img); v.Img = default; }
        if (v.Img.IsNull)
        {
            v.Img = vk.CreateImage(new ImageDesc(ImageKind.Tex2D, Format.Rgba32F, 2 * s.Side, s.Side, 1, 1, 1, 1,
                                                 ImageUse.Sampled | ImageUse.CopyDst, "vk water surface map"));
            v.Side = s.Side;
            v.Uploaded = -1;
            if (v.Img.IsNull) return default;
        }
        if (!vk.Upload(v.Img, 0, 0, MemoryMarshal.AsBytes(s.Packed.AsSpan(0, 2 * s.Side * s.Side)))) return default;
        v.Uploaded = s.Serial;
        return v.Img;
    }

    /// <summary>The map's nearest, clamped sampler on <paramref name="vk"/>.</summary>
    internal static SamplerId VkSampler(VkBackend vk)
    {
        WaterSurfaceVkState v = _vk;
        if (v.Dev != vk) _vk = v = new WaterSurfaceVkState { Dev = vk };
        if (v.Nearest.IsNull) v.Nearest = vk.CreateSampler(new SamplerDesc(Filter.Nearest, Filter.Nearest, MipMode.None, Wrap.Clamp));
        return v.Nearest;
    }
}
