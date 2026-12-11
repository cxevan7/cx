/* cx.water (version 3): the weather the area's standing water answers to, the ice a plugin settles on, and (v2) the
 * moving water surface: a fine grid CX draws over a window of the area's water, lifted by cx.shader's slot "wavez".
 *
 *   const CxWaterService* w = host->service(self, "cx.water", 1);
 *
 * Hook points (register with host->on during init):
 *   cx.water.tick   ctx CxWaterTick*  once per frame, after CX integrates its surface weather (wet, snow, puddles);
 *                                     main/render thread: do not block, do not allocate.
 *   cx.water.reset  ctx NULL          the area's lying weather was cleared (area change, weather reset).
 *
 * A tick without CX_WATER_ACTIVE means surface weather is off here (weather off, an interior, or the player not yet
 * placed in the area): CX holds wet and snow at 0 then, and so should anything frozen. CX_WATER_SETTLED marks the
 * tick the player arrived into weather already running (weather.arrive): cover snaps to settled rather than growing.
 *
 * The look is the plugin's own GLSL through cx.shader: slot "ice" (the water stage, cx_plug_ice.glsl) and slot
 * "icepaint" (painted water in the lit stage, cx_plug_icepaint.glsl); plugins-haze/docs/ice.md has their functions.
 * set_ice() only tells CX the amount, for its weather stats line.
 */
#ifndef CX_WATER_H
#define CX_WATER_H
#include "../cx_plugin.h"

#define CX_WATER_ACTIVE 1  /* surface weather runs here */
#define CX_WATER_RAIN 2    /* it is raining */
#define CX_WATER_SNOW 4    /* it is snowing */
#define CX_WATER_SETTLED 8 /* arrived into settled weather this tick */

typedef struct CxWaterTick
{
    float dt;       /* seconds this tick integrates, at most 0.25 */
    int32_t flags;  /* CX_WATER_* */
    float density;  /* the precipitation's density, 0..1 */
    float snow;     /* lying snow cover, 0..1 (a server-held depth folded in), before the player's snow-cover row */
    float melt_sec; /* weather.melt: seconds for lying snow to melt once the fall stops */
    int32_t frame;  /* the render frame */
} CxWaterTick;

typedef struct CxWaterService
{
    uint32_t version, size;
    /* Copies the last tick's weather into out. */
    void (*state)(CxWaterTick* out);
    /* How frozen the area's water is now, 0..1 (clamped); CX reports it, the shader reads the plugin's own param. */
    void (*set_ice)(CxPlugin self, float amount);
    /* The amount last set; 0 after a reset. */
    float (*ice)(void);
    /* v2 (check version >= 2): the moving surface's window, its lower-left corner (x0, y0, world metres), metres a cell
     * and cells a side (at most 256); cells 0 turns it off. CX may coarsen or refuse it (the alloy.watergrid setting).
     * Main/render thread, per frame or on change; no allocation. */
    void (*set_surface)(CxPlugin self, float x0, float y0, float cell, int32_t cells);
    /* v2: the area's water surface map's serial, bumped whenever CX rebuilds it (area load, water parts changing). */
    int64_t (*surface_serial)(void);
    /* v2: a copy of that map, row-major, side x side texels: z the water surface's height (NaN where none), key the
     * water's material key (0 where none); origin[0..2] = lower-left corner x, y and texels a metre. Returns the side,
     * or 0 when there is no map yet; copies nothing when cap < side*side, and with a null buffer only says the side.
     * Cold: call when the serial moves. */
    int32_t (*surface_cover)(float* z, uint8_t* key, int32_t cap, float* origin);
    /* v2: where falling water (a waterfall's sheet or splash) lands in a pool, four floats each: x, y, the pool's
     * surface height there, strength 0..1. Returns the count copied (at most cap); they change with the serial. */
    int32_t (*surface_falls)(float* xyzw, int32_t cap);
    /* v3 (check version >= 3): the flow at world (x, y) into xyzw: xy the water's movement (m/s; a channel's current,
     * or the surf's push toward the shore), z the channel's width (m, 0 on open water), w how much it is a channel
     * (0..1). Returns 1 on the map, 0 (and zeros) off it or before it is built. No allocation. */
    int32_t (*surface_flow)(float x, float y, float* xyzw);
} CxWaterService;

#endif
