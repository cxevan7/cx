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
/// texel the water's height, its key, metres to the nearest shore and that shore's sand share. Area-fixed, rebuilt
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

    /// <summary>The least |n.z| share of a water triangle's normal that counts as surface; a waterfall's sheet is steeper.</summary>
    internal const float Level = 0.7f;

    /// <summary>surfacemat.2da's Sand row (stock numbering, as <see cref="Weather.DrySurfaces"/> reads it). ponytail:
    /// a server that renumbers surfacemat.2da moves it; read the <c>Label</c> column if one ever does.</summary>
    internal const int SandSurface = 20;

    /// <summary>Most keys one map holds: the plugin copy carries a key in a byte.</summary>
    internal const int MaxKeys = 255;

    /// <summary>Ticks between looks at the scene: a part's class is known only once its textures land.</summary>
    private const int LookEvery = 30;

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
        DbId obj = SceneDb.PartObj[p];
        if (!SceneDb.Objects.Valid(obj)) return false;
        int o = obj.Index;
        if (SceneDb.ObjScene[o].Value != scene || !SceneDb.ObjVisible[o]) return false;
        if ((SceneDb.ObjFlags[o] & (ObjFlag.Creature | ObjFlag.Gui | ObjFlag.Sky)) != 0) return false;
        mesh = m;
        return true;
    }

    /// <summary>A fingerprint of the scene's water parts: each one's id (index and generation), recipe, diffuse and
    /// world matrix. A part spawned, freed, reclassified, retextured or moved changes it.</summary>
    private static ulong WaterHash(uint scene)
    {
        ulong h = 1469598103934665603UL;
        int high = SceneDb.Parts.High;
        for (int p = 0; p < high; p++)
        {
            if (!IsWater(p, scene, out _)) continue;
            h = Mix(h, SceneDb.Parts.IdAt(p).Value);
            h = Mix(h, (uint)SceneDb.PartRecipe[p]);
            h = Mix(h, SceneDb.PartTex(p, 0).Value);
            ref Matrix4x4 m = ref SceneDb.PartWorld[p];
            h = Mix(h, BitConverter.SingleToUInt32Bits(m.M11)); h = Mix(h, BitConverter.SingleToUInt32Bits(m.M12));
            h = Mix(h, BitConverter.SingleToUInt32Bits(m.M21)); h = Mix(h, BitConverter.SingleToUInt32Bits(m.M22));
            h = Mix(h, BitConverter.SingleToUInt32Bits(m.M33));
            h = Mix(h, BitConverter.SingleToUInt32Bits(m.M41)); h = Mix(h, BitConverter.SingleToUInt32Bits(m.M42));
            h = Mix(h, BitConverter.SingleToUInt32Bits(m.M43));
        }
        return h;
    }

    private static ulong Mix(ulong h, uint v) => (h ^ v) * 1099511628211UL;

    /// <summary>Build the map from the scene's water parts and walkmesh. Cold: allocates its arrays when the side grows.</summary>
    private static void Rebuild(uint scene, int tilesW, int tilesH)
    {
        long t0 = Stopwatch.GetTimestamp();
        WaterSurfaceState s = _s;
        s.Serial++;
        s.Keys.Clear();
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
            s.Packed = new Vector4[n];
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
                if (!Flat(a, b, c)) continue;
                RasterTop(z, key, side, s.OriginX, s.OriginY, a, b, c, k);
            }
        }
        int water = 0;
        for (int i = 0; i < n; i++)
            if (key[i] > 0) water++;
            else z[i] = 0f;
        if (water == 0)
        {
            AlloyRenderer._log?.Info($"WaterSurface: area {tilesW}x{tilesH} tiles holds no surface water ({Ms(t0):F1} ms)");
            return;
        }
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
        Span<Vector4> packed = s.Packed;
        for (int i = 0; i < n; i++) packed[i] = new Vector4(z[i], key[i], dist[i], share[i]);
        s.Ready = true;
        AlloyRenderer._log?.Info($"WaterSurface: rebuilt {side}x{side} -- {water} water texels, {s.Keys.Count} keys, "
                               + $"{sandTexels} sand texels ({Ms(t0):F1} ms)");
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
                    sbyte st = stamp[y * side + x];
                    if (st < 0 || st >= k) continue;
                    sum += z[y * side + x];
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

    /// <summary>A 3x3 box mean of <paramref name="src"/> into <paramref name="dst"/>, over the in-map neighbours.</summary>
    internal static void Blur3(ReadOnlySpan<float> src, Span<float> dst, int side)
    {
        for (int j = 0; j < side; j++)
        for (int i = 0; i < side; i++)
        {
            float sum = 0f;
            int cnt = 0;
            for (int y = Math.Max(0, j - 1); y <= Math.Min(side - 1, j + 1); y++)
            for (int x = Math.Max(0, i - 1); x <= Math.Min(side - 1, i + 1); x++) { sum += src[y * side + x]; cnt++; }
            dst[j * side + i] = sum / cnt;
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
            v.Img = vk.CreateImage(new ImageDesc(ImageKind.Tex2D, Format.Rgba32F, s.Side, s.Side, 1, 1, 1, 1,
                                                 ImageUse.Sampled | ImageUse.CopyDst, "vk water surface map"));
            v.Side = s.Side;
            v.Uploaded = -1;
            if (v.Img.IsNull) return default;
        }
        if (!vk.Upload(v.Img, 0, 0, MemoryMarshal.AsBytes(s.Packed.AsSpan(0, s.Side * s.Side)))) return default;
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
