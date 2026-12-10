// Wakes: water that moves as creatures walk through it. A damped wave field over a window around the camera's focus runs
// on the GPU (cx.pass frame.compute), stirred by footfalls (cx.snow.stride) and moving bodies (cx.creature), held flat off
// the water (cx.snow walk_faces) and under ice (cx.water); the water stage reads it through cx.shader's wake slot.
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CX.PluginSdk;

namespace CX.Plugins.Wake;

internal static unsafe class Plugin
{
    /// <summary>The step's vec4 uniforms, in the order handed to cx.pass, and its source array.</summary>
    private static readonly string[] Uniforms = ["uWakeWin", "uWakeOrigin", "uWakeStep", "uWakeMask", "uWakeEdge", "uWakeFoam"];
    private const int UWin = 0, UOrigin = 1, UStep = 2, UMask = 3, UEdge = 4, UFoam = 5;
    private const string SourceArray = "uWakeSrc";
    /// <summary>The step's images: the two (h, h_prev) states it ping-pongs, and the water mask.</summary>
    private const int ImageA = 0, ImageB = 1, ImageMask = 2;
    /// <summary>The published image's name: the slot reads it as CX_PLUG_IMAGE_WAKE.</summary>
    private const string ImageName = "wake";
    /// <summary>How far out bodies stir the field: the window's half-diagonal.</summary>
    private const float BodyRange = Sim.Span * 0.71f;
    /// <summary>The slot's slope gain and foam gain at strength 1.</summary>
    private const float SlopeGain = 6f, FoamGain = 1f;
    /// <summary>The moving surface's settings, and its cell at each.</summary>
    private const int SurfaceOff = 0, SurfaceLow = 1, SurfaceHigh = 2;
    private const float SurfaceLowCell = 0.5f, SurfaceHighCell = 0.25f;
    /// <summary>How far the field's height lifts the moving surface: the field's units are metres.</summary>
    private const float HeightGain = 0.4f;
    /// <summary>How fast a wader's bow wave follows its velocity (1/s), and the smallest body that shoves one (m).</summary>
    private const float WaderEase = 6f, WaderMinRadius = 0.3f;

    private sealed class WakeState
    {
        public CxPassService* Ps;
        public CxShaderService* Sh;
        public CxWaterService* Wa;
        public CxSnowService* Sn;
        public CxCreatureService* Cr;
        public int Strength = -1, Quality = -1, Show = -1, Surface = -1, Sea = -1, Caps = -1, Shore = -1;
        public int Step = -1, ParamXf = -1, ParamLook = -1, ParamZ = -1, ParamSea = -1, ParamFallA = -1, ParamFallB = -1, Falls = -1;
        public int ParamBodyA = -1, ParamBodyB = -1, ParamBodyR = -1;
        /// <summary>The two wading bodies the shading shoves water for: their ids and smoothed velocities.</summary>
        public readonly uint[] WaderId = new uint[2];
        public readonly Vector2[] WaderVel = new Vector2[2];
        /// <summary>Where waterfalls land, as CX's surface map last listed them, and the map serial they came from.</summary>
        public readonly Vector4[] FallAt = new Vector4[16];
        public int FallCount;
        public long FallSerial = -1;
        /// <summary>cx.water v2 is here: the moving surface and CX's water map.</summary>
        public bool WaterV2;
        public readonly Mask.MaskState Mask = new();
        public readonly Sources.SourceState Src = new();
        public readonly Vector4[] Packed = new Vector4[Sim.ArrayLen];
        public readonly CxCreature[] Bodies = new CxCreature[Sim.MaxSources];
        /// <summary>The focus point the last record read, for /wake's report.</summary>
        public Vector2 Focus;
        public int BodyCount, SourceCount;
        /// <summary>The field: the image holding the latest state, its window cell and size, and whether it is flat.</summary>
        public int Cur = ImageA, Cells, WinX, WinY;
        public bool Flat = true;
        public float Acc;
        public long Last, Epoch = Stopwatch.GetTimestamp();
        public long Frames, Steps;
        public bool Said;
    }

    private static readonly WakeState _s = new();

