# Minimap

Covers `scripts/gameplay/minimap/` and `shaders/minimap.gdshader`.

**One map — the surface — that can be cut open.** The surface is a heightmap: one top face per column (`MinimapTextures`). The cutaway is that same map with everything above a cut height removed. Both go through one shader as a *state* (a cut height), and two states crossfade so toggling or crossing a level glides.

**Where the cut is:** `GameCamera.ManualCutLevel(footY)`, the plateau the camera's manual cutaway uses. Shared on purpose: the map used to pick its own 4 m band from the feet and disagreed with the camera.

**What the cutaway draws, per column:**

| Charted | Shows |
|---|---|
| nothing | fog (parchment on the world map) |
| surface, below the cut | the surface map |
| surface, above the cut | **poche** (`poche_color`), solid or hollow alike |
| seen inside (`MinimapCutaway`) | the floor, or poche where solid |

**Only charted data may decide what is drawn.** If a column's colour depended on voxels nobody has seen, an undiscovered tunnel would show as a hole in the black. Hence poche as the default that exploring carves out, `MinimapCutaway` writing a cell only for the air space a sightline actually ran through, and step lines measuring the *drawn* height (`drawn_height`). An unentered house is a black block by the same rule.

## Resolution split

- Outdoor heightmap: **1m/voxel** (`MinimapData.OutdoorMetersPerPixel`) — one pixel per voxel column, so `GenerateSurfaceRow` writes that column's top-face Y directly. It was 2m/voxel (max of each 2×2 block), and the reason it had to change is the **elevation lines**: the map draws a line on a 1 m step, and at 2m/voxel that step did not exist in the data — a one-metre rise was absorbed into its neighbour's max. Cost is **4×** the outdoor surface + both exploration buffers; ~1.2 MB on the shipped 18×16 world, and it grows with world AREA, so a streaming-scale world wants these paged rather than global.
- Cutaway layers: the same 1m grid and dimensions, one lazily allocated per cut level the party has seen inside of. Cells are derived from the voxels when charted (and on load), so a save holds one byte per cell.
- Cut levels are `MinimapData.PlateauHeight` (4m) apart, matching `GameCamera.PLATEAU_STEP`.

## Surface texture layout (RGBA8, both maps)

