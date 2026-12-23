# Dialogue editor: Stage 1 report

Step 10 of [dialogue-editor-spec.md](dialogue-editor-spec.md). Branch `dialogue-editor`, checked at `7aa22f1d`. Each step's detail is in [dialogue-build-log.md](dialogue-build-log.md). Where this report and the log disagree, this report was checked against the code.

**State at `7aa22f1d`:**

- `dotnet build hike.sln`: 0 errors, 124 analyzer warnings (128 before the branch).
- Importer: 24 conversations, 7 npcvars, 37 dialogue warnings, 0 errors.
- `dialogue_tests`: 150 passed.
- `dialogue_check`: ok in 100s.

The branch also has two commits that are not dialogue work: `3fcccbaa` (mend stone) and `314e5e74` (iron fence props).

---

## 1. What was built

| Area | What | Where | Verified by |
|---|---|---|---|
| **Format** | One TSV per character with 13 columns: `id name description options player conversation key goto language condition on start on complete notes text`. Every row is written with every column. The reader accepts rows with trailing cells trimmed. `id` is permanent and is the loc key. New ids are `<character>_` plus 6 base32 characters, unique across all worlds, and the build writes them into the file. `<character>.layout.json` holds node positions, rounded and sorted, under the keys `branch:` / `group:` / `start`. Reading tolerates CRLF, Windows-1252, BOMs and spreadsheet quoting | `resources/data/worlds/<world>/conversations/<character>.tsv`; `authoring/DialogueReader`, `DialogueWriter`, `DialogueTsv`, `DialogueIds`, `DialogueLayout`, `DialogueText` | `DocumentTests`, `IdTests`, `LayoutTests`. Byte-for-byte round trip. LibreOffice and Excel saves were tested in step 3 |
| **Conversion** | 4 sheets became 24 files. Existing keys were kept as ids. The 21 script-raised branches were marked `scripted`. The sheets and the `--convert` code were then deleted | Done once. The old sheets and code are in git at `41dd47c1` / `818dd7d6` | Step 3: compiled output matched step 2, except loc and npcvar order |
| **Shared model** | Reader, builder, resolver, `.tres` writer, compiler, name index (via `WorldScope`) and problem list. Plain C# with no Godot types. Linked into the tools through `tools/dialogue_authoring.props` | `scripts/data/conversation/authoring/` | `CompilerTests`, `ProblemTests`, `TresContentTests` |
| **Compiled outputs** | Unchanged in kind and path, and still committed. Each conversation keeps its uid. Files are written LF. A file whose content is unchanged is not written (`TresContent.AreEqual`). `.gitattributes` marks the outputs `linguist-generated`. A `teach:` lesson is named from its row id (`Teach_<id>_...`) | `DialogueCompiler`, `DialogueTresWriter`, `TresContent`, `.gitattributes` | `CompilerTests` |
| **Command registry** | One descriptor per action and per condition. Each gives its form, typed parameters, preview template, the class it compiles to, needs-speaker, repeat safety (`Safe` / `Unsafe` / `DependsOnFile`), flow (`Continues` / `Closes` / `Holds`) and `HookId`. The importer, placement hooks, `worldmap_check`, the pickers and the previews all read it. Authored action `.tres` files carry an optional `description` | `scripts/data/scripting/CommandRegistry.cs`, `CommandDescriptor.cs`, `ActionCommand.cs` (parser), `CommandDraft.cs` (text ↔ picker), `EntityHookCommands.cs` | `CommandTests`, which pins the hook numbers and checks needs-speaker and flow against each class's `Execute` |
| **Validator** | All the old import errors, plus: undrawable characters, id problems, and name clashes with hand-written keys. Warnings: over 18 / 25 words, unreached branches and groups, empty choosers (it understands complementary conditions), undismissable loops, repeatable gifts (including repeat-by-cancel), variables tested but never written or written but never read (checked against scripts, resources and scenes), markup, and a choice hidden from the player who needs it | `authoring/DialogueValidator`, `DialogueFlow`, `DialogueVariableUses`, `DialogueOutsideNames`, `DialogueLimits`; `scripts/utils/TextMarkup.cs` | `ValidatorTests`, with firing and quiet cases |
| **worldmap_check additions** | A `behavior:` node the placed speaker's species lacks. A mismatch between `scripted` and `[ConversationKey]`. An `IsStandingLine = true` constant whose branch fails `ConversationBranch.CanBeSaid` | `scripts/worldmap/WorldMapCheck.cs`, `WorldScriptNames.cs`, `SpeciesData.RunsBehavior` | `worldmap_check` / every bake |
| **Runner** | Conversation flow taken out of `ConversationController` with the same order. One runner per conversation. It reads through `IConversationWorld` / `ILanguageReader` and hands every action to `IConversationHost.Run`. The controller is the game's host | `scripts/data/conversation/ConversationRunner.cs`, `IConversationWorld.cs`, `scripts/utils/ILanguageReader.cs`, `scripts/gui/ConversationController.cs` | `conversation_check`: 24 conversations, each from its opening and from every branch, with actions held to their order and lines held to `RenderBbcode` |
| **Tool shell** | Main-menu button, hidden in exports. On the left, a world picker, then its characters with error and warning counts and `*` for unsaved; new and delete character. The bottom has Problems and Search tabs. A toolbar has undo and redo, save and back. Unsaved work prompts on quit or back. A bar offers Reload or Keep mine when a file changes on disk. Settings live in `dialogue_editor.tres` | `scripts/authoring/dialogue/DialogueEditor.cs`, `DialogueCharacterList`, `DialogueProblemsPanel`; `scenes/authoring/dialogue/` | `dialogue_check` (types in every box, undoes, saves, compares bytes) |
| **Workspace / undo** | All the tool's state and edits. Views are `IDialogueView` and edit only through `Workspace.Edit` / `Type`. Undo stores whole-file snapshots that keep each row's identity. A visit to a text box is one undo step | `authoring/DialogueWorkspace`, `DialogueFile`, `DialogueHistory`, `DialogueRename`, `DialogueStructure`, `DialogueFields` | `WorkspaceTests` |
| **Inspector** | The selected row's fields. The conversation key is the header, with its picker and Rename. Checkboxes for Grunts, Undismissable and Scripted. Command lists with pickers from the registry and the name index, plain English in tooltips, and a raw-text toggle that opens by itself on a bad cell. Notes. The id is locked; a New id button appears only for a broken id | `DialogueInspector`, `DialogueCommandList` / `Row`, `DialogueParameter`, `DialoguePicker`, `DialogueField` | `dialogue_check` |
| **Script tab** | Branches in file order. Choices indented under the first branch that reaches them. Then unreached groups, openings, shop lines and stray rows. Marks are glyphs with plain English on hover. The word count shows only over a limit, amber or red. Curly quotes become plain as you type. Markup is coloured and `[` completes it. Ctrl+Enter splits, Ctrl+Shift+Enter adds, Ctrl+Shift+Delete deletes | `DialogueScriptView`, `DialogueScriptLine`, `DialogueChips`, `DialogueMarks`, `DialogueTextBox`, `DialogueMarkupHighlighter`, `authoring/DialogueScript` | `ScriptTests`, `dialogue_check` |
| **Graph tab** | `GraphEdit` with a Start node, branch nodes and group nodes. Each node is one box with no title bar. Branches collapse with `+`/`-`. Groups and Start always list their lines, each with its own port. Drag to link. Drag a link's end off to break it. Drop in space to make a node (named, linked, placed). Paragraphs and choices reorder with the grip or Alt+Up/Down. Node moves write only the layout. Arrange lays out again. A new node is nudged clear when dropped on another. The view pans itself on middle-drag. Wheel pans, Ctrl+wheel zooms at 50 / 100 / 200% | `DialogueGraphView`, `DialogueGraphNode`, `authoring/DialogueGraph` | `GraphTests`, `dialogue_check` (135 links, 196 lines, no overlaps, exact middle-drag) |
| **Rows tab** | Every row in a plain list. Delete deletes a row | `DialogueRowList` | `dialogue_check` |
| **Play tab** | Plays the rows as they stand, saved or not, from the opening or any branch. It compiles in memory with the build's own writer to `user://dialogue_preview/` and loads with the cache off. There is a speaker-language picker and a state panel: percent per language and each variable the character uses. A hidden choice shows why (`? condition` or `score/roll%`). Actions are listed and none run, except that variable writes apply to the preview state and a closing action ends the play | `DialoguePreview`, `DialoguePreviewWorld`, `…Line`, `…Choice`, `…Value`; `authoring/DialoguePlayback`, `DialogueSpeakers` | `PlaybackTests` (every compiled piece maps to its row); `dialogue_check` (123 plays, no action run, fresh state each play) |
| **Shop tab** | The 22 `ShopMoment.All` moments, each in a box. Typing creates or edits the character's own `shop:` row, and emptying the box removes it. A moment with no row shows the default merchant's line greyed and writes nothing | `DialogueShopView`, `DialogueShopField`, `authoring/DialogueShopLines` | `ShopLineTests`, `dialogue_check` (`merchant`, `southfork_merchant`) |
| **Search** | Ctrl+Shift+F, live and case-blind, over text, name, description, notes, key, goto, condition, on start and on complete. Scope is Every world or This world. A result selects its row in whichever view is in front | `DialogueSearchPanel`, `authoring/DialogueSearch` | `SearchTests`, `dialogue_check` (`sanctuary` across antica and test_world) |
| **Other tools** | `loc_generator` uses `TextMarkup` and `DialogueNameIndex` and skips compiled dialogue. `validate_script_vars` skips compiled conversations | `tools/` | build |

