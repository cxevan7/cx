using System.Runtime.InteropServices;
using System;
using System.Diagnostics;
using System.Numerics;
using CX.Alloy.Db;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// The one framebuffer copy (<see cref="PassId.FbCopy"/>) and the water class (<see cref="PassId.WaterOwned"/>) on
/// Vulkan: the scene colour and depth snapshotted into a pair of their own, then the water batches drawn from them
/// through the same stage GL compiles. A refused snapshot or program stands the class down, which is the hole Vulkan
/// drew before this existed.
/// </summary>
public sealed unsafe partial class AlloyRenderer
{
    /// <summary>The water class's resources on one device, replaced whole with the device, plus this frame's camera
    /// (the stage marches in view space) and the snapshot's readiness.</summary>
    private sealed class VkWaterState
    {
        public VkBackend? Dev;
        public VkProg? Prog;
        /// <summary>The snapshot pair: the scene colour and depth as everything up to the copy left them.</summary>
        public ImageId Col, Dep;
        public int W, H;
        public bool Failed, Logged, NoiseMissed;
        /// <summary>The snapshot holds this frame's scene and the water / content binds may read it.</summary>
        public bool Ready;
        /// <summary>Stock <see cref="VkPrograms.Id.Water"/> has both its compiled program and <c>solid_noise</c>.</summary>
        public bool NoiseReady;
        /// <summary>This frame's env map is on Vulkan, so <c>uEnvOk</c> is honest.</summary>
        public bool EnvLive;
        public SamplerId Snap, Noise;
        public CommandList? Side;
        /// <summary>This frame's view and projection, latched at the frame's head: the Vulkan frame carries no
        /// matrices past its view-projection.</summary>
        public Matrix4x4 View, Proj;
        /// <summary>The stage's own locations, past the ones a plain program's build resolves: the stock water's, and
        /// the moving surface's grid's (the same fragment stage, its own vertex stage and so its own block).</summary>
        public readonly WaterLocs L = new(), GL = new();
        /// <summary>The moving surface's grid program, or null until the surface is first on; refused once, it sits out.</summary>
        public VkProg? Grid;
        public bool GridFailed;
        /// <summary>This frame's grid: on, its window, and each surface key in it with the batch it draws for (one grid
        /// draw a key), picked before the water batches issue; GridKeySet is the keys as the stock stage tests them.</summary>
        public bool GridOn;
        public readonly int[] GridBatch = new int[MaxGridKeys], GridKey = new int[MaxGridKeys];
        public int GridCount;
        public System.Numerics.Vector4 GridKeySet;
        public System.Numerics.Vector4 GridWin;
        public int PrewarmMask;
        /// <summary>Dedicated slot-index storage buffer and CPU scratch arrays for <c>VkWaterCover</c> so overhead
        /// static water roofs draw 360° unculled without mutating the colour frame's slot buffer or draw tallies.</summary>
        public BufferId CoverSlots;
        public long CoverSlotCap;
        public int[] CoverSlotList = [], CoverCount = [], CoverFirst = [], CoverBase = [];
        public byte[] CoverFmt = [];
        public int[] CoverOrderSlot = [], CoverOrderCount = [], CoverOrderFirst = [], CoverOrderBase = [];
    }

    private static VkWaterState _vkWater = new();

    /// <summary>One water program's own loose locations.</summary>
    private sealed class WaterLocs
    {
        public int ViewLoc = -1, ProjLoc = -1, NearFar = -1, EnvOk = -1, CubeCount = -1, Splash = -1, WxRun = -1, TrackBounds = -1;
        public int WaveGrid = -1, WaveMap = -1, GridKeys = -1;
    }

    /// <summary>Drop the compiled Vulkan water stage on <paramref name="vk"/> while preserving snapshot targets and samplers.</summary>
    private static void VkWaterDropPrograms(VkBackend vk)
    {
        VkWaterState s = _vkWater;
        if (s.Dev != vk) return;
        VkProgFree(vk, s.Prog);
        s.Prog = null;
        s.Failed = false;
        VkProgFree(vk, s.Grid);
        s.Grid = null;
        s.GridFailed = false;
    }

    /// <summary>The frame's camera for the Vulkan water stage, latched where GL's water pass takes it from its
    /// own arguments.</summary>
    internal static void VkFrameCamera(in Matrix4x4 view, in Matrix4x4 proj)
    {
        _vkWater.View = view;
        _vkWater.Proj = WorldDepth.Unfold(proj);   // the march is stock's, in GL's clip z
    }

