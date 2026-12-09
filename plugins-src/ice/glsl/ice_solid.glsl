// ice: what both slot texts share -- the solid ice's crack network, its trapped bubbles and the snow dusting it.
// Each slot text defines CxIceNoise (0..1 at uv p) and includes this after it; Glsl.Stage splices it in.
// CX_PLUG_ICE: x the freeze shown, y the lying snow, z the crack amount, w the snow-on-ice setting
const vec3 CX_ICE = vec3(0.72, 0.8, 0.86), CX_FROST = vec3(0.9, 0.93, 0.96);
// solid ice: the body clear and clouded, a fracture's white, the snow dusting it
const vec3 CX_ICE_CLEAR = vec3(0.5, 0.66, 0.78), CX_ICE_CLOUD = vec3(0.78, 0.86, 0.91);
const vec3 CX_ICE_FRACTURE = vec3(0.93, 0.96, 0.99), CX_ICE_SNOW = vec3(0.94, 0.96, 0.99);
// the freeze over which ice reads solid; the crack plates and the fine crazing between them (m)
const vec2 CX_ICE_SOLID = vec2(0.7, 0.95);
const float CX_ICE_PLATE_M = 1.7, CX_ICE_FINE_M = 0.45;
// metres sideways per metre down a ray bends to inside ice (index 1.31), and the depth the fracture sheets reach
const float CX_ICE_BEND = 0.76, CX_ICE_SHEET_M = 0.09;
// the sheen: a slightly rough lobe at ice's own head-on reflectance
const float CX_ICE_ROUGH = 0.16, CX_ICE_F0 = 0.018;

float CxIceSolid(float a) { return smoothstep(CX_ICE_SOLID.x, CX_ICE_SOLID.y, a); }

vec2 CxIceHash2(vec2 c)
{
    uvec2 q = uvec2(ivec2(c)) * uvec2(1597334673u, 3812015801u);
    uint n = (q.x ^ q.y) * 1597334673u;
    return vec2(uvec2(n, n * 16807u)) * (1.0 / 4294967295.0);
}

/// Distance (cell units) to the nearest border of a jittered cell field, and that border's normal. Hashed per
/// world cell, so the network never repeats; the jitter is held to 0.75 so a 3x3 search stays exact enough.
vec3 CxIceCells(vec2 p)
{
    vec2 n = floor(p), f = p - n, mg = vec2(0.0), mr = vec2(0.0);
    float md = 8.0;
    for (int j = -1; j <= 1; j++)
    for (int i = -1; i <= 1; i++)
    {
        vec2 g = vec2(i, j), r = g + 0.125 + 0.75 * CxIceHash2(n + g) - f;
        float d = dot(r, r);
        if (d < md) { md = d; mr = r; mg = g; }
    }
    md = 8.0;
    vec2 mn = vec2(0.0);
    for (int j = -1; j <= 1; j++)
    for (int i = -1; i <= 1; i++)
    {
        vec2 g = mg + vec2(i, j), r = g + 0.125 + 0.75 * CxIceHash2(n + g) - f;
        vec2 e = r - mr;
        if (dot(e, e) < 1e-5) continue;
        e = normalize(e);
        float d = dot(0.5 * (mr + r), e);
        if (d < md) { md = d; mn = e; }
    }
    return vec3(md, mn);
}

