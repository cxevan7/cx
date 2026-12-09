#include "cx_ownlit_synth.glsl"
#include "cx_wx_litsplice.glsl"
    // cx.shader slot "wlook": painted water's layer, after the weather splice so it rides that film rather than racing it
    CxPlugWaterLook(d, V, N, albedo, wxFilm, wxFilmRough, cxFilmF0);
#include "cx_ownlit_light.glsl"
#include "cx_wx_litprobe.glsl"
#include "cx_ownlit_tail.glsl"
