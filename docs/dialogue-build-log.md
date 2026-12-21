# Dialogue editor: build log

One section per build step of [dialogue-editor-spec.md](dialogue-editor-spec.md): what was built, where it differs from the spec and why, and what the next step needs to know.

## Step 0: survey

Surveyed at commit 9e485af7. No code or content was changed. File and line references are to that commit; step 1 has since moved the importer's files (see the table there).

### Decisions (Andy, 2026-12-21)

**1. `notes` goes before `text`, so `text` is the last column.** The spec put `notes` last, and since it is usually blank most rows would have ended in a tab. The column order is now:

`id  name  description  options  player  conversation key  goto  language  condition  on start  on complete  notes  text`

`text` is almost always filled, so rows rarely end in a tab. Rows with no text (`entry` rows, silent choices, rows that only set branch fields) still write every column, because that is what a spreadsheet writes. The reader accepts trimmed rows too.

**2. The two conversations with no sheet are deleted.** `northerner_conversation.tres` had no references. `swamp_villager01_conversation.tres` was a stub that opened nothing; it was removed from the four swamp villagers and from Antica's `bear_corpse`, and Antica was re-baked. There are now 25 compiled files to compare (24 conversations and `npc_variables.tres`), not 27.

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

- **The "leave equal files alone" comparison: do it in step 1.** Done: a build no longer changes any committed file.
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

- **`.hike` files store each hook command as a number.** Done: the number is now `HookId` in the registry, unchanged from the old `EActionCommand` values.
- **Hooks are stricter than sheets.** They refuse speaker commands and `teach:`, and match names case-sensitively. The importer ignores case. Both kept.

**Step 3: format and conversion**

- **Remove each old sheet in the same step.** The importer reads every `*.tsv` in a conversations folder (`DialogueSheetReader.ReadWorlds`), so a leftover sheet would be compiled twice.
- **Names:** sheets write characters with a trailing underscore (`intro_mayor_`). File names drop it, as `DialogueSheetReader.ReadRows` does.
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
- **`worldmap_check`:** Antica 68 name references, 0 broken, 27s. test_world 0 references, 17s. Each prints one content error that is older than this work: Antica has an orphaned override (`bridge_entrance.hikescene` at (63, 161), entity 2), and test_world has a `buried_spot` at (-73, 119) with nothing buried.
- **The build changed four committed files, until step 1.** The committed copies were re-saved by the Godot editor, and the importer wrote the same content back in its own layout:
  - `resources/data/worlds/default_world/conversations/friendly_villager_conversation.tres`
  - `resources/data/worlds/default_world/conversations/wanderer_conversation.tres`
  - `resources/data/worlds/swamp_world/conversations/hermit_conversation.tres`
  - `resources/data/worlds/shared/script_variables/npc_variables.tres`

**Comparing compiled outputs with today's.** Compare against `git show 9e485af7:<path>`, by content rather than text:

- **`.tres`:** replace each `ExtResource` id with its path. Ignore property and `ext_resource` order, `metadata/`, the `Array[...]( )` wrapper, and properties set to their class's default. With those rules, all 25 compiled files matched before and after a build. Don't ignore every `0` and `false`, as the survey's script did: `dismissable`, `disabled` and `SetScriptVarAction.operand` default to something else, so that hides real changes. `TresContent.AreEqual` (step 1) knows the real defaults.
- **Loc `.tsv`:** compare as key/value pairs, ignoring line endings.
- **`npc_variables.tres`:** from step 3 on, compare by variable name, because the numbering follows file order.

## Step 1: shared model

The importer's code now lives in `scripts/data/conversation/authoring/` as plain C#, compiled into the game and into the tools. The build still reads the old sheets, and every compiled file comes out the same as before.

### What was built

