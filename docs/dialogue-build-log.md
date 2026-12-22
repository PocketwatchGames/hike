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
- **The `.gitattributes` entry for compiled outputs: do it in step 3.** Done.

**Step 1: shared model**

- **Errors and output are tangled.** `TresWriter.cs:185-364` finds unknown languages, conditions and actions while it writes. The live validator needs them without writing, so split resolving from emitting.
- **`Report` prints to the console** (`Program.cs:10-32`). Make it a problem list. Rename it and `Program`; those names are too general for a project with no namespaces. No other class names collide.
- **Two throws would reach the tool uncaught** when a script's `.uid` sidecar is missing (`Program.cs:137`, `TresWriter.cs:533`). Turn them into problems.
- **Paths:** the root comes from `AppContext.BaseDirectory` (`Program.cs:44`). In the game, pass in `ProjectSettings.GlobalizePath("res://")`. `ResourceIndex` is otherwise plain `System.IO`.
- **Line endings:** the writer uses `Environment.NewLine`, so it writes CRLF on Windows, and `WriteIfChanged` compares raw text (`TresWriter.cs:562-571`). Write LF and compare without regard to line endings.
- **`WorldScope.cs` has no Godot types**, so the importer can link it and drop its own copy of the rule (`ResourceIndex.cs:138-157`).
- **Compiler settings:** the game and importer have nullable off and no implicit usings. `validate_script_vars` has nullable on, so linked files need `#nullable disable` there.
- **Every new `.cs`** under `scripts/` or `tools/` needs a `.cs.uid` made by `validate_uids --fix`. On the real tree that also edits 178 unrelated files; step 3 below says how to avoid it.
- **Tests go under `tools/`.** `hike.csproj` excludes only `tools/**`, so a test project anywhere else would compile into the game. No test framework is in the NuGet cache. A console project that exits non-zero on failure matches the other tools and needs no download. SDKs 9.0.306 and 10.0.102 are installed with the .NET 8 runtime, and there is no `global.json`.

**Step 2: command registry**

- **`.hike` files store each hook command as a number.** Done: the number is now `HookId` in the registry, unchanged from the old `EActionCommand` values.
- **Hooks are stricter than sheets.** They refuse speaker commands and `teach:`, and match names case-sensitively. The importer ignores case. Both kept.

**Step 3: format and conversion** (done; these are facts about the old sheets)

- **Names:** sheets wrote characters with a trailing underscore (`intro_mayor_`). File names drop it.
- **Expected counts:** 24 characters, 218 text rows (22 of them shop lines), 60 choices, 243 loc keys, 7 npcvars.
- **No awkward cases in today's content:** no character is in two sheets, no extra columns, no silent choices, and all names and descriptions are on first rows. One blank row (test_world line 50) is dropped.
- **Ids:** all 243 keys match `[a-z][a-z0-9_]*`. Nine already look like the new `<character>_<6 base32>` form, so check uniqueness, never shape. Check against all loc files, because keys share one namespace. File names must be unique across worlds for the same reason (`<character>_name`, npcvar names).
- **`scripted` marks:** the importer can't reflect on game classes. Read `[ConversationKey]` constants from the source text. All 21 are in `WorldScriptAntica.cs:112-134`, and they match today's 21 orphan warnings exactly.

**Step 4: validator** (done; the check that a variable is used outside dialogue covers `scenes/` too)

- **The seven lines over 25 words**, counted with markup removed: `hermit_join_01` 26, `intro_librarian_about_01` 36, `intro_librarian_watchfolk_01` 26, `intro_mayor_village_01` 30, `intro_mayor_sanctuary_01` 27, `intro_wanderer_seer_again_01` 34, `intro_wanderer_seer_01` 36. 35 lines are over 18. The exact counts depend on what counts as a word (a dash on its own, for example).
- **Empty-chooser check:** the librarian's `city` group should warn, because its one response needs `npcvar:map=false`. Festering man's `language` and `mates` groups have complementary conditions and shouldn't, so the check must understand complements.
- **The new `Say` flag** goes on the 12 `Say*` constants. The 9 `Talk*` constants are script-opened and exempt.
- **Standing-line rules** were in `Mob.Scripted.cs`. They are now `ConversationBranch.CanBeSaid`, used by the game and by `worldmap_check`.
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
- **Importer:** 24 conversations, 7 npcvars, 21 warnings, all orphan branches (19 `intro_fairy`, 2 `southfork_leader`). Step 3 marked those 21 `scripted`, which left 0. Step 4's checks bring it to 37, listed there. It prints these as plain text, so they aren't in the 128. It takes about 1s.
- **Other build tools:** `loc_generator` wrote 151 keys with no warnings. `validate_script_vars` passed with 20 variables.
- **`worldmap_check`:** Antica 68 name references, 0 broken. test_world 0 references. Each prints one content error that is older than this work: Antica has an orphaned override (`bridge_entrance.hikescene` at (63, 161), entity 2), and test_world has a `buried_spot` at (-73, 119) with nothing buried.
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

The importer's code now lives in `scripts/data/conversation/authoring/` as plain C#, compiled into the game and into the tools. Every compiled file comes out the same as before. The old sheets it still read are gone since step 3.

**The inspector is decluttered the same way:**

- **Flags** sit near the top as checkboxes. `Grunts` is this row's: ticking it adds or removes `vocalize` in the row's own `on start` cell, which then does not list it as a command. `Undismissable` and `Scripted` are the branch's, labelled so. They are off, with a tooltip saying why, on a choice, an opening or a shop line.
- **The options text** is hidden unless it holds something the checkboxes cannot show: an unknown keyword, or options on a row that takes none. Then it is the way to fix it.
- **A command's plain English is its tooltip**, not a line under it. A wrong one has its button in the error colour.
- **Each command list's raw text is behind a `Text` toggle.** It opens by itself, and stays open, while a command in the cell is wrong or is one the pickers cannot hold, so a broken cell can always be reached.
- **Name and description are no longer in the inspector.** They describe the character, not a row.
- **The conversation key is the inspector's header**, with its picker, Rename... and the Player box beside it. Its tooltip carries the row's line, file and id ("Line 2 of intro_fairy.tsv, id intro_fairy_greeting_01"). The old "Line 2: Paragraph 1 of 'greeting'" heading repeated the key and the Player box, and now shows only when there is no row: no character selected, or a file that could not be read.
- **The Id row is hidden** unless the id is a copy or not an id, which is when its New id button is needed.
- **The file format is unchanged.**

### What was built

| File | What it does | Was |
| --- | --- | --- |
| `DialogueProblem.cs` | `DialogueProblem` (severity, message, file, line, row) and `DialogueProblemList` | `Report` |
| `DialogueModel.cs` | `DialogueWorld`, `DialogueRow`, `DialogueCharacter`, `DialogueBranch` and the rest | `Sheet*` classes |
| `DialogueBuilder.cs` | Rows to characters: branches, groups, openings. Reads no files. Its reachability warnings moved to `DialogueValidator` in step 4 | `ConversationSheet.Build` |
| `DialogueCommand.cs` | One action or condition: its text, its parsed form, and the files it names. Step 2 rewrote it | the `*Cell.cs` files |
| `DialogueNameIndex.cs` | Finds files by name. Uses the game's `WorldScope` | `ResourceIndex` |
| `DialogueResolver.cs` | Looks up everything the cells name, and reports what doesn't exist | half of `TresWriter` |
| `DialogueVariables.cs` | The npcvars the rows declare | `VarDeclarations` |
| `DialogueTresWriter.cs` | Model to `.tres` text | the other half of `TresWriter` |
| `TresDocument.cs`, `TresContent.cs` | Reads a `.tres` without Godot; tells whether two hold the same data | new |
| `DialogueCompiler.cs`, `DialoguePaths.cs` | The entry points, and where files live under a repo root | `Program.cs` |

**Entry points**, all taking the same `DialogueProblemList`:

