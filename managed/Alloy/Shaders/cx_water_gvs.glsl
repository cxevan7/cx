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
#include "cx_water_grid.glsl"
// cx.shader slot "wavez": the height a plugin's waves add at world xy; the default is a flat surface
#include "cx_plug_wavez.glsl"

const ivec2 CX_GRID_CORNER[6] = ivec2[6](ivec2(0, 0), ivec2(1, 0), ivec2(0, 1), ivec2(0, 1), ivec2(1, 0), ivec2(1, 1));

void main()
{
    int n = int(uWaveGrid.w), q = gl_VertexIndex / 6;
    ivec2 cell = ivec2(q % max(n, 1), q / max(n, 1)) + CX_GRID_CORNER[gl_VertexIndex % 6];
    vec2 xy = uWaveGrid.xy + vec2(cell) * uWaveGrid.z;
    vec4 surf = CxWaterSurf(xy);
    // off the water the plugin's waves still apply, so a shore cell's far corner does not tear down to the bed
    vWorld = vec3(xy, surf.r + CxPlugWaveZ(xy));
    vNrm = vec3(0.0, 0.0, 1.0);
    vUV = xy;
    vDraw = CxSlot(uDrawBase);
    gl_Position = uVP * vec4(vWorld, 1.0);
    vDepth = gl_Position.w;
}
