#ifndef CX_WX_TRACK
#define CX_WX_TRACK
// Footprints on snow, sand, dirt, mud, and CxFootprints-forced surfaces (Weather.Tracks): one world-tiling RGBA32F
// texture the CPU stamps at each real foot contact.
//   x = depth 0..1
//   y = when it was pressed (uWxRun.z's clock)
//   z = packed integer tag: (tileX + 512) | ((tileY + 512) << 10) | (kind << 20)
//       kind: 0 = weather snow, 1 = terrain snow, 2 = sand, 3 = dirt, 4 = mud
//   w = world Z of the footfall (metres), so prints never bleed onto roofs or decks above/below.
// Needs uWxRun (cx_wx_lib): z = clock now, w = refill rate per second (0 = no live prints),
// and uTrackBounds: live world-XY AABB so far surfaces skip all track fetches.
layout(binding = 27) uniform sampler2D uWxTrack;
uniform vec4 uTrackBounds;
const int CX_TRACK_SIZE = 1024;
const float CX_TRACK_PERIOD_M = 12.8;
const int CX_TRACK_TILE_BIAS = 512;
const int CX_TRACK_TILE_MASK = 1023;
const int CX_TRACK_KIND_SHIFT = 20;
const int CX_TRACK_KIND_MASK = 7;
/// Vertical tolerance (metres) between a fragment's world Z and the stamped foot height.
const float CX_TRACK_Z_TOL = 0.75;
/// Surface kinds packed into the track texel's tag (z bits 20..22).
const int CX_TRACK_WEATHER_SNOW = 0;
const int CX_TRACK_SNOW = 1;
const int CX_TRACK_SAND = 2;
const int CX_TRACK_DIRT = 3;
const int CX_TRACK_MUD = 4;
/// Material CxFootprints modes packed into d.ext2.y bits 1..3: 0 = auto, 1 = off, 2 = on, 3..6 = snow/sand/dirt/mud.
const int CX_FP_AUTO = 0;
const int CX_FP_OFF = 1;
const int CX_FP_ON = 2;
/// Share of lying weather snow cover a full-depth print packs away: the ground starts to show through a trampled path.
const float CX_WX_TRACK_BARE = 0.28;
/// Metres a full-depth snow print sinks, for the tilt of its walls.
const float CX_WX_TRACK_DENT = 0.075;
/// Share of its brightness a full-depth print's floor loses: packed snow is cooler and deeper than loose powder.
const float CX_WX_TRACK_DARK = 0.26;

// zTest false reads every print whatever its height: the snow layer stands over the ground the print was pressed on
float CxTrackTexelAt(ivec2 g, bool zTest, float worldZ, inout float bestDepth, inout int bestKind)
{
    ivec2 tile = ivec2(floor(vec2(g) / float(CX_TRACK_SIZE)));
    vec4 t = texelFetch(uWxTrack, g - tile * CX_TRACK_SIZE, 0);
    if (t.x <= 0.0) return 0.0;
    int tag = int(t.z);
    int tx = (tag & CX_TRACK_TILE_MASK) - CX_TRACK_TILE_BIAS;
    int ty = ((tag >> 10) & CX_TRACK_TILE_MASK) - CX_TRACK_TILE_BIAS;
    if (tx != tile.x || ty != tile.y) return 0.0;
    if (zTest && abs(worldZ - t.w) > CX_TRACK_Z_TOL) return 0.0;
    float d = t.x * clamp(1.0 - (uWxRun.z - t.y) * uWxRun.w, 0.0, 1.0);
    if (d > bestDepth)
    {
        bestDepth = d;
        bestKind = (tag >> CX_TRACK_KIND_SHIFT) & CX_TRACK_KIND_MASK;
    }
    return d;
}

float CxTrackTexel(ivec2 g, float worldZ, inout float bestDepth, inout int bestKind)
{
    return CxTrackTexelAt(g, true, worldZ, bestDepth, bestKind);
}

/// Any print's depth at texel g, whatever its height or kind.
float CxTrackTexel(ivec2 g)
{
    float best = 0.0;
    int kind = 0;
    return CxTrackTexelAt(g, false, 0.0, best, kind);
}