```csharp
List<DialogueWorld> worlds = DialogueReader.ReadWorlds(repoRoot, problems);
var index = new DialogueNameIndex(repoRoot, problems);
DialogueCompiler.Check(worlds, index, problems);                 // problems only
var result = DialogueCompiler.Compile(worlds, index, repoRoot, problems);  // plus the text, in memory
DialogueCompiler.Write(result);                                  // the only call that writes
```

`Compile` gives no outputs if there is any error, in any world. `Write` skips a file whose content is already right and returns how many it wrote.

**Tools that need the model** import `tools/dialogue_authoring.props`, which lists the shared files once. `tools/conversation_import` only prints what the shared code reports.

**When is a file "already right"?** Loc files: when they match apart from CRLF. `.tres` files: when `TresContent.AreEqual` says both load to the same data. It ignores order, spacing, array types the class already declares, and properties left at their class default. Anything it can't parse or doesn't know counts as different, so the file is written.

### Tests

`dotnet run --project tools/dialogue_tests` takes about 20s and exits non-zero on a failure. Add part of a test name after `--` to run only those.

- A test is any `public static void` method in a class whose name ends in `Tests`.
- `TestTree` makes a throwaway repo with one of everything a dialogue file can name. `ProblemTests` has one short file per error; `ValidatorTests` (step 4) covers the warnings, both firing and staying quiet.
- `CompilerTests.Everything` is a character that uses every command and condition. Add new commands to it: the comparison tests run on its output, including one that changes each character in turn and expects "different".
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
- **Step 5:** build one `DialogueNameIndex` and reuse it; call `Check` on each edit with a new problem list. Rebuild the index when a file it names is added or moved. `Compile` needs every world's rows, because `npc_variables.tres` comes from all of them.

## Step 2: command registry

Every action and condition is now one descriptor in a table. Dialogue files, placement hooks, `.tres` writing, `worldmap_check` and the plain-English previews all read that table. What each accepts, its error messages, the compiled files and the `.hike` bytes are the same as before.

### What was built

| File | What it does |
| --- | --- |
| `scripts/data/scripting/CommandRegistry.cs` | The table: `Actions` and `Conditions`. Look up by class with `ForClass`, by stored hook number with `ForHook` |
| `scripts/data/scripting/CommandDescriptor.cs` | What a descriptor holds: written form, parameters and their types, preview wording, the resource it becomes, needs-speaker, repeat-safe, closes/holds, hook number, error wording |
| `scripts/data/scripting/ActionCommand.cs` | Turns text into a descriptor plus arguments (`Parse`, `ParseCondition`), and `Describe()` for the preview. Conditions use it too |
| `authoring/DialogueCommand.cs` | An `ActionCommand` in a dialogue cell, with the files it names. One class for actions and conditions |
| `authoring/DialogueNameIndex.cs` | `Find(parameter type, world, name)` replaces the method per kind. It also reads which class each authored action or condition file uses, and its description |
| `scripts/data/scripting/EntityHookCommands.cs` | Builds a hook's action from its descriptor |

- **`description`** is an optional field on `ConversationAction` and `ConversationCondition`, filled in on the 11 authored action files. A file without one shows its class's wording.
- **Authored files:** a descriptor with no `Prefix` covers a class that only a file can use, such as `OpenShopAction`.

**Getting a preview or a behaviour:** use `DialogueCommand.Describe()`, `.Behavior` and `.Repeat`. For an authored file they look through to the class inside it; `ActionCommand.Describe()` can only say "Runs 'open_shop'".

### Adding a command

1. Add its descriptor to `CommandRegistry.Actions` (or `Conditions`).
2. Add its `ConversationAction` (or `ConversationCondition`) subclass, with a `.cs.uid`.

That is enough for it to work in dialogue and, with a `HookId`, on hooks. This was tried with a throwaway command. The tests then ask for up to three more lines:

- **A row in `TresContent.Defaults`**, if the class is new. That code runs without Godot, so it can't ask the class for its defaults. Without the row, a file the Godot editor has re-saved may be rewritten when it didn't need to be.
- **A row in `CompilerTests.Everything`**, the sample character.
- **The pinned hook-number list in `CommandTests`**, if it has a `HookId`.

Two cases need more:

- **A new parameter type** (naming a kind of thing no command names yet) also needs its lookup in `DialogueNameIndex.Find`, its "unknown" message in `DialogueResolver`, and `EntityHookCommands.FindFile` if hooks use it.
- **A hook command that doesn't fit the stored shape.** A `.hike` holds one name, one operator and one whole number per command. Anything more needs a format bump. A test checks this.

**`HookId` numbers are stored in `.hike` files.** Never change or reuse one. 1, 2, 5 and 6 belonged to commands hooks refuse; the next free one is 11.

### Differences from the spec

- **Repeat-safe has a third answer, `DependsOnFile`.** `add_status:` depends on the effect's stacking, `ApplyItemEffectsAction` on its effects, and a file that writes a variable on what it writes. Step 4 stays quiet about all three.
- **`EActionCommand` is gone.** `HookId` carries its numbers.
- **`ConversationAction.NeedsSpeaker` is gone.** The registry is the only place that says it. A test compares needs-speaker and closes/holds with each class's `Execute` source.
- **`behavior:` counts as not closing the conversation,** though the brain node it starts may remove the speaker.

### For the next steps

- **Pickers (step 5):** `Parameters`, `Form` and `Template` say what to offer. Two things are missing: `DialogueNameIndex` can't list all names of a kind, only find one; and nothing turns an edited command back into text.
- A file whose class has no descriptor, or that can't be read, has a null `Behavior` and counts as `Unsafe` to repeat. The validator stops following a conversation there instead of warning.
- **Rebuild the name index when an authored file's content changes,** not only when files are added or moved, because it now holds classes and descriptions.

## Step 3: new format and conversion

Dialogue is now one file per character, `resources/data/worlds/<world>/conversations/<character>.tsv`: 24 files in place of 4 sheets. Every row that needs a permanent `id` has one, and the id is its loc key. The compiled conversations did not change. The loc files and `npc_variables.tres` changed only in order.

### What was built

All in `scripts/data/conversation/authoring/` unless a path is given.

| File | What it does |
| --- | --- |
| `DialogueDocument.cs` | The editable model: a file's rows (`DialogueRow`), with `Add`, `Insert`, `Remove` and `Move`. A row stays the same object while it is edited. Setting a value cleans it |
| `DialogueReader.cs`, `DialogueWriter.cs` | File to document and back. Reading then writing gives the same bytes |
| `DialogueTsv.cs` | Bytes to cells: encodings, line endings, spreadsheet quoting |
| `DialogueText.cs` | Converts curly quotes, dashes and ellipses to plain ones, and keeps a value on one line |
| `DialogueIds.cs` | Makes and checks ids |
| `DialogueLayout.cs` | `<character>.layout.json`, the node positions. One line per node, sorted. The build never reads it, and none exist yet |
| `DialogueBuild.cs` | The whole build in one call |

**Entry points:**

```csharp
DialogueBuildResult result = DialogueBuild.Run(repoRoot, problems);      // what the build runs

DialogueDocument document = DialogueReader.Read(path, world, problems);  // one file
DialogueIds.AssignMissing(document, DialogueIds.Taken(worlds, index));   // in memory
DialogueWriter.Save(document, problems);                                 // does not assign ids
```

`DialogueCompiler.Compile` is now `Check` followed by `Emit`. The build assigns ids between the two.

### Editing a file by hand

- **Any editor works**: a text editor, Excel or LibreOffice. All 13 columns must be in the header. Cells missing from the end of a row count as empty.
- **Leave `id` blank on a new row.** The build writes one into the file, touching only that cell, and prints it. Rows that need one: every line, shop line and choice, and an `entry` row with a `teach:` command.
- **Reload the file after a build that added ids.** Saving an old copy blanks them, and the rows then get different ones.
- **Never change, copy or reuse an id.** Duplicates are errors, including across worlds.
- **To add a character, add a file.** Its name is lowercase letters, digits and single underscores, and must be new to every world.
- **To delete one,** delete the `.tsv` and also its `_conversation.tres` and `.layout.json`. The build doesn't remove them.
- **Put `scripted` in `options`** for a branch only a world script opens. That silences the "never reached" warning.
- **With an error in any world, the build writes nothing**, ids included.

