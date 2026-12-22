using System;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Engine;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;
using CX.Rhi;
using CX.Services.Plugins;
using CX.Services.Plugins.Host;

namespace CX.Alloy;

/// <summary>The area-transition highlight, owned. Vanilla (<c>Scene::DoHighlightTriggers</c> @0x462310)
/// stencils the trigger's extruded outline as a shadow volume and alpha-blends a frustum hull through it,
/// which needs a STENCIL buffer -- and a missing one paints the whole screen. This asks the same question in
/// one fullscreen pass with no stencil: the world point under each pixel against the prism, in DISPLAY space.
/// Which triggers light, and in what colour, is the <c>cx.highlight</c> service's frame point: with nothing on it,
/// the stock client's choice (the trigger under the cursor, in the colour the game set).</summary>
internal static unsafe partial class TriggerHighlight
{
    /// <summary>Highlighted outlines per frame, and outline points across all of them. Past either cap the rest go
    /// unhighlighted for the frame.</summary>
    internal const int MaxTriggers = 32, MaxPoints = 2048;

    /// <summary>The SSBO layout the fragment stage reads: <c>MaxTriggers</c> headers, <c>MaxTriggers</c> colours,
    /// <c>MaxTriggers</c> xy boxes, then the points. Mirrors <c>CX_TRIG_MAX</c> in <c>cx_hilitetrig_f.glsl</c>;
    /// <see cref="SelfCheck"/> is what keeps the two from drifting.</summary>
    private const int BoxBase = 2 * MaxTriggers;
    private const int PointBase = 3 * MaxTriggers;
    private const int Vec4s = PointBase + MaxPoints;
    private const uint BindTrig = SsboSlots.Trig;

    /// <summary>The frame's staged outlines, written on the game thread at the fold and read by the draw.</summary>
    private sealed class StageState
    {
        public readonly Vector4[] Stage = new Vector4[Vec4s];
        public int Count, Points;
        /// <summary>Open while the frame point runs: the only time a plugin's submit may stage.</summary>
        public bool Open;
        /// <summary>Folds that staged at least one outline, and draws that drew one, for the DB period line.</summary>
        public long Enrolled, Drawn;
    }

    private static readonly StageState _st = new();

    /// <inheritdoc cref="StageState.Enrolled"/>
    internal static long Enrolled => _st.Enrolled;
    /// <inheritdoc cref="StageState.Enrolled"/>
    internal static long Drawn => _st.Drawn;
    /// <summary>Outlines staged so far this frame.</summary>
    internal static int Staged => _st.Count;
    /// <inheritdoc cref="StageState.Open"/>
    internal static bool Open => _st.Open;

    /// <summary>Once per world frame, on the game thread and BEFORE the frame anchor: stage the frame's outlines from
    /// <see cref="Db.DbTriggers"/>' copies, never the engine objects. No in-view test: an unseen prism adds nothing.</summary>
    internal static void Enroll()
    {
        StageState s = _st;
        s.Count = 0; s.Points = 0;
        int point = HighlightHost.Frame;
        if (HookPoints.Hooked(point))
        {
            var ctx = new HighlightHost.FrameCtx { Triggers = Db.DbTriggers.Count };
            s.Open = true;
            try
            {
                if (!HookPoints.Before(point, &ctx)) EnrollHovered();
                HookPoints.After(point, &ctx);
            }
            finally { s.Open = false; }
        }
        else EnrollHovered();
        if (s.Count > 0) s.Enrolled++;
    }

    /// <summary>The stock client's choice: every trigger the game lit, in its own colour and lift.</summary>
    private static void EnrollHovered()
    {
        int n = Db.DbTriggers.Count;
        for (int i = 0; i < n && _st.Count < MaxTriggers; i++)
        {
            Db.DbTriggers.Entry t = Db.DbTriggers.At(i);
            if (Hovered(t)) Stage(t.Outline, t.Colour, t.Height);
        }
    }

    /// <summary>The engine's highlight bucket (<c>DoHighlightTriggers</c>' own filter): the transitions it can light.</summary>
    internal static bool InBucket(Db.DbTriggers.Entry t) => t.Highlighted && t.Half;

