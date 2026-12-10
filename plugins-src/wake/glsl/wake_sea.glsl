// wake: the wind's sea, analytic and area-wide -- four Stokes swell waves within 30 degrees of the wind and four shorter
// chop waves spread to 41 degrees, its
// whitecaps, and a shore break whose crests run up the distance-to-shore field. Deterministic in (xy, clock), so the
// grid's vertices (wake_z) and every water fragment (wake_slot) see one surface, with no window edge.
// CX_PLUG_WAKESEA: x wind-wave strength 0..2, y whitecap amount 0..1, z shore-break strength 0..2, w 1 = on.
// uAreaWind is WindManager's base wind as setglobalwind writes it: a world vector, direction x magnitude, z 0 from
// CNWArea::SetWind (weak 1, strong 2; unbounded from the console); waves run along +xy (the way fog drifts).
// Needs CxClock, uAreaWind (cx_featdecl) and CxWaterSurf, uWaveMap (cx_water_grid) from the host stage, which declares
// their uniforms once; no uNoise, so the vertex stage can run it.
#ifndef CX_WAKE_SEA
#define CX_WAKE_SEA 1
#include "cx_plug_params.glsl"

const float CX_SEA_G = 9.81;
// the four sea waves: wavelength (m), steepness k*a at strong wind, phase (rad)
const vec4 CX_SEA_LEN = vec4(11.0, 6.4, 3.7, 2.2);
// cos and sin of each heading off the wind: 0, 24, -19, 30 degrees
const vec4 CX_SEA_COS = vec4(1.0, 0.9131, 0.9460, 0.8678);
const vec4 CX_SEA_SIN = vec4(0.0, 0.4078, -0.3240, 0.4969);
const vec4 CX_SEA_KA = vec4(0.085, 0.080, 0.075, 0.060);
const vec4 CX_SEA_PHASE = vec4(0.0, 1.7, 4.1, 2.6);
// long waves need a stronger wind: amplitude goes as windK^this
const vec4 CX_SEA_RISE = vec4(1.3, 1.1, 1.0, 1.0);
// the chop riding on them: four shorter waves spread wider off the wind (36, -41, 15, -28 degrees), the short ones
// rising soonest in a breeze
const vec4 CX_CHOP_LEN = vec4(1.6, 1.15, 0.85, 0.6);
const vec4 CX_CHOP_COS = vec4(0.8090, 0.7547, 0.9659, 0.8829);
const vec4 CX_CHOP_SIN = vec4(0.5878, -0.6561, 0.2588, -0.4695);
const vec4 CX_CHOP_KA = vec4(0.07, 0.065, 0.06, 0.05);
const vec4 CX_CHOP_PHASE = vec4(0.9, 3.3, 5.2, 1.1);
const vec4 CX_CHOP_RISE = vec4(0.9, 0.8, 0.7, 0.6);
// open water is never glassy: a still or light-wind area keeps this much of a strong wind's sea as swell
const float CX_SEA_CALM = 0.45;
// metres to shore where the sea starts to build and where it is full
const float CX_SEA_OPEN_LO = 2.0, CX_SEA_OPEN_HI = 15.0;
// the shore break: its reach (m), where it has broken (m), crest spacing (m), period (s), height (m) at strong wind
const float CX_SHORE_REACH = 6.0, CX_SHORE_BROKEN = 1.5, CX_SHORE_LEN = 3.5, CX_SHORE_PERIOD = 2.2, CX_SHORE_AMP = 0.12;

/// Wind strength CX_SEA_CALM..1.25 (1 = strong) and the direction it blows; a still area gets the calm swell and a
/// stand-in direction.
float CxSeaWind(out vec2 dir)
{
    float mag = length(uAreaWind.xy);
    dir = mag > 1e-4 ? uAreaWind.xy / mag : vec2(0.7071, 0.7071);
    return CX_PLUG_WAKESEA.w > 0.5 ? clamp(max(mag * 0.5, CX_SEA_CALM), 0.0, 1.25) : 0.0;
}

/// Each sea wave's amplitude (m) on fully open water.
vec4 CxSeaAmps(float windK)
{
    vec4 k = 6.2831853 / CX_SEA_LEN;
    return CX_SEA_KA / k * pow(vec4(windK), CX_SEA_RISE) * clamp(CX_PLUG_WAKESEA.x, 0.0, 2.0);
}

