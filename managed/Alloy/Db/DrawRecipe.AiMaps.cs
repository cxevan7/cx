using System;
using System.Numerics;
using CX.Alloy.Mdl;

namespace CX.Alloy.Db;

/// <summary>Fork-owned: the derived normal, roughness and height maps (light.ainormals, light.aimaterial, light.relief) a
/// recipe takes where its material names none. Kept out of <c>DrawRecipe.cs</c> so upstream merges meet one call.</summary>
internal static unsafe partial class DrawRecipe
{
    /// <summary>The recipe slots the derived maps fill beside <see cref="NormalRecipeSlot"/>.</summary>
    private const int RoughRecipeSlot = 3, HeightRecipeSlot = 4;
    /// <summary>Per recipe: its normal map was derived from the diffuse (light.aibump scales it).</summary>
    private static readonly bool[] _aiMap = new bool[Max];

    /// <summary>Does recipe <paramref name="r"/> draw a derived normal map; the record carries it in leaf.z.</summary>
    internal static bool AiMapped(int r) => (uint)r < Max && _aiMap[r];

    /// <summary>Does recipe <paramref name="r"/> take a derived normal map: a lit mesh with a plain or PLT diffuse, no content
    /// pair, not additive, no dangly or morphing motion, not a head by model or texture name (a face would crater; a recompiled head's root name can lose its <c>_head</c>) and not a portrait or screen texture.</summary>
    private static bool DerivesNormal(int r, NodeDef nd, int feat, bool additive)
        => Lighting.AiNormals.Boot && !additive && feat == 0 && !string.IsNullOrEmpty(TexName(r, 0))
           && nd.Kind is not (NodeKind.Dangly or NodeKind.AnimMesh) && !_declWater[r] && !IsHead(_model[r]?.Name)
           && !TexRegistry.HeadTexture(TexName(r, 0)) && !TexRegistry.ScreenTexture(TexName(r, 0));

    /// <summary>A character's head model (<c>p??#_head###</c>): faces keep their own look, whatever armour around them takes.</summary>
    internal static bool IsHead(string? model) => model != null && model.Contains("_head", StringComparison.OrdinalIgnoreCase);

    /// <summary>Slot <paramref name="s"/>'s texture once a missing normal, roughness or height map is derived from the diffuse.</summary>
    private static TexId DerivedMap(int r, int s, TexId id, NodeDef nd, int feat, bool additive, MtrDef? mtr, MeshDef mesh, ref int mask)
    {
        if (s == NormalRecipeSlot) _aiMap[r] = false;
        if (!id.IsNull) return id;
        // light.ainormals: a map-less slot 1 takes the normal map the registry derives from the diffuse
        bool derived = s == NormalRecipeSlot && DerivesNormal(r, nd, feat, additive);
        if (derived) { id = TexRegistry.Acquire(TexName(r, 0), cell: TexRegistry.NormalCell); mask |= MaskBitOf(s, feat); _aiMap[r] = true; }
        // light.relief: its height map beside it, which the lit stage's parallax march reads
        // light.aimaterial: its roughness map, which the synthesis takes as declared content
        if (s == RoughRecipeSlot && Lighting.AiMaterial.Boot && !Tex(r, NormalRecipeSlot).IsNull
            && string.IsNullOrEmpty(TexName(r, NormalRecipeSlot)) && SlotName(SpecRecipeSlot, mtr, mesh).Length == 0)
        { id = TexRegistry.Acquire(TexName(r, 0), cell: TexRegistry.RoughCell); mask |= MaskBitOf(s, feat); }
        if (s == HeightRecipeSlot && Lighting.AiRelief.Boot && !Tex(r, NormalRecipeSlot).IsNull
            && string.IsNullOrEmpty(TexName(r, NormalRecipeSlot)))
        { id = TexRegistry.Acquire(TexName(r, 0), cell: TexRegistry.HeightCell); mask |= MaskBitOf(s, feat); }
        return id;
    }
}
