using CX.Engine;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Alloy.Db;
using CX.Framework;

namespace CX.Alloy;

/// <summary>Fork-owned: the foliage, painted-water and plugin-map lanes each draw record carries, kept out of
/// <c>AlloyRenderer.Db.cs</c> so upstream merges meet one call.</summary>
public sealed unsafe partial class AlloyRenderer
{
    /// <summary>The foliage lanes (<see cref="DrawRecipe.Leaf"/>) in leaf.xy, laid out as cx_leaf.glsl reads them: leaf.x the
    /// canopy centre's x and y, leaf.y its z and a code, each pair as two halves. The code is the canopy radius for foliage
    /// that sways, <see cref="LeafStill"/> minus it for foliage that does not, -1 a thin card, -2/-3 why refused, 0 none.
    /// A creature's or effect's part (emi.w -1, <see cref="DbWriteStable"/>) takes none. True when a lane moved.</summary>
    private static bool DbWriteLeaf(ref DrawRecordBlock r, int i)
    {
        int recipe = _oDbRecipe[i];
        byte leaf = Lighting.Leaves.V && _oLit[i] && r.EmiW >= 0f ? DrawRecipe.Leaf(recipe) : DrawRecipe.LeafNone;
        Vector3 c = leaf == DrawRecipe.LeafFoliage ? DrawRecipe.Centre(recipe) : default;
        float code = leaf == DrawRecipe.LeafFoliage
                     ? (Lighting.LeafWind.V ? MathF.Max(DrawRecipe.Radius(recipe), 0.1f) : LeafStill - DrawRecipe.Radius(recipe))
                   : leaf == DrawRecipe.LeafThin ? -1f
                   // water.surfaces: painted water takes its own code (cx_leaf.glsl CX_WATER_LOOK), outside every leaf range
                   : _oLit[i] && r.EmiW >= 0f && DrawRecipe.WaterLook(recipe) ? WaterLookCode
                   : Lighting.Leaves.V && DrawRecipe.LeafWhy(recipe) != DrawRecipe.LeafWhyNone ? -1f - DrawRecipe.LeafWhy(recipe) : 0f;
        uint xy = Halves(c.X, c.Y), zw = Halves(c.Z, code);
        float plug = DrawRecipe.PluginMapped(recipe) ? 1f : 0f;   // cx_plug_ai.glsl's `derived`: the slot mask has no exact bit left
        bool moved = BitConverter.SingleToUInt32Bits(r.Leaf.X) != xy || BitConverter.SingleToUInt32Bits(r.Leaf.Y) != zw || r.Leaf.Z != plug;
        r.Leaf.X = BitConverter.UInt32BitsToSingle(xy); r.Leaf.Y = BitConverter.UInt32BitsToSingle(zw); r.Leaf.Z = plug;
        return moved;
    }

    /// <summary>cx_leaf.glsl's CX_LEAF_STILL: a foliage code at or below it does not sway.</summary>
    internal const float LeafStill = -10f;
    /// <summary>cx_leaf.glsl's CX_WATER_LOOK: painted water (<see cref="DrawRecipe.WaterLook"/>), between the leaf codes.</summary>
    internal const float WaterLookCode = -5f;

    /// <summary>Two floats as GLSL's packHalf2x16 lays them out: <paramref name="lo"/> in the low half. Compared as bits by
    /// the caller, because two halves can spell a NaN float, which never equals itself.</summary>
    private static uint Halves(float lo, float hi)
        => BitConverter.HalfToUInt16Bits((Half)lo) | (uint)BitConverter.HalfToUInt16Bits((Half)hi) << 16;
}