    /// <summary>The game lights a trigger by giving it a visible alpha: the one under the cursor.</summary>
    internal static bool Hovered(Db.DbTriggers.Entry t) => InBucket(t) && t.Colour.W > 0f;

    /// <summary>Stage one outline, its z band (<paramref name="h"/> above and below), xy box and colour. 0 when staged;
    /// -2 when a cap is full, -3 when the outline has under three points.</summary>
    internal static int Stage(Vector3[] pts, Vector4 colour, float h)
    {
        fixed (Vector3* p = pts) return Stage(p, pts.Length, colour, h);
    }

    /// <inheritdoc cref="Stage(Vector3[], Vector4, float)"/> <paramref name="pts"/> holds <paramref name="np"/> points.
    internal static int Stage(Vector3* pts, int np, Vector4 colour, float h)
    {
        StageState s = _st;
        if (pts == null || np < 3) return -3;
        if (s.Count >= MaxTriggers || s.Points + np > MaxPoints) return -2;
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        for (int p = 0; p < np; p++)
        {
            Vector3 w = pts[p];
            s.Stage[PointBase + s.Points + p].X = w.X;
            s.Stage[PointBase + s.Points + p].Y = w.Y;
            lo = Vector3.Min(lo, w); hi = Vector3.Max(hi, w);
        }
        s.Stage[s.Count] = new Vector4(s.Points, np, lo.Z - h, hi.Z + h);
        s.Stage[MaxTriggers + s.Count] = colour;
        s.Stage[BoxBase + s.Count] = new Vector4(lo.X, lo.Y, hi.X, hi.Y);
        s.Points += np;
        s.Count++;
        return 0;
    }

    /// <summary>The fragment stage, over the full-screen vertex stage.</summary>
    internal const string Fs = "cx_hilitetrig_f.glsl";

    /// <summary>The pass on Vulkan, over the screen after the post stack (Rust's record, <c>cx_alloy::highlight</c>): the
    /// staged outlines uploaded, then the frame's jittered depth read back at the unjittered pixel and placed through the
    /// unjittered <paramref name="vpClean"/>, so a decal edge stays put.</summary>
    internal static void DrawVk(VkBackend vk, CommandList cl, ImageId screen, ImageId depth, in Matrix4x4 vpClean, int* display,
                                ExtenderLog log)
    {
        StageState st = _st;
        if (st.Count == 0 || depth.IsNull) return;
        RustAlloyHlFrame f = AlloyRenderer.VkHlFrame(RustHost.HlTrigger, depth, in vpClean, display);
        f.Screen = screen.Value;
        f.ScreenFmt = (byte)PostChainVk.FormatOf(screen);
        f.TrigCount = st.Count;
        f.TrigPoints = st.Points;
        ReadOnlySpan<byte> staged = MemoryMarshal.AsBytes(new ReadOnlySpan<Vector4>(st.Stage, 0, PointBase + st.Points));
        RustAlloyHlOut o = AlloyRenderer.VkHlRun(vk, cl, ref f, staged, log);
        if (o.Status == RustHost.PassRecorded && o.Skipped == 0) st.Drawn++;
    }

    /// <summary>The SSBO layout is written twice -- here and in the GLSL -- and a silent disagreement reads
    /// every trigger's outline at its neighbour's offset. Asserted, not commented.</summary>
    internal static bool SelfCheck(ExtenderLog log)
    {
        string src = ShaderSource.Get(Fs);
        bool ok = src.Contains($"CX_TRIG_MAX = {MaxTriggers};")
               && src.Contains($"binding = {BindTrig})");
        log.Info(ok ? $"TriggerHighlight.SelfCheck: passed (CX_TRIG_MAX {MaxTriggers}, binding {BindTrig})"
                    : "TriggerHighlight.SelfCheck: FAILED -- cx_hilitetrig_f.glsl disagrees with the staged "
                    + "SSBO layout; the trigger highlight would read an outline at the wrong offset");
        return ok;
    }
}
