using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CX.Alloy;
using CX.Alloy.Db;
using CX.Alloy.Seam;
using CX.Engine;
using CX.Framework;

namespace CX.Services.Plugins.Host;

/// <summary>sdk/services/cx_creature.h <c>CxCreature</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CxCreature
{
    public uint Id;
    public int Flags;
    public Vector3 Pos, Vel;
    public float Radius, Height;
}

/// <summary>sdk/services/cx_creature.h <c>CxCreatureService</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CxCreatureTable
{
    public uint Version, Size;
    public delegate* unmanaged[Cdecl]<float, float, float, CxCreature*, int, int> Nearby;
    /// <summary>Version 2.</summary>
    public delegate* unmanaged[Cdecl]<uint, float, int> SetCoat;
}

/// <summary>The <c>cx.creature</c> service: the creatures standing near a point as CX's scene database holds them (the
/// pass scene's visible creature bodies: their root position and hit box), with a velocity CX keeps from each body's
/// previous sample, and (v2) whether the server's damage level reads dead; set_coat hands a body's coat to its parts'
/// records (<see cref="CreatureCoat"/>).</summary>
internal sealed unsafe class CreatureHost : IPluginHostService
{
    public string Name => "cx.creature";
    public uint Version => 2;

    /// <summary>cx_creature.h flags.</summary>
    internal const int FlagFresh = 1, FlagDown = 2, FlagLevel = 4;
    /// <summary>Where the damage level row sits in the flags (bits 8..15), valid with <see cref="FlagLevel"/>.</summary>
    internal const int LevelShift = 8;
    /// <summary>The <c>damagelevels.2da</c> row the server sends for a dead creature (<see cref="EngineLayout.StatsDamage"/>).</summary>
    internal const byte DeadLevel = 5;
    /// <summary>Bodies whose last sample a velocity is taken from, direct-mapped by id: a bucket that changes hands
    /// restarts at no velocity.</summary>
    internal const int Buckets = 256;
    /// <summary>Seconds past which a body's last sample is too old to take a velocity from.</summary>
    internal const float StaleSec = 0.5f;
    /// <summary>Seconds under which a second sample is the same frame's: its velocity stands.</summary>
    internal const float SameSampleSec = 0.001f;
    /// <summary>The hit box's half-size a body's radius is clamped to, metres.</summary>
    internal const float MinRadius = 0.1f, MaxRadius = 6f;
    /// <summary>The most creatures one query lists: a larger cap is clamped.</summary>
    internal const int MaxList = 64;

    /// <summary>One body's last sample.</summary>
    private struct Sample
    {
        public uint Id;
        public Vector3 Pos, Vel;
        public long Ticks;
    }

    private sealed class CreatureHostState
    {
        public readonly Sample[] Samples = new Sample[Buckets];
        public int[] Candidates = new int[1024];
        /// <summary>Each listed creature's hit box so far, its parts' union, by list slot.</summary>
        public readonly Vector3[] Lo = new Vector3[MaxList], Hi = new Vector3[MaxList];
        public CxCreatureTable* Table;
    }

    private static readonly CreatureHostState _s = new();

    public void Prepare(HookService hooks, ExtenderLog log) { }

