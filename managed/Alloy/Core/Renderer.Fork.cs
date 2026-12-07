using System;
using System.Globalization;
using CX.Framework;
using CX.Graphics;

namespace CX.Alloy;

/// <summary>Fork-owned renderer knobs: texture upscaling, tile-edge blending and model smoothing. Declared in the
/// renderer group from its static constructor (<see cref="DeclareFork"/>), so upstream's file meets one call.</summary>
internal static partial class Renderer
{
    /// <summary>The fork's knobs, filled by <see cref="DeclareFork"/> once <see cref="G"/> exists.</summary>
    private sealed class ForkKnobs
    {
        public Knob<bool> UpscaleAi = null!, Smooth = null!;
        public Knob<float> TileBlend = null!, UpscaleProtect = null!;
        public Knob<int> Upscale = null!, UpscaleFactor = null!, UpscaleModel = null!;
    }
    private static readonly ForkKnobs _fork = new();

    internal static Knob<bool> UpscaleAi => _fork.UpscaleAi;
    internal static Knob<bool> Smooth => _fork.Smooth;
    internal static Knob<float> TileBlend => _fork.TileBlend;
    internal static Knob<float> UpscaleProtect => _fork.UpscaleProtect;
    internal static Knob<int> Upscale => _fork.Upscale;
    internal static Knob<int> UpscaleFactor => _fork.UpscaleFactor;
    internal static Knob<int> UpscaleModel => _fork.UpscaleModel;

    /// <summary>Declares the fork's knobs in <see cref="G"/>, where upstream's constructor calls it.</summary>
    private static void DeclareFork()
    {
        _fork.Upscale = G.Dropdown("upscale", "Upscale small textures", new[] { 0, 256, 512, 1024 }, 512,
                             new[] { "off", "up to 256 px", "up to 512 px", "up to 1024 px" }, tier: Tier.Advanced,
                             changed: CX.Alloy.Db.TexRegistry.UpscaleChanged,
                             help: "Model textures this size or smaller -- DDS (DXT1, DXT3, DXT5, BC7) and TGA, and armour and clothing (PLT), never heads -- are rebuilt at twice the resolution as they load, edges kept crisp "
                                 + "and lightly sharpened, so stock textures hold up close. Each one takes four times the video memory, "
                                 + "and loading takes a little longer. Changes apply at once, so it doubles as a before-and-after switch.");
        _fork.UpscaleAi = G.Toggle("upscaleai", "AI texture upscaling", true, Tier.Advanced, changed: CX.Alloy.Db.TexRegistry.UpscaleChanged,
                             help: "Upscale small textures with an AI model on the graphics card (Real-ESRGAN, through DirectML), which "
                                 + "rebuilds edges and fine detail far better than the classic way. Each texture is done once, in the "
                                 + "background, and kept on disk. Needs a Direct3D 12 GPU; elsewhere the classic way is used.");
        _fork.UpscaleFactor = G.Dropdown("upscalefactor", "AI upscale size", new[] { 2, 4 }, 4, new[] { "2x", "4x" }, tier: Tier.Advanced,
                                   changed: CX.Alloy.Db.TexRegistry.UpscaleChanged,
                                   help: "How far the AI enlarges a texture of 512 px or less. 4x is the model's own scale and the sharpest, "
                                       + "for sixteen times that texture's memory; larger textures and the classic way always take 2x.");
        _fork.UpscaleModel = G.Dropdown("upscalemodel", "AI upscale model", new[] { 0, 1 }, 1, new[] { "compact", "full" }, tier: Tier.Advanced,
                                  changed: CX.Alloy.Db.TexRegistry.UpscaleChanged,
                                  help: "Which AI model rebuilds the textures. Full rebuilds fine surface grain -- stone, weave, wood -- and takes "
                                      + "about ten times the graphics card's time per texture, once; compact is quick and smooths fine texture "
                                      + "into clean shapes.");
        _fork.UpscaleProtect = G.Slider("upscaleprotect", "AI upscale: keep smooth areas smooth", 0f, 1f, 0.05f, 1f, tier: Tier.Advanced,
                                  changed: CX.Alloy.Db.TexRegistry.UpscaleChanged,
                                  help: "How far flat gradients keep the classic upscale, where an AI model can invent ripples. 0 takes the "
                                      + "AI everywhere, sharpest on soft textures; 1 protects every smooth area.");
        _fork.TileBlend = G.Slider("tileblend", "Blend ground across tile edges", 0f, 1f, 0.05f, 1f, tier: Tier.Advanced,
                             help: "Where two tiles' ground textures meet on the area's 10 m grid, they blend into each other over a "
                                 + "ragged band instead of meeting in a ruled line. Ground only: walls, props and figures keep their edges. "
                                 + "Needs Screen-space reflections on.");
        _fork.Smooth = G.Toggle("smooth", "Smooth rounded models", true, Tier.Advanced, Effect.Restart,
                          help: "Low-polygon rounded shapes on tiles and placeables -- columns, barrels, rocks, arches -- are curved "
                              + "out between their corners as they load, so their outlines stop looking faceted. Hard edges stay sharp. "
                              + "Armour and clothing parts round off too; heads and creatures are left as they are.");
    }
}