/// x = the print's depth at this point (0..1), yz = its gradient per metre, pointing into the print. A cubic B-spline
/// over the 4x4 texels around the point, by hand -- the tile tags must be compared per texel, never filtered -- so
/// the depth and its gradient are smooth across texel edges and a print's walls show no texel steps.
/// kind = the surface kind of the deepest contributing texel; zTest false reads prints at any height.
vec3 CxTrackAt(vec3 p, bool zTest, out int kind)
{
    kind = CX_TRACK_WEATHER_SNOW;
    if (uWxRun.w <= 0.0 || p.x < uTrackBounds.x || p.y < uTrackBounds.y || p.x > uTrackBounds.z || p.y > uTrackBounds.w)
        return vec3(0.0);
    const float tpm = float(CX_TRACK_SIZE) / CX_TRACK_PERIOD_M;
    vec2 g = p.xy * tpm - 0.5;
    ivec2 i = ivec2(floor(g));
    vec2 f = g - vec2(i), f2 = f * f, f3 = f2 * f;
    float bestD = 0.0;
    vec4 wx = vec4(1.0 - 3.0 * f.x + 3.0 * f2.x - f3.x, 4.0 - 6.0 * f2.x + 3.0 * f3.x,
                   1.0 + 3.0 * f.x + 3.0 * f2.x - 3.0 * f3.x, f3.x) / 6.0;
    vec4 wy = vec4(1.0 - 3.0 * f.y + 3.0 * f2.y - f3.y, 4.0 - 6.0 * f2.y + 3.0 * f3.y,
                   1.0 + 3.0 * f.y + 3.0 * f2.y - 3.0 * f3.y, f3.y) / 6.0;
    vec4 dx = vec4(-1.0 + 2.0 * f.x - f2.x, -4.0 * f.x + 3.0 * f2.x, 1.0 + 2.0 * f.x - 3.0 * f2.x, f2.x) * 0.5;
    vec4 dy = vec4(-1.0 + 2.0 * f.y - f2.y, -4.0 * f.y + 3.0 * f2.y, 1.0 + 2.0 * f.y - 3.0 * f2.y, f2.y) * 0.5;
    vec3 r = vec3(0.0);
    for (int y = 0; y < 4; y++)
    for (int x = 0; x < 4; x++)
    {
        float v = CxTrackTexelAt(i + ivec2(x - 1, y - 1), zTest, p.z, bestD, kind);
        r += v * vec3(wx[x] * wy[y], dx[x] * wy[y] * tpm, wx[x] * dy[y] * tpm);
    }
    return r;
}

/// Prints within CX_TRACK_Z_TOL of world point p.
vec3 CxTrack(vec3 p, out int kind) { return CxTrackAt(p, true, kind); }

/// Prints under world xy p at any height (the snow layer, ice).
vec3 CxTrack(vec2 p)
{
    int kind;
    return CxTrackAt(vec3(p, 0.0), false, kind);
}

/// Shade a footprint pressed directly into a terrain or CxFootprints-forced surface (terrain snow, sand, dirt, mud).
/// Dirt responds to rain wetness (wet 0..1), deepening and turning damper/glossier as the ground soaks.
/// Keeps dielectric F0 intact (never inflates spec); damp sheen comes from roughness alone.
void CxApplySurfaceTrack(vec3 track, int kind, float wet, float weight,
                         inout vec3 N, inout vec3 albedo, inout float rough, inout float occl)
{
    float d = clamp(track.x * weight, 0.0, 1.0);
    if (d <= 0.0) return;
    float dent, targetRough, roughBlend, occlMin;
    vec3 tint;
    if (kind == CX_TRACK_SNOW)
    {
        dent = CX_WX_TRACK_DENT;
        tint = vec3(0.70, 0.78, 0.90);
        targetRough = 0.42;
        roughBlend = d;
        occlMin = 0.85;
    }
    else if (kind == CX_TRACK_MUD)
    {
        dent = 0.078;
        tint = vec3(0.54, 0.52, 0.50);
        targetRough = 0.26;
        roughBlend = d;
        occlMin = 0.76;
    }
    else if (kind == CX_TRACK_DIRT)
    {
        dent = mix(0.044, 0.072, wet);
        tint = mix(vec3(0.78, 0.76, 0.73), vec3(0.56, 0.54, 0.52), wet);
        targetRough = mix(max(rough, 0.75), 0.30, wet);
        roughBlend = d * mix(0.5, 1.0, wet);
        occlMin = mix(0.88, 0.78, wet);
    }
    else
    {
        dent = 0.068;
        tint = mix(vec3(0.70, 0.67, 0.63), vec3(0.56, 0.54, 0.51), wet);
        targetRough = mix(max(rough, 0.78), 0.38, wet);
        roughBlend = d;
        occlMin = 0.82;
    }
    N = normalize(N + vec3(track.yz * (dent * weight), 0.0));
    albedo *= mix(vec3(1.0), tint, d);
    rough = mix(rough, targetRough, roughBlend);
    occl *= mix(1.0, occlMin, d);
}
#endif
