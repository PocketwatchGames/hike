# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

Hike is an isometric exploration game built with Godot 4.6 (C#/.NET 8.0). It features a voxel-based hand-designed environment with 2D sprite props, dual-stick controls, and pixel art visuals. Indoor and outdoor environments transition seamlessly using a ceiling cutaway effect that handles complex environments.

## Priorities

Always prefer code quality, correctness, and speed/ease of content authoring over
implementation cost. This is a small-team project where authored content
(`.tres`/`.tscn` files) is the long-tail bottleneck — a slightly harder
implementation that makes authoring faster, less error-prone, or simpler to reason
about is worth it.

**Verification is cost-optimized. Design is not.** The cost tables below are about
how cheaply a change can be *checked*. They say nothing about how large the change
should be, and none of these is ever a reason to prefer one design over another:

> "it's less churn" · "it touches fewer files" · "it avoids a format bump" ·
> "the existing mechanism already covers it" - "it's a smaller diff"

A worse design is not rescued by being cheaper. Name the design that is right and
build that one.

**The game is pre-release.** There are no shipped saves, no players to migrate, and
no external consumer of any format this repo writes. So:

- **Bump wire formats freely, and never write a back-compat reader.** `WorldFile`
  is the model: any version mismatch is a hard error naming the problem, and the
  world is re-baked (~33s). A `.hike` is a *cache of an authoring document*, not
  user data. `SaveGame` follows the same rule — a save that isn't the current
  `SAVE_VERSION` is rejected, not upgraded.
- **A version-gated branch (`if (version >= N)`) is debt, not compatibility.** It
  buys nothing while nothing has shipped, and it stops the current format being
  readable as one shape. Delete the branch and bump the version instead.
- **Regenerating content is a cost, not a blocker.** Rebaking the painted world,
  re-authoring a `.tres`, or discarding a dev save are all acceptable prices for
  the right data model. Say what will need regenerating; don't design around
  avoiding it.

**Propose the from-scratch design first.** For any change touching a data model, a
wire format, or a subsystem boundary: state what the design would be if written
today against no existing code, then state what you are actually proposing. If they
differ, name the reason — and it must be a real constraint (an ordering or lifetime
requirement, an authoring cost, an engine limitation), never one of the non-reasons
above. If a shortcut is genuinely warranted, say so plainly and get sign-off; never
take one silently.

## Build & Run

```bash
# Build the C# project
dotnet build hike.sln

# Run with Godot (adjust path to your Godot installation)
"C:\Users\andy\source\Godot_v4.6-stable_mono_win64\Godot_v4.6-stable_mono_win64.exe" --path . --verbose
```

- .NET 8.0 SDK required
- Godot.NET.Sdk 4.6.0 (Jolt Physics engine)
- No test framework is configured; the game is tested through manual play. The one
  exception is the dialogue format and compiler, which are plain C# and have tests:
  `dotnet run --project tools/dialogue_tests` (~20s, exits non-zero on a failure).
  The build does not run them — run them after changing anything in
  `scripts/data/conversation/authoring/` or the command registry

### Verification Cost Discipline

Measured warm on this machine, so the choice is by cost rather than by feel:

| Step | Cost |
|---|---|
| `dotnet build hike.sln` (no-op or small edit, HK analyzers included) | ~9s |
| Godot headless **boot floor** (`--quit-after 1`) | ~3.5s |
| `block_check` / `shader_check` (boot included) | ~3s |
| `subscene_check` (boot + every `.hikescene` read; fails a scene with nothing on its floor course y=-1, which would stamp a metre over the ground) | ~4s |
| `spawn_check` (boot + every spawn list resolved) | ~4s |
| `resource_check` (boot + all 776 `.tres` loaded) | ~7s |
| `font_check` (boot + UI font + every language's glyph block) | ~3s |
| `dialogue_check` (types in every field of every conversation row through the real Dialogue Editor, on a scratch copy) | ~100s |
| `conversation_check` (`-- "autostart 1" "exec_delay 4" "exec conversation_check"`: every conversation played through the real game panel from its opening and every branch, each action held to its order and each line to its rendered text; run after changing `ConversationRunner`, `ConversationController` or an action that holds or closes) | ~55s wall, ~40s of it the plays |
| `autostart` to `[Load] Total (to fade start)`, worldgen cache HIT | ~4.5s (world load ~0.9s, chunk-mesh fill ~1.5s, entity spawn ~1.2s) |
| a full self-quitting headless smoke run (`exec ...; quit`), cache HIT | ~10s wall |
| A full `.hike` bake of the painted world (`worldmap_bake`, 6.9k chunks) | ~33s |
| Worldgen cache MISS | minutes |

**The boot is not the expensive part — building a world is.** So:

- **`dotnet build` is the default verification.** Run the game only for a failure the compiler cannot report. A rename, a signature change, a refactor that compiles is verified when it compiles.
- **Prefer a self-quitting check to a gameplay run.** When iterating on a subsystem that has none, add one — `ShaderCheck` / `BlockCheck` are the template (a `CVarBool`, an early return in `Main._Ready`, `GetTree().Quit()`), and it pays for itself on the second run.
- **One world-building run per task, at the end** — not per iteration. In particular, do NOT spend a run reproducing a bug that is already localized: when the exception names a file and line, fix it and verify once. An A/B "prove it was broken before" run is for a diagnosis that is still a guess.
- **A run over ~30s is announced and backgrounded**, never silently blocking. Say what it costs and why it is needed, then keep working while it runs.
- **Temporary instrumentation beats a bigger run.** A throwaway hook plus `GD.Print` reaches a code path in one 12s boot where driving the real UI to it costs minutes — just remove it in the same session.
- **Never pipe Godot's stdout into `grep` — redirect to a file and grep that.** Under Git Bash the pipeline returns as soon as grep is satisfied, Godot does not die of SIGPIPE, and you are left with an ORPHANED process. It holds the world's `.hike` open, so every later `worldmap_bake` writes nothing while still reporting a plausible elapsed time, and you debug a "stale" blob that is simply the last one that landed. **Check the `.hike`'s mtime after a bake**, and `Get-Process | ? ProcessName -match Godot` if one seems to do nothing. This cost six 30s cycles once. (`worldmap_bake` now reports the real outcome — `BakeToWorldFile` returns a bool — but the orphan itself is still the trap.)
- **`1 resources still in use at exit` + `ObjectDB instances leaked` is INTERMITTENT and means nothing.** Roughly 1 run in 3–5, always paired, on `block_check` and `spawn_check` alike. Two separate investigations blamed a static holding a `Resource` and a mid-rewrite resource tree; both were disproved by re-running (a static would fire every time; a settled tree still leaks). Nondeterministic shutdown ordering, not attributable to any change. Exit code stays 0. Do not chase it, and do not re-derive it.

### Running Headless (Automated Play)

The full game can run end-to-end with no window (dummy renderer) for smoke-testing and CI:

```bash
Godot ... --path . --headless -- "autostart 1" "autoplay 1"
```

- Every engine arg **after `--`** is run as a console command (`Main._Ready` → `CVarRegistry.ProcessCommand`), so any cvar can be set at launch without a persistent `cvars.txt` — CLI wins over the config file.
- `autostart` skips the main menu and launches a new game (respects `world_file` if set, else the default `WorldGenData`). `autoplay` spawns a `HeadlessBot` ([scripts/client/HeadlessBot.cs](scripts/client/HeadlessBot.cs)) that drives the player via synthesized global `Input` actions (wander + dash/melee).
- The sim is renderer-independent (gameplay reads CPU `WorldState` arrays; volume maps are visual-only and no-op when `RenderingServer.GetRenderingDevice()` is null under the dummy renderer). SubViewport passes render nothing headless but don't crash. The one `ChunkMesh … GroundTint … tile_array` warning under headless is **benign** (texture-array CPU readback is unavailable, so authored tints are kept). It is one line per run because `TryGetLayerAverageLinear` memoizes FAILURES as well as successes — it is called per scattered detail sprite, not per world load, so without the negative cache every sprite in every chunk re-probed the atlas and re-warned with a full stack trace: 135s of a 148s headless load and ~375k log lines. If that flood ever returns, the negative cache is what broke.
- **`--quit-after N` counts FRAMES, not seconds.** Headless spins frames far faster than wall-clock worldgen completes, so a small frame cap quits mid-generation — use a wall-clock timeout (or a large frame budget) when you need the world to finish loading.
- **End the run with `quit` — don't let it ride the timeout.** `exec` accepts a `;`-separated chain, so `-- "autostart 1" "exec_delay 3" "exec tp ?; quit"` finishes in ~31s wall with exit 0. Without a terminating command the game has no reason to stop, the run burns the whole `timeout`, and wall clock tells you nothing about what it cost. Piping into `awk .. exit` / `grep -m1` does NOT stop it either — Godot does not die of SIGPIPE under Git Bash, so the pipeline returns while the process keeps running. A cache MISS regenerates and is still where the minutes go (~55s of worldgen on top).

### Reaching a Test Condition

**The console can put the game into a condition; do not walk there.** Most of the
~230 cvars either observe the running game (`debug_*`) or set global
state (`time_of_day`, the `weather_*_force` overrides) — these four place the player instead, and they
exist because time-to-condition was the dominant cost in every check, manual or
automated:

| Verb | Does |
|---|---|
| `tp <poi>` / `tp <x> <y> <z>` | move the living party; `tp ?` lists the world's points of interest |
| `spawn_mob <species> [count] [level]` | ring of **transient** mobs around the player; `spawn_mob ?` lists species |
| `spawn_loot <item> [count]` | drop an item at the player's feet; `spawn_loot ?` lists items |
| `give <item> [count]` | straight into the inventory, equipped where it has a slot (usables belted); skips the pickup path |
| `setup <name>` | run an authored scenario's command list; `setup ?` lists them |

- **The listing argument is `?`, never a bare verb.** `CVarRegistry.ProcessCommand`
  answers a value-less cvar with its current value and never invokes the
  callback, so a bare `tp` prints `tp = ` and does nothing. (Same reason these
  are `CVarString` and not action cvars: an action cvar's argument is DISCARDED.)
- **`spawn_mob` is transient by design** (`Sim.SpawnMobTransient`). A debug spawn
  recorded in `WorldState` would persist into the worldgen cache and
  re-materialize on every later run of that world.
- **`spawn_loot` drops rather than filling the backpack.** The world-pickup path
  is what the player actually does — a scroll applies on pickup there
  (`Player.TakeItem`), and a fairy corpse opens its boon pick there — so dropping
  exercises it.
- **A scenario is just a command list** (`TestScenarioData` on
  `SimData.testScenarios`), so authoring one costs a resource and no code, and it
  picks up any cvar added later. **Author one per feature as you build it**; they
  accumulate into the test bed.
- **The main menu's Scenarios list starts a world ON a scenario**
  (`GuiMainMenu.scenarios`; the scenario's `menuName` + `worldFile`). It runs
  behind the loading screen and replaces the world's opening: no start condition, no intro story,
  no world-script `OnNewGame`. It autosaves to its own file, never a profile.
  The button is hidden in exported builds.
- **`tp` needs POIs, which are baked into the world file** (`WorldFile` v49).
  Worldgen resolves them from authored zone data and nothing recomputes them on
  load, so before v49 every POI was lost through a `.hike` or worldgen-cache
  round trip — which is every run but a cache MISS.
- **A launch line cannot call these directly.** CLI cvar args are processed in
  `Main._Ready`, before a world exists. Use the delayed driver:
  `-- "autostart 1" "exec_delay 8" "exec tp lake; spawn_mob drake_mountain 2"`
  (`exec` is a `;`-separated command line, run `exec_delay` seconds after the
  game scene comes up; a `wait <seconds>` token pauses the chain, so one run can
  step through a sequence: `"exec tp a; wait 3; tp b; wait 3; quit"`).

### Checking That Shaders Still Compile

**`shader_check` is the shader loop — a full autostart run is not needed.** It loads every `.gdshader` in `shaders/`, prints `[shader_check] done`, and quits on its own:

```bash
Godot ... --path . --headless -- "shader_check 1"     # ~4s, all 49 shaders
```

Grep the output for `SHADER ERROR` / `Shader compilation failed`; a clean tree prints neither. This beats a gameplay run on coverage as well as speed — shaders reached only by a `GD.Load` in a rare code path (`mesh_outline.gdshader`) may not be touched at all by a short playthrough.

Measured boundaries, so you pick the right run:

| Failure | Cheapest run that reports it |
|---|---|
| Syntax / type error, bad `#include` | `--headless -- "shader_check 1"` (~4s) |
| `global uniform` not registered | **windowed** `-- "autostart 1"` (~10s to the line) |

- **Headless really does run the shader parser** — the dummy renderer's `shader_set_code` compiles the code, so `--headless` is legitimate for everything except the global-uniform check.
- **An unregistered `global uniform` is invisible headless, and it's a WARNING, not an error**: `Shader uses global parameter 'x', but it was removed at some point.` Grep for `global parameter`, windowed, when you touched a `global uniform` or `[shader_globals]`.
- **`--script` mode is useless here** — it never brings the rendering server up, so every shader loads "clean" no matter how broken. It must be a real boot.
- Loading a `Shader` resource does not compile it; the code only reaches the compiler once it's bound to a material (which is what `ShaderCheck.cs` does).

### Checking That the Data Still Holds Together

**`resource_check` is the data loop** — `--headless -- "resource_check 1"`,
self-quitting, no world and no renderer. Two passes, because the failure it
chases is invisible from either side alone:

- **`[Tool]` closure**, read off the C# type graph: a C#-scripted `Resource`
  reachable from a typed `[Export]` on a `[Tool]` class must itself be `[Tool]`
  (see Key Conventions). It reports the gap **before** any data is lost, which is
  the only useful time — the bug is editor-only, so a runtime playthrough can
  never find it, and by the time a `.tres` comes back missing a reference the
  loss has already happened. Built-in engine types (`PackedScene`, `Texture2D`,
  `Curve`, `AudioStream`) are deliberately NOT flagged: they carry no script for
  `[Tool]` to gate. Neither is a field typed as bare `Godot.Resource` (no cast to
  fail), nor a gap under a parent that is itself not `[Tool]` — `WorldMapData` is
  deliberately un-`[Tool]` and correctly reports nothing.
- **Load sweep**: every `.tres` under `resources/` loads, and the script the file
  names is the script the loaded object ended up with. Catches a renamed or moved
  class, a broken dependency, and a parse error.
- **Scene pairs**: every `.hikescene` has its `.entities.tres` beside it and the
  reverse, and each scene reads in full. The two files are one scene document,
  and a rename or copy that moves only one is otherwise found at the next stamp.

Grep the output for `FAIL`; a clean tree prints `[resource_check] ok`.

### Checking That the In-World Scripts Still Render

**`font_check` is the glyph loop** — `--headless -- "font_check 1"`,
self-quitting. A language the player can't read is rewritten into its OWN
script, not into Latin letters: `LanguageData.glyphBase` names the first of 36
consecutive private-use codepoints (26 letters, then 10 numerals) that
`TextScrambler` emits, and the UI font reaches the art through its `fallbacks`.

- **Nothing on a display path knows this happens.** Font fallback is resolved
  per GLYPH by the TextServer, so a half-understood line renders Latin and alien
  script side by side inside one plain `Label`, and any display path added later
  gets it without doing anything. That is why this is fallbacks and not a
  `[font=…]` tag — the reveal is per word, and BBCode would also mean escaping
  every authored string in a system whose markup is already `[lang:…]` brackets.
- **`glyphBase` art missing is invisible to every other check.** It compiles, it
  loads, `resource_check` passes, and the game draws tofu boxes. `font_check`
  loads the font named by `gui/theme/custom_font` and asserts every language's
  block resolves — plus that ASCII still does, because a `FontVariation` with no
  `base_font` covers nothing but its fallbacks and blanks the entire UI.
- **The glyphs are a placeholder.** `asset_src/fonts/build_alien_glyphs.py`
  generates `assets/fonts/alien_glyphs.ttf` from a seed; redraw the outlines when
  there is lettering art, keep the codepoint layout. Godot does not watch
  `asset_src/`, so rerun it by hand.
- **Authored text never contains these codepoints** — only rendered output, so
  the `.tsv` and `.tres` stay ASCII and comprehension still scores the raw text.
- `glyphBase = 0` means the language has no script of its own and scrambles in
  Latin letters, which is what the common tongue is.

### Checking That the Conventions Still Hold

**`dotnet build` is the convention loop.** `tools/hike_analyzers` is an in-repo
Roslyn analyzer set enforcing the rules below that are decidable from source, so
they fail at the compiler instead of depending on a reviewer having read this file:

| Rule | Catches |
|---|---|
| `HK001` | a literal `res://` path in `GD.Load` / `ResourceLoader.Load` |
| `HK002` | a Godot `Node`/`Resource` subclass missing `[GlobalClass]` |
| `HK003` | a `[Tool]` closure gap — **editor-only data loss** |
| `HK004` | an `[Export] float` authored near the 0.001 default spinbox step |
| `HK005` | `GetNode`/`GetChild` in `_Ready` instead of an `[Export]` |
| `HK006` | a particle/audio node constructed outside an `Fx` scene |
| `HK007` | a Godot `Material` constructed at runtime rather than authored |
| `HK008` | a `Godot.Collections` `.Count` re-read in a loop condition |
| `HK009` | a spawned `EntitySimState` never seated on the placement's facing |

- **Every rule is an `error`, and `.editorconfig` carries an enumerated BASELINE**
  of the files that already violated one — downgraded to `warning` per file, so
  the build is green while the debt stays visible and countable. It is a ledger,
  not an exemption list: fix a file and delete its section. **Never add a section
  to silence new code** — that is the whole mechanism.
- **`HK003` is `resource_check`'s `[Tool]` rule moved to the compiler**, and the
  two agree exactly (zero sites today). The compile-time copy is the useful one:
  it fires before the editor has a chance to drop the reference. `resource_check`
  keeps the load sweep, which needs a running engine.
- **A rule that cannot be decided from source does not go here.** The `.cs.uid`
  sidecar invariant is a `PostToolUse` hook (`.claude/hooks/check_cs_uid.py`)
  because the compiler cannot see it; `validate_uids` remains the repair tool.
- **Banned symbols live in `BannedSymbols.txt`** (Roslyn `BannedApiAnalyzers`,
  `RS0030`), for the `Blocks.WaterId` class of mistake — a name that must not come
  back, with the reason printed at the call site.
- **Adding a rule is the fix for "a human has to remember this."** A new invariant
  that only this file enforces is one refactor away from being gone.

### Worktree Setup

Git worktrees don't include gitignored generated files. After creating a new worktree, copy these from the main repo before building:

```bash
cp <main-repo>/scripts/VersionGenerated.g.cs <worktree>/scripts/VersionGenerated.g.cs
```

Then run a headless import to initialize the `.godot/` cache:

```bash
"C:\Users\andy\source\Godot_v4.6-stable_mono_win64\Godot_v4.6-stable_mono_win64.exe" --path . --editor --headless --quit
```

The headless import may not fully populate all imported assets. After the headless import, copy the `.godot/imported/` and `.godot/shader_cache/` directories from the main repo to ensure the worktree has all required cached files:

```bash
cp -r <main-repo>/.godot/imported/ <worktree>/.godot/imported/
cp -r <main-repo>/.godot/shader_cache/ <worktree>/.godot/shader_cache/
```

## External Asset Library

New textures, models, animations, and sounds are sourced from browse-only external libraries on this machine (Unity AssetDump + first-party Pocketwatch projects), copied into `res://` per-file, and wired to repo conventions. **When adding an asset, read [docs/asset-sourcing.md](docs/asset-sourcing.md)** for the source locations, the copy-don't-bulk-import rule, and the Synty FBX wiring recipe (material override + scale).

## Bake Sources (`asset_src/`)

**A file that exists only to be baked into something the game loads lives in `asset_src/`, never under `assets/`** — the terrain atlas's source maps (→ `voxel_tiles*.png`), the character animation FBXs (→ `*_anims.res`), editor originals like `.xcf`. The folder carries a `.gdignore`, so the rule holds by construction: Godot never imports or exports it, and nothing can reference it by `res://` path or uid. No export filter is involved, which matters because the editor rewrites `export_presets.cfg` from memory.

- **A bake tool names a source by a path relative to `asset_src/`** (`AssetSource.GlobalPath`) and reads the raw file: `VoxelAtlasManifest` via `Image.LoadFromFile`, the animation builders through `FbxClipSource`, which parses the FBX at the importer's 30 fps, trims, and drops a constant track only when it sits at REST. Do not use `GenerateScene`'s own `removeImmutableTracks`: it drops every constant track, and a constant pose away from rest (the sparrow's folded wings) is what holds those bones — it cost up to 49° on birdy. A rebuilt library is not byte- or track-count-identical to an importer-built one (the importer also thinned keys lossily); judge a change by sampled POSE against the previous library, not by track counts. A `Texture2D` / `PackedScene` reference into it cannot exist — that is the point.
- **Mirror the output's path** — `asset_src/models/characters/goblin/anims/` feeds `assets/models/characters/goblin/goblin_anims.res` — so a source and what it bakes into are found together.
- **Godot does not watch `asset_src/`**, so editing a source never triggers an auto-rebuild. Rebuild explicitly.
- **`asset_src/models/characters/*/anims/` is gitignored** (the FBXs exist only on a machine that has the packs); the terrain maps are committed.

## Architecture

The runtime node/scene skeleton (`Main` → `GameClient` → `Sim` → `ChunkManager`) — where things live and connect. See Subsystems for per-feature detail.

### Entry Point (`scripts/Main.cs`)

`Main` is the root node. It initializes CVars, localization, and the in-game console, then manages screen transitions between the main menu and the game scene.

### Client Layer (`scripts/client/`)

`GameClient` (Node3D) is the game scene root. It handles player spawning, camera control (third-person isometric), movement input (camera-relative), physics (gravity + MoveAndSlide), and the pause system.

### GUI (`scripts/gui/`)

- `GuiMainMenu` - Main menu with new game/load game signals
- `PauseMenu` - Resume/save/quit buttons, visibility tied to pause state
- `Hud` - HUD container (CanvasLayer)
- `HudText` - Floating world-space text with fade animation (factory: `HudText.Create()`)
- `ConsoleUI` - In-game debug console (toggle with backtick)

### Scenes

- `scenes/gui/main.tscn` - Root scene (Main.cs)
- `scenes/gui/game.tscn` - Game world with camera, lighting, environment
- `scenes/gui/main_menu.tscn` - Title screen
- `scenes/characters/player.tscn` - Player CharacterBody3D
- `scenes/gui/` - HUD, pause menu, floating text scenes

### Utilities (`scripts/utils/`)

- `LinqExtensions` - MaxBy, MinBy, RemoveAtSwap helpers
- `Fx` - audio-visual effect lifecycle manager (full write-up under Subsystems → Audio-Visual Effects)

### Sim (`scripts/Sim.*.cs`) and Voxel System (`scripts/voxels/`)

`Sim` (Node3D) is the central hub that all world simulation entities (Player, Mob, Loot, Door, Torch, Chest) reference. It is split across partial files by concern (`Sim.cs` lifecycle, `Sim.EntityStreaming.cs`, `Sim.SpawnLifecycle.cs`, `Sim.Spawning.cs`, `Sim.Environment.cs`, `Sim.Chunks.cs`), owns entity dictionaries for loaded props, mobs, and interactives, manages entity spawning/cleanup, the boundary walls (the static `WorldBoundary` helper), and delegates voxel operations to `ChunkManager`. `ChunkManager` (Node3D, child of `Sim`) handles streaming chunk mesh loading/unloading with frustum culling, the mesh rebuild queue, and the `LightMap`. It notifies `Sim` via `OnChunkLoaded`/`OnChunkUnloaded` callbacks so `Sim` can spawn or clean up entities for each chunk. `ChunkState` stores a 16x16x16 array of **block ids** per chunk (one byte, a `BlockData.blockId`). `ChunkMesh` generates a culled mesh via `SurfaceTool` with per-vertex colors and trimesh collision. Player spawning is deferred until the spawn chunk's collision is ready.

## Subsystems

Per-feature summaries, most linking to a nested `CLAUDE.md` with the full detail.

### Voxel World File & Streaming (`scripts/voxels/`)

The world loads from a packed `.hike` file (`WorldFile` / `WorldFileChunkSource`) when `CVars.worldFile` is set, else `WorldGen.Generate()`; chunks are independently addressable via `IChunkSource`, with lighting and entity state baked into each blob. The seam for future async streaming and save-delta layers. See [scripts/voxels/CLAUDE.md](scripts/voxels/CLAUDE.md).

### Building a world: WorldGen vs the painter, and what they share

**`WorldState` is the only output, and after it is handed off nothing reads the
generator.** Two things produce one: `WorldGen` and the world-map painter's bake.
The boundary is enforced by where code lives, and there are four files to know:

| File | Is | Rule |
|---|---|---|
| `WorldGen` | ONE RUN of the generator — a normal class you instantiate, not a static bag | Owns `ZoneField`, the level-noise fields, the road columns, the path hints, the height map. Nothing outside a run can see any of it. |
| `WorldFinish` | the passes a finished world derives from its OWN voxels | **Both producers end on `WorldFinish.Finish`.** Grades, detail scatter, moss, the roof/sky/classify air pipeline, fog, wind, water currents, cascades. |
| `TerrainMath` | pure world-shape math, no state at all | `SEA_LEVEL`, `DeriveSeed`, `MakePerlin`, `StampGradeShapes`, `FootprintPlateauY`, the voxel predicates. |
| `ZoneField` | where THIS world's zones are and how they blend | Per-run object. Handed to the terrain approach; never a global. |

Four rules fall out, each of which was a real bug:

- **A derived channel goes in `WorldFinish`, never on `WorldGen`.** Several of the
  channels `.hike` SERIALIZES are derived at the end from the finished geometry —
  `FogDensity`, `EnvTag`, `Interiorness`, `CurrentX/Z`, the shape channel, the
  detail scatter. `Main` relights a loaded world but does not RECLASSIFY it, so a
  channel the painter didn't know to call baked as zeros and stayed zero: painted
  worlds had no fog anywhere, read `Outdoor` inside every building and tunnel, and
  had no water currents. Nothing errored. Put a new pass in the `Finish` list and
  both kinds of world get it.
- **Per-run state is a FIELD on the run, never a static.** The statics this
  replaced outlived their run, were never cleared, and were readable from the
  painter's background bake — which meant a bake could silently read whichever
  world a previous `Generate` had left behind.
- **A spawn entry asks its `SpawnContext`, not a generator.** `SpawnContext.MobLevel`
  / `ForgeLevel` are the seam: worldgen installs its zone-band sampler on the
  contexts it builds, the painter installs its painted difficulty layer. Reaching a
  static sampler instead is how painted mobs came out at their species base.
- **A pass shared by both producers takes its per-column answer as a DELEGATE.**
  The pass is shared; the answer usually is not. `StampClimbSurfaces` takes
  `coverageAt` — worldgen answers with a zone's `climbCoverage`, the painter with
  its authored route flag. `StampMossPatches` takes `MossCoverageAt` — worldgen
  answers from `ZoneGenData` (moss density is a property of the biome it is
  generating), the painter from the terrains its ground layer paints (there it is a
  property of the material the author put down). Do NOT try to force one shared
  source: the painter's zone palette is `ZoneData` and does not correspond to
  `WorldGenData.ZoneGens` at all — 15 entries against 5 in the default world, no
  index mapping and no reliable back-reference. Where a value genuinely IS the
  same question for both (fog's humidity), `ws.Zones[i].Data` is the one table
  both producers fill.
- **Nothing outside generation may assume where water is.** `TerrainMath.SEA_LEVEL`
  is the waterline a GENERATED world is built around, not a claim about the world:
  a painted lake sits where it was painted and a carve can open a dry cavern below
  sea level. Ask `WaterSurface`, which reads the voxels — it is also the one
  implementation of that query, after four call sites had grown their own.

What a run STARTS with — quests, party, initial knowledge — rides on `WorldState`
(`BindStartContent`), not on the `WorldGenData` passed to the client. A `.hike`
records the authoring resource's path in its header and re-resolves them on load;
before that a loaded world took all three from whichever template the menu had
selected.

### Where authored data lives (`worlds/`, `world_authoring/`, `world_gen/`)

**Three trees, split by REUSE. Dependencies run left to right and never back:**

| Tree | Holds | Test |
|---|---|---|
| `worlds/<name>/` | ONE world, whichever producer builds it — its `WorldGenData` **or** its painted `map/`, plus that world's own `WorldStartData` / `WorldScriptData`, `npcs/` (its `NpcData` individuals) and `items/` (an item only this world hands out — `map_city_center`). (`WorldFinishData` is NOT one of these — the finish passes are tuned once for the game, in `world_authoring/world_finish_data.tres`, and every world points at it.) A painted world links its start content through `WorldMapData.startContent` / `.finish`; the bake records the `WorldStartData`'s path in the `.hike` header and `WorldFileChunkSource` re-resolves it on load | is this world the only thing that wants it? |
| `worlds/shared/` | the GAME's fiction, used by every world: `npcs/appearances/`, `party/`, `quests/`, `script_variables/`, `regions/`, `languages/`, and the spawn entries / lists / groups that NAME a character, language or story beat | a proper noun, but not one world's |
| `world_authoring/` | the reusable kit the AUTHORING TOOLS offer: `terrain/` (a `TerrainData` per material, plus its `details/`), `terrain_kits/` (the four-material `TerrainKitData` the painter paints per column), `zones/`, `presets/`, `props/` (the `PropListData` a painted region is filled from), `spawn_entries/`, `spawn_scatters/`, `subscenes/`, `editor/`, and the shared single `world_finish_data.tres` | a type, kit or style — no proper nouns — **that the painter or the world editor reads** |
| `world_gen/` | the generator's reusable vocabulary: `TerrainGenData`, `zone_gen/`, `region_gen/`, `foliage_gen/` (`FoliageGenData` — what grows in a zone), `spawn_groups/`, the `surface_` / `cave_` / `water_entities_*` lists in `spawn_lists/`, and `spawn_entries/` (complete leaves only those lists name — the loot chests; the painter places a `chest` and fills it per placement) | nothing but the generator reads it |

**The `world_authoring` / `world_gen` line is WHO READS IT, not what it is.**
The two trees hold the same KINDS of thing — `FoliageGenData` and `PropListData`
are both "a set of scenery to scatter", and a `SpawnScatterData` and a
`world_gen/spawn_lists/` list are both a list of spawn rows. What separates them
is whether an authoring tool consumes it: a resource the painter or the editor
offers, paints or reflects is authoring vocabulary; one only `WorldGen` ever
reads is the generator's. The painter's lists are not a directory of their own at
all — a scatter set IS its rows (`SpawnScatterData : SpawnListData`), so the
whole of what the Mobs brush can paint is the files in `spawn_scatters/`.

The test is what CONSUMES a field, not what points at a file. A `TerrainKitData`
in `world_authoring/terrain_kits/` bundles the four `TerrainData` a column is
stamped with, and the painter paints one per column; what GROWS on it is reachable
from neither, because it is `ZoneGenData.foliage` — generator-only, so it lives in
`world_gen/`.

**A resource the RUNTIME reads is not authoring vocabulary, even when an authoring
tool also offers it.** `resources/data/<thing>/` is where those live, beside
`characters/`, `items/`, `vehicles/`, `waterfalls/` and `buried/` (the
`BuriedSpotStyleData` a painter placement picks). `roofs/` is the worked
example: the world editor's roof brush picks a `RoofStyleData`, which would
suggest `world_authoring/` — but `Roof` and `RoofMeshBuilder` build the mesh from
it at runtime and a baked `.hike` references it by path, so it is shipped data
that an editor happens to offer, not vocabulary the editor owns. Being offered by
a tool is not the test; being read only by one is.

**A world's own files are offered only in that world.** Anything under
`worlds/<name>/` belongs to `<name>`; `worlds/shared/` and every tree outside
`worlds/` belong to no world. Every by-name lookup applies that one rule
(`WorldScope`): the painter's property-panel pickers (keyed off the document's
own path), `worldmap_check`, the console's `spawn_loot` (keyed off the running
world's `StartContentPath`), and the names in a dialogue file's cells (keyed off
the world folder the file is in, by `DialogueNameIndex`). A world's own file shadows an
unscoped one of the same name, another world's is never offered, and a context
with no world is offered only the unscoped ones. Visibility only — a scoped
file still loads by path from anywhere.

The test for putting something there is the same "is this world the only thing
that wants it?", applied to what REFERENCES it: the zone treasure maps stay in
`items/` because the reusable `zone_gen/` generators hand them out, and a
generator reaching into one world's folder is the backwards dependency.

**`ZoneData` is a theme, `RegionData` is a place** — which is why they sit in
different trees despite looking alike. A zone carries a palette (sky, water
colour, ambience) and no display name; a region carries nothing BUT a display
name ("The Crowns", "Mire of the Lost"). Themes are reusable, named places are
not.

**`HabitatData` is what LIVES in a place** — its fairy chance, its after-dark
threat (`nightSpawn`, a shared `NightSpawnData` in `resources/data/night_spawns/`:
`standard` or `none`) and the loot breakables, creatures and chests give up
(`resources/data/worlds/shared/habitats/`). It is a third
per-chunk channel (`ChunkState.HabitatIndex`, `WorldState.HabitatAt`), kept off
`ZoneData` so one look can host different wildlife and loot. The painter paints
it on its own layer; a generated world takes `ZoneGenData.habitat`. A chunk with
none falls back to `SimData.defaultHabitat` (inside `WorldState.HabitatAt`, so
every reader gets it); with that unset too, it has no fairies, no night spawns and
no habitat loot.

**Loot is two axes: the CARRIER says how much and how good, the HABITAT says
what** (`scripts/data/loot/`). A habitat files a weighted `LootTable` (with a
`nothingWeight`) under each `LootTableKey` — a file in
`resources/data/loot/keys/` (`common`, `gear`, `treasure`), so a key can't be
mistyped and a new one is a new file. A carrier lists `LootDraw`s: a key, how
many picks, and how many upgrades each piece of gear rolls from the habitat's
`itemUpgrades`. Carriers are `MobData.lootDraws` (+ `eliteLootDraws` when
spawned elite — on the creature, so an elite stays in character),
`Destructible._lootDraws` and `ChestSpawnEntry.lootDraws`; all roll through
`LootRoll`. A key or upgrade pool a habitat leaves out falls back to
`SimData.defaultHabitat`'s.
- **Don't list an item twice to make a "better" one.** Quality is the draw's
  upgrade count, not a row. A mod fits gear by its `upgradeSlot` (None = any
  gear; shields take only those) and a weapon mod's `requiredDelivery`.
- **An upgrade must WORK on an item.** Only a `weaponMod` payload and the
  item-read stats (`DurabilityWear`, `MaxArmorMultiplier`) act from an item's
  own controller; a plain wearer modifier (Stealthy's noise, Honed's
  `OutgoingDamage`, Keen Eye's vision) sits there inert. Those three are in the
  forest pool at weight 0 until equipped gear's own mods reach the wearer.
- **Mobs and breakables roll at death / break, so a habitat retune needs no
  rebake; a chest rolls at spawn and does.**

Three rules, each of which was a real bug:

- **A leaf `SpawnEntryData` is a *what* and belongs in a `spawn_entries/`; only a
  placement rule is a *how*.** `world_gen/fixtures/` used to hold both, so the
  painter had to reach into the generator's folder for the forge and forked its
  own copies of the fountains. "Fixture" is a property of a placement
  (`EntitySimState.PlacedAsFixture`), never a kind of entity — don't name a
  folder after it.
- **Never embed a leaf as a `[sub_resource]` if a palette might offer it.** The
  painter's `entityPalette` is a `SpawnEntryData[]` and needs a FILE, so an
  embedded leaf is unreachable and the author has no choice but to write a second
  one. That is how three Muddish knowledge stones and two signposts with
  conflicting texts happened. (Forks the painter itself makes are the exception —
  see the next rule.)
- **A per-placement property lives on the PLACEMENT, and the shared entry carries
  NOTHING of it — not even a default.** A signpost's inscription is the case:
  worldgen embeds a per-POI copy in the containing `PoiPlacement`, the painter
  forks the entry into the placement when one is picked
  (`EntityPlacement.EditableEntry`, copy-on-write), and `signpost.tres` itself
  holds only the scene. A "generic default" was tried and is the wrong shape
  twice over: whatever it says gets stamped at every placement nobody edited,
  and the language it is written in is a proper noun parked in reusable
  vocabulary. **The words themselves are a FILE the placement picks**
  (`InscriptionData`: a loc key + language, one decision — an inscription is
  written in something), never text typed into the fork: a world's own
  inscriptions live in `worlds/<world>/inscriptions/`, ones the generator or
  several worlds use in `worlds/shared/inscriptions/`, and a `.hike` stores the
  reference. The TEXT is a localized string keyed `inscription_<file basename>`
  in the owning world folder's strings file (see Localization), so
  fixing a sign's wording needs no rebake and the build warns about an
  inscription whose key no `.tsv` defines. Knowledge stones and books pick one the
  same way. **What an inscription teaches is on the inscription** (`percent` of
  the tongue it is written in, default 0), so a signpost, a stone and a book
  reading one file teach the same lesson, once.
  An entry that cannot function without the placement's value refuses loudly
  (`SignpostSpawnEntry` errors and does not place) rather than drawing a blank.
  It says which value through `SpawnEntryData.MissingPlacementValue` (an
  unusable one through `InvalidPlacementValue`) and gates on `CheckPlaceable`;
  `worldmap_check` reports `Refusal()` for every hand placement and every
  stamp's scene entity. **The scene editor is the one place a missing value is
  allowed** (`SpawnContext.PlacesIncomplete`): a scene holds a bare book and
  places it as a preview, and each stamp picks its text in the painter — or the
  scene picks it itself. Both tools edit it in the SAME panel
  (`EntityInspector`, `scripts/authoring/`), each against its own document and
  undo; a scene in `world_authoring/subscenes/` is offered only unscoped files,
  one in `worlds/<world>/subscenes/` that world's too (and only that world's
  painter lists it).

**A baked `.hike` is not self-contained, and what it may reference is exactly
what a build SHIPS.** Its header stores `res://` paths and re-resolves them on
load — `SimData`, `StartContentPath`, and every `ZoneData` / `RegionData` — and
entity payloads reference resources through a table of `res://` paths. A
`<file>::<id>` sub-resource is fine there as long as `<file>` ships (a
`SpeciesData`'s status effect, a mob species' recolour palette); `GD.Load` resolves
that form only from the resource cache, which is why `EntitySerializer.LoadRef`
loads the outer document first.

**The one document that does NOT ship is the painter's own `placements.tres`**,
and a reference into it is therefore stored BY VALUE instead — a ref-table slot
holding the resource's type and its stored properties (`WorldFile` v51). A
placement's forked entry can author its children inline (a merchant's
`LoyaltyGift`), and those had a path only the painter could resolve: cold, the
load failed loudly and `ReadPathRef`'s `as T` then handed back null, so the
merchant spawned minus its gift. Loud error, silent data loss. `WorldState
.AuthoringDocument` is what names the document; only flat records are stored this
way, and a non-empty collection on one is refused with an error naming the field
rather than half-written — a resource with structure of its own has earned a
`.tres` of its own.

So a shipped build needs the world's baked `worlds/<world>/<world>.hike` (the
bake writes it there, beside the start content, not into `map/`), its start
content, zones and regions. It needs NOTHING under `map/`: the layers
(`layers.bin`), the `WorldMapData`, or `placements.tres`. The `.hike` is gitignored (`worlds/*/*.hike`) and the export
preset includes the same pattern; re-bake rather than commit it.

### World Map Painting Tool (`scripts/worldmap/`, `scripts/data/worldmap/`, `scripts/data/world_editor/`)

The first step in the world-authoring chain: a broad-brush, in-game paint program that authors a layered raster *document* and bakes it into a real `WorldState` / `.hike` (the downstream `WorldEditor` does fine per-voxel detail; the game loads the baked `.hike`).

**What the painter can paint is DISCOVERED from disk, never registered.** A zone, terrain kit, prop list, scatter set, preset or placeable entity becomes available by existing in the directory `AuthoringPaletteSource.Table` names for it — that table is the one place a palette is declared. A placeable entity is one spawn-entry file, one row, and its folder under `spawn_entries/` is its section (a prop is a three-line `PropSpawnEntry` under `props/<category>/`). The palettes whose index a raster stores (zone, region, habitat, ground, scatter, mobs, paving, water type) keep an append-only slot ledger in `map/palettes.tres` so a newly discovered file can never re-point an already-painted column. See [scripts/worldmap/CLAUDE.md](scripts/worldmap/CLAUDE.md).

### Blocks — the voxel material model (`scripts/data/world/`)

**The per-voxel byte is a `BlockData.blockId`.** There is no `VoxelType` enum — it
used to carry physics AND appearance, and both moved onto the block. Four rules
reach across the whole codebase:

- **Hot-path physics reads `Blocks.IsSolid(id)` etc., never `BlockCatalog.GetById(id).solid`** — the tables exist because those loops run per voxel per chunk build.
- **There is no `Blocks.WaterId`, and reintroducing one is a bug.** Water is SEVERAL blocks — `Water` (the standard, turbidity delta 0), `WaterClear`, `WaterMurky` and the scum types, with ice to come — so an equality test against one id silently stops being "is this water" the moment a body is anything but standard: you would not swim in it, boats would ignore it, nav would read a hole, the waterfall finder would skip it. Ask **`Blocks.IsWater(id)`**, which is fed by `render == EBlockRender.Water` and so covers every type including ones added later. **`Blocks.DefaultWaterId` is for WRITES only** — the block to lay down when something fills a column and has no reason to pick a type — and is deliberately named so it cannot be mistaken for a test. The migration off the old symbol was compile-driven (delete it, fix the 66 errors); that is the only safe way to do it again, because every one of those sites still compiles when it is wrong.
- **`Blocks.IsEmpty(id)` is not `id == AirId`** — an Opening is empty in every sense except the ceiling cutaway's.
- **`block_check`** (`--headless -- "block_check 1"`, ~3s) validates the catalog and dumps the resolved table — the data twin of `shader_check`.
- **The terrain palette is the `.hike`'s wire format and is APPEND-ONLY.** `TerrainId`
  is one byte per voxel indexing `WorldState.Terrains`; insert, remove or reorder a
  slot and every already-baked world comes back re-textured with its stored bytes
  still perfectly valid. `Main.LoadWorldFromFile` refuses a world whose palette
  moved, naming the slot.

The material model itself — the `BlockSurfaceData`/`BlockData`/`BlockCatalog`
split, per-fragment face selection, climb growth, the water types and their films,
and the terrain channel — is in
[scripts/data/world/CLAUDE.md](scripts/data/world/CLAUDE.md), with the atlas half
in [resources/data/voxels/surfaces/CLAUDE.md](resources/data/voxels/surfaces/CLAUDE.md).

### Spawn Entries & Lists (`scripts/data/spawn/`)

**What a thing is and how a list uses it are separate resources** — a
`SpawnEntryData` is a SHARED asset in `resources/data/world_authoring/spawn_entries/`
holding only what is true of the thing wherever it appears; a **row** names one and
adds what THIS container says about it. Two rules reach beyond the subsystem:

- **A per-container value must not migrate onto the entry.** They genuinely differ
  per list — the mountain goblin is night-only on the surface and any-time in a
  cave. Authored the other way round, every list had to embed its own copy of every
  entry and one well was re-authored in three files.
- **An entry stays embedded only when it is genuinely one-of-a-kind.** Hoisting a
  single-use entry into a shared file buys nothing; forking a shared one to vary it
  costs an author a silent duplicate. A named NPC is an `NpcSpawnEntry` naming an
  `NpcData` file (`worlds/<world>/npcs/`) — the individual is a document, edited in
  the Godot inspector; the painter placement is its name and that one pick.

Row types, the `spawnConditions` plumbing and `spawn_check`:
see [scripts/data/spawn/CLAUDE.md](scripts/data/spawn/CLAUDE.md).

### Save/Load System (`scripts/SaveGame.cs`)

**A save is the party waking at home from a rest** — at sunrise, or later that day
when they slept until rested. Home is `SimState.Home` — wherever the party last
slept, which is always a `Bed` (beds and tents), or the world's spawn until they
first sleep. It is written at every such wake (`GameClient.AutosaveAtWake`: bed
sleep, Ruby Rosaries return-home, death wake) — there is no manual save —
and a load reproduces that wake: it starts the world the header names
(`WorldState.Origin`), sets the clock to the saved `WorldClockDays` and spawns the party at home in plain play. Death wakes and the Ruby Rosaries go to the same home. So
**nothing a rest resets is saved** (health, transient effects, mobs, dropped loot,
weather): the load re-derives it the way a real wake does.
A rest revives every dead mob EXCEPT one whose spawn entry has
`respawnsOnRest` off (always so for an `NpcSpawnEntry`): an individual stays dead,
and the save carries that through the entity diff like any other change.
A mob killed in play leaves no node once its chunk unloads; one PLACED dead
(`MobSpawnEntry.dead` → `MobSimState.PlacedDead`) is a body that re-spawns as a
corpse every load and never revives.
Mid-day saves are a likely later extension.

The header is read before a world exists (`SaveGame.Read` → `SaveFile`), then
EntitySerializer's shared resource table (so references resolve exactly as a
`.hike`'s do, authoring-document forks by value), then the body, applied in three
ordered steps at the points in `GameClient.Init` where what they restore exists.
**A day's randomness is `WorldState.DailyRandom(salt)` — a pure function of the
run seed (`RunSeed`, picked at New Game, in the header) and the day** — so a
load reproduces the day's weather and well-rested pick with no generator state
saved; give any new per-day roll its own salt rather than a long-lived `Random`.
Today the body carries the party (members rebuilt from their
`PlayerState.Template` plus runtime fields and provisional knowledge), the party
knowledge and map chart, each member's node state
(`Player.WriteMemberSave`: inventory, effects acquired in play that outlast the
dawn, non-transient buildups, health),
script variables, the quest log and treasure maps. **What a spawn re-derives is
never saved** — traits, the well-rested buff and buildup-armed instances come back
from the member and the restored meters, and saving them too would double them.
**World entity state is saved by CONTENT DIFF, not dirty flags:** Main hashes every
chunk's entity bucket as the world is built (`WorldState.EntityBaseline`), and a
save writes each bucket whose serialization no longer matches — whole, so removed,
added and moved entities need no identity — plus the persistent list (companion).
Nothing that mutates an entity has to remember to mark it. A node that keeps state
on itself until it exits implements `ISyncsSimState`, and `Sim.FlushLiveEntities`
runs before every save — **a new such entity must implement it or its state is
silently stale in saves.** On load the saved buckets replace the built ones (after
the worldgen cache write, so the cache stays pristine), and `SaveFile.ReconcileStamps`
re-stamps their entity-owned voxels (a door left open) with an incremental relight.
**A save is bound to the exact build of its world** (`WorldOrigin.Fingerprint`: a
`.hike`'s `WorldFile` BakeId, a generated world's worldgen fingerprint) and is refused
against any other — re-baking the painted world invalidates saves. **A save that is not exactly
`SAVE_VERSION` is rejected, not upgraded** (see Priorities). `autoload 1` loads
`savepath` straight from launch, the twin of `autostart`.

### The Day Clock (`WorldState.WorldClockDays`, `Sim.cs`, `Sim.PartyLifecycle.cs`)

**Time runs continuously; a night ends at dawn whether or not anyone sleeps.**
`WorldClockDays` is the one in-world clock — days since the run's first sunrise,
each whole number a sunrise, only ever increasing. `TimeOfDay01` and `DayNumber`
are derived from it. Everything that advances it (the per-frame tick, a nap, the
sleep skip, the `time_of_day` / `next_day` verbs) goes through
`Sim.AdvanceWorldClockTo`, so no path can skip a dawn.

Two events, and the split is the design:

| Event | When | Owns |
|---|---|---|
| `Sim.OnDawn` | the clock crosses a sunrise — in play, a nap, or a skip | the day's weather roll, the fairy daily budget, world-script `OnDawn` |
| `Sim.OnRest` | the party sleeps to sunrise, returns home by the Ruby Rosaries, or wakes from a death | `ResetSpawns`, the well-rested draw, pet dismissal, "Return to Camp", world-script `OnRest` |

- **Every sleep is `Sim.Sleep(ESleepLength, SleepComfort)`, and it is a rest exactly when it
  reaches the next sunrise** (skip, rolling that dawn, then the rest work). The
  party wakes AT that sunrise, except `UntilRested`, which dozes on into the day
  until the controlled member's fatigue is gone. Every sleep heals per hour slept ×
  sleep quality, at the bed's rate; the Ruby Rosaries heal nothing. Bed,
  tent, the Ruby Rosaries and the death wake all go through it; anything that
  happens on lying down (lanterns go out) or on a rest belongs there, never
  beside one caller.
- **The party sleeps only at a `Bed`** (a bed or a tent — a new one is a scene on
  `Bed` and a `BedSpawnEntry`), which opens `SleepScreen`. ANY sleep there, a nap
  included, makes it home, and lying down banks field knowledge as arriving at a
  camp does (`GameClient.CommitCamp`). Home has its own marker on every map
  (`SimData.homeMarkerIcon`). A bed is a camp station (`ECampService.Sleep`,
  joined like any other — it keeps its own sleep screen and has no camp-screen tab).
  Sleeping at one whose campsite `HasWater` — set at bake when a well (a fountain
  that quenches thirst) or a drinkable waterfall's pool lies in its radius — fills
  every member's thirst and water flasks on lying down (before the sleep's quality
  is read) and again on waking.
- **A campsite is the camp; its stations are doors into it.** `CampsiteSimState` owns
  the stash and the job queue. A campfire, cookpot, crafting station, anvil and stash
  are each a `CampStation` (`CampStationSpawnEntry`) with ONE `ECampService`, set by the
  shared file, and own neither. A bed or tent is a station too (`BedSimState`,
  `Sleep`) that keeps its own `Bed` node and screen. **A camp offers exactly what its stations do** — a
  stash only where one of them is a stash (`CampsiteSimState.Stash` is null
  otherwise), and a campfire whose camp offers nothing has no prompt once lit. There is
  no party-wide stash: items stay at the camp they were left in. A removed job refunds
  the way a finished one is collected, so a camp without a stash never refuses one.
  - **Every station belongs to exactly one campsite**, joined in
    `WorldFinish.LinkCampsites` and stored as `CampsiteId`: the nearest
    `CampsiteSpawnEntry` (an invisible marker with a `radius`, drawn as a ring in the
    painter) covering it, else a campsite of its own. `standalone` on a placement opts
    out of a radius. Never give a station its own stash or queue for the lone case.
  - **Any station opens the one `CampScreen`, on its own tab**; TabLeft / TabRight reach
    the rest. A tab is there while a station of that service is `Ready` (lit, or
    `hasFire` off). Only a scene with `_makesCamp` (the
    campfire) makes camp. The screen owns the inventory, info panel, count picker, hints
    and queue; `RepairPanel`, `CraftingPanel` and `StashPanel` are handed them
    (`BindShared`). Crafting and Cooking are both a `CraftingPanel`, split by
    `RecipeData.cooked`.
  - What the queue finishes goes straight to the player while the screen is open
    (`CraftQueue.Collector`: the open inventory tab, then any other grid, else it bursts
    from the station in use); with nobody there it waits in `CraftQueue.Completed`
    (unlimited, so a queue never blocks) until the screen next opens. Time keeps running
    under the screen, and taking damage closes it. A `StationHud` shows the job timer
    over the kind of station doing the job, and a mark over every working station while
    anything is waiting.
  - A campsite has no node in a game, so reach it through `CampStationSimState.Campsite`
    or `Sim._campsites`, never a scene lookup. A lit fire never goes out.
- **`DayNumber` times nothing.** Every in-world deadline is an absolute
  `WorldClockDays` value: a status effect's sunrise cutoff
  (`StatusEffectState.endsAtDawn` — from the effect's own `endsAtDawn`, or
  imposed by its source: a forge grants for the day), each spoil cohort, the regrow deadline of berry trees,
  forges, fountains, mend stones and forage. The only reads of `DayNumber` are RNG seeds.
- **Nothing a rest or a campfire does refills oil.** Oil lives on the member
  (`Player._oil`, out of `PlayerData.oilCapacity`; any belted lantern burns it)
  backed by carried oil flasks (`FlaskData`): burned member-first, refilled
  member-first (droplets,
  the Lantern Oil consumable), and filled to the brim only by an oil fountain
  (`RefillLanternOilEffect.fillCompletely`). Water flasks extend thirst the same
  way and a well refills them. Flasks are the only way to carry more — there is
  no oil overflow.
- **A health fountain heals past the max** and keeps the overflow as
  `BonusHealth`: spent first by every kind of loss (blood costs included, and
  never refunded by blood regen), untouched by capped heals and by changes to
  the max, and itself capped (`PlayerData.maxBonusHealth`). Potions and spells
  cap at the max.
- **A mend stone (`MendStone`, `mend_stone.tres`) repairs one piece of gear the player
  picks, free and at once, then refills by sunrises like a fountain.** Only a repair
  starts the cooldown, never opening its `MendScreen`. What a refilling station looks
  like while ready is a `ReadyLook` child, shared with `Fountain`. `setup mend_stone`.
- **A `[TimeOfDayCurve]` must read the same at 0 and 1** — the wrap is played,
  not hidden behind a fade, so `resource_check` refuses a curve that would jump.

### Death (`GameClient.RespawnAtHome`, `scripts/Sim.DeathSacks.cs`)

**No party member is ever lost, and there is no game over.** A death goes black,
shows a Respawn prompt, and is then the same sunrise wake as any other: the
fallen member's unequipped gear (`Inventory.TakeDeathDrop` — everything in the
backpack an equip slot doesn't point at, belted items included; worn gear and
belted lanterns stay on the body) is
left in a `DeathSack` where they fell (their last solid footing if they died in
water or mid-air), the party rests, wakes at home, the game
autosaves, and play resumes. Unbanked
knowledge is kept. Walking back to the sack is the whole price.

- **The sack is not dropped loot**, so `ResetSpawns` leaves it, and a save carries
  it through the chunk content diff like any entity. Opening it spills the
  contents as ordinary dropped pickups — which the NEXT rest does sweep.
- **Its grave marker is drawn from `Sim.DeathSacks`, not a node.** A sack is
  almost never resident while the map is open (the party wakes far away), so a
  child `LiveMapMarker` would vanish with its chunk. The index is derived from the
  entity buckets in `Sim.Initialize` and kept by `DropDeathSack` / `OpenDeathSack`;
  any new path that adds or removes a sack must go through those.

### Scripting Variables — Quest Flags / World State (`scripts/data/scripting/`, `scripts/gameplay/scripting/`, `resources/data/worlds/shared/script_variables/`)

A save-persisted bank of named `Bool`/`Int` variables that conditions/actions read and write **by name** to branch mob conversations and behaviors (quest flags, world state, counters). Read via `ScriptVarCondition`/`ScriptVarTransition`, write via `SetScriptVarAction`. Any NAMED entity can be switched off by name — `WorldScriptApi.Disable`, a `disable:<name>` action cell or hook, or the `disable` console verb — a saved flag on its sim state, never derived from a variable. A world's per-world C# logic is a `WorldScriptData` subclass whose hooks (`OnDawn`, `OnRest`, …) act through `WorldScriptApi`. See [scripts/gameplay/scripting/CLAUDE.md](scripts/gameplay/scripting/CLAUDE.md).

### CVars (`scripts/console/`, `scripts/CVars.cs`)

Runtime configuration variables with an in-game console. Add new CVars as `public static` fields in `scripts/CVars.cs` using typed subclasses (`CVarBool`, `CVarInt`, `CVarFloat`, `CVarString`). The constructor auto-registers them.

**Naming is by audience, and the PREFIX is what tab completion groups on:**

- **Anything only a developer uses is `debug_<subsystem>_<what>`** — visualizers, logs, probes, dumps, bisection kill switches, live look-tuning knobs. The word `debug` never appears anywhere but the front (`debug_mob_path`, not `mob_debug_path` or `nav_grid_debug`), and the field is named to match (`CVars.debugMobPath`).
- **A state word goes LAST**: `_enabled`, `_disabled`, `_visible`, `_force` (`debug_water_foam_disabled`, `weather_snow_force`). Never `disable_x` or `no_x`.
- **Player options keep plain names** (`volume_music`, `mouse_sensitivity`, `sneak_hold`) — they are what a settings menu binds to.
- **Things you put into the world are `spawn_*`** (`spawn_mob`, `spawn_loot`, `spawn_lightning`). The other console verbs keep short names (`tp`, `setup`, `setvar`, `exec`, `quit`), as do headless checks (`*_check`), authoring tools (`worldmap_*`, `subscene_*`, `world_*`, `autostart`), and cheats (`invisible`, `reveal_map`, `learn_language`, …). Read values via `.Value` (e.g., `CVars.language.Value`). Set via in-game console, `cvars.txt` config file (project root, runs at startup), or `.Value =` / `.Set()` in code. Action CVars (type `None`) take a callback instead of storing a value.

### Localization (`scripts/localization/`, `resources/localization/`)

`Loc.Get(Loc.Keys.key)` and `Loc.Format(Loc.Keys.key, args...)` with `%0`/`%1` placeholders. Language controlled by `CVars.language`; changing it reloads strings and fires `Loc.OnLanguageChanged`.

**Strings live in ONE central file plus ONE per world folder — never a file per game function.** The central file is `resources/localization/<language>/hike_strings.tsv` (UI and anything code names; it alone generates the `Loc.Keys` enum). Each world folder, `worlds/shared/` included, keeps its own content strings in `worlds/<world>/localization/<language>.tsv` (sign and stone text today). `english/dialogue/<world>.tsv` is GENERATED from that world's dialogue files and must not be hand-edited. All of them load into one flat key namespace (`key\tvalue` columns, header row skipped), every world's whichever is running; a key repeated across two files is reported at load and at build. A row is one line, so a line break in a value is a literal `\n`.

**Only the files directly in the folder generate the `Loc.Keys` enum.** Conversation text is reached solely by `StringName` from a `ConversationData`, so enumerating it would buy no typo-safety and drown the enum.

**Adding strings:** add a `snake_case` key to `english/hike_strings.tsv`, use `Loc.Get`/`Loc.Format`. Search for unlocalised strings via `.Text =` with `$"..."` or string literals.

**In-world language spans.** Authored text that a character SPEAKS or a sign is
written in can switch in-world tongue mid-sentence: `[lang:<id>]…[/lang]`, where
`<id>` is a `LanguageData.id` registered on `SimData.languages`, or the reserved
`common` for the common tongue (understood by everyone — no language at all).
Text outside a span is in the line's default language: the speaker's, or the one
an inscription is written in.

```
intro_dying_01	[lang:common]Sanctuary[/lang]... you must find it. My family, …
```

- **Every display path goes through `LanguageText.Render` / `.Comprehension`,
  never `TextScrambler` directly** — the markup has to be stripped even when
  nothing is scrambled (fluent player, unlanguaged sign, no player at all), and
  each span scrambles against ITS OWN language, so a fluent Vyeshal speaker still
  can't read a Muddish word quoted inside a Vyeshal line.
- A span's Grammar shuffle stays inside that span, so a recognized word holds its
  place and the fragments around it jumble on their own — the anchor is the point.
- **Spans do not nest**, and the tags work in an `InscriptionData`'s `text`
  (signposts, knowledge stones) exactly as they do in the tsv.
- **Narration is `[narrate]…[/narrate]`** — a stage direction inside a spoken
  line (`[narrate]He points to the tent.[/narrate]`). It is in no language: never
  scrambled and excluded from `Comprehension`, so it doesn't change the speaker's
  language or move an `understands` gate. The speech bubble is a `RichTextLabel`
  fed `LanguageText.RenderBbcode`, which draws it in italics; plain `Render`
  shows it unstyled, and `Strip` drops the tags (player choices).
- **A control is `[input:<id>]`**, never a button name typed into the text
  ("Use [input:sneak] to sneak"). The id is a row of the game's ONE
  `ControlSetData` (`resources/data/gui/controls.tres`) — the same rows the
  controls screen lists, composed by the same `ControlSetData.TryCompose`, so a
  line and that screen cannot disagree. It is replaced at display time with what
  performs the control on the device in use NOW (`InputDevice.Current`):
  "LMB+RMB" on keyboard, "RT" on a pad. Which action does it on which device is
  the row's business, never the text's. Glyphs come from the live InputMap, so
  `InputBindings`' code-owned bindings show with nothing in `project.godot`. A
  token, not a span: it may sit inside a language or narration span, is never
  scrambled or scored, and draws bold. The build warns about an id no row has;
  whether a row is BOUND on each device only the running game knows, and it
  logs an error where it renders. Resolved when the line is rendered, so a
  bubble already on screen keeps the glyph of the device it opened on.
- **The player's name is `[player_name]`** — the controlled member's
  `characterName`, a token like `[input:]` (never scrambled or scored), drawn
  plain. A conversation renders each paragraph as it BEGINS, not the whole
  branch up front, so a paragraph after the one whose `on complete` runs
  `name_player` already reads the new name.
- **Spoken and inscribed text appear in a `SpeechBubble` over the source's
  `hudPosition`**, never a screen-anchored box — NPC lines, and knowledge
  stones through `Hud.ShowReadable` (a one-line, response-less run
  of `ConversationController`). Only the player's choices stay in a box. The
  bubble reserves its final size from the first character: a transparent copy
  of the whole line (`sizerLabel`) is what it lays out around, so it must stay
  VISIBLE — a hidden control contributes no minimum size. Discovery banners
  raised while a bubble is up — or while `ShowReadable`'s render callback
  teaches — are held until it is dismissed, so a lesson never lands on top of
  the text that taught it.
- **The exceptions are SIGNPOSTS and BOOKS: a `Signpost`, and a knowledge
  source whose scene sets `_readAsPage`, open `BookPage`** (`Hud.ShowPage`) — prose on a parchment
  page, headed by the inscription's optional title (`InscriptionData.titleKey`,
  keyed `inscription_<file>_title` beside its text; same language, so it
  translates on the same clock). When the read teaches the language the prose is written in, the page
  carries that language's learn label and meter and DROPS its discovery banner
  (`Announcement.subject`); the prose translates as the meter fills
  (`TranslationAnimator`). The meter is the clock: each word, number and
  position reveals when its scrambler hash drops under the coverage sampled at
  the meter's value (`LanguageData.SampleCoverage` — never the memoized
  `ComputeCoverage`, which a continuous value would grow forever). Letters land
  one by one with a flicker; the word order's moves are planned up front and
  play one crossfaded swap at a time, spaced evenly across the fill. **The text
  resolves exactly when the meter is full** — `BookPage._fillSeconds` is the
  whole animation. **It draws from `TextScrambler.ScramblePlan` /
  `ScrambleState`, the same structure `Scramble` flattens**, and checks that its
  last frame equals `Scramble` at the final amount — a change to the scrambler
  that breaks that reports an error rather than drifting silently.
