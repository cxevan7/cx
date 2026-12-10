# wake: water that moves as creatures walk through it (native plugin)

Each footfall in water rings it, a moving body leaves a V-shaped wake behind it, a run splashes harder, and bigger
bodies stir more. The rings and wakes run into each other, fade out over a few seconds, stop at the bank, and are
stilled by ice. The plugin lives in `plugins-src/wake/` and reaches CX through five services. The wave field is
simulated on the GPU, and the water stage reads it to bend its surface normal, which also shifts the refraction, and
to put foam on the crests.

## Settings

Saved as `plugin_wake.<key>`, on the plugin's page under Graphics > Plugins. The plugin's own row switches it on.

| key | label | type | range · default | tier |
|---|---|---|---|---|
| `strength` | Wake strength | S | 0–2 step 0.05 · 1 | A |
| `quality` | Wake detail | C | Low (50 cm) · **High (25 cm)** | A |
| `surface` | Moving water | C | Off · Low (50 cm) · **High (25 cm)** | U |
| `sea` | Wind waves | S | 0–2 step 0.05 · 1 | A |
| `caps` | Whitecaps | S | 0–1 step 0.05 · 0.6 | A |
| `shore` | Shore break | S | 0–2 step 0.05 · 1 | A |
| `falls` | Waterfall splashes | T | **on** | A |

`falls` reads cx.water v2's `surface_falls`, where CX's surface map finds falling water landing in a pool. Each fall
within 45 m pounds the field as a source on two out-of-step beats (2.3 and 3.7 Hz, mean zero), and the nearest two
froth (params `wakefa`, `wakefb`: xy, radius 1–3 m, strength).

The two nearest bodies standing in water shove up their own water in the shading and the grid (params `wakeba`,
`wakebb`: xy, velocity eased at 6/s; `wakebr`: their radii, at least 30 cm, and the gain): a bow wave up to 18 cm at a
run, a hollow behind, ridges along the flanks opening into a V, foam where the bow piles up, a collar of white water
round the legs and down the V that grows with speed, and a 2 cm rim at rest.

Wind ripples too short for the grid ride the shading on all water: three noise layers drifting downwind at an rms
slope of sqrt(0.003 + 0.00512 U) (Cox-Munk, U = 10 m/s at strength 1), fading out from 25 to 90 m away. A crest
with the sun behind it glows green-blue through its back, as Atlas (GDC 2019) shades it. Over the four swell waves
ride four chop waves 0.6 to 1.6 m long, spread up to 41 degrees off the wind, building from 0.5 m off the bank.
CX's grid settles its waves flat over the last 8 m to its rim, so it meets the flat stock water past it with no step.

The wind's sea never goes glassy: a still or light-wind area keeps 45% of a strong wind's sea as swell on water more
than 2 m from shore, full from 15 m.

`surface` asks cx.water v2 for CX's moving grid over the 64 m around the focus, snapped to whole cells. CX's own
`alloy.watergrid` setting caps it: off draws none, low detail coarsens a 25 cm ask to 50 cm over the same 64 m.

At strength 0 the field is cleared once and then nothing more runs.

## The field

The field is a damped 2D wave equation over a window 64 m wide, centred on cx.snow's focus (the camera's follow target,
else the player).

- **Cells.** 256 cells of 25 cm (High) or 128 cells of 50 cm (Low). Each cell holds `(h, h_prev, foam)` in RGBA32F.
- **Ping-pong.** There are two state images, and each substep reads one and writes the other.
- **Scrolling.** The window's corner snaps to whole cells. When it moves, the next substep reads each new cell from
  the old cell under it, so the waves stay fixed in the world instead of sliding with the view. A move of a full window
  or more, a change of quality, or a restart clears both images.
