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
const float CX_SNOWL_DETAIL = 0.8;
const float CX_SNOWL_DETAIL_FADE_M = 30.0;
/// The blue of light scattered deep in snow: what fills prints, troughs and the shade.
const vec3 CX_SNOWL_DEEP_BLUE = vec3(0.70, 0.82, 1.0);
/// How much light packed snow loses: a trodden print is a grey hollow, not a white one.
const float CX_SNOWL_PACKED_DARK = 0.22;

/// Lump fields as (per metre, share of cells holding one, slope strength): fine grains and soft drifted bumps on
/// all snow, and coarse and middling clumps where a print's wall and bank were kicked up.
const vec3 CX_SNOWL_GRAIN = vec3(90.0, 1.0, 0.6);
const vec3 CX_SNOWL_BUMP = vec3(9.0, 0.45, 0.4);
const vec3 CX_SNOWL_CLUMP = vec3(20.0, 0.8, 0.75);
const vec3 CX_SNOWL_CRUMB = vec3(48.0, 0.85, 0.5);

float CxSnowHash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
vec4 CxSnowHash4(vec2 p)
{
    return fract(sin(vec4(dot(p, vec2(127.1, 311.7)), dot(p, vec2(269.5, 183.3)), dot(p, vec2(419.2, 371.9)), dot(p, vec2(91.7, 47.3)))) * 43758.5453);
}

/// Lumps of snow on a grid of <c>cells</c> a metre, <c>keep</c> of the cells holding one: each its own size, squashed
/// and turned at random, overlapping where they meet (the highest wins). x = how high on its lump p sits (0 in the
/// gaps, 1 on the biggest's crown), yz = the slope there, w = the lump's own random brightness.
vec4 CxSnowLumps(vec2 p, float cells, float keep)
{
    vec2 q = p * cells, i = floor(q), f = q - i;
    vec4 best = vec4(0.0, 0.0, 0.0, 0.5);
    for (int y = -1; y <= 1; y++)
    for (int x = -1; x <= 1; x++)
    {
        vec2 o = vec2(x, y), at = i + o;
        vec4 a = CxSnowHash4(at), b = CxSnowHash4(at + 17.3);
        if (b.y > keep) continue;
        vec2 v = f - (o + 0.1 + 0.8 * a.xy);
        float r = mix(0.45, 0.95, a.z * a.z);   // mostly small, a few big ones
        float cs = cos(a.w * 6.2832), sn = sin(a.w * 6.2832), sq = mix(0.55, 1.0, b.x);
        vec2 u = vec2(cs * v.x + sn * v.y, -sn * v.x + cs * v.y);
        u.y /= sq;
        float d = dot(u, u) / (r * r);
        float h = r * (1.0 - d);
        if (d >= 1.0 || h <= best.x * 0.95) continue;
        // its height is 0.3/cells * h metres; the slope per metre then doesn't depend on the grid
        vec2 m = vec2(u.x, u.y / sq);
        best = vec4(h, -0.6 * vec2(cs * m.x - sn * m.y, sn * m.x + cs * m.y) / r, b.z);
    }
    best.x /= 0.95;
    return best;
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
    float lumpShade = 1.0;
    float fresh = 1.0 - packed * 0.7;
    // per field: (cells, keep, slope strength, how blue its gaps go); grains and bumps on fresh snow, clumps where kicked
    vec4 fields[4] = vec4[4](vec4(CX_SNOWL_GRAIN, 0.25), vec4(CX_SNOWL_BUMP, 0.1), vec4(CX_SNOWL_CLUMP, 0.45), vec4(CX_SNOWL_CRUMB, 0.3));
    for (int k = 0; k < 4; k++)
    {
        float w = CxSnowLumpFade(pxPerM, fields[k].x) * (k < 2 ? fresh : kicked);
        if (w <= 0.0) continue;
        vec4 l = CxSnowLumps(vWorld.xy, fields[k].x, fields[k].y);
        N = normalize(N - vec3(l.yz * fields[k].z * w, 0.0));
        cavity += (1.0 - l.x) * fields[k].w * w;
        lumpShade += (l.w - 0.5) * 0.08 * w;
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
