using System;
using System.Collections.Generic;
using System.Numerics;
using CX.Alloy.Db;
using CX.Alloy.Mdl;
using CX.Framework;

namespace CX.Alloy;

/// <summary>The water surface map's CPU build on a synthetic 20 m area: a 10 m pond at z 1 in its middle, a sand
/// bank west of it and grass on its other sides; then the falls onto that pond from hand-built upright sheets and
/// splash emitters. Oracle: the texel arithmetic of that layout, written by hand.</summary>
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
        Covered(check);
        Falls(check);
        log.Info(check.Ok ? "WaterSurface.SelfCheck: passed" : "WaterSurface.SelfCheck: FAILED");
    }

    /// <summary>A sea sheet at z 1 over no ground, a seabed, a beach that rises through it and a bridge deck.</summary>
    private static void Covered(Checker check)
    {
        float[] z = { 1f, 1f, 1f, 1f };
        int[] key = { 1, 1, 1, 1 };
        float[] top = { float.NegativeInfinity, 0.5f, 1.5f, 5f };
        int turned = WaterSurface.DryCovered(z, key, top);
        check.Expect(turned == 1 && key[0] == 1 && key[1] == 1 && key[2] == 0 && z[2] == 0f && key[3] == 1,
            $"only the beach over the sheet dries it ({turned} turned; keys {key[0]} {key[1]} {key[2]} {key[3]})");
    }

    /// <summary>Falls onto the 10 m pond at z 1 (texels 10..29). A sheet's foot midpoint lands on the texel under it:
    /// (9.6, 10.1) is texel (19, 20), centre (9.75, 10.25).</summary>
    private static void Falls(Checker check)
    {
        int n = Side * Side;
        var z = new float[n];
        var key = new int[n];
        z.AsSpan().Fill(float.NegativeInfinity);
        Quad(z, key, 5f, 5f, 15f, 15f, 1f, 1);
        var falls = new List<WaterSurface.Fall>();
        var into = new Vector4[WaterSurface.MaxFalls];

        check.Expect(WaterSurface.SheetFoot(new Vector3(8.1f, 10.1f, 0.5f), new Vector3(11.1f, 10.1f, 0.5f), new Vector3(11.1f, 10.1f, 6f), out var ft)
                     && Near(ft.Width, 3f) && Near(ft.Z, 0.5f) && Near(ft.Top, 6f),
            $"an upright triangle's foot is its bottom edge (width {ft.Width}, want 3; z {ft.Z}, top {ft.Top})");
        check.Expect(!WaterSurface.SheetFoot(new Vector3(0f, 0f, 1f), new Vector3(1f, 0f, 1f), new Vector3(0f, 1f, 1f), out _),
            "a flat triangle has no foot");

        // a 3 m sheet from z 6 down to 0.5, into the pond
        Sheet(falls, z, key, 8.1f, 11.1f, 10.1f, 0.5f, 6f);
        int c = WaterSurface.PackFalls(falls, into);
        check.Expect(c == 1 && Near(into[0].X, 9.75f) && Near(into[0].Y, 10.25f) && Near(into[0].Z, 1f) && Near(into[0].W, 1f),
            $"a sheet dropping into the pond is one full fall at (9.75, 10.25, 1) ({c}: {into[0]})");

        // a sheet ending 1 m short of the shore at x 5: its foot midpoint (2.5, 10.1) is 2.5 m off the water
        falls.Clear();
        Sheet(falls, z, key, 1f, 4f, 10.1f, 0.5f, 6f);
        check.Expect(WaterSurface.PackFalls(falls, into) == 0, $"a sheet far from water is no fall ({falls.Count})");

        // ...floating: its foot at 6, 5 m over the surface
        falls.Clear();
        Sheet(falls, z, key, 8.1f, 11.1f, 10.1f, 6f, 9f);
        check.Expect(WaterSurface.PackFalls(falls, into) == 0, $"a sheet ending 5 m over the pond is no fall ({falls.Count})");

        // two 1.5 m sheets side by side merge into the one 3 m fall; a 1 m sheet 4 m south stays its own, at w 1/3
        falls.Clear();
        Sheet(falls, z, key, 8.1f, 9.6f, 10.1f, 0.5f, 6f);
        Sheet(falls, z, key, 9.6f, 11.1f, 10.1f, 0.5f, 6f);
        Sheet(falls, z, key, 6.1f, 7.1f, 6.1f, 0.5f, 3f);
        c = WaterSurface.PackFalls(falls, into);
        check.Expect(c == 2 && Near(into[0].X, 9.75f) && Near(into[0].Y, 10.25f) && Near(into[0].W, 1f)
                     && Near(into[1].X, 6.75f) && Near(into[1].Y, 6.25f) && Near(into[1].W, 1f / 3f),
            $"adjacent sheets merge, widest first ({c}: {into[0]}, {into[1]})");

        // a splash is a tile's or a placeable's; an unnamed object (a spell's effect) or a creature sets none
        check.Expect(WaterSurface.SplashOwner(ObjFlag.Tile) && WaterSurface.SplashOwner(ObjFlag.Placeable)
                     && !WaterSurface.SplashOwner(ObjFlag.None) && !WaterSurface.SplashOwner(ObjFlag.Creature)
                     && !WaterSurface.SplashOwner(ObjFlag.Placeable | ObjFlag.Creature), "tiles' and placeables' splashes count, nothing else's");
        // a waterfall emitter 20 m over the pond (z 1) dropping mass 1 from rest falls t = sqrt(2 * 20 / 9.81) = 2.019 s:
        // with a 3 s life it lands under itself, texel (10.0..10.5) centre 10.25; with 1.5 s its particles die in the air
        falls.Clear();
        Splash(falls, z, key, new Vector3(10.1f, 10.1f, 21f), -Vector3.UnitZ, 0f, 3f, 1f);
        Splash(falls, z, key, new Vector3(10.1f, 12.6f, 21f), -Vector3.UnitZ, 0f, 1.5f, 1f);
        c = WaterSurface.PackFalls(falls, into);
        check.Expect(c == 1 && Near(into[0].X, 10.25f) && Near(into[0].Y, 10.25f) && Near(into[0].Z, 1f) && Near(into[0].W, 0.5f),
            $"a fall from 20 m lands under the emitter; one whose particles die first does not ({c}: {into[0]})");
        // launched sideways at 3 m/s from 2 m west of the pond: 3 * 2.019 = 6.06 m out, x 9.06, texel centre 9.25
        falls.Clear();
        Splash(falls, z, key, new Vector3(3f, 10.1f, 21f), Vector3.UnitX, 3f, 5f, 1f);
        // a weightless mist and a rising plume over the pond fall nowhere
        Splash(falls, z, key, new Vector3(12.1f, 12.1f, 1.3f), Vector3.UnitZ, 0f, 2f, 0f);
        Splash(falls, z, key, new Vector3(7.1f, 7.1f, 11f), Vector3.UnitZ, 1f, 5f, -1f);
        c = WaterSurface.PackFalls(falls, into);
        check.Expect(c == 1 && Near(into[0].X, 9.25f) && Near(into[0].Y, 10.25f),
            $"a sideways launch lands 6.06 m out; mist and a rising plume do not land ({c}: {into[0]})");
        check.Expect(WaterSurface.Drop(new Vector3(0f, 0f, 5f), -Vector3.UnitZ, 2f, 10f, 0f, 1f, out Vector2 dl) && Near(dl.X, 0f),
            "a weightless particle fired straight down still falls, at its own speed");

        // more falls than the cap keep the widest
        falls.Clear();
        for (int k = 0; k < WaterSurface.MaxFalls + 4; k++)
            falls.Add(new WaterSurface.Fall { Width = 0.5f + 0.1f * k, Land = new Vector3(k, 0f, 1f) });
        c = WaterSurface.PackFalls(falls, into);
        check.Expect(c == WaterSurface.MaxFalls && Near(into[0].X, WaterSurface.MaxFalls + 3) && Near(into[c - 1].X, 4f),
            $"the cap keeps the {WaterSurface.MaxFalls} widest ({c}, first {into[0].X}, last {into[c - 1].X})");

        check.Expect(WaterSurface.SeeThrough((int)AlloyClass.Blended, false) && WaterSurface.SeeThrough((int)AlloyClass.Additive, false)
                     && WaterSurface.SeeThrough((int)AlloyClass.Opaque, true) && !WaterSurface.SeeThrough((int)AlloyClass.Opaque, false)
                     && !WaterSurface.SeeThrough((int)AlloyClass.Water, true),
            "see-through is blended, additive or a graded diffuse, and never the water class");
        check.Expect(WaterSurface.ScrollsUv(UvModel(2, 0), 1) && !WaterSurface.ScrollsUv(UvModel(2, 2), 1)
                     && !WaterSurface.ScrollsUv(UvModel(1, 0), 1) && !WaterSurface.ScrollsUv(UvModel(2, 0), 0),
            "a UV-only animmesh pool of two frames scrolls; one with position frames, one frame, or another node does not");
    }

    /// <summary>An upright quad in the plane y = <paramref name="y"/> from x0 to x1, z lo to hi, as its two triangles' feet.</summary>
    private static void Sheet(List<WaterSurface.Fall> falls, float[] z, int[] key, float x0, float x1, float y, float lo, float hi)
    {
        Vector3 p0 = new(x0, y, lo), p1 = new(x1, y, lo), p2 = new(x1, y, hi), p3 = new(x0, y, hi);
        if (WaterSurface.SheetFoot(p0, p1, p2, out var f))
            WaterSurface.AddFall(falls, z, key, Side, 0f, 0f, f, WaterSurface.FallReachM, WaterSurface.FallAboveM, 0f);
        if (WaterSurface.SheetFoot(p0, p2, p3, out f))
            WaterSurface.AddFall(falls, z, key, Side, 0f, 0f, f, WaterSurface.FallReachM, WaterSurface.FallAboveM, 0f);
    }

    private static void Splash(List<WaterSurface.Fall> falls, float[] z, int[] key, Vector3 at, Vector3 axis, float speed, float life, float mass)
    {
        if (WaterSurface.SplashLanding(z, key, Side, 0f, 0f, at, axis, speed, life, mass, out Vector3 land))
            WaterSurface.AddFall(falls, z, key, Side, 0f, 0f, WaterSurface.SplashFoot(land), 0f, WaterSurface.SplashLandM, WaterSurface.SplashBelowM);
    }

    /// <summary>A two-node model whose one animation drives node 1 with <paramref name="uvFrames"/> UV frames and
    /// <paramref name="posFrames"/> position frames.</summary>
    private static ModelDef UvModel(int uvFrames, int posFrames)
    {
        var m = new ModelDef { Name = "cx_selfcheck_fall" };
        m.Nodes = new[]
        {
            new NodeDef { Name = "root", Index = 0, Parent = -1, Children = new[] { 1 }, Kind = NodeKind.Dummy },
            new NodeDef { Name = "sheet", Index = 1, Parent = 0, Kind = NodeKind.AnimMesh },
        };
        for (int i = 0; i < m.Nodes.Length; i++) m.NodeByName[m.Nodes[i].Name] = i;
        var am = new AnimMeshDef { SamplePeriod = 1f, Uvs = new Vector2[uvFrames][], Positions = new Vector3[posFrames][] };
        for (int f = 0; f < uvFrames; f++) am.Uvs[f] = new[] { new Vector2(0f, f) };
        for (int f = 0; f < posFrames; f++) am.Positions[f] = new[] { Vector3.Zero };
        m.Anims = new[]
        {
            new AnimDef { Name = "flow", Nodes = new[] { new AnimNode { Name = "root" }, new AnimNode { Name = "SHEET", Parent = 0, AnimMesh = am } } },
        };
        return m;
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