---

## 2. Deviations from the spec

### Decisions by Andy

| Spec | Built | Why |
|---|---|---|
| `notes` is the last column | `notes` comes before `text`. Every row is written with all 13 columns; the reader accepts trimmed rows. There is no back-compat reader | `text` is almost always filled, so rows rarely end in a tab |
| Convert every compiled conversation | `northerner` and `swamp_villager01`, which had no sheet, were deleted. antica.hike was re-baked | Dead content. Earlier Antica saves no longer load |
| `tools/conversation_import --convert` stays | Removed after step 3, along with the old sheets. Conversion tests went with it | It was a one-time job; git keeps it |
| Script view hooks as plain-English chips under the line; inspector with plain-English previews | Commands appear as written, with marks as glyphs and plain English in tooltips only. No repeated labels or speaker names | Compact UI: the Script view is for the words, the Graph for the flow |
| Branch node shows language and condition chips, and paragraphs with word badges | One box per node, no title bar. Branches collapse with `+`/`-`. Language is in the tooltip. Groups never collapse and list their choices, cut to one line until clicked. Arrange plus hand placement; a dropped node is nudged clear | A collapsed group read like an NPC line (`southfork_merchant` `beem` → `feed`). Andy accepted Arrange plus hand placement instead of automatic link routing |
| GraphEdit's own panning | The view does middle-drag itself | GraphEdit's `ViewPanner` lost the drag whenever a wheel event arrived |
| Preview state panel sets the state | State resets at every play. Playing does not move the selection. A closing action ends the play. No stale tint, no score on shown choices, no grunt line | Andy: the Play tab is only for checking scripting and is rarely used, so it stays very simple. **Consequence:** an opening gated on a variable or a language can't be tested by setting state first. Use `From` on the branch. Andy chose not to address this until there is a reason |
| (not specified) | Default shop lines stay in `merchant` (default_world), found through `SimData.merchantDefaults`. Other characters show them greyed and never copy them | Andy, step 9 |
| (UI wording) | "painter" / "scene editor" | Andy |

