# Spawn Entries & Lists (`scripts/data/spawn/`, `resources/data/world_authoring/spawn_entries/`)


**What a thing is and how a list uses it are separate resources.** A
`SpawnEntryData` (`MobSpawnEntry`, `ForageSpawnEntry`, `ChestSpawnEntry`, …) is a
SHARED asset in `resources/data/world_authoring/spawn_entries/` holding only what is true of the
thing wherever it appears — its species or item, its scene, its placement
gates. A **row** names one of those and adds what THIS container says about it,
so a zone's entity list reads as a list of named files with a number each:

| Row type | Container | Adds |
|---|---|---|
| `SpawnRow` (base) | — | `entry`, `spawnConditions`, `initialBehavior` + `initialBehaviorChance` |
| `SpawnListRow` | `SpawnListData.rows` | `squareMetersPerSpawn` (per-column area rate), `bands` (which columns it rolls on) |
| `SpawnGroupRow` | `SpawnGroupData.rows` | `countMin`/`countMax`, `placeAtAnchor` |

The two containers ask different questions — a list wants a rate per area, a
cluster wants a count and a position within itself — and neither can act on the
other's answer, so they are separate types. One shared row type carrying all of
it put three dead fields on every list row, and a field that cannot affect its
container is worse than a missing one: it invites tuning that does nothing.

- **Per-container values must not migrate onto the entry.** They genuinely differ
  per list, which is the whole reason for the split: the mountain goblin is
  night-only on the surface and any-time in a cave, and a camp holds 2–3 of a
  goblin the surface scan places one of. Authored the other way round, each list
  had to embed its own copy of every entry and one well was re-authored in three
  files. `spawnConditions` is on the shared base because it is the one question
  BOTH containers ask.
- **A population rule is a per-container value too**: which behaviour a row's
  mobs start in and what fraction of them do (`initialBehavior` /
  `initialBehaviorChance`, "a quarter of these goblins wander"). On the entry, the
  pair forced four `goblin_*_torchbearer_camp` files that were the plain
  torchbearers minus a wander. `MobSpawnEntry.initialBehavior` survives only as
  what ONE individual starts in — set on a painter placement's fork, never on a
  shared file — and wins outright when set.
- **Where a row spawns relative to water is its `bands`** (`ESpawnBand`: Dry,
  Shore, Submerged; default Dry + Shore = "anywhere on land"). One list covers a
  whole place, water included: a goblin roams the beach and the woods, a mushroom
  only the woods, a shell only the beach, a lurker only the water. Each producer
  classifies a column with the SAME test that stamps its shore terrain
  (`WorldGen.IsShoreColumn`, `WorldMapState.IsShoreAt`), so a beach's sand and
  its Shore rows are the same columns. Submerged needs `SpawnBands.SUBMERGED_MIN_DEPTH`
  of water and anchors inside the top water voxel. A cave or passage floor is
  Dry and a flooded cave pocket Submerged. That is why `ZoneGenData` has no
  separate water / shore / cave-water lists.
- **The row's statements reach `Spawn` on the `SpawnContext`**, stamped by the row
  immediately before each spawn and RESTORED after it (`SpawnRow.Stamp`).
  `Spawn` is overridden by ~20 entry types and only three (mob, npc, chest) read
  any of it, so widening every signature is the worse trade. Scoped rather than
  left behind because a context outlives its rows: the painter's bake places its
  hand-placed entities on the context its scatter pass used, and they inherited
  whichever row ran last — its day/night gate, and a behaviour an authored
  position takes unconditionally. A group's rows nest inside the list row that
  named the group and restore it on the way out.
- **A facing reaches `Spawn` on the same `SpawnContext`, and EVERY entry honours
  one.** Every `EntitySimState` carries a `RotationY` that `SeatTransform`
  applies, so which way a placed entity looks is a property of the PLACEMENT, not
  a capability an entry type opts into — the entry reads
  `SpawnEntryData.FacingY(context)` in the line that constructs its state and the
  painter aims everything without asking. There used to be a `UsesFacing` flag
  six types overrode, and it was an opt-in list: signposts, forges, knowledge
  stones and fountains were all un-turnable because nobody had added the two
  lines, and the painter silently refused to aim them. **`HK009` is the backstop**
  — a `Spawn` override that builds an `EntitySimState` without mentioning
  `FacingY` is a build error. Two entries deviate on purpose: mob and npc write
  `context?.FacingY ?? Roll(rng)` out longhand, because the helper is a call and
  would consume a draw even when aimed; `StoneRingSpawnEntry` turns the ring's
  phase and leaves each stone its own random yaw.
- **An entry stays embedded when it is genuinely one-of-a-kind** (a campfire
  fixture with authored text). Hoisting a single-use entry into a shared file
  buys nothing. A named NPC is the exception that proves it: its entry is
  embedded, but WHO it is — look, conversation, stock — is an `NpcData` file
  (`worlds/<world>/npcs/`) the entry names, so the individual is edited in the
  Godot inspector and the painter only picks it.
- **An ambient effect is placed like any entity** (`AmbientSoundSpawnEntry`: a
  looping `Fx` scene on the floor, played by `AmbientSound`, which suspends a
  continuous loop out of earshot). With `requireCeiling` it places nothing
  without rock overhead, and says so through `SpawnEntryData.NeedsCeiling`,
  which the painter's surface pass and map preview skip. The cave drip's `Fx`
  holds a `DripCycle`, which releases the drop and fires the splash and sound
  when it lands — GPU particles can't report a landing, so it is timed from
  the drop's height and gravity; whether a landing is heard clear, muffled or
  not at all comes from its air-path sound field (`AirPathTracker` — see
  Music in the root CLAUDE.md). Cave content is its own scatter SETS (`spawn_scatters/cave_*.tres`:
  drips, small rocks, cave wildlife), never rows in a surface set — the Mobs
  tool paints whichever set is picked at the first floor below the cut, so a
  cave set can go on the surface too, where its drips simply don't place.
  Append a row to an existing set LAST: a painter row rolls on a hash of its
  index, so inserting one re-rolls every row behind it.
- **A scatter row's ENTRY TYPE decides when it is placed, not its list.** In a
  painter scatter set or a generator zone list, a mob (and a group made only of
  mobs) is not baked: the sim rolls it per chunk at every rest from the
  chunk's baked spawn spots, and never saves it. Everything else in the same
  list bakes as before, a group with a chest or campfire in it included. See
  [docs/wildlife-population.md](../../../docs/wildlife-population.md).
- **`spawn_check`** (`--headless -- "spawn_check 1"`, ~4s) dumps every list's
  resolved rows with every stored property. There is no runtime error mode here —
  a dropped rate or condition just quietly stops placing something — so a diff of
  this output is how an edit to these files is proved to have changed nothing else.
  It also prints `FAIL` for an `initialBehavior` (row or entry) that names no node
  the species' brain runs — the mob would fall back to idle silently at spawn, then
  error on every behavior completion.
