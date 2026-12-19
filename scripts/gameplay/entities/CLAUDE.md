# Waterfalls (`scripts/gameplay/entities/Waterfall*.cs`, `shaders/waterfall.gdshader`)


A cascade's drop is **air** in the voxel grid and stays air (standing water there floated the player back up it), so the fall is drawn by an entity instead.

**The upper pool's face beside the drop is a one-sided wall** (`WaterWallMesher`, layer `WaterWall`). A body's waterline is the top of the column its feet are in, so crossing into the upper pool from the air side floated it up the fall, aided by the swim step-up wherever the pool's bed sat at the lower waterline. The wall faces out of the water: going over a fall passes through its back, climbing one is a mantle. It is built on EVERY water face that borders open air, which in practice is exactly the lips — the finder's rule seen from the other side.

**Where the falls are is read off the FINISHED VOXELS, under one rule** (`WaterfallFinder`, called by `WorldFinish.PlaceWaterfalls`): wherever a water voxel sits beside an air voxel, the topmost air voxel of that air span with water beside it is a **lip**, and the sheet runs from there down to the floor of the span. Lips group 8-connected and by the level they pour from — a five-wide sheet is one cascade wanting one effect, an outside corner turns through a diagonal so its two perpendicular strips must reach the same entity, and two pools at different heights spilling past each other stay two falls. Nothing shorter than the smallest authored tier becomes an entity. There were two derivations of this before, neither reading the world: worldgen walked a scratch water surface down its own staircase and the map painter tested its painted height/water layers, so each saw only the falls its own pass had a notion of and neither saw one made by a carve, a stamped scene or a hand edit. That is the whole reason falls went missing.

**The sheet is a jet swept off that edge, not the water that would stand in the drop.** `WaterfallMeshBuilder` traces the ballistic profile from an authored exit SPEED (`pourSpeed`) — the water leaves horizontally and gravity bends it over, so the throw at the foot is `v·√(2·drop/g)` and GROWS with the drop; it lands `landingDepth` inside the pool below, and closes the wedge between two perpendicular strips fed by the same pool column with a quarter-turn corner skirt. Skinning the voxel columns the fall passes through was tried first and is wrong twice over: those columns are a *staircase* walked out from the lip, so they draw a slab of standing water reaching out over the terrain, notched wherever the staircase stepped — and their top faces lay flat water on the rock shoulders beside the drop. Samples are bunched toward the lip (`shoulderBias`): the profile's tangent is horizontal at the very top, and evenly spaced ones put the first polygon past the turn, so the sheet reads as leaving the pool at an angle. The reach was authored as a flat distance in metres first, which inverts the physics: every fall threw its water the same distance out whatever its height, so a 1 m weir arced as far off its lip as a 12 m cascade and read as a chute.

**Both waters run the SAME shading code**, not parallel copies: `shaders/water_shading.gdshaderinc` owns the lightmap + cloud-shadow + block-light globals, the per-zone colour, `water_light` / `water_compose` / `water_adapt`, and `voxel_water` and `waterfall` both call it. It was written as a parallel copy first and drifted immediately — the copy's missing reflection term alone stopped the top of a fall reading as water. **A fall then lerps between the two behaviours by the Y of its own normal** (`surfaceness`): thickness, reflection, foam, face shade and which side the lightmap is read from are all one blend on it, so the shoulder rolling off the lip IS the pool surface and becomes a falling sheet exactly as the geometry turns. Two things the fall still handles itself:
- **Thickness.** A pool reads its depth off the depth buffer; a curtain in open air would measure the far side of the valley. So thickness is authored per tier scene (`Waterfall._sheetThickness`), modulated by the flow streaks (thin streaks are the gaps you see through) and multiplied up by `surface_thickness_scale` where the sheet is still acting as a surface.
- **Where the light is sampled.** A pool reads the lightmap half a voxel BACK, inside its own cell. A sheet must read FORWARD into the air it hangs in — backwards is the cliff, and the sample comes back black.
- **Sparkle.** Falling water tears into droplets rather than presenting one surface, so per-pixel jitter is added to the reflection normal — one independent value per snapped cell (sampling `vnoise` on integer coordinates lands on its lattice, so the interpolation weights vanish and the raw hash comes back, which is what separates glitter from a wobble). It rides on the up-tilted normal below, never the raw one, or it re-triggers the cloud-plane degeneracy.
- **Which normal the reflection is taken off.** NOT the sheet's own: the geometry swings from flat-up to vertical within a few centimetres of the lip, so a ray reflected off it sweeps through the horizon in a handful of pixels — and `sample_sky` projects clouds onto their plane at `t = (altitude − y)/max(dir.y, 0.05)`, so the sample point runs away by hundreds of metres per pixel and the cloud texture comes back as crawling speckle over the top of every fall. The reflection normal is lerped to +Y by `surfaceness`, so wherever the term has weight the shoulder reflects as the pool it continues.

