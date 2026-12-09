# ice: frozen water (native plugin)

Ponds, streams and pools freeze while it snows: frost gathers along the banks, then ice creeps across the water,
stilling its ripples. They thaw once the snow has gone, faster in rain. This was CX's built-in `weather.ice`; it now
lives in `plugins-src/ice/` and reaches CX through two services.

## Settings

Saved as `plugin_ice.<key>`, on the plugin's page under Graphics > Plugins. Neither was server-holdable before, so
neither is now.

| key | label | type | range · default | tier | replaces |
|---|---|---|---|---|---|
| `strength` | Freezing water | S | 0–1 step 0.05 · 1 | A | `weather.ice` |
| `freeze` | Freeze time | S | 30–3600 s step 30 · 300 | A | `weather.freeze` |

Thawing takes `weather.melt`, which stays CX's and arrives in each tick.

## cx.water (v1)

`sdk/services/cx_water.h`, `sdk/dotnet/Services/CxWater.cs`; CX side `managed/Services/Plugins/Host/WaterHost.cs`.

| member | what it does |
|---|---|
| `state(out)` | copies the last tick's `CxWaterTick` |
| `set_ice(self, amount)` | the freeze, 0..1, for CX's weather stats line (the shader reads the plugin's own param) |
| `ice()` | the amount last set; 0 after a reset |

| point | context | fires |
|---|---|---|
| `cx.water.tick` | `CxWaterTick` | once per frame, after the surface integration (wet, snow, puddles) |
| `cx.water.reset` | none | the area's lying weather was cleared (area change, weather reset) |

`CxWaterTick`: `dt` (seconds, at most 0.25), `flags` (`ACTIVE` surface weather runs here, `RAIN`, `SNOW`, `SETTLED`
arrived into running weather this tick), `density`, `snow` (lying cover 0..1, server-held depth folded in),
`melt_sec`, `frame`. There is no temperature: the engine's weather carries none.

## Shader slots (cx.shader)

Both defaults leave the water open. The plugin's text reads the freeze as `CX_PLUG_ICE.x` (param `ice`) after
`#include "cx_plug_params.glsl"`, and returns no ice while `uCapture != 0`, as CX did for probe and planar captures.

| slot | included at | functions |
|---|---|---|
| `ice` | `cx_water_fmain.glsl`, file scope | `vec2 CxPlugIceCover(vec3 world, float depth)` (x ice, y frost; depth = metres of water), `float CxPlugIceShore()` (1 open shore, 0 crusted), `vec3 CxPlugIceShade(vec3 lit, vec2 cover, vec3 refr, vec3 refl, float fresnel, vec3 shaded, vec3 light)` |
| `icepaint` | `cx_ownlit_main.glsl`, file scope (called by the `wlook` slot, e.g. the looks plugin's `glsl/wlook.glsl`) | `vec2 CxPlugIcePaintCover(vec3 world)`, `vec3 CxPlugIcePaintAlbedo(vec3 albedo, vec3 bed, vec2 cover)` |

## The freeze

Per tick: off (`ACTIVE` clear) is open water. `SETTLED` snaps to 1 in snow, 0 otherwise. Then it freezes at
`density / freeze` per second while it snows, holds while lying snow is over 0.5 and it is not raining, and thaws at
`1 / melt` per second (four times that in rain). `/icecheck` runs these rules.
