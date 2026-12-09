# ice: frozen water (native plugin)

Ponds, streams and pools freeze while it snows: frost gathers along the banks, then ice creeps across the water,
stilling its ripples. Near full freeze the ice turns solid: opaque, cracked, dusted with the lying snow and printed by
whoever crosses it. They thaw once the snow has gone, faster in rain. This was CX's built-in `weather.ice`; it now
lives in `plugins-src/ice/` and reaches CX through two services.

## Settings

Saved as `plugin_ice.<key>`, on the plugin's page under Graphics > Plugins. None is server-holdable.

| key | label | type | range · default | tier | replaces |
|---|---|---|---|---|---|
| `strength` | Freezing water | S | 0–1 step 0.05 · 1 | A | `weather.ice` |
| `freeze` | Freeze time | S | 30–3600 s step 30 · 300 | A | `weather.freeze` |
| `cracks` | Cracks in ice | S | 0–1 step 0.05 · 1 | A | new |
| `snowonice` | Snow on ice | S | 0–1 step 0.05 · 1 | A | new |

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

Both defaults leave the water open. The plugin's text reads its param `ice` as `CX_PLUG_ICE` after
`#include "cx_plug_params.glsl"`: x the freeze under `strength`, y the tick's lying snow (0 where `ACTIVE` is clear),
z `cracks`, w `snowonice`. It returns no ice while `uCapture != 0`, as CX did for probe and planar captures.

| slot | included at | functions |
|---|---|---|
| `ice` | `cx_water_fmain.glsl`, file scope | `vec2 CxPlugIceCover(vec3 world, float depth)` (x ice, y frost; depth = metres of water), `float CxPlugIceShore()` (1 open shore, 0 crusted), `vec3 CxPlugIceShade(vec3 lit, vec2 cover, vec3 refr, vec3 refl, float fresnel, vec3 shaded, vec3 light)` |
| `icepaint` | `cx_ownlit_main.glsl`, file scope (called by the `wlook` slot, e.g. the looks plugin's `glsl/wlook.glsl`) | `vec2 CxPlugIcePaintCover(vec3 world)`, `void CxPlugIcePaintSurface(vec3 world, vec2 cover, inout vec3 N, inout float film, inout float filmRough)` (after the film is set), `vec3 CxPlugIcePaintAlbedo(vec3 albedo, vec3 bed, vec2 cover)` |

## The freeze

Per tick: off (`ACTIVE` clear) is open water. `SETTLED` snaps to 1 in snow, 0 otherwise. Then it freezes at
`density / freeze` per second while it snows, holds while lying snow is over 0.5 and it is not raining, and thaws at
`1 / melt` per second (four times that in rain). `/icecheck` runs these rules.

## Solid ice

Solid is the freeze shown from 0.7 to 0.95 (smoothstep), times the ice cover; under it the forming look stays.

- **Opaque body.** The owned stage's composite (bed through the water, its depth tint, the reflection) gives way to the
  ice's own colour: clouded white over the shallows to a clearer blue over deep water (`cxIceDepth`, the depth the
  cover read). The water's light, unshadowed for its sky reflection, takes the sun's shadow back (`CxSunShadow`).
- **Cracks.** A jittered cell field hashed per world cell (no texture, so no repeat), warped by the noise, 1.7 m
  plates with 0.45 m crazing near the camera: a dark hairline at the surface, a white fracture sheet seen again
  0.09 m down the refracted view ray, and a lip either side tilting the normal so the edges catch the sun. `cracks`
  thins the network out in patches.
- **Bubbles.** Up to one per 6 cm cell at three depths along the same ray, gathered in streams, faded below two
  pixels and past 25 m.
- **Sheen.** A 0.16-rough lobe at ice's F0 (0.018) through the cracked normal, plus a dull Fresnel sky term; no
  water reflection.
- **Snow.** `CX_PLUG_ICE.y * .w` times solid: patches from two noise octaves stretched along `uAreaWind`, thicker by
  the bank (shallow water), scuffed off where the footprint field is pressed.
- **Painted water** (lit stage): the same body, cracks, bubbles and snow as albedo; `CxPlugIcePaintSurface` tilts the
  normal at the crack lips, takes 85% of the film off and roughens the rest to the ice's sheen.

## Footprints on the ice

The footprint field is CX's (`Weather.Tracks`, `cx_wx_track.glsl`): one world-XY texture a footfall presses into from
`CNWCCreature::PlayFootstep` (SymbolMap: the surface material under the creature only picks its sound and water
visual, so water faces step too). A press needs lying snow, the field on, the focus in range, and open sky by the
cover map, which counts water planes as a roof (`weather.waterroof`) and lifts the foot 0.12 m first: a walk face at
or up to 0.12 m under the water plane presses, one deeper under it reads as sheltered and does not. The water stage
reads the field through `cx_water_fs.glsl` (`uWxTrack`, `uWxRun.zw`, `uTrackBounds`, set by `Weather.UploadTracks`);
the lit stage already carries it for painted water.