    [UnmanagedCallersOnly(EntryPoint = "cx_plugin_init", CallConvs = [typeof(CallConvCdecl)])]
    private static int Init(CxHostTable* host, int self)
    {
        if (!Cx.Attach(host, self)) return 1;
        _s.Ps = Cx.Service<CxPassService>("cx.pass", 2);
        _s.Sh = Cx.Service<CxShaderService>("cx.shader", 1);
        _s.Wa = Cx.Service<CxWaterService>("cx.water", 1);
        _s.WaterV2 = _s.Wa != null && _s.Wa->Version >= 2 && _s.Wa->SetSurface != null;
        _s.Sn = Cx.Service<CxSnowService>("cx.snow", 1);
        _s.Cr = Cx.Service<CxCreatureService>("cx.creature", 1);
        if (_s.Ps == null || _s.Sh == null || _s.Wa == null || _s.Sn == null || _s.Cr == null)
        { Cx.Log("this CX lacks cx.pass 2, cx.shader, cx.water, cx.snow or cx.creature -- not loaded"); return 1; }
        _s.Strength = Cx.Slider("strength", "Wake strength", 0f, 2f, 0.05f, 1f,
            "How strongly creatures stir the water they walk through: the rings at each step, the wake behind a moving body "
            + "and the foam on their crests. 0 = still water.", CxAbi.TierAdvanced);
        _s.Quality = Cx.Choice("quality", "Wake detail", [Sim.QualityLow, Sim.QualityHigh], ["Low (50 cm)", "High (25 cm)"], Sim.QualityHigh,
            "The wave field's cell over the 64 m around you. Low costs a quarter as much and keeps only the broader waves.",
            CxAbi.TierAdvanced);
        _s.Show = Cx.Toggle("show", "Show the wave field", false,
            "Debug: paints the water in loud colours instead of shading it. Red/black checker = the wave field is not "
            + "running here, yellow = outside its window, blue = inside it, green = waves in it, magenta stripes = wind "
            + "waves are off, white stripes = the moving surface draws this water. Water left its normal colour is water "
            + "the plugin never reaches.", CxAbi.TierAdvanced);
        _s.Surface = Cx.Choice("surface", "Moving water", [SurfaceOff, SurfaceLow, SurfaceHigh], ["Off", "Low (50 cm)", "High (25 cm)"], SurfaceHigh,
            "Water that rises and falls under the waves and around whoever wades through it, over the 64 m around you. Off "
            + "keeps the water flat (the waves still bend its light). CX's own Moving water setting caps this.");
        _s.Sea = Cx.Slider("sea", "Wind waves", 0f, 2f, 0.05f, 1f,
            "How tall the wind raises waves on open water, from the area's wind. 0 = no wind waves.", CxAbi.TierAdvanced);
        _s.Caps = Cx.Slider("caps", "Whitecaps", 0f, 1f, 0.05f, 0.6f,
            "Foam on wind-wave crests in a strong wind.", CxAbi.TierAdvanced);
        _s.Shore = Cx.Slider("shore", "Shore break", 0f, 2f, 0.05f, 1f,
            "Small breaking waves and foam where open water meets the shore, strongest on sand.", CxAbi.TierAdvanced);
        _s.Falls = Cx.Toggle("falls", "Waterfall splashes", true,
            "Waterfalls pound the pools they land in: rings, churn and foam where the water hits.", CxAbi.TierAdvanced);
        _s.Step = DeclareStep(self);
        if (_s.Step < 0) { Cx.Log($"cx.pass refused the wave step ({_s.Step}) -- not loaded"); return 1; }
        int pub = _s.Ps->Publish(self, _s.Step, Pin(ImageName));
        if (pub < 0) { Cx.Log($"cx.pass refused to publish the wave field ({pub}) -- not loaded"); return 1; }
        _s.ParamXf = _s.Sh->Param(self, Pin("wake"));
        _s.ParamLook = _s.Sh->Param(self, Pin("wakelook"));
        _s.ParamZ = _s.Sh->Param(self, Pin("wakez"));
        _s.ParamSea = _s.Sh->Param(self, Pin("wakesea"));
        // the two falls nearest the focus, for their foam: a CX with fewer params left keeps the churn without it
        _s.ParamFallA = _s.Sh->Param(self, Pin("wakefa"));
        _s.ParamFallB = _s.Sh->Param(self, Pin("wakefb"));
        // the two nearest wading bodies' bow waves; without them the field's rings still run
        _s.ParamBodyA = _s.Sh->Param(self, Pin("wakeba"));
        _s.ParamBodyB = _s.Sh->Param(self, Pin("wakebb"));
        _s.ParamBodyR = _s.Sh->Param(self, Pin("wakebr"));
        int slot = _s.Sh->Splice(self, Pin("wake"), Pin(Glsl.Stage("wake_slot.glsl")));
        // the grid's height: a CX without the moving surface has no wavez slot, and its water stays flat
        if (_s.Sh->Splice(self, Pin("wavez"), Pin(Glsl.Stage("wake_z.glsl"))) < 0 || !_s.WaterV2)
        { _s.WaterV2 = false; Cx.Log("this CX has no moving water surface (cx.water 2, slot wavez): the water stays flat"); }
        // painted water (the looks plugin's wlook) takes the same field; a CX without the slot still has the water mesh
        int paint = _s.Sh->Splice(self, Pin("wakelit"), Pin(Glsl.Stage("wake_paint.glsl")));
        if (paint < 0) Cx.Log($"cx.shader has no wakelit slot ({paint}): painted water stays still");
        if (_s.ParamXf < 0 || _s.ParamLook < 0 || _s.ParamZ < 0 || _s.ParamSea < 0 || slot < 0)
        { Cx.Log($"cx.shader refused (params {_s.ParamXf}/{_s.ParamLook}/{_s.ParamZ}/{_s.ParamSea}, slot {slot}) -- not loaded"); return 1; }
        if (Cx.On("cx.snow.stride", CxAbi.After, &OnStride) < 0) Cx.Log("cx.snow.stride refused a callback: footfalls are made up from movement");
        Cx.Command("wake", "Says what the wave field is doing.", &OnStats);
        Cx.Command("wakecheck", "Runs the wake plugin's own checks.", &OnCheck);
        Cx.Log("loaded");
        return 0;
    }

