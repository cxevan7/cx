// wake: slot "wakelit" in the lit stage, the same field on painted water (the looks plugin's wlook layer).
#include "wake_field.glsl"

vec2 CxPlugWakePaintTilt(vec2 world, out float foam) { return CxWakeField(world, foam); }
