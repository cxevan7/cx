#version 460 core
// wake: one substep of the damped wave equation over the window, (h, h_prev, foam) per cell. Sim.Step is the CPU twin
// of the wave, Sim.FoamStep of the foam.
layout(local_size_x = 16, local_size_y = 16) in;

layout(rgba32f, binding = 0) uniform readonly image2D uWakeFrom;
layout(rgba32f, binding = 1) uniform writeonly image2D uWakeTo;
layout(r32f, binding = 2) uniform readonly image2D uWakeWater;

uniform vec4 uWakeWin;    // x, y: the window's scroll since the last step (cells); z: cells a side; w: metres a cell
uniform vec4 uWakeOrigin; // xy: the window's lower-left corner (world); zw: the water mask's
uniform vec4 uWakeStep;   // x: (c dt / dx)^2; y: velocity keep; z: seconds from the sources' sample; w: 1 = clear
uniform vec4 uWakeMask;   // x: mask texels a metre; y, z: its size; w: sources
uniform vec4 uWakeEdge;   // x: the absorbing rim, cells; y: the sponge's keep at the rim; z: 0 = frozen flat; w: height clamp
uniform vec4 uWakeFoam;  // x: foam keep per substep; y: foam per churn (a source's forcing x substep); z: build per substep; w: spread
uniform vec4 uWakeSrc[64];

const float FOAM_CREST_LO = 0.05, FOAM_CREST_HI = 0.11; // Sim.FoamCrestLo/Hi

vec4 WakeOld(ivec2 q, int n)
{
    return all(greaterThanEqual(q, ivec2(0))) && all(lessThan(q, ivec2(n))) ? imageLoad(uWakeFrom, q) : vec4(0.0);
}

bool WakeWater(vec2 world)
{
    ivec2 t = ivec2(floor((world - uWakeOrigin.zw) * uWakeMask.x));
    if (any(lessThan(t, ivec2(0))) || any(greaterThanEqual(t, ivec2(uWakeMask.yz)))) return false;
    return imageLoad(uWakeWater, t).r > 0.5;
}

void main()
{
    ivec2 p = ivec2(gl_GlobalInvocationID.xy);
    if (uWakeStep.w > 0.5) { imageStore(uWakeTo, p, vec4(0.0)); return; }
    int n = int(uWakeWin.z);
    if (p.x >= n || p.y >= n) return;
    vec2 world = uWakeOrigin.xy + (vec2(p) + 0.5) * uWakeWin.w;
    if (!WakeWater(world)) { imageStore(uWakeTo, p, vec4(0.0)); return; }
    ivec2 o = p + ivec2(uWakeWin.xy);
    vec4 c = WakeOld(o, n);
    vec4 e = WakeOld(o + ivec2(1, 0), n), w = WakeOld(o + ivec2(-1, 0), n);
    vec4 nn = WakeOld(o + ivec2(0, 1), n), s = WakeOld(o + ivec2(0, -1), n);
    float lap = (4.0 * (e.x + w.x + nn.x + s.x)
               + (WakeOld(o + ivec2(1, 1), n).x + WakeOld(o + ivec2(-1, 1), n).x
                + WakeOld(o + ivec2(1, -1), n).x + WakeOld(o + ivec2(-1, -1), n).x)
               - 20.0 * c.x) / 6.0;
    int edge = min(min(p.x, p.y), min(n - 1 - p.x, n - 1 - p.y));
    float sponge = max(uWakeEdge.x, 1.0);
    float keep = uWakeStep.y * mix(uWakeEdge.y, 1.0, clamp(float(edge) / sponge, 0.0, 1.0));
    float h = c.x + (c.x - c.y) * keep + uWakeStep.x * lap, push = 0.0, churn = 0.0;
    int count = int(uWakeMask.w);
    for (int i = 0; i < count; i++)
    {
        vec4 a = uWakeSrc[2 * i], b = uWakeSrc[2 * i + 1];
        vec2 d = world - (a.xy + b.xy * uWakeStep.z);
        float d2 = dot(d, d), r2 = a.z * a.z;
        if (d2 <= 9.0 * r2) { float f = a.w * exp(-d2 / r2); push += f; churn += abs(f); }
    }
    // a source moves the surface this step; h_prev moves with it so it never builds into velocity
    h = clamp((h + push) * uWakeEdge.z, -uWakeEdge.w, uWakeEdge.w);
    float prev = clamp((c.x + push) * uWakeEdge.z, -uWakeEdge.w, uWakeEdge.w);
    // foam: what the cell kept, spread a little from its neighbours, plus what churn and breaking crests make
    float kept = mix(c.z, 0.25 * (e.z + w.z + nn.z + s.z), uWakeFoam.w) * uWakeFoam.x;
    float gen = clamp(max(churn * uWakeFoam.y, smoothstep(FOAM_CREST_LO, FOAM_CREST_HI, h)), 0.0, 1.0);
    float foam = clamp(kept + gen * uWakeFoam.z, 0.0, 1.0);
    imageStore(uWakeTo, p, vec4(h, prev, foam, 0.0));
}