    /// <summary>The wave step at frame.compute: its GLSL, two RGBA32F states (h, h_prev, foam) and the R32F water mask, the uniforms and the
    /// source array.</summary>
    private static int DeclareStep(int self)
    {
        CxPassImage* im = stackalloc CxPassImage[3];
        im[ImageA] = new CxPassImage { Width = Sim.Side, Height = Sim.Side, Format = CxPassAbi.Rgba32F };
        im[ImageB] = im[ImageA];
        im[ImageMask] = new CxPassImage { Width = Mask.Side, Height = Mask.Side, Format = CxPassAbi.R32F };
        byte** names = (byte**)NativeMemory.Alloc((nuint)(Uniforms.Length * sizeof(byte*)));
        for (int i = 0; i < Uniforms.Length; i++) names[i] = Pin(Uniforms[i]);
        var d = new CxComputeDesc
        {
            Size = (uint)sizeof(CxComputeDesc), Name = Pin("wake"), Point = Pin(CxPassAbi.FrameCompute), Cs = Pin(Glsl.Read("wake_cs.glsl")),
            Images = im, ImageCount = 3, Uniforms = names, UniformCount = Uniforms.Length, Array = Pin(SourceArray), ArrayLen = Sim.ArrayLen,
            Record = &OnRecord, User = null,
        };
        return _s.Ps->Compute(self, &d);
    }

    /// <summary>A NUL-terminated UTF-8 copy held for the process: init only.</summary>
    private static byte* Pin(string s)
    {
        byte[] b = Encoding.UTF8.GetBytes(s + "\0");
        byte* p = (byte*)NativeMemory.Alloc((nuint)b.Length);
        b.CopyTo(new Span<byte>(p, b.Length));
        return p;
    }

    private static float Now() => (float)((Stopwatch.GetTimestamp() - _s.Epoch) / (double)Stopwatch.Frequency);

