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
    float hc = texture(CX_PLUG_IMAGE_WAKE, uv).r;
    if (show)
    {
        foam = t.x > 0.25 ? mod(cell.x, 2.0) * 0.6 : 0.15 + clamp(abs(hc) * 40.0, 0.0, 0.85);
        return vec2(0.0);
    }
    vec2 slope = vec2(texture(CX_PLUG_IMAGE_WAKE, uv + t.xy).r - texture(CX_PLUG_IMAGE_WAKE, uv - t.xy).r,
                      texture(CX_PLUG_IMAGE_WAKE, uv + t.yx).r - texture(CX_PLUG_IMAGE_WAKE, uv - t.yx).r)
               * (0.5 * xf.z / t.x);
    foam = smoothstep(CX_WAKE_FOAM_LO, CX_WAKE_FOAM_HI, hc) * look.y * fade;
    return slope * (look.x * fade);
}
#endif
