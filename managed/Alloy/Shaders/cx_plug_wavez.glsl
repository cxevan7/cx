// cx.shader slot "wavez" (cx_water_gvs, file scope): the height a plugin's waves lift the moving water surface by at
// world xy, metres. Runs in the grid's vertex stage only; the default leaves the surface flat. A plugin's splice
// replaces the whole file and defines the same function.
float CxPlugWaveZ(vec2 xy) { return 0.0; }
