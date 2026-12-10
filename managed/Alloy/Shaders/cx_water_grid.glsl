// The moving water surface (cx.water set_surface): a fine grid over a window of the area, drawn with the water stage
// after the stock water, its vertices lifted by the "wavez" slot. Both the grid and the stock water read the same
// ownership test, so each pixel of water is drawn by exactly one of them. uWaveGrid.w == 0 is the stock look exactly.
#ifndef CX_WATER_GRID_DECL
#define CX_WATER_GRID_DECL 1
uniform vec4 uWaveGrid;          // xy: the grid's lower-left corner (world); z: metres a cell; w: cells a side, 0 = off
uniform vec4 uWaveMap;           // xy: the surface map's lower-left corner (world); z: texels a metre; w: 1 = bound
uniform float uGridKey;          // the surface key the grid draws this frame; stock water elsewhere keeps its own
uniform sampler2D uWaterSurf;    // the area's water surface map, RGBA32F (WaterSurface.cs)

/// The surface map at world xy: r the water surface's height, g its key (0 = no water), b metres to the nearest
/// shore (0..32), a the share of that shore that is sand (0..1). All zero where the map is not bound or off it.
vec4 CxWaterSurf(vec2 xy)
{
    if (uWaveMap.w <= 0.0) return vec4(0.0);
    ivec2 n = textureSize(uWaterSurf, 0);
    ivec2 t = ivec2(floor((xy - uWaveMap.xy) * uWaveMap.z));
    if (any(lessThan(t, ivec2(0))) || any(greaterThanEqual(t, n))) return vec4(0.0);
    return texelFetch(uWaterSurf, t, 0);
}

/// Does the grid draw the water at world xy? Inside its window and on its key; the stock water draws the rest.
bool CxGridOwns(vec2 xy)
{
    if (uWaveGrid.w <= 0.0) return false;
    vec2 g = (xy - uWaveGrid.xy) / (uWaveGrid.z * uWaveGrid.w);
    if (any(lessThan(g, vec2(0.0))) || any(greaterThanEqual(g, vec2(1.0)))) return false;
    return abs(CxWaterSurf(xy).g - uGridKey) < 0.5;
}
#endif
