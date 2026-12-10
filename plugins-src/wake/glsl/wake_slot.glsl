// wake: slot "wake" in the owned water stage. Bends the surface normal by the wave field's slope and the wind's sea and
// shore break (wake_sea), which also offsets the refraction, and lays foam on crests, whitecaps and surf. It runs on all
// water, the stock mesh outside the grid too, so the sea has no window edge.
#include "wake_field.glsl"
#include "wake_sea.glsl"

// the short wind waves the grid and the sea's four long ones cannot hold: three noise layers drifting with the wind
const vec3 CX_RIPPLE_SCALE = vec3(0.13, 0.37, 0.91);   // noise repeats a metre at each layer
const vec3 CX_RIPPLE_WEIGHT = vec3(0.5, 0.33, 0.17);
// the light that glows through a wave's back when the sun is behind it (Atlas, GDC 2019): colour and gain
const vec3 CX_SEA_SCATTER = vec3(0.10, 0.34, 0.30);
const float CX_SEA_SCATTER_GAIN = 6.0;

// the sea's height and the bent normal at this fragment, kept for the scatter in CxPlugWakeFoam
float cxWakeSeaH = 0.0;
vec3 cxWakeN = vec3(0.0, 0.0, 1.0);

/// The wind ripples' tilt at world xy: rms slope from Cox-Munk at the area's wind (0.003 + 0.00512 U, U in m/s),
/// faded out with distance where the pixel cannot hold them.
vec2 CxWakeRipple(vec2 xy)
{
    vec2 wd;
    float windK = CxSeaWind(wd);
    if (windK <= 0.0) return vec2(0.0);
    float rms = sqrt(0.003 + 0.00512 * windK * 10.0) * (1.0 - smoothstep(25.0, 90.0, vDepth));
    if (rms <= 0.0) return vec2(0.0);
    float t = CxClock() * 0.001, e = 1.0 / float(textureSize(uNoise, 0).x);
    vec2 tilt = vec2(0.0);
    for (int i = 0; i < 3; i++)
    {
        float c = cos(float(i) * 0.9), sn = sin(float(i) * 0.9);
        vec2 q = mat2(c, sn, -sn, c) * xy * CX_RIPPLE_SCALE[i] - wd * (t * 0.6 * sqrt(CX_RIPPLE_SCALE[i]));
        vec2 g = vec2(texture(uNoise, q + vec2(e, 0.0)).r - texture(uNoise, q - vec2(e, 0.0)).r,
                      texture(uNoise, q + vec2(0.0, e)).r - texture(uNoise, q - vec2(0.0, e)).r);
        tilt += mat2(c, -sn, sn, c) * g * CX_RIPPLE_WEIGHT[i];
    }
    return tilt * (2.0 * rms);
}

vec3 CxPlugWakeNormal(vec3 N, vec2 surf, vec3 surfN, out float foam)
{
    vec2 tilt = CxWakeField(surf, foam);
    // falls and steep banks keep their own look; captures skip the sea as they skip the field
    if (surfN.z < 0.7) return N;
    if (uCapture == 0)
    {
        vec2 slope;
        float sea;
        cxWakeSeaH = CxSeaTotal(surf, slope, sea);
        tilt += slope + CxWakeRipple(surf);
        foam = 1.0 - (1.0 - clamp(foam, 0.0, 1.0)) * (1.0 - sea);
        foam = max(foam, CxFallFoam(surf, tilt));
        foam = max(foam, CxWakeBody(surf, tilt));
        // a whisker of foam keeps CxPlugWakeFoam running for the scatter on bare water
        foam = max(foam, 1e-4);
    }
    cxWakeN = normalize(N - vec3(tilt, 0.0));
    return cxWakeN;
}

// foam is white water lit as the surface is; ice has none
vec3 CxPlugWakeFoam(vec3 lit, float foam, float ice, vec3 light)
{
    float open = 1.0 - clamp(ice, 0.0, 1.0);
    // a crest with the sun behind it glows green-blue through its thin back
    vec3 V = normalize(uEyePos - vWorld);
    float back = pow(max(dot(uAreaDir, -V), 0.0), 4.0) * (0.5 - 0.5 * dot(uAreaDir, cxWakeN));
    lit += CX_SEA_SCATTER * uAreaDiffuse * (CX_SEA_SCATTER_GAIN * max(cxWakeSeaH, 0.0) * back * open);
    return mix(lit, CX_WAKE_FOAM * light, clamp(foam, 0.0, 1.0) * open * 0.8);
}
