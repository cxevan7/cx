using CX.Engine;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Alloy.Db;
using CX.Framework;

namespace CX.Alloy;

/// <summary>Fork-owned: the look and plugin-map lanes each draw record carries, kept out of <c>AlloyRenderer.Db.cs</c>
/// so upstream merges meet one call. leaf.w is the cx.creature coat.</summary>
public sealed unsafe partial class AlloyRenderer
{
    /// <summary>The recipe's cx.look lanes (<see cref="DrawRecipe.LookX"/>, <see cref="DrawRecipe.LookY"/>) into leaf.xy, as
    /// cx_leaf.glsl reads them, on a lit scenery part only: a creature's or effect's part (emi.w -1,
    /// <see cref="DbWriteStable"/>) and an unlit one take none. True when a lane moved. Hot: two array reads.</summary>
    private static bool DbWriteLeaf(ref DrawRecordBlock r, int i)
    {
        int recipe = _oDbRecipe[i];
        bool scenery = _oLit[i] && r.EmiW >= 0f;
        uint xy = scenery ? DrawRecipe.LookX(recipe) : 0u, zw = scenery ? DrawRecipe.LookY(recipe) : 0u;
        float plug = DrawRecipe.PluginMapped(recipe) ? 1f : 0f;   // cx_plug_ai.glsl's `derived`: the slot mask has no exact bit left
        float coat = CoatOf(i);
        bool moved = BitConverter.SingleToUInt32Bits(r.Leaf.X) != xy || BitConverter.SingleToUInt32Bits(r.Leaf.Y) != zw || r.Leaf.Z != plug
                     || r.Leaf.W != coat;
        r.Leaf.X = BitConverter.UInt32BitsToSingle(xy); r.Leaf.Y = BitConverter.UInt32BitsToSingle(zw); r.Leaf.Z = plug; r.Leaf.W = coat;
        return moved;
    }

    /// <summary>The cx.creature coat (<see cref="CreatureCoat"/>) slot <paramref name="i"/>'s record carries in leaf.w: its
    /// body's, on a lit opaque or cutout part of a creature or of anything riding one (a VFX hat included); 0 on a
    /// blended, additive, unlit or glowing part and on everything no creature carries. Hot: one flag read until a coat is set.</summary>
    private static float CoatOf(int i)
    {
        if (!CreatureCoat.Any || !_oLit[i] || _oCls[i] > (byte)AlloyClass.Cutout) return 0f;
        int part = _oDbPart[i];
        if ((uint)part >= (uint)SceneDb.MaxParts) return 0f;
        Vector3 glow = SceneDb.PartSelfIllum[part];
        if (MathF.Max(glow.X, MathF.Max(glow.Y, glow.Z)) > CoatGlowCap) return 0f;
        return CreatureCoat.OfObject(SceneDb.PartObj[part]);
    }

    /// <summary>The self-illumination past which a part is a glow (a lit glowing VFX), which takes no coat.</summary>
    private const float CoatGlowCap = 0.5f;

    /// <summary>True while slot <paramref name="i"/>'s record holds the coat it should: a settled slot whose body's coat
    /// moved is staged again, so its leaf.w follows (a still body's rigid hat settles like any part).</summary>
    private static bool CoatHeld(int i) => !CreatureCoat.Any || _dData[i].Leaf.W == CoatOf(i);
}
