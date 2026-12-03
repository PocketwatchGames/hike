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

**Only charted data may decide what is drawn.** If a column's colour depended on voxels nobody has seen, an undiscovered tunnel would show as a hole in the black. Hence poche as the default that exploring carves out, `MinimapCutaway` writing a cell only for the air space a sightline actually ran through, and walls measured on the *drawn* height (`drawn_height`). An unentered house is a black block by the same rule.

## Resolution split

- Outdoor heightmap: **1m/voxel** (`MinimapData.OutdoorMetersPerPixel`) — one pixel per voxel column, so `GenerateSurfaceRow` writes that column's top-face Y directly. It was 2m/voxel (max of each 2×2 block), and the reason it had to change is that walls are inked per voxel edge: the map has to know which two voxels a step lies between. Cost is **4×** the outdoor surface + both exploration buffers; ~1.2 MB on the shipped 18×16 world, and it grows with world AREA, so a streaming-scale world wants these paged rather than global.
- Cutaway layers: the same 1m grid and dimensions, one lazily allocated per cut level the party has seen inside of. Cells are derived from the voxels when charted (and on load), so a save holds one byte per cell.
- Cut levels are `MinimapData.PlateauHeight` (4m) apart, matching `GameCamera.PLATEAU_STEP`.

## Surface texture layout (RGBA8, both maps)

- R = height low byte, G = height high byte (combined → world Y of top face, 0 = no content)
- B = **`EMinimapCategory`** in the low four bits (indexes the five-entry category palette), climbable sides in the high four (`MinimapData.PackTile`)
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

- **Ground (outdoor)** — `MinimapTextures.RevealViewshed`. For every cell in the disk it marches the **heightmap** from the eye toward the cell, tracking the max terrain elevation angle (the running horizon); the cell reveals when its own ground, lifted by `losForgivenessMeters`, reaches that horizon, fading out over the forgiveness band below (1 m: a wide band is a field of partial values, which the map's reveal noise shows as scattered patches). **Generosity is the eye height** (`losEyeHeightMeters`, default 5): a high eye looks down over small rises so a 2 m hillock never shadows what's behind it — only terrain taller than ~eye-height above the player occludes. Per-cell marching (not a spoked radial sweep) so there are no gaps; step grows with distance (`LosMaxStepsPerRay`) so a cell's cost is O(1) regardless of radius. Volumetric fog is accumulated along the same march (see below).
- **Bird's-eye (outdoor)** — `MinimapTextures.RevealCircleFogged`. No terrain occlusion (scouting looks straight down over the terrain), just a plain disk attenuated per-cell by the **local** fog density × distance. Cheap, and matches "flying above all terrain."
- **Cut open / underground** — `MinimapCutaway.Reveal`. Per-cell 2D raymarch at the player's **real** eye height (`GameCamera.EYE_HEIGHT`, *not* the generous outdoor eye — else you'd see over 2-block walls); a solid voxel hard-blocks, otherwise fog accumulates. Stops short of the target so a wall doesn't hide its own face. Charts the neighbouring cut levels too where the viewer's own air space reaches them, so a tall room doesn't blank out on its stairs.

**Fog** (`losFogFullBlockMeters`) reads authored per-voxel `WorldState.GetFogWorld` (0–255 painted fog volumes — swamp pools, etc.), *not* the global diurnal haze. **Fog uses up range; it never dims.** The fog a sightline crosses (`fog01 × step / FogFullBlockMeters`, so 1 = a full block) is added to the cell's distance as that share of the radius (`MinimapTextures.FoggedDistance`), and the disk's own falloff is read at the result (`RevealFalloff`). So the soft edge comes in through fog and the reveal only ever falls going outward. Dimming instead left partial values deep inside the disk with full ones beyond them, which the map's reveal noise turns into scattered holes. Ground reveal reads fog one voxel over the ground (`FogSampleHeight`), not along the tilted sightline, where a far target's line passes over fog a nearer one's crosses. Underground reveal reads it at eye height along its march; bird's-eye reads only the cell's own fog × distance.

Marker discovery reads the outdoor mask (`UpdateMarkerDiscovery` → `IsRevealed`), so landmarks occluded by terrain are not auto-sensed.