| File | What it does | Was |
| --- | --- | --- |
| `DialogueProblem.cs` | `DialogueProblem` (severity, message, file, line, row) and `DialogueProblemList` | `Report` |
| `DialogueModel.cs` | `DialogueWorld`, `DialogueRow`, `DialogueCharacter`, `DialogueBranch` and the rest | `Sheet*` classes |
| `DialogueSheetReader.cs` | Reads the old sheets into rows. **Step 3 replaces this** | `ConversationSheet.ReadRows` |
| `DialogueBuilder.cs` | Rows to characters: branches, groups, openings, loc keys. Reads no files | `ConversationSheet.Build` |
| `DialogueCommand.cs` | One action or condition: its text, its parsed form, and the files it names. Step 2 rewrote it | the `*Cell.cs` files |
| `DialogueNameIndex.cs` | Finds files by name. Uses the game's `WorldScope` | `ResourceIndex` |
| `DialogueResolver.cs` | Looks up everything the cells name, and reports what doesn't exist | half of `TresWriter` |
| `DialogueVariables.cs` | The npcvars the rows declare | `VarDeclarations` |
| `DialogueTresWriter.cs` | Model to `.tres` text | the other half of `TresWriter` |
| `TresDocument.cs`, `TresContent.cs` | Reads a `.tres` without Godot; tells whether two hold the same data | new |
| `DialogueCompiler.cs`, `DialoguePaths.cs` | The entry points, and where files live under a repo root | `Program.cs` |

**Entry points**, all taking the same `DialogueProblemList`:

```csharp
List<DialogueWorld> worlds = DialogueSheetReader.ReadWorlds(repoRoot, problems);
var index = new DialogueNameIndex(repoRoot, problems);
DialogueCompiler.Check(worlds, index, problems);                 // problems only
var result = DialogueCompiler.Compile(worlds, index, repoRoot, problems);  // plus the text, in memory
DialogueCompiler.Write(result);                                  // the only call that writes
```

`Compile` gives no outputs if there is any error, in any world. `Write` skips a file whose content is already right and returns how many it wrote.

**Tools that need the model** import `tools/dialogue_authoring.props`, which lists the shared files once. `tools/conversation_import` is now only a `Program.cs`.

**When is a file "already right"?** Loc files: when they match apart from CRLF. `.tres` files: when `TresContent.AreEqual` says both load to the same data. It ignores order, spacing, array types the class already declares, and properties left at their class default. Anything it can't parse or doesn't know counts as different, so the file is written.

### Tests

`dotnet run --project tools/dialogue_tests` takes about 13s and exits non-zero on a failure. Add part of a test name after `--` to run only those.

- A test is any `public static void` method in a class whose name ends in `Tests`.
- `TestTree` makes a throwaway repo with one of everything a sheet can name. `ProblemTests` has one short sheet per error or warning, so a new check needs one line there.
- `CompilerTests.Everything` is a sheet that uses every command and condition. Add new commands to it: the comparison tests run on its output, including one that changes each character in turn and expects "different".
- The build doesn't run the tests.

### Differences from the spec

- **None in design.** Small behaviour changes, all in cases that crashed or pointed at the wrong place:
  - A condition cell holding only `;` crashed the importer. It now counts as empty.
  - A sheet, sidecar or output that is missing or locked is reported instead of crashing. A resource file that can't be read is a warning, and any row that names it gets the usual "unknown" error.
  - An unknown branch language is reported on the row that names it, not on the branch's first row.
  - Quotes and backslashes in a name are escaped in the `.tres`. They used to break the file.
- **Outputs are written with LF.** They were CRLF on Windows. Git already normalised them, so there is no diff.

### For the next steps

- **`TresContent.Defaults` repeats the C# defaults of every class the writer emits.** A test compares it with the sources, so it fails if they drift. A command with a new class needs a new row.
- `DialogueResolver` visits cells in the order npcvars are declared, which sets the order in `npc_variables.tres`. Keep it, or expect a harmless reorder.
- **Step 3:** give `DialogueRow` its `Id`. A problem already carries its row. Lesson names are built in `DialogueTresWriter.StableId` from `cell`.
- **Step 5:** build one `DialogueNameIndex` and reuse it; call `Check` on each edit with a new problem list. Rebuild the index when a file it names is added or moved. `Compile` needs every world's rows, because `npc_variables.tres` comes from all of them.
- **`validate_uids --fix` changed 178 unrelated files** when minting the new sidecars. They were restored.

## Step 2: command registry