Tested with real programs: all 24 files saved by LibreOffice, and by Excel in both its tab-separated formats, read back unchanged, apart from one line edited in Excel on purpose. The saves were automated, not made by hand in the windows.

### Differences from the spec

- **Any `teach:` on an `entry` row needs an id**, not only a language lesson, because every lesson is named after its row.
- **A file name must be unique across worlds.** The spec asks this only of ids, but `<character>_name` and npcvars are built from the name.
- **Blank rows** in the middle of a file are kept. Blank rows at the end are dropped.
- **Unknown columns** are kept as written, with no punctuation conversion. Known columns go back to the fixed order when the tool saves.
- **Adding ids keeps the file's own encoding and line endings.** A file saved from Excel as "Unicode Text" stays UTF-16, which git shows as binary, until the tool saves it.

### For the next steps

- **Step 5:**
  - Call `AssignMissing` on a file that was edited by hand before saving or compiling it. `Save` doesn't.
  - `document.Source` is the file as it was read. Compare its bytes with the disk to see whether another program changed it.
  - Row setters trim, so don't write the model's text back into a field while it is being typed in.
  - Deleting or renaming a character must also handle its compiled `.tres` and layout file.
- **Step 7:** build layout keys with `DialogueLayout.Branch(name)` and `Group(name)`. Use `Rename` when a branch or group is renamed.
- **The conversion code is deleted** (Andy, 2026-12-21). It and the old sheets are in git at `41dd47c1` and `818dd7d6`.
- **New `.cs.uid` sidecars:** copy the new `.cs` files into a scratch folder that has a `tools` or `scripts` folder, run `dotnet run --project tools/validate_uids -- --fix --root=<folder>`, and copy the sidecars back. A path without `--root=` is ignored, and the command runs on the real tree.
- **The CLAUDE.md files are up to date** as of this step.

## Step 4: validator

The build, and later the tool, now warn about dialogue that is well formed but won't show or play as meant. `worldmap_check` has its three new checks.

### What was built

In `scripts/data/conversation/authoring/` unless a path is given.

| File | What it does |
| --- | --- |
| `DialogueValidator.cs` | Text, reachability, loops and languages. Calls the two below. `DialogueCompiler.Check` runs it |
| `DialogueFlow.cs` | Plays every way a character's conversations can go. Finds choosers that come up empty and gifts that repeat |
| `DialogueVariableUses.cs` | Variables tested but never written, or written but never read |
| `DialogueOutsideNames.cs` | Every word in the scripts, resources and scenes, to tell whether a variable is used outside dialogue. Read once, on the first question |
| `DialogueLimits.cs` | The two word limits, 18 and 25 by default |
| `scripts/utils/TextMarkup.cs` | What `[lang:]`, `[narrate]`, `[input:]` and `[player_name]` look like: checks them, and counts words without them. `LanguageText` uses it too |

**Entry point:** `DialogueCompiler.Check(worlds, index, problems, limits)`. `limits` is optional.

**The one new error** is a character the UI font can't draw. The list of good ones is `DialogueText.Drawable`, and `font_check` compares it with the font. Two smaller additions: an error when `<character>_name` or `_description` is already a hand-written text key, and a warning when a hand-declared true/false variable is compared by size.

**Speed:** checking all 24 characters takes 1.6 ms once warm, 60 ms the first time. Building the name index takes 0.35s, and the outside-dialogue scan 0.6s, once per index. So the whole check can run on every edit.

**`worldmap_check`** (and every bake) now also reports:

- a `behavior:` node that the speaker's species doesn't have, for every NPC placed on the map or by a stamp override;
- a `scripted` mark that no constant names, or a constant naming an unmarked branch that dialogue doesn't reach;
- a constant marked `IsStandingLine = true` whose branch can't be said as a standing line. The 12 constants passed to `Say` have the mark: `[ConversationKey(IntroFairy, IsStandingLine = true)]`.

**Other tools:** `loc_generator` uses `TextMarkup` and `DialogueNameIndex` instead of its own copies, and skips compiled dialogue. `validate_script_vars` skips compiled conversations. Each problem is printed once, by the importer, with its row.

### What it says about today's content

37 warnings, no errors.

| Where | Warning | Real? |
| --- | --- | --- |
| `intro_librarian.tsv:21` | `city` has no choice to offer when `npcvar:map` is true | Yes. Ask about the mud again after getting the map and the conversation just stops, where other topics go back to the list. |
| `intro_librarian.tsv:5` | `intro_librarian_learn` is tested but never written | Yes. "Vyeshal?" and "What is Vyeshal?" are offered for ever, though the condition says they should go away once learned. |
| 7 lines over 25 words | `hermit_join_01` 26, `intro_librarian_about_01` 36, `intro_librarian_watchfolk_01` 26, `intro_mayor_village_01` 30, `intro_mayor_sanctuary_01` 27, `intro_wanderer_seer_again_01` 34, `intro_wanderer_seer_01` 36 | Yes, by the word limit. |
| 28 lines of 19 to 25 words | `southfork_leader` 6, `southfork_merchant` 4, `intro_librarian` 4, `southfork_guard` 3, `intro_fairy` 3, `festering_man` 2, `wanderer` 2, and 1 each in `intro_dying`, `intro_guard`, `intro_patron2`, `intro_watchman` | Yes, but mild. |

No other check fires on real content. The three `spawn_loot` gifts a player could try to repeat are all guarded correctly.

### What it can't judge

It stays quiet in these cases:

- **A condition file** (none exist yet), or an action file that may write a tested variable or teach a tested language. It stops following the conversation there.
- **`understands>=N` beside `understands:<id>`** in one character. The speaker's own language is only known on the placement.
- **A conversation a script opens.** Repeats inside it are reported, empty choosers aren't, because the script may have checked something first.
- **`DependsOnFile` actions.** A status effect stops at its own `maxStack`, and healing twice may be the point. Looking inside the files would still be a guess.
- **`+=` on a line or an opening.** It is usually a visit counter. On a choice it does warn.
- **A variable changed outside dialogue** is assumed able to rise to any value the conditions tell apart, so a chooser that needs it can be reported empty. It never counts as making something repeatable.

**The comprehension gate gives no empty-chooser warning.** It can empty a chooser, for a player who can't follow the speaker, but that is the language barrier working. Warning about it would flag nearly every foreign speaker. The warning about a choice hidden from the player who needs it covers the harmful case: a question such as "Do you speak the common tongue?", or a choice offered only below some understanding, that is in the speaker's own language.

### Adding a check

1. Put it in `DialogueValidator`, or in `DialogueFlow` if it depends on the order things happen. Report with `problems.Warn(row, message)`, and say in the message what to do about it.
2. Skip it for a character with `HasErrors`, so one typo doesn't raise several problems.
3. Add a firing case and quiet cases to `tools/dialogue_tests/ValidatorTests.cs`.
4. Run the importer and read every hit on real content. Drop or narrow a check that is wrong even once.

A new command that can take the speaker away for good needs `MayRemoveSpeaker` in its descriptor.

### Differences from the spec

- **A repeatable gift is reported on lines and openings too**, not only on choices.
- **A gift that can be repeated by cancelling** has its own warning: the gift is given on one line and the variable that stops it is set on a later one.
- **`scripts/data/characters/SpeciesData.cs`** has a new `RunsBehavior`, shared by `spawn_check` and `worldmap_check`.

### For the next steps