    /// <summary>A snapshot or engine texture the water stage reads, or the null id when the class is not drawing:
    /// every other stage on Vulkan reads these slots as the stand-in of their type.</summary>
    private static ImageId VkWaterTex(string name)
    {
        VkWaterState w = _vkWater;
        if (!w.Ready) return default;
        return name switch
        {
            "uFbColor" => w.Col,
            "uFbDepth" => w.Dep,
            "uNoise" => VkTextures.Image(FrameSnapshot.Noise),
            _ => w.EnvLive ? VkTextures.Image(AlloyEnvMap.Tid()) : default,
        };
    }

    /// <summary>The sampler a water read takes: the colour copy filters linearly, the <c>D32F</c> depth copy uses
    /// nearest filtering (Vulkan 1.3 does not guarantee linear filtering on <c>D32F</c>), and noise repeats.</summary>
    private static SamplerId VkWaterSampler(string name)
        => name == "uNoise" ? _vkWater.Noise : name == "uFbDepth" ? _vkc.Raw : _vkWater.Snap;

    /// <summary>Does <paramref name="name"/> name one of the water stage's own reads?</summary>
    private static bool VkIsWaterTex(string name)
        => name is "uFbColor" or "uFbDepth" or "uNoise" or "uEnvMap";

    /// <summary>The scene colour and depth into the snapshot pair, recorded between the blended pass and the water
    /// one as <see cref="PassId.FbCopy"/> sits. False (logged) = no snapshot, so the class sits out this frame.</summary>
    private static bool VkWaterCopy(VkBackend vk, CommandList cl, int w, int h, ExtenderLog log)
    {
        VkWaterState s = _vkWater;
        if (s.Dev != vk) _vkWater = s = new VkWaterState { Dev = vk, View = s.View, Proj = s.Proj };
        s.Ready = false;
        s.NoiseReady = false;
        if (!FluidWater.Active) VkFluidWaterRelease(vk);
        if (!FrameSnapshot.Usable || !_waterArmed) return false;
        bool anyHosted = false, anyStock = false;
        for (int g = _gBlendEnd; g < _gWaterEnd; g++)
        {
            if (_gCls[g] != (byte)AlloyClass.Water) continue;
            if (VkWaterIsHostedContent(_gFeat[g])) anyHosted = true;
            else anyStock = true;
        }
        bool fluidReady = anyStock && FluidWater.Active && VkFluidWaterProgramEnsure(vk, log);
        if (fluidReady && s.Noise.IsNull)
            s.Noise = vk.CreateSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipMode.None, Wrap.Repeat));
        fluidReady &= !s.Noise.IsNull;
        if (anyStock && !fluidReady && !s.Failed) VkWaterProgramEnsure(vk, s, log);
        // the wave field IS the solid_noise texture at four scales, so stock water sits out without it;
        // custom sample_framebuffer 2 content shaders only need the colour/depth snapshot and proceed regardless.
        if (anyStock && FrameSnapshot.Noise == 0 && !s.NoiseMissed)
        {
            s.NoiseMissed = true;
            log.Always("AlloyRenderer: the Vulkan water class sits out -- neither the engine's solid_noise nor "
                     + "CX's own copy of it is mirrored on Vulkan, and without one the wave field has no amplitude");
        }
        bool hasStockProg = fluidReady ? _vkFluid.WaterProg != null : (!s.Failed && s.Prog != null);
        s.NoiseReady = hasStockProg && FrameSnapshot.Noise != 0;
        VkWaterGridPick(vk, s, log);
        if (!anyHosted && !s.NoiseReady) return false;
        if (!VkWaterTargetsEnsure(vk, s, w, h, log)) return false;
        if (fluidReady)
        {
            VkFluidWaterStep(vk, cl, _vkc, log);
            if ((!_vkFluid.Area.Current.SubdivReady || _vkFluid.Area.Current.SubdivRunCount <= 0) && !s.Failed)
                VkWaterProgramEnsure(vk, s, log);
        }
        VkColourState c = _vkc;
        // s.Col (AliasLanes.Wide) and s.Dep (AliasLanes.Record) discard prior contents on Claim() via
        // VK_IMAGE_LAYOUT_UNDEFINED, and CxReflectionCoords marches up to 30u across the whole screen.
        // Always copy the full viewport so every pixel and AMD DCC/HTILE metadata block is initialized.
        var region = new ImageRegion(0, 0, 0, 0);
        cl.CopyImage(new CopyImageCmd(c.Hdr, region, s.Col, region, w, h, 1));
        cl.CopyImage(new CopyImageCmd(c.Depth, region, s.Dep, region, w, h, 1));
        s.EnvLive = !VkTextures.Image(AlloyEnvMap.Tid()).IsNull;
        s.Ready = true;
        if (!s.Logged)
        {
            s.Logged = true;
            log.Always($"AlloyRenderer: the Vulkan water class is LIVE at {w}x{h} -- the one framebuffer copy, then "
                     + $"screen-space refraction and reflection off it{(s.EnvLive ? "" : " (the scene has no env map)")}");
        }
        return true;
    }

    /// <summary>The snapshot pair for a translucent plugin pass (cx_pass.h v3 <c>CX_PASS_SCENE</c>): water's own images,
    /// not a second pair. False (logged) when refused at this size.</summary>
    private static bool VkSceneCopyTargets(VkBackend vk, int w, int h, ExtenderLog log)
    {
        VkWaterState s = _vkWater;
        if (s.Dev != vk) _vkWater = s = new VkWaterState { Dev = vk, View = s.View, Proj = s.Proj };
        return VkWaterTargetsEnsure(vk, s, w, h, log);
    }

    /// <summary>The scene colour and depth as they stand now into the snapshot pair, then made readable: water's copy
    /// predates the water itself, so a pass after it takes a fresh one.</summary>
    private static void VkSceneCopy(CommandList cl, int w, int h)
    {
        VkWaterState s = _vkWater;
        VkColourState c = _vkc;
        var region = new ImageRegion(0, 0, 0, 0);
        cl.CopyImage(new CopyImageCmd(c.Hdr, region, s.Col, region, w, h, 1));
        cl.CopyImage(new CopyImageCmd(c.Depth, region, s.Dep, region, w, h, 1));
        ReadOnlySpan<ImageId> snap = [s.Col, s.Dep];
        cl.ReadImages(snap);
    }

    /// <summary>The snapshot pair's colour and depth bindings at <see cref="FrameSnapshot.ColorUnit"/> and
    /// <see cref="FrameSnapshot.DepthUnit"/>, as water reads them.</summary>
    private static ImageBinding VkSceneColourBinding() => new(FrameSnapshot.ColorUnit, _vkWater.Col, _vkWater.Snap);
    private static ImageBinding VkSceneDepthBinding() => new(FrameSnapshot.DepthUnit, _vkWater.Dep, _vkc.Raw);

    /// <summary>The snapshot pair and its linear sampler, independent of the stock water stage so custom
    /// <c>sample_framebuffer 2</c> content shaders still receive the scene copy even if stock water stood down.</summary>
    private static bool VkWaterTargetsEnsure(VkBackend vk, VkWaterState s, int w, int h, ExtenderLog log)
    {
        if (w <= 0 || h <= 0) return false;
        if (s.Snap.IsNull) s.Snap = vk.CreateSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipMode.None, Wrap.Clamp));
        if (s.Snap.IsNull) return false;
        if (s.W == w && s.H == h && !s.Col.IsNull && !s.Dep.IsNull) return true;
        vk.Destroy(s.Col);
        vk.Destroy(s.Dep);
        s.Col = vk.CreateImage(new ImageDesc(ImageKind.Tex2D, Format.Rgba16F, w, h, 1, 1, 1, 1,
                                             ImageUse.Sampled | ImageUse.CopyDst, "vk water colour copy", AliasLanes.Wide));
        s.Dep = vk.CreateImage(new ImageDesc(ImageKind.Tex2D, Format.D32F, w, h, 1, 1, 1, 1,
                                             ImageUse.Sampled | ImageUse.CopyDst, "vk water depth copy", AliasLanes.Record));
        s.W = w; s.H = h;
        if (s.Col.IsNull || s.Dep.IsNull)
        {
            log.Always($"AlloyRenderer: the Vulkan water snapshot at {w}x{h} was REFUSED (logged above) -- the water "
                     + "class is not drawn at this size");
            return false;
        }
        return true;
    }

    /// <summary>The water stage and its samplers, independent of viewport target sizes. False when refused.</summary>
    private static bool VkWaterProgramEnsure(VkBackend vk, VkWaterState s, ExtenderLog log)
    {
        if (s.Failed) return false;
        if (s.Prog != null) return true;
        s.Side ??= new CommandList("vulkan water", WaterArenaBytes, log);
        if (s.Snap.IsNull) s.Snap = vk.CreateSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipMode.None, Wrap.Clamp));
        if (s.Noise.IsNull) s.Noise = vk.CreateSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipMode.None, Wrap.Repeat));
        s.Prog = VkBuild(vk, VkPrograms.Id.Water, log);
        if (s.Prog == null || s.Snap.IsNull || s.Noise.IsNull)
        {
            VkWaterDropPrograms(vk);
            s.Failed = true;
            log.Always("AlloyRenderer: the Vulkan water stage did not build (logged above) -- the water class is "
                     + "NOT DRAWN this session, as it was before the stage ported");
            return false;
        }
        VkWaterLocs(s.Prog, s.L);
        return true;
    }

    /// <summary>Under the loading hold: build the water program and prewarm its forward pipelines across live arena
    /// formats within <paramref name="deadlineTicks"/> without creating viewport targets. True when done.</summary>
    internal static bool VkWaterPrewarmStep(VkBackend vk, long deadlineTicks, ExtenderLog log)
    {
        VkWaterState s = _vkWater;
        if (s.Dev != vk) _vkWater = s = new VkWaterState { Dev = vk, View = s.View, Proj = s.Proj };
        bool needProg = s.Prog == null && !s.Failed;
        if (!VkWaterProgramEnsure(vk, s, log) || s.Prog == null) return true;
        if (needProg && Stopwatch.GetTimestamp() >= deadlineTicks) return false;
        VkColourState c = _vkc;
        if (c.Dev != vk) return true;
        for (int f = 0; f < MeshArena.Formats; f++)
        {
            if ((s.PrewarmMask & (1 << f)) != 0 || MeshArena.VkVbo((MeshArena.Fmt)f).IsNull || c.Layouts[f].IsNull) continue;
            VkPipeline(s.Prog, f, VkTargets.Forward, 0);
            s.PrewarmMask |= 1 << f;
            if (Stopwatch.GetTimestamp() >= deadlineTicks) return false;
        }
        return true;
    }

    /// <summary>Room for the class's binds and draws; a growth is one allocation and one log line.</summary>
    private const int WaterArenaBytes = 1 << 18;

    /// <summary>The stage's own uniforms, resolved against its loose block.</summary>
    private static void VkWaterLocs(VkProg p, WaterLocs s)
    {
        LooseBlock.Resolve(p.Names, () =>
        {
            s.WaveGrid = LooseBlock.Loc("uWaveGrid");
            s.WaveMap = LooseBlock.Loc("uWaveMap");
            s.GridKeys = LooseBlock.Loc("uGridKeys");
            s.ViewLoc = LooseBlock.Loc("uView");
            s.ProjLoc = LooseBlock.Loc("uProj");
            s.NearFar = LooseBlock.Loc("uNearFar");
            s.EnvOk = LooseBlock.Loc("uEnvOk");
            s.Splash = LooseBlock.Loc("uSplash");
            s.WxRun = LooseBlock.Loc("uWxRun");
            s.TrackBounds = LooseBlock.Loc("uTrackBounds");
            s.CubeCount = LooseBlock.Loc("uLocalCubes");
        });
    }

    /// <summary>The water stage's terms into the open capture, as <c>Issue</c>'s water arm sets them: this pass's
    /// own view and projection (the march is in view space), the near/far it linearises depth with, the env switch
    /// and the shared pass block. Inside <see cref="VkBindProgram"/>'s capture.</summary>
    private static void VkWaterTerms(VkProg p, in Matrix4x4 vp, int* viewport, float near, float far)
    {
        VkWaterState w = _vkWater;
        WaterLocs s = p == w.Grid ? w.GL : w.L;
        // the moving surface: zero (the stock look exactly) when off or in a capture, which never draws the grid
        bool grid = w.GridOn && !_capturing;
        LooseBlock.Set(s.WaveGrid, grid ? w.GridWin : default);
        LooseBlock.Set(s.WaveMap, grid ? WaterSurface.MapUniform() : default);
        LooseBlock.Set(s.GridKeys, grid ? w.GridKeySet : default);
        LooseBlock.Set(p.Vp, vp);
        LooseBlock.Set(s.ViewLoc, w.View);
        LooseBlock.Set(s.ProjLoc, w.Proj);
        LooseBlock.Set(s.NearFar, [near, far]);
        LooseBlock.Set(p.Viz, _capturing ? 0 : _lightViz);
        LooseBlock.Set(s.EnvOk, w.EnvLive ? 1 : 0);
        LooseBlock.Set(s.Splash, Weather.SplashRate(_capturing));
        // the footprint field, which the ice slot's snow reads (cx_wx_track)
        Weather.UploadTracks(s.WxRun, s.TrackBounds, _capturing);
        // the water stage's uCapture, which the lit stage already gets: plugin slots (cx_plug_ice) stand down in a capture
        LooseBlock.Set(p.Capture, _capturing ? _planar ? 2 : 1 : 0);
        UploadFeatureTerms(p.F, viewport);
        BindPass(s.CubeCount, viewport, near, far);
    }

    /// <summary>Is <paramref name="feat"/> a hosted <c>sample_framebuffer 2</c> custom content shader for
    /// <see cref="AlloyClass.Water"/>? Only pairs explicitly flagged by a <c>sample_framebuffer 2</c> material
    /// (<see cref="ContentPrograms.IsWaterWanted"/>) and not settled as plain/refused host here; regular
    /// <c>renderhint water</c> / <c>bumpyshinytexture</c> planes always draw stock water and never run custom
    /// shaders in forward stage.</summary>
    internal static bool VkWaterIsHostedContent(int feat)
        => ShaderFeatures.IsContent(feat) && ContentPrograms.IsWaterWanted(feat) && !ContentPrograms.IsPlain(feat);

    /// <summary>Whether a hosted <c>sample_framebuffer 2</c> content batch writes depth: additive effects
    /// (<c>blending additive</c>, dst = <see cref="Issue.AuroraOne"/>) leave depth untouched; non-additive
    /// refraction/volume shaders write depth (including rewritten <c>gl_FragDepth</c>).</summary>
    internal static bool VkWaterContentDepthWrite(byte dst) => dst != Issue.AuroraOne;

    /// <summary>The routing verdict for one <see cref="AlloyClass.Water"/> batch: stock water requires both the
    /// snapshot and <c>solid_noise</c>, whereas custom <c>sample_framebuffer 2</c> content shaders route strictly to
    /// <see cref="ContentPrograms"/> and skip rather than falling back to stock water while compiling.</summary>
    internal enum VkWaterRoute : byte { Skip, HostedContent, StockWater }

    /// <inheritdoc cref="VkWaterRoute"/>
    internal static VkWaterRoute VkWaterRouteFor(bool isContent, bool hostedReady, bool snapshotReady, bool noiseReady)
        => !snapshotReady ? VkWaterRoute.Skip
         : isContent ? (hostedReady ? VkWaterRoute.HostedContent : VkWaterRoute.Skip)
         : noiseReady ? VkWaterRoute.StockWater : VkWaterRoute.Skip;

    /// <summary>The water class into <paramref name="side"/>: hosted <c>sample_framebuffer 2</c> content shaders draw
    /// through <see cref="ContentPrograms"/>, subdivided fluid water draws through <see cref="VkPrograms.Id.WaterFluid"/>,
    /// and plain stock water draws through <see cref="VkPrograms.Id.Water"/>.</summary>
    private static bool VkWaterIssue(CommandList side, ref VkBound b, int from, int to, in Matrix4x4 vp, int* viewport,
                                     float near, float far, bool indirect, out bool drew)
    {
        drew = false;
        VkWaterState s = _vkWater;
        VkColourState c = _vkc;
        if (!s.Ready) return true;
        BufferId slots = indirect ? CullPassVk.Slots(CullPassVk.PhaseColour) : c.Slots;
        var push = new VkBatchPush();
        bool drawFluidSubdiv = s.NoiseReady && VkFluidDrawsWater;
        for (int g = from; g < to; g++)
        {
            byte cls = _gCls[g];
            if (cls != (byte)AlloyClass.Water) { c.Skipped += _gLen[g]; continue; }
            int feat = _gFeat[g];
            bool isContent = VkWaterIsHostedContent(feat);
            if (!isContent && drawFluidSubdiv) continue;
            bool blend = AlloyClasses.Blends(cls);
            int blendKey = blend ? 1 + Math.Min((int)_gSrc[g], 7) * 8 + Math.Min((int)_gDst[g], 7) : 0;
            push.AlphaCut = AlloyClasses.Discard(cls);
            VkProg? cp = null;
            if (isContent && ContentPrograms.AskReady(feat))
                cp = VkContent(feat, ContentVariant.Forward);
            VkWaterRoute route = VkWaterRouteFor(isContent, cp != null, s.Ready, s.NoiseReady && s.Prog != null);
            if (route == VkWaterRoute.Skip) { c.Skipped += _gLen[g]; continue; }
            VkProg prog = route == VkWaterRoute.HostedContent ? cp! : s.Prog!;
            bool depthWrite = route == VkWaterRoute.HostedContent ? VkWaterContentDepthWrite(_gDst[g]) : true;
            int tex = route == VkWaterRoute.HostedContent ? (prog.TexBound ? _gTex[g] : 0) : _gTex[g];
            if (!VkBatch(side, ref b, prog, g, VkTargets.Forward, blendKey,
                         new DepthState(true, depthWrite, WorldDepth.NearerOrEqual),
                         VkRaster(g), slots, tex, ref push, vp, viewport, near, far, CullPassVk.PhaseColour, indirect))
                continue;
            drew = true;
            Counters._batches++;
            Counters._draws += _gLen[g];
            Counters._drawsByClass[cls] += _gLen[g];
        }
        VkWaterGridDraw(side, ref b, vp, viewport, near, far, slots);
        return true;
    }

    /// <summary>True while subdivided fluid water stands in for the stock water batches.</summary>
    private static bool VkFluidDrawsWater => FluidWater.Active && _vkFluid.WaterProg != null
                                          && _vkFluid.Area.Current.SubdivReady && _vkFluid.Area.Current.SubdivRunCount > 0;

    /// <summary>The moving surface's map for the stages that read <c>uWaterSurf</c>; false (the zero stand-in, so no
    /// pixel is the grid's) while no map is on the device.</summary>
    private static bool VkWaterSurfImage(string name, out ImageId img, out SamplerId smp)
    {
        img = default; smp = default;
        if (name != "uWaterSurf" || _vkc.Dev is not { } vk) return false;
        img = WaterSurface.VkImage(vk);
        smp = WaterSurface.VkSampler(vk);
        return !img.IsNull && !smp.IsNull;
    }

    /// <summary>This frame's grid: the plugin's window under the setting's ceiling, the water under its middle, the
    /// stock batch drawing that water, and the grid program. Off (and the flat water whole) when any is missing.</summary>
    private static void VkWaterGridPick(VkBackend vk, VkWaterState s, ExtenderLog log)
    {
        s.GridOn = false;
        s.GridCount = 0;
        s.GridKeySet = default;
        WaterSurface.Tick();
        System.Numerics.Vector4 win = CX.Services.Plugins.Host.WaterHost.Surface;
        // fluid water already redraws every stock water batch; a grid over it would draw that water twice
        if (win.W < 1f || !s.NoiseReady || s.GridFailed || _capturing || VkFluidDrawsWater || WaterSurface.VkImage(vk).IsNull) return;
        // every water texture in the window gets its own grid draw, so a tile of another water is not left flat
        float span = win.Z * win.W, step = span / GridKeyProbes;
        for (int j = 0; j < GridKeyProbes && s.GridCount < MaxGridKeys; j++)
        for (int i = 0; i < GridKeyProbes && s.GridCount < MaxGridKeys; i++)
        {
            int key = WaterSurface.KeyAt(win.X + (i + 0.5f) * step, win.Y + (j + 0.5f) * step);
            if (key == 0 || Array.IndexOf(s.GridKey, key, 0, s.GridCount) >= 0) continue;
            int tex = WaterSurface.TexOfKey(key), g = -1;
            for (int k = _gBlendEnd; k < _gWaterEnd && g < 0; k++)
                if (_gCls[k] == (byte)AlloyClass.Water && !VkWaterIsHostedContent(_gFeat[k]) && _gTex[k] == tex) g = k;
            if (g < 0) continue;
            s.GridKey[s.GridCount] = key;
            s.GridBatch[s.GridCount] = g;
            s.GridKeySet[s.GridCount] = key;
            s.GridCount++;
        }
        if (s.GridCount == 0) return;
        if (s.Grid == null)
        {
            s.Grid = VkBuild(vk, VkPrograms.Id.WaterGrid, log);
            if (s.Grid == null)
            {
                s.GridFailed = true;
                s.GridCount = 0;
                s.GridKeySet = default;
                log.Always("AlloyRenderer: the moving water surface's program did not build (logged above) -- water stays flat");
                return;
            }
            VkWaterLocs(s.Grid, s.GL);
            log.Always("AlloyRenderer: the moving water surface is LIVE");
        }
        s.GridOn = true;
        s.GridWin = win;
    }

    /// <summary>The most surface keys one window's grid draws, and the probes a side it looks for them with.</summary>
    private const int MaxGridKeys = 4, GridKeyProbes = 32;

    /// <summary>The grid's pipeline under <paramref name="blend"/>: no vertex input (the stage makes its cells from the
    /// vertex index), the forward targets, both faces. Kept in the program's own table under a key no arena format makes.</summary>
    private static PipelineId VkWaterGridPipe(VkProg p, int blend)
    {
        long key = -1L - blend;
        if (p.Pipes.TryGetValue(key, out PipelineId id)) return id;
        var d = new PipelineDesc
        {
            Vs = p.Vs, Fs = p.Fs, Topo = Topology.Triangles, Raster = new RasterState(CullMode.None),
            Depth = new DepthState(true, true, WorldDepth.NearerOrEqual), Label = $"vk {p.Label} blend {blend}",
        };
        d.Targets.ColorCount = 1;
        d.Targets.Colors[0] = Format.Rgba16F;
        d.Targets.Depth = Format.D32F;
        d.Targets.Samples = 1;
        if (blend != 0)
        {
            BlendFactor src = VkFactor((blend - 1) >> 3), dst = VkFactor((blend - 1) & 7);
            d.Blend[0] = new AttachmentBlend(true, src, dst, src, dst);
        }
        id = _vkc.Dev!.CreatePipeline(in d);
        p.Pipes[key] = id;
        return id;
    }

    /// <summary>The moving surface: one draw of the window's cells, as the batch it stands in for (its texture, blend
    /// and draw slot) would draw them. After the flat water, which gave these pixels up.</summary>
    private static void VkWaterGridDraw(CommandList side, ref VkBound b, in Matrix4x4 vp, int* viewport, float near, float far, BufferId slots)
    {
        VkWaterState s = _vkWater;
        if (!s.GridOn || s.Grid is not { } p) return;
        int n = (int)s.GridWin.W;
        for (int i = 0; i < s.GridCount; i++)
        {
            int g = s.GridBatch[i];
            int blendKey = AlloyClasses.Blends(_gCls[g]) ? 1 + Math.Min((int)_gSrc[g], 7) * 8 + Math.Min((int)_gDst[g], 7) : 0;
            PipelineId pipe = VkWaterGridPipe(p, blendKey);
            if (pipe.IsNull) continue;
            if (!VkBindProgram(side, p, vp, viewport, near, far, slots, _gTex[g])) continue;
            b.Prog = p; b.Tex = _gTex[g];
            side.SetPipeline(pipe); b.Pipe = pipe;
            var depth = new DepthState(true, true, WorldDepth.NearerOrEqual);
            side.SetDepthState(depth); b.Depth = depth;
            var raster = new RasterState(CullMode.None);
            side.SetRasterState(raster); b.Raster = raster;
            b.StateSet = true;
            // the grid draws no OIT: its object-id slot carries the key this draw stands for
            var push = new VkBatchPush { DrawBase = _gStart[g], AlphaCut = AlloyClasses.Discard(_gCls[g]), OitGob = s.GridKey[i] };
            side.PushConstants(0, MemoryMarshal.AsBytes(new ReadOnlySpan<VkBatchPush>(in push)));
            side.Draw(6 * n * n);
            Counters._batches++;
        }
    }

    /// <summary>Does a water-class batch occlude overhead rain/snow in the cover map (<c>weather.waterroof</c>)?
    /// Opaque/alpha water planes shed snow; additive distortion spells (<c>dst == AuroraOne</c>) do not.</summary>
    internal static bool VkWaterShedsCover(byte cls, byte dst)
        => cls == (byte)AlloyClass.Water && VkWaterContentDepthWrite(dst);

    /// <summary>The copy's readers and the class's draw are done: the snapshot is no longer bound.</summary>
    private static void VkWaterDone()
    {
        _vkWater.Ready = false;
        _vkWater.NoiseReady = false;
    }

    /// <summary>Off-device: the snapshot pair matches the scene targets it is copied from, the colour half filters
    /// linearly while the <c>D32F</c> depth half uses nearest filtering (Vulkan 1.3 does not guarantee linear
    /// filtering on <c>D32F</c>), and hosted content environments derive FOV from <c>uEngProj[1][1]</c>. Oracles:
    /// the embedded GLSL text and hand-written routing tables.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void VkWaterSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "AlloyRenderer.VkWaterSelfCheck");
        string head = ShaderSource.Get("cx_water_fhead.glsl"), main = ShaderSource.Get("cx_water_fmain.glsl");
        check.Expect(head.Contains("uniform sampler2D uFbColor;") && head.Contains("uniform sampler2D uFbDepth;"),
            "the stage reads the snapshot pair as two 2D samplers");
        check.Expect(ShaderSource.Get("cx_water_fs.glsl").Contains("uniform sampler2D uWxTrack;"),
            "the stage carries the footprint field, so the ice slot's snow can show prints");
        check.Expect(main.Contains("texture(uFbColor, uv).rgb") && main.Contains("CxMarchZ(uFbDepth, uNearFar, uv)"),
            "...reading uFbColor linearly and uFbDepth through CxMarchZ with a nearest D32F sampler");
        string conFs = ShaderSource.Get("cx_content_f.glsl");
        check.Expect(conFs.Contains("#define fNDCToView (uEngProj[1][1]") && !conFs.Contains("#define fNDCToView 0.414214"),
            "hosted framebuffer content shaders (e.g. fsteleart) derive fNDCToView from live uEngProj[1][1]");
        check.Expect(head.Contains("uniform sampler2D uNoise;") && head.Contains("uniform int uEnvOk;"),
            "the wave field is the solid_noise texture and the env term is a switch, not a black texel");
        check.Expect(Weather.RippleLib.Contains("uniform float uSplash;"),
            "the rain impact rings on Vulkan: the water's rate is set and the ripple tile is bound by name");
        check.Expect(main.Contains("float CxWaterBodyShadow(")
                  && main.Contains("CxWaterBodyShadow(rawTr)")
                  && main.Contains("cxDiffShadow = bodyShW;")
                  && main.Contains("cxDiffShadow = 1.0;")
                  && main.Contains("sunWrap * sunBodyVis")
                  && main.Contains("sunRaw * sunVis")
                  && main.Contains("DiffuseLight = uAreaDiffuse * sunRaw + pointDiffuse;"),
            "water suppresses shallow and visible-bed double shadows on body scatter and env sky reflections using pre-fog transmittance while keeping direct glints shadowed");
        check.Expect(VkWaterRouteFor(isContent: true, hostedReady: true, snapshotReady: true, noiseReady: false) == VkWaterRoute.HostedContent,
            "hosted sample_framebuffer 2 content draws when the snapshot is ready even without solid_noise");
        check.Expect(VkWaterRouteFor(isContent: true, hostedReady: false, snapshotReady: true, noiseReady: true) == VkWaterRoute.Skip,
            "hosted sample_framebuffer 2 content skips while compiling instead of falling back to stock water");
        check.Expect(VkWaterRouteFor(isContent: true, hostedReady: true, snapshotReady: false, noiseReady: true) == VkWaterRoute.Skip,
            "hosted sample_framebuffer 2 content skips when the framebuffer snapshot was not captured");
        check.Expect(VkWaterRouteFor(isContent: false, hostedReady: false, snapshotReady: true, noiseReady: false) == VkWaterRoute.Skip
                  && VkWaterRouteFor(isContent: false, hostedReady: false, snapshotReady: true, noiseReady: true) == VkWaterRoute.StockWater,
            "stock water requires both the snapshot and solid_noise");
        check.Expect(!VkWaterContentDepthWrite(Issue.AuroraOne) && VkWaterContentDepthWrite(Issue.AuroraOneMinusSrcAlpha),
            "additive sample_framebuffer 2 content disables depth write while non-additive refraction/volume content writes depth");
        check.Expect(VkWaterShedsCover((byte)AlloyClass.Water, Issue.AuroraOneMinusSrcAlpha)
                  && !VkWaterShedsCover((byte)AlloyClass.Water, Issue.AuroraOne)
                  && !VkWaterShedsCover((byte)AlloyClass.Blended, Issue.AuroraOneMinusSrcAlpha),
            "water planes shed overhead snow/rain cover while additive distortion volumes and non-water batches do not");
        var waterMtr = MtrDef.Parse(System.Text.Encoding.ASCII.GetBytes("customshadervs cx_sc_vkwater_v\ncustomshaderfs cx_sc_vkwater_f\n"), "selfcheck");
        int wFeat = ContentPrograms.Register(waterMtr);
        check.Expect(!VkWaterIsHostedContent(wFeat),
            "a regular water/world content pair without sample_framebuffer 2 is never hosted in the forward water pass");
        ContentPrograms.WantWater(wFeat);
        check.Expect(VkWaterIsHostedContent(wFeat) && !ContentPrograms.AskReady(wFeat)
                  && VkWaterRouteFor(VkWaterIsHostedContent(wFeat), false, snapshotReady: true, noiseReady: true) == VkWaterRoute.Skip,
            "unsettled sample_framebuffer 2 content pair treats batch as hosted and skips while compiling");
        ContentPrograms.SelfCheckSettle(wFeat, vsStock: true, cuts: false, setsAlpha: false);
        check.Expect(VkWaterIsHostedContent(wFeat) && ContentPrograms.AskReady(wFeat) && !Issue.HostedBody(false, wFeat)
                  && VkWaterRouteFor(VkWaterIsHostedContent(wFeat), ContentPrograms.AskReady(wFeat), snapshotReady: true, noiseReady: false) == VkWaterRoute.HostedContent,
            "unlit/additive sample_framebuffer 2 content pair hosts via AskReady without requiring RecipeFlag.Lit");
        ContentPrograms.SelfCheckSettle(wFeat, vsStock: true, cuts: false, setsAlpha: false, plain: true);
        check.Expect(!VkWaterIsHostedContent(wFeat)
                  && VkWaterRouteFor(VkWaterIsHostedContent(wFeat), false, snapshotReady: true, noiseReady: true) == VkWaterRoute.StockWater,
            "a sample_framebuffer 2 pair settled as Plain falls back to StockWater instead of skipping permanently");
        ContentPrograms.SelfCheckSettle(wFeat, vsStock: true, cuts: false, setsAlpha: false, failed: true);
        check.Expect(!VkWaterIsHostedContent(wFeat)
                  && VkWaterRouteFor(VkWaterIsHostedContent(wFeat), false, snapshotReady: true, noiseReady: true) == VkWaterRoute.StockWater,
            "a sample_framebuffer 2 pair settled as Failed falls back to StockWater instead of skipping permanently");
        log.Info(check.Ok ? "AlloyRenderer.VkWaterSelfCheck: passed" : "AlloyRenderer.VkWaterSelfCheck: FAILED");
    }
}
