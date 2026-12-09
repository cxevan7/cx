// ice: slot "icepaint", painted water in the lit stage (IceGlsl.Paint).
#include "cx_plug_params.glsl"
float CxIceNoise(vec2 p) { return CxWxNoise(p * CX_WX_NOISE_TILE_M, 0.0).z; }
#include "ice_solid.glsl"
float CxIcePaintAmount() { return uCapture != 0 ? 0.0 : CX_PLUG_ICE.x; }

vec2 CxPlugIcePaintCover(vec3 world)
{
    float a = CxIcePaintAmount();
    if (a <= 0.0) return vec2(0.0);
    float n = CxWxNoise(world.xy * 2.0, 0.0).z;
    float ice = a >= 0.98 ? 1.0 : smoothstep(n - 0.12, n + 0.12, a * 1.25 - 0.1);
    return vec2(ice, ice * (1.0 - ice) * 4.0);
}

// solid ice keeps a dull sheen: the film mostly goes and what is left is rough; a crack's lip tilts the normal
void CxPlugIcePaintSurface(vec3 world, vec2 cover, inout vec3 N, inout float film, inout float filmRough)
{
    float solid = CxIceSolid(CxIcePaintAmount()) * cover.x;
    if (solid <= 0.0) return;
    vec3 V = normalize(uEyePos - world);
    vec4 cr = CxIceCracks(world.xy, world.xy, CxWeatherImpactPx(world, V), CX_PLUG_ICE.z);
    N = normalize(N + vec3(cr.zw * solid, 0.0));
    film *= 1.0 - 0.85 * solid;
    filmRough = mix(filmRough, CX_ICE_ROUGH, solid);
}

vec3 CxPlugIcePaintAlbedo(vec3 albedo, vec3 bed, vec2 cover)
{
    albedo = mix(albedo, mix(bed * 0.5 + 0.12, CX_ICE, 0.55), cover.x);
    float solid = CxIceSolid(CxIcePaintAmount()) * cover.x;
    if (solid > 0.0)
    {
        vec3 V = normalize(uEyePos - vWorld);
        float px = CxWeatherImpactPx(vWorld, V);
        vec2 par = -V.xy / max(V.z, 0.25) * CX_ICE_BEND;
        vec4 cr = CxIceCracks(vWorld.xy, vWorld.xy + par * CX_ICE_SHEET_M, px, CX_PLUG_ICE.z);
        float bubbles = vDepth < 25.0 ? CxIceBubbles(vWorld.xy, par, px) : 0.0;
        // painted water has no depth: a middling thickness
        vec3 body = CxIceBody(vWorld.xy, cr, bubbles, 0.5);
        float snow = CxIceSnow(vWorld.xy, CX_PLUG_ICE.y * CX_PLUG_ICE.w * CxIceSolid(CxIcePaintAmount()), 0.0);
        snow *= 1.0 - 0.9 * CxIcePrint(vWorld.xy);
        albedo = mix(albedo, mix(body, CX_ICE_SNOW, snow), solid);
    }
    return mix(albedo, CX_FROST, cover.y * 0.8);
}
