# Wildlife population: rolled mobs and forage slots

Status: agreed design, not built. Branch `wildlife-population`.

## Goal

Every trip into a region should play differently: the player has to stay alert
and improvise. Ground the player picks over should stay picked over for a
while. Two levers:

- **Mobs change where they are, and how many there are, at every rest.**
- **Forage runs down as it is picked and grows back slowly, somewhere nearby.**

Nothing may spawn where the player could not walk to.

## Decisions

| Question | Decision |
|---|---|
| How mobs vary | Re-rolled each rest: positions AND counts (an elite may be missing or doubled). Not K baked layers, not moved per mob, not a fixed count per region. |
| Where the roll runs | In the sim, per chunk, the first time the chunk loads after a rest. Chunks will stream, so a chunk's population depends on that chunk's own blob and nothing else. |
| Who says what lives where | Painted per COLUMN, as today: the painter's Mobs layer (and a passage's own set under the cutaway); the generator's zone lists. Not `HabitatData`, which is per chunk: too coarse to follow a plateau's edge or pick out a small island. |
| Painter mob preview | Need not be exact |
| Painted density | 0–300%; 100% is the row's authored rate |
| Reachability | Baked flood. Counts as reachable: the start and anything one-way below it (reach there, not there-and-back). Climbing and mantling allowed; water never blocks (the player swims). |
| Props | Included, with footprints grown by the player's radius so gaps the player can't fit through close |
| Breakable props | Walls (never spawn where you must smash to get in) |
| Doors, trapdoors, bomb walls | Open (the player can get through) |
| Areas the flood misses | An authored reach-seed marker |

## Design

### 1. What lives where: the lists stay where they are

A scatter set (`world_authoring/spawn_scatters/`) or a generator zone list goes
on naming everything that turns up in a place: creatures, forage, props, traps,
berry bushes, drips. **The row's entry type decides when it is placed**, not
which list it is in:

| Entry | Placed |
|---|---|
| creature (`CreatureSpawnEntry` and subclasses) | rolled at runtime, every rest (section 4) |
| forage (`ForageSpawnEntry`) | a runtime slot (section 5) |
| anything else | baked, exactly as today |

So no list is split or moved, and painting stays per column: a set follows a
plateau's edge or covers one small island, and a passage keeps its own set under
the cutaway. Each spot (section 2) records the set that covers it, through a
world-level table of sets (`WorldState.SpawnSets`, recorded by path in the
`.hike` header like zones and habitats). A painted world fills it from its
ledgered Mobs palette, a generated one from its zone lists.

### 2. What the bake writes: a list of reachable spots per chunk

A new pass, run after every prop is placed, in the producers' main-thread
epilogue (where `ClimbLedgeStamper` already runs, because `PropColliderCache`
instantiates scenes):

1. **Footprints.** Every prop's Solid colliders from `PropColliderCache`, put
   through `PathBlockerRasterizer.RasterizeShape` grown by the player's capsule
   radius. Breakables count; doors, trapdoors and bomb walls don't.
   (`ClimbLedgeStamper.CollectBlockedCells` is the existing ungrown version.)
2. **Standable cells.** The voxel half of `WalkabilityGrid.SampleColumn`,
   factored out so the bake and the runtime nav share one standability test.
3. **Flood** from the world spawn, every bed and tent, and every reach seed,
   with the player's rules (`TraversalRule.Classify` on the player's profile:
   stride, mantle, deliberate drops; climbable faces; swimming). Use
   `ChunkGrid` packed indices: it is a whole-world pass.
4. **Store each chunk's reachable spots** in its blob: position, flags (water,
   deep water, under rock, shore), headroom, set, level and density. Set, level
   and density are resolved at bake from what each producer knows (the
   painter's Mobs layer, passages, danger field and painted density; the
   generator's zone lists and bands), so the runtime needs no raster.

A chunk the flood never reached stores an empty list and spawns nothing.

### 3. Reach seed

An invisible bake-only marker (`ReachSeedSpawnEntry`, one file under
`world_authoring/spawn_entries/markers/`), placeable in the painter and in
scenes, so a sealed vault scene carries its own. It adds a flood start where it
stands and floods with the same rules, so it covers exactly the area it is in.
The bake drops it before writing the `.hike`; nothing at runtime sees it.

- A seed that is not on a standable surface is refused (a `Refusal()` in
  `worldmap_check` and every bake).
- A seed whose area was already reachable without it is a warning, reported
  only when certain.

### 4. The runtime roller and rest epochs

- **The epoch** counts rests. It is on `SimState` and in the save.
- **Populating a chunk:** on load, if the chunk's populated epoch is older than
  the current one, delete its rolled mobs and roll again. For each spot and
  each creature row of the spot's set whose bands match its flags:
  `AreaRoll(hash(RunSeed, epoch, chunk, spot, row), squareMetersPerSpawn, density)`.
  Then check the mob's own body against the spot (a water-only mob needs deep
  water, a large one needs headroom) and the chunk's already-spawned props
  against the spot (`PathBlockerGrid`).
