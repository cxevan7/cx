// wake: slot "wakelit" in the lit stage, the same field on painted water (the looks plugin's wlook layer).
#include "wake_field.glsl"

vec2 CxPlugWakePaintTilt(vec2 world, out float foam)
{
    vec2 tilt = CxWakeField(world, foam);
    if (uCapture == 0) foam = max(foam, CxFallFoam(world, tilt));
    return tilt;
}