**View radius (adaptive zoom) tracks the reveal distance.** `Minimap.ComputeRevealRadius` = effective vision range × `revealMultiplier`, where the effective vision range folds in the player's vision stats (`EStat.Vision` — base perception, buffs, gear via `ComposeStat`). That radius drives BOTH the charted map reveal and the zoom, so anything extending the player's sight widens both together. The view radius (zoom) is `Minimap.ComputeVisibleRevealRadiusMeters() × viewRevealMargin`, computed in `Hud.UpdateMinimapViewRadius` and damp-lerped. `ComputeVisibleRevealRadiusMeters` dims the reveal radius by the **global time-of-day sun brightness** (`DaylightFactor01` — `SkyController.CurrentPrimaryIntensity` normalized by `SimData.dayIntensityBase`, with night-vision relief lifting the floor) and caps it by the **local painted fog** at the player (`losFogFullBlockMeters / fog01`, same fog model as the reveal viewshed), then floors it at `minViewRadiusMeters`. **Brightness must come from the global sky, NOT a locally-sampled `GetPerceivedLightWorld` — the local light sample flickers hard as the player walks under forest canopy and popped the zoom** (an earlier version did this and had to be reworked). Fog stays a local sample by design (it only flickers at a swamp-pool edge, which the Hud damp-lerp eases). So the map zooms *in* at night or in fog (out again with night-vision gear, at dawn, or leaving the fog) and *out* with a vision buff, up to "just smaller than the max reveal distance". `indoorZoom` divides the target in indoor mode so corridors read closer. Bird's-eye keeps its wider radius (multiplier is inside `ComputeRevealRadius`).

## Game-north (−X,−Z)

North is the world diagonal **(−X, −Z)** — the direction the isometric camera faces at its default 45° yaw. A world *axis* would read 45° off the screen; this diagonal lands straight up during normal play. Two consumers keep it:

- **HUD minimap** — `map_rotation` = −camera yaw, so the camera's forward is up. The "N" sits in a `Compass` control anchored to the upper-left (local −X = left, −Z = up → their diagonal) that turns with the yaw, so it rides at the **top** of the disk at the default camera. It carries a local −45° rotation to read upright there.
- **World map** (`WorldMapScreen`) — renders north-up via the shader's `map_rotation` uniform (`−π/4`), which spins the world *sampling* (not the Control) so labels/marker text stay upright. The rotated world becomes a diamond, so the view half-extent is widened to the rotated bounding box. `WorldMapScreen.UpdateRegionLabels` and `MapMarkerOverlay` mirror the same rotation (`-map_rotation` on each world offset) so labels and icons track the terrain.

To repoint north, flip these together: the `Compass` `Label` anchor **and** its local `rotation` in `hud.tscn`, and `WorldMapScreen.NorthMapRotation`.

## World map screen: one map per region (`WorldMapScreen`)

A list of separate maps, each with ONE fixed framing. There is no zoom and no pan.

| Entry | Framed on | Overlays |
|---|---|---|
| World Map (always there) | the whole world | region names, the lit campfire alone |
| each DISCOVERED region | the bounding box of its chunk columns | every charted marker |
| each treasure map | its dig spot, the map's own zoom, heading and reveal disc (`TreasureMapTeachable`, copied onto `TreasureMapState`) | the X |

- **It opens on the region the party is in** (`GameClient.GetMapRegion`: underfoot
  if discovered, else the sticky current region), the world map when there is none.
- **The list beside the map** runs World Map, the region the screen opened on, the
  other discovered regions, the treasure maps. A map is shown by PRESSING its button;
  focus only highlights. The old map dissolves, then the new one comes up, through the
  shader's reveal noise (`map_reveal`, `TickMapFade`). Its look is the theme's `MapListButton` / `MapListHeader`.
- **A region FRAMES its map and fades it at the border.** Charted land outside
  it shows for up to `regionFadeMeters` past its chunk columns (the shader's
  `region_mask`), so the way out of a region is on its map.
- **Every map edge is one model** — `noisy_edge` in `rough_noise.gdshaderinc`: a
  0..1 coverage ramp across the edge, cut at each spot's noise threshold with a
  `softness` fade either side. Charted ground, a treasure map's disc, a region's
  border and the fade between maps multiply into ONE coverage before the cut
  (`apply_reveal`), and the panel's torn border (`map_edge_fade`) calls the same
  function. A new edge adds a coverage factor; it never gets its own cut. The charted / uncharted rules are the same
  as everywhere else.
- **`FitView` works in map space** (north-up), where a region's chunks are a
  diamond; `fitMarginPixels` keeps it clear of the edge fade
  (`map_edge_fade.gdshader`, which masks terrain, labels and icons alike through
  `clip_children = Only`).
