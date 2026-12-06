#ifndef CX_SNOWL_LIB
#define CX_SNOWL_LIB
// The snow layer (SnowLayer): a surface standing on the walkable ground, raised by the lying snow and carved by the
// footprint field. Both stages read the same height, so the vertex grid and the fragment's shading agree.
// Needs cx_wx_lib above it (the footprint field and the cover map's shelter test).
layout(binding = 28) uniform sampler2D uSnowGround;   // r = the walkmesh's height (world z), g = the share of the depth snow holds there
uniform vec4 uSnowGroundXf;   // xy = the map's world origin, z = texels per metre, w = 1 when the map belongs to this area
uniform vec4 uSnowDepthP;     // x = the depth in metres, y = how far a print carves toward the ground, z = the rim's rise as a share of the depth, w = the thinnest layer drawn (m)
uniform vec4 uSnowRim;     // x, y = metres out to the near and far rim taps: a bank rises where they read deeper than the point
/// Metres a vertex sinks under the ground where no snow lies, so the ground's own mesh hides it.
const float CX_SNOWL_SINK = 0.3;

/// The ground under <c>p</c> and the share of the depth snow holds there (0 off the map).
vec2 CxSnowGroundAt(vec2 p)
{
    if (uSnowGroundXf.w < 0.5) return vec2(0.0);
    vec2 size = vec2(textureSize(uSnowGround, 0));
    vec2 uv = (p - uSnowGroundXf.xy) * uSnowGroundXf.z / size;
    if (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0)))) return vec2(0.0);
    // a cubic B-spline in four bilinear taps: linear alone creased the surface at every 25 cm texel
    vec2 t = uv * size - 0.5, i = floor(t), f = t - i;
    vec2 f2 = f * f, f3 = f2 * f;
    vec2 w0 = (1.0 - 3.0 * f + 3.0 * f2 - f3) / 6.0, w1 = (4.0 - 6.0 * f2 + 3.0 * f3) / 6.0;
    vec2 w2 = (1.0 + 3.0 * f + 3.0 * f2 - 3.0 * f3) / 6.0, w3 = f3 / 6.0;
    vec2 g0 = w0 + w1, g1 = w2 + w3;
    vec2 h0 = (i - 0.5 + w1 / g0) / size, h1 = (i + 1.5 + w3 / g1) / size;
    return g0.y * (g0.x * textureLod(uSnowGround, vec2(h0.x, h0.y), 0.0).rg + g1.x * textureLod(uSnowGround, vec2(h1.x, h0.y), 0.0).rg)
         + g1.y * (g0.x * textureLod(uSnowGround, vec2(h0.x, h1.y), 0.0).rg + g1.x * textureLod(uSnowGround, vec2(h1.x, h1.y), 0.0).rg);
}

/// How deep the print field is pressed at <c>p</c> (0..1), and the rim of snow pushed up beside it.
vec2 CxSnowCarve(vec2 p)
{
    if (uWxRun.w <= 0.0) return vec2(0.0);
    const float tpm = float(CX_TRACK_SIZE) / CX_TRACK_PERIOD_M;
    ivec2 g = ivec2(floor(p * tpm - 0.5));
    int r = max(int(uSnowRim.x * tpm + 0.5), 1), r2 = max(int(uSnowRim.y * tpm + 0.5), r + 1);
    // two rings of taps: the near one shapes a print's lip, the far one the bank a wading body throws up either side
    float ring = uSnowRim.x > 0.0 ? 0.125 * (CxTrackTexel(g + ivec2(r, 0)) + CxTrackTexel(g - ivec2(r, 0))
                                           + CxTrackTexel(g + ivec2(0, r)) + CxTrackTexel(g - ivec2(0, r))
                                           + CxTrackTexel(g + ivec2(r2, 0)) + CxTrackTexel(g - ivec2(r2, 0))
                                           + CxTrackTexel(g + ivec2(0, r2)) + CxTrackTexel(g - ivec2(0, r2))) : 0.0;
    // untouched snow, the common case: the four texels under the point and the rim taps are all bare, so the smooth
    // sample would read nothing either -- skip its sixteen fetches
    float near = CxTrackTexel(g) + CxTrackTexel(g + ivec2(1, 0)) + CxTrackTexel(g + ivec2(0, 1)) + CxTrackTexel(g + ivec2(1, 1));
    if (near <= 0.0 && ring <= 0.0) return vec2(0.0);
    float c = CxTrack(p).x;
    return vec2(c, max(ring - c, 0.0));
}

/// The layer's surface over <c>p</c>: x = its height, y = the snow standing there (m, after carving), z = how
/// packed the snow is (the print's depth), w = the ground's height. <c>open</c> is the share of the sky above.
vec4 CxSnowSurface(vec2 p, float open, bool carve)
{
    vec2 g = CxSnowGroundAt(p);
    float base = uSnowDepthP.x * g.y * open;
    float d = base, packed = 0.0;
    if (carve && d > 0.0)
    {
        vec2 c = CxSnowCarve(p);
        packed = c.x;
        d = d * (1.0 - c.x * uSnowDepthP.y) + d * c.y * uSnowDepthP.z;
    }
    // only snow too thin to draw sinks out of sight, on a ramp rather than a step: a print's floor is packed snow, not a hole to the ground
    float top = mix(g.x - CX_SNOWL_SINK, g.x + d, smoothstep(0.0, uSnowDepthP.w, base));
    return vec4(top, d, packed, g.x);
}
#endif
