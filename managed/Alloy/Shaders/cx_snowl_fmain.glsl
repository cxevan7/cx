// The snow layer's fragment main: fresh snow scatters light deep (a wrapped diffuse), glints where a crystal faces
// the sun, takes the sky's blue in the shade, and greys where a print packed it.
/// Share of the hash cells that hold a crystal able to flash.
const float CX_SNOWL_GLINT = 0.03;
/// Hash cells per metre the glints are seeded on: a crystal is a few millimetres across.
const float CX_SNOWL_GLINT_CELLS = 220.0;
/// How tight a crystal's flash is around the mirror angle: lower flashes from more angles.
const float CX_SNOWL_GLINT_POWER = 90.0;
/// The crystal colours: plain white, icy blue and a pale cyan, picked per crystal.
const vec3 CX_SNOWL_GLINT_ICE = vec3(0.62, 0.82, 1.0);
const vec3 CX_SNOWL_GLINT_CYAN = vec3(0.72, 1.0, 0.98);
/// The fine relief's strength (wind ripples and grain), and the distance it fades out over, metres.
const float CX_SNOWL_DETAIL = 0.55;
const float CX_SNOWL_DETAIL_FADE_M = 30.0;
/// The blue of light scattered deep in snow: what fills prints, troughs and the shade.
const vec3 CX_SNOWL_DEEP_BLUE = vec3(0.70, 0.82, 1.0);
/// How much light packed snow loses: a trodden print is a grey hollow, not a white one.
const float CX_SNOWL_PACKED_DARK = 0.22;

/// Snow grains per metre on fresh snow, and the chunkier clumps kicked up on a print's wall and bank.
const float CX_SNOWL_GRAIN_CELLS = 90.0;
const float CX_SNOWL_CLUMP_CELLS = 28.0;

float CxSnowHash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }

/// Round lumps of snow, one per cell of <c>cells</c> a metre, each a dome about a quarter of its cell tall: x = how
/// high on its dome p sits (0 in the gaps), yz = the dome's slope, w = the lump's own random brightness.
vec4 CxSnowLumps(vec2 p, float cells)
{
    vec2 q = p * cells, i = floor(q), f = q - i;
    float d1 = 8.0;
    vec2 v1 = vec2(0.0), id = i;
    for (int y = -1; y <= 1; y++)
    for (int x = -1; x <= 1; x++)
    {
        vec2 o = vec2(x, y), at = i + o;
        vec2 v = f - (o + 0.1 + 0.8 * vec2(CxSnowHash(at), CxSnowHash(at + 11.3)));
        float d = dot(v, v);
        if (d < d1) { d1 = d; v1 = v; id = at; }
    }
    const float R2 = 0.5625;   // the dome's radius (0.75 cells) squared: lumps touch, gaps stay between them
    if (d1 >= R2) return vec4(0.0, 0.0, 0.0, CxSnowHash(id + 5.1));
    // height 0.25/cells * (1 - d1/R2): its slope per metre doesn't depend on the lump's size
    return vec4(1.0 - d1 / R2, -0.5 * v1 / R2, CxSnowHash(id + 5.1));
}

/// How much of a lump field to keep at this pixel: gone before a lump would be under two pixels across.
float CxSnowLumpFade(float pxPerM, float cells) { return 1.0 - smoothstep(0.25, 0.5, cells / max(pxPerM, 1e-3)); }

/// The fine relief at p: wind ripples (the noise's mound channel) over a finer grain.
float CxSnowDetail(vec2 p, float lod) { vec4 n = CxWxNoise(p, lod); return n.w * 0.7 + n.y * 0.3; }