- **The step.**
  - It uses a 9-point Laplacian and a wave speed of 0.5 m/s, about a footstep ripple's, so a walker at 1.3 m/s
    trails a V of about 23 degrees a side (Kelvin's is 19.5) and a runner a narrower one. The equation is not
    dispersive, so it carries no trailing train of shorter ripples.
  - Velocity is damped at 0.2/s, so a swell crosses a stream and back before it dies.
  - An absorbing rim one sixteenth of the window wide damps up to 15 % per substep at the edge.
  - Heights are clamped to ±0.25 m as a guard.
- **A moving body** pushes two sources: a mound 0.8 stir radii ahead of it and a trough 0.3 behind, of equal push, so it
  heaves the water without adding or taking any away.
- **Water mask.** Cells over no water are held at 0. The mask is an R32F image, 640 by 640 texels at 0.5 m, fixed in
  the world. It is rasterised from cx.snow's `walk_faces` once the walkmesh has held still for one second.
  - A texel counts as water when the highest face over it is surfacemat row 6 (Water) or row 17 (DeepWater). These
    are the stock rows that CX's `TileBuild.Water` also reads.
  - A bridge over water therefore takes its texels back.
- **Clock.** The field steps in fixed substeps of 1/60 s, at most 4 per frame. Each frame's time is capped at 0.1 s,
  and any backlog beyond the cap is dropped, so a hitch slows the water rather than making it rush afterwards.
- **Ice.** Ice grows out from the banks, so the open water calms only late: `calm = smoothstep(0.6, 0.98, ice)` adds
  12/s of damping per unit of calm and scales the sources and the sea by `1 - calm`. At 0.98 or more the field is
  cleared and stops.
- **Settling.** Each substep a cell keeps `exp(-dt / 2.5 s)` of its height (h and h_prev alike), so water a body heaps
  up or digs out drains away instead of floating the window. A body's bow and trough go in only when both are over
  water, so they always move equal water.
- **As a height.** The grid lifts by the field times 0.4, held under 6 cm by a tanh: the field is tuned to bend light.

The cost of each frame is one 16×16-group dispatch per substep over 65 536 cells (or 16 384), with up to 32 Gaussian
sources per cell. The mask is uploaded only when the area changes.

## Sources

The sources are packed into the step's `uWakeSrc[64]`, two vec4s each and up to 32 sources: first `(x, y, radius,
forcing × substep)`, then `(vx, vy, 0, 0)`. The step moves each source along its velocity to the substep's time, so a
fast body leaves a continuous trail rather than a row of dots.

- **Footfalls.** A footfall comes from `cx.snow.stride`, when it lands on a water texel. It pumps the water down and
  back up over 0.3 s, which sends out a train of rings. At a run (3 m/s or more) the push is 2.5 times stronger and
  1.3 times wider. The body's size and speed come from the nearest body that `cx.creature` listed in the last frame,
  because the stride's id is the game's id, not the scene's.
- **Made-up footfalls.** `cx.snow.stride` does not fire in interiors or with the weather off. While it has been quiet
  for two seconds, a body wading through water makes up a footfall every 0.9 m × √size of travel.
- **Moving bodies.** A moving body that `cx.creature` lists and that stands in the water pushes a dip under itself. The
  dip is proportional to its speed, from 0.25 m/s up to a cap at 6 m/s.
  - A body stands in the water when its texel is water and its feet are within 1 m of that texel's face, which is
    not true of a body on a bridge.
  - CX knows no wading state of its own (see cx.creature).
- **Size.** Everything scales with the body's radius against 0.5 m, clamped to 0.4–3×. A source's radius is 0.6 of the
  body's, clamped to 0.2–2 m.

## Drawing (cx.shader)

| slot | included at | functions |
|---|---|---|
| `wake` | `cx_water_fmain.glsl`, file scope after `water` | `vec3 CxPlugWakeNormal(vec3 N, vec2 surf, vec3 surfN, out float foam)` is called right after `CxPlugWaterNormal`, before the rain rings and the ice mix. `vec3 CxPlugWakeFoam(vec3 lit, float foam, float ice, vec3 light)` is called on the composite after the border haze, outside a capture. |
| `wavez` | `cx_water_gvs.glsl` (the moving grid's vertex stage), file scope | `float CxPlugWaveZ(vec2 xy)`: the height the grid's vertex rises by, the field's height times `CX_PLUG_WAKEZ.x` plus the wind's sea and shore break (`glsl/wake_sea.glsl`, `CX_PLUG_WAKESEA`: x wind waves, y whitecaps, z shore break, w on). |
| `wakelit` | `cx_ownlit_main.glsl`, file scope (called by the `wlook` slot, e.g. the looks plugin's `glsl/wlook.glsl`) | `vec2 CxPlugWakePaintTilt(vec2 world, out float foam)`: the tilt the field adds to painted water (subtracted from the normal's xy) and its crest foam. The wake plugin reads the same field as the `wake` slot (`glsl/wake_field.glsl`). |

The plugin's slot text reads the following:

- `CX_PLUG_WAKE` (param `wake`): xy is the field's corner, z is 1/(256 × cell), and w is 1 while the field runs.
- `CX_PLUG_WAKELOOK` (param `wakelook`): x is the slope gain, y is the foam gain, and z is the share of the image that
  the window fills.
- `CX_PLUG_IMAGE_WAKE`: the published image (cx.pass v2).

The slot uses these values as follows:

- It bends `N` by the field's central-difference slope. The water stage's refraction is built from `N`, so the
  refraction shifts with it.
- It fades the effect over the outer 6 % of the window.
- It returns foam from crest height, or the foam the field kept, whichever is more.
- It stands down on surfaces steeper than 0.7 and while `uCapture != 0`.

Foam is drawn white and lit with the surface's light, with none on ice. All of it shows as streaks: two drifting layers of ridged noise make threads, and the foam amount sets how much of the pattern turns white, so thin foam is threads and thick foam fills in. and the shore break's surf shows even in a light wind.

The field keeps foam in its image's third channel (the step's images are RGBA32F: height, last height, foam). Each
substep, a cell keeps its foam with a 5 s lifetime, takes 8 % from its neighbours, and builds 1.5 a second toward the
larger of its sources' churn (2.3 per m/s of forcing) and a breaking crest (5 cm to 11 cm). Wading leaves a trail that
stays for seconds. `Sim.FoamStep` is the CPU twin, and `/wakecheck` checks it. The sea's whitecaps thin down the back
of each wave, and the surf's broken water trails well behind its front.

## Services it uses

- `cx.pass` v2: the compute step, `upload`, and `publish`.
- `cx.shader`: the slot and two params.
- `cx.water`: `ice()`.
- `cx.snow`: `focus`, the ground and `walk_faces`, and `cx.snow.stride`.
- `cx.creature`: nearby bodies.

### cx.pass v2: the compute step — `sdk/services/cx_pass.h`

Version 2 appends to the v1 table; v1 callers are unchanged.

| member | what it does |
|---|---|
| `compute(self, desc)` | Init only. Declares a step at `frame.compute`: compute GLSL, 1–4 storage images (each R32F, RG32F or RGBA32F, up to 2048 a side), up to 16 vec4 uniforms, and one vec4 array of up to 64 elements. |
| `upload(step, image, texels, gen)` | Seeds an image, copied when `gen` changes and sent ahead of the next step. Cold. |
| `set_array(rec, vec4s, count)` | Stages the array for the dispatches that follow. |
| `bind(rec, slot, image)` | Puts an image on a storage slot (slot i holds image i until rebound). |
| `dispatch(rec, x, y, z)` | Records groups. A dispatch after one that wrote an image waits on it. |
| `publish(self, step, name)` | Init only. Names the step's shown image for CX's stages. There is one name in the whole host. |
| `show(rec, image)` | Sets which image the name reads from this frame on. |

| point | when |
|---|---|
| `frame.compute` | After the light clusters and before the depth prepass. Never in a capture. |

The published image reaches GLSL through the generated `cx_plug_images.glsl`, which provides `layout(binding = 28)
uniform sampler2D uCxPlugImg_<name>` and `#define CX_PLUG_IMAGE_<NAME>`. Unit 28 is also a draw pass's data image, so
a draw pass with an image sampler must not include the library. Only the water stage does today.