- **Step 5:** keep one `DialogueNameIndex` and call `Check` with all worlds after each edit. The first `Check` that meets a half-used variable pays for the 0.6s scan, so build the index and run one `Check` off the main thread when the tool opens. Rebuild the index when files outside dialogue change.
- **Telling the two length warnings apart:** `DialogueProblem.Length` is `OverTarget` or `OverCeiling`; every other problem has `Fits`. For a live badge use `limits.Judge(TextMarkup.CountWords(text))`. Export the limits as settings and pass them to `Check`.
- **Step 7:** `DialogueValidator.ReachedBranches(character)` gives the branches a conversation can get to.
- **Step 8:** the preview is where the comprehension gate can be seen. An `understands>=N` choice in a foreign language can still be hidden by the gate even when its condition passes.

## Step 5: tool shell

"Dialogue Editor" on the main menu opens a screen with every character on the left, the selected character's rows in the middle, the selected row's fields on the right and the problems below. Everything the later views need (edits, undo, selection, saving) is one object they share.

### What was built

**The model**, plain C#, in `scripts/data/conversation/authoring/` unless a path is given:

| File | What it does |
| --- | --- |
| `DialogueWorkspace.cs` | Everything open in the tool: files, selection, edits, renames, new and deleted characters, saving, changes on disk, problems |
| `DialogueFile.cs` | One character's file and layout, as they are now and as they are on disk |
| `DialogueHistory.cs` | Undo and redo, as whole-file snapshots that keep each row's identity |
| `DialogueRename.cs` | Renames a branch or choice group and every `goto` to it |
| `DialogueReferences.cs` | Finds the resources and scenes that use a conversation, before it is deleted |
| `DialogueFields.cs` | Which row holds a branch's value, which columns a row uses, what a `goto` can lead to |
| `scripts/data/scripting/CommandDraft.cs` | One action or condition as a verb and parameters, from its text and back. Text it can't take apart stays plain text |

**The screen** is in `scripts/authoring/dialogue/`, with its scenes in `scenes/authoring/dialogue/`. `DialogueEditor` holds the workspace, buttons, keys and dialogs. `DialogueCharacterList`, `DialogueRowList`, `DialogueInspector` and `DialogueProblemsPanel` are its views. Word limits, colours and undo depth are in `resources/data/world_authoring/editor/dialogue_editor.tres`.

**`DialogueScriptNames`** finds the script that names a branch, using `WorldScriptNames.In`, which `worldmap_check` now uses too.

**`dialogue_check`** (`--headless -- "dialogue_check 1"`, about 80s) copies the content to a temp folder, opens the real screen on the copy, types in every box of every row, undoes it, saves, and compares the files byte for byte. It also tries renaming, refusals, new and deleted characters, files changed on disk and closing with unsaved work. Run windowed with a folder instead of `1`, it saves pictures there.

**Speed**, on the real content: opens in 0.8s, 5 to 7 ms per key press, checking included.

### Differences from the spec

- **`id` can't be typed.** It is permanent, so the box is locked. A broken or copied id gets a "New id" button.
- **Saving compiles every character**, as the build does, and writes only files whose content changed. If any character has an error, the edited files are still saved but nothing is compiled, and the status line says so.
- **A file changed on disk** shows a bar with Reload and Keep mine, not a dialog, and nothing saves until one is chosen. Undo brings back unsaved work that Reload replaced.
- **A file that can't be read properly** (a tab in a value, a broken header) is listed with its problem but can't be edited, because saving it would lose text.
- **Deleting a character** is refused while any resource or scene uses its conversation, not only an `NpcData`.
- **A script constant whose speaker can't be found** blocks renaming that branch for every character in its world.
- **An unknown column** is kept through a save but not shown.

### Not done

- **Rows can't be added, split, moved or deleted yet.** Step 6 has adding and splitting. No step has deleting.
- **Markup colouring and completion** in the text box. No step names it; step 6 is the natural place.
- **Word badges, the amber and red fields, and quotes changing as you type** are step 6's. Curly quotes are already converted in the row; the box keeps showing what was typed until it is left.
- **The build always uses limits of 18 and 25.** Changing them in `dialogue_editor.tres` changes only the tool.

### For the next steps

- **Adding a view:** implement `IDialogueView`, give `DialogueEditor` an `[Export]` for it and add it to `Views`. `Repaint` runs at most once a frame after any change.
- **Changing rows:** always inside `Workspace.Edit`, or `Workspace.Type` for a box being typed in, which makes the whole visit one undo step. Call `Commit` when the box loses focus. Change `Layout` inside `Edit` too, and it undoes with the rest.
- **Filling a text box:** use `DialogueWidgets.Show`, which leaves the caret alone unless the value really changed.
- **A branch's `goto`, `language`, `condition` and `options`** can sit on any of its rows. Use `DialogueFields.Home` to find the one to read or write.
- **Shared parts:** `picker`, `namePrompt`, `Say` (status line), `Tell` and `Confirm` on `DialogueEditor`.
- **New rows** can be left without an id. They get one when the edit is committed.
- **Undo goes back to the row that was selected when the edit was made.** Redoing an insert therefore selects the old row, not the new one.
- **Extend `DialogueCheck`** for each new view.

## Step 6: script view

The centre of the screen is now two tabs, **Script** and **Rows** (Ctrl+Tab and Ctrl+Shift+Tab switch). Script shows the character's conversation as it reads: each branch as a heading with its lines under it, each choice group indented under the first branch that leads to it, the player's choices in it. Every line is a text box that can be typed in where it stands.

The view is for the words. Flow is designed in the graph (step 7), so here it is only marked, compactly, and the text box gets most of the width:

- **The character's name and description** are two compact fields above the Script and Rows tabs, so they can be edited from either (`DialogueCharacterHeader`). Each writes to the row that holds it, as the inspector did. NPC lines carry no speaker label. A player choice is marked `>` and indented. A choice with a condition is marked with a green `?` instead (`conditionColor`), and hovering it shows the condition as written and in plain English. If the condition names something that does not resolve, the `?` is in the error colour.
- **Commands show as written** in their cells (`vocalize`, `npcvar:customs=true`, `disable:this_way3_talk`), in red when a name doesn't resolve. The tooltip says what each does in plain English. `»` before the text marks `on start`, `«` after it marks `on complete`, and `?` marks a condition. `vocalize` is not spelled out: it is a `!` with "Grunts" in its tooltip (`DialogueEditorData.vocalizeCommand`, `vocalizeGlyph`, `vocalizeHint`), kept with the notes rather than before the text. It goes on the branch heading when the branch's first paragraph grunts, and in the notes to the right of any other line.
- **A branch heading carries the branch's settings on one line**: its language, `? condition`, `#` (undismissable), `*` (scripted), `!` (its first paragraph grunts), and `-> goto` or `×` when the conversation ends, each with a tooltip. The name and its marks are one label, so they sit on one baseline (a separate `Label` beside a `RichTextLabel` sat a few pixels off). A choice ends with `-> branch` (a link) or `×`.
- **Side marks stay on one row.** Past a width cap they are cut with `...` and the tooltip has them in full, so a simple line is one text row high. `dialogue_check` holds that.
- **The word count shows only over a limit**: amber over 18, red over 25, with a wash of the same colour on the box.
- **Problems** other than length show as one `¤` beside the line, with the messages in its tooltip. They are also in the problems panel.
- **The glyphs are `[Export]` strings on `DialogueScriptView`**, so icon art can replace them. The UI font (m5x7) has Latin-1 only, so the approved ▸ ▶ ✓ → ■ became `>` `»` `«` `->` `×`. `¤` is the problem mark because `!` is vocalize. `dialogue_check` fails if a glyph is not in the font, rather than letting a system font draw it.

### What was built

**The model**, plain C#, in `scripts/data/conversation/authoring/`:

