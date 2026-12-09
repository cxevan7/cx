// cx.shader slot "nosnow" (cx_ownlit_main, file scope): a draw a plugin keeps the weather's snow off, such as water
// painted on a tile (the looks plugin). This default lets snow lie wherever the weather puts it.

/// True where no snow settles on this draw.
bool CxPlugNoSnow(CxDraw d) { return false; }
