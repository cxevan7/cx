using CX.Alloy.Db;
using CX.Framework;

namespace CX.Alloy;

/// <summary>The coat's owner walk: a body's coat reaches what rides it -- a head, a VFX hat on the head, a held weapon, a
/// piece that inherited the creature kind, a rider on a mount -- and nothing else; a recycled id answers none. Oracle: the
/// attachment graph and values the check builds by hand.</summary>
internal static class CreatureCoatSelfCheck
{
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static bool SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "CreatureCoat.SelfCheck");
        var o = new DbId[7];
        try
        {
            for (int i = 0; i < o.Length; i++)
            {
                o[i] = SceneDb.Objects.Alloc();
                if (o[i].IsNull) return check.Skip("no object slots for the coat check");
                SceneDb.ObjFlags[o[i].Index] = ObjFlag.None;
                SceneDb.SetAttachTo(o[i].Index, default);
            }
            DbId body = o[0], head = o[1], hat = o[2], sword = o[3], piece = o[4], rider = o[5], stranger = o[6];
            SceneDb.ObjFlags[body.Index] = ObjFlag.Creature;
            SceneDb.ObjFlags[piece.Index] = ObjFlag.Creature;
            SceneDb.ObjFlags[rider.Index] = ObjFlag.Creature;
            SceneDb.SetAttachTo(head.Index, body);
            SceneDb.SetAttachTo(hat.Index, head);
            SceneDb.SetAttachTo(sword.Index, body);
            SceneDb.SetAttachTo(piece.Index, body);
            SceneDb.SetAttachTo(rider.Index, body);
            CreatureCoat.ForgetSelfCheck();
            check.Expect(!CreatureCoat.Any && CreatureCoat.OfObject(hat) == 0f, "no coat is set: every part answers none");
            check.Expect(!CreatureCoat.Set(stranger.Value, 0.5f) && !CreatureCoat.Set(0u, 0.5f) && !CreatureCoat.Set(body.Value, float.NaN),
                         "a coat for no creature, no id or no number is refused");
            check.Expect(CreatureCoat.Set(body.Value, 0.5f) && CreatureCoat.Any, "a body's coat is kept");
            float q = MathF.Round(0.5f * CreatureCoat.Steps) / CreatureCoat.Steps;
            check.Expect(CreatureCoat.OfObject(body) == q && CreatureCoat.OfObject(head) == q && CreatureCoat.OfObject(hat) == q
                         && CreatureCoat.OfObject(sword) == q,
                         "the body, its head, the VFX hat riding the head and the held weapon carry the body's coat");
            check.Expect(CreatureCoat.OfObject(piece) == q && CreatureCoat.OfObject(rider) == q,
                         "a piece that inherited the creature kind and a rider hold none of their own: the walk reaches the body");
            check.Expect(CreatureCoat.OfObject(stranger) == 0f, "an object nothing attaches to a creature carries no coat");
            check.Expect(CreatureCoat.Set(rider.Value, 0.25f) && CreatureCoat.OfObject(rider) != CreatureCoat.OfObject(body),
                         "a rider given its own coat keeps it");
            check.Expect(CreatureCoat.Set(body.Value, 2f) && CreatureCoat.OfObject(hat) == 1f, "a coat is clamped to 1");
            SceneDb.SetAttachTo(hat.Index, default);
            check.Expect(CreatureCoat.OfObject(hat) == 0f, "a hat taken off carries none");
            check.Expect(CreatureCoat.Set(piece.Value, 0.75f), "a creature-kind piece may be given a coat of its own");
            SceneDb.SetAttachTo(piece.Index, default);
            SceneDb.ObjFlags[piece.Index] = ObjFlag.None;
            SceneDb.Objects.Free(piece);
            check.Expect(!CreatureCoat.Set(piece.Value, 0.75f), "a dead id is refused");
            o[4] = SceneDb.Objects.Alloc();
            if (!o[4].IsNull)
            {
                SceneDb.ObjFlags[o[4].Index] = ObjFlag.Creature;
                check.Expect(o[4].Index != piece.Index || CreatureCoat.OfObject(o[4]) == 0f,
                             "a recycled index answers none for its new tenant");
            }
        }
        finally
        {
            for (int i = o.Length - 1; i >= 0; i--)
            {
                if (o[i].IsNull || !SceneDb.Objects.Valid(o[i])) continue;
                SceneDb.SetAttachTo(o[i].Index, default);
                SceneDb.ObjFlags[o[i].Index] = ObjFlag.None;
            }
            for (int i = o.Length - 1; i >= 0; i--) if (!o[i].IsNull && SceneDb.Objects.Valid(o[i])) SceneDb.Objects.Free(o[i]);
            CreatureCoat.ForgetSelfCheck();
        }
        log.Info(check.Ok ? "CreatureCoat.SelfCheck: passed" : "CreatureCoat.SelfCheck: FAILED");
        return check.Ok;
    }
}
