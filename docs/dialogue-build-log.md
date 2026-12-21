# Dialogue editor: build log

One section per build step of [dialogue-editor-spec.md](dialogue-editor-spec.md): what was built, where it differs from the spec and why, and what the next step needs to know.

## Step 0: survey

Surveyed at commit 9e485af7. No code or content was changed.

### Decisions for Andy

**1. Should a row's empty trailing cells be written? (needed before step 3)**

- **Spec:** fixed column order and no trailing whitespace. It also expects people to hand-edit the files in a spreadsheet, with clean diffs.
- **The conflict:** `notes` is the last column and is usually blank, so most rows would end in a tab. Trimming that tab satisfies "no trailing whitespace". But a spreadsheet writes every column on every row, as today's sheets show (all 12 columns on every line), so one hand edit in a spreadsheet would change almost every line of the file.
- **Options:**
  - (a) Trim. This is the spec's literal rule. Spreadsheet edits make whole-file diffs until the tool next saves the file.
  - (b) Write all 14 columns on every row. Files saved by the tool and by a spreadsheet then have the same shape, but many lines end in tabs.
- **Recommendation:** (b), because clean diffs are the reason for the rule. The reader accepts both either way.

**2. What happens to the two conversations that have no sheet? (needed before step 5)**

The tool lists characters from their TSV files, so it can't show either of these.

- `resources/data/worlds/antica/conversations/northerner_conversation.tres`: nothing under `resources/` refers to it, and its text keys are in no loc file. **Recommendation:** delete it.
- `resources/data/worlds/swamp_world/conversations/swamp_villager01_conversation.tres`: a stub whose only entry points at a branch that doesn't exist. Four swamp villagers use it (`village_archer`, `village_fighter`, `village_hunter`, `village_plain`), and so does Antica's `bear_corpse.tres`, which reaches into another world's folder. **Options:** (a) leave it; (b) clear the reference on `bear_corpse`, and give the villagers a real TSV or no conversation. **Recommendation:** (b). From the code, an NPC with no conversation is safe: it offers no Talk prompt unless it is a merchant (`Mob.cs:1539`, `1623`), and `SpeakDialogue` returns false (`Mob.cs:1893`). `bear_corpse` is placed dead, so it never offers Talk anyway. The baked `antica.hike` names the swamp file by path, so re-bake Antica before moving or deleting that file.

### Contradictions resolved in favour of the code

**Format and import**

| Spec says | Code does | What we'll do |
| --- | --- | --- |
| A TSV saved from a spreadsheet imports cleanly | The reader splits on tabs and never removes quoting (`tools/conversation_import/ConversationSheet.cs`, `ReadRows`). Spreadsheets commonly wrap a cell that contains `"` in quotes and double the inner ones. No sheet has a `"` today | Step 3: the reader unwraps a cell that starts and ends with `"` and has all its inner quotes doubled. Test it |
| The UI font is ASCII only | `m5x7.ttf` has all of printable ASCII plus U+00A0–00AC, U+00AE–017E, U+20AC and U+3000, so é works. It has no curly quotes, en or em dash, or ellipsis | The "can't draw" error uses those ranges. The alien glyph range is also an error in authored text. ASCII conversion stays as specified |
| Every silent choice needs an `id`, and an `id` is a loc key | A silent choice compiles with no key (`ConversationSheet.cs:480`), and the controller shows "..." because the key is empty (`ConversationController.cs:477`) | Give it an `id` in the TSV, but never compile that id as `textLocKey` or into the loc file |
| Compiled output is unchanged after the split | npcvar order and loc row order follow sheet order (`ScriptVarCell.cs`, `Program.cs:75-107`). Splitting changes it to file-name order | Compare loc text and variables as key/value sets, not as text |
| If one file has errors, the tool skips its compile | An error in any world stops every output (`Program.cs:110`), and `npc_variables.tres` needs every character | Keep all-or-nothing. The tool's message names the file that blocks the compile, which may not be the open one |
| Lesson ids move to the row `id` | No sheet has a `teach:` cell, and nothing refers to a generated `::Teach_` id. Languages are taught only by scrolls and `teach_scritch.tres` | The rename affects no content, so step 3 should show no lesson differences at all |