### Adapted to the code (step 0 survey and later)

| Spec | Built | Why |
|---|---|---|
| `ActionCommand.cs` becomes the registry | The registry is `CommandRegistry.cs` + `CommandDescriptor.cs`. `ActionCommand.cs` is the parser. `EActionCommand` is gone; `HookId` keeps its numbers (next free is 11). `ConversationAction.NeedsSpeaker` is gone | A table separate from parsing. `.hike` files store the hook numbers |
| Repeat-safe yes/no | Adds a third value, `DependsOnFile` | `add_status:` and authored files depend on what they contain |
| Named actions treated like inline ones | The name index reads each authored file's script class to find its descriptor and `description` | Closing and holding actions are all authored files |
| Silent choice: its `id` is its loc key | It has an id, but the id is never compiled as `textLocKey` | The runtime shows "..." for an empty key |
| Skip the compile of the file with errors | All-or-nothing: an error in any world compiles nothing. Saving still writes the TSV and layout, and the status line names the first blocker | `npc_variables.tres` needs every character |
| Variable never written / never read, across the world | A name also used in `scripts/`, `resources/` or `scenes/` (outside dialogue and registries) counts as used | `intro_fairy_spoken` and `antica_dead_friend_found` are legitimately used outside dialogue |
| Refuse a rename if a constant names the branch | Resolves placement → `NpcSpawnEntry.npc.conversation` → character. A constant whose speaker can't be found blocks renames for its whole world | `[ConversationKey]` holds a placement name |
| `behavior:` checked against the speaker's species | Only for speakers placed on a map (Antica, test_world) | Species is on the placement, not on `NpcData` |
| Entry rows show as a start node | Start also shows openings derived from branch conditions. These can't be relinked by dragging; the tooltip says why | No content uses `entry` rows |
| Preview uses the real text rendering | `LanguageText.RenderBbcode` in a `RichTextLabel` transcript, not `SpeechBubble`. Lines are shown whole, not typed | `SpeechBubble` needs `GameClient`. Step 0 planned `TypingText`, and that was not used either |
| Percent "slider" | A `SpinBox` from 0 to 100 | Simpler. Sampled with `SampleCoverage` |
| Undo "copying `EditorHistory`" | `DialogueHistory`: whole-file snapshots per edit | `EditorHistory` is tied to a live world |
| Scenes in `scenes/authoring/dialogue/` | As specified. Step 0 proposed `scenes/gui/`, but step 5 kept the spec's path | — |