**The cutaway is decided at the LANDING, not at the entity's origin.** `GameClient` hides a whole entity node once its `GlobalPosition` is above the clip height, which assumes the origin sits at the bottom of what it draws — and a waterfall's node is on its *lip*, because that is the chunk it files into. So a fall whose top poked above the cut vanished entirely, taking the part still under the ceiling with it. `Waterfall` implements `IClipAnchored` and names its base instead; the sheet itself was always cutting correctly per fragment in-shader. (Residual: in the straddling case the lip spray `Fx` draws above the cut, since particles carry no clip of their own.)

**The fall BLENDS; the pool composites by hand — and mixing that up is a real bug.** `voxel_water` samples `screen_tex` to get the ground under it, which works because the ground is opaque. The cascade cannot do the same: **Godot captures the screen copy once, before the transparent pass**, so a transparent object never sees another transparent object in it *whatever their render priorities say*. The pool is transparent (priority -3), so the sheet's `behind` sample returned the opaque scene behind the pool — bare rock — and a fall hanging in front of bright water drew the grey cliff over it. No ordering fixes that, because the copy predates both draws. The sheet therefore uses `blend_premul_alpha` and lets the hardware blend read the real framebuffer, emitting its own light in `ALBEDO` and putting only "how much of the background is hidden" in `ALPHA` — which is exactly the split `water_compose` already returns. The costs are explicit: screen-space refraction is impossible (it needs the copy), and alpha is scalar, so the tint absorption would give the background is lost.

**Extinction through the sheet is TWO terms, and only one of them is the pool's.** `water_absorption` is clear water swallowing light wavelength by wavelength, and it is *slow* — SkyController derives it at ~0.08/m, so a one-metre sheet stops about 8% of what is behind it and no authored thickness reaches opaque (that would take tens of metres). What makes a real fall opaque is the AIR in it: a bubble cloud scattering strongly and with no colour preference, which is why whitewater is white and not blue. So the falling half adds a second, grey `aeration_density` term. Miss this and the curtain is a ~95% transparent window onto whatever is behind it, every gap opened in the streaks comes back dark, and no amount of tuning the streaks or the foam fixes it because the water is barely optically present. Its counterweight is `falling_ambient` and it is not optional: making the sheet opaque takes away the background it was borrowing brightness from, so a fall in shadow gets *darker* the more solid it becomes, and `WATER_MIN_AMBIENT` is 0.

**The fall is TWO layers of water, composited as optical depth** — a front veil and a denser, slower back curtain starting `back_start_depth` below the lip, whose thicknesses ADD because two layers of water along one ray is one longer path through water. This is what lets the streaks be genuinely gappy: a gap in a single sheet exposes the shadowed rock behind it, so every notch of extra noise made the fall darker, whereas a gap in the front layer now exposes more water. Real geometry cannot do it here — the sheet is `depth_draw_never` and composites by hand against `screen_tex`, which Godot captures BEFORE the object sampling it, so a second surface only shows through the front's gaps as a separate draw at a lower priority (a second full-screen copy, plus another slot in the `-3/-2/-1/0` band); both layers in one mesh and the front's gaps still sample the cliff.