/// The cracks at <surf>, seen again at <deep> (the same point CX_ICE_SHEET_M down the view ray): x = the hairline at
/// the surface, y = the white fracture sheet inside, zw = the tilt a crack's lip gives the surface. px = the pixel
/// footprint (m); amount 0..1 thins the network out in patches.
vec4 CxIceCracks(vec2 surf, vec2 deep, float px, float amount)
{
    if (amount <= 0.0) return vec4(0.0);
    // the warp bends the plates' straight edges into a fracture's wander
    vec2 warp = (vec2(CxIceNoise(surf * 0.11), CxIceNoise(surf * 0.11 + vec2(0.37, 0.71))) - 0.5) * 0.7;
    float keep = smoothstep(0.9 - amount, 1.1 - amount, CxIceNoise(surf * 0.043 + 0.5) + 0.25);
    vec3 c = CxIceCells((surf + warp) / CX_ICE_PLATE_M);
    float dm = c.x * CX_ICE_PLATE_M;
    float hair = (1.0 - smoothstep(0.003, 0.003 + 1.5 * px, dm)) * keep;
    float dd = CxIceCells((deep + warp) / CX_ICE_PLATE_M).x * CX_ICE_PLATE_M;
    float sheet = max(1.0 - smoothstep(0.008, 0.03 + 2.0 * px, dd), 0.5 * (1.0 - smoothstep(0.01, 0.04 + 2.0 * px, dm))) * keep;
    // the crazing between plates, only near enough to resolve
    float fineFade = 1.0 - smoothstep(0.006, 0.02, px);
    if (fineFade > 0.0)
    {
        float fk = smoothstep(0.95 - amount, 1.15 - amount, CxIceNoise(surf * 0.17 + 0.2) + 0.2);
        float fd = CxIceCells((deep + warp * 0.5) / CX_ICE_FINE_M + 13.7).x * CX_ICE_FINE_M;
        sheet = max(sheet, (1.0 - smoothstep(0.003, 0.012 + 1.5 * px, fd)) * fk * fineFade * 0.6);
    }
    // a lip either side of the crack faces away from it, so the edge catches the sun
    vec2 tilt = -c.yz * (1.0 - smoothstep(0.0, 0.03 + px, dm)) * 0.3 * keep;
    return vec4(hair, sheet, tilt);
}

/// Small bubbles trapped at three depths under <surf>, read along <par> (metres sideways per metre down): 0..1.
float CxIceBubbles(vec2 surf, vec2 par, float px)
{
    const float cell = 0.06;
    float b = 0.0;
    for (int k = 0; k < 3; k++)
    {
        vec2 q = surf + par * (0.03 + 0.06 * float(k));
        vec2 g = floor(q / cell), h = CxIceHash2(g + float(k) * 41.0);
        // bubbles gather in streams, as gas rising from the bed is caught
        if (h.x > 0.3 * CxIceNoise(q * 0.21 + float(k) * 0.3)) continue;
        vec2 at = (g + 0.25 + 0.5 * CxIceHash2(g + 7.0 + float(k))) * cell;
        float r = 0.004 + 0.008 * h.y, d = length(q - at);
        float disc = 1.0 - smoothstep(r - px, r + px, d);
        b += disc * (0.35 + 0.65 * smoothstep(0.3 * r, r, d)) * (1.0 - 0.25 * float(k)) * (1.0 - smoothstep(0.7 * r, 2.0 * r, px));
    }
    return min(b, 1.0);
}

/// The snow dusting the ice at <p>: amount 0..1, shore 1 at the bank to 0 out on the ice. Patchy, its patches drawn
/// out along the area's wind.
float CxIceSnow(vec2 p, float amount, float shore)
{
    if (amount <= 0.0) return 0.0;
    float wl = length(uAreaWind.xy);
    vec2 dir = wl > 0.01 ? uAreaWind.xy / wl : vec2(0.707, 0.707);
    vec2 q = vec2(dot(p, dir) * mix(1.0, 0.3, min(wl, 1.0)), dot(p, vec2(-dir.y, dir.x)));
    float n = CxIceNoise(q * 0.09) * 0.65 + CxIceNoise(q * 0.5 + 0.3) * 0.35 + shore * 0.35 - 0.15;
    float t = 1.0 - amount;
    return smoothstep(t - 0.12, t + 0.12, n) * sqrt(amount);
}

/// How deep a footprint is pressed at <p> (0..1): the footprint field where this stage carries it, else none.
float CxIcePrint(vec2 p)
{
#ifdef CX_WX_TRACK
    return CxTrack(p).x;
#else
    return 0.0;
#endif
}

/// Solid ice's own colour before light: the body, its fracture sheets and its bubbles. thick 0..1 deepens the blue.
vec3 CxIceBody(vec2 p, vec4 cr, float bubbles, float thick)
{
    vec3 body = mix(CX_ICE_CLOUD, CX_ICE_CLEAR, thick * (0.4 + 0.3 * CxIceNoise(p * 0.05)));
    body = mix(body, CX_ICE_FRACTURE, max(cr.y * 0.75, bubbles * 0.6));
    // the hairline at the surface is a dark seam
    return body * (1.0 - 0.35 * cr.x);
}