Every action and condition is now one descriptor in a table. Sheets, placement hooks, `.tres` writing, `worldmap_check` and the plain-English previews all read that table. What each accepts, its error messages, the compiled files and the `.hike` bytes are the same as before.

### What was built

| File | What it does |
| --- | --- |
| `scripts/data/scripting/CommandRegistry.cs` | The table: `Actions` and `Conditions`. Look up by class with `ForClass`, by stored hook number with `ForHook` |
| `scripts/data/scripting/CommandDescriptor.cs` | What a descriptor holds: written form, parameters and their types, preview wording, the resource it becomes, needs-speaker, repeat-safe, closes/holds, hook number, error wording |
| `scripts/data/scripting/ActionCommand.cs` | Turns text into a descriptor plus arguments (`Parse`, `ParseCondition`), and `Describe()` for the preview. Conditions use it too |
| `authoring/DialogueCommand.cs` | An `ActionCommand` in a sheet, with the files it names. One class for actions and conditions |
| `authoring/DialogueNameIndex.cs` | `Find(parameter type, world, name)` replaces the method per kind. It also reads which class each authored action or condition file uses, and its description |
| `scripts/data/scripting/EntityHookCommands.cs` | Builds a hook's action from its descriptor |

- **`description`** is an optional field on `ConversationAction` and `ConversationCondition`, filled in on the 11 authored action files. A file without one shows its class's wording.
- **Authored files:** a descriptor with no `Prefix` covers a class that only a file can use, such as `OpenShopAction`.

**Getting a preview or a behaviour:** use `DialogueCommand.Describe()`, `.Behavior` and `.Repeat`. For an authored file they look through to the class inside it; `ActionCommand.Describe()` can only say "Runs 'open_shop'".

### Adding a command

1. Add its descriptor to `CommandRegistry.Actions` (or `Conditions`).
2. Add its `ConversationAction` (or `ConversationCondition`) subclass, with a `.cs.uid`.

That is enough for it to work in sheets and, with a `HookId`, on hooks. This was tried with a throwaway command. The tests then ask for up to three more lines:

- **A row in `TresContent.Defaults`**, if the class is new. That code runs without Godot, so it can't ask the class for its defaults. Without the row, a file the Godot editor has re-saved may be rewritten when it didn't need to be.
- **A row in `CompilerTests.Everything`**, the sample sheet.
- **The pinned hook-number list in `CommandTests`**, if it has a `HookId`.

Two cases need more:

- **A new parameter type** (naming a kind of thing no command names yet) also needs its lookup in `DialogueNameIndex.Find`, its "unknown" message in `DialogueResolver`, and `EntityHookCommands.FindFile` if hooks use it.
- **A hook command that doesn't fit the stored shape.** A `.hike` holds one name, one operator and one whole number per command. Anything more needs a format bump. A test checks this.

**`HookId` numbers are stored in `.hike` files.** Never change or reuse one. 1, 2, 5 and 6 belonged to commands hooks refuse; the next free one is 11.

### Differences from the spec

- **Repeat-safe has a third answer, `DependsOnFile`.** `add_status:` depends on the effect's stacking, and `ApplyItemEffectsAction` on its effects. Step 4 must decide whether to look inside the file or stay quiet.
- **`EActionCommand` is gone.** `HookId` carries its numbers.
- **`ConversationAction.NeedsSpeaker` is gone.** The registry is the only place that says it. A test compares needs-speaker and closes/holds with each class's `Execute` source.
- **`behavior:` counts as not closing the conversation,** though the brain node it starts may remove the speaker.

### For the next steps

- **Pickers (step 5):** `Parameters`, `Form` and `Template` say what to offer. Two things are missing: `DialogueNameIndex` can't list all names of a kind, only find one; and nothing turns an edited command back into text.
- **Step 4:** a file whose class has no descriptor, or that can't be read, has a null `Behavior` and counts as `Unsafe` to repeat.
- **Rebuild the name index when an authored file's content changes,** not only when files are added or moved, because it now holds classes and descriptions.
- **`validate_uids --fix` changed the same 178 unrelated files** again. They were restored.
