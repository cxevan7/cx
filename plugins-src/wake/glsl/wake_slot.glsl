// wake: slot "wake" in the owned water stage. Bends the surface normal by the wave field's slope and the wind's sea and
// shore break (wake_sea), which also offsets the refraction, and lays foam on crests, whitecaps and surf. It runs on all
// water, the stock mesh outside the grid too, so the sea has no window edge.
#include "wake_field.glsl"
#include "wake_sea.glsl"

vec3 CxPlugWakeNormal(vec3 N, vec2 surf, vec3 surfN, out float foam)
{
    vec2 tilt = CxWakeField(surf, foam);
    // falls and steep banks keep their own look; captures skip the sea as they skip the field
    if (surfN.z < 0.7) return N;
    if (uCapture == 0)
    {
        vec2 slope;
        float sea;
        CxSeaTotal(surf, slope, sea);
        tilt += slope;
        foam = 1.0 - (1.0 - clamp(foam, 0.0, 1.0)) * (1.0 - sea);
        foam = max(foam, CxFallFoam(surf, tilt));
        foam = max(foam, CxWakeBody(surf, tilt));
    }
    return normalize(N - vec3(tilt, 0.0));
}

// foam is white water lit as the surface is; ice has none
vec3 CxPlugWakeFoam(vec3 lit, float foam, float ice, vec3 light)
{
    return mix(lit, CX_WAKE_FOAM * light, clamp(foam, 0.0, 1.0) * (1.0 - clamp(ice, 0.0, 1.0)) * 0.8);
}
