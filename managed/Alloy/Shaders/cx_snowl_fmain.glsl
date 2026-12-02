// The snow layer's fragment main: fresh snow scatters light deep (a wrapped diffuse), glints where a crystal faces
// the sun, takes the sky's blue in the shade, and greys where a print packed it.
/// Glints per square metre of fresh snow, as a share of the hash cells that may flash.
const float CX_SNOWL_GLINT = 0.012;
/// Hash cells per metre the glints are seeded on: a crystal is a few millimetres across.
const float CX_SNOWL_GLINT_CELLS = 220.0;
/// How much light packed snow loses: a trodden print is a grey hollow, not a white one.
const float CX_SNOWL_PACKED_DARK = 0.22;

float CxSnowHash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }

void main()
{
    float kh = 1.0;
    if (uViz == 0)
    {
        kh = CxKeyhole(1.0, vWorld, vDepth);
        if (kh < 0.0) discard;
    }
    vec3 N = normalize(vNrm);
    vec3 V = normalize(uEyePos - vWorld);
    float lod = CxWxNoiseLod(vDepth * 0.0015);
    vec4 nz = CxWxNoise(vWorld.xy, lod);
    // the snow's own albedo knob, broken a little by the ground variation noise, and greyed where pressed
    float vary = 1.0 - uSnowLight.w * (nz.z - 0.5) * 0.25;
    vec3 albedo = vec3(0.93, 0.95, 1.0) * clamp(uWeatherLook.y, 0.0, 1.0) * vary * (1.0 - CX_SNOWL_PACKED_DARK * vPacked);
    float ndlRaw = dot(N, uAreaDir);
    float ndl = max(ndlRaw, 0.0);
    bool near = vDepth <= uShade;
    float sh = near ? CxSunShadow(vWorld, N, 1.0, ndl) : 1.0;
    if (uViz == 3) { frag = vec4(vec3(sh), 1.0); CxReflNone(); return; }
    vec3 points = (uLit != 0 && near) ? CxClusteredDiffuse(vWorld, N, vDepth) : vec3(0.0);
    float skyView = CxSkyView(vWorld, N);
    // the ground's own snow cover lights exactly so (cx_wx_litprobe): the terminator wraps past the sun-facing edge,
    // the way light travelling inside snow does, and the sky fills the shade -- what makes a snow shadow blue rather
    // than black -- capped at the sun it stands in for, so a pale sky under a low sun never lights the shadow past the snow beside it
    vec3 sun = uAreaDiffuse * sh * (ndl + max(ndlRaw + uSnowLight.x, 0.0) * uSnowLight.x);
    const vec3 luma = vec3(0.2126, 0.7152, 0.0722);
    vec3 fill = uFogSkyColor * (uSnowLight.y * skyView);
    fill *= min(1.0, dot(uAreaDiffuse, luma) * ndl / max(dot(fill, luma), 1e-4));
    vec3 ambient = uAreaAmbient * skyView + fill * (1.0 - sh);
    if (uViz == 9) { frag = vec4(ambient + sun + points, 1.0); CxReflNone(); return; }
    vec3 lit = albedo * CxLitFloor(ambient + sun + points);
    // glints: a sparse hash of crystals that flash where the half vector lines up, never in the shade or in a print
    vec2 cellId = floor(vWorld.xy * CX_SNOWL_GLINT_CELLS);
    float seed = CxSnowHash(cellId);
    if (seed > 1.0 - CX_SNOWL_GLINT && uSnowLook.x > 0.0)
    {
        vec3 H = normalize(uAreaDir + V);
        vec3 facet = normalize(N + (vec3(CxSnowHash(cellId + 1.7), CxSnowHash(cellId + 3.1), 0.0) - 0.5) * 0.6);
        float g = pow(clamp(dot(facet, H), 0.0, 1.0), 200.0);
        lit += uAreaDiffuse * sh * g * uSnowLook.x * 6.0 * (1.0 - vPacked);
    }
    // the probe at a rough snow's weight: a soft sheen at grazing angles, no mirror
    if (uProbeMips > 0.0)
    {
        float rough = mix(0.75, 0.55, vPacked);
        vec3 R = reflect(-V, N);
        vec2 ab = CxEnvBrdf(max(dot(N, V), 1e-3), sqrt(rough));
        float w = min((CX_DIELECTRIC_F0 * ab.x + ab.y) * uProbeGain, 1.0);
        vec3 env = CxProbeFetch(uProbe, vWorld, R, sqrt(rough) * (uProbeMips - 1.0));
        lit += env * w * CxReflShade(ambient + uAreaDiffuse * clamp(ndlRaw, 0.0, 1.0) * sh, uAreaAmbient + uAreaDiffuse);
    }
    if (uViz != 0)
    {
        kh = CxKeyhole(1.0, vWorld, vDepth);
        if (kh < 0.0) discard;
    }
    CxReflNone();
    vec3 col = CxFog(lit * kh, vWorld, vDepth);
    frag = vec4(CxDisplayOverlays(col), 1.0);
}