    /// <summary>cx.snow.stride: a footfall that lands in the water rings it. The body's size and speed are the nearest
    /// body cx.creature listed last frame (the stride's id is the game's, not the scene's).</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnStride(void* user, void* ctx)
    {
        var c = (CxSnowStrideCtx*)ctx;
        float now = Now();
        _s.Src.LastStride = now;
        if (!Mask.WaterAt(_s.Mask, c->X, c->Y)) return CxAbi.Continue;
        var at = new Vector2(c->X, c->Y);
        float radius = Sources.RefRadius, speed = 0f, best = 1f;
        for (int i = 0; i < _s.BodyCount; i++)
        {
            ref readonly CxCreature b = ref _s.Bodies[i];
            float d = Vector2.Distance(at, new Vector2(b.Pos.X, b.Pos.Y));
            if (d < best) { best = d; radius = b.Radius; speed = new Vector2(b.Vel.X, b.Vel.Y).Length(); }
        }
        Sources.Footfall(_s.Src, at, radius, speed, now);
        return CxAbi.Continue;
    }

    /// <summary>cx.pass frame.compute: the substeps this frame owes, each a dispatch from one state image into the other.
    /// Render thread, every frame: allocates nothing except on the frame the water mask is rastered.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRecord(void* user, CxPassRec* rec)
    {
        WakeState s = _s;
        long t = Stopwatch.GetTimestamp();
        float frame = s.Last == 0 ? 0f : (t - s.Last) / (float)Stopwatch.Frequency;
        s.Last = t;
        s.Frames++;
        bool built = Mask.Tick(s.Mask, s.Sn);
        if ((s.WaterV2 && Mask.TickCover(s.Mask, s.Wa)) | built)
            fixed (float* w = s.Mask.Water) s.Ps->Upload(s.Step, ImageMask, w, s.Mask.Gen);
        float strength = Cx.GetFloat(s.Strength), ice = s.Wa->Ice(), calm = Sim.Calm(ice);
        bool water = s.Mask.WaterTexels > 0 && s.Mask.Scene == s.Sn->GroundScene();
        float show = Cx.GetBool(s.Show) ? 1f : 0f;
        Sea(water && ice < Sim.Frozen, 1f - calm);
        FallFoam(water && ice < Sim.Frozen);
        Waders(water && ice < Sim.Frozen && strength > 0f, strength * (1f - calm), frame);
        if (!water || strength <= 0f || ice >= Sim.Frozen) { Idle(rec, show); return; }
        int quality = Cx.GetInt(s.Quality), cells = Sim.Cells(quality);
        float dx = Sim.Dx(quality);
        int steps = Sim.Substeps(ref s.Acc, frame);
        if (steps == 0) return;
        Vector2 focus;
        s.Sn->Focus((float*)&focus);
        s.Focus = focus;
        (int wx, int wy) = Sim.WindowCell(focus, dx, cells);
        int shiftX = wx - s.WinX, shiftY = wy - s.WinY;
        bool restart = s.Flat || cells != s.Cells || Math.Abs(shiftX) >= cells || Math.Abs(shiftY) >= cells;
        Gather(focus, strength * (1f - calm));
        CxPassService* ps = s.Ps;
        fixed (Vector4* src = s.Packed) ps->SetArray(rec, src, s.SourceCount * 2);
        ps->Set(rec, UMask, Mask.TexelsPerM, Mask.Side, Mask.Side, s.SourceCount);
        ps->Set(rec, UEdge, Math.Max(cells / Sim.SpongeDiv, 1), Sim.SpongeKeep, Sim.Settle(), Sim.MaxHeight);
        ps->Set(rec, UOrigin, wx * dx, wy * dx, s.Mask.OriginX, s.Mask.OriginY);
        ps->Set(rec, UFoam, Sim.FoamKeep(), Sim.FoamPerChurn / Sim.SubDt, Sim.FoamBuild * Sim.SubDt, Sim.FoamSpread);
        if (restart && (Clear(rec) < 0 || Clear(rec) < 0)) return;
        float c2 = Sim.Courant2(dx), keep = Sim.Keep(ice);
        int groups = cells / Sim.Group;
        for (int i = 0; i < steps; i++)
        {
            bool first = i == 0 && !restart;
            ps->Set(rec, UWin, first ? shiftX : 0, first ? shiftY : 0, cells, dx);
            ps->Set(rec, UStep, c2, keep, -(steps - 1 - i) * Sim.SubDt, 0f);
            if (Dispatch(rec, groups) < 0) return;
        }
        ps->Show(rec, s.Cur);
        s.Flat = false;
        s.Cells = cells;
        s.WinX = wx;
        s.WinY = wy;
        s.Steps += steps;
        s.Sh->SetParam(s.ParamXf, wx * dx, wy * dx, 1f / (Sim.Side * dx), 1f);
        s.Sh->SetParam(s.ParamLook, SlopeGain, FoamGain * MathF.Min(strength, 1f), cells / (float)Sim.Side, show);
        if (!s.Said) { s.Said = true; Cx.Log($"LIVE -- {cells}x{cells} cells at {dx * 100f:F0} cm, {steps} substep(s) this frame"); }
    }

