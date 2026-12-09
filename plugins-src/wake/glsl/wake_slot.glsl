// wake: slot "wake" in the owned water stage. Bends the surface normal by the wave field's slope, which also offsets
// the refraction, and lays foam on its crests. CX_PLUG_WAKE: xy the field's corner (world), z 1/(side x metres a
// texel), w 1 while it runs; CX_PLUG_WAKELOOK: x slope gain, y foam gain, z the share of the image the window fills,
// w 1 = show the field as foam (debug: checker = field idle, stripes = no image bound, haze = window, white = waves).
#include "cx_plug_params.glsl"
#include "cx_plug_images.glsl"

// crest heights (m) where foam starts and where it is full
const float CX_WAKE_FOAM_LO = 0.012, CX_WAKE_FOAM_HI = 0.035;
const vec3 CX_WAKE_FOAM = vec3(0.86, 0.9, 0.92);

vec3 CxPlugWakeNormal(vec3 N, vec2 surf, vec3 surfN, out float foam)
{
    foam = 0.0;
    vec4 xf = CX_PLUG_WAKE, look = CX_PLUG_WAKELOOK;
    bool show = look.w > 0.5 && uCapture == 0;
    vec2 cell = floor(surf);
    if (show && xf.w <= 0.0) { foam = mod(cell.x + cell.y, 2.0) * 0.6; return N; }
    if (xf.w <= 0.0 || uCapture != 0 || surfN.z < 0.7) return N;
    vec2 uv = (surf - xf.xy) * xf.z;
    float rim = min(min(uv.x, uv.y), look.z - max(uv.x, uv.y));
    if (rim <= 0.0) return N;
    float fade = smoothstep(0.0, 0.06 * look.z, rim);
    vec2 t = vec2(1.0 / float(textureSize(CX_PLUG_IMAGE_WAKE, 0).x), 0.0);
    float hc = texture(CX_PLUG_IMAGE_WAKE, uv).r;
    if (show)
    {
        foam = t.x > 0.25 ? mod(cell.x, 2.0) * 0.6 : 0.15 + clamp(abs(hc) * 40.0, 0.0, 0.85);
        return N;
    }
    vec2 slope = vec2(texture(CX_PLUG_IMAGE_WAKE, uv + t.xy).r - texture(CX_PLUG_IMAGE_WAKE, uv - t.xy).r,
                      texture(CX_PLUG_IMAGE_WAKE, uv + t.yx).r - texture(CX_PLUG_IMAGE_WAKE, uv - t.yx).r)
               * (0.5 * xf.z / t.x);
    foam = smoothstep(CX_WAKE_FOAM_LO, CX_WAKE_FOAM_HI, hc) * look.y * fade;
    return normalize(N - vec3(slope * (look.x * fade), 0.0));
}

// foam is white water lit as the surface is; ice has none
vec3 CxPlugWakeFoam(vec3 lit, float foam, float ice, vec3 light)
{
    return mix(lit, CX_WAKE_FOAM * light, clamp(foam, 0.0, 1.0) * (1.0 - clamp(ice, 0.0, 1.0)) * 0.8);
}
