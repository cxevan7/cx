// cx.shader slot "coat" (cx_ownlit_main, file scope): void CxPlugCoat(CxDraw d, float coat, vec3 world, vec3 Ng,
// vec3 V, inout vec3 N, inout vec3 albedo, inout float rough, inout float spec, inout float metal,
// inout vec3 specColor, inout float envLevel) -- a creature's own layer over its lit opaque and cutout parts and what
// rides it, after the weather's splice (which skips creatures). <coat> is the 0..1 value a plugin set through
// cx.creature set_coat (d.leaf.w); called only where it is above 0. <world> is the fragment's world position, <Ng>
// its geometric world normal and <N> the shading one (z up). This default changes nothing.
void CxPlugCoat(CxDraw d, float coat, vec3 world, vec3 Ng, vec3 V, inout vec3 N, inout vec3 albedo, inout float rough,
                inout float spec, inout float metal, inout vec3 specColor, inout float envLevel) {}