    /// <summary>The wind's sea and the moving surface around the focus, apart from the field: wind moves still water too.
    /// Off when there is no water or it is frozen.</summary>
    private static void Sea(bool on, float open)
    {
        WakeState s = _s;
        s.Sh->SetParam(s.ParamSea, Cx.GetFloat(s.Sea) * open, Cx.GetFloat(s.Caps), Cx.GetFloat(s.Shore) * open, on ? 1f : 0f);
        s.Sh->SetParam(s.ParamZ, on ? HeightGain : 0f, 0f, 0f, 0f);
        if (!s.WaterV2) return;
        int level = Cx.GetInt(s.Surface);
        if (!on || level == SurfaceOff) { s.Wa->SetSurface(Cx.Self, 0f, 0f, 0f, 0); return; }
        float cell = level == SurfaceHigh ? SurfaceHighCell : SurfaceLowCell;
        int cells = (int)(Sim.Span / cell);
        Vector2 focus;
        s.Sn->Focus((float*)&focus);
        // snapped to whole cells so the vertices hold still under the water as the camera moves
        float x0 = MathF.Floor((focus.X - Sim.Span * 0.5f) / cell) * cell, y0 = MathF.Floor((focus.Y - Sim.Span * 0.5f) / cell) * cell;
        s.Wa->SetSurface(Cx.Self, x0, y0, cell, cells);
    }

    /// <summary>The falls again when CX's map moved, and the nearest two's foam patches (x, y, radius, strength) for the
    /// shading. Their churn rides the field's sources.</summary>
    private static void FallFoam(bool on)
    {
        WakeState s = _s;
        if (s.WaterV2 && s.Wa->SurfaceFalls != null)
        {
            long serial = s.Wa->SurfaceSerial();
            if (serial != s.FallSerial)
            {
                s.FallSerial = serial;
                fixed (Vector4* f = s.FallAt) s.FallCount = Math.Max(s.Wa->SurfaceFalls((float*)f, s.FallAt.Length), 0);
                if (s.FallCount > 0) Cx.Log($"{s.FallCount} waterfall(s) land in water here");
            }
        }
        Vector4 a = default, b = default;
        if (on && Cx.GetBool(s.Falls))
        {
            Vector2 focus = s.Focus;
            float da = float.MaxValue, db = float.MaxValue;
            for (int i = 0; i < s.FallCount; i++)
            {
                Vector4 f = s.FallAt[i];
                float d = Vector2.Distance(new Vector2(f.X, f.Y), focus);
                if (d > BodyRange) continue;
                var patch = new Vector4(f.X, f.Y, FallFoamRadius(f.W), Math.Clamp(f.W, 0f, 1f));
                if (d < da) { b = a; db = da; a = patch; da = d; }
                else if (d < db) { b = patch; db = d; }
            }
        }
        if (s.ParamFallA >= 0) s.Sh->SetParam(s.ParamFallA, a.X, a.Y, a.Z, a.W);
        if (s.ParamFallB >= 0) s.Sh->SetParam(s.ParamFallB, b.X, b.Y, b.Z, b.W);
    }