### Additions and simplifications

- **Two more centre tabs: Rows** (every column of every row) **and Play / Shop**. The bottom panel is two tabs, Problems and Search.
- **Deleting rows** (not in the spec). The next row of the branch takes over its name and fields. Deletion is refused while a goto or a script names the branch. An id used outside dialogue asks first. Deleting a character can't be undone, and it is refused while any resource or scene uses the conversation, not only an `NpcData`.
- **The id is locked** in the inspector. Name and description moved from the inspector to a header above the tabs.
- **Splitting** moves `on complete` to the second half. Choices can't be split.
- **Search** also covers `name`, `description` and `goto`. It does not cover `id`, `options`, `language` or `player`. Results are capped at 500.
- **The validator** reports repeatable gifts on lines and openings too, and has a separate repeat-by-cancel warning.
- **File names** must be unique across worlds. Any `teach:` on an `entry` row needs an id. Blank rows mid-file are kept. Unknown columns are kept but not shown.
- **A file changed on disk** shows a bar, not a dialog. A file that can't be read cleanly is listed but not editable.
- **New nodes** go at the end of the file. The graph can't delete nodes; it deletes lines, and a branch goes with its last line. Alt+Up/Down does nothing in the Script view.
- **Emptying a shop line removes its row**, notes included (undo restores it).

### In the spec but not built in Stage 1

| Item | Note |
|---|---|
| Graph highlighting the playing line | `DialogueGraphView.NodeOf` / `LineOf` exist for it |
| Plain English per shop moment | The tooltip only says "Said when the trade screen is at '<moment>'". The meanings are comments in `ShopMoment.cs` |
| Word limits for the build from settings | The build always uses 18 / 25. `dialogue_editor.tres` affects only the tool |
| Moving the caret to a search match | Search only selects the row |
| Play tab following a selection | By design (above) |