    public void* Table(string pluginId)
    {
        if (_s.Table != null) return _s.Table;
        var t = (CxCreatureTable*)NativeMemory.AllocZeroed((nuint)sizeof(CxCreatureTable));
        t->Version = Version;
        t->Size = (uint)sizeof(CxCreatureTable);
        t->Nearby = &HNearby;
        t->SetCoat = &HSetCoat;
        _s.Table = t;
        return t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HNearby(float x, float y, float radius, CxCreature* out_, int cap)
        => out_ == null || cap <= 0 || !float.IsFinite(x) || !float.IsFinite(y) || !(radius > 0f) ? 0
         : Nearby(new Vector2(x, y), radius, out_, cap, Stopwatch.GetTimestamp());

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HSetCoat(uint id, float amount) => CreatureCoat.Set(id, amount) ? 0 : -1;

    /// <summary>Up to <paramref name="cap"/> creature bodies of the pass scene within <paramref name="radius"/> metres of
    /// <paramref name="at"/>, the nearest kept when there are more. Hot: no allocation past the candidate list's rare growth.</summary>
    internal static int Nearby(Vector2 at, float radius, CxCreature* out_, int cap, long now)
    {
        cap = Math.Min(cap, MaxList);
        DbId scene = AlloyRenderer._dbPassScene;
        if (!SceneDb.Scenes.Valid(scene)) return 0;
        int n = 0;
        if ((DbGrid.Filed + DbGrid.Movers + DbGrid.Unboxed) > 0 && DbGrid.Refused == 0)
        {
            Span<CullPlane> box = stackalloc CullPlane[6];
            box[0] = new CullPlane(Vector3.UnitX, -(at.X - radius));
            box[1] = new CullPlane(-Vector3.UnitX, at.X + radius);
            box[2] = new CullPlane(Vector3.UnitY, -(at.Y - radius));
            box[3] = new CullPlane(-Vector3.UnitY, at.Y + radius);
            box[4] = CullPlane.KeepsEverything;
            box[5] = CullPlane.KeepsEverything;
            int got = DbGrid.Query(box, 1f, _s.Candidates, 0);
            if (got >= _s.Candidates.Length && _s.Candidates.Length < SceneDb.MaxObjects)
            {
                _s.Candidates = new int[SceneDb.MaxObjects];
                got = DbGrid.Query(box, 1f, _s.Candidates, 0);
            }
            for (int k = 0; k < got; k++) Visit(_s.Candidates[k], scene, at, radius, out_, cap, ref n, now);
        }
        else
            for (int i = 1; i < SceneDb.Objects.High; i++) Visit(i, scene, at, radius, out_, cap, ref n, now);
        return n;
    }

    /// <summary>Object <paramref name="o"/>'s creature into the list when it is a visible part of one in range: appended
    /// while there is room, else in place of the farthest one held when it is nearer. A creature built of parts (body,
    /// head, armour, a held weapon) is listed once, at its root's position, its hit box the union of the parts seen.</summary>
    private static void Visit(int o, DbId scene, Vector2 at, float radius, CxCreature* out_, int cap, ref int n, long now)
    {
        int root = Part(o, scene);
        if (root < 0) return;
        Vector3 lo = SceneDb.HitObjBMin[o], hi = SceneDb.HitObjBMax[o];
        uint id = SceneDb.Objects.IdAt(root).Value;
        for (int k = 0; k < n; k++)
        {
            if (out_[k].Id != id) continue;
            _s.Lo[k] = Vector3.Min(_s.Lo[k], lo);
            _s.Hi[k] = Vector3.Max(_s.Hi[k], hi);
            Size(ref out_[k], _s.Lo[k], _s.Hi[k]);
            return;
        }
        Vector3 p = SceneDb.ObjPos[root];
        float d2 = Vector2.DistanceSquared(new Vector2(p.X, p.Y), at);
        if (!(d2 <= radius * radius)) return;
        int slot = n;
        if (n == cap)
        {
            slot = -1;
            float far = d2;
            for (int k = 0; k < n; k++)
            {
                float dk = Vector2.DistanceSquared(new Vector2(out_[k].Pos.X, out_[k].Pos.Y), at);
                if (dk > far) { far = dk; slot = k; }
            }
            if (slot < 0) return;
        }
        else n++;
        _s.Lo[slot] = lo;
        _s.Hi[slot] = hi;
        out_[slot] = new CxCreature { Id = id, Pos = p, Vel = Velocity(id, p, now, out bool fresh),
                                      Flags = (fresh ? FlagFresh : 0) | LevelFlags(SceneDb.Objects.IdAt(root)) };
        Size(ref out_[slot], lo, hi);
    }

    /// <summary>A listed creature's radius and height from its hit box so far.</summary>
    private static void Size(ref CxCreature c, Vector3 lo, Vector3 hi)
    {
        c.Radius = Math.Clamp(MathF.Max(hi.X - lo.X, hi.Y - lo.Y) * 0.5f, MinRadius, MaxRadius);
        c.Height = MathF.Max(hi.Z - lo.Z, 0f);
    }

    /// <summary>The creature object <paramref name="o"/> is a drawn part of in <paramref name="scene"/> -- itself or up
    /// its attachment chain to the one the game called SetExternalDataType on, as AlloyRenderer's CreatureObj walks it --
    /// or -1: a live, visible model with a hit box, of a creature that hangs from nothing (a rider's mount lists it).</summary>
    private static int Part(int o, DbId scene)
    {
        if (!SceneDb.Objects.LiveAt(o) || SceneDb.ObjScene[o].Value != scene.Value) return -1;
        if ((SceneDb.ObjFlags[o] & (ObjFlag.Tile | ObjFlag.Sky | ObjFlag.Gui)) != 0) return -1;
        if (SceneDb.ObjKindOf[o] != ObjKind.Model || !SceneDb.ObjVisible[o] || !(SceneDb.HitObjBMin[o].X <= SceneDb.HitObjBMax[o].X)) return -1;
        DbId c = SceneDb.Objects.IdAt(o);
        for (int hop = 0; hop < MaxHops && SceneDb.Objects.Valid(c); hop++)
        {
            if ((SceneDb.ObjFlags[c.Index] & ObjFlag.Creature) != 0)
                return SceneDb.ObjScene[c.Index].Value == scene.Value && !SceneDb.Objects.Valid(SceneDb.ObjAttachTo[c.Index]) ? c.Index : -1;
            c = SceneDb.ObjAttachTo[c.Index];
        }
        return -1;
    }

    /// <summary>Body <paramref name="body"/>'s damage level row as flags: the row in bits 8..15 with <see cref="FlagLevel"/>,
    /// and <see cref="FlagDown"/> on the dead row; 0 when the body has no creature behind it. The row is the server's, read
    /// from the creature the game tied to the body's gob (<c>SetExternalData</c>, kind 5) through its stats; a server's own
    /// damagelevels.2da may add rows (bleed stages), which plugins read raw. CX reads no hit points (ADR-0060).</summary>
    internal static int LevelFlags(DbId body)
    {
        if (FacadeParts.ExternalDataType(body) != EngineLayout.GobKindCreature) return 0;
        nint game = FacadeParts.ExternalData(body);
        if (game == 0) return 0;
        CNWCCreatureStats stats = new CNWCCreature(game).Stats;
        return stats.IsNull ? 0 : Level(stats.Damage);
    }

    /// <summary>Damage level row <paramref name="row"/> as flags.</summary>
    internal static int Level(byte row) => FlagLevel | row << LevelShift | (row == DeadLevel ? FlagDown : 0);

    /// <summary>Attachment hops walked from a part to its creature, as the renderer's own walk takes.</summary>
    private const int MaxHops = 8;

    /// <summary>Body <paramref name="id"/>'s velocity from its last sample, which <paramref name="p"/> at <paramref name="now"/>
    /// replaces; zero and <paramref name="fresh"/> when there is none, or it is stale or another body's.</summary>
    internal static Vector3 Velocity(uint id, Vector3 p, long now, out bool fresh)
    {
        ref Sample s = ref _s.Samples[Bucket(id)];
        float dt = (float)((now - s.Ticks) / (double)Stopwatch.Frequency);
        fresh = s.Id != id || !(dt <= StaleSec) || dt < 0f;
        if (!fresh && dt < SameSampleSec) return s.Vel;
        Vector3 v = fresh ? Vector3.Zero : (p - s.Pos) / dt;
        if (!float.IsFinite(v.X + v.Y + v.Z)) v = Vector3.Zero;
        s = new Sample { Id = id, Pos = p, Vel = v, Ticks = now };
        return v;
    }

    /// <summary>The sample bucket body <paramref name="id"/> takes: a multiplicative hash's top byte.</summary>
    internal static int Bucket(uint id) => (int)(unchecked(id * 2654435761u) >> 24) & (Buckets - 1);

    /// <summary>For the self-check: forgets every sample.</summary>
    internal static void ForgetSelfCheck() => Array.Clear(_s.Samples);
}