- **A language is learned in LESSONS, and a lesson IS its source.** What
  teaches names a `percent` of the language (a stone ~33, a book 20, a
  signpost 10): an `InscriptionData` (read on a signpost, stone or book — 0, the
  default, teaches nothing), a scroll's or an action's `LanguageTeachable`, or
  a `teach:language` cell. The party keeps, per language, each SOURCE it has
  learned from — the resource's path (`Player.LessonSourceKey`), in
  `Knowledge.LearnedLessons` — so one inscription standing in three places, two
  copies of one scroll, or a lesson held both banked and in the field counts
  once, and two different sources always add. There are no lesson numbers. A
  source with no path (built in code, or a placement fork stored by value)
  cannot be told apart from another and is refused with an error, which is why
  a knowledge source's `teaches` does not offer a Language kind — its lesson is
  its inscription. The amount LEARNED is the sum, linear and capped at 100%
  (`Player.ComputeLanguageLearned` — the banner's "Vyeshal Learned 0% → 40%"
  and the `understands` gates' number). Only the RENDERING goes through the
  language's own curves (`vocabularyCurve`, `grammarCurve`, `numbersCurve`)
  into a `LanguageCoverage`, which `TextScrambler` compares a stable hash
  against: per WORD (vocabulary), per word POSITION (grammar — the loose ones
  lose punctuation and are rotated so none lands home) and per NUMBER. So
  nothing un-reveals as more is learned. A `LanguageTeachable` defaults to
  100%, "the whole tongue".
- **A span renders in its language's own script** where that language has a
  `glyphBase` — see "Checking That the In-World Scripts Still Render". A line
  mixing tongues therefore mixes scripts, resolved per glyph by the font's
  `fallbacks`, with no markup and no change to any call site.
- **The script is learned glyph by glyph.** `LanguageCoverage.glyphs` comes from
  `LanguageData.glyphsCurve` like the other aspects (Vyeshal and Muddish reach
  every glyph at 35% learned), and each of the 36 glyphs is known by its own
  stable hash. A character is always drawn as its glyph — the same glyph in known and
  unknown words — and reads as itself only when its word (or number) AND its
  glyph are both known. So an unknown word stays wholly in the script, and early
  on a known word comes through only partly. `Comprehension` scores a word by
  the share of its characters that read, so glyphs count toward it.
  In a book, every copy of a glyph in a known word flickers and lands together.
- Balance, nesting and unknown ids are checked at build time — hand-written strings by
  `tools/loc_generator`, dialogue by the conversation importer, both through
  `TextMarkup.Check` — a warning, never a build failure, so half-authored text
  never blocks a playtest. Text authored in a `.tres` isn't covered; that only
  errors at display time.

### Conversations — one TSV per character (`scripts/data/conversation/`, `tools/conversation_import`)

**The source of a conversation is a TSV, not a `.tres`.** One file per character at
`resources/data/worlds/<world>/conversations/<character>.tsv`, the only copy. The
build (`tools/conversation_import`) turns it into `<character>_conversation.tres`
beside it plus `resources/localization/english/dialogue/<world>.tsv`. Both outputs
are GENERATED — never hand-edit a conversation `.tres` in the Godot inspector, the
next build overwrites it.

Columns, all 13 in every file: `id  name  description  options  player  conversation key  goto  language  condition  on start  on complete  notes  text`.
A row is one NPC turn or one player choice, and the bipartite graph the runtime
wants falls straight out of it:

| Column | NPC row (player blank) | Player row (player non-blank) |
|---|---|---|
| conversation key | `ConversationBranch.name` | the `ConversationResponseGroup` this choice sits in |
| goto | `branch.exitGroup` — blank ends the conversation | `response.destination` — blank ends it |
| language | `branch.language` — blank = whatever the NPC last spoke (the speaker's own to start) | `response.language` — blank = whatever the player last spoke; until they pick a languaged choice, the NPC's current tongue |
| condition | *(none — a branch has no condition slot)* | `response.condition` |
| on start | `line.startActions` — as THIS paragraph starts typing | `response.startActions` — as the choice is offered |
| on complete | `line.completeActions` — as the player advances past THIS paragraph | `response.completeActions` — as the choice is picked |
| text | one `ConversationLine` of `branch.lines` | `response.textLocKey`; blank = a silent choice |

- **The file name is the character's name**: lowercase, and unique across every
  world, because `<character>_name`, npcvar names and new ids are built from it.
- **`id` is permanent and IS the row's loc key.** Leave it blank on a new row and
  the build writes one into the file (`<character>_` + 6 characters). Never change,
  copy or reuse one: rewording a line, moving it or renaming its branch keeps its
  id. A duplicate is an error.
- **`notes` is for authors only** and is never compiled.
- **A spreadsheet can edit these files** (Excel, LibreOffice), and so can a text
  editor or an agent. Reload the file after a build that assigned ids — saving an
  old copy blanks them, and those rows get new ones. A line break in a value is a
  literal `\n`; a tab inside a value is an error.
- **Any code that reads or writes these files goes through the shared model** in
  `scripts/data/conversation/authoring/` (`DialogueReader`, `DialogueWriter`,
  `DialogueCompiler`). It must stay plain C#, because tools compile it without Godot.
- **`<character>.layout.json`** beside a file holds node positions for the dialogue
  editor. The build never reads it.
- **The Dialogue Editor** (main menu; `scripts/authoring/dialogue/`) is thin views over
  one `DialogueWorkspace`. A view implements `IDialogueView` and changes rows only
  inside `Workspace.Edit` / `Type`, which is what gives it undo, saving and the other
  views' repaint. Logic that needs no Godot goes in the workspace and its tests
  (`tools/dialogue_tests`); `dialogue_check` drives the real screen. It refuses to
  rename a branch a world script names, so tag such constants `[ConversationKey]`.
- **The Script tab edits a character as it reads** (`DialogueScriptView`): the lines
  get the width, and what a line or branch does is a short mark beside it, with the
  plain English on hover. Ctrl+Enter splits a paragraph at the cursor,
  Ctrl+Shift+Enter adds a line after it, Ctrl+Shift+Delete deletes it (Delete in the
  Rows tab). Deleting a branch's first row hands its name and branch fields to the
  next row of that branch; it is refused while a `goto` or a world script still names
  the branch, and asks first when the id may be written outside the dialogue. `[`
  completes markup, and the colouring comes from `TextMarkup.Scan`, the same scan
  `Check` uses. The marks are glyphs in the UI font, which is Latin-1 only, and
  `dialogue_check` fails on one it lacks.
- **Search and shop lines.** Ctrl+Shift+F opens the Search tab under the views (text,
  notes, names and commands, one world or all; a result selects its row). The Shop
  tab is a form of the 22 `ShopMoment`s per character: typing creates or edits that
  character's own `shop:` row, emptying a box removes it. A blank moment shows the
  default merchant's line (`SimData.merchantDefaults`, a character of its own)
  greyed and never copies it in.
- **The Graph tab is where flow is designed** (`DialogueGraphView`, between Script
  and Rows). A node is one box with no title bar; its first row is its head, entered
  by the dot on its left. A branch starts collapsed to its head (name, marks, `+`)
  and is left from that row; `+`/`-` is session state, never written. A group of
  choices and the Start never collapse: each choice is one line (`>` or `?`, full
  text on hover) with its own dot. Drag a dot onto a node to link, a link's end off
  to break it, into space to make a branch or group there. Grip or Alt+Up/Down
  reorders. Middle-drag pans, done by the view itself because GraphEdit's own pan
  stops at a wheel event mid-drag. Moving a node writes only
  `<character>.layout.json`; Arrange clears it. Logic: `DialogueGraph` and
  `DialogueStructure.Move` / `Link` / `AddNode`, tested in `GraphTests.cs`. Marks and
  hints are `[Export]`s on `DialogueEditorData`.
- **The flow is `ConversationRunner`**, which knows nothing of the screen. It reads
  the world through `IConversationWorld` and hands every action to its
  `IConversationHost`; `ConversationController` is the game's host and the only one
  that runs actions. The dialogue editor's Play tab is the other host: each play
  starts from a new game's state, actions are listed and never run, and only
  variable writes apply, to its own state. Order lives in the runner — never fire
  actions from a host.
- **`name` and `description` describe the CHARACTER**, once each, on any of its rows
  (`ConversationData.nameLocKey` / `descriptionLocKey`, text under `<character>_name` /
  `_description`). The panel's name box shows the description until the party knows
  the name, the name after, and hides for a source with neither. The `learn_name`
  action teaches it — `Knowledge.KnownNames`, keyed by the `ConversationData`, so
  provisional until camp like every other lesson.
- **A blank conversation key on an NPC row continues the branch above** — another
  paragraph.
- **`goto`, `language`, `condition` and `options` describe the BRANCH, not the
  paragraph they sit beside, and may be written on any of its rows** — one each
  per branch, and a second one is an error naming the row that claimed it rather
  than a silent overwrite.
- **`options` is `;`-separated keywords**: `undismissable`
  (`ConversationBranch.dismissable = false` — `ui_cancel` does nothing while
  that branch's lines or its chooser are up, so it can only be read through);
  `scripted` (a world script opens or says this branch, so nothing in the file
  leads to it). An unknown keyword, or options on a player / `entry` / `shop:`
  row, is an import error.
- **`on start` / `on complete` belong to the ROW they sit on**: a paragraph, or
  a choice. "After the NPC finishes talking" is the LAST paragraph's
  `on complete`, which fires before the exit group's chooser is built — so an
  action that closes the panel (`open_shop`) there suppresses the chooser. A
  choice's `on start` fires each time the chooser offers it (only if the player
  can actually pick it). Actions on a row with no text are an import error —
  there is no paragraph to hang them on.
- **A conversation opens with one grunt** (the speaker's `VoiceData.talk`);
  `vocalize` in an `on start` cell adds one to any paragraph or offered choice,
  cutting off a grunt still playing.
- **A conversation opens on the first branch, top-down, whose `condition`
  passes**; the first unconditional branch is the fallback and ends the walk, so
  a greeting with gated variants reads like a switch (`intro_innkeeper`,
  `intro_watchman`). A branch's condition gates ONLY the opening — the runtime has
  no branch condition — so a response that `goto`s a conditioned branch is an
  import error, as is a conditioned branch below the fallback (it can never open).
- **`entry` is a reserved conversation key**, for the openings a branch condition
  can't say: an opening with its own actions (`on start` only — an `entry`
  row has one moment), or one branch opened several
  ways. The row declares a `ConversationEntry` (`goto` = the branch it opens on,
  `condition` gates it, no text), walked in file order, and a character that has
  any replaces the branch-condition rule wholesale — mixing the two is an error.
- **Every action and condition is one descriptor in
  `scripts/data/scripting/CommandRegistry.cs`**: its written form, parameters,
  plain-English preview, the class it becomes, whether it needs a speaker, is safe
  to repeat, or closes the conversation. The build, painter placement hooks (see
  "Placement hooks" in [scripts/worldmap/CLAUDE.md](scripts/worldmap/CLAUDE.md)) and
  `worldmap_check` all read it, so a new command is a descriptor plus its
  `ConversationAction` / `ConversationCondition` class; the dialogue tests name
  anything else it needs. It must stay plain C#. **`HookId` numbers are stored in
  `.hike` files — never change or reuse one.**
- **`condition` and action cells (`on start` / `on complete`) NAME an authored `.tres`**, `;`-separated for
  several, resolved from `dialogue_scripts/<kind>/` (a verb with no
  proper noun in it — `open_shop`, `recruit_to_party`), then
  `worlds/shared/conversation/<kind>/` (the game's own, where a verb names a
  proper noun of the fiction), then the world's own folder, each shadowing the
  last. A new
  gate becomes available to authors by existing, and the same gate is reusable
  across every NPC — which is the whole reason the cell is a name and not a
  parsed call.
- **A quest flag is written INLINE in those cells instead**, because there is
  nothing reusable to name: its whole content is (variable, op, value).
  `npcvar:<name>` is the speaking character's own flag, namespaced with their
  name (`npcvar:customs` on `intro_watchman` is `intro_watchman_customs`) and
  DECLARED by using it — the importer collects every one into the generated
  `worlds/shared/script_variables/npc_variables.tres`, which sits alongside the
  hand-authored registry in `SimData.scriptVariables`. `var:<name>` names a
  globally authored variable instead and must already be declared, so a typo is
  an import error rather than a gate that is silently always false. A condition
  cell reads (`npcvar:customs`, `=true`, `!=true`, `=2`, `>=2`, `<2`; a bare
  name means `=true`); an action cell writes (`=true`, `=false`, `=<int>`,
  `+=<int>`).
- **A language gate is written inline too**: `understands>=60%` /
  `understands<100%` in a condition cell, or `understands:<id>>=60%` to name a
  language other than the speaker's. It reads how much of the language AS A
  WHOLE is learned (`Player.ComputeLanguageLearned`: the linear share of its
  lesson weight held — the number the learn banner shows), not the line about
  to be spoken, so one threshold reads the same for every speaker of that
  tongue. Only `>=` and `<` exist — the gate and its negation.
- **A gift is written inline too**: `spawn_loot:<item> [count]` in an action cell,
  spelled exactly like the console's `spawn_loot` verb and resolving the item the same
  way — the basename of a `.tres` under `resources/data/items/`, or under the
  dialogue file's own `worlds/<world>/items/` (see "A world's own files" above). The importer
  emits the `DropLootAction` and its `ItemCount` / `ItemDescriptor`, so the
  speaker drops the item at their feet and the player picks it up, which is
  where a scroll or a potion does its real work. **An authored action `.tres` is
  still right when the gift is not anonymous** — `ItemDescriptor` mods or a
  level (a Fragile bomb), or several items that are one named concept reused
  across NPCs. A plain one-item handover is not that, and should not cost three
  nested resources to say.
- **A lesson is written inline too**: `teach:<kind> <name> [percent%]` in an
  action cell, where `<kind>` is one of `language`, `recipe` (how to
  make an item, meals included), `region`, `item` (reveals its real name)
  or `bestiary`. The kind picks the namespace, so
  a name can never be ambiguous and the cell says what it means; the name is the
  `.tres` basename, except a language, which is its `LanguageData.id` — the same
  spelling the `language` column and `[lang:]` markup use. Only a language takes
  how much it teaches (`teach:language vyeshal 10%`); leave it off to teach the
  whole tongue. The cell IS the lesson: the importer names the generated
  concept after the row's `id` (`Teach_<id>_…`), so it keeps its identity when
  the line is reworded, moved or its branch renamed, teaches once however often
  it is picked, and two cells are two lessons. The importer emits the `TeachAction`
  and its `TeachableConcept`, one per token. **An authored action `.tres` is
  still right** when the lesson is a named concept reused across NPCs, grants
  several things at once, or teaches one of the
  two concepts whose payload is authored TEXT rather than a resource reference
  (`ScriptFlagTeachable.conceptName`, `TreasureMapTeachable.treasureName`).
- **A quest is written inline too**: `start_quest:<name>` / `complete_quest:<name>`,
  the basename of a `QuestData` under `worlds/shared/quests/` or the dialogue file's own
  `worlds/<world>/quests/`. Starting is a no-op while the quest is active or once
  its `completedVariable` is set; completing ends it on the next quest tick like
  a self-completed one. A goal the game cannot observe is a `ScriptedQuestData`,
  which only `complete_quest:` (or a script) ends.
- **A status effect is written inline too**: `add_status:<name>`, the basename of
  any `StatusEffectData` `.tres` (a world's own shadows an unscoped one), put on
  the player spoken to (`AddStatusEffectAction`). A trait given this way is
  Persistent and not Transient, so it is saved with the member's acquired
  effects and no rest clears it. Placement hooks take it too. Re-giving follows
  the effect's own `maxStack` — a trait is not doubled.
- **A speaker's exit is a brain node**: `behavior:<node>` switches the speaker
  into that node of its brain (`SetSpeakerBehaviorAction`) — the NPC fairy's
  `Escape` vanishes her with the wild fairy's own escape data. Unchecked at
  import (the species is chosen on the placement); `worldmap_check` and every bake
  check it for each placed speaker. A walk-somewhere-then-act exit is more brain nodes, not a new action.
- **Teaching is idempotent but reaching it is not** — `TeachableConcept.Teach`
  returns false on a re-teach, so a repeatable response grants nothing twice.
  What still needs gating is the FICTION: a tongue taught on an unconditional
  `greeting` is learned by walking up to whoever speaks it. Put the lesson on a
  player choice, or gate the entry on an `npcvar:` the same response writes.
- **`DropLootAction` is not idempotent** — a response the player can pick twice
  drops twice, so a one-time handover pairs the gift with an `npcvar:` write and
  gates the ENTRY on it (`intro_watchman`'s `customs` is the worked example).
- **A row's loc key is its `id`.** Many older ids look like
  `<character>_<branch>_<NN>`; that is only where they came from, and it stays
  put when the branch is renamed. A silent choice has an id but no text, so its id
  is not compiled.
- **`isPrimaryGroupEntry` is derived** — the first branch that reaches a group is
  its canonical introduction, matching the runtime's own implicit fallback.
- **An error in any world's dialogue writes nothing at all, new ids included, and
  fails the build**: a dangling `goto`, a duplicate branch or id, an unknown
  language / condition / action. Hand editing invites exactly those typos and
  nothing else guards them. So does a character the UI font has no glyph for.
- **What a file says that will not play as meant is a warning** (`DialogueValidator`),
  never a build failure: a branch nothing reaches, a chooser that can come up empty, an
  undismissable loop, a gift the player can take over and over, a variable only tested
  or only written, a line over 18 or 25 words. **A false warning is worse than a missed
  one** — a check that cannot be sure stays quiet. See the validator section of
  [docs/dialogue-build-log.md](docs/dialogue-build-log.md) before adding one.
- **A world script can SAY a branch** by its conversation key
  (`WorldScriptApi.Say`): typed over the character as a standing line, never
  dismissed by a press. Such a branch is reached by no `goto`, so give it the
  `scripted` option or the importer warns that nothing leads to it. It must have no choices
  and no line actions except `vocalize` in an `on start` cell, which plays the
  speaker's talk clip as that paragraph types (`ConversationBranch.CanBeSaid`, held by
  `worldmap_check` for every `[ConversationKey]` constant with `IsStandingLine = true`) — see [scripts/gameplay/scripting/CLAUDE.md](scripts/gameplay/scripting/CLAUDE.md).
- **`reappear:<place>`** in an action cell vanishes the speaker and fades it back
  in at a named place (`ReappearAction`) — any named painter placement, usually a
  `waypoint`. Unchecked at import; `worldmap_check` (and every bake) holds it
  against the world's placements.
- **`disable:<name>` / `enable:<name>`** in an action cell switches a named
  placement off or on (`SetEntityDisabledAction`) — a trigger box stops firing,
  an interactive stops being usable. Put it on the line that ENDS what the
  thing was for (`disable:this_way3_talk` on the festering man's greeting)
  rather than writing a variable for the box to watch. Placement hooks take it
  too. Unchecked at import; checked by `worldmap_check` like `reappear:`.
- **`vanish`** (an action file, `dialogue_scripts/actions/vanish.tres`) makes the
  speaker rise, fade and stay HIDDEN — saved, out of every query — until a script
  `Reappear`s it. `behavior:Escape` is the wild fairy's getaway and deletes the
  mob for good; a story character that must come back vanishes instead.
- **`name_player`** (an action file) opens a text box to name the controlled
  party member and HOLDS the conversation until a name is confirmed
  (`ConversationController.Hold` / `Release`), so the next line follows from it.
  The name is `PlayerState.characterName` and is saved. Keyboard only for now.
- **`shop:<moment>` is a reserved conversation key** — one row, text only, is
  what the character says at that moment of the trade screen
  (`ConversationData.shopLines`). The
  moments are `ShopMoment`, one list the importer compiles too, so an unknown
  moment is an import error. A moment a merchant leaves out falls back to
  `SimData.merchantDefaults` — the default world's `merchant` character, which
  has only `shop:` rows. The line is spoken in the merchant's own language like
  any conversation line.
- **A conversation's uid is preserved across a rewrite** — `placements.tres` and
  `NpcSpawnEntry` reference it by uid, so the importer carries the existing
  `[gd_resource uid=...]` over. A brand-new conversation is written without one
  and Godot assigns it on the next editor scan.

### Mob AI System (`scripts/gameplay/MobAI.cs`, `scripts/data/behaviors/`, `scripts/gameplay/behaviors/`)

Per-mob hierarchical state machine driven by polymorphic Resource data — `BrainData` holds `BehaviorNode`s (a `BehaviorData` tuning subclass + gated transitions), and `BehaviorBase` runtime instances tick at 60Hz against perception slots in `MobSimState`. See [scripts/gameplay/behaviors/CLAUDE.md](scripts/gameplay/behaviors/CLAUDE.md).

### Strays and Nests (`Sim.EntityStreaming.cs`, `Sim.SpawnLifecycle.cs`, `Mob.Nest.cs`)

**A mob's node lives and dies with its HOME chunk's list — the one it was filed
in — not the chunk it stands in.** Two rules follow:

- **A mob dragged out of range is a STRAY, not a pop.** When its home chunk
  unloads while its encounter is still warm, the node moves to `Sim._strayMobs`
  and its state stays filed at home. It goes once `Mob.IsEncounterCold` holds
  (the player has lost it AND it has calmed: perception relaxed, no search, no
  pursuit) — the same test `CleanupOffConditionMobs` uses — and is put back at
  its spawn post (`Mob.DespawnHome`). A home chunk that reloads first takes the
  live node back (`AdoptStray`). A rest and the scene editor never make strays.
- **A nest is a Mob whose species has a `NestData`.** Its brood is a COUNT on
  its state (`NestState.BroodCount` + `NextSpawnMs`, saved), never a set of
  saved mobs: the bodies are transient, linked back by a plain reference
  (`MobSimState.BroodOf` — sim states outlive streaming, and nothing about a
  brood is saved), and filed in the NEST's chunk list (`Sim.SpawnBrood`) so they
  stream with it. Only a death lowers the count; a body that unloads alive went
  home. The deadline is on the sim clock, so a nest refills while unloaded and
  catches up when it loads, placing missing bodies in a ring away from the
  player; later ones come out in a tighter ring beside it — never AT the nest,
  because **a body's spawn point is its home**: it rests in
  `NestData.broodBehavior` (Wander) around that spot. `setup rat_nest`.
- **A brain transition to its `idleBehavior` lands in the mob's RESTING
  behaviour** (`Mob.ResolveTransitionDestination`: `initialBehavior`, else
  `MobData.defaultBehavior`, else idle), so a wanderer resumes wandering after a
  fight. `ForceBehavior` (scripts) stays literal.

### Action System: Weapons, Consumables, Interactives (`scripts/data/actions/`, `scripts/gameplay/actions/`)

A single per-actor `ActionRunner` drives all timeline-based player and mob actions from two authored shapes — `ItemActionProfile` (charge-tier actions for weapons / consumables / mob attacks) and `InteractiveAction` (chests / doors / torches / loot) — both consuming `ItemEvent` timelines flagged by an `EItemEventType` bitmask. See [scripts/gameplay/actions/CLAUDE.md](scripts/gameplay/actions/CLAUDE.md).

### Item Composition & Weapon Status-Effect Mods (`scripts/data/items/`)

Items are customized by **composition, not new `ItemData`** — a spawn source holds an `ItemDescriptor` (`ItemData` + `StatusEffectDescriptor` mods) composed onto the runtime `ItemState`, so **prefer a new mod over a new item variant.** Attacking mobs wield real `WeaponData` weapons (on `SpeciesData.weapons`) through the identical damage + weapon-mod path. See [scripts/data/items/CLAUDE.md](scripts/data/items/CLAUDE.md).

### Runes (`RuneData`, `RuneInscription`, `RuneBoneData`)

Each species has a secret 3–5 rune sequence; a weapon's or armor's inscription matching it adds damage against / resistance to that species, resolved receiver-side. Learned from buried rune bones, each naming a species and rune on its painter placement. See [scripts/data/items/CLAUDE.md](scripts/data/items/CLAUDE.md).

### Stats, Hit Tags & Resistance (`scripts/data/combat/`)

**Two enums for two questions, and a modifier list holds both.** `EStat` is a
plain enum of character stats (MoveSpeed, MaxHealth, FortitudeResistance) —
unbounded, never a mask. `EHitTag` is flags: what a hit IS (Damage, Fire,
Physical, Melee, …) and a status effect's FAMILY (Fire, Poison, Electrical,
Dizzy, Sunlight, Bleeding). A source's `modifiers` is an `Array<Modifier>` of
`StatModifier` (one stat) and `TagModifier` (one tag, always multiplicative).

- **A mechanic tag is the on-switch for its field.** On `DamageData` /
  `ContinuousDamageData`, `blunt` counts only on a `Blunt` hit,
  `armorPenetration` only on `ArmorPenetration`, the knockback pair only on
  `Knockback` — `HitInfo` zeroes an untagged one and the inspector hides it
  (value kept). Anything that ADDS the mechanic to a hit (a weapon mod, a charge
  bonus, a `DamageDataModifier` override) also sets the tag, so resistance to
  it always applies.
- **Resistance to a status applies to its BUILDUP only.** A landed effect's DoT
  is never scaled — not by tags, not by the Armor upgrade. The buildup scale is
  `ComposeBuildupResistance(family)`: the family's TagModifiers ×
  FortitudeResistance × the level resist. Direct hits still scale by their hit
  tags and the level resist (`ApplyResistance`).
- **Fire, Poison and Electrical are one resistance each, covering the hit AND
  the status it causes** — burning is the Fire family, shocked Electrical,
  poison and food poisoning Poison. One `TagModifier`, one row in the UI; there
  is no separate Burning / Poisoned / Shocked tag. Sunlight stays its own family
  (a fire-resistant slime still burns in the sun). `resource_check` refuses a `StatusEffectData` whose `tags` holds
  anything but a family.
- **Knockback resistance is a CHANCE, never a shorter shove**
  (`HitInfo.ApplyKnockbackResistance`): the composed Knockback multiplier,
  clamped to 0..1, is the odds the knockback lands at its full authored
  distance. Weak-to-knockback never shoves farther — a harpoon's pull must stop
  exactly at its standoff. The SHOVE direction is `HitInfo.KnockbackDirection`
  (`knockbackDirection`, else `hitDirection`); `hitDirection` stays the strike's
  travel because blood and stuck arrows follow it.
- **Water and rain put fire out, never the Wet status.** In water every Fire-family
  status ends and none can land; soaking rain only runs its timer faster
  (`Sim.RainBurnOutSpeed` → `StatusEffectController.SetFireExposure`). So gear that
  sheds rain (`EStat.RainSoak`, shown as Wet Resist) never stops its wearer being put out.
- **Both enums are written into `.tres` as ints and are APPEND-ONLY.**

### Rideable Vehicles (`scripts/gameplay/vehicles/`, `scripts/data/vehicles/`)

Board-and-ride vehicles (`Boat` now, mounts later) via the interactive system; `RideableVehicle` carries shared plumbing, subclasses supply physics. See [scripts/gameplay/vehicles/CLAUDE.md](scripts/gameplay/vehicles/CLAUDE.md).

### Audio-Visual Effects (`scripts/utils/Fx.cs`)

**`Fx` scenes are the canonical way to author particles, sounds, camera shake, and screen flashes** — build a `.tscn` on `Fx.cs` and spawn it with `Fx.Create` rather than creating `GpuParticles3D` / `AudioStreamPlayer3D` in code (a raw one under a non-`Fx` root never starts). Purely audio-visual, distinct from the state-mutating `ItemEffect` hierarchy. See [scripts/utils/CLAUDE.md](scripts/utils/CLAUDE.md) (also covers the general `AddChild`/`_ExitTree` node-lifecycle rules).

### Body Temperature & Heat Sources (`Player.Environment.cs`, `scripts/gameplay/WarmthZone.cs`)

**A heat source gives two amounts, and only one of them can make you Hot.**
The body drifts toward `max(ambient, min(ambient + Σwarmth, ceiling)) + Σheat`,
where the ceiling is the player's live hot threshold (resistances and wind
included) minus `PlayerData.comfortMargin`. `Player.ComposeThermalSample` is the
one computation; `debug_temp` prints it and every source in reach.

- **`warmth` is capped, `heat` is not.** A cookpot, campfire or torch is all
  warmth: it rescues a blizzard and still never overheats anyone, because a
  fixed bonus big enough for the one is too big for a swamp. Heat is for the
  things that SHOULD scorch (a fire trap). A source whose heat is under the
  margin can't make a player Hot on its own; over it, it always can.
- **Reach is AIR-PATH distance** (`AirPath.Medium.Heat`, kept ready by an
  `AirPathTracker` per source), so walls and roofs keep warmth on their side
  and a doorway passes a weaker share. `BlockData.heatPassCost` defaults to
  stop, doors included — unlike sound, which a door only muffles.
- **Each amount fades over its own radius** (`warmthRadius` / `heatRadius`,
  smoothstep over the outer `fadeFraction`), so a source can warm a wide circle
  and scorch only up close. Drying fades with whichever reaches further.
- **A source is registered while in the tree, lit or not** (`Sim.WarmthZones`),
  so a cycling fire trap keeps its field; `SetActive` only gates what it gives.
  `spawn_heat <entry> [metres]` places a transient lit one; `setup warmth`.

### Music and sound propagation (`scripts/audio/MusicManager.cs`, `MusicEmitter.cs`, `scripts/voxels/AirPath.cs`, `AirPathTracker.cs`)

**The score is five cues and nothing else; every other piece of music is played BY something in the world.** `MusicManager` (autoload) plays Menu (carried through loading, faded out as loading finishes — before any intro story card), `RegionData.music` every time that region's banner shows (`Hud.onRegionBannerShown`), Sunrise / Sunset on entering those clock windows and on every wake, and Death. There is no combat, daytime, night or camp score, and camping plays nothing of its own (a camp that should have music has a placed music source); a wake belongs to the sunrise cue. The score ducks under audible diegetic music (`diegeticDuckDb`).

- **A `MusicEmitter` is heard by AIR-PATH distance, never the straight line.** `AirPath` floods empty voxels outward from the source (26-neighbour Dijkstra, quarter-metre byte field, worker thread), so music carries over a low hill and out a house's windows and doors but not down a tunnel passing under it — with nothing authored. `AirPath` is medium-agnostic — heat sources use the same flood (see Body Temperature) — and the MEDIUM picks the pass cost: solid blocks stop sound unless `BlockData.soundPassCost` ≥ 0 (closed doors are `Barrier`/`ClearBarrier` at 8 m: muffled, not silenced); `SunOpaque` stops it, because a roof is an entity, not voxels. A path more than `maxDetourRatio` × the straight line (floored at `detourMinStraight`) is cut off — that is what silences the tunnel whose mouth is near the house.
- **An `AirPathTracker` owns each source's field**, and anything that wants air-path reach uses one (`MusicEmitter`, `DripCycle`, `WarmthZone`). It builds the field once the listener is within range + `prefetchMargin` (8 m) in a straight line — the path is never shorter than the line, so the margin is pure lead time and a field is always ready before the source can be heard — drops it a little past that, and rebuilds it on `Sim.onVoxelsChanged` inside its box (a door, a bomb wall). Anything that changes what sound can cross without going through `OnVoxelsChanged` leaves a stale field. **No field yet means silence, never clear air.** Cost scales with range cubed: a 16 m drip field is ~50k cells and ~3 ms on a worker, a 30 m music field ~274k and 15–20 ms. Building at chunk load instead would hold fields for every source in the 80 m entity radius, ~37x as many.
- **A drip classifies its landing from the same field**: path/straight up to `_clearDetourRatio` is clear, up to `_maxDetourRatio` muffled (the `World3DMuffled` bus), past it or unreached silent — a sealed neighbouring passage or another level, with no elevation rule.
- **A placed source picks its track on the PLACEMENT** (`MusicSourceSpawnEntry`, refused without one, like a signpost's inscription). `spawn_music <track>` places a transient one; `setup music` adds `debug_music_emitters`, which logs path / straight / ratio / gain per second.

### Shader Global Uniforms (`scripts/utils/ShaderGlobals.cs`)

Every `global uniform` in a `.gdshader` MUST be seeded from C# at startup before the first material using it compiles — via `ShaderGlobals.Register` (globals also in `project.godot`'s `[shader_globals]`) or `ShaderGlobals.RegisterRuntime` (runtime-only globals). Miss it and you get `Global uniform '<name>' does not exist` or stale values. See [shaders/CLAUDE.md](shaders/CLAUDE.md).

### Minimap (`scripts/gameplay/minimap/`, `shaders/minimap.gdshader`)

One surface heightmap that can be cut open at the camera's cut level — unseen rock and unseen tunnels are the same poche — with an A/B crossfade between cuts. Exploration is a separate per-renderer R8 mask. See [scripts/gameplay/minimap/CLAUDE.md](scripts/gameplay/minimap/CLAUDE.md).

### Scene Editor Undo / Redo (`scripts/editor/undo/`)

The scene editor (`WorldEditor`) authors `.hikescene` files only. Its entities are spawn-entry placements with states as a preview — see "A `.hikescene` stores placements" in [scripts/voxels/CLAUDE.md](scripts/voxels/CLAUDE.md).

Snapshot-on-touch: a tool opens an `EditorEdit` off `EditorHistory`, declares what it is **about to** change (`TouchVoxel` / `TouchScenePlacements` / `TouchSpawn`) before writing, then commits — the edit captures "before" at touch and "after" at commit and drops itself if nothing moved. **Any new editor tool gets undo by touching what it writes; no tool ever writes undo logic.** A whole drag is one edit (Begin on press, Commit on release). Making a new *kind* of state undoable means one new `IEditorEditAspect`, not a case in a switch. `EditorRefresh` is the shared "what the live scene must redo" batch (relight + re-mesh changed chunks, respawn changed entity buckets) — brush strokes, subscene stamps and undo/redo all go through it.

### Ground Stains / Decals (`scripts/client/GroundStainProjector.cs`, `shaders/ground_stain.gdshaderinc`)

Flat ground marks (scorch, footprints, blood) are **not** Godot `Decal`s (decals wash out wherever the terrain shader's `EMISSION` dominates). Instead a top-down `GroundStainProjector` renders proxy quads on visual layer 5 into `ground_stain_tex`, which the terrain shader composites into `base`; add a stain via a flat unshaded layer-5 quad (static in the prop scene, or batched via `GroundMarkScatter` / `Sim.SpawnGroundMark`). See [scripts/client/CLAUDE.md](scripts/client/CLAUDE.md).

### Blood (`scripts/gameplay/effects/BloodSpill.cs`, `scripts/data/combat/BloodData.cs`)

**The receiver bleeds, not the weapon.** `Mob.Damage` / `Player.OnHurtBoxHit` call
`BloodSpill.Spill` on every wounding non-DoT hit, the killing one included, because
only the receiver knows for certain whether the hit was lethal or folded a crit /
backstab (`hit.triggers`). The sender's whole job is `HitInfo.hitPoint` — melee,
hitscan and projectiles set it; a hit without one bleeds from the hurtbox center.

- **What bleeds is `MobData.blood` / `PlayerData.blood`** (a `BloodData`), a trait of
  the body shared by every species variant; null is bloodless. `_deathFx` is the
  death SOUND only (`death_splat_*`) — death blood is `BloodData.lethal`.
- **A `BloodData` is a substance, a `BloodBurstData` is an amount.** The burst scenes
  are white shapes tinted at spawn by `BloodData.color` (`Fx.Create(…, tint)` →
  `particle_lit`'s `tint` instance uniform), so a new creature's blood is a colour
  and three shared bursts (`resources/data/blood/bursts/{small,medium,large}_*`),
  not new scenes. A splatter scene throws toward local -Z; `BloodSpill` turns -Z
  down the hit.
- Severity: lethal > heavy (crit or backstab) > hit, each falling back to the
  next one down when unset. Stains go through `GroundMarkScatter` with
  hold-then-fade. `setup blood` puts one of each substance in front of you.

### Waterfalls (`scripts/gameplay/entities/`)

A cascade's drop is **air** in the voxel grid and stays air (standing water there
floated the player back up it), so the fall is drawn by an entity instead —
`WaterfallFinder` reads the lips off the finished voxels, `WaterfallMeshBuilder`
sweeps a ballistic sheet off each one, and both waters share one shading include.
See [scripts/gameplay/entities/CLAUDE.md](scripts/gameplay/entities/CLAUDE.md).

### Breakables (`scripts/gameplay/entities/Destructible.cs`, `BreakState.cs`)

**Whether a thing breaks is its SCENE's say; what it holds is its ZONE's.** A
`Destructible` on a prop (crates, barrels, pots, rocks, crystals, bone piles) or
a berry bush turns it to RUBBLE that stays in place until its schedule stands it
up again (`ERestoreSchedule`: N rests, N sunrises, or never). Three rules reach
past the component:

- **Breaking lives on the sim state as a `BreakState` component, never a base
  class** — `PropSimState` and `BerryTreeSimState` each hold one
  (`IBreakableSimState`), because a berry bush is already a `RegrowSimState`.
  Every `PropSimState` carries one, so every path that places props (prop
  library, painter prop lists, foliage scatter, stamped scenes) gets breakables
  free.
- **Loot = the scene's own rows (`_drops`, `ItemCountRange`) + its
  `_lootDraws` on the habitat's tables** (see `HabitatData` above), rolled AT
  THE BREAK from the chunk's habitat and the day's seed. Nothing is stored, so
  retuning a habitat needs no rebake, and a stamped scene reused in three
  habitats holds three habitats' loot. Every crate, barrel, pot and bone pile
  draws `common ×1`. **A breakable never holds a one-off item** — it comes
  back; that is a chest.
- **Nothing looks breakable that isn't, and nothing breakable has a
  non-breakable twin.** Every crate, barrel and pot breaks; breakable rocks wear
  `rock_cracked_lit`; debris props (`barrel_broken`, `barrel_staves`) read as
  already broken. Don't author an unbreakable scene on a breakable's mesh.

See [scripts/gameplay/entities/CLAUDE.md](scripts/gameplay/entities/CLAUDE.md).

### Bomb Walls (`scripts/gameplay/entities/BombWall*.cs`)

**A bomb wall marks existing rock as permanently breakable** — a placement's
picked cells wear a crack overlay while standing and clear to Air once broken,
by a regenerating health pool weak to Blunt and `EHitTag.Explosive`. Every
runtime voxel write goes through `Sim.OnVoxelsChanged` (relight + walkability).
See [scripts/gameplay/entities/CLAUDE.md](scripts/gameplay/entities/CLAUDE.md).

### Visual Render Layers (`VisualInstance3D.Layers` / `Camera3D.CullMask`)

The game runs several off-screen `SubViewport` cameras alongside the main one, each culling to a **dedicated 3D-render layer bit** so it sees only its own geometry. These bits are a **shared global namespace** — every `GeometryInstance3D.Layers` value and every `Camera3D.CullMask` in the project draws from the same 20 bits — so a duplicate claim silently cross-feeds one system's meshes into another's projector. (This bit us once: the selection outline and the ground-stain projector both used bit 4, so highlighting a prop rendered its model into `ground_stain_tex` and smeared its color up nearby walls.)

The allocation is the single source of truth — keep these in sync (C# const is authoritative; the `project.godot` name is the editor label; **editor "Layer N" = bit N-1**):

| Bit | Value | C# constant | `project.godot` name | Culled by |
|-----|-------|-------------|----------------------|-----------|
| 0 | 1 | `GameCamera.MainSceneLayer` | `MainScene` | main camera |
| 1 | 2 | `GameCamera.CapMaskLayer` | `CapMask` | cap-mask camera (ceiling cutaway) |
| 2 | 4 | `GameCamera.OutlineMaskLayer` | `OutlineMask` | selection-outline mask camera |
| 3 | 8 | `BlockLightShadowProjector.SHADOW_PROXY_LAYER_MASK` | `ShadowProxy` | block-light shadow projector |
| 4 | 16 | `GroundStainProjector.STAIN_PROXY_LAYER_MASK` | `StainProxy` | ground-stain projector |

When adding a new off-screen pass: pick the **next free bit**, add a `1u << N` const, name it under `[layer_names]`'s `3d_render/layer_(N+1)` in `project.godot`, and add a row here. The names make a collision visible in the editor's Layers/Cull Mask dropdowns, but they do **not** enforce uniqueness — this table is the actual guard.

### Build-Time Code Generation (`hike.csproj`)

Three MSBuild targets run before compilation:
- `GenerateVersion` - writes `scripts/VersionGenerated.g.cs` with git hash and build number
- `ImportConversations` - runs `tools/conversation_import` to turn the authored dialogue files (`<character>.tsv`) into `.tres` + dialogue `.tsv`, and to write ids into new rows. Ordered **before** `GenerateLocKeys`, which reads the `.tsv` it writes
- `GenerateLocKeys` - runs `tools/loc_generator` to generate `scripts/localization/LocKeys.g.cs` from `resources/localization/english/`

### Godot UID Invariants (especially for headless agents)

Godot 4 tracks every importable file by a stable `uid://...` value. Scenes (`.tscn`) and resources (`.tres`) reference dependencies by `uid` AND by `res://` path; both must agree. The Godot editor maintains these automatically — agents running headless (mobile / remote Claude, CI worktrees) do not, so corruption is the failure mode to avoid.

**Rules when editing without Godot:**

- **Every `.cs` file under `scripts/`, `addons/`, `tools/` MUST have a matching `.cs.uid` sidecar** containing exactly one line of the form `uid://[a-z0-9]+`. When creating a new C# script, also create the sidecar — **mint its UID with `dotnet run --project tools/validate_uids --fix`** (or let the Godot editor create it), never by typing one out.
- **Never invent, copy, or hand-type `uid://` values.** A UID must be a random string like the tool/editor emits (length varies — 11 to 18 characters occur in this repo, so length proves nothing). A "memorable" or mnemonic value satisfies the `uid://[a-z0-9]+` format but is still invented — e.g. `uid://b2sdxefdesc4mqn` (≈ "sd-ef-desc") and `uid://bs1owm0t10nfx7` (≈ "slowmotion") are wrong, however valid they look. Generating a fresh UID with the tool for a brand-new file is fine; reusing one from another file is not.
- **Every `[ext_resource ...]` line must carry a `uid=` attribute, not just `path=`.** Godot backfills the missing attribute the next time it saves that file, so an omitted `uid=` becomes an unrelated diff in a later commit. The validator flags these and `--fix` inserts them.
- **A script's `.cs.uid` and every reference to that script must carry the identical UID.** The same value appears in the sidecar and in every `[ext_resource ...]` / `metadata/_custom_type_script` across all `.tscn`/`.tres`. When they drift (commonly: a hand-typed vanity sidecar vs. the editor-assigned value the content uses), `validate_uids` flags it — converge on the value the references unanimously use, not the lone outlier sidecar. Run the validator after any UID edit.
- **When moving or renaming a `.cs` file**, move its `.cs.uid` sidecar with it AND update every `[ext_resource ... path="res://..." ...]` reference in `.tscn`/`.tres` files to the new path. The `uid` in the reference stays the same; only the path changes.
- **When moving or renaming a `.tscn`/`.tres`**, the file's own `[gd_scene uid=...]` / `[gd_resource uid=...]` value stays the same. Update `path=` references in any other scene that points at it.
- **Never edit anything under `.godot/`.** That's the editor's cache, regenerated from sidecars and project files.

**When something is broken (UID errors at editor load, "missing dependency", etc.):**

Run `dotnet run --project tools/validate_uids` to scan for missing `.cs.uid` sidecars, duplicate UIDs, stale `path=` references, and uid/path mismatches. It resolves a target's genuine UID from its `.uid` sidecar, its `.import` file (for textures/models/audio), or its own `[gd_resource]`/`[gd_scene]` header, so resource-to-resource references are checked too — not just references to scripts.

`--fix` auto-creates missing `.cs.uid` sidecars, inserts absent `uid=` attributes, and reconciles sidecars/references to a strict reference majority. Two classes are deliberately **reported but never auto-fixed**:

- **A reference disagreeing with the target's own header uid.** A header can itself be fabricated (several in this repo spell out their filename), so neither side is reliably genuine. Only the editor knows which UID it has registered — open the project in Godot, let it re-save, and commit that as its own commit.
- **A tied reference vote.** Needs a human.

## Code Style

- Always use explicit curly braces for control flow statements (`if`, `else`, `for`, `foreach`, `while`, etc.), even for single-line bodies.
- Place opening and closing curly braces on their own lines (Allman style).
- Use descriptive consts instead of magic numbers.
- **Comment what the code can't say, and keep it brief.** A field or section usually needs one sentence. Do NOT narrate how the code evolved, restate what a name/signature already conveys, or justify design decisions that are already settled — code changes and that history reads as noise. Spend words only on what isn't visible in the code: non-obvious engine behavior, ordering/lifetime constraints, units, and gotchas we keep hitting (a genuine "don't do X, it breaks Y" worth a future warning). When unsure, cut.

## Key Conventions

- Any class derived from a Godot Node (or Resource) must be tagged with `[GlobalClass]`.
- **Every `Resource` type reachable from a typed `[Export]` field on a `[Tool]` class must itself be `[Tool]`.** The editor can only instantiate a C# scripted resource as its real type if the class is `[Tool]`; without it the editor materializes it as a base `Godot.Resource`, the `[Tool]` parent's strongly-typed setter throws `InvalidCastException` ("Unable to cast object of type 'Godot.Resource' to type 'X'"), and the field reads **empty in the inspector**. Three things make this nastier than it sounds:
  - **It is not limited to embedded `[sub_resource]`s.** A plain `[ext_resource]` pointing at another `.tres` fails identically — `AtlasLayer.surface` (a `BlockSurfaceData`, which was not `[Tool]`) silently blanked and had to be restored twice before anyone spotted the cause.
  - **It is data loss, not just a display bug.** The field reads empty, so the next time the editor saves that resource it writes the file back *without* the reference. You lose authored data to a diff you didn't make, and only in-editor — runtime has no `[Tool]` gate, so the game keeps working and hides it.
  - **It cascades.** Tagging `X` makes `X`'s own typed fields subject to the same rule, so the real cost is the transitive closure (subclasses + everything reachable through `[Export]`s), not one attribute. Measure that closure before starting: it is 5 classes for `ZoneData` but ~90 for `ItemData` and ~174 for `WorldGenData`. A half-applied sweep leaves the bug in place.

  Match the parent: if it's `[Tool]`, everything it can reach is too, and say so in a comment on each so nobody strips it later. `StatusEffectData`'s payloads (`WeaponModData`, `DamageOverTimeData`, …) and the `SkyController`/`ZoneData` ambience graph are `[Tool]` for exactly this reason, and so is the whole item closure — `ItemEvent` must be `[Tool]` for its own `_ValidateProperty`, and its `reagent` reaches `ItemData` → every item, effect, teachable and, through a summoned pet, `MobData` and its brains (~100 classes).
- No namespaces; all classes are global scope.
- Event communication uses C# `Action` delegates and Godot `[Signal]` attributes.
- Factory methods (`Create()`) for instantiating scene-backed objects.
- `[Export]` attributes for wiring node references. Never look up child nodes by iterating children or using `GetNode`/`GetChild` in `_Ready` — instead, declare an `[Export]` field and assign the node path in the `.tscn` file.
- Godot resources (materials, shaders, meshes, etc.) should not be created programmatically at runtime. Instead, create them as `.tres`/`.tscn` files in the Godot editor and wire them into scripts via `[Export]` variables.
- Static user-defined data belongs in Godot `Resource` subclasses named `[Object]Data` (e.g., `WeaponData`). Dynamic runtime state belongs in classes named `[Object]State` (e.g., `WeaponState`). Never use "Data" to refer to dynamic/mutable properties.
- **Never hardcode resource paths in C#.** Do not call `GD.Load<T>("res://...")` with a literal path from gameplay or worldgen code. Add an `[Export]` field of the appropriate `Data` type (typically on `WorldGenData`, `SimData`, or the nearest owning `*Data` resource) and wire the `.tres` reference in the editor. The exception is generic infrastructure that genuinely has no upstream owner (e.g. `EntitySerializer` reloading by serialized path); gameplay placement code is never that case.
- **Avoid hardcoded user-facing strings in C# too.** Sign text, dialogue, item names, conversation prompts, etc. live on a `*Data` resource (or in `english/hike_strings.tsv` for localized UI strings). Reach for a literal only when the string is a stable internal identifier (StringName key, action name, scene path) that is never shown to the player and never authored.
- **Tunable values are `[Export]` properties, not `const`s.** Any number, color, or duration that an author/designer might want to adjust for feel — speeds, radii, fade times, thresholds, intensities, BPMs, dB levels — belongs on an `[Export]` field (with a `PropertyHint.Range` where helpful) so it's editable in the inspector without a recompile. Do NOT bury these in `private const`. Reserve `const` for genuine non-tunables: stable internal identifiers (audio bus names, action/StringName keys, scene paths), array capacities / buffer sizes that the code's correctness depends on, and pure mathematical constants. When extracting a subsystem into its own node class, move its tuning `const`s out as `[Export]`s on that class so each component owns its own inspector-visible tuning. See the `[Export]`-precision note below for sub-0.01 values.
- **An unset `[Export] StringName` is NULL, not empty.** `StringName` is a class, so a field the `.tres` never assigns arrives as `null` and `name.IsEmpty` throws — the idiom is `name is null || name.IsEmpty`. It bites precisely where a blank is the intended authoring (leave `baseBlockName` unset to mean "the standard one"), and it does not surface as a validation message: it takes down whatever pass dereferenced it. One unset name in one zone resource threw inside `WorldFinish.Finish`, which `BakeBuild` catches and reports only as "Bake failed - see console", so it read as the world-map bake producing no light.

- **Exported floats authored at sub-0.01 magnitudes need explicit precision.** Godot's default `[Export] float` spinbox step is 0.001 — typed values finer than that snap to the nearest step (often to zero). The snap happens on UI input, not on save, so the .tres looks fine in the editor while the underlying value is wrong. Two fixes, pick by which one keeps authoring more honest: (1) invert the unit when the field is a density or rate so values land in the friendly 10..10000 range (`SquareMetersPerSpawn = 1000` instead of `Chance = 0.001`; "seconds to fully dry" instead of a per-second drying coefficient); or (2) if the small fraction IS the natural unit (a threshold against a normalized signal, a noise frequency), set `[Export(PropertyHint.Range, "0,1,0.0001")]` (or finer) so the spinbox respects the precision. Either way, never leave an unhinted `[Export] float` whose typical authored values approach 0.001.
- **Per-tick reads: cost lives at the managed↔native boundary.** Anything read every tick, for every entity, should stay on the managed side. Three sources of boundary crossings, and only the first two are the problem:
  - **`Godot.Collections.Array` / `Dictionary` element access — and `.Count`.** These aren't C# containers; they're handles over a native Variant container, so every index/lookup marshals a Variant (plus an instance-binding lookup when the element is `Resource`-derived). `.Count` is itself a native call, so `for (i = 0; i < arr.Count; i++)` crosses twice per element — hoist it into a local. **When such a collection on a `*Data` resource is read per-tick, give it a lazily-built managed mirror ON THAT RESOURCE and have hot paths read the mirror** (`MobData.ModifiersFlat` via `ModifierSet.From`, `MobData.AnimationsFlat`). Put the mirror on the resource, never on the consuming instance — 139 mobs sharing five `MobData` assets should share five flattened arrays, not allocate 139. This needs no invalidation *because* `*Data` is immutable after load; if something must mutate at runtime it belongs on `*State` instead. Cold collections (read at spawn / load / UI-open) stay as they are — this is triggered by access frequency, not by type.
  - **Godot engine properties and methods on nodes/resources** — `GlobalPosition`, `Visible`, `LinearVelocity`, `AnimationPlayer.HasAnimation()`. Resolve once per tick into a local and reuse; don't let two call sites each walk the same transform.
  - **NOT plain `[Export]` fields on your own C# `Node`/`Resource` subclasses.** `[Export] public float visionRange` is an ordinary managed field — `[Export]` only affects the editor and serializer. Reading it is free, and the `[Export]`-everything conventions above stand unchanged.
- **A read that costs something is a method, not a property.** A C# property reads like a field at the call site, so anything doing real work behind one — folding modifier lists, resolving a node transform, a line-of-sight query — gets sprinkled into per-tick code with no visible cost. Give those a verb name (`ComposeStat()`, `ShowsHudFeedbackAt()`) and reserve properties for genuine field forwarding (`health`, `alive`, `Level`). Related: **C# evaluates arguments eagerly**, so a cheap-looking call whose callee early-outs still pays for building its arguments — when the callee usually bails, expose the bail condition as a predicate the caller checks first (`DotHudAccumulator.WantsTick`).
- **Per-mob work picks a tick band.** `Mob._PhysicsProcess` runs at 60 Hz for *every* resident mob, so anything added there is multiplied by the whole population (139 at spawn in the default world) and again by the physics-steps-per-rendered-frame ratio (3–4× at low fps). Adding a subsystem means choosing a band, not defaulting into the hot one: **hot** for anything that must stay frame-accurate or is visible at range (animation, steering, perception, the action runner); **cold** — inside the `if (runCold)` gate — for rate-based upkeep that only has to integrate correctly (wetness, sunburn, status/DoT timers, terrain speed). Cold subsystems receive `coldDt`, the accumulated delta since that mob's last cold tick, so totals are unchanged and only granularity coarsens; the gate is distance-based (`SimData.mobColdTickDistance`) with a per-mob phase offset so the work spreads across frames. `debug_mob_cold_tick 0` disables it for A/B. **A settled mob goes DORMANT**
(`Mob.CanGoDormant`): frozen, AI suspended, untriggered, nothing running — it
turns off its own `_PhysicsProcess` / `_Process` and Sim ticks the same tick
body at the perception rate (10 Hz). The engine callbacks were most of an idle
mob's cost (~a third of the frame at the river delta). Hits and impulses wake it
at once, anything else within one dormant tick — so **anything that needs frame
rate on a settled mob must fail `CanGoDormant`**, or it silently runs at 10 Hz.
`debug_mob_dormant 0` for A/B. Self-throttling accumulators (`PerceptionTickInterval`, `LightSampleInterval`) and the `SuspendAITimeMs` AI LOD are the same idea applied per-subsystem — either is fine, silently running at full rate for all mobs is not.
- **Resident node count is a budget, and it is invisible to the C# Profiler.** Godot walks the tree to dispatch notifications and walks every `VisualInstance3D` to cull it (once per camera — this project runs several `SubViewport` passes), all *outside* any `Profiler.Sample` scope, so it lands in `unaccounted_ms_avg` and no section-level tuning touches it. **`debug_node_census` in the console** (or `debug_node_census_delay <sec>` for a headless run) dumps the whole tree bucketed by subtree / source scene / class, with the columns that actually cost: nodes in the process lists, `VisualInstance3D`s, and `CollisionObject3D`s. Read it before optimizing anything scene-shaped — a bucket with a big `total` and zeroes across those columns is cheap; a small bucket with a big `proc` is not. Two recurring shapes to avoid:
  - **Authoring-data nodes must not outlive their bake.** A `Node3D` that only carries `[Export]`s for a build step (`FoliageCluster`) is inert once consumed — free it at runtime (editor-gated, since that's where it's authored). It was 2545 nodes.
  - **`IsProcessing()` is not the whole story — check `intl`.** Godot runs `AnimationPlayer`, `Skeleton3D`, `AudioStreamPlayer3D`, `GpuParticles3D` and friends on a separate *internal* process channel that `IsProcessing()` does not report and no `Profiler.Sample` can wrap (there is no C# frame to wrap). That work lands in `process_ms` as pure `unaccounted_ms_avg`. The census's `intl` column is the only way to see it, and the only way to SIZE it is to switch it off and read the delta — hence the `debug_fx_audio` / `debug_fx_particles` / `debug_skeleton_internal` bisection cvars. Don't conclude a class is free because `proc` is 0.
  - **Shared per-frame inputs are resolved once, not per node.** `PixelSnap` read the camera's viewport, size, projection and basis *per instance* — identical values for all 141 of them, and every one a native crossing. Centralising the resolve and skipping instances whose input hasn't moved took it from the most expensive `_Process` section in the game to a rounding error. When N nodes all read the same camera/player/world value, one driver should read it and hand it down.
  - **Per-entity UI is pooled, not owned.** Giving every mob its own HUD subtree + `_Process` costs the full population to draw the handful on screen. `MobHudManager` is the pattern: one node ticks a managed loop over the entities, applies a cheap "would this draw anything" gate, and leases a pooled widget to the few that pass — order the gate so the expensive terms (anything folding stat modifiers, any transform read) run only for candidates that already passed the free ones.
- **Timing: sim clock vs wall clock.** Pick the clock by whether a timer is *gameplay-authoritative*, NOT by which callback it sits in (`_Process` vs `_PhysicsProcess`). Anything that decides *when something happens in the world* — a despawn, a damage tick, becoming interactable, a telegraph firing, a cook job finishing — belongs on the **sim clock**: prefer a `GameTimeMs` deadline (`expireMs = Sim.GameTimeMs + seconds * 1000`, compare each tick), the pattern cooldowns / AI timers / traps already use. `GameTimeMs` advances in `Sim.Tick`, so it slows uniformly under slow-mo, is frame-rate independent, and survives save/load. Purely *presentational* timing — fades, bobs, spins, the death/HUD screens — stays on wall-clock `_Process` `delta` so slow-mo doesn't drag it and it stays smooth at render fps. Avoid accumulating a gameplay duration as `_ageSeconds += (float)delta` (especially on `_Process`); that's neither slowable nor frame-rate-independent. `Discoverable` is the reference split (perception on the sim side, sprite fade on `_Process`). **An in-world deadline is a `WorldClockDays` value, not a day number** — an effect that ends at a time of day, spoilage, a station's regrow. Compare it against the clock (`StatusEffectState.IsExpiredAt`, `RegrowSimState.IsRegrown`). A member who isn't ticking (an idle party member) is expired by `Sim.SweepDeadlines`, which runs on the housekeeping interval and after every clock jump, so a wake's autosave never records something already over. Something that resets once per day hangs off `Sim.OnDawn`; once per night's sleep, `Sim.OnRest`.
