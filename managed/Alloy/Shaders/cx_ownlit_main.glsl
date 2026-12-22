// painted water's ice is a plugin's (cx.shader slot "icepaint"), at file scope ahead of main
#include "cx_plug_icepaint.glsl"
// and the waves a plugin stirs in it (cx.shader slot "wakelit")
#include "cx_plug_wakelit.glsl"
// and the draws it keeps snow off (cx.shader slot "nosnow")
#include "cx_plug_nosnow.glsl"
// and a creature's own coat, such as snow on its clothes (cx.shader slot "coat")
#include "cx_plug_coat.glsl"
#ifdef CX_GLOW_WRITE
#include "cx_ownlit_glow.glsl"
#endif
#ifdef CX_OIT_FOLIAGE
#include "cx_ownlit_fol.glsl"
#endif
#include "cx_ownlit_synth.glsl"
#include "cx_wx_litsplice.glsl"
    // cx.shader slot "wlook": painted water's layer, after the weather splice so it rides that film rather than racing it
    CxPlugWaterLook(d, V, N, albedo, wxFilm, wxFilmRough, cxFilmF0);
    // cx.shader slot "coat": the cx.creature value in leaf.w, on a creature's parts the weather's snow skips
    if (d.leaf.w > 0.0) CxPlugCoat(d, d.leaf.w, vWorld, Ng, V, N, albedo, rough, spec, metal, SpecularColor, envLevel);
#include "cx_ownlit_light.glsl"
#include "cx_wx_litprobe.glsl"
#include "cx_ownlit_tail.glsl"