/// The surface map bilinear at xy (CxWaterSurf is nearest) and the gradient of its shore distance b; 4 fetches.
vec4 CxSeaMap(vec2 xy, out vec2 grad)
{
    grad = vec2(0.0);
    if (uWaveMap.w <= 0.0 || uWaveMap.z <= 0.0) return vec4(0.0);
    vec2 p = (xy - uWaveMap.xy) * uWaveMap.z - 0.5;
    vec2 i = floor(p), f = p - i;
    vec2 c = uWaveMap.xy + (i + 0.5) / uWaveMap.z;
    float d = 1.0 / uWaveMap.z;
    vec4 s00 = CxWaterSurf(c), s10 = CxWaterSurf(c + vec2(d, 0.0));
    vec4 s01 = CxWaterSurf(c + vec2(0.0, d)), s11 = CxWaterSurf(c + vec2(d));
    grad = vec2(mix(s10.b - s00.b, s11.b - s01.b, f.y), mix(s01.b - s00.b, s11.b - s10.b, f.x)) * uWaveMap.z;
    return mix(mix(s00, s10, f.x), mix(s01, s11, f.x), f.y);
}

/// One set of four second-order Stokes waves (sharp crests, flat troughs) at xy: height (m), adding dh/dxy to slope.
float CxSeaSet(vec2 xy, vec2 wd, float t, vec4 a, vec4 len, vec4 cs4, vec4 sn4, vec4 phase, inout vec2 slope)
{
    vec4 k = 6.2831853 / len;
    vec4 w = sqrt(CX_SEA_G * k);
    float h = 0.0;
    for (int i = 0; i < 4; i++)
    {
        float cs = cs4[i], sn = sn4[i];
        vec2 D = vec2(wd.x * cs - wd.y * sn, wd.x * sn + wd.y * cs);
        float th = k[i] * dot(D, xy) - w[i] * t + phase[i];
        float c = cos(th), s = sin(th), ka = k[i] * a[i];
        h += a[i] * (c + 0.5 * ka * (2.0 * c * c - 1.0));
        slope -= (a[i] * k[i] * s * (1.0 + 2.0 * ka * c)) * D;
    }
    return h;
}

/// The sea at xy given its shore distance b: height (m) and dh/dxy. The chop builds closer in than the long waves.
float CxSeaAt(vec2 xy, float b, out vec2 slope)
{
    slope = vec2(0.0);
    vec2 wd;
    float windK = CxSeaWind(wd);
    float open = smoothstep(CX_SEA_OPEN_LO, CX_SEA_OPEN_HI, b);
    if (windK <= 0.0 || b <= 0.5) return 0.0;
    float t = CxClock() * 0.001, gain = clamp(CX_PLUG_WAKESEA.x, 0.0, 2.0);
    vec4 chop = CX_CHOP_KA * CX_CHOP_LEN / 6.2831853 * pow(vec4(windK), CX_CHOP_RISE) * gain * smoothstep(0.5, 4.0, b);
    float h = CxSeaSet(xy, wd, t, chop, CX_CHOP_LEN, CX_CHOP_COS, CX_CHOP_SIN, CX_CHOP_PHASE, slope);
    if (open > 0.0)
        h += CxSeaSet(xy, wd, t, CxSeaAmps(windK) * open, CX_SEA_LEN, CX_SEA_COS, CX_SEA_SIN, CX_SEA_PHASE, slope);
    return h;
}

/// The wind's sea at xy: height (m) and dh/dxy; zero when off or within 2 m of shore.
float CxSeaHeight(vec2 xy, out vec2 slope)
{
    vec2 g;
    return CxSeaAt(xy, CxSeaMap(xy, g).b, slope);
}

/// Whitecap foam 0..1 on the sea's steep crests: only where the waves near their full open-water height, so never on
/// sheltered water, and in groups that drift with the wind.
float CxSeaCaps(vec2 xy, vec2 slope, float h)
{
    vec2 wd;
    float windK = CxSeaWind(wd);
    float gate = smoothstep(0.4, 0.9, windK) * clamp(CX_PLUG_WAKESEA.y, 0.0, 1.0);
    if (gate <= 0.0 || h <= 0.0) return 0.0;
    vec4 a = CxSeaAmps(windK);
    float sum = a.x + a.y + a.z + a.w;
    // white on the crest, thinning down the back of the wave rather than cut off past it
    float crest = smoothstep(0.15, 0.55, h / max(sum, 1e-4)) * mix(0.5, 1.0, smoothstep(0.04, 0.12, length(slope)));
    float group = smoothstep(0.25, 0.9, 0.5 + 0.5 * sin(dot(xy, vec2(-wd.y, wd.x) * 0.21 + wd * 0.09) - 0.35 * CxClock() * 0.001));
    return crest * group * gate;
}

