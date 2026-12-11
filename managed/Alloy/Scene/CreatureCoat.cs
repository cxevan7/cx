using System;
using CX.Alloy.Db;

namespace CX.Alloy;

/// <summary>cx.creature's coat: one 0..1 value a plugin sets per creature body, carried as leaf.w in the records of the
/// body's lit opaque and cutout parts and of whatever rides it (head, held weapon, a hat or other VFX model) for the lit
/// stage's coat slot. Stamped with the body's full scene id, so a recycled object index never inherits a value.</summary>
internal static class CreatureCoat
{
    /// <summary>A coat is held in 1/255ths, so a slowly creeping value rewrites a record only when a step shows.</summary>
    internal const float Steps = 255f;
    /// <summary>Attachment hops walked from a part's object up to its body, as the renderer's own creature walk takes.</summary>
    internal const int MaxHops = 8;

    private sealed class CoatState
    {
        public readonly float[] Amount = new float[SceneDb.MaxObjects];
        /// <summary>The body id each amount was set for; a different id at the index answers no coat.</summary>
        public readonly uint[] Owner = new uint[SceneDb.MaxObjects];
        /// <summary>Set once any coat above 0 was set: until then no record pays for the walk.</summary>
        public bool Any;
    }

    private static readonly CoatState _s = new();

    /// <summary>True once any plugin set a coat above 0 this session.</summary>
    internal static bool Any => _s.Any;

    /// <summary>Sets body <paramref name="id"/>'s coat, clamped to 0..1; false (nothing kept) when the id is no live
    /// creature object or the amount is not a number. Main thread.</summary>
    internal static bool Set(uint id, float amount)
    {
        var d = new DbId(id);
        if (d.IsNull || !float.IsFinite(amount) || !SceneDb.Objects.Valid(d) || (SceneDb.ObjFlags[d.Index] & ObjFlag.Creature) == 0)
            return false;
        float q = MathF.Round(Math.Clamp(amount, 0f, 1f) * Steps) / Steps;
        _s.Owner[d.Index] = id;
        _s.Amount[d.Index] = q;
        if (q > 0f) _s.Any = true;
        return true;
    }

    /// <summary>The coat of the body object <paramref name="o"/> belongs to: up the attachment chain, the first creature
    /// object holding a coat set for its current id answers. A piece that inherited the creature kind (or a rider on a
    /// mount) holds none, so the walk goes on to the body the plugin was given. 0 when none does. Hot: no allocation.</summary>
    internal static float OfObject(DbId o)
    {
        if (!_s.Any) return 0f;
        for (int hop = 0; hop <= MaxHops && SceneDb.Objects.Valid(o); hop++)
        {
            int k = o.Index;
            if ((SceneDb.ObjFlags[k] & ObjFlag.Creature) != 0 && _s.Owner[k] == o.Value) return _s.Amount[k];
            o = SceneDb.ObjAttachTo[k];
        }
        return 0f;
    }

    /// <summary>For the self-checks: forgets every coat.</summary>
    internal static void ForgetSelfCheck()
    {
        Array.Clear(_s.Amount);
        Array.Clear(_s.Owner);
        _s.Any = false;
    }
}