**Whitewater on the falling half is a FLECK field, not a gradient**, built the way shoreline surf is: the sheet position is snapped to a pixel grid *before* the noise is read and cut with a narrow threshold band, so a speck is opaque whitewater or it is absent. How much foam a fragment carries — the tier's `foam`, the plunge ramp boiling on the churn, break-up along the streak ropes — pulls that threshold DOWN rather than scaling the result, so a quiet fall gets *fewer* specks instead of greyer ones. Two things it must not be: the noise cell is deliberately anisotropic (a fleck is a vertical dash of falling water, and an isotropic cell fine enough to read as a speck decorrelates every frame at `flow_speed` and strobes like static), and the thresholds are calibrated against the field's measured distribution — `vnoise` is bell-shaped about 0.5, not uniform, so a threshold picked as though it were flat lands almost entirely on or off. Flecks also thicken the sheet under themselves (`fleck_opacity_boost`): aerated water hides what is behind it, and without that the specks hover over a curtain you can still see straight through.

**The shoreline surf is shared too** (`water_shore_foam`), and it has to be: the shoulder is drawn OVER the pool's last half-metre, so a band the pool paints and the sheet does not reads as a hole punched in the surf exactly at the lip. Each caller supplies only how its own water is running out — a pool measures that off its depth; the shoulder is water about to leave the ground and passes full shallowness. It lived in `voxel_water`, and that hole is what it cost.

**Each tier is a SCENE; code builds only the geometry.** `SimData.waterfalls` (a `WaterfallData`) holds four `WaterfallTierData` tiers picked by fall height, and a tier is just its `minFallHeight` plus a `scene` rooted on `Waterfall`. The tier scenes (`scenes/interactives/waterfalls/waterfall_<tier>.tscn`) inherit `waterfall.tscn`, which authors the sheet `MeshInstance3D` and its two materials, the `Ambience` player, the spray scenes and spacing, and the `Drink` interactive with its box; a tier overrides only its sound, base spray, sheet thickness and foam. At spawn `Waterfall.Build` sets the mesh, places the spray, the ambience and the drink on the landing line, and sizes the drink box (its `BoxShape3D` is `resource_local_to_scene`, or every fall would resize one shared shape). Falls are FOUND, not placed, so the scene comes from the tier at spawn and nothing about how a fall looks reaches the `.hike`; anything to add to every fall (a `MapMarker`, a `Discoverable`) is a child authored in the base scene. **What the BAKE reads stays on `WaterfallData`** — the sheet geometry (`pourSpeed`, `landingDepth`, …, which place the pool) and the drink's `drinkActions` / `drinkEffects` (a campsite near a drinkable fall `HasWater`) — so `WorldFinish` never instances a scene to answer a question. Spray emitters are **spaced** along the lip and landing lines rather than counted, so a one-column trickle gets one plume and a wide curtain mists along its whole width. A fall shorter than the first tier's `minFallHeight` draws nothing, and that threshold is the ONLY thing deciding how small a drop is worth drawing — the finder reports every lip it sees. The floor is 1 m (the `Rapids` tier): a one-voxel weir in a river is visible from the ground and reads as broken without a sheet, so "too small to be a waterfall" is not the same as "too small to draw".

**A fall's plunge pool is drinkable** (`WaterfallDrink`, a child of `Waterfall`). It is a child rather than the `Waterfall` itself because an interactive is ranged, light-gated (`IInteractive.CanSee`) and prompted from its own origin, and the fall's origin is on the lip. What drinking does is game-wide on `WaterfallData` (`drinkActions`, `drinkEffects`); how far the box reaches and where the prompt floats are on the scene's `WaterfallDrink`. With no drink authored the node is freed at spawn. Its effect is the well's own file (`fountain_effects/quench_thirst.tres`), so the two quench alike. `tp_waterfall` / `setup waterfall_drink` reach the nearest one.

# Breakables (`Destructible.cs`, `BreakState.cs`)

**A breakable scene is two branches: `Intact` (model, movement collider,
HurtBox, any light) and `Rubble`.** `Destructible` names both, plus its HurtBox,
and the root names the `Destructible` (`IBreakableEntity`). On spawn
`Sim.RegisterEntity` binds it FIRST — before `OnSpawned` and before path blockers
are rasterized — and the binding frees whichever branch the state doesn't show,
so a broken crystal never lights its lamp and rubble blocks nothing unless its
own branch carries a Solid collider. Rubble meshes that only want a material
swap use `MeshAutoCollider` with `collide = false`.

