using System;
using System.Numerics;
using CX.Engine;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>The area-transition highlight, owned. Vanilla (<c>Scene::DoHighlightTriggers</c> @0x462310)
/// stencils the trigger's extruded outline as a shadow volume and alpha-blends a frustum hull through it,
/// which needs a STENCIL buffer -- and a missing one paints the whole screen. This asks the same question in
/// one fullscreen pass with no stencil: the world point under each pixel against the prism, in DISPLAY space.</summary>
internal static unsafe partial class TriggerHighlight
{
    /// <summary>Highlighted triggers per frame, and outline points across all of them. The game lights only the
    /// trigger under the cursor (every other one carries alpha 0); <see cref="Always"/> lights every transition in
    /// the area, so the caps hold a busy area's worth. Past either cap the rest go unhighlighted for the frame.</summary>
    private const int MaxTriggers = 32, MaxPoints = 2048;

    /// <summary>The SSBO layout the fragment stage reads: <c>MaxTriggers</c> headers, <c>MaxTriggers</c> colours,
    /// <c>MaxTriggers</c> xy boxes, then the points. Mirrors <c>CX_TRIG_MAX</c> in <c>cx_hilitetrig_f.glsl</c>;
    /// <see cref="SelfCheck"/> is what keeps the two from drifting.</summary>
    private const int BoxBase = 2 * MaxTriggers;
    private const int PointBase = 3 * MaxTriggers;
    private const int Vec4s = PointBase + MaxPoints;
    private const uint BindTrig = SsboSlots.Trig;

    private static readonly Vector4[] _stage = new Vector4[Vec4s];
    private static int _count, _points;
    /// <summary>Enrolments that took at least one trigger (a non-zero highlight alpha), and draws that drew one,
    /// for the DB period line.</summary>
    internal static long Enrolled, Drawn;

    /// <summary>Until the game lights one, an idle transition takes this colour and lift: CX's own choice, a pale
    /// blue. Once any trigger is hovered, its colour and height are used instead.</summary>
    private static readonly Vector4 IdleFallback = new(0.35f, 0.45f, 1f, 0.45f);
    private const float IdleFallbackHeight = 1f;

    internal static readonly KnobGroup G = KnobGroup.Declare("transitions", "Graphics", "World",
        master: "Always show area transitions", masterDefault: true,
        masterHelp: "Every area transition in view is tinted, not only the one under the cursor. The one under the "
                  + "cursor stays at full strength. Off, only the hovered one shows, as in the stock client.",
        order: 348, title: "Area transitions");

    /// <summary>The feature's switch, <c>transitions.enabled</c>.</summary>
    internal static readonly Knob<bool> Always = G.Master!;

    /// <summary>How strong an idle transition's tint is, as a share of the hovered one's.</summary>
    internal static readonly Knob<float> IdleStrength = G.Slider("strength", "Strength when not hovered", 0.1f, 1f, 0.05f, 0.6f,
        help: "How strongly a transition you are not pointing at is tinted, compared with the one under the cursor.");

    private sealed class IdleState
    {
        public Vector4 Colour = IdleFallback;
        public float Height = IdleFallbackHeight;
    }

    private static readonly IdleState _idle = new();

    /// <summary>Declare the group at service start, so its settings load with the rest rather than on the first frame.</summary>
    internal static void Touch() { _ = Always; }

    /// <summary>Once per world frame, on the game thread and BEFORE the frame anchor: snapshot the highlighted
    /// triggers from <see cref="Db.DbTriggers"/>' copies, never the engine objects. No in-view test: an unseen prism
    /// adds nothing. The filter is the ALPHA, 0.0 for every trigger nobody points at.</summary>
    internal static void Enroll() => Enroll(Always.V);

