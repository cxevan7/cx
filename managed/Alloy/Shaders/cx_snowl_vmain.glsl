// The snow layer's vertex main, composed after the weather and snow libraries.
const ivec2 cxSnowCorner[6] = ivec2[6](ivec2(0, 0), ivec2(1, 0), ivec2(1, 1), ivec2(0, 0), ivec2(1, 1), ivec2(0, 1));

/// The surface at <c>p</c> as the next coarser ring draws it (carved when <c>carve</c>): a border vertex takes this,
/// so the two rings meet edge to edge with no crack.
float CxSnowCoarse(vec2 p, vec2 along, float open, bool carve)
{
    float step = uSnowRing.y;
    float t = dot(p, along) / step;
    float t0 = floor(t);
    vec2 base = p - along * (t - t0) * step;
    float a = CxSnowSurface(base, open, carve).x, b = CxSnowSurface(base + along * step, open, carve).x;
    return mix(a, b, t - t0);
}

void main()
{
    int quad = gl_VertexIndex / 6;
    int n = int(uSnowGrid.w + 0.5);
    ivec2 q = ivec2(quad % n, quad / n);
    ivec2 c = q + cxSnowCorner[gl_VertexIndex % 6];
    float cell = uSnowGrid.z;
    vec2 q0 = uSnowGrid.xy + vec2(q) * cell, q1 = q0 + cell;
    vec2 p = uSnowGrid.xy + vec2(c) * cell;
    // a ring leaves the next finer one's window to it
    if (uSnowHole.z > uSnowHole.x && all(greaterThanEqual(q0, uSnowHole.xy - 1e-3)) && all(lessThanEqual(q1, uSnowHole.zw + 1e-3)))
    {
        gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
        vWorld = vec3(0.0); vNrm = vec3(0.0, 0.0, 1.0); vDepth = 1.0; vPacked = 0.0; vSnow = 0.0;
        return;
    }
    bool inner = uSnowRing.x > 0.5;
    vec2 g = CxSnowGroundAt(p);
    // the share of the sky over this point: under a roof or an awning nothing settles
    float open = g.y > 0.0 ? CxWetOpenFast(vec3(p, g.x), vec3(0.0, 0.0, 1.0), 1.0) : 0.0;
    vec4 s = CxSnowSurface(p, open, inner);
    float z = s.x;
    if (inner && s.y >= uSnowDepthP.w)
    {
        bool nextCarves = uSnowRing.z > 0.5;
        if (c.x == 0 || c.x == n) z = CxSnowCoarse(p, vec2(0.0, 1.0), open, nextCarves);
        else if (c.y == 0 || c.y == n) z = CxSnowCoarse(p, vec2(1.0, 0.0), open, nextCarves);
    }
    // the slope of the surface, from its own height a cell either side
    float e = max(cell, 0.05);
    float hx = CxSnowSurface(p + vec2(e, 0.0), open, inner).x - CxSnowSurface(p - vec2(e, 0.0), open, inner).x;
    float hy = CxSnowSurface(p + vec2(0.0, e), open, inner).x - CxSnowSurface(p - vec2(0.0, e), open, inner).x;
    vNrm = normalize(vec3(-hx, -hy, 2.0 * e));
    vWorld = vec3(p, z);
    gl_Position = uVP * vec4(vWorld, 1.0);
    vDepth = gl_Position.w;
    vPacked = s.z;
    vSnow = s.y;
}