Nothing in the spec's Stage 1 tables or step acceptances was found missing beyond these.

---

## 3. Known issues and open questions

Each item was checked against the code at `7aa22f1d`.

| Issue | Status |
|---|---|
| Graph links can cross node titles and boxes | Still true. Links are GraphEdit's own curves, nothing routes them, and the automatic layout ignores crossings. The remedy is hand placement |
| A finished paragraph in the Play transcript is not re-rendered when a percent or a variable changes | Still true. `DialoguePreview.OnStateChanged` re-renders only the current paragraph and re-scores the chooser |
| A refusal hint shown in the error colour | Still true. Dragging a derived opening says `derivedHint` ("Opens by the branch's own condition…") with `isProblem: true`. Every refusal (`Say(why, isProblem: true)`) uses the error colour. Open question: should hints be neutral? |
| `dialogue_check` opens 24 characters slowly | Still true: 14.7s this run, and about 100s in total. The step 5 log says the tool opens in 0.8s, and the cause of the gap was not investigated. The suspects are the copied tree's first name-index build and the outside-names scan |
| `scenes/interactives/crafting_bench.tscn` points at a missing `scripts/gameplay/entities/CraftingBench.cs` | Still true. The scene is tracked and nothing references it. Unrelated to dialogue; delete it or restore the script |
| Shop lines appear in the Script view (own heading) and the Shop tab, not in the graph | By design. Two places edit them |
| Exit messages `ObjectDB instances leaked` / `1 resources still in use` after `dialogue_check` | Intermittent and harmless (CLAUDE.md) |
| `overCeilingColor` equals `errorColor` | Cosmetic. A red word count reads like an error, although it is a warning |
| Open (spec): xlsx or Google Sheets for the Stage 2 export | Unanswered. Andy decided (2026-12-22) that inscriptions stay out of the editor and that no writing aids are wanted for now |

---

## 4. What Stage 2 needs to know

### Seams to build on

- **Live reload.** `ConversationRunner` lives exactly as long as its conversation, and nothing holds a `ConversationData` past its runner. That means a running game's data can be swapped between conversations. The preview's in-memory compile (`DialogueTresWriter` to `user://`, loaded with `CacheMode.Ignore`) is the starting point. The replacement must keep the original resource path, because known names and lessons are keyed by path. Text reloads through the `language` cvar. `IConversationHost` and `IConversationWorld` are the seams for a third host.
- **AND conditions and "once".** The condition cell is already split on `;`, and a second condition is an error. AND gives that `;` a meaning in `DialogueBuilder`, a runtime composite condition, and `DialogueFlow`'s complement reasoning, which must learn conjunctions or the empty-chooser warning will lie. "Once" needs save data and a new `options` keyword on player rows, which options currently refuse. Teach `DialogueFlow` about both.
- **New commands.** Add a descriptor and its class. The tests then ask for a `TresContent.Defaults` row, an entry in `CompilerTests.Everything`, and a pinned `HookId` if it has one. A new parameter type also needs `DialogueNameIndex.Find`, an "unknown" message in `DialogueResolver`, and `EntityHookCommands.FindFile`.
- **Views.** Implement `IDialogueView`, export it on `DialogueEditor`, and change rows only inside `Workspace.Edit` / `Type`. That gives undo, save, problems and repaint. Use `DialogueFields.Home` for branch fields, `DialogueWidgets.Show` to fill boxes, and the editor's `picker`, `namePrompt`, `Say`, `Tell` and `Confirm`.
- **Undo** stores whole-file snapshots. An edit spanning several files (a safe rename across characters) needs either a multi-file edit or one per file.
- **Safe rename across scripts and world data.** `DialogueScriptNames` / `WorldScriptNames.In` find constants, and `DialogueReferences` finds resource and scene users.
  - **Deferred (2026-12-22).** A safe-rename design was drafted, then shelved until the editor has seen real use, so the next design starts from experience. These survey findings remain true:
    - The only references to a branch name outside its character's file are the 21 `[ConversationKey]` constants in `scripts/world_scripts/WorldScriptAntica.cs`, all on intro_fairy. Stage 1's refusal already names the constant to edit by hand.
    - `bridge2` is both a branch (`TalkBridge2`) and a `[PlacementName]` (`Bridge2Spot`) in that file, so a plain text replace would break the placement. A rewrite must be scoped to the tagged declaration.
    - Nothing outside a file names a choice group, so a group rename is already complete.
    - No `.hike`, save or placement stores a branch name. A branch rename needs no rebake and keeps saves, and it needs a game rebuild only when a constant changed.
    - Renaming a character costs far more. It means moving the `.tsv`, `.tres` and layout file with the conversation's uid, which placements and `NpcSpawnEntry` reference. It means rebaking antica and test_world and losing dev saves, and hand-fixing derived names typed elsewhere (for example `intro_fairy_spoken` in `world_script_antica.tres` and `across_bridge.tres`).