    /// <inheritdoc cref="Enroll()"/> With <paramref name="always"/>, every world transition enrolls too: the hovered
    /// ones first, so where two overlap the hovered tint wins.
    internal static void Enroll(bool always)
    {
        _count = 0; _points = 0;
        int n = Db.DbTriggers.Count;
        // the idle tint's alpha is fixed: the hovered alpha fades with the cursor and would make every idle one flash
        float idleW = IdleFallback.W * IdleStrength.V;
        for (int i = 0; i < n && _count < MaxTriggers; i++)
        {
            Db.DbTriggers.Entry t = Db.DbTriggers.At(i);
            if (!Hovered(t)) continue;
            _idle.Colour = t.Colour with { W = IdleFallback.W };
            if (t.Height > 0f) _idle.Height = t.Height;
            // never dimmer than its idle tint, so a fading hover does not dip below the rest
            Stage(t, always ? t.Colour with { W = MathF.Max(t.Colour.W, idleW) } : t.Colour, t.Height);
        }
        if (always)
        {
            Vector4 idle = _idle.Colour with { W = idleW };
            int bucket = 0, lit = 0;
            for (int i = 0; i < n; i++)
            {
                Db.DbTriggers.Entry t = Db.DbTriggers.At(i);
                // area transitions only: the engine's bucket holds generic triggers too
                if (!InBucket(t) || !Db.SceneDb.Scenes.Valid(t.Scene) || !Db.SceneDb.SceneIsWorld[t.Scene.Index]) continue;
                bucket++;
                if (!IsTransition(t)) continue;
                lit++;
                if (Hovered(t) || _count >= MaxTriggers) continue;
                Stage(t, idle, t.Height > 0f ? t.Height : _idle.Height);
            }
            if (n != _said.Prisms || bucket != _said.Bucket || lit != _said.Lit)
            {
                _said.Prisms = n; _said.Bucket = bucket; _said.Lit = lit;
                Db.DbTriggers.Log?.Info($"TriggerHighlight: {lit} area transition(s) show always, of {bucket} trigger prism(s) in the "
                                        + $"engine's highlight bucket ({n} in all; unresolved ones stay dark until their trigger is read)");
            }
        }
        if (_count > 0) Enrolled++;
    }

    /// <summary>What the bucket line last said on cx.log, so it is said once per change.</summary>
    private sealed class SaidState { public int Prisms = -1, Bucket = -1, Lit = -1; }
    private static readonly SaidState _said = new();

    /// <summary>The engine's highlight bucket (<c>DoHighlightTriggers</c>' own filter): the transitions it can light.</summary>
    private static bool InBucket(Db.DbTriggers.Entry t) => t.Highlighted && t.Half;

    /// <summary>The game lights a trigger by giving it a visible alpha: the one under the cursor.</summary>
    private static bool Hovered(Db.DbTriggers.Entry t) => InBucket(t) && t.Colour.W > 0f;

    /// <summary>Stage one trigger's outline, z band, xy box and colour; skipped when it would pass the point cap.</summary>
    private static void Stage(Db.DbTriggers.Entry t, Vector4 colour, float h)
    {
        Vector3[] pts = t.Outline;
        int np = pts.Length;
        if (np < 3 || _points + np > MaxPoints) return;
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        for (int p = 0; p < np; p++)
        {
            Vector3 w = pts[p];
            _stage[PointBase + _points + p].X = w.X;
            _stage[PointBase + _points + p].Y = w.Y;
            lo = Vector3.Min(lo, w); hi = Vector3.Max(hi, w);
        }
        _stage[_count] = new Vector4(_points, np, lo.Z - h, hi.Z + h);
        _stage[MaxTriggers + _count] = colour;
        _stage[BoxBase + _count] = new Vector4(lo.X, lo.Y, hi.X, hi.Y);
        _points += np;
        _count++;
    }

    /// <summary>The Vulkan half: the program and the staged outline buffer on one device.</summary>
    private sealed class TrigVkState
    {
        public VkBackend? Dev;
        public GuiVkProg? Prog;
        public BufferId Buf;
        public int Count = -1, InvVp = -1, Unjitter = -1;
        public bool Tried, Live;
    }

    private static TrigVkState _vk = new();