**Validation**

| Spec says | Code does | What we'll do |
| --- | --- | --- |
| Warn on variables tested but never written, or written but never read, across the world's characters | Two are legitimately used outside dialogue. `intro_fairy_spoken` is written in dialogue and read by `across_bridge.tres` and `world_script_antica.tres`. `antica_dead_friend_found` is tested in dialogue and written by `WorldScriptAntica.cs:256` | Before warning, look for the quoted variable name in `scripts/**/*.cs` and `resources/**/*.tres`, leaving out compiled conversations and the variable registries. A grep for one name takes about 0.4s, so cache the result in the tool. `intro_librarian_learn` has no use outside those files, so it is still reported |
| `worldmap_check` compares `scripted` marks with constants | It reads compiled conversations (`WorldMapCheck.cs:357-389`), and those won't contain the mark | It reads the TSVs through the shared model |
| `worldmap_check` checks `behavior:` against the speaker's species | Species is on the placed `NpcSpawnEntry`, not on `NpcData`. Only Antica and test_world have a map document | Check placed speakers only. default_world and swamp_world stay unchecked. No content uses `behavior:` today |
| Rename is refused if a constant "names the branch" | `[ConversationKey(speaker)]` holds a **placement** name, not a character name (`WorldScriptNames.cs:29`) | Resolve placement → `NpcSpawnEntry.npc.conversation` → character, as `WorldMapCheck.cs:339` does |

**Tool and runtime**

| Spec says | Code does | What we'll do |
| --- | --- | --- |
| Pickers show each action and condition file's description | `ConversationAction` and `ConversationCondition` have no description field | Step 2 adds an optional exported `description` to both, filled in on the 11 authored action files. Without one, the picker shows the class's plain-English template |
| The registry says whether a command closes or holds the conversation | The commands that do this (`open_shop`, `kill_speaker`, `recruit_to_party`, `name_player`, `change_appearance`) are authored files, all `Named` to the parser | Named actions need descriptors by action class. The name index must read each file's main script; today it reads only headers |
| Preview uses the real text rendering | The tool opens from the main menu with no world. `SpeechBubble` places itself through `GameClient.Current` (`SpeechBubble.cs`, `UpdateLayout`). `TypingText` doesn't use it | The preview uses `TypingText` with `LanguageText`, not `SpeechBubble` |
| Entry rows show as a start node | No sheet has an `entry` row. The importer derives openings from branch conditions (`ConversationSheet.cs:626-658`) | The start node shows the derived openings too, marked as derived |
| Scenes go in `scenes/authoring/dialogue/`, or wherever authoring scenes live | The painter and scene editor are in `scenes/gui/`; `scenes/authoring/` doesn't exist | Use `scenes/gui/`, with a `dialogue_` prefix |

### Facts by step

**Unassigned in the spec's build order**

- **The "leave equal files alone" comparison: do it in step 1.** Until it exists, every `dotnet build` changes four committed files (see Baseline).
- **The `.gitattributes` entry for compiled outputs: do it in step 3.** The file already sets `* text=auto eol=lf`.

**Step 1: shared model**

- **Errors and output are tangled.** `TresWriter.cs:185-364` finds unknown languages, conditions and actions while it writes. The live validator needs them without writing, so split resolving from emitting.
- **`Report` prints to the console** (`Program.cs:10-32`). Make it a problem list. Rename it and `Program`; those names are too general for a project with no namespaces. No other class names collide.
- **Two throws would reach the tool uncaught** when a script's `.uid` sidecar is missing (`Program.cs:137`, `TresWriter.cs:533`). Turn them into problems.
- **Paths:** the root comes from `AppContext.BaseDirectory` (`Program.cs:44`). In the game, pass in `ProjectSettings.GlobalizePath("res://")`. `ResourceIndex` is otherwise plain `System.IO`.
- **Line endings:** the writer uses `Environment.NewLine`, so it writes CRLF on Windows, and `WriteIfChanged` compares raw text (`TresWriter.cs:562-571`). Write LF and compare without regard to line endings.
- **`WorldScope.cs` has no Godot types**, so the importer can link it and drop its own copy of the rule (`ResourceIndex.cs:138-157`).
- **Compiler settings:** the game and importer have nullable off and no implicit usings. `validate_script_vars` has nullable on, so linked files need `#nullable disable` there.
- **Every new `.cs`** under `scripts/` or `tools/` needs a `.cs.uid` made by `validate_uids --fix`. That command also edits unrelated files; revert those.
- **Tests go under `tools/`.** `hike.csproj` excludes only `tools/**`, so a test project anywhere else would compile into the game. No test framework is in the NuGet cache. A console project that exits non-zero on failure matches the other tools and needs no download. SDKs 9.0.306 and 10.0.102 are installed with the .NET 8 runtime, and there is no `global.json`.