void main()
{
    // pixels per metre, taken before any discard so the quad's derivatives stay whole
    float pxPerM = 1.0 / max(max(fwidth(vWorld.x), fwidth(vWorld.y)), 1e-5);
    float kh = 1.0;
    if (uViz == 0)
    {
        kh = CxKeyhole(1.0, vWorld, vDepth);
        if (kh < 0.0) discard;
    }
    vec3 N = normalize(vNrm);
    // the prints' relief per pixel, smooth across the field's texels: the grid's own normal sawed a print's wall
    float packed = vPacked, kicked = 0.0;
    if (vCarve > 0.5 && vBase > 0.0)
    {
        vec4 c = CxSnowCarve(vWorld.xy);
        packed = c.x;
        // a print's wall and the bank thrown up beside it are broken snow, clumped -- its floor is pressed smooth
        kicked = clamp(c.y * 4.0 + length(c.zw) * 0.04, 0.0, 1.0) * (1.0 - c.x * 0.6);
        vec2 slope = -N.xy / max(N.z, 0.05) + vBase * c.zw;
        N = normalize(vec3(-slope, 1.0));
    }
    vec3 V = normalize(uEyePos - vWorld);
    float lod = CxWxNoiseLod(vDepth * 0.0015);
    vec4 nz = CxWxNoise(vWorld.xy, lod);
    // fine relief, bent into the normal and gone by the distance it would only shimmer; flattened where a print packed it
    float near01 = 1.0 - smoothstep(0.0, CX_SNOWL_DETAIL_FADE_M, vDepth);
    float cavity = 0.0;
    if (near01 > 0.0)
    {
        const float de = 0.06;
        float h0 = CxSnowDetail(vWorld.xy, lod);
        vec2 grad = vec2(CxSnowDetail(vWorld.xy + vec2(de, 0.0), lod) - h0, CxSnowDetail(vWorld.xy + vec2(0.0, de), lod) - h0) / de;
        float k = CX_SNOWL_DETAIL * near01 * (1.0 - packed) * 0.08;
        N = normalize(N - vec3(grad * k, 0.0));
        cavity = clamp(0.55 - h0, 0.0, 1.0) * near01;
    }
    // the snow as many grains rather than one mush: fine grains everywhere, coarse clumps where it was kicked up,
    // the gaps between them bluer and each lump its own shade
    float grainK = CxSnowLumpFade(pxPerM, CX_SNOWL_GRAIN_CELLS) * (1.0 - packed * 0.7);
    float clumpK = CxSnowLumpFade(pxPerM, CX_SNOWL_CLUMP_CELLS) * kicked;
    float lumpShade = 1.0;
    if (grainK > 0.0)
    {
        vec4 gr = CxSnowLumps(vWorld.xy, CX_SNOWL_GRAIN_CELLS);
        N = normalize(N - vec3(gr.yz * 0.6 * grainK, 0.0));
        cavity += (1.0 - gr.x) * 0.25 * grainK;
        lumpShade += (gr.w - 0.5) * 0.06 * grainK;
    }
    if (clumpK > 0.0)
    {
        vec4 cl = CxSnowLumps(vWorld.xy, CX_SNOWL_CLUMP_CELLS);
        N = normalize(N - vec3(cl.yz * 1.2 * clumpK, 0.0));
        cavity += (1.0 - cl.x) * 0.45 * clumpK;
        lumpShade += (cl.w - 0.5) * 0.1 * clumpK;
    }
    // the snow's own albedo knob, broken a little by the ground variation noise, and greyed where pressed
    float vary = 1.0 - uSnowLight.w * (nz.z - 0.5) * 0.25;
    vec3 albedo = vec3(0.93, 0.95, 1.0) * clamp(uWeatherLook.y, 0.0, 1.0) * vary * lumpShade * (1.0 - CX_SNOWL_PACKED_DARK * packed);
    // light that travelled through snow comes out blue: deepest in a packed print, a little in a ripple's trough
    albedo *= mix(vec3(1.0), CX_SNOWL_DEEP_BLUE, clamp(packed * 0.8 + cavity * 0.35, 0.0, 1.0));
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
    // the shade takes the sky's blue: a white ambient there read as grey card
    vec3 ambient = uAreaAmbient * skyView * mix(vec3(1.0), CX_SNOWL_DEEP_BLUE, 0.35 * (1.0 - sh)) + fill * (1.0 - sh);
    if (uViz == 9) { frag = vec4(ambient + sun + points, 1.0); CxReflNone(); return; }
    vec3 lit = albedo * CxLitFloor(ambient + sun + points);
    // glints: a hash of crystals, each its own colour, that flash where the half vector lines up -- full in the sun,
    // a faint twinkle off the sky in the shade, never in a print, and thinned with distance before they would alias
    vec2 cellId = floor(vWorld.xy * CX_SNOWL_GLINT_CELLS);
    float seed = CxSnowHash(cellId);
    if (seed > 1.0 - CX_SNOWL_GLINT && uSnowLook.x > 0.0 && near01 > 0.0)
    {
        vec3 H = normalize(uAreaDir + V);
        vec3 facet = normalize(N + (vec3(CxSnowHash(cellId + 1.7), CxSnowHash(cellId + 3.1), 0.0) - 0.5) * 0.7);
        float g = pow(clamp(dot(facet, H), 0.0, 1.0), CX_SNOWL_GLINT_POWER);
        float hue = CxSnowHash(cellId + 5.3);
        vec3 tint = hue < 0.45 ? vec3(1.0) : hue < 0.8 ? CX_SNOWL_GLINT_ICE : CX_SNOWL_GLINT_CYAN;
        float skyTwinkle = pow(clamp(dot(facet, V), 0.0, 1.0), CX_SNOWL_GLINT_POWER * 2.0) * 0.25;
        lit += (uAreaDiffuse * sh * g * 6.0 + uFogSkyColor * skyView * skyTwinkle) * tint * uSnowLook.x * (1.0 - packed) * near01;
    }
    // the probe at a rough snow's weight: a soft sheen at grazing angles, no mirror
    if (uProbeMips > 0.0)
    {
        float rough = mix(0.75, 0.55, packed);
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
