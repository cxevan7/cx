// Snow bimodal field, pass 0 (Weather.Esm): 4x4 downsample of the 2048^2 cover depth map into a 512^2
// bimodal elevation pair:
//   x = d_top  (weighted mean depth of overhead roof/canopy hits above the gap split)
//   y = d_bot  (weighted mean depth of lower ground/sub-canopy hits, or 1.0 when sky-open)
//   z = f_open (fraction of texels belonging to the lower mode or clear sky, 0..1)
//   w = 0.0
// Uses 4 hardware textureGather ops per output texel so 100% of cover depth texels are integrated.
// A sample at or under the area's water surface (weather.waterroof) is read as a roof uWaterLift.x above the water,
// so a shallow bed sheds snow like a deep one; only this field sees the lift, rain still lands on the water.
#version 460 core
layout(local_size_x = 8, local_size_y = 8) in;
layout(rgba32f, binding = 0) writeonly uniform image2D uOut;
uniform sampler2D uCoverDepth;   // the cover layer, plain depth, compare mode off
uniform ivec2 uSize;             // output dimensions (512, 512)
uniform float uGap;              // height threshold splitting roof/canopy from ground, in depth units
uniform mat4 uCoverVp;           // world -> cover clip (GL depth)
uniform mat4 uCoverVpInv;        // ...and back
uniform vec4 uWaterMap;          // the water surface map: xy its corner (world), z texels a metre, w 1 = bound
uniform vec2 uWaterLift;         // x: metres the roof sits above the water; y: metres above it a sample still counts
uniform sampler2D uWaterSurf;    // WaterSurface.cs: r the surface height, g its key (0 = none); left half of each row

const float CX_SNOW_SKY_CUT = 0.9999;

/// Depth d at cover uv: the lifted water roof's depth where the sample is at or under the water, else d.
float CxWaterRoof(float d, vec2 uv)
{
    if (uWaterMap.w <= 0.0 || d >= CX_SNOW_SKY_CUT) return d;
    vec4 h = uCoverVpInv * vec4(uv * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
    vec3 p = h.xyz / h.w;
    int side = textureSize(uWaterSurf, 0).y;
    ivec2 t = ivec2(floor((p.xy - uWaterMap.xy) * uWaterMap.z));
    if (any(lessThan(t, ivec2(0))) || any(greaterThanEqual(t, ivec2(side)))) return d;
    vec4 w = texelFetch(uWaterSurf, t, 0);
    if (w.g <= 0.0 || p.z > w.r + uWaterLift.y) return d;
    vec4 c = uCoverVp * vec4(p.xy, w.r + uWaterLift.x, 1.0);
    return min(d, c.z / c.w * 0.5 + 0.5);
}

/// The uv of the lower-left texel centre a textureGather at uv reads, on a map cs texels a side.
vec2 CxGatherLl(vec2 uv, vec2 cs) { return (floor(uv * cs - 0.5) + 0.5) / cs; }

/// One gather's four depths through CxWaterRoof; ll is the uv of its lower-left texel, ts one texel.
vec4 CxWaterRoof4(vec4 g, vec2 ll, vec2 ts)
{
    if (uWaterMap.w <= 0.0) return g;
    return vec4(CxWaterRoof(g.x, ll + vec2(0.0, ts.y)), CxWaterRoof(g.y, ll + ts),
                CxWaterRoof(g.z, ll + vec2(ts.x, 0.0)), CxWaterRoof(g.w, ll));
}

void CxStatVec4(vec4 v, inout float dmin, inout float dmax, inout float sumAll, inout float validCnt, inout float skyCnt)
{
    for (int k = 0; k < 4; k++)
    {
        float d = v[k];
        if (d >= CX_SNOW_SKY_CUT) skyCnt += 1.0;
        else
        {
            dmin = min(dmin, d);
            dmax = max(dmax, d);
            sumAll += d;
            validCnt += 1.0;
        }
    }
}

void CxSplitVec4(vec4 v, float dsplit, inout float sTop, inout float cTop, inout float sBot, inout float cBot)
{
    for (int k = 0; k < 4; k++)
    {
        float d = v[k];
        if (d >= CX_SNOW_SKY_CUT) continue;
        if (d < dsplit) { sTop += d; cTop += 1.0; }
        else { sBot += d; cBot += 1.0; }
    }
}

void main()
{
    ivec2 t = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(t, uSize))) return;

    vec2 base = (vec2(t) + 0.25) / vec2(uSize);
    vec2 stepUv = 0.5 / vec2(uSize);
    vec2 cs = vec2(textureSize(uCoverDepth, 0)), ts = 1.0 / cs;
    vec4 g0 = CxWaterRoof4(textureGather(uCoverDepth, base, 0), CxGatherLl(base, cs), ts);
    vec4 g1 = CxWaterRoof4(textureGather(uCoverDepth, base + vec2(stepUv.x, 0.0), 0), CxGatherLl(base + vec2(stepUv.x, 0.0), cs), ts);
    vec4 g2 = CxWaterRoof4(textureGather(uCoverDepth, base + vec2(0.0, stepUv.y), 0), CxGatherLl(base + vec2(0.0, stepUv.y), cs), ts);
    vec4 g3 = CxWaterRoof4(textureGather(uCoverDepth, base + stepUv, 0), CxGatherLl(base + stepUv, cs), ts);

    float dmin = 1.0, dmax = 0.0, sumAll = 0.0, validCnt = 0.0, skyCnt = 0.0;
    CxStatVec4(g0, dmin, dmax, sumAll, validCnt, skyCnt);
    CxStatVec4(g1, dmin, dmax, sumAll, validCnt, skyCnt);
    CxStatVec4(g2, dmin, dmax, sumAll, validCnt, skyCnt);
    CxStatVec4(g3, dmin, dmax, sumAll, validCnt, skyCnt);

    if (validCnt < 0.5)
    {
        imageStore(uOut, t, vec4(1.0, 1.0, 1.0, 0.0));
        return;
    }

    if (dmax - dmin <= uGap)
    {
        float mean = sumAll / validCnt;
        if (skyCnt < 0.5) imageStore(uOut, t, vec4(mean, mean, 1.0, 0.0));
        else imageStore(uOut, t, vec4(mean, 1.0, skyCnt / 16.0, 0.0));
        return;
    }

    float dsplit = 0.5 * (dmin + dmax);
    float sTop = 0.0, cTop = 0.0, sBot = 0.0, cBot = 0.0;
    CxSplitVec4(g0, dsplit, sTop, cTop, sBot, cBot);
    CxSplitVec4(g1, dsplit, sTop, cTop, sBot, cBot);
    CxSplitVec4(g2, dsplit, sTop, cTop, sBot, cBot);
    CxSplitVec4(g3, dsplit, sTop, cTop, sBot, cBot);

    float dTop = cTop > 0.5 ? sTop / cTop : dmin;
    float dBot = cBot > 0.5 ? sBot / cBot : (skyCnt > 0.5 ? 1.0 : dmax);
    float fOpen = (cBot + skyCnt) / 16.0;
    imageStore(uOut, t, vec4(dTop, dBot, clamp(fOpen, 0.0, 1.0), 0.0));
}
