// wake: slot "wavez" in the water grid's vertex stage. Lifts each grid vertex by the wake field (CX_PLUG_WAKEZ: x
// height gain, yzw 0) and by the wind's sea and shore break (wake_sea, CX_PLUG_WAKESEA), the same surface the "wake"
// slot shades, so the moving mesh and its normals agree.
#include "cx_plug_params.glsl"
#include "cx_plug_images.glsl"
// the vertex stage has no uCapture: only CxWakeHeight
#define CX_WAKE_HEIGHT_ONLY 1
#include "wake_field.glsl"
#include "wake_sea.glsl"

// the most the field's rings lift or sink the surface (m)
const float CX_WAKE_RING_M = 0.06;

/// The height (m) the grid's vertex at world xy rises by.
float CxPlugWaveZ(vec2 xy)
{
    vec2 slope;
    float foam;
    // the field is tuned to bend light; as a height its rings ride a few centimetres, never a step off the surface
    float rings = CX_WAKE_RING_M * tanh(CxWakeHeight(xy) * CX_PLUG_WAKEZ.x / CX_WAKE_RING_M);
    return rings + CxWakeBodyH(xy) + CxSeaTotal(xy, slope, foam);
}
