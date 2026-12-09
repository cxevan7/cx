using System;
using System.Globalization;
using CX.Framework;
using CX.Graphics;

namespace CX.Alloy;

/// <summary>Fork-owned renderer knobs: tile-edge blending and model smoothing (texture upscaling is the aitex plugin's).
/// Declared in the renderer group from its static constructor (<see cref="DeclareFork"/>), so upstream's file meets one call.</summary>
internal static partial class Renderer
{
    /// <summary>The fork's knobs, filled by <see cref="DeclareFork"/> once <see cref="G"/> exists.</summary>
    private sealed class ForkKnobs
    {
        public Knob<bool> Smooth = null!;
        public Knob<float> TileBlend = null!;
    }
    private static readonly ForkKnobs _fork = new();

    internal static Knob<bool> Smooth => _fork.Smooth;
    internal static Knob<float> TileBlend => _fork.TileBlend;

    /// <summary>Declares the fork's knobs in <see cref="G"/>, where upstream's constructor calls it.</summary>
    private static void DeclareFork()
    {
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