    /// <summary>Drop the compiled trigger highlight program on <paramref name="vk"/> so a live shader edit rebuilds cleanly.</summary>
    internal static void DropPrograms(VkBackend vk)
    {
        TrigVkState s = _vk;
        if (s.Dev != vk) return;
        s.Prog?.Destroy(vk); s.Prog = null;
        s.Tried = false;
        s.Live = false;
    }

    /// <summary>The pass on Vulkan, over the screen after the post stack: the frame's jittered depth read back at the
    /// unjittered pixel and placed through the unjittered <paramref name="vpClean"/>, so a decal edge stays put.</summary>
    internal static void DrawVk(VkBackend vk, CommandList cl, ImageId screen, ImageId depth, in Matrix4x4 vpClean, int* display,
                                ExtenderLog log)
    {
        TrigVkState s = _vk;
        if (s.Dev != vk) _vk = s = new TrigVkState { Dev = vk };
        if (_count == 0 || depth.IsNull || !Matrix4x4.Invert(vpClean, out Matrix4x4 inv)) return;
        if (!s.Tried)
        {
            s.Tried = true;
            s.Prog = PostChainVk.Program(vk, PostChain.FullscreenVs, ShaderSource.Get("cx_hilitetrig_f.glsl"), "trigger highlight",
                                         q => { s.Count = q.Loc("uTrigCount"); s.InvVp = q.Loc("uInvVP"); s.Unjitter = q.Loc("uUnjitter"); }, log);
            if (s.Buf.IsNull)
                s.Buf = vk.CreateBuffer(new BufferDesc(Vec4s * sizeof(Vector4), BufferUse.Storage, MemoryKind.Upload, "vk trigger outlines"));
            if (s.Prog == null || s.Buf.IsNull)
            {
                s.Prog?.Destroy(vk);
                s.Prog = null;
                log.Always("TriggerHighlight: the Vulkan program or outline buffer was REFUSED (logged above) -- area transitions "
                         + "will not highlight on hover this session");
            }
        }
        if (s.Prog == null) return;
        int bytes = (PointBase + _points) * sizeof(Vector4);
        cl.UpdateBuffer(s.Buf, 0, System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<Vector4>(_stage, 0, PointBase + _points)));
        PostChainVk.Open(s.Prog);
        LooseBlock.Set(s.Count, _count);
        LooseBlock.Set(s.InvVp, inv);
        LooseBlock.Set(s.Unjitter, PostChain.JitterUv);
        int at = PostChainVk.Close(cl, s.Prog);
        PostChainVk.Draw(cl, s.Prog, PostChainVk.FormatOf(screen), PostChainVk.Blend.Over, screen, LoadOp.Load,
                         new Rect(display[0], display[1], display[2], display[3]), at,
                         new PostChainVk.Inputs(default, Depth: depth, Storage: new BufferBinding(BindTrig, s.Buf, 0, bytes)), log);
        Drawn++;
        if (s.Live) return;
        s.Live = true;
        log.Always($"TriggerHighlight: the Vulkan area-transition highlight is LIVE -- {_count} trigger(s), {_points} outline point(s) "
                 + "against the frame's depth over the screen");
    }


    /// <summary>The SSBO layout is written twice -- here and in the GLSL -- and a silent disagreement reads
    /// every trigger's outline at its neighbour's offset. Asserted, not commented.</summary>
    internal static bool SelfCheck(ExtenderLog log)
    {
        string src = ShaderSource.Get("cx_hilitetrig_f.glsl");
        bool ok = src.Contains($"CX_TRIG_MAX = {MaxTriggers};")
               && src.Contains($"binding = {BindTrig})");
        log.Info(ok ? $"TriggerHighlight.SelfCheck: passed (CX_TRIG_MAX {MaxTriggers}, binding {BindTrig})"
                    : "TriggerHighlight.SelfCheck: FAILED -- cx_hilitetrig_f.glsl disagrees with the staged "
                    + "SSBO layout; the trigger highlight would read an outline at the wrong offset");
        return ok;
    }
}
