// cx.shader slot "wakelit" (cx_ownlit_main, file scope): water a plugin moves on painted water (the wlook slot), as the
// "wake" slot does on a water mesh. This default leaves the paint as its own ripples made it.

/// The surface tilt the plugin's waves add at world xy (subtracted from the normal's xy), and its crest foam 0..1.
vec2 CxPlugWakePaintTilt(vec2 world, out float foam) { foam = 0.0; return vec2(0.0); }