- **Workbook export and suggestion import.** `DialogueScript.Of` gives reading order. `DialogueCommand.Describe()` gives plain English. Ids are stable keys for matching suggestions.

### Traps

- **Uids:** never type one. Mint `.cs.uid` sidecars with `validate_uids --fix --root=<scratch>` (method in the build log, step 3), or let Godot assign them. A plain `--fix` on the real tree edits about 178 unrelated files. A new compiled conversation is written without a uid, and Godot assigns one on its next scan.
- **`[Tool]` closure:** the tool is in-game precisely to avoid it. Conversation classes are not `[Tool]`, so never open them from an editor plugin.
- **Never hand-edit a compiled `.tres` or `english/dialogue/*.tsv`.** The next build overwrites it. The Godot editor re-saving one is harmless: the build leaves content-equal files alone.
- **`dialogue_check` must never write real files.** It works on a temp copy, `RepoRoot` points there, and it compares bytes. Keep any new check on the copy.
- **Plain C# only** under `authoring/` and `CommandRegistry` / `ActionCommand`, because the tools compile them without Godot. `validate_script_vars` has nullable on, so linked files need `#nullable disable`.
- **`HookId` numbers are stored in `.hike` files.** Never reuse or change one.
- **Ids:** never change, copy or reuse one. A teaching row's id names its lesson.

### Verification loop

| Step | Cost | When |
|---|---|---|
| `dotnet build hike.sln` (runs the importer) | ~9s | every change |
| `dotnet run --project tools/dialogue_tests` | ~20s | any change under `authoring/` or the registry |
| `resource_check` | ~7s | resource or `[Tool]` changes |
| `--headless -- "dialogue_check 1"` | ~100s, background it | any tool view change. Extend it per view |
| `-- "autostart 1" "exec_delay 4" "exec conversation_check"` | ~55s wall (~40s of plays) | `ConversationRunner`, `ConversationController`, or a holding or closing action |
| `worldmap_check` / bake | per world | `[ConversationKey]`, `scripted`, `behavior:`, placement names |

---

## Corrections to the build log

- **Step 0 says** the preview would use `TypingText`, and that scenes would go in `scenes/gui/`. Neither happened: the preview is a `RichTextLabel` transcript, and the scenes are in `scenes/authoring/dialogue/`.
- **Superseded but not marked:**
  - Step 7 says nodes are collapsed with title bars. Its follow-up changed that.
  - Step 8 says state carries over between plays and that playing selects rows. Its follow-up changed both.
- **Misplaced:** the "inspector is decluttered" paragraph sits under Step 1 but was written in step 6 (`6d7b68db`). Its content is accurate.
- **Timing differences:**
  - Step 5 gives `dialogue_check` as ~80s; it now takes ~100s, as CLAUDE.md already says.
  - Step 8 gives `conversation_check` as ~40s; that is the plays alone, and it is ~55s wall.