- **The terrain is drawn at panel size / `chunkPixels` and magnified with a nearest
  filter**, so everything the shader does is in whole chunky pixels. It must be a
  smaller render target, not quantised UVs: every screen-space derivative in the
  shader is then per chunky pixel for free. Labels and icons are panel-scale.
- Every view radius is the PANEL's vertical half-extent. The target overhangs the
  panel by part of a chunky pixel; `PushFraming` corrects for it.
- **Icons above the cut go with the ground** (`MapMarkerOverlay.SetCut`), on the HUD
  minimap as well as here.
- **`MapViewport` needs `own_world_3d`.** Sharing the game's world applies its
  `WorldEnvironment` to the map: tonemapped, and glowing between chunky pixels, so
  black ink comes out grey.
- `CameraDown` toggles the MAP's own surface / cutaway view, which starts on the
  game's and never changes the camera's.

**The edge of charted ground is ragged** (`reveal_noise_*`, off on the HUD minimap).
Each spot gets a noise THRESHOLD and shows once its reveal passes it, softened by
`reveal_noise_softness`, so the edge sits at a different point of the feather from
patch to patch. It is a threshold, not `min(reveal, noise)` or a multiply: either of
those leaves noise on fully charted ground. The feather it breaks up is the reveal's
own (`Minimap.revealInnerFraction`, 0.5 = the outer half of the radius fades). The map
fade (`map_reveal`) scales the reveal before the threshold, so it dissolves the same way.

## HUD minimap: chunky pixels that don't twinkle (`Hud.UpdateMinimap`)

**Turn the sampling, never the control.** The control used to be rotated to the
camera, which tilted every pixel. The map is drawn into a small SubViewport
(`_minimapChunkPixels`) with the rotation in the shader, and `minimap_view.gdshader`
magnifies it and tears it to an ellipse (`noisy_ellipse`, `rough_noise.gdshaderinc`).

- **The target is centered on a grid of its own pixels fixed to the world**, and the
  disc shader slides the result by the remainder in whole screen pixels. Centering it
  on the player instead changes which column each pixel samples as they walk.
- **The zoom moves in steps** (`_minimapZoomStepMeters`): its target drifts all day
  with the light, and any change of scale redraws every pixel.
- The mask is on the view shader, not the map's, so it doesn't slide with it.
- **The ground is foreshortened like the camera's** (`view_stretch`, from the
  camera's authored `pitchDegrees`, scaled by `_minimapForeshortening`): a map pixel
  covers 1/sin(pitch) more ground up the screen than across. The frame widens by
  the same factor, so a circle of ground still fills it, and the marker overlay, the
  "N" and the weather dial all sit on ellipses to match.
- **The parchment and both tears' noise lie on the GROUND** (`minimap_frame.gdshaderinc`,
  shared by the view and parchment shaders): sampled at the map's own pixel
  centres, turned by `map_rotation`, foreshortened by `view_stretch`, and offset by
  the player's ACCUMULATED travel — not their position, or a zoom would slide them.
  The ellipses themselves stay fixed to the screen. The map target's size is kept
  even so its pixel edges are where `map_pixel_center` expects them. The parchment
  mirror-tiles the texture's inside (`border_texels`) so the burnt border never tiles. Uncharted
  ground is transparent on the HUD material, so it shows parchment like the world map.

## Shader sampling rules (`shaders/minimap.gdshader`)

A fragment covering up to about a metre takes ONE `texelFetch`. A bigger one taps
the columns it covers and takes a **vote**: the commonest class (the categories,
poche, void) wins and only its own taps are averaged. A plain average gives colours
the map does not have; a single tap crawls, because `map_rotation` turns the sample
grid 45 degrees against the voxels.

**Never filter the surface texture**: it is packed INDEX data, so averaging
category 1 (Stone) with 3 (Road) yields 2, which is Water.

## Elevation shading: the map's own range, or the player's height

**The world map and region maps have fixed colours** (`elevation_span`): brightness
runs from `elevation_shade_below` at the lowest land of the region (or world) to
`elevation_shade_above` at the highest (`Minimap.ComputeLandHeightRange`), wherever
the player is. Water is left out of the range, so the sea sits at the bottom of it.
A treasure map shades around its dig site. The rest of this section is the HUD
minimap, which has no span:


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

## Blockers are never left to sampling