- R = height low byte, G = height high byte (combined → world Y of top face, 0 = no content)
- B = **`EMinimapCategory`** (0..4 — indexes the five-entry category palette)
- A = collidable-prop stamp (non-zero = a prop is here; the shader paints the Prop colour over the ground's)

A cutaway cell with height 0 is solid: the shader fills it with the poche.

## The map draws five CATEGORIES, not materials

`EMinimapCategory` — **Terrain / Stone / Water / Road / Prop** — authored per
block as `BlockData.minimapCategory`, defaulting to Terrain so a new block is
ordinary ground until someone says otherwise. `Minimap` holds one colour per
category; `MinimapData.ResolveSurfaceTileId` writes the enum into the tile
channel and the shader looks it up. That is the whole mechanism.

**Biome is deliberately not a colour.** A player reading the map wants to know
where the road, the water, the buildings and the things they cannot walk through
are — not which of five soils is underfoot. Grass, forest soil, mud, marsh, sand
and snow are one Terrain colour on purpose; region labels and the world itself
carry biome.

**This is NOT `BlockData.minimapColor`, and both stay.** That field is the
world-map PAINTER's per-material authoring view — paving and water option
swatches, stamp plan colours — where telling marsh from desert is the entire
point. Two consumers, two questions, two fields.

It replaced a per-ATLAS-LAYER table resolved off each block's `minimapColor`,
which failed in three ways that are worth not rebuilding:

- **Blocks sharing a texture fought over one slot.** All six water types wear
  `Water(2)`, so every body of water in the game painted in whichever the
  catalog listed last — a red-brown scum colour that read as terrain.
- **Every shared layer then needed its own authored fallback or it went grey**,
  because `BlockSurfaceData.minimapColor` defaults to a flat 0.3. That trap
  fired three times (water, DesertWall, and mud the moment Road stopped
  agreeing with it).
- **Distinctness was authoring, not structure.** Road, grass, forest soil, mud
  and rock all happened to author the identical `(0.478, 0.475, 0.251)`, so
  roads did not read as roads and nothing said so.

None of that can happen now: a block names a category, a category names a
colour, and there is nothing to share or to leave unauthored.

## Overlays never reach the tile channel

`ResolveSurfaceTileId` returns the BLOCK's own face surface and **never the
voxel's `OverlayId`**. It used to prefer the overlay, and that is most of why
terrain read as several different greens:

- **Moss is stamped on ~16% of surface voxels** (`WorldFinish`: 13605/84724 on
  the shipped world) and painted every one of them a saturated dark green
  `(0.240, 0.320, 0.160)` *instead of* the ground it grows on.
- **The three climb-growth layers were UNAUTHORED**, so any climb-dressed voxel
  that happened to be the topmost of its column painted **magenta**. Latent
  rather than common — climb growth is on cliff faces, which have solid above
  them — but one lip voxel from showing.

It cannot be fixed by authoring the overlays a colour instead: one moss layer
covers grass, forest soil AND cave limestone, so no single colour blends with
what is under it. The overlay has no business in a channel that means "what
material is this". Water films go the same way, which is what makes every body
of water read as one blue.

The cost is worldgen's road tread, which is an overlay rather than a block. The
painter's paving IS a block and is unaffected — see the roads note below.

## Exploration mask

One R8 texture for the surface and one per cut level. Soft-edged reveal writes `max(value, existing)`, out to `Minimap.ComputeRevealRadius`. While the game's own cutaway is open (`EMinimapMode.Indoor`), `MinimapCutaway.Reveal` replaces the surface pass: columns below the cut still chart the surface, the rest chart the inside.

**A cutaway byte is reveal in the upper seven bits and a wall bit.** A wall has to be recorded rather than re-derived: the rock the party saw at eye height may have an unseen space above it at the same level. A floor seen later replaces a wall, never the reverse.

**The map is the party's, and it is never provisional.** Reveal writes straight
into `Party.Chart` (`MapChart`: the `ExplorationMask`, discovered regions and
map markers) and into the display textures that mirror it, so the minimap and the
world map show the same thing and a death costs nothing. This used to follow the
two-tier `Knowledge` model (a per-member field store banked at a campfire, a
second "banked" texture for the world map, snapshots for the tree climb); the
map left it on purpose, and `Knowledge` no longer has a map category. Don't
reintroduce a per-member map buffer.

**Bulk charting sweeps; walking does not.** Anything that charts a large area at
once (the bird's-eye tree scout, `reveal_map`) wraps its writes in
`Minimap.BeginChartReveal` / `PrepareChartReveal`. While a sweep is armed the
world map's OUTDOOR layer binds `MinimapTextures`' `_sweep` buffer instead of the
chart, holding the pre-reveal state until the almanac shows the map
(`StartChartReveal`) and then growing the delta in; marker icons fade with it via
`ChartRevealAlphaAt`. Live reveal keeps writing the chart underneath, and
finalizing just hands the world map back to it. A new map-filling item should use
the same two calls around its writes.

### Line-of-sight reveal (`MinimapLos`)

Reveal isn't a plain disk — a mountain hides the valley behind it, walls hide the room behind them, and fog hides distant areas. Tuning lives on the `Minimap` node under the "Line of Sight" export group and is bundled into a `MinimapLos` struct (`MinimapData.cs`) once per reveal tick. `losEnabled = false` restores the old plain filled disks.

Three cases, chosen in `Minimap._PhysicsProcess`:

- **Ground (outdoor)** — `MinimapTextures.RevealViewshed`. For every cell in the disk it marches the **heightmap** from the eye toward the cell, tracking the max terrain elevation angle (the running horizon); the cell reveals when its own ground, lifted by `losForgivenessMeters`, reaches that horizon, fading out over the forgiveness band below. **Generosity is the eye height** (`losEyeHeightMeters`, default 5): a high eye looks down over small rises so a 2 m hillock never shadows what's behind it — only terrain taller than ~eye-height above the player occludes. Per-cell marching (not a spoked radial sweep) so there are no gaps; step grows with distance (`LosMaxStepsPerRay`) so a cell's cost is O(1) regardless of radius. Volumetric fog is accumulated along the same march (see below).
- **Bird's-eye (outdoor)** — `MinimapTextures.RevealCircleFogged`. No terrain occlusion (scouting looks straight down over the terrain), just a plain disk attenuated per-cell by the **local** fog density × distance. Cheap, and matches "flying above all terrain."
- **Cut open / underground** — `MinimapCutaway.Reveal`. Per-cell 2D raymarch at the player's **real** eye height (`GameCamera.EYE_HEIGHT`, *not* the generous outdoor eye — else you'd see over 2-block walls); a solid voxel hard-blocks, otherwise fog accumulates. Stops short of the target so a wall doesn't hide its own face. Charts the neighbouring cut levels too where the viewer's own air space reaches them, so a tall room doesn't blank out on its stairs.

**Fog** (`losFogFullBlockMeters`) reads authored per-voxel `WorldState.GetFogWorld` (0–255 painted fog volumes — swamp pools, etc.), *not* the global diurnal haze. It's the meters of thickest fog along a sightline that fully hides the far end. Both ground and underground reveal **raymarch** it — accumulating optical depth (`fog01 × step / FogFullBlockMeters`) sample-by-sample along the sightline. Only bird's-eye skips the march, using the cheaper local-density × distance form instead.

Marker discovery reads the outdoor mask (`UpdateMarkerDiscovery` → `IsRevealed`), so landmarks occluded by terrain are not auto-sensed.

**View radius (adaptive zoom) tracks the reveal distance.** `Minimap.ComputeRevealRadius` = effective vision range × `revealMultiplier`, where the effective vision range folds in the player's vision stats (`EStat.Vision` — base perception, buffs, gear via `ComposeStat`). That radius drives BOTH the charted map reveal and the zoom, so anything extending the player's sight widens both together. The view radius (zoom) is `Minimap.ComputeVisibleRevealRadiusMeters() × viewRevealMargin`, computed in `Hud.UpdateMinimapViewRadius` and damp-lerped. `ComputeVisibleRevealRadiusMeters` dims the reveal radius by the **global time-of-day sun brightness** (`DaylightFactor01` — `SkyController.CurrentPrimaryIntensity` normalized by `SimData.dayIntensityBase`, with night-vision relief lifting the floor) and caps it by the **local painted fog** at the player (`losFogFullBlockMeters / fog01`, same fog model as the reveal viewshed), then floors it at `minViewRadiusMeters`. **Brightness must come from the global sky, NOT a locally-sampled `GetPerceivedLightWorld` — the local light sample flickers hard as the player walks under forest canopy and popped the zoom** (an earlier version did this and had to be reworked). Fog stays a local sample by design (it only flickers at a swamp-pool edge, which the Hud damp-lerp eases). So the map zooms *in* at night or in fog (out again with night-vision gear, at dawn, or leaving the fog) and *out* with a vision buff, up to "just smaller than the max reveal distance". `indoorZoom` divides the target in indoor mode so corridors read closer. Bird's-eye keeps its wider radius (multiplier is inside `ComputeRevealRadius`).

## Game-north (−X,−Z)

North is the world diagonal **(−X, −Z)** — the direction the isometric camera faces at its default 45° yaw. A world *axis* would read 45° off the screen; this diagonal lands straight up during normal play. Two consumers keep it:

- **HUD minimap** — still rotates its whole `MinimapTexture` to the live camera yaw (unchanged). The "N" glyph is a child of that texture anchored to the upper-left (local −X = left, −Z = up → their diagonal), so it stays glued over the world-(−X,−Z) terrain and swings with the map — riding at the **top** of the disk at the default camera, sweeping away as the player turns. The glyph carries a local −45° rotation to cancel the texture's default 45° spin, so it reads upright while at the top.
- **World map** (`WorldMapScreen`) — renders north-up via the shader's `map_rotation` uniform (`−π/4`), which spins the world *sampling* (not the Control) so labels/marker text stay upright. The rotated world becomes a diamond, so the view half-extent is widened to the rotated bounding box. `WorldMapScreen.UpdateRegionLabels` and `MapMarkerOverlay` mirror the same rotation (`-map_rotation` on each world offset) so labels and icons track the terrain.

To repoint north, flip these together: the `Label` anchor **and** its local `rotation` in `hud.tscn`, and `WorldMapScreen.NorthMapRotation`.

## World map screen: two zoom levels (`WorldMapScreen`)

The world map is **two render targets, not one shader pass**, cross-faded:

| Level | Render target | Covers |
|---|---|---|
| Overview | `overviewMetersPerPixel` (1.25 m/texel), linear + antialiased | `overviewViewMeters` (512 m) top to bottom, capped at the world |
| Detail | `detailPixelsPerMeter` (12 texels/m), viewport sized to the panel | a window around the pan center |

**It opens on the Detail level, centered on the player.**

**The map fills its panel, whatever the shape.** Every view radius is the
VERTICAL half-extent; the shader's `view_aspect` widens the sampling and both
render targets take the panel's aspect. Anything projecting onto the map scales
both axes by `panel.Y / (2 · radius)`. The rough fade into the parchment is
`map_edge_fade.gdshader` on `MapView`, which masks its children — terrain, labels
and icons alike — through `clip_children = Only`.

**Partly charted ground is broken up by noise** (`reveal_noise_*`, on the world
map's two materials; off on the HUD minimap). It scales the reveal, and leaves 0
and 1 exactly where they are.

**The overview's extent is ABSOLUTE, in metres** (`overviewViewMeters`), capped
at the world's own extent so it never zooms out into void. It was a fraction of
the world, which could not be authored against — the same setting meant a 288 m
read on the shipped map and a 5000 m one on a large map. Absolute also pins the
render target at `overviewViewMeters / overviewMetersPerPixel`, the same size in
every world, where the fraction form grew with the world until it hit the
`maxViewportPixels` clamp. On a world smaller than the setting the cap bites and
raising it does nothing.

**Zoom, target size and on-screen chunkiness are three quantities and you pick
two.** Doubling the zoom has two routes and they differ only in the third: raise
the per-metre resolution (a voxel becomes more texels, target unchanged) or
shrink the target (same texels per voxel, magnified further, chunkier). Both give
the same outline thickness on screen, because the outline is a fraction of a
CELL. The knobs above take the first route, and the arithmetic makes it free —
the overview target is `2 · (Rworld · fraction) / metersPerPixel`, so halving the
fraction and the metres-per-texel together leaves it exactly the size it was
(77 texels on the shipped world; 1414 on a 5000 × 5000 one — unchanged across two doublings of the zoom).

**Each level has its OWN pan clamp and the displayed center interpolates between
them.** The detail center may go anywhere on the world (`ClampToWorld`) — past the
edge is only parchment. The overview stops at the rotated world's bounding box
(`ClampOverview`), so an axis it already covers stays centered.

The STORED pan takes the detail clamp, the looser one. Clamping it to the overview
dragged it to zero whenever you were zoomed out, so zooming back in landed on the
middle of the world rather than where you had been looking — worth not
reintroducing.

**Rendering at a FIXED resolution and magnifying with a nearest filter is the whole point of the split** — it is what gives the map an authored pixel size, and what leaves several screen pixels per voxel for per-voxel border lines to be drawn on. Pointing the shader straight at the panel (what the screen used to do) re-renders at whatever size the panel happens to be, so there is no pixel grid to hang a one-pixel line on. Same reasoning as `WorldMapCanvas`, which magnifies its image by an integer rather than fitting it to the control.

**One framing drives both layers.** Zooming animates a single `(center, viewRadius)` and each layer is scaled to the world area *it* covers, so the two stay registered on each other for the whole transition and only their alphas cross-fade. The view radius interpolates **geometrically** (`exp(lerp(log …))`) — a radius is a multiplier, and a linear lerp crawls at the wide end and lurches at the near one. A layer contributing nothing this frame has its `RenderTargetUpdateMode` set to `Disabled`; these are full-screen shader passes.

**Pan is stored in MAP space** (`_panOffsetMap`) — the north-rotated frame the textures are drawn in — because that is the frame pan input arrives in: screen-up is −Y there with no rotation to apply.

**Overlays are panel-scale, never children of the layers.** The layers are scaled to the zoom, so an icon parented under one would magnify with the map. Region labels and both marker overlays are siblings sized to the map view, projected with the blended framing. Zoom also gates *what* they show: region names fade out with the overview, and the overview's marker overlay runs with `ActiveCampfireOnly` so the whole-world read carries the lit campfire alone.

Input while the tab is visible: mouse wheel or right stick (`LookUp` / `LookDown`) toggles the level; `CameraDown` toggles the MAP's own surface / cutaway view, which starts on the game's and never changes the camera's (`Minimap.CaptureState(mode)` answers for either mode at any time); WASD or left stick (`Move*`) pans. `LookUp` / `LookDown` have no keyboard binding, so nothing collides.

## Shader sampling rules (`shaders/minimap.gdshader`)

**The two levels sample differently, on purpose.** The detail layer is
point-sampled and pixel-crisp; the overview is antialiased. That split is not
taste — it is which side of 1:1 each one sits on.

| Read | How |
|---|---|
| surface, magnifying fragment | one `texelFetch` — crisp |
| surface, minifying fragment | box average of RESOLVED colours over the covered texels |
| exploration / fog | `texelFetch`, per column, before averaging |
| `tile_lut` | `filter_nearest` |
| detail layer on screen | `texture_filter = 1` (nearest), displayed 1:1 |
| overview layer on screen | `texture_filter = 2` (linear) |

**Minification is where shimmer came from.** The overview draws ~1.25 m of world
per texel from a 1 m source, so a single tap keeps one voxel and discards the
rest — and `map_rotation` spins the sample grid 45° against the axis-aligned
voxel grid, which turns that into a moiré that crawls as you pan. It was baked
INTO the render target, so nothing at display time could have removed it.
Magnification never aliases, which is why the detail layer never had the problem
and why the tap count collapses to 1 there for free (`fwidth` of the
source-texel position drives it).

**The average is over RESOLVED COLOURS, never over the texture, and a linear
sampler on the surface would be WRONG rather than merely soft.** That texture is
packed INDEX data — R/G height bytes, B the category enum, A the prop flag — so
averaging category 1 (Stone) with 3 (Road) yields 2, which is Water. Each tap is
a fully resolved premultiplied colour (void and fog included), so the world edge
fades instead of stepping.

**On screen, the overview is linear because it magnifies ~9× at a non-integer
scale** (77 texels into a ~695 px panel). Nearest there gives blocks of uneven
size that jitter as you pan — irregularity rather than blur, but it moves, so it
reads as shimmer too. `overviewMetersPerPixel` is the knob that trades softness
for chunk: lowering it raises the target resolution, which sharpens the result
AND costs nothing in aliasing, because the box filter scales with it.

The surface samplers were declared `filter_linear` long after every read had
become a `texelFetch`; the hint was dead but misleading, and is now honest.

## Elevation shading is player-relative and curved

The signed delta between a cell's height and the PLAYER's own elevation
(`reference_elevation`, the smoothed eye height from
`ComputeReferenceElevationTarget`), normalised to `elevation_shade_range` and
pushed through `pow(|d|, elevation_shade_gamma)`. Two properties, both
deliberate:

- **Continuous, not banded.** It compared `floor(h / plateau_height)` against
  the player's band, so the shade boundaries sat at absolute multiples of 4 m in
  WORLD space: walk two metres uphill and a whole hillside changed shade at a
  line that had nothing to do with the player. `plateau_height` is gone from the
  shader with it, along with the six above/below brightness-saturation-contrast
  knobs the banded form needed.
- **Gamma BELOW 1 emphasises near deltas**, which are the ones a player can act
  on — the metre step you can walk up versus the cliff you cannot. At 0.5 a 1 m
  step over a 12 m range lands at 29% of full shading where a linear ramp gives
  it 8%. Past the range it clamps, so a distant mountain does not run to white.

**Applied to the composed CATEGORY colour**, so water, road, stone and props
shade with the ground instead of floating flat over it.

The reference was always the player's; only the quantisation was world-space.
That is worth remembering before blaming the reference for a shading complaint.

## Elevation step lines

Replaces the old topographic contour pass (`contour_interval` / `contour_color`
/ `contour_strength`, all removed along with their `.tres` entries). Contours
drew at fixed elevation intervals gated by a neighbour differential; they said
nothing about how big a step was, and going to 1 m/voxel gave them a step every
metre to draw on, which read as noise.

The rule is the world-map painter's: a line on any voxel edge where the surface
steps, drawn **INTO the higher cell** so it reads as the rim of a plateau rather
than a fence between two cells. Bucketed by the size of the step:

| Step | Ink | Means |
|---|---|---|
| 1 m | black, 25% | walk up |
| 2 m | black, 75% | mantle |
| ≥3 m | white, 75% | wall |

- **The texel grid IS the voxel grid**, which is the whole reason the source went
  to 1 m/pixel: a fragment's fractional position inside its texel is its position
  inside the metre cell, so a line can be a fraction of a cell wide.
- **Width is in OUTPUT PIXELS** (`step_line_pixels`, 2), converted to cells per
  fragment via `fwidth(world_xz)` and capped at `step_edge_max_fraction` of a
  cell. A cell FRACTION cannot serve both consumers — a voxel is ~3 px on the HUD
  minimap and 12 px on the zoomed-in world map, so one fraction is a hairline on
  one and a slab on the other.
- **Each edge is tested from THIS cell and only when this cell is higher**, so
  the fragment across the boundary draws nothing and the line cannot double up. A
  corner takes the largest step of the edges that apply.
- **A step against no-content is not a cliff.** `step_drop` requires content on
  both sides, so the world edge does not ink.
- **Water is measured a metre into it** (`stand_height`, `WATER_STAND_DROP`).
  The buckets are a TRAVERSAL legend, and every number in them is measured off
  the surface a body is held at — which for water is one metre below its free
  surface, the convention `WalkabilityGrid` stores and the mantle is judged
  against. Without the drop a bank one voxel proud of a lake, which is a real
  mantle out of the water, inked as a walk-up. Depth does not enter into it:
  wading and swimming differ in how a body is held up, not in where the surface
  holding it sits. Every column of one body moves together, so a lake is still
  one flat sheet outlined only at its shore.
- **Gated on reveal**, or a contour would chart terrain the party has never seen.
- **Zoom fade is per-fragment, from `fwidth(world_xz)`.** Past ~1 metre per output
  pixel there is no cell left to draw an edge inside, so the whole-world overview
  (5 m/texel) fades to none and the detail view (0.33 m/texel) and HUD minimap
  (~0.3 m/pixel) get them at full strength — decided in the shader, with nothing
  to keep in sync on the C# side.

**Rotation makes these diagonal, and that is inherent.** `map_rotation` spins the
world *sampling*, not the Control, so texels stay axis-aligned and a world-axis
voxel edge lands at 45°. A one-pixel diagonal is a staircase; at exactly 45° it
is a clean 1:1 one, which is what isometric pixel art looks like anyway.
Supersampling (render the target at N× and let it downsample) would soften it,
but needs linear filtering and gives up the crisp pixel grid the nearest
sampling above exists to protect.

## Foliage stamps

`Minimap.StampPropsRecursive` — `MultimeshPropSprite` (trees, tall grass, decor), `MinimapFoliageStamp` (3D-mesh props) and `SpriteBase` (LitSprite/FlatLitSprite — chests, doors, berry trees) all expose `MinimapFoliageId`.

**An authored id is an opt-in, and almost nothing opted in** — exactly ten scenes in the project carried one (eight trees, the signpost, the climbable tree), which is why the map read far sparser than the world. Two fixes, and the second is the one that scales:

- The `SpriteBase` branch was **missing entirely** — documented as stamped, never read — so any chest or door that did author an id was dropped in silence.
- A prop with **static collision** and no authored id now stamps `Minimap.collidablePropFoliageId`. "You can walk into it" is the map-worthy fact, and it needs no per-scene tagging. `StaticBody3D` only: an `Area3D` is a trigger volume and blocks nothing, so a berry bush's pickup radius must not read as an obstacle. Set the id to 0 to restore authored-only behaviour.
- **A prop marks every column its COLLISION covers, not the one its origin lands in** (`PropFootprint`). A column counts when the collision contains the column's *centre* — the point the pixel stands for — so a boulder reads on the map at the width you actually have to walk around. The test is "does the world-vertical line through that centre hit the shape", run in each shape's local space against the real `BoxShape3D` / `SphereShape3D` / `CylinderShape3D` / `CapsuleShape3D` / `ConcavePolygonShape3D` (anything else falls back to its own bounds), so a shape tilted off vertical is still exact and a rock's trimesh silhouette is not squared off to its AABB. A concave shape's `Data` is marshalled once per stamp, never inside the per-column loop.
- **Too thin to cover a centre is not "not there".** A 0.3 m tree trunk usually contains no column centre at all, so a prop with static collision and no covered columns still stamps its origin pixel. Where the subtree authored an id, that id — the highest-priority one, when several are authored — is what the footprint stamps; the generic collidable id is only the fallback.
- **`Mob`s are skipped.** They are in `ActiveEntities` too, and a foliage stamp is burned into the surface texture and never rewritten — stamping one leaves a permanent smear of wherever a wolf stood when its chunk loaded. A stamp writes the A channel of the surface heightmap, and the shader paints the **Prop** colour over whatever category the ground had. Detail scatter (grass tufts) no longer marks the map at all — it is neither collidable nor a category, and it was a third green tone over ordinary ground.

## Crossfade state ping-pong

`Minimap.UpdateStateTransition` — captures the *previous* state into A when the mode or cut level changes, sets B to the new one, and damps `_stateTransition` 0 → 1 over ~0.3s. Reference elevation is the player's eye height in both modes, damp-lerped.

## Reveal cadence

`RevealOnce` runs at most every `RevealIntervalSeconds` (0.1s), when the player has moved, is in bird's-eye, or the mode or cut level changed. The last one matters: the cutaway opens round a player who may be standing still, and each mode charts something different.

## Tuning knobs

Live as `[Export]`s on the `Minimap` node itself, authored in `scenes/subsystems/minimap.tscn` (embedded as a child of `GameClient` in `game.tscn`): `wallSlotColor`, `foliageColors`, `viewRevealMargin`, `minViewRadiusMeters`, `indoorZoom`, `revealMultiplier`, `revealInnerFraction`, and the "Line of Sight" group (`losEnabled`, `losEyeHeightMeters`, `losForgivenessMeters`, `losMarchStepMeters`, `losFogFullBlockMeters`). `World` references this authored node and calls `Initialize`; it doesn't create it. Material shader parameters (above/below brightness/saturation/contrast, contour interval/width/strength, mask radius) live on `resources/materials/minimap.tres`. The runtime-driven uniforms (`view_radius_meters`, `surface_texture_*`, `world_origin_xz_*`, etc.) are pushed each frame from `Hud.UpdateMinimap` — don't author them in the .tres, the runtime overwrites whatever you set.
