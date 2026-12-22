# Wildlife population: rolled mobs and forage slots

Status: built — spot lists, roller and epochs, forage slots, painted density. The reachability flood (phase 3) was built and then removed. Branch `wildlife-population`.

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
| Where a spot may be | Ground the player's body can stand on (no steep slopes), not under a prop. Whether the player can GET there is authoring: no reachability flood (built, then removed 2026-12-22 — it dropped whole cliff-locked areas that flying mobs should use, and a reach-seed marker was the cost of fixing that). |
| Props | A spot under a solid prop's collider, grown by the player's radius, is dropped; breakables count, doors, trapdoors and bomb walls don't |
| Spawn groups | Rolled when every member rolls (a pack); a group holding anything else (a camp's chest, a campfire) stays baked whole |

## Design

### 1. What lives where: the lists stay where they are

A scatter set (`world_authoring/spawn_scatters/`) or a generator zone list goes
on naming everything that turns up in a place: creatures, forage, props, traps,
berry bushes, drips. **The row's entry type decides when it is placed**, not
which list it is in:

| Entry | Placed |
|---|---|
| mob (`MobSpawnEntry`) | rolled at runtime, every rest (section 4) |
| group (`SpawnGroupData`) whose members all roll | rolled, as one |
| forage (`ForageSpawnEntry`, `BuriedSpotSpawnEntry`: an `IForageEntry`) | a runtime slot (section 5) |
| anything else, including a named NPC and a group with any baked member | baked, exactly as today |

A rolled thing is never saved and comes back every rest, so only what survives
that can roll. A chest would refill every night (a farm), a camp station would
belong to no campsite, a boat could be ridden away and vanish. `spawn_check`
notes each group that stays baked and the member that keeps it there
(`SpawnSpotPass.IsRolledEntry` / `BakedMemberOf`).

So no list is split or moved, and painting stays per column: a set follows a
plateau's edge or covers one small island, and a passage keeps its own set under
the cutaway. Each spot (section 2) records the set that covers it, through a
world-level table of sets (`WorldState.SpawnSets`, recorded by path in the
`.hike` header like zones and habitats). A painted world fills it from its
ledgered Mobs palette, a generated one from its zone lists.

### 2. What the bake writes: a list of spots per chunk

1. **Standable cells** (`SpawnSpotPass.Build`, in `WorldFinish.Finish`): every
   cell the reference body (`WorldFinishData.spawnBody`, the player) can stand
   in, by the voxel half of `WalkabilityGrid.SampleColumn`, so nothing is placed
   on a slope the player could not stand on. Each stores position, band (dry,
   shore, water, deep water), under rock, headroom, set, level and density. Set,
   level and density are resolved at bake from what each producer knows (the
   painter's Mobs layer, passages, danger field and painted density; the
   generator's zone lists and bands), so the runtime needs no raster.
2. **Under props** (`SpawnSpotPass.DropUnderProps`), in the producers'
   main-thread epilogue once every entity is placed (`PropColliderCache`
   instantiates scenes): every solid prop collider's footprint, grown by the
   player's radius, over the body's height. Doors, trapdoors and bomb walls are
   passages and do not count.

Spots in a pocket the player cannot walk to are kept: paint them out, or leave
them for creatures that fly in.

### 4. The runtime roller and rest epochs

- **The epoch** counts rests (`SimState.RestEpoch`, in the save header).
- **Populating a chunk** (`Sim.RollChunkWildlife`, at the top of the chunk's
  entity load): if the chunk was last rolled for an older epoch, drop its
  rolled entities and roll again (`WildlifeRoll`). For each spot and each
  rolled row of the spot's set whose bands match:
  `hash(RunSeed, epoch, chunk, spot, row) × squareMetersPerSpawn < density`,
  the same one-square-metre area chance both bakes roll. The row then spawns
  through its ordinary `TrySpawn`, so the entry's own gates (flat footing,
  spacing, the body fitting the column) still decide. Later loads in the same
  epoch keep what was rolled, kills and wanderers included.
- **Groups** scatter their members through a `SpawnContext` answered off the
  chunk's spots: only spots in the anchor's chunk, on the anchor's side of the
  waterline, within a few voxels of its height.
- **Nothing rolls within `spawnMinDistanceFromPlayer` of home**, where the
  party wakes.
- **Rolled entities are tagged (`EntitySimState.Rolled`) and never written**
  by `EntitySerializer`, so neither a save nor a `.hike` holds them, and the
  save's chunk diff never sees them. A save is taken at a wake, right after a
  rest re-rolled, so a load reproduces exactly that population.
- **`ResetSpawns`** advances the epoch; its reload of the resident chunks
  re-rolls them behind the rest's black screen. It still walks every stored
  mob, but only for placed ones; rolled ones are left for their chunk's next
  load.
- **Taming promotes a rolled mob** to an ordinary persistent one, or the next
  rest deletes it.
- **A rolled nest** is not saved, so its brood refills every rest.
- **`respawnsOnRest`** has no meaning for a rolled mob. It stays for placements
  only; `spawn_check` fails a scatter-list row whose mob turns it off.
- **`spawn_roll_check [epochs]`** (console, needs a running world) dry-rolls
  every chunk for the next N epochs and prints the average per epoch of each
  species, the hits the entries' own gates refused, and the resident count.

### 5. Forage slots (phase 4)

A forage row is a row whose entry is an `IForageEntry`: `ForageSpawnEntry`
(mushrooms, shells) and `BuriedSpotSpawnEntry` (carrots). Neither bake places
them any more (`SpawnSpotPass.IsRuntimePlacedEntry`); the sim places them from
the chunk's spots in `WildlifeRoll.PlaceForage`, on every chunk load.

- **A slot is a forage row's area roll on one spot**, seeded by the run and the
  chunk but never the epoch, so a chunk's supply is fixed. Its key is
  `ForageSlotKey(chunk, spot, row)`, which a save can rely on because a save is
  bound to one bake.
- **Never taken: no entry, and it stands on its own spot.** Nothing is stored,
  and the untouched world looks the same at every load.
- **Taken** (picked, or dug — `Sim.TakeForageSlot`): `SimState.ForageReadyAt[key]`
  becomes `now + regrowDays × (1 ± SimData.forageRegrowSpread)`, not snapped to
  sunrise. The table is in the save header and is never trimmed.
- **Regrown:** it stands on a spot picked off the slot and its ready time,
  weighted by painted density, from the chunk's spots of its own set that its
  row can use and no other slot holds. A refusal (a carrot needs flat ground)
  tries another spot, up to 8. It may land on its old spot again.
- **It appears at the next chunk load**, or after a rest (which re-streams the
  resident chunks), never in view. The spawner of a taken slot is parked, so it
  never re-presents in place.
- A chunk's supply never rises above its own capacity, and picking one chunk
  never feeds another.
- **A slot's entity is Rolled**, so it is never saved and step 3 of
  `ResetSpawns` leaves it alone. `Sim._forageSlotOf` maps each one back to its
  slot.
- **Hand-placed forage keeps its `ForageSpawnerSimState`** and regrows in place;
  hand-placed buried spots stay dug. Berry bushes stay where they are. Both
  regrow gradually (`Sim.ForageRegrowAt`), and only forges and fountains keep
  the sunrise reset.
- `spawn_roll_check` also prints the forage standing now, per item, and how
  many slots have ever been taken.

### 6. What stays baked

Painter hand placements, NPCs, POI camps, groups with a baked member, generator fixtures,
nests placed by hand, placed-dead bodies, props, traps, chests and ambient
scatter.

## What goes away

- The code that bakes creature and forage rows as entities (the rows stay)
- Stored scattered mobs and scattered forage anchors in the `.hike`
- The world-wide mob walk in `ResetSpawns`

## Phases

Each phase ships on its own.

1. **Spot lists.** The bake writes every standable cell as a spot, with set,
   level and density, and the world's set table.
   `WorldFile` version bump.
2. **Roller and epochs.** Delete baked scattered mobs; add `spawn_roll_check`,
   which rolls N epochs over sample chunks and prints counts per row and every
   rejected spot. `SAVE_VERSION` bump. Mobs now move at every rest.
3. **Reachability.** Built, then removed: the flood, reach seeds and the
   painter's reach overlay are gone; only the drop of spots under props stayed.
   `WORLDGEN_VERSION` 144.
4. **Forage slots.** *Built.* `WORLDGEN_VERSION` 143, `SAVE_VERSION` 91.
5. **Painting density.** *Built.* `layers.bin` v3; antica and test_world
   converted.

Every phase needs a rebake of the painted world and drops dev saves.

## Painting density

*Built.* All inside `MobTool` / `MobView`, plus the encoding accessors on
`WorldMapState` (`MobSlotAt`, `MobDensityAt`, `SetMobCell`, `MobSlotOnFloor`).

- **Range 0–300%** (`WorldMapState.MaxMobDensity`). A row's authored
  `squareMetersPerSpawn` is 100%. R/F steps by 10%; a new session starts at 100%.
  The column layer's G byte spans the range (100% is 85, the same unit as
  `SpawnSpot.Density`); a passage's 4-bit step moves in 20%.
- **Density mode (X)** changes density only and keeps the set: LMB airbrushes
  toward the R/F target, RMB toward nothing, both by brush weight. A column with
  no set is untouched; one lowered to 0% keeps its set, so raising it again finds
  it. Bucket fill in this mode sets the region's density and keeps its set. Set
  mode keeps its "a stroke only raises" rule.
- **Density view:** each painted column is washed in its set's colour —
  `mobDensityMix` at 100%, rising to `mobDensityMaxMix` and lightened by
  `mobDensityLighten` at 300% (`WorldMapInkData`) — the selected set full and the
  others scaled by `mobDensityDimFactor`. The per-mob dots, `PreviewMobAt` and
  `worldmap_check`'s "previewing a spawn" count are gone, with no view left that
  drew them.
- **Alt+click** samples the set and density on the floor the map shows.

The conversion rescaled the column G channel and the passage step once
(`layers.bin` v2 → v3) and the converter was deleted. A document still at v2 is
refused by name; reconvert it from commit history if one turns up.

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