A wall or a prop is drawn by the pixel its cell's CENTRE falls in, scanned for in
`render_state` (past `BLOCKER_SCAN_MPP`). Every centre is in exactly one pixel, so
none can slip between pixels at any scale. Taps and votes decide the ground only.

## Walls

The only ink on the map is a **wall**: 3 m or more between neighbouring voxels, the
least a body can neither walk nor mantle up. Lower steps are left to the shading.

| Ink | Means |
|---|---|
| `wall_ink` (black) | nothing to climb on this side |
| `climb_ink` (red) | climbable from this side |

- **Climbability is in the tile byte** (`MinimapData.PackTile`): category in the low
  four bits, one bit per side in the high four. The column's TOP voxel speaks for
  the wall below it, the rule `ClimbProbe.TryFindDescent` uses at a lip. The
  cutaway's cells carry the same byte.
- **Where a minified pixel covers both, climbable shows**: a way up is the rarer mark.
- **Rim or face.** A rim is drawn INTO the higher cell, `wall_line_pixels` output
  pixels wide, capped at `wall_line_max_fraction` of a cell. With `wall_face_scale`
  above 0 (the world map), a wall looking down the screen gets a band BELOW its edge
  instead, longer for a taller wall and never under one pixel. It needs
  the rotation in `map_rotation`, or the shader does not know which way is down.
- **The face march crosses cells by their sides, never a corner**, or two walkable
  steps would add up to a wall.
- **Walls and props fade by metres per output pixel** (`wall_fade_*_mpp`), so a very
  large region loses them. The whole-world map turns both off outright
  (`draw_blockers`): it shows ground only.
- **A step against no-content is not a wall**, so the world edge does not ink.
- **Water is measured a metre into it** (`stand_height`), where a body is held, or a
  bank that is a real climb out would read as lower than it is.
- **Gated on the higher cell's reveal**, or ink would chart ground nobody has seen.

## Props that block

The A channel marks the columns a prop stops you walking through, and the shader
paints them the Prop colour.

- **Read off entity DATA, never nodes** (`Minimap.RebuildBlockers`): most of a
  region's props have no node while its map is open. It runs at load, again as the
  world map opens (a few ms: footprints are cached per entity), and per chunk as
  entities stream in. The shapes come from `PropColliderCache`.
- **A column counts where the collider is in the way of a body standing on the mapped
  surface** (`blockerMinHeight`, `blockerHeadroom`), so a cave's props do not mark the
  hill above it and an arch does not block its own gateway. Steppable colliders,
  broken breakables, doors, boats, loot and mobs never count (`IsLastingBlocker`).
- **`PropFootprint` covers a column whose CENTRE the collision contains**; anything
  thinner than a column also marks the columns along its middle (`RasterizeThin`), so
  a trunk or a fence cannot fall between centres.
- **There is nothing to author per prop.** Anything that blocks is drawn, in one colour.

## Crossfade state ping-pong

`Minimap.UpdateStateTransition` — captures the *previous* state into A when the mode or cut level changes, sets B to the new one, and damps `_stateTransition` 0 → 1 over ~0.3s. Reference elevation is the player's eye height in both modes, damp-lerped.

## Reveal cadence

`RevealOnce` runs at most every `RevealIntervalSeconds` (0.1s), when the player has moved, is in bird's-eye, or the mode or cut level changed. The last one matters: the cutaway opens round a player who may be standing still, and each mode charts something different.

## Tuning knobs

Live as `[Export]`s on the `Minimap` node itself, authored in `scenes/subsystems/minimap.tscn` (embedded as a child of `GameClient` in `game.tscn`): the five category colours, `blockerMinHeight`, `blockerHeadroom`, `viewRevealMargin`, `minViewRadiusMeters`, `indoorZoom`, `revealMultiplier`, `revealInnerFraction`, and the "Line of Sight" group (`losEnabled`, `losEyeHeightMeters`, `losForgivenessMeters`, `losMarchStepMeters`, `losFogFullBlockMeters`). `World` references this authored node and calls `Initialize`; it doesn't create it. Material shader parameters (elevation shading, wall ink, mask radius) live on `resources/materials/minimap.tres` for the HUD and on `MapViewport/Surface` in `world_map_screen.tscn` for the world map. The runtime-driven uniforms (`view_radius_meters`, `surface_texture_*`, `world_origin_xz_*`, etc.) are pushed each frame from `Hud.UpdateMinimap` — don't author them in the .tres, the runtime overwrites whatever you set.
