// ice: slot "ice", the owned water stage (IceGlsl.Water).
#include "cx_plug_params.glsl"
float CxIceNoise(vec2 p) { return texture(uNoise, p).r; }
#include "ice_solid.glsl"
// the ice front's reach into the water at full freeze (metres of thickness), the shore's frost crust
const float CX_ICE_REACH = 4.0, CX_FROST_RIM = 0.3;
// metres of water this fragment stands over, kept from CxPlugIceCover for the shading
float cxIceDepth = 0.0;

float CxIceAmount() { return uCapture != 0 ? 0.0 : CX_PLUG_ICE.x; }

vec2 CxPlugIceCover(vec3 world, float depth)
{
    cxIceDepth = depth;
    float a = CxIceAmount();
    if (a <= 0.0) return vec2(0.0);
    float reach = a * CX_ICE_REACH + (texture(uNoise, world.xy * 0.35).r - 0.5) * 0.6;
    float ice = a >= 0.98 ? 1.0 : 1.0 - smoothstep(reach - 0.25, reach, depth);
    float frost = (1.0 - smoothstep(0.0, CX_FROST_RIM, depth)) * min(a * 3.0, 1.0) + ice * (1.0 - ice) * 3.0;
    frost = clamp(frost * smoothstep(0.3, 0.7, texture(uNoise, world.xy * 2.1).r + 0.3), 0.0, 1.0);
    return vec2(ice, frost);
}

float CxPlugIceShore() { return 1.0 - min(CxIceAmount() * 3.0, 1.0); }

/// Solid ice, lit: the water's light with the sun's shadow taken back out, on the ice's body, plus its sheen and
/// the snow over it. Nothing of the bed or the reflection reaches it.
vec3 CxIceSolidLit(vec3 light)
{
    vec3 Nf = normalize(vNrm), V = normalize(uEyePos - vWorld);
    float px = CxWeatherImpactPx(vWorld, V);
    float ndl = clamp(dot(Nf, uAreaDir), 0.0, 1.0);
    float vis = CxSunShadow(vWorld, Nf, ndl, ndl);
    // the water's light is unshadowed (its sky reflection wants that); opaque ice takes the shadow
    vec3 lightSh = max(light - uAreaDiffuse * (ndl * (1.0 - vis)), vec3(0.0));
    vec2 par = -V.xy / max(V.z, 0.25) * CX_ICE_BEND;
    vec4 cr = CxIceCracks(vWorld.xy, vWorld.xy + par * CX_ICE_SHEET_M, px, CX_PLUG_ICE.z);
    float bubbles = vDepth < 25.0 ? CxIceBubbles(vWorld.xy, par, px) : 0.0;
    vec3 body = CxIceBody(vWorld.xy, cr, bubbles, smoothstep(0.2, 3.0, cxIceDepth));
    vec2 grain = (vec2(CxIceNoise(vWorld.xy * 0.9), CxIceNoise(vWorld.xy * 0.9 + 0.5)) - 0.5) * 0.04;
    vec3 Ni = normalize(Nf + vec3(cr.zw + grain, 0.0));
    float NdotV = max(dot(Ni, V), 0.0);
    float sun = clamp(dot(Ni, uAreaDir), 0.0, 1.0) * vis;
    vec3 sheen = uAreaDiffuse * (sun * CxSpecLobe(Ni, V, uAreaDir, CX_ICE_ROUGH, CX_ICE_F0) * CxSpecBase(NdotV, CX_ICE_ROUGH))
               + uAreaAmbient * (0.5 * mix(CX_ICE_F0, 1.0, CxFresnel(NdotV)));
    vec3 col = body * lightSh + sheen;
    // snow lies thicker in the shallows by the bank; a footprint scuffs it off the ice
    float snow = CxIceSnow(vWorld.xy, CX_PLUG_ICE.y * CX_PLUG_ICE.w * CxIceSolid(CxIceAmount()),
                           1.0 - smoothstep(0.3, 2.5, cxIceDepth));
    snow *= 1.0 - 0.9 * CxIcePrint(vWorld.xy);
    return CxLitFloor(mix(col, CX_ICE_SNOW * lightSh, snow));
}

// forming ice: pale, faintly clouded, the bed half seen through it and a dull sheen; solid ice over that near full
// freeze; frost is matte white over both
vec3 CxPlugIceShade(vec3 lit, vec2 cover, vec3 refr, vec3 refl, float fresnel, vec3 shaded, vec3 light)
{
    vec3 iceCol = mix(refr * 0.6, CX_ICE * light, 0.65) + refl * (fresnel * 0.3) + shaded * 0.2;
    lit = mix(lit, CxLitFloor(iceCol), cover.x);
    float solid = CxIceSolid(CxIceAmount()) * cover.x;
    if (solid > 0.0) lit = mix(lit, CxIceSolidLit(light), solid);
    return mix(lit, CX_FROST * light, cover.y * 0.85);
}
