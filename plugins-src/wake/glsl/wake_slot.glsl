// wake: slot "wake" in the owned water stage. Bends the surface normal by the wave field's slope, which also offsets
// the refraction, and lays foam on its crests.
#include "wake_field.glsl"

vec3 CxPlugWakeNormal(vec3 N, vec2 surf, vec3 surfN, out float foam)
{
    vec2 tilt = CxWakeField(surf, foam);
    return surfN.z < 0.7 ? N : normalize(N - vec3(tilt, 0.0));
}

// foam is white water lit as the surface is; ice has none
vec3 CxPlugWakeFoam(vec3 lit, float foam, float ice, vec3 light)
{
    return mix(lit, CX_WAKE_FOAM * light, clamp(foam, 0.0, 1.0) * (1.0 - clamp(ice, 0.0, 1.0)) * 0.8);
}