| File | What it does |
| --- | --- |
| `DialogueScript.cs` | The order the script view shows a file in: openings (`entry` rows), branches with their paragraphs, each group under the first branch that goes to it, groups nothing reaches, shop lines, and rows that belong nowhere |
| `DialogueStructure.cs` | Splitting a paragraph, adding a line after one, and deleting a row, with the reason each is refused |
| `DialogueWorkspace.cs` | `Split`, `AddAfter`, `WhyNotDeleteRow`, `DeleteBreaks` and `DeleteRow`, each one undo step that selects the row it leaves in place |
| `scripts/utils/TextMarkup.cs` | `Scan` reports where each tag, token, language span, narration span and mistake is. `Check` now runs on it, with the same messages. `Completions` lists the tags that finish what is being typed |

**The screen**, in `scripts/authoring/dialogue/`:

| File | What it does |
| --- | --- |
| `DialogueScriptView.cs` | The view. Reuses its controls between repaints and skips a line nothing about has changed |
| `DialogueScriptLine.cs` | One line: choice mark, what runs as it starts, the text box, what runs after it, the word count when over a limit, a problem mark, and where a choice goes |
| `DialogueScriptHeading.cs` | A branch, group or section heading. Clicking selects its row |
| `DialogueChips.cs` | Commands and marks, as written, in one label with plain English in its tooltip. It is capped in width: separate labels each kept their full width and pushed the screen past the window. Beside a line it is cut short instead of wrapping |
| `DialogueCharacterHeader.cs` | The character's name and description, above the tabs |
| `DialogueTextBox.cs` | The text box used here and for the inspector's `text`: curly quotes, `…` and dashes become plain as they are typed, and `[` offers the tags that fit |
| `DialogueMarkupHighlighter.cs` | Colours tags, tokens, language and narration spans, and mistakes in red, from `TextMarkup.Scan` |

**Keys:** Ctrl+Enter splits a paragraph at the cursor. Ctrl+Shift+Enter adds a line after this one. Ctrl+Shift+Delete deletes the line, and so does Delete in the Rows tab. The toolbar has the same three as buttons.

**Word limits** are the ones in `dialogue_editor.tres`.

**`dialogue_check`** now also: checks that every glyph is in the UI font, types in the hidden options text and opens every command list's raw text to type in it, ticks and unticks Grunts on every row that can grunt (and that it is ticked on every row that already does), types in the character's name and description once per character, checks that the key's tooltip carries the line and id and that the Id row shows exactly for a broken id (copying one id onto another row shows it and its New id button), finds every text row of every character in the script view with the same text, the count shown only when it is over a limit, its commands as written and none in red, the choice mark only on choices and `?` only on a choice with a condition (whose tooltip says it, and which turns red when the condition names nothing), `!` in place of every `vocalize`, on the heading for a branch's first paragraph and to the right of any other line, every simple line the same one-row height, the screen following the window when it is widened (windowed only), splits a paragraph with Ctrl+Enter, adds a paragraph and a choice, types a line past both limits, types curly quotes into a line and into a name, completes `[nar` to `[narrate]`, checks the colours of a good and a bad tag, deletes a branch's first row, has a delete refused, and deletes from the Rows tab. All of it is undone, and the save at the end still writes nothing.

**Speed**, on the real content: 2 to 4 ms per key press in the script view, checking included. The view does nothing while its tab is hidden.

### Deleting a row

Deleting was not in the spec. What was chosen:

- **The next row of the branch takes over.** If the deleted row starts a branch, the row after it in the branch (an empty paragraph included) gets the branch's name. The branch's `goto`, `language`, `condition` and `options` move to the branch's first row if that row doesn't already have its own. `name` and `description` move to the next row with dialogue.
- **Deleting all of a branch is refused while anything goes to it**, naming the lines. So is deleting the last choice in a group that a branch goes to. Point them elsewhere first. A branch a world script names is refused for the same reason renaming it is.
- **The only row of a file can't be deleted.** Delete the character instead.
- **An id written outside the dialogue** (in a script, resource or scene, found the same way as a rename) asks before deleting, because whatever names it will stop finding it.
- **The line's text goes when the character is next compiled.** Nothing else is done for the loc key. A `teach:` lesson in the row is named after its id and goes with it, so a save that has learned it keeps a lesson nothing teaches any more. That costs nothing before release.
- **The node positions** of a branch or group that disappears are removed from the layout, in the same undo step.

### Differences from the spec