**Step 2: command registry**

- **Don't reorder `EActionCommand`** (`ActionCommand.cs:24`). `EntitySerializer` writes its values into `.hike` files. Append only, or bump the format.
- **Users of the parser:** `EntityHookCommands.cs`, `EntityHook.cs`, `EntitySerializer.cs`, `WorldMapCheck.cs`, and the importer's `TresWriter`, `QuestCell`, `ScriptVarCell`, `SpawnLootCell` and `TeachCell`.
- **Hooks are stricter than sheets.** They refuse speaker commands and `teach:` (`EntityHookCommands.cs:213`), and match names case-sensitively (243, 259). The importer ignores case. Keep both.
- **`understands` is only recognised in `ActionCommand.cs`.** Its real parser is the importer's `UnderstandsCell.cs`.

**Step 3: format and conversion**

- **Remove each old sheet in the same step.** The importer reads every `*.tsv` in a conversations folder (`Program.cs:75`), so a leftover sheet would be compiled twice.
- **Names:** sheets write characters with a trailing underscore (`intro_mayor_`). File names drop it, as `ConversationSheet.cs:211` does.
- **Expected counts:** 24 characters, 218 text rows (22 of them shop lines), 60 choices, 243 loc keys, 7 npcvars.
- **No awkward cases in today's content:** no character is in two sheets, no extra columns, no silent choices, and all names and descriptions are on first rows. One blank row (test_world line 50) is dropped.
- **Ids:** all 243 keys match `[a-z][a-z0-9_]*`. Nine already look like the new `<character>_<6 base32>` form, so check uniqueness, never shape. Check against all loc files, because keys share one namespace. File names must be unique across worlds for the same reason (`<character>_name`, npcvar names).
- **`scripted` marks:** the importer can't reflect on game classes. Read `[ConversationKey]` constants from the source text. All 21 are in `WorldScriptAntica.cs:112-134`, and they match today's 21 orphan warnings exactly.
- **Id assignment during a build** can hit a file locked by a spreadsheet. Report that; don't crash.

**Step 4: validator**

- **The seven lines over 25 words** (line: words): swamp_world 6: 26. test_world 15: 36, 25: 26, 34: 30, 35: 27, 62: 34, 63: 36. Counted with markup removed. 35 lines are over 18.
- **Empty-chooser check:** the librarian's `city` group should warn, because its one response needs `npcvar:map=false`. Festering man's `language` and `mates` groups have complementary conditions and shouldn't, so the check must understand complements.
- **The new `Say` flag** goes on the 12 `Say*` constants. The 9 `Talk*` constants are script-opened and exempt.
- **Existing standing-line rules** are in `Mob.Scripted.cs:489-517` (`IsSpeakable`). Match them.
- **`behavior:` lookup:** use `SpeciesData.BrainFor`. A species also drops brain nodes that need abilities it lacks.
- **`ReportReferences` also runs in every bake** (`WorldMapData.cs:235`), so new errors there appear in bakes too.
- **`GenerateLocKeys` takes only the top-level `english/*.tsv` files as inputs**, so don't rely on it to rerun when only dialogue changes.

**Step 5: tool shell**