### cx.creature v1 — `sdk/services/cx_creature.h`

`nearby(x, y, radius, out, cap)` lists the visible creature bodies within `radius` of a point, keeping the nearest
when there are more than `cap`. Each entry has:

- its scene id
- its position (where it stands)
- a velocity that CX samples itself, which is 0 and flagged `CX_CREATURE_FRESH` on a body's first sample or after
  0.5 s without one
- a radius, half of the larger horizontal side of its hit box, clamped to 0.1–6 m
- the height of its hit box

It reads the scene database that the renderer already keeps, through `DbGrid`. It allocates nothing and takes no lock.
It does not offer whether a body stands in water: CX reads no per-frame wading state, so a plugin tests the ground it
knows instead.

## Seams in CX

- `managed/Alloy/AlloyRenderer.VkPasses.cs:87`: `VkPluginComputes`, at `frame.compute`.
- `managed/Alloy/AlloyRenderer.VkPluginCompute.cs`: building a step, seeds, `PluginComputeDispatch` (the record-time
  dispatch) and `VkPluginImage` (the published image's binding).
- `managed/Alloy/AlloyRenderer.VkColour.cs:1444`: a CustomName sampler that matches the published name binds the step's
  shown image.
- `managed/Services/Plugins/Host/ShaderHost.cs:74`: `cx_plug_images.glsl` is generated.
- `managed/Alloy/Pass/VkPrograms.cs:98`: `PluginComputeText`, which translates a step as CX's own compute stages are
  translated.
- `managed/Alloy/Shaders/cx_water_fmain.glsl:230, 301, 434`: the slot include and its two calls.
- `managed/Services/Plugins/Host/PassHost.Compute.cs` and `CreatureHost.cs`: the service tables.

Nothing here hooks the engine, so the same code runs on Windows and Linux.

## Checks

- `ComputeServices.SelfCheck` (in CX) covers:
  - the v2 table, its refusals, uploads, and calls made only inside a record
  - the published library
  - a fixture step that translates and compiles
  - a block stage that reads a parameter and the published image
  - the wake slot's calls in the water stage
  - cx.creature's velocity rules
- `/wakecheck` (in the plugin) covers:
  - window snapping and scrolling
  - the substep clock
  - source stamping and packing
  - the CPU twin of the step: a centred ring is symmetric and spreads at about the wave speed; damping and the rim
    take it away; mask cells stay flat; ice and clear zero the field
  - the mask raster, including bridges and cell clipping
  - footfall rings, runs, and made-up steps

## Not in v1

- **Vertex displacement.** The water meshes are coarse tile planes, so the field only bends normals. Real height needs
  either a denser water mesh around the focus or tessellation, displacing the vertex and depth from the same image (the
  depth prepass and shadows included).
- **Floating objects.** Objects bobbing on the waves would need a CPU readback or a small GPU-to-CPU probe.
- **Rain.** Raindrops do not stir the field. The water stage's own rain rings already draw.