- **The centre is a pair of tabs**, Script and Rows, rather than a view that replaces the row list. The row list is still the quickest way to see every column.
- **The script view also shows openings, shop lines, and rows that belong nowhere**, under their own headings, so every row with text can be reached.
- **A row with no text inside a branch is an empty paragraph**, not "no dialogue". Adding a line makes one, so it has to be visible. `DialogueFields.BranchStart` changed to match.
- **Splitting moves `on complete` to the second half.** The first half keeps the id and `on start`. Only a paragraph can be split: a choice is one line by definition.
- **The inspector's `text` box is the same box as the script view's**, with colouring and completion. `notes` stays plain. One-line boxes (the character's name and description among them) turn curly quotes plain too.
- **Commands are shown as written, with plain English only in tooltips** (from `DialogueResolver`). The first version printed sentences under every line and the speaker's name beside every line, which buried the words.

### For the next steps

- **Step 7 (flow graph)** is another tab in `Centre` on `DialogueEditor`. `DialogueScriptView.Go(row)` scrolls the script to a row and focuses it, for "show in script". Any change made inside `Workspace.Edit` repaints every view, so an edit in the graph shows in the script at once with nothing extra. For reordering paragraphs and choices, use `DialogueScript.Of` for the order rows are shown in and put the moving in `DialogueStructure`: moving a branch's first row needs the same handing-on of the branch name and fields as deleting does.
- **Step 8 (runner and preview)** can reuse `DialogueTextBox` and `DialogueMarkupHighlighter` read-only, and `TextMarkup.Scan` for anything else that needs to know where markup is.
- **Step 9 (search and shop lines):** a search result can jump with `DialogueScriptView.Go(row)`. The script view already lists `shop:` rows under their own heading (`EScriptSection.ShopLines`), so they can be typed in there today.
- **Not tried:** the mouse wheel over a text box inside the scroll area (the check uses keys), and a very long character (the longest today is 35 rows).

## Step 7: flow graph

The centre has a third tab, **Graph**, between Script and Rows. It draws the character as a flow graph: a **Start** node for the ways the conversation opens, one node per branch, and one node per group of choices. A branch links to the group it goes to; each choice links to the branch it leads to; each opening links to the branch it opens on.

**Nodes are collapsed by default**: a title with the node's name and glyph marks only, and its links all leaving from one port. The `+` in a title shows the node's lines and `-` hides them again. Which nodes are open is view state, kept per character for the session and never written to the `.tsv` or the layout. Open, the lines are the same text boxes as the script view's (`DialogueScriptLine`), so words can be typed in either view and show in the other at once. Clicking a node selects its first row; a row selected anywhere selects its node.

What the graph is for, and how it is done:

- **Making a link:** drag from a choice's port (or a branch's, or an `entry` opening's) onto a node. From a collapsed group or start, the drag works when the node has one line; otherwise it changes nothing, opens the node, and says to drag from the line meant. Breaking a link from a collapsed node works the same way: it applies when one line leads there. **Breaking one:** grab the end of a link where it enters a node and drop it in empty space; the choice or branch then ends the conversation. Dropping a new link in empty space asks for a name and makes a branch there, open (from a choice or an opening) or a group of choices (from a branch), linked and placed, as one undo step. Dropped on a node, it is nudged down or right, whichever is nearer, to the first place it overlaps nothing; nothing else moves. Right-click on empty space makes an unlinked one.
- **Reordering** (in an open node): paragraphs of a branch, and choices of a group, move by dragging their grip (`¦`, shown when a node has more than one line) or with Alt+Up / Alt+Down in the text box. Only within their node. Moving a branch's first paragraph hands the branch name and its `goto`, `language`, `condition` and `options` to the new first row, as deleting does.
- **Moving a node** writes only the layout sidecar (a click that moves nothing writes nothing; snapping is off, since a snap on release moved nodes that were only clicked). Moving one pins every node, as making one does, so nothing else jumps when the automatic layout would have changed. **Arrange** forgets every position and lays the graph out afresh. A character with no layout is laid out in columns from the start, breadth first. Nodes that are not pinned in a character that has some go in one column to the right of the pinned ones.
- **Marks** are the script view's as glyphs only: the node title carries `?` (condition), `#`, `*`, `!` and `×`, with the branch's language in the name's tooltip rather than as a word; `»` and `«` before and after a line stand for all of that cell's commands (named in the tooltip); a choice shows `×` when it ends and a red `-> name` when it names nothing, since a link draws the rest.
- **The wheel** pans (Shift sideways), Ctrl+wheel zooms about the mouse, at 50%, 100% and 200% only: the pixel font is unreadable between. The wheel over a text box pans too.
- **In script** jumps to the selected line in the script view.

### What was built

**The model**, plain C#, in `scripts/data/conversation/authoring/`:

| File | What it does |
| --- | --- |
| `DialogueGraph.cs` | The nodes and links of a document (`DialogueGraph.Of`), from the same order as the script view. The openings are the `entry` rows, or, without them, the branches whose conditions are walked until the first unconditional one. `Place` lays the nodes out from the layout and their sizes |
| `DialogueStructure.cs` | `Siblings`, `WhyNotMove`, `Move` (rows trade places among their own slots in the file, so nothing else moves), `WhyNotLink`, `Link`, `AddNode` |
| `DialogueWorkspace.cs` | `Move`, `Link`, `WhyNotNewNode`, `NewNode`, `Place`, `Unplace`, each one undo step |
| `DialogueLayout.cs` | Saving an empty layout now removes the file, so undoing every move and saving leaves nothing behind |

**The screen**, in `scripts/authoring/dialogue/`:

| File | What it does |
| --- | --- |
| `DialogueGraphView.cs` + `dialogue_graph_view.tscn` | The view, on a `GraphEdit`. Reuses nodes and lines between repaints; turns port drags into `Workspace` calls once the drag ends |
| `DialogueGraphNode.cs` + `dialogue_graph_node.tscn` | One node. Its name and marks are one label in the title bar |
| `DialogueMarks.cs` | The marks the script view and the graph share, moved out of `DialogueScriptView` |
| `IDialogueLineHost.cs` | What a `DialogueScriptLine` or heading needs from the view it is in, so both views use them |

The glyphs, hints and mark colours moved from `DialogueScriptView` to `DialogueEditorData` (`dialogue_editor.tres`), since two views use them. `gripGlyph` (`¦`), `expandGlyph` (`+`), `collapseGlyph` (`-`) and their hints are new.

**`dialogue_check`** now also: opens every character in the graph collapsed, then opens every node and closes them all again, and checks both ways that its links are exactly the ones its compiled rows have (135 links open, merged per node collapsed), that no two laid-out nodes overlap, that every line is in an open node with the same text (196 lines), and that opening and closing wrote nothing; clicks a collapsed node and checks its first row is selected, and selects a row in the script and checks its node is selected in the graph; drags from a collapsed group and checks it opened and nothing changed; makes a link by dragging a choice's port onto a branch; breaks one by dragging its end off; drags a choice's port into space, names the new branch, checks where it was placed, that no other node moved, and types in it; drops a new branch onto a node and checks it was nudged clear of every node with nothing else moved; reorders a paragraph by its grip and back with Alt+Down, and a choice with Alt+Up and back by its grip; types in the graph and reads it in the script, and the other way; uses In script; wheels over a box; moves a node by its title and saves, checking that only the layout file changed, then undoes and saves, checking that nothing changed. Headless runs now size the editor to 1920x1080, since the mouse can only reach what fits in the window.

### Differences from the spec

- **Openings that come from branch conditions can't be relinked by dragging**: they are the branch's own condition, in file order, and the tooltip says to change it there. Openings from `entry` rows can.
- **A new node is added at the end of the file.** Its place in the file means nothing to the runtime.
- **No deleting nodes in the graph.** Delete line (or Ctrl+Shift+Delete) deletes lines as in the script view, with its refusals; a branch goes with its last line.
- **Alt+Up / Alt+Down do nothing in the script view.** Order is designed in the graph, and a move there between branches would be a different operation.
- **The start node has a layout key of its own** (`start`), so it can be moved like any other.

### For the next steps

- **Step 8 (runner and preview)** can highlight the line being played with `DialogueGraphView.NodeOf(row)` / `LineOf(row)`; selecting a row already scrolls the graph to it.
- **Step 9 (search and shop lines):** shop lines are not in the graph; the script view has them.
- **Not tried:** a character with dozens of branches. The automatic layout does nothing about crossing links; Arrange plus hand placement is the remedy, which Andy accepted.
- **A collapsed node's port sits under its title**, on a thin body, because a `GraphNode` port belongs to a child, not the title bar.

## Step 8: runner and preview

The flow of a conversation is now `ConversationRunner` (`scripts/data/conversation/`), which knows nothing of the screen. `ConversationController` is its host in the game: it types the lines into the speech bubble, builds the choice buttons and runs the actions the runner hands it. The centre has a fourth tab, **Play**, the preview, which is a second host of the same runner over a simulated world. It plays the actions as a list and runs none.

What the preview does:

- **It plays the rows as they stand, saved or not.** Each play compiles the character in memory with `DialogueTresWriter` (the build's own writer), writes it to `user://dialogue_preview/`, and loads it with the resource cache off. So the preview plays the same `ConversationData` the game would load after a build, with the same conditions, visibility gate and text rendering. A character with an error does not play, and the first error is shown instead.
- **From** (the toolbar's first picker) plays from the opening (`Start`) or from any branch, as a world script opens one (`openAt`). `|<` plays again. It turns yellow when the rows changed since the play began. Choosing a character plays it.
- **The transcript** shows each branch's name as it starts, then each paragraph as `LanguageText.RenderBbcode` renders it for the simulated player, the choice picked (`>`), every action at the moment it would fire (`»` or `«` and its written form, with the plain English and "Not run in the preview" in the tooltip; vocalize is `!`) and the end (`×`, with the reason in the tooltip). Clicking any line selects its row. Each paragraph selects its row as it plays, so the inspector and the other views follow.
- **Every choice of a chooser is listed.** One the player would not see is a disabled button, with the reason beside it: `? <condition>` when its condition failed, or `<score>/<roll>%` when comprehension hides it (and in grey when it is shown, so the gate can be read either way).
- **The state panel** (right) has a row per language in `SimData.languages` except the common tongue (percent learned, 0 to 100), then one per variable the character tests or writes, in file order: a tick box for a true/false one, a number for a counter. The **speaker** picker in the toolbar sets the speaker's own tongue. It defaults to the language of the `NpcData` that speaks this conversation (`DialogueSpeakers`), and changing it plays again. Changing a percent or a variable re-renders the paragraph on screen and re-scores the chooser **without** firing its actions again.
- **Variable writes apply** to the preview's own `ScriptVariableBank`, and the panel shows them. **The state carries over** from one play to the next, so playing through and then from the start shows the return greeting; untick or reset a value by hand to start fresh. **An action that closes the conversation in the game** (`open_shop`, `recruit_to_party`, `kill_speaker`, `CommandRegistry` flow `Closes`) is listed and then ends the preview, as it would end the conversation. A hold (`name_player`, `change_appearance`) is listed and does not hold.

### What was built

**Runtime**, refactored with no change to how the game plays:

| File | What it does |
| --- | --- |
| `ConversationRunner.cs` | The flow, moved out of `ConversationController` in the same order: the host opens before the entry's actions; a paragraph is rendered as it begins, then its `on start` cell; `on complete` on the press past it; the chooser is scored, shown, then each visible choice's `on start` (stopping if one closed it); a pick sets the player's tongue, runs its `on complete`, then follows. Every action of a cell runs even after one closes the conversation. Holds count, and a release resumes. `IConversationHost` is what a host does, and `ConversationActionCall` an action with its moment and the line, choice or entry it is on |
| `IConversationWorld.cs` | What a conversation reads: text by key, the player's languages (`ILanguageReader`), the variables, the speaker's tongue, `SimData`. `ConversationContext` is the game's |
| `ILanguageReader.cs` (`scripts/utils/`) | What `LanguageText` needs of a reader: coverage and percent learned per language, the player's name, `SimData`. `Player` implements it, and so does the preview |
| `ConversationController.cs` | The host: bubble, buttons, name box, input; `Run` executes the action. `Accept` / `Cancel` are the presses, public for checks with `Runner`, `ShownLine`, `ChoiceButtons` and `onActionRun` |
| conditions, `ConversationVisibility.cs`, `LanguageText.cs` | Take `IConversationWorld` / `ILanguageReader` instead of the context and `Player` |
| `NamePlayerAction`, `ChangeAppearanceAction`, `OpenShopAction`, `RecruitToPartyAction`, `KillSpeakerAction`, `VocalizeAction` | Hold, release, close and vocalize through `ctx.runner` |

**The model**, plain C#, in `scripts/data/conversation/authoring/`: `DialoguePlayback.cs` (the variables a character tests and writes, in file order; the model entry, paragraph or choice behind each compiled piece, by position, which the compiler keeps) and `DialogueSpeakers.cs` (the language of the `NpcData` that speaks each conversation). Tests: `tools/dialogue_tests/PlaybackTests.cs`, including one that compiles every character and holds each compiled entry, line, choice and action cell to its model piece.

**The screen**, in `scripts/authoring/dialogue/` and `scenes/authoring/dialogue/`: `DialoguePreview` (the view and host), `DialoguePreviewWorld` (the simulated world), `DialoguePreviewLine`, `DialoguePreviewChoice`, `DialoguePreviewValue`, each with a scene. `restartGlyph` (`|<`) and `continueGlyph` (`...`) are new on `DialogueEditorData`.

**Checks:**

- **`conversation_check`** (new, `scripts/gui/ConversationCheck.cs`): in a running game (`-- "autostart 1" "exec_delay 4" "exec conversation_check"`), puts an NPC beside the player for every compiled conversation in every world, opens it through the real controller from its opening and from every branch, and presses accept and picks choices (rotating through them) until it ends, putting away a name box or appearance screen when one holds it. After every press it holds what the controller ran against what the data says that press fires, in order (the paragraph's `on complete` or the choice's, then the next paragraph's `on start` or every visible choice's), and the line on screen against `LanguageText.RenderBbcode` of the paragraph's text. The opening must be the first entry whose condition passes. Today: `24 conversation(s), 122 run(s), 1619 press(es), 207 action(s) in order`, ~40s with a cached world. Actions run for real, so `disable:` / `reappear:` naming another world's placements log errors there; those are expected.
- **`dialogue_check`** now also plays every character in the preview from its opening and from every branch to its end, checking each paragraph shows the rendered text, the branch started is the one picked, and every action handed over is listed; that playing wrote nothing; and, on `festering_man`, that 0% and 80% scritch offer opposite answers of the `language` group and a ticked `antica_dead_friend_found` swaps the `mates` answers, without re-listing any action. Ctrl+Tab now goes round from Play to Script.

### Differences from the spec

- **One runner per conversation.** The old controller kept a continuation from the last conversation, which a conversation opened while another was held could inherit. A runner now lives exactly as long as its conversation; opening one while another is up closes the old one first, as before.
- **The preview simulates closing.** The spec says actions never run; a closing action still ends the preview, since the game would show nothing after it and playing on would mislead.
- **Standing lines (`WorldScriptApi.Say`) do not use the controller** and never did. They are unchanged, and the check does not drive them.
- **The preview's player is unnamed** (`Player.FALLBACK_NAME`), so `[player_name]` reads that.
- **Not done:** highlighting the playing line in the graph.

### For the next steps

- **Step 9 (search and shop lines):** `shop:` rows compile to `ConversationData.shopLines`, which the runner never plays. A shop-lines form can preview a moment's line with `LanguageText.RenderBbcode(world.Text(key), speakerLanguage, world)` on a `DialoguePreviewWorld`, which is how the preview renders paragraphs.
- Search results can jump with `Workspace.Select(file, row)`; the preview follows a selection only by playing.
- **Live reload (Stage 2)** can reuse the preview's in-memory compile, and swap a running game's `ConversationData` between conversations, since nothing holds one past its runner.

## Step 7 follow-up: one-box nodes, choices always shown, middle-drag

Three things Andy found in the graph.

- **No title bar.** A `GraphNode` puts ports only on body rows, never on its title bar, so a collapsed node was a light grey title plus a dark grey strip that held nothing but its ports. A node is now one box: its first body row is its head (name, marks and a branch's `+`/`-`), entered by a dot on its left. The title bar's styles are empty in the scene and its engine-made label is hidden (`DialogueGraphNode.HideTitleBar`; the label is GraphNode's own, so there is no path to export). A collapsed branch is left from its head too, so it is one row with a dot each side. An open branch has its head on top and its paragraphs below, left after the last.
- **A group of choices never collapses.** Collapsed to its name it read like a speaker's line: `beem` linking to `feed` looked as if it replayed a line, when `feed` is the player's three questions again. A group (and the start, for the same reason) always shows its lines, each with its own dot. A choice is one line, cut short with `...`, its full text in the tooltip, marked `>` or a green `?` and with the script view's marks; clicking it opens its box with the caret at the end, and it is one line again when the caret leaves. The group's name is small and quiet at the top, and the box is tinted blue so the player's lines read apart from the speaker's. Only branches have `+`/`-`. Dragging from a collapsed node no longer has a case to handle: a branch has one way out, and every choice and opening has its own dot (`expandToLinkHint` is gone).
- **Middle-drag.** GraphEdit's own middle-drag tracks the mouse exactly (checked with real OS input, sent through `user32`), until a wheel event arrives during the drag. Then two things went wrong at once: the wheel moved the view by a step (the graph's wheel handling), and GraphEdit's `ViewPanner` took the wheel's *release* for the end of the drag, so the view stopped following the mouse while the button was still held. A wheel that rolls when it is pressed, or one that spins freely, does that on every drag. The view now does the middle-drag itself, in `_Input` before the graph sees the button: anywhere over the graph, text boxes included (they used to swallow the press), the view moves by exactly the mouse's movement, every wheel or other button event during the drag is dropped, and it ends when the button comes up. A menu or prompt over the graph is a window of its own and gets the button first.

**Not changed:** the data model, the file format, the layout sidecar, and what moving a node writes.

**`dialogue_check`** now checks, for every character with its branches closed and then open, that every node is one box with no title bar and no empty row, that every node but the start is entered at its head, that a closed branch is left from its head, that every link is drawn from the right dot (a choice's or opening's own, closed or not), and that every choice is one line with its full text in its tooltip. On `festering_man` it middle-drags over a choice and over an open branch's text box, turning the wheel halfway, and checks the view moved by exactly what the mouse did at every step, not at all while the mouse is still, and not after the button is let go; GraphEdit's own pan fails this at the wheel. It clicks a choice and checks its box opens with the caret at the end and closes again. The old "drag from a collapsed group opens it" step is gone.

## Step 8 follow-up: a simpler Play tab

Andy: the Play tab is for checking that the scripting works, rarely used, so keep it very simple. Three decisions, and cuts judged by "is it needed to check the scripting?"

- **Each play starts from a new game's state.** Every play (a character chosen, `From`, `|<`, the speaker changed) makes a new `DialoguePreviewWorld`: each variable at its new-game default, no language learned. Nothing carries over. A value set during a play re-renders the paragraph and re-scores the chooser, as before. So an opening gated on a variable or a language is reached with `From`, not by setting the state first: the opening is picked before anything can be set. Likewise a chooser whose every choice is hidden ends the play as it is scored, so a language a branch's answers need is set while its last paragraph is still up (`festering_man`'s `greeting_return` at 0% scritch ends, with every answer listed and its score against its roll).
- **Playing does not move the selection.** A paragraph no longer selects its row, so the inspector and the other tabs stay where the author left them. Clicking a transcript line still selects its row; that is the author's own click.
- **A closing action still ends the preview** (`open_shop`, `recruit_to_party`, `kill_speaker`).

Cut:

- **The stale tint on `|<`.** It turned yellow when the rows changed during a play. `|<` replays from the rows as they stand either way.
- **The score/roll on choices that are shown.** Only a hidden choice says why: `? <condition>` (red), or `<score>/<roll>%` (yellow), with the plain English in its tooltip.
- **Moment wording and "not run" in action tooltips.** An action is `»` or `«` and its written form; its tooltip is the command's plain English. Being in the list already means it did not run, and a variable write shows in the state panel.
- **The opening grunt line and the `!` for `vocalize`.** The grunt is not scripting; a `vocalize` action is listed like any other.
- **Branch and choice tooltips, the variables' "Tested, Written" tooltip,** `PlayFrom` (nothing called it), and the preview world's lazy seeding and settable player name.

Kept: **the speaker picker.** A conversation no `NpcData` speaks has its tongue set by the placement, and its bare `understands` gates (`intro_mayor`'s `understands<100%`) cannot be exercised without picking one.

**`dialogue_check`** plays every character from its opening and every branch with the character's last row selected, and checks the selection is still there after each play. On `festering_man` it sets scritch only once the chooser is up, checks the hidden scritch answer shows its condition at 0% and the `greeting_return` answers their score against their roll (then sets 100% before its chooser), plays again and checks scritch is back to 0% and a ticked `antica_dead_friend_found` back to its default.

## Step 9: search and shop lines

Two additions, kept small on purpose (Andy: rarely used features, no micromanaging).

- **Search** is a tab beside Problems at the bottom of the screen, which is now a pair of tabs, **Problems** and **Search**. Ctrl+Shift+F brings it up with the caret in the query, what it holds selected. It searches as you type, case ignored, in `text`, `name`, `description`, `notes`, `conversation key`, `goto`, `condition`, `on start` and `on complete`: one result per cell that holds the query, listed by world, character and row. Markup is searched as written. The scope is **Every world** (the default) or **This world** (the selected character's). A result is its character and line, the column, and the cell from shortly before the match; the tooltips give the world and the whole cell. Clicking a result, or Enter in the query for the first, selects its row with `Workspace.Select`, and the view in front follows as it does for a problem: the character list switches world, the script view scrolls to the line, the graph selects the node, the Rows tab the row. The results are kept up to date as rows change.
- **Shop lines** is a fifth centre tab, **Shop**: the 22 moments of `ShopMoment.All` in that order, each its name and a text box (the script view's box, with markup colouring, completion and plain punctuation). Typing writes the character's own `shop:<moment>` row through `Workspace.Type`, so it is one undo step per box visit and saves and repaints like any edit. The first key in an empty moment makes the row (among the other shop rows in `ShopMoment.All` order, else at the end of the file); emptying the box removes it. The tooltip on the name says when the line is said.
- **The default lines stay in `merchant`** (Andy's decision for this step). A moment another character leaves without a row shows the `merchant` line greyed in its box (the box's placeholder) and writes nothing; only typing makes that character a row of its own. Nothing ever copies the defaults into another file. The default merchant is whichever character `SimData.merchantDefaults` compiles from (`Workspace.CompiledTo`), so it is not named in code. For `merchant` itself the boxes have no placeholder.
- **Word count:** the existing convention, the count only over a limit (amber over 18, red over 25) with the box washed in the same colour.

### What was built

| File | What it does |
| --- | --- |
| `authoring/DialogueSearch.cs` | `Find(documents, query)`: the cells that hold a query, as `DialogueSearchHit` (row, column, where). `Excerpt` cuts a cell to just before its match |
| `authoring/DialogueShopLines.cs` | `Moment(row)`, `Find(document, moment)` and `Set(document, layout, moment, text)`: make, edit or remove a moment's row |
| `authoring/DialogueWorkspace.cs` | `Search(query, world)`, `TypeShopLine(file, moment, text)`, `CompiledTo(path)` |
| `scripts/authoring/dialogue/DialogueSearchPanel.cs` + `dialogue_search_panel.tscn` | The search tab |
| `scripts/authoring/dialogue/DialogueShopView.cs` + `dialogue_shop_view.tscn` | The shop tab. Exports `SimData` (the same `default_sim_data.tres` the preview uses) to find the default merchant |
| `scripts/authoring/dialogue/DialogueShopField.cs` + `dialogue_shop_field.tscn` | One moment: its name, box and count |
| `DialogueEditor.cs`, `dialogue_editor.tscn` | `shopView`, `bottom` (the new `TabContainer`), `searchPanel`; Ctrl+Shift+F. The problems panel's node is now `Bottom/Problems` |

The three new scenes were written without a uid; the coordinator then had Godot mint uids for them, and they are referenced by uid.

**Tests:** `SearchTests` (what is searched and what is not, blank queries, excerpts, one world or all through the workspace) and `ShopLineTests` (a new row lands in moment order, a run of typing is one undo step and gets its id on commit, an emptied row goes and undo brings it back with its id, an empty moment with no row is no edit, the last row of a file is emptied rather than removed and a name it held is handed on, the default merchant is found by its compiled path).

**`dialogue_check`** now also: opens the search with Ctrl+Shift+F, types `sanctuary` (antica and test_world) and checks the results are exactly the cells that hold it, from at least two worlds; clicks the first result of each world with a different view in front (script, then graph, then rows) and checks the row, the world in the character list and the view's own selection; checks **This world** lists only that world's, an empty query nothing, and that searching wrote nothing. Then on `merchant` it checks the form has 22 moments with no placeholder, types into every moment (each box with a row selects it), checks only `merchant` changed and no row was added, types one line past the ceiling and checks the red count, empties `greet_trade` and checks its row is gone, saves and checks only `merchant.tsv`, `default_world`'s strings and `merchant_conversation.tres` were written, undoes and saves back to the original bytes. On `southfork_merchant` it checks every moment is empty with the `merchant` line as placeholder, that visiting empty boxes writes nothing, that typing makes its own row without touching `merchant`, and that emptying it removes the row again. Ctrl+Tab's round now goes Shop to Script.

### Differences from the spec

- **Search covers `name`, `description` and `goto` too**, beyond text, notes, branch names and commands: the first two are text the player reads, and `goto` names a branch. It does not search `id`, `options`, `language` or `player`.
- **The bottom of the screen is a pair of tabs**, not a panel of its own for search, so the content keeps the room.
- **Emptying a shop line removes its row with its notes**, if it had any (undo brings them back). A shop row that is the file's only row is emptied instead, which is an error ("has no text") the writer sees. A name or description on a removed row moves to the next row, as deleting a line does. Removing does not ask about an id written outside the dialogue, as Delete line does; shop ids are not used anywhere else.
- **No plain-English description per moment.** The tooltip says "Said when the trade screen is at '<moment>'"; what each moment means is in the comments of `ShopMoment.cs`. Moving those into data would be a second list of the moments.

### For step 10 (final report)

- **Search does not move the caret to the match**, only selects the row; the Play tab does not follow a selection (step 8 follow-up), so a result clicked with Play in front selects the row for the other tabs only.
- **Shop lines are still also in the script view** under their own heading, and still not in the graph.
- **Results are capped at 500** (`maxShown`), with the count shown as `500/N`. Today's content has about 250 rows.

## Step 10: final report

See [dialogue-editor-stage1-report.md](dialogue-editor-stage1-report.md).
