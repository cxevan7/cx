using System;
using System.Numerics;
using CX.Framework;

namespace CX.Alloy;

/// <summary>The water surface map's CPU build on a synthetic 20 m area: a 10 m pond at z 1 in its middle, a sand
/// bank west of it and grass on its other sides. Oracle: the texel arithmetic of that layout, written by hand.</summary>
internal static class WaterSurfaceSelfCheck
{
    private const int Side = 40;

    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void Run(ExtenderLog log)
    {
        var check = new Checker(log, "WaterSurface.SelfCheck");
        int n = Side * Side;
        var z = new float[n];
        var key = new int[n];
        z.AsSpan().Fill(float.NegativeInfinity);
        Quad(z, key, 5f, 5f, 15f, 15f, 1f, 1);
        Quad(z, key, 5f, 5f, 15f, 15f, 0.5f, 2);
        check.Expect(!WaterSurface.Flat(new Vector3(0f, 0f, 0f), new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, 1f)),
            "a waterfall's upright sheet is not surface");
        check.Expect(Key(key, 10f, 10f) == 1 && Key(key, 5.25f, 10f) == 1 && Key(key, 4.75f, 10f) == 0 && Key(key, 2f, 2f) == 0,
            $"the pond's texels hold key 1 and the bank none (centre {Key(key, 10f, 10f)}, west edge {Key(key, 5.25f, 10f)}, just past it {Key(key, 4.75f, 10f)})");
        check.Expect(Z(z, 10f, 10f) == 1f, $"the higher of two overlapping water sheets wins ({Z(z, 10f, 10f)}, want 1)");

        var top = new float[n];
        var surf = new int[n];
        top.AsSpan().Fill(float.NegativeInfinity);
        surf.AsSpan().Fill(-1);
        Quad(top, surf, 0f, 0f, 5f, 20f, 1.2f, WaterSurface.SandSurface);
        Quad(top, surf, 15f, 0f, 20f, 20f, 1.2f, 3);
        Quad(top, surf, 5f, 0f, 15f, 5f, 1.2f, 3);
        Quad(top, surf, 5f, 15f, 15f, 20f, 1.2f, 3);
        var sandDry = new byte[n];
        for (int i = 0; i < n; i++)
        {
            if (key[i] == 0) z[i] = 0f;
            if (key[i] == 0 && surf[i] == WaterSurface.SandSurface) sandDry[i] = 1;
        }
        WaterSurface.Dilate(z, key, Side, WaterSurface.DilateTexels, new sbyte[n]);
        check.Expect(Near(Z(z, 4.75f, 10f), 1f) && Near(Z(z, 3.25f, 10f), 1f) && Z(z, 2.75f, 10f) == 0f,
            $"the surface reaches four texels past the shore and no farther ({Z(z, 4.75f, 10f)}, {Z(z, 3.25f, 10f)}, {Z(z, 2.75f, 10f)})");
        check.Expect(Key(key, 4.75f, 10f) == 0, "dilation leaves the key alone");

        var dist = new float[n];
        var near = new float[n];
        var share = new float[n];
        WaterSurface.Chamfer(key, sandDry, dist, near, Side, WaterSurface.TexelsPerM, WaterSurface.MaxShoreM);
        WaterSurface.Blur3(near, share, Side);
        float edge = At(dist, 5.25f, 10.25f), mid = At(dist, 10.25f, 10.25f), part = At(dist, 7.25f, 10.25f);
        check.Expect(Near(edge, 0.5f) && Near(mid, 5f) && part > edge && part < mid && At(dist, 2f, 2f) == 0f,
            $"shore distance grows toward the middle: edge {edge} (0.5), 2 m in {part}, middle {mid} (5), dry 0");
        float west = At(share, 5.75f, 10.25f), east = At(share, 14.25f, 10.25f);
        check.Expect(west > 0.9f && east < 0.1f, $"sand share is ~1 by the sand bank ({west}) and ~0 by the grass ({east})");
        log.Info(check.Ok ? "WaterSurface.SelfCheck: passed" : "WaterSurface.SelfCheck: FAILED");
    }

    /// <summary>Two triangles spanning the axis-aligned rectangle at height <paramref name="h"/>.</summary>
    private static void Quad(float[] top, int[] tag, float x0, float y0, float x1, float y1, float h, int value)
    {
        WaterSurface.RasterTop(top, tag, Side, 0f, 0f, new Vector3(x0, y0, h), new Vector3(x1, y0, h), new Vector3(x1, y1, h), value);
        WaterSurface.RasterTop(top, tag, Side, 0f, 0f, new Vector3(x0, y0, h), new Vector3(x1, y1, h), new Vector3(x0, y1, h), value);
    }

    private static int Index(float x, float y) => (int)(y * WaterSurface.TexelsPerM) * Side + (int)(x * WaterSurface.TexelsPerM);
    private static int Key(int[] key, float x, float y) => key[Index(x, y)];
    private static float Z(float[] z, float x, float y) => z[Index(x, y)];
    private static float At(float[] f, float x, float y) => f[Index(x, y)];
    private static bool Near(float a, float b) => MathF.Abs(a - b) < 1e-4f;
}
