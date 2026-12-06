using System;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// The snow layer (<see cref="SnowLayer"/>) on Vulkan: the walkmesh height map sent when it changes, then the three
/// rings of the grid -- the carved inner and middle ones and the plain outer one -- drawn lit into the scene after the deferred
/// lights, ahead of the grass, so a blade stands in the snow and its ground copy holds it.
/// </summary>
public sealed unsafe partial class AlloyRenderer
{
    /// <summary>The layer's resources on one device, replaced whole with the device.</summary>
    private sealed class VkSnowState
    {
        public VkBackend? Dev;
        public bool Tried;
        public VkProg? Prog;
        public readonly SnowLayer.Locs L = new();
        public PipelineId Pipe;
        public ImageId Ground;
        public int GroundW, GroundH;
        public long GroundGen = -1;
        public SamplerId Linear;
        public CommandList? Side;
    }

    private static VkSnowState _vkSnow = new();

    /// <summary>Room for the layer's binds and draws: three rings.</summary>
    private const int SnowArenaBytes = 1 << 14;

    /// <summary>Metres past which the layer takes no shadow or per-fragment cluster tap: the grass's own shade line.</summary>
    private static float SnowShade => Grass.Shade.V;

    /// <summary>The layer into <paramref name="cl"/> when there is snow to stand in. False only when the uniform arena
    /// is full.</summary>
    private static bool VkSnowLayerPass(VkBackend vk, CommandList cl, VkColourState c, in Matrix4x4 vp, int* viewport,
                                        float near, float far, bool lightingOn, ExtenderLog log)
    {
        VkSnowState g = _vkSnow;
        if (g.Dev != vk) _vkSnow = g = new VkSnowState { Dev = vk };
        if (_capturing) return true;
        SnowLayer.Tick();
        if (!SnowLayer.Wanted || !VkSnowEnsure(vk, g, log) || !VkSnowGround(vk, g)) return true;
        Matrix4x4 m = vp;
        ReadOnlySpan<ImageBinding> own = [new(VkPrograms.SnowLayerGroundUnit, g.Ground, g.Linear)];
        Span<BufferBinding> storage = stackalloc BufferBinding[4];
        int ns = 0;
        if (lightingOn && !VkDeferredLights().IsNull)
        {
            storage[ns++] = new BufferBinding(SsboSlots.Lights, VkDeferredLights());
            if (!VkClusterCounts.IsNull) storage[ns++] = new BufferBinding(SsboSlots.ClusterCount, VkClusterCounts);
            if (!VkClusterIdx.IsNull) storage[ns++] = new BufferBinding(SsboSlots.ClusterIdx, VkClusterIdx);
            if (!VkMovers.IsNull) storage[ns++] = new BufferBinding(SsboSlots.Movers, VkMovers);
        }
        CommandList side = g.Side!;
        side.Reset();
        int arena0 = c.ArenaUsed;
        side.SetViewport(0, 0, viewport[2], viewport[3]);
        side.SetRasterState(new RasterState(CullMode.None));
        side.SetPipeline(g.Pipe);
        side.SetDepthState(new DepthState(true, true, WorldDepth.NearerOrEqual));
        VkProg p = g.Prog!;
        for (int ring = 0; ring < SnowLayer.Rings; ring++)
        {
            Array.Clear(p.Block);
            LooseBlock.Capture(p.Members, p.Block);
            try { SnowLayer.Terms(g.L, &m, viewport, near, far, lightingOn, ring, SnowShade); }
            finally { LooseBlock.EndCapture(); }
            int at = VkArena(p.Block);
            int pass = VkArenaPass();
            if (at < 0 || pass < 0) return false;
            VkBindSet(side, p, c, at, pass, c.Slots, 0, default, storage[..ns], own);
            side.Draw(SnowLayer.RingVertices(ring));
        }
        ReadOnlySpan<ColorAttachment> colors = [new(c.Hdr, 0, 0, LoadOp.Load, StoreOp.Store, default)];
        VkFlushPass(cl, side, arena0, new RenderPassDesc(colors, new DepthAttachment(c.Depth, 0, 0, LoadOp.Load, StoreOp.Store, WorldDepth.Clear)));
        SnowLayer.SayLive($"{SnowLayer.InnerCells}x{SnowLayer.InnerCells} cells at {SnowLayer.InnerCell * 100f:F0} cm and "
                        + $"{SnowLayer.MidCells}x{SnowLayer.MidCells} at {SnowLayer.MidCell * 100f:F0} cm carved by the prints, "
                        + $"{SnowLayer.OuterCells}x{SnowLayer.OuterCells} at {SnowLayer.OuterCell * 100f:F0} cm beyond, over a "
                        + $"{SnowLayer.GroundW}x{SnowLayer.GroundH} ground map");
        return true;
    }

    /// <summary>The height map on the device, re-sent whenever the walkmesh was rastered again.</summary>
    private static bool VkSnowGround(VkBackend vk, VkSnowState g)
    {
        if (g.GroundGen == SnowLayer.Gen && !g.Ground.IsNull) return true;
        int w = SnowLayer.GroundW, h = SnowLayer.GroundH;
        if (w == 0 || h == 0) return false;
        if (g.Ground.IsNull || g.GroundW != w || g.GroundH != h)
        {
            vk.Destroy(g.Ground);
            g.Ground = vk.CreateImage(new ImageDesc(ImageKind.Tex2D, Format.Rg32F, w, h, 1, 1, 1, 1,
                                                    ImageUse.Sampled | ImageUse.CopyDst, "vk snow layer ground"));
            g.GroundW = w; g.GroundH = h;
            if (g.Ground.IsNull) return false;
        }
        vk.Upload(g.Ground, 0, 0, MemoryMarshal.AsBytes(SnowLayer.GroundTexels));
        g.GroundGen = SnowLayer.Gen;
        return true;
    }

    /// <summary>The program, its pipeline, the sampler and the side list, made once per device; a refusal is said once
    /// and the layer sits the session out, leaving the ground's own snow cover.</summary>
    private static bool VkSnowEnsure(VkBackend vk, VkSnowState g, ExtenderLog log)
    {
        if (g.Tried) return g.Prog != null;
        g.Tried = true;
        g.Side = new CommandList("vulkan snow layer", SnowArenaBytes, log);
        g.Linear = vk.CreateSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipMode.None, Wrap.Clamp));
        VkProg? p = VkBuild(vk, VkPrograms.Id.SnowLayer, log);
        if (p != null)
        {
            VkSnowState s = g;
            LooseBlock.Resolve(p.Names, () => SnowLayer.Locate(s.L));
            var d = new PipelineDesc
            {
                Vs = p.Vs, Fs = p.Fs, Topo = Topology.Triangles, Raster = new RasterState(CullMode.None),
                Depth = new DepthState(true, true, WorldDepth.NearerOrEqual), Label = "snow layer",
            };
            d.Targets.ColorCount = 1;
            d.Targets.Colors[0] = Format.Rgba16F;
            d.Targets.Depth = Format.D32F;
            d.Targets.Samples = 1;
            g.Pipe = vk.CreatePipeline(in d);
        }
        if (p == null || g.Pipe.IsNull || g.Linear.IsNull)
        {
            log.Always("AlloyRenderer: the Vulkan snow layer program or pipeline was REFUSED (logged above) -- snow stays a coating "
                     + "on the ground this session");
            return false;
        }
        g.Prog = p;
        return true;
    }
}