- **Menu wiring to copy:** `GuiMainMenu.cs:155-167`, `Main.cs:12-13`, `732`, `783`, `821`. Only the Scenarios button is hidden in exports today (`GuiMainMenu.cs:104`). The painter and scene editor buttons aren't.
- **There is no `SimData` at the main menu.** Export a reference to it on the tool's scene.
- **Undo:** `EditorHistory` and `EditorEdit` are tied to a live world. Copy the pattern, not the classes.
- **Ctrl+Z:** a focused `TextEdit` has its own undo. Decide which one wins and handle the key first.
- **Typing as one undo step:** `EntityInspector.cs:860-882` already does this.
- **NpcData file names don't always match characters** (`librarian` uses `intro_librarian`). Find uses by reference, not by name.
- **New to this project:** nothing uses `GraphEdit`, `CodeEdit` or file watching yet.

**Step 7: flow graph**

- **`GraphEdit` should do the job**, from the 4.6 API docs only; nothing was run. It has `ConnectionToEmpty`, `DeleteNodesRequest` and per-row ports, and `TextEdit` can grow to fit its text (`ScrollFitContentHeight`).
- **Connections use port numbers, not row numbers.** Map them with `GetOutputPortSlot`.
- **Try early:** Delete pressed while typing in a node, the mouse wheel over a text field, and text sharpness when zoomed.

**Step 8: runner and preview**

- **What the runner needs from the player** is small: language coverage and percent learned, the player's name, variables, whether a name is known, and `SimData`. `LanguageText` and `ConversationVisibility` take a `Player` today and treat null as fluent, so the preview needs the interface.
- **Text must come through the interface too.** `Loc.Get` reads files loaded from disk, so it can't show unsaved edits. The preview also needs an in-memory compile.
- **Percent slider:** use `LanguageData.SampleCoverage`. `ComputeCoverage` caches every value it is given.
- **Order to keep** (`ConversationController.cs`): text is rendered before that line's start actions run (273); every offered response's start actions run, stopping between responses if the conversation closes; `Close` calls its callback at once (224-252), which may open another conversation on the same controller. Use one runner per conversation, so an old continuation can't run in the new one.
- **Hold and Release** are used by `name_player` and `change_appearance`. Actions reach the concrete controller through `ConversationContext.controller`, and contexts are also built in `Mob.cs:1903`, `Sim.EntityStreaming.cs:1250` and `Sim.Triggers.cs:196`.

**Step 9: search and shop lines**

- `merchant` (default_world) has all 22 moments and is the fallback for every other merchant (`SimData.merchantDefaults`). The form should show the fallback text where a character has no line.

### Baseline

- **Build:** `dotnet build hike.sln` passes with 0 errors and 128 warnings. All are existing analyzer warnings: HK001 24, HK002 24, HK004 1, HK005 4, HK006 4, HK007 14, HK008 57.
- **Importer:** 24 conversations, 7 npcvars, 21 warnings, all orphan branches (19 `intro_fairy`, 2 `southfork_leader`). It prints these as plain text, so they aren't in the 128. It takes about 1s.
- **Other build tools:** `loc_generator` wrote 151 keys with no warnings. `validate_script_vars` passed with 20 variables.
- **`worldmap_check`:** Antica 68 name references, 0 broken, 27s. test_world 0 references, 17s. No errors in either.
- **The build changes four committed files.** The committed copies were re-saved by the Godot editor. The new versions have the same content, confirmed by a script. They were restored after the survey:
  - `resources/data/worlds/default_world/conversations/friendly_villager_conversation.tres`
  - `resources/data/worlds/default_world/conversations/wanderer_conversation.tres`
  - `resources/data/worlds/swamp_world/conversations/hermit_conversation.tres`
  - `resources/data/worlds/shared/script_variables/npc_variables.tres`

**Comparing compiled outputs with today's.** Compare against `git show 9e485af7:<path>`, by content rather than text:

- **`.tres`:** replace each `ExtResource` id with its path. Ignore property and `ext_resource` order, `metadata/`, the `Array[...]( )` wrapper, and properties set to a default (`null`, `[]`, `0`, `false`, empty string). With those rules, all 27 compiled files (including the two with no sheet) matched before and after a build.
- **Loc `.tsv`:** compare as key/value pairs, ignoring line endings.
- **`npc_variables.tres`:** from step 3 on, compare by variable name, because the numbering follows file order.
