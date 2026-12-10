#version 460 core
// The moving water surface's grid (cx_water_grid.glsl): no vertex input, six vertices a cell, lifted off the area's
// surface map by the "wavez" slot. Its record is the water batch's own, so the fragment stage reads the same material.
invariant gl_Position;
uniform mat4 uVP;
uniform int uDrawBase;
// the clock and wind every fragment stage has from cx_featdecl, for the wavez slot's wind swell
uniform int uTimeOfDay;
uniform vec3 uAreaWind;
float CxClock() { return float(uTimeOfDay % 3600000); }
out vec2 vUV;
out vec3 vWorld;
out vec3 vNrm;
out float vDepth;
flat out int vDraw;
#include "cx_drawbuf.glsl"
// this is the grid's own stage: it draws its push key
#define CX_WATER_GRID 1
#include "cx_water_grid.glsl"
// cx.shader slot "wavez": the height a plugin's waves add at world xy; the default is a flat surface
#include "cx_plug_wavez.glsl"

const ivec2 CX_GRID_CORNER[6] = ivec2[6](ivec2(0, 0), ivec2(1, 0), ivec2(0, 1), ivec2(0, 1), ivec2(1, 0), ivec2(1, 1));

// how far a corner's own height may sit from its cell's before it is another pool's (a fall's pool over the sea)
const float CX_GRID_STEP = 0.5;
// metres of shore distance over which a trough fades out, so the water never sinks off the bank
const float CX_GRID_BANK = 1.5;
// metres in from the window's rim over which the waves settle to the flat stock water past it, so there is no step
const float CX_GRID_RIM = 8.0;

void main()
{
    int n = max(int(uWaveGrid.w), 1), q = gl_VertexIndex / 6;
    vec2 xy0 = uWaveGrid.xy + vec2(q % n, q / n) * uWaveGrid.z;
    vec2 xy = xy0 + vec2(CX_GRID_CORNER[gl_VertexIndex % 6]) * uWaveGrid.z;
    // the window snaps to whole cells on the map's texels, so the cell's middle says whether the grid draws any of it
    vec4 mid = CxWaterSurf(xy0 + 0.5 * uWaveGrid.z);
    vDraw = CxSlot(uDrawBase);
    vNrm = vec3(0.0, 0.0, 1.0);
    vUV = xy;
    if (abs(mid.g - CxGridKey()) >= 0.5)
    {
        // off this water: every vertex of the cell outside the clip volume, so nothing stretches to the bed
        vWorld = vec3(xy, mid.r);
        gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
        vDepth = 1.0;
        return;
    }
    // a corner past the water's edge takes its cell's height, not the bed's or a lower pool's
    vec4 own = CxWaterSurf(xy);
    bool same = abs(own.g - CxGridKey()) < 0.5 && abs(own.r - mid.r) < CX_GRID_STEP;
    vec2 span = vec2(uWaveGrid.z * uWaveGrid.w);
    vec2 rim = min(xy - uWaveGrid.xy, uWaveGrid.xy + span - xy);
    float wave = CxPlugWaveZ(xy) * smoothstep(0.0, CX_GRID_RIM, min(rim.x, rim.y));
    if (wave < 0.0) wave *= smoothstep(0.0, CX_GRID_BANK, same ? own.b : mid.b);
    vWorld = vec3(xy, (same ? own.r : mid.r) + wave);
    gl_Position = uVP * vec4(vWorld, 1.0);
    vDepth = gl_Position.w;
}