- **Groups** place their members only on spots in the anchor's chunk.
- **Rolled mobs are flagged and never saved.** A load reproduces them from the
  same seed, like the day's weather (`DailyRandom`).
- **`ResetSpawns`** advances the epoch and re-rolls the loaded chunks behind
  the rest's black screen. It no longer walks every stored mob in the world.
- **Taming promotes a rolled mob** to an ordinary persistent one, or the next
  rest deletes it.
- **A rolled nest** is not saved, so its brood refills every rest.
- **`respawnsOnRest`** has no meaning for a rolled mob. It stays for placements
  only; `spawn_check` flags a scatter-list row that sets it.

### 5. Forage slots (phase 4)

Each chunk has a fixed number of slots per forage row (from the same density
math, rolled without the epoch). A slot's item stands at
`spot = hash(chunk, row, slot, ReadyAtClock)`, chosen from the chunk's
reachable spots, skipping spots another ready slot holds.

- Never picked: `ReadyAtClock = 0`; it stands at the same spot every load, and
  nothing is stored.
- Picked: `ReadyAtClock = now + regrowDays × spread` (a fraction of a day, not
  snapped to sunrise). When it comes back, the hash lands somewhere else in the
  chunk.
- Only touched slots are stored, as a sparse table in the save.
- A slot that becomes ready in a loaded chunk shows only off-screen, or at the
  chunk's next load.
- A chunk's supply never rises above its own capacity, and picking one chunk
  never feeds another.
- Hand-placed forage (painter placements) keeps its stored
  `ForageSpawnerSimState` anchor. Berry bushes stay where they are and get only
  the gradual deadline.

### 6. What stays baked

Painter hand placements, NPCs, POI camps and groups, generator fixtures,
nests placed by hand, placed-dead bodies, props, traps, chests and ambient
scatter.

## What goes away

- The code that bakes creature and forage rows as entities (the rows stay)
- Stored scattered mobs and scattered forage anchors in the `.hike`
- The world-wide mob walk in `ResetSpawns`

## Phases

Each phase ships on its own.

1. **Spot lists.** The bake writes every standable cell as a spot (no flood
   yet), with set, level and density, and the world's set table.
   `WorldFile` version bump.
2. **Roller and epochs.** Delete baked scattered mobs; add `spawn_roll_check`,
   which rolls N epochs over sample chunks and prints counts per row and every
   rejected spot. `SAVE_VERSION` bump. Mobs now move at every rest.
3. **Reachability.** Grown prop footprints, the flood, reach seeds, the painter
   overlay of unreachable ground (seeded areas in their own colour), and the
   `worldmap_check` reports.
4. **Forage slots.**
5. **Painting density** (after phase 2, when the exact mob preview no longer
   matters). See below.

Every phase needs a rebake of the painted world and drops dev saves.

## Painting density

The Mobs tool already stores a density per column (and per passage), but it is
hard to see and hard to lower. Changes, all inside `MobTool` / `MobView`:

- **Range 0–300%.** A row's authored `squareMetersPerSpawn` is the ordinary
  density (100%); a small infested section can go to 3×. R/F steps by 10%, and a
  new stroke defaults to 100%.
- **A density mode** that changes density only and keeps the set: LMB moves it
  toward the R/F target, RMB lowers it. The set mode keeps its "a stroke only
  raises" rule.
- **A density view:** the set's colour, brighter where denser, in place of the
  per-mob dots.
- **Alt+click** samples a column's set and density.

**This changes what a stored density byte means**, so it is a `layers.bin`
version bump. A painted document is authored data, not a cache: convert the
existing documents once (the column G channel and the passage's 4-bit density
rescale to the new range), then delete the converter, as the eight `.hikescene`
files were converted. `worldmap_check`'s "preview == bake" rule for mobs is
retired with the exact preview.

## Left out on purpose

Add only if play shows the need:

- forage turning over on its own when nobody picks it (`lifespanDays`)
- harvest pressure (regrow slowing where it is picked hard)
- an "open ground around the spot" margin
- a hand-placed no-spawn marker (the painter's no-spawn areas cover it)
- per-forage regrow spread (one global spread to start)

## Authoring guideline

A region's identity comes from what is AUTHORED there: camps, nests, POI
encounters, named NPCs. Rolled wildlife is the background that changes. If
every creature in a place is random, the place reads as generic.
