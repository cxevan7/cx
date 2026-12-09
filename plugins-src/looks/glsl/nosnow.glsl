#include "decode.glsl"
// looks: slot "nosnow", lit stage. Water painted on a tile stays open to the snow: it lies on the banks, not the stream.
#include "cx_plug_params.glsl"

bool CxPlugNoSnow(CxDraw d) { return CX_PLUG_LOOKPAINT.x > 0.0 && abs(CxLookCode(d.leaf) - CX_WATER_LOOK) < 0.5; }