**Anything outside both branches survives the break.** The berry bush keeps its
leaves and collider at the root and puts only its berries, HurtBox and pick
prompt under `Intact`, with no `Rubble` at all — broken, it is a bare bush you
still bump into. Moving a node under `Intact` moves its relative `NodePath`s one
level deeper (`".."` becomes `"../.."`).

**Breaking re-spawns the entity** (`Sim.RespawnEntity`, deferred out of the
physics flush) instead of toggling it in place, so the moment of breaking and a
later reload build exactly the same thing. `Destroyed` fires only at the real
break, never on a spawn that is already broken — hang one-shot payloads on it
(the berry bush's fruit, the exploding barrel's blast).

**Restore deadlines are stored, the schedule is not.** `BreakState` keeps
`RestsLeft` (counted down by `Sim.ResetSpawns`) and `RestoreAtClock`; the
authored `ERestoreSchedule` is resolved into them at the break, so an unloaded
breakable restores without its scene ever loading, and the enum never reaches a
wire format. A clock deadline is applied when the entity next materializes —
rubble the player is looking at stays rubble until its chunk reloads.
`Never` with no rubble authored removes the entity outright (`Sim.DestroyEntity`).

**Wire format:** a prop's break flag is the byte that used to be its
always-false legacy `PickedUp` flag, so every older stamped scene reads as
standing; the restore deadlines follow only while broken.


# Bomb walls (`BombWall.cs`, `BombWallSimState.cs`, `BombWallSpawnEntry.cs`)

**A bomb wall MARKS rock the world already has; it never adds any.** Its
placement picks cells (`BombWallSpawnEntry.cells`, placement-frame offsets turned
by the facing); the state's stamp (`IVoxelStamper`) dresses their open faces in
the entry's `crackSurface` overlay while standing and clears them to Air once
broken. Breaking is permanent, so nothing remembers what the rock was — and the
broken state stays filed with no node (`ShouldSpawn`), because it is what
re-clears the cells when a save loads over the world file's standing rock
(`SaveFile.ReconcileStamps`, which re-meshes and restamps lips since it runs
after the world is meshed).

**Breaking is a DPS race, not a hit count.** `BombWall` keeps a health pool that
regenerates (`_regenPerSecond`, evaluated lazily off `Sim.GameTimeMs` — no
per-frame tick) and scales incoming health damage by `_damageTaken`, every
matching `TagModifier` multiplied in. Unlike a creature's resistances (where
Blunt scales armour chip), a wall applies them to health for ANY tag — it has
no armour. Authored: Blunt ×3, Explosive ×3, so a bomb (Blunt AND Explosive) is
×9. A weapon whose sustained damage stays under the regen never gets through.
`EHitTag.Explosive` exists for this: no other combination identified a blast.

**Each open side gets its OWN hurtbox, aimed at a sight point in the air.**
Blasts and melee test line of sight to `HurtBox.Center` (the first shape), and
the terrain mesh smooths a voxel face into a slope that bulges past it — so a
target on the face reads as behind rock from every angle, and one hurtbox over
every side is shadowed by the wall from whichever side its first shape is not
on. So: one hurtbox per face direction, first shape a small sphere
`_sightPointDistance` out from the middle of that face, then the face slabs.
Copies are taken from the EMPTY template — a duplicate carries its children, and
that bug aimed every side around one corner. One blow overlapping two sides at a
corner counts once (per physics frame).

**Breaking redoes what a world build would** (`Sim.BreakBombWall`): relight +
walkability invalidation (`Sim.OnVoxelsChanged`, which every runtime voxel write
now goes through — `SharedWalkabilityCache.InvalidateChunk` had no caller
before, so door toggles never reached mob nav), the mantle lips around the hole,
and a re-mesh of the chunks and their neighbours. It raises `EEntityEvent.Break`
for placement hooks. Derived channels baked by `WorldFinish` (fog, `EnvTag`,
`Interiorness`) are NOT redone — a breach into a sealed room keeps reading as
inside until a rebake.

`spawn_bomb_wall <entry> [w] [h] [depth]` marks the face in front of the player
(transient, like `spawn_mob`); `setup bomb_wall` adds a mace, a saber and bombs.
