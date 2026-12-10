// wake: the wave field as both slots read it. CX_PLUG_WAKE: xy the field's corner (world), z 1/(side x metres a
// texel), w 1 while it runs; CX_PLUG_WAKELOOK: x slope gain, y foam gain, z the share of the image the window fills,
// w 1 = show the field as foam (debug: checker = field idle, stripes = no image bound, haze = window, white = waves).
#include "cx_plug_params.glsl"
#include "cx_plug_images.glsl"

// crest heights (m) where foam starts and where it is full
const float CX_WAKE_FOAM_LO = 0.05, CX_WAKE_FOAM_HI = 0.11;
const vec3 CX_WAKE_FOAM = vec3(0.86, 0.9, 0.92);

/// The field's height (m, unscaled) at world xy, faded to nothing at the window's rim; zero outside it or while idle.
/// textureLod and no uCapture, so the grid's vertex stage can read it.
float CxWakeHeight(vec2 surf)
{
    vec4 xf = CX_PLUG_WAKE;
    if (xf.w <= 0.0) return 0.0;
    float share = CX_PLUG_WAKELOOK.z;
    vec2 uv = (surf - xf.xy) * xf.z;
    float rim = min(min(uv.x, uv.y), share - max(uv.x, uv.y));
    if (rim <= 0.0) return 0.0;
    return textureLod(CX_PLUG_IMAGE_WAKE, uv, 0.0).r * smoothstep(0.0, 0.06 * share, rim);
}

// A wading body's own water (CX_PLUG_WAKEBA/BB: xy, velocity xy; CX_PLUG_WAKEBR: xy their radii, 0 = none, z gain):
// the bow wave it shoves up ahead, the hollow behind and the water piled along its flanks, scaled by its speed.
const float CX_BODY_MOUND = 0.18, CX_BODY_RUN = 4.5, CX_BODY_REST = 0.02, CX_BODY_TILT = 1.5;

float CxBodySq(float x) { return x * x; }

float CxBodyOne(vec2 p, vec4 b, float r, float gain)
{
    if (r <= 0.0) return 0.0;
    vec2 d = p - b.xy;
    if (dot(d, d) > CxBodySq(8.0 * r + 1.0)) return 0.0;
    float s = length(b.zw);
    vec2 dir = s > 0.05 ? b.zw / s : vec2(1.0, 0.0);
    float u = dot(d, dir), v = dot(d, vec2(-dir.y, dir.x)), back = max(-u, 0.0);
    float k = clamp(s / CX_BODY_RUN, 0.0, 1.2);
    // the bow wave sloshes a little as the legs drive through it
    float slosh = 1.0 + 0.15 * sin(CxClock() * 0.0071 + b.x * 1.3);
    float bow = exp(-CxBodySq((u - 0.55 * r) / (0.75 * r)) - CxBodySq(v / (1.1 * r))) * slosh;
    float stern = exp(-CxBodySq((u + r) / r) - CxBodySq(v / (0.8 * r)));
    // two ridges that open out behind like a V and fade
    float arm = exp(-CxBodySq((abs(v) - 0.9 * r - back * 0.36) / (0.35 * r + back * 0.08)) - back / (3.0 * r))
              * smoothstep(0.6 * r, -0.2 * r, u);
    float rest = CX_BODY_REST * exp(-CxBodySq((length(d) - 1.1 * r) / (0.35 * r)));
    return gain * (CX_BODY_MOUND * k * (bow - 0.75 * stern + 0.45 * arm) + rest);
}

/// White water a moving body churns where its legs cut the surface, and the broken water trailing down its V.
float CxBodyFrothOne(vec2 p, vec4 b, float r, float gain)
{
    if (r <= 0.0) return 0.0;
    vec2 d = p - b.xy;
    if (dot(d, d) > CxBodySq(8.0 * r + 1.0)) return 0.0;
    float s = length(b.zw), k = clamp(s / CX_BODY_RUN, 0.0, 1.0) * min(gain, 1.0);
    if (k <= 0.0) return 0.0;
    vec2 dir = b.zw / s;
    float u = dot(d, dir), v = dot(d, vec2(-dir.y, dir.x)), back = max(-u, 0.0);
    float rho = length(d);
    // a collar round the legs, fullest at the front where they push into the water
    float collar = exp(-CxBodySq((rho - 0.95 * r) / (0.3 * r))) * (0.55 + 0.45 * clamp(u / r, -1.0, 1.0));
    float arm = exp(-CxBodySq((abs(v) - 0.9 * r - back * 0.36) / (0.25 * r + back * 0.06)) - back / (2.0 * r))
              * smoothstep(0.2 * r, -0.4 * r, u);
    return clamp(k * (0.9 * collar + 0.6 * arm), 0.0, 0.85);
}

float CxBodyFroth(vec2 p)
{
    float f = 0.0;
#if defined(CX_PLUG_WAKEBR) && defined(CX_PLUG_WAKEBA)
    f = max(f, CxBodyFrothOne(p, CX_PLUG_WAKEBA, CX_PLUG_WAKEBR.x, CX_PLUG_WAKEBR.z));
#endif
#if defined(CX_PLUG_WAKEBR) && defined(CX_PLUG_WAKEBB)
    f = max(f, CxBodyFrothOne(p, CX_PLUG_WAKEBB, CX_PLUG_WAKEBR.y, CX_PLUG_WAKEBR.z));
#endif
    return f;
}

