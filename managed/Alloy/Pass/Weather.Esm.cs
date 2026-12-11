using System.Numerics;
using CX.Engine;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;

namespace CX.Alloy;

/// <summary>The bimodal snow shelter field: three compute passes downsample the 2048^2 cover map to 512^2
/// <c>(d_top, d_bot, f_open, 0)</c> and run a separable 1D bimodal Gaussian blur so roof edges, multi-height
/// overhangs, and leaf-cutout tree canopies feather smoothly at 4 texelFetches per fragment without Chebyshev
/// variance collapse or 8-tap cutout aliasing. Shares the snapshot-depth unit (14), re-bound at every lit
/// and grass program bind; the OIT accumulate takes that unit back, so blended draws fall back safely.</summary>
internal static unsafe partial class Weather
{
    /// <summary>Metres of depth separation that splits overhead roofs/canopies from ground beneath them.</summary>
    private const float SnowGapM = 0.75f;
    /// <summary>Soft depth transition thickness (metres) around <c>d_top</c> and <c>d_bot</c>, strictly below
    /// <see cref="SnowBaseLiftM"/> so open ground and roof tops read exact 1.0.</summary>
    private const float SnowSoftZM = 0.22f;
    /// <summary>Vertical bias (metres) lifting sample height slightly above ground/roof surfaces.</summary>
    private const float SnowBaseLiftM = 0.30f;
    /// <summary>The water roof in the snow field: metres above the water it sits (past the base lift plus the soft band,
    /// so a bed just under the surface reads as under a roof), and how far above the water a sample still counts.</summary>
    private const float WaterRoofLiftM = 0.9f, WaterRoofAboveM = 0.05f;
    /// <summary>Additional vertical slope compensation per tan(slope) proportional to blur sigma.</summary>
    private const float SnowSlopeLiftScale = 1.15f;
    /// <summary>Maps <see cref="CoverSoft"/> (metres feather) to separable Gaussian sigma (metres).</summary>
    private const float SnowSigmaShare = 0.65f, SnowSigmaMinM = 0.20f;
    private const int SnowFieldMax = 512;

    internal static int EsmBakes;
    /// <summary>The cover map's side at its last bake: what a knob-driven shelter re-bake sizes the cache by.</summary>
    private static int _coverMapSize;

    /// <summary>Per lit / grass program bind: the bimodal snow field parameters on its unit (0 = none).
    /// Under OIT the unit is NOT touched: the pass bound the opaque depth there and the list program's early-Z
    /// fetches it by pixel -- a top-down map in its place discards in a screen-glued shape. Those draws take
    /// the live fallback test.</summary>
    internal static void BindEsm(int locParams, bool oit)
    {
        bool on = !oit && EsmOk && Cover.V && CasterPass.CoverFresh;
        if (locParams >= 0) LooseBlock.Set(locParams, _vks.SnowSoftZ, _vks.SnowBaseLift, on ? 1f : 0f, _vks.SnowSlopeLift);
    }

    /// <summary>The cover map is gone with its bake (area edge, flush failure): so is the snow field.</summary>
    internal static void EsmRelease() { _vks.EsmValid = false; _vks.FilteredBake = -1; ShelterRelease(); }

    /// <summary>A plain-depth copy of this cover bake is held, on whichever backend draws.</summary>
    private static bool CoverDepthOk => _vks.EsmValid;

    /// <summary>The snow field's water roof: high enough over the water that a bed just under it reads as roofed, and
    /// read from every gathered sample.</summary>
    private static void WaterRoofSelfCheck(Checker check)
    {
        check.Expect(WaterRoofLiftM > SnowBaseLiftM + SnowSoftZM + WaterRoofAboveM && WaterRoofLiftM > SnowGapM,
          "the water roof clears the base lift and soft band, and splits from the bed as its own mode");
        string c = ShaderSource.Get("cx_wx_snowdn_c.glsl");
        check.Expect(c.Contains("if (w.g <= 0.0 || p.z > w.r + uWaterLift.y) return d;")
          && c.Contains("return min(d, c.z / c.w * 0.5 + 0.5);") && CountOf(c, "CxWaterRoof4(textureGather(") == 4,
          "each of the four gathers lifts its samples at or under the water to the roof, and leaves the banks");
    }

    private static int CountOf(string s, string what)
    {
        int n = 0;
        for (int at = s.IndexOf(what, StringComparison.Ordinal); at >= 0; at = s.IndexOf(what, at + what.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