/// The shore break's profile along s (0 at a crest, rising seaward to the next one): a long back and a front face that
/// narrows to `front`; f in 0..1 and df/ds, ramp = how far up the front face s is.
float CxShoreProfile(float s, float front, float back, out float df, out float ramp)
{
    float r = 1.0 - s;
    float bk = pow(r, back);
    float x = clamp((s - 1.0 + front) / front, 0.0, 1.0);
    ramp = x * x * (3.0 - 2.0 * x);
    df = -back * pow(max(r, 1e-4), back - 1.0) * (1.0 - ramp) + 6.0 * x * (1.0 - x) / front * (1.0 - bk);
    return bk + (1.0 - bk) * ramp;
}

/// The shore break given the map sample m and its b gradient g: height (m), dh/dxy, foam 0..1.
float CxShoreAt(vec2 xy, vec4 m, vec2 g, out vec2 slope, out float foam)
{
    slope = vec2(0.0);
    foam = 0.0;
    float b = m.b;
    float str = CX_PLUG_WAKESEA.w > 0.5 ? clamp(CX_PLUG_WAKESEA.z, 0.0, 2.0) : 0.0;
    if (str <= 0.0 || b <= 0.0 || b >= CX_SHORE_REACH) return 0.0;
    vec2 wd;
    float windK = CxSeaWind(wd);
    // calm water still laps; sand makes the surf, a rocky or reedy shore only a little
    float sand = mix(0.3, 1.0, clamp(m.a, 0.0, 1.0));
    float size = str * (0.2 + 0.8 * windK) * sand;
    float near = smoothstep(CX_SHORE_REACH, CX_SHORE_BROKEN, b);
    float amp = CX_SHORE_AMP * size * near * smoothstep(0.0, CX_SHORE_BROKEN, b);
    float front = mix(0.5, 0.14, near), back = mix(1.2, 2.5, near);
    float tp = CxClock() * 0.001 / CX_SHORE_PERIOD;
    // crests on lines of equal b run shoreward; where b's gradient is no distance field, along the wind instead
    float gl = length(g);
    float conf = smoothstep(0.3, 0.7, gl);
    float f = 0.0, bore = 0.0;
    if (conf > 0.0)
    {
        float s = fract(b / CX_SHORE_LEN + tp), df, ramp;
        f = conf * CxShoreProfile(s, front, back, df, ramp);
        slope = (conf * df / max(gl, 1e-4)) * g;
        bore = conf * max(ramp, exp2(-2.5 * s));
    }
    if (conf < 1.0)
    {
        float s = fract(-dot(xy, wd) / CX_SHORE_LEN + tp), df, ramp;
        f += (1.0 - conf) * CxShoreProfile(s, front, back, df, ramp);
        slope -= ((1.0 - conf) * df) * wd;
        bore += (1.0 - conf) * max(ramp, exp2(-2.5 * s));
    }
    slope *= amp / CX_SHORE_LEN;
    // broken water: the front face and the bore trailing well behind it, then the swash at the edge
    bore *= smoothstep(4.5, 1.2, b);
    float swash = (1.0 - smoothstep(0.0, CX_SHORE_BROKEN, b)) * (0.45 + 0.55 * f);
    // surf breaks on a beach even in a light wind
    foam = clamp((bore * 0.8 + swash) * sand * min(str, 1.0) * (0.55 + 0.45 * windK), 0.0, 1.0);
    // less the profile's mean, so the break leaves the water level where it found it
    return amp * (f - mix(0.68, 0.36, near));
}

/// The shore break at xy: height (m), dh/dxy, foam 0..1; inside 6 m of shore, strongest on sand.
float CxShoreBreak(vec2 xy, out vec2 slope, out float foam)
{
    vec2 g;
    vec4 m = CxSeaMap(xy, g);
    return CxShoreAt(xy, m, g, slope, foam);
}

/// Sea plus shore break at xy: height (m), dh/dxy, foam 0..1 (whitecaps and surf); one map read.
float CxSeaTotal(vec2 xy, out vec2 slope, out float foam)
{
    vec2 g, ss, sh;
    vec4 m = CxSeaMap(xy, g);
    float h = CxSeaAt(xy, m.b, ss);
    float hs = CxShoreAt(xy, m, g, sh, foam);
    float caps = CxSeaCaps(xy, ss, h);
    slope = ss + sh;
    foam = 1.0 - (1.0 - foam) * (1.0 - caps);
    return h + hs;
}
#endif