    /// <summary>The frame's nearby bodies, and the two nearest standing in water as the shading's bow waves (x, y,
    /// velocity; radii and gain), their velocities eased so a stop or a turn settles instead of snapping.</summary>
    private static void Waders(bool on, float gain, float frame)
    {
        WakeState s = _s;
        Vector2 focus;
        s.Sn->Focus((float*)&focus);
        fixed (CxCreature* b = s.Bodies) s.BodyCount = Math.Max(s.Cr->Nearby(focus.X, focus.Y, BodyRange, b, s.Bodies.Length), 0);
        Span<Vector4> at = stackalloc Vector4[2];
        Span<float> radius = stackalloc float[2];
        int n = 0;
        float ease = 1f - MathF.Exp(-WaderEase * Math.Clamp(frame, 0f, 0.25f));
        for (int i = 0; i < s.BodyCount && n < 2 && on; i++)
        {
            ref readonly CxCreature c = ref s.Bodies[i];
            if ((c.Flags & CxCreatureAbi.Fresh) != 0 || !Mask.StandsIn(s.Mask, c.Pos.X, c.Pos.Y, c.Pos.Z)) continue;
            var vel = new Vector2(c.Vel.X, c.Vel.Y);
            Vector2 eased = s.WaderId[n] == c.Id ? Vector2.Lerp(s.WaderVel[n], vel, ease) : vel;
            s.WaderId[n] = c.Id;
            s.WaderVel[n] = eased;
            at[n] = new Vector4(c.Pos.X, c.Pos.Y, eased.X, eased.Y);
            radius[n] = Math.Max(c.Radius, WaderMinRadius);
            n++;
        }
        for (int i = n; i < 2; i++) s.WaderId[i] = 0;
        if (s.ParamBodyA >= 0) s.Sh->SetParam(s.ParamBodyA, at[0].X, at[0].Y, at[0].Z, at[0].W);
        if (s.ParamBodyB >= 0) s.Sh->SetParam(s.ParamBodyB, at[1].X, at[1].Y, at[1].Z, at[1].W);
        if (s.ParamBodyR >= 0) s.Sh->SetParam(s.ParamBodyR, radius[0], radius[1], Math.Min(gain, 2f), 0f);
    }

    /// <summary>A fall's foam patch radius, metres: a narrow trickle froths a metre, a wide sheet three.</summary>
    private static float FallFoamRadius(float strength) => 1f + 2f * Math.Clamp(strength, 0f, 1f);

    /// <summary>One dispatch from the current state into the other; the other is current after.</summary>
    private static int Dispatch(CxPassRec* rec, int groups)
    {
        WakeState s = _s;
        int to = s.Cur == ImageA ? ImageB : ImageA;
        s.Ps->Bind(rec, 0, s.Cur);
        s.Ps->Bind(rec, 1, to);
        s.Ps->Bind(rec, 2, ImageMask);
        int r = s.Ps->Dispatch(rec, groups, groups, 1);
        if (r >= 0) s.Cur = to;
        return r;
    }

    /// <summary>Zeroes the whole of the other state image and makes it current.</summary>
    private static int Clear(CxPassRec* rec)
    {
        _s.Ps->Set(rec, UWin, 0f, 0f, Sim.Side, Sim.Dx(Sim.QualityHigh));
        _s.Ps->Set(rec, UStep, 0f, 0f, 0f, 1f);
        return Dispatch(rec, Sim.Side / Sim.Group);
    }

    /// <summary>No water here, the knob at 0 or the water frozen: one clearing step shown, then nothing until it stirs.</summary>
    private static void Idle(CxPassRec* rec, float show)
    {
        WakeState s = _s;
        s.Acc = 0f;
        s.Sh->SetParam(s.ParamXf, 0f, 0f, 0f, 0f);
        s.Sh->SetParam(s.ParamLook, 0f, 0f, 0f, show);
        if (s.Flat) return;
        if (Clear(rec) < 0) return;
        s.Ps->Show(rec, s.Cur);
        s.Flat = true;
    }