/// Every wading body's height (m) at world xy.
float CxWakeBodyH(vec2 p)
{
    float h = 0.0;
#if defined(CX_PLUG_WAKEBR) && defined(CX_PLUG_WAKEBA)
    h += CxBodyOne(p, CX_PLUG_WAKEBA, CX_PLUG_WAKEBR.x, CX_PLUG_WAKEBR.z);
#endif
#if defined(CX_PLUG_WAKEBR) && defined(CX_PLUG_WAKEBB)
    h += CxBodyOne(p, CX_PLUG_WAKEBB, CX_PLUG_WAKEBR.y, CX_PLUG_WAKEBR.z);
#endif
    return h;
}

#ifndef CX_WAKE_HEIGHT_ONLY
/// The tilt the field adds at world xy (subtract from the normal's xy) and its crest foam; zero outside the window.
vec2 CxWakeField(vec2 surf, out float foam)
{
    foam = 0.0;
    vec4 xf = CX_PLUG_WAKE, look = CX_PLUG_WAKELOOK;
    bool show = look.w > 0.5 && uCapture == 0;
    vec2 cell = floor(surf);
    if (show && xf.w <= 0.0) { foam = mod(cell.x + cell.y, 2.0) * 0.6; return vec2(0.0); }
    if (xf.w <= 0.0 || uCapture != 0) return vec2(0.0);
    vec2 uv = (surf - xf.xy) * xf.z;
    float rim = min(min(uv.x, uv.y), look.z - max(uv.x, uv.y));
    if (rim <= 0.0) return vec2(0.0);
    float fade = smoothstep(0.0, 0.06 * look.z, rim);
    vec2 t = vec2(1.0 / float(textureSize(CX_PLUG_IMAGE_WAKE, 0).x), 0.0);
    vec4 here = texture(CX_PLUG_IMAGE_WAKE, uv);
    float hc = here.r;
    if (show)
    {
        foam = t.x > 0.25 ? mod(cell.x, 2.0) * 0.6 : 0.15 + clamp(abs(hc) * 40.0, 0.0, 0.85);
        return vec2(0.0);
    }
    vec2 slope = vec2(texture(CX_PLUG_IMAGE_WAKE, uv + t.xy).r - texture(CX_PLUG_IMAGE_WAKE, uv - t.xy).r,
                      texture(CX_PLUG_IMAGE_WAKE, uv + t.yx).r - texture(CX_PLUG_IMAGE_WAKE, uv - t.yx).r)
               * (0.5 * xf.z / t.x);
    // crest foam now, and the foam the field kept from churn and earlier crests (its third channel)
    foam = max(smoothstep(CX_WAKE_FOAM_LO, CX_WAKE_FOAM_HI, hc), here.b) * look.y * fade;
    return slope * (look.x * fade);
}

/// One waterfall's churned water (CX_PLUG_WAKEFA/FB: xy where it lands, z radius m, w strength; w 0 = none): foam
/// that boils in clumps and a choppy tilt. Zero in a capture's caller, which skips the field.
float CxFallPatch(vec2 surf, vec4 f, inout vec2 tilt)
{
    if (f.w <= 0.0) return 0.0;
    vec2 d = surf - f.xy;
    float r = length(d);
    if (r >= f.z) return 0.0;
    float t = CxClock() * 0.001, a = atan(d.y, d.x);
    // clumps that roll outward from the impact and turn over
    float boil = 0.5 + 0.25 * sin(a * 7.0 + t * 5.3 - r * 4.0) + 0.25 * sin(a * 11.0 - t * 3.7 + r * 6.5);
    float body = 1.0 - smoothstep(0.3 * f.z, f.z, r);
    tilt += 0.12 * f.w * body * vec2(sin(r * 9.0 - t * 11.0 + a * 3.0), cos(r * 8.0 - t * 9.0 - a * 2.0));
    return clamp(f.w * body * (0.55 + 0.6 * boil), 0.0, 1.0);
}

/// The wading bodies' tilt (added to tilt) and the white water where a bow wave piles up.
float CxWakeBody(vec2 p, inout vec2 tilt)
{
    float h = CxWakeBodyH(p);
    if (h == 0.0) return 0.0;
    const float e = 0.06;
    vec2 g = vec2(CxWakeBodyH(p + vec2(e, 0.0)) - CxWakeBodyH(p - vec2(e, 0.0)),
                  CxWakeBodyH(p + vec2(0.0, e)) - CxWakeBodyH(p - vec2(0.0, e))) / (2.0 * e);
    tilt += g * CX_BODY_TILT;
    float churn = 0.75 + 0.25 * sin(p.x * 23.0 + p.y * 17.0 + CxClock() * 0.013);
    return max(0.7 * smoothstep(0.06, 0.16, h), CxBodyFroth(p)) * churn;
}

/// Every fall's foam and tilt at world xy.
float CxFallFoam(vec2 surf, inout vec2 tilt)
{
    float foam = 0.0;
#ifdef CX_PLUG_WAKEFA
    foam = max(foam, CxFallPatch(surf, CX_PLUG_WAKEFA, tilt));
#endif
#ifdef CX_PLUG_WAKEFB
    foam = max(foam, CxFallPatch(surf, CX_PLUG_WAKEFB, tilt));
#endif
    return foam;
}
#endif