    /// <summary>The frame's sources: the live footfall rings, then each moving body standing in the water, nearest first
    /// as cx.creature keeps them; a body also makes up its footfalls while the stride point is quiet.</summary>
    private static void Gather(Vector2 focus, float gain)
    {
        WakeState s = _s;
        float now = Now();
        int count = 0;
        Span<Vector4> into = s.Packed;
        for (int i = 0; i < s.BodyCount; i++)
        {
            ref readonly CxCreature c = ref s.Bodies[i];
            if (!Mask.StandsIn(s.Mask, c.Pos.X, c.Pos.Y, c.Pos.Z)) continue;
            var at = new Vector2(c.Pos.X, c.Pos.Y);
            if (Sources.MadeUpStep(s.Src, c.Id, at, c.Radius, now))
                Sources.Footfall(s.Src, at, c.Radius, new Vector2(c.Vel.X, c.Vel.Y).Length(), now);
        }
        Sources.AddPulses(s.Src, into, ref count, now, gain);
        if (Cx.GetBool(s.Falls))
            for (int i = 0, n = 0; i < s.FallCount && n < Sources.MaxFallSources; i++)
            {
                Vector4 f = s.FallAt[i];
                if (Vector2.Distance(new Vector2(f.X, f.Y), focus) > BodyRange) continue;
                Sources.AddFall(into, ref count, f, i, now, gain);
                n++;
            }
        for (int i = 0; i < s.BodyCount; i++)
        {
            ref readonly CxCreature c = ref s.Bodies[i];
            if ((c.Flags & CxCreatureAbi.Fresh) != 0 || !Mask.StandsIn(s.Mask, c.Pos.X, c.Pos.Y, c.Pos.Z)) continue;
            var at = new Vector2(c.Pos.X, c.Pos.Y);
            var vel = new Vector2(c.Vel.X, c.Vel.Y);
            // the bow and the trough move equal water: with one on the bank the other would heap or drain the pool
            if (!Sources.BodyEnds(at, vel, c.Radius, out Vector2 bow, out Vector2 stern)
                || !Mask.WaterAt(s.Mask, bow.X, bow.Y) || !Mask.WaterAt(s.Mask, stern.X, stern.Y)) continue;
            Sources.AddBody(into, ref count, at, vel, c.Radius, gain);
        }
        s.SourceCount = count;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStats(void* user, byte* args, byte* reply, int cap) => Cx.Reply(reply, cap, Stats());

    private static string Stats()
    {
        WakeState s = _s;
        string mask = s.Mask.Water.Length == 0 ? "no water mask yet" : $"water mask {s.Mask.WaterTexels} water texel(s) of {s.Mask.Faces} face(s)";
        string field = s.Flat ? "the field is flat" : $"{s.Cells}x{s.Cells} cells at {Sim.Span / s.Cells * 100f:F0} cm, window at ({s.WinX}, {s.WinY})";
        return $"wake: {field}; {mask}; {s.BodyCount} body(ies) near, {s.SourceCount} source(s) last frame; "
             + $"{s.Src.Footfalls} footfall(s) ({s.Src.MadeUp} made up); {s.Steps} substep(s) over {s.Frames} frame(s); ice {s.Wa->Ice():F2}"
             + (s.Mask.Water.Length > 0 ? "; " + Mask.Under(s.Mask, FocusFeet(s)) : "");
    }

    /// <summary>The focus point, at the height of the body nearest it when one is held (NaN otherwise).</summary>
    private static Vector3 FocusFeet(WakeState s)
    {
        float z = float.NaN, best = float.PositiveInfinity;
        for (int i = 0; i < s.BodyCount; i++)
        {
            float d = Vector2.Distance(s.Focus, new Vector2(s.Bodies[i].Pos.X, s.Bodies[i].Pos.Y));
            if (d < best) { best = d; z = s.Bodies[i].Pos.Z; }
        }
        return new Vector3(s.Focus, z);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnCheck(void* user, byte* args, byte* reply, int cap) => Cx.Reply(reply, cap, Checks.Run());
}
