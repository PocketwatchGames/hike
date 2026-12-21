# Primordial dialogue editor: build spec

Dec 20, 2026 · @Andy Schatz

## How to use this spec

This whole doc is one build prompt. Export it as Markdown and paste it into Claude Code, started at the root of the Primordial Godot project. The runtime write-up it relies on is already in the repo at `docs/dialogue-authoring-spec.md`. The boxed note below and every section after this one are written to the builder.

Assumptions made for Andy, open to change before the build:

- **An in-game tool.** It opens from the main menu beside the painter and scene editor, in development builds only. Preview needs the running game, and an in-game tool avoids the `[Tool]` attribute problem an editor plugin would hit.
- **A node graph is the editing surface.** Text entry is fast and happens right in the nodes.
- **TSV files are the source of truth.** They live in source control, diff cleanly, and third parties can edit them in a spreadsheet or a text editor.

> **To the builder:** read the whole spec before writing code. Build Stage 1 only. Start with step 0 under Build order: survey the existing project and report back. Where the spec and the existing code disagree, keep the working code, adapt the spec, and list the difference in your final report.

**Status:** Stage 1 is ready for review. Requirements are checked against the runtime write-up at commit 26e44694. Stage 2 gets its own prompt once Stage 1 ships.

## Requirements captured so far

- **Scope: authoring tools, plus the runtime changes that serve them.** The runtime changes wherever that makes the tool better, and each change counts against the build’s scope. Gameplay presentation stays as it is, including how unavailable player options are shown. New commands are welcome whenever content needs them.

* **Modder-friendly.** Every dialogue file can be read and edited outside the game and the editor.
* **Ready for localization.** Each line of text has a stable ID, so its text can be exported for translators on its own.
* **Line length.** Lines aim for 18 words or fewer, and 25 is the ceiling. Longer thoughts get split across several lines. The editor warns in one colour over 18 and in a different colour over 25. Neither warning ever blocks a save or a build.
* **Dialect tools (add-on).** A glossary of key dialect words and phrases the writer can pull from while writing.
* **Claude punch-up hook (add-on).** Claude reviews lines, flags flat ones that lack character, and suggests rewrites. It draws on George Frederick Ruxton’s [Life in the Far West](https://gutenberg.org/ebooks/55093) (1848, public domain in the US).

- **Clean diffs.** The source TSV changes only where someone made an edit.
  - Row order is the writer’s. Rows move only when the writer moves them, and a new row goes where it was inserted.
  - Only authored columns are stored. Nothing is computed from other rows, so adding a choice changes no other row.
  - Output is deterministic: a fixed column order, LF line endings, consistent escaping of tabs and newlines, and no trailing whitespace.
  - IDs are stable and never reused.
  - Node positions live in the separate layout file, so moving nodes in the graph never touches the TSV.
- **A readable script view.** In Stage 2, the tool exports a workbook laid out like a screenplay, one tab per character, for editors and translators:
  - Rows in reading order, with branches grouped under the choice that leads to them.
  - A depth column, and section rows for branches (“Branch: player offers the red berry”).
  - A plain-English flow column (“Player choice 2 of 3”, “Jumps to: Iluna asks about the shipwreck”).
  - Conditions and effects in plain words, plus notes on tone and who is speaking to whom.

* **Two in-engine views of the same data, both editable.**
  - **Flow view (node graph):** for structuring the back-and-forth, the key information a character gives, and the questions the player can ask. It handles creating, linking and reordering nodes.
  - **Script view (screenplay):** for polishing the writing. It’s a scrolling column of lines in reading order, with speaker names, branch indents and a word-count badge on each line. Each line is its own Godot text field, so the editor never needs a full text editor. Structure stays read-only here except for two actions: split a line at the cursor, and add a line after the current one.
  - Both views edit the same rows, and a change in one shows up in the other right away.
* **Suggestions from outside contributors.** Editors and translators put their changes in a suggestion column of the exported workbook (Stage 2). The tool imports those by line ID and shows each one next to the current text to accept or reject. The source TSV changes only when a suggestion is accepted.

- **A notes column on every row.** It holds the writer’s notes, intent and tone. Rough drafts go straight into the text column. The importer ignores columns it doesn’t know, so notes never reach the game.
- **Script hooks use the existing command grammar.** The tool edits the slots the runtime already has, with no new syntax:
  - **Paragraph start and complete actions:** run when a line begins and when the player advances past it.
  - **Response “when offered” and “when picked” actions.**
  - **Availability:** the condition on a response (`npcvar:`, `var:`, `understands`, or a named condition), combined with the comprehension gate.
  - **Branching on variables:** conditions on entries pick the opening branch. Inside a conversation, branching runs through conditional responses.
- **New command types stay cheap to add.** `ActionCommand.cs` becomes a self-describing registry: each command declares its name, typed parameters (item, quest, status, language, placement, variable, number), whether it needs a speaker, whether it is repeat-safe, and a plain-English template (“Speaker drops {count} {item}”). The game, the importer and the editor all read the same registry. The editor builds its pickers from it and from the name index (`WorldScope`). Adding a command means one registry entry plus its `ConversationAction` subclass, with no editor code. Authored action and condition `.tres` files show up by name automatically.
- **Hooks are stored as readable text.** Cells hold the commands as they are written today, such as `npcvar:return=true;open_shop`. The graph shows each hook as a chip edited through structured fields, with a raw-text fallback. The script view and the exported workbook show the plain-English version.

* **One source TSV per character (proposed).** All of a character’s conversations live in one file, which serves as that character’s page. Every file sits in one folder, so a plain-text search across that folder covers all the dialogue.
* **Search everything from the editor.** A Ctrl+Shift+F panel searches text, notes and hook expressions across all characters. Each result jumps to its node in either view.
* **A workbook export for outside people (Stage 2).** The script view export is a single .xlsx with one tab per character. That gives editors and translators a page per character and a Ctrl+F across the whole workbook. The suggestion import reads the same workbook.

## Fit with the existing runtime (commit 26e44694)

Most of the spec matches the runtime as it stands. The table lists each point the write-up confirms or changes.

| Area | Runtime fact | What the spec does |
| --- | --- | --- |
| Source format | Per-world spreadsheet TSV, compiled on every build into one `ConversationData` `.tres` per character, an English loc TSV and `npc_variables.tres` | Source becomes one TSV per character at `worlds/<world>/conversations/<character>.tsv`, compiled to the same outputs. The sheets are converted once and retired. The compiled outputs stay committed, and each keeps its uid |
| Rows | Rows are paragraphs (NPC) and responses (player), grouped into branches and response groups by name | Same row model, plus permanent ID and notes columns |
| Graph | Bipartite: branch → response group → branch. One exit per branch, one speaker per conversation | Graph nodes are branches (paragraphs inside) and groups (responses inside). Multi-NPC scenes are out of scope |
| Line IDs | Loc keys come from names and positions, and they also seed the comprehension roll | Every paragraph and response gets a permanent ID that becomes its loc key. Conversion keeps each existing key as that row’s ID, so rolls stay put. Language lessons, named today from the branch name and line position, are named from the row ID instead |
| Conditions | One per slot, no AND/OR/NOT | Stage 2: conditions gain AND, with several conditions in one cell separated by `;`, all of which must pass. Choices gain a built-in “once” option, which needs save data |
| Line rules | Bubble wraps at 560 px; the UI font is ASCII only | Warn over 18 words, and warn in a different colour over 25. Neither blocks the build. Curly quotes, long dashes and ellipses are converted to ASCII as they’re typed |
| Speakers | Name and description loc keys live on `ConversationData`; language comes from `NpcData` or `MobData` | Speaker data comes from the existing files. No separate speakers file |
| Extra content | 22 shop-line moments per character; branches raised by world scripts as standing lines | A shop-lines form per character, and a “raised by script” mark that silences false orphan warnings. `worldmap_check` holds branches said as standing lines to the standing-line rules |
| Validation | Four separate checkers, run at build or bake time | One shared validator runs live in the tool and in the build: all the existing import errors, plus empty choosers, undismissable loops with no exit, repeatable choices with non-repeatable actions, variables tested but never written, line length and unsupported characters |
| Renames | Names appear in gotos, loc keys, `[ConversationKey]` C# constants, world data and tests | Stage 1: renaming a branch or group updates its gotos and layout entry, and refuses if a script constant names the branch. Stage 2: safe rename across scripts, world data and tests |
| UI and undo | Layouts in `.tscn` with `[Export]` wiring; existing undo histories are document-specific | Same patterns: scenes for layout, and a new edit history copying `EditorHistory` |

**Runtime refactors (Stage 1):** the flow logic moves out of `ConversationController` into a UI-free runner, which powers the preview now and live reload in Stage 2. `ConversationController` becomes the view that drives it, and the game plays exactly as before. `ActionCommand.cs` becomes the self-describing command registry shared by the game, the build and the editor.

## Context for the builder

The game is Hike (Primordial), an isometric exploration game in Godot 4.6, C# / .NET 8. It’s pre-release, so file formats can change freely with no backward-compatible readers.

The ground truth for the current system is the runtime write-up at commit `26e44694` (“NPC dialogue: runtime spec and authoring-tool notes”). It lives at `docs/dialogue-authoring-spec.md`. Read it alongside this spec, and when they disagree about how the game works today, the code wins. Parts 9–12 of the write-up are early design notes, and this spec replaces them. The key facts:

- Dialogue is authored in per-world spreadsheet TSVs (`resources/data/worlds/<world>/conversations/conversations.tsv`). `tools/conversation_import` compiles them on every `dotnet build` into one `ConversationData` `.tres` per character, `english/dialogue/<world>.tsv` and `npc_variables.tres`. All of those are committed.
- The graph is bipartite: branch → response group → branch. A branch holds paragraphs and has at most one exit group. There’s one speaker per conversation.
- Conditions and actions use the grammar in `scripts/data/scripting/ActionCommand.cs`, which the game and the importer both compile.
- Loc keys seed the comprehension roll, so an existing key must never change. Language lessons are not named from loc keys: a lesson’s saved identity comes from its branch name and line position, so a rename or an inserted line changes it today.
- Content today is about 218 text rows and 60 player choices across 24 characters in four worlds.

## Stages

The work ships in two stages, each built from its own prompt. Stage 1 replaces today’s workflow at full capability. Stage 2 adds the new tools on top of it.

|  | Stage 1: replacement | Stage 2: new tools |
| --- | --- | --- |
| Goal | Everything the spreadsheet does today, done in the tool and playable there without launching the world, with the TSV still hand-editable | Faster iteration and better writing |
| Data | Per-character TSV with permanent IDs and notes; one-time conversion of the four sheets; layout sidecar | Workbook export with a tab per character; suggestion import |
| Runtime | Shared model and validation in `scripts/`; self-describing command registry; runner extracted from `ConversationController` | AND conditions; built-in “once” on choices |
| Editor | In-game tool: character list, flow graph, script view, inspector with pickers, shop-lines form, preview with simulated state, live problems, line-length warnings, ASCII normalization, global search, undo, save | Live reload into the running game; safe rename across scripts, world data and tests |
| Writing aids | — | Dialect glossary built from Ruxton; Claude punch-up hook |
| Done when | Converted content plays identically, every sheet feature is editable in the tool, and a hand edit to a TSV round-trips cleanly | Every Stage 1 file still works unchanged; AND and “once” only add to the format |

**This prompt builds Stage 1 only.** Sections marked *Stage 2* describe what Stage 1 must leave room for, without building it.

## File format

Each character has one source TSV at `resources/data/worlds/<world>/conversations/<character>.tsv`. It keeps today’s sheet columns and meanings, so anyone who knows the spreadsheet can hand-edit it. It adds two columns, `id` and `notes`, and drops `character`, since the file name gives the character.

**Columns** (header row required, found by name, unknown columns ignored by the compiler and kept on save):

`id  name  description  options  player  conversation key  goto  language  condition  on start  on complete  text  notes`

- `id` is the row’s permanent ID and its loc key. Converted rows keep their existing key exactly. A new row gets `<character>_<6 random lowercase base32 chars>`, checked for uniqueness across all worlds. IDs never change and are never reused. Every paragraph, response and shop line needs one, silent choices included. `entry` rows and rows that only set branch fields may leave it blank, unless they teach a language. The character’s name and description keep their own keys, `<character>_name` and `<character>_description`.
- Every other column keeps its current meaning, as described in part 7 of the runtime write-up: player rows, `entry` rows, `shop:<moment>` rows, branch-level fields on any one row of the branch, and `name` and `description` on the first row.
- `notes` is free text for writers and is never compiled.
- `condition` holds one condition in Stage 1. The parser already splits the cell on `;` and rejects a second condition with a clear error. Stage 2 gives that same `;` the meaning AND.

**Writing rules**, so diffs stay minimal:

- Rows move only when the writer moves them, because order decides which paragraph comes next, how choices are listed and which opening wins. An inserted or split row goes exactly where it was made. When no position is given, a new paragraph goes after its branch’s last row, a new response after its group’s last row, and a new branch or group at the end of the file.
- Output is UTF-8 with LF line endings, a fixed column order, no trailing whitespace, and one line per row. A line break inside text is written `\n`, and tabs aren’t allowed in values.
- Reading tolerates CRLF, Windows-1252 and stray BOMs, the hazards the current importer already handles.
- Curly quotes, long dashes and ellipses become plain ASCII both on input in the tool and on import.
- A row with a blank `id` that needs one, for example after a hand edit, gets one assigned by the build. The build rewrites only those cells and reports which IDs it assigned.

**Layout sidecar:** `<character>.layout.json` next to the TSV holds the graph position of each branch and group, rounded to whole pixels, with keys sorted. Keys are `branch:<name>` and `group:<name>`, since a branch and a group may share a name. Moving a node touches only this file. A missing entry gets an automatic position.

**Conversion:** a one-time command splits each world’s `conversations.tsv` into per-character files. It fills `id` with today’s generated keys, leaves `notes` empty, and deletes the old sheet. Converted content must compile to the same `ConversationData` and English loc text as before, apart from the names of language lessons.

## Shared code and runtime changes

**Dialogue model (Stage 1).** The importer’s model, reader, writer, name index and validation move to plain C# under `scripts/data/conversation/authoring/`, with no Godot types, following the `ActionCommand.cs` pattern. They’re linked into `tools/conversation_import` and compiled into the game, and validation returns a list of problems rather than printing them. The build, the in-game tool and any future command-line check all run this one implementation.

**Command registry (Stage 1).** `ActionCommand.cs` becomes a registry of command descriptors. Each descriptor gives:

- the name and the inline form (`spawn_loot:<item> [count]`)
- typed parameters: item, quest, status, language, recipe, region, bestiary, placement, behavior node, variable, number, percent
- whether it needs a speaker
- whether it’s repeat-safe
- whether it closes or holds the conversation
- whether a painter placement hook can run it
- a plain-English template (“Speaker drops {count} {item}”)

The parser, the importer’s checks and the editor’s pickers all come from the registry. So do the painter’s placement hooks, which parse the same commands through `ActionCommand.cs` today and must keep working unchanged. Condition forms (`npcvar:`, `var:`, `understands`, named `.tres`) get the same descriptor treatment. Adding a command means one descriptor plus its `ConversationAction` subclass. Authored action and condition `.tres` files are found by name through `WorldScope`, with their description shown in pickers. Placement and behavior-node names are typed as text, because they depend on the map and the speaker’s species.

**Compiled outputs (Stage 1).** The files are unchanged: one `ConversationData` `.tres` per character, keeping its uid, plus `english/dialogue/<world>.tsv` and `npc_variables.tres`, all still committed. Before writing a `.tres`, the importer compares the new content with what’s on disk. If they’re equal it leaves the file untouched, whatever its layout, so the importer never rewrites a file the Godot editor has re-saved. A `.gitattributes` entry marks the compiled outputs as generated, so they collapse in diffs.

**Lesson names (Stage 1).** A `teach:language` lesson’s resource ID is built from its row’s `id`, not from the branch name and line position. The lesson then survives renames and inserted lines.

**Conversation runner (Stage 1).** The conversation flow moves from `ConversationController` into a UI-free `ConversationRunner`, which the controller drives as a view. The runner reads variables, languages and the speaker through an interface, so the preview can drive it with simulated state. It hands actions to its host, and only the game executes them.

*Stage 2, for room only:*

- Conditions gain AND.
- Choices gain a built-in “once” option backed by save data.

Nothing in Stage 1 should block any of these.

## The editor (Stage 1)

The editor is an in-game screen opened from the main menu beside the painter and the scene editor. It’s hidden in exported builds with `OS.HasFeature("template")`. Layout lives in `.tscn` scenes wired through `[Export]` fields, and tuning values are exported properties. Copy patterns from `scripts/authoring/`, `scripts/worldmap/` and `scripts/editor/`.

**Layout:**

- **Left:** a world picker, then that world’s characters, each with an error and warning count. New and delete character actions live here. A new character reminds the writer to point an `NpcData` at its conversation. Delete asks for confirmation, refuses while an `NpcData` still uses the conversation, and removes the TSV, the layout sidecar and the compiled `.tres` together.
- **Centre:** the flow graph and the script view, toggled with a tab or a hotkey, both showing the selected character.
- **Right:** an inspector for the selected branch, paragraph, group or response.
- **Bottom:** a live problems list. Clicking a problem selects the row in whichever view is open.

**Flow graph** (`GraphEdit` / `GraphNode`, which work at run time):

- Two node types. A **branch** node shows its name, language and condition chips, then its paragraphs as editable text fields, each with a word-count badge. A **group** node shows its responses as editable text fields, each with its own output port.
- Edges are a branch’s exit and each response’s destination. Dragging a port to a node sets the link, and dragging to empty space offers to create a new branch or group there.
- Entry rows show as a start node wired to the branches they open.
- Positions save to the layout sidecar.

**Script view:**

- A screenplay-style scrolling column. Branches appear in file order, with the speaker’s paragraphs as text fields. A group’s choices are indented under the first branch that leads to it, each with a link that jumps to its destination. Groups nothing reaches come last.
- Each line has a word-count badge.
- Structure is fixed here except for two actions: **split** a paragraph at the cursor into two rows, and **add** a paragraph or response after the current one.
- Hooks show as plain-English chips under their line.

**Inspector:** every column for the selected row, including the branch-level and character-level fields. Conditions and actions are edited as a list of commands with pickers built from the registry and the name index. Each item has a plain-English preview, and a raw-text field is always available. Notes get their own field.

**Renaming:** changing a branch or group name updates every goto and layout entry in that character’s file. If a `[ConversationKey]` constant names the branch, the tool refuses and shows which one. Safe rename across scripts and world data is Stage 2.

**Shop lines:** a form of the 22 moments per character, each a text field with a word-count badge.

**Preview:** plays the selected conversation from its opening or from any branch, using the real text rendering. A state panel sets variables and the percent learned of each language. It shows why each choice is hidden: a failed condition, or its comprehension score against its roll. Actions are listed as they would fire and never run, except that variable writes apply to the preview’s own state.

**Text editing:**

- Badges and fields turn amber over 18 words and red over 25. Both are warnings and never block a save or a build. Both numbers and both colours are exported settings.
- Curly quotes, long dashes and ellipses convert to ASCII as they’re typed.
- Markup (`[lang:]`, `[narrate]`, `[input:]`, `[player_name]`) gets syntax colouring and completion.

**Search:** Ctrl+Shift+F searches text, notes, branch names and commands across every character in the world, or all worlds. Each result jumps to its row.

**Undo:** a new edit history following the `EditorHistory` pattern. Text applies on every keystroke but counts as one undo step until the field loses focus.

**Save:** an explicit save writes the TSV and the layout sidecar, then compiles through the shared importer: the character’s `.tres`, the world’s loc text and the shared `npc_variables.tres`. If the content has errors, the TSV and layout are still saved, the compile is skipped, and the tool says the build will fail until they’re fixed. Unsaved changes are marked on the character list and prompt on exit. When a file changes on disk, for instance from a hand edit, the tool offers to reload it.

*Stage 2, for room only:* live reload into the running game, safe rename across C# constants and world data, the workbook export and suggestion import, the Ruxton glossary, and the Claude punch-up panel.

## Validation (Stage 1)

One validator in the shared model runs live in the tool after every edit and in the build on every import. Errors block the build and warnings don’t. Every problem carries its row’s ID, or its line number when the row has none, so it can be jumped to.

**Errors:**

- Every import error the current importer raises, carried over unchanged (part 8 of the runtime write-up).
- A duplicate or malformed `id`, or an `id` that clashes with any other world’s.
- Characters the UI font can’t draw.
- A command or condition the registry doesn’t know, one with the wrong parameter types, or a resource name that doesn’t resolve through `WorldScope`. Placement and behavior-node names are the exception: `worldmap_check` checks those.

**Warnings:**

- A paragraph over the target word limit (18), and a second, differently coloured warning for one over the ceiling (25).
- A group or branch nothing reaches, unless the branch is marked “raised by script”. The mark is a new `options` keyword, `scripted`, written by hand. It only silences this warning. Conversion applies it to the branches named by `[ConversationKey]` constants, so today’s 21 intended warnings disappear.
- A chooser that can show no responses in some combination of its conditions.
- An undismissable loop with no way out.
- A repeatable choice carrying a non-repeat-safe action (`spawn_loot`, `+=`).
- A variable that’s tested but never written, or written but never read, across all characters in the world.
- Markup errors, and a response whose language is unset in a way that hides it from a player who needs it (an opener asking about the common tongue).

The separate checks in `tools/loc_generator` and `tools/validate_script_vars` keep running. Where they overlap with the shared validator, they call it instead of duplicating it.

`worldmap_check` keeps the checks that need the map or the scripts. It already covers the placement names in `reappear:`, `disable:` and `enable:`. It gains three more:

- A `behavior:` name that doesn’t exist for the speaker’s species.
- A mismatch between `scripted` marks and `[ConversationKey]` constants, in either direction. A constant naming a branch that dialogue also reaches needs no mark.
- A branch said as a standing line that has an exit group, or line actions other than `vocalize` in `on start`. The `[ConversationKey]` attribute gains a flag for constants used with `Say`. Script-opened conversations such as `bridge2` have choices and actions, and are exempt.

## Where things live

| Path | Contents |
| --- | --- |
| `resources/data/worlds/<world>/conversations/<character>.tsv` | Source dialogue, one file per character |
| `resources/data/worlds/<world>/conversations/<character>.layout.json` | Graph positions |
| `scripts/data/conversation/authoring/` | Shared model: document, reader, writer, name index, validator, compiler. Plain C#, no Godot types |
| `scripts/data/scripting/ActionCommand.cs` and descriptors | Command registry |
| `scripts/authoring/dialogue/` | The in-game tool: views, inspector, history, problems list |
| `scenes/authoring/dialogue/*.tscn` | Tool layouts (follow the existing authoring scene location if it differs) |
| `tools/conversation_import/` | Thin console wrapper over the shared model, plus the one-time `--convert` command |
| Compiled outputs | Unchanged paths, still committed |

## Build order and acceptance (Stage 1)

Work in this order. Commit after each step, and keep the build green and the game playable at every commit.

0. **Survey.** Read the runtime write-up and the source map in its part 13. Report anything in the code that contradicts this spec before writing code, and resolve it in favour of the code.
1. **Shared model.** Move the importer’s model, validation and name index into `scripts/data/conversation/authoring/`. The build still reads the old sheets. Acceptance: every compiled output loads to the same data as before.
2. **Command registry.** Convert `ActionCommand.cs` and the condition forms to descriptors. Acceptance: compiled outputs still load to the same data, and every action and condition used in content parses through the registry.
3. **New format and conversion.** Add the per-character reader and writer, the layout sidecar and `--convert`. Run the conversion on all four worlds and delete the old sheets. Acceptance: compiled `ConversationData` and English loc text match step 2’s output, apart from file splits and lesson names. Every existing loc key is preserved as an `id`. Reading then writing each converted file reproduces it byte for byte. A hand edit in a spreadsheet saved as TSV imports cleanly.
4. **Validator.** Add the new checks, including the three in `worldmap_check`. Acceptance: test cases for each new error and warning in the shared validator, and `worldmap_check` passes on the converted content. Antica’s 21 intended orphan warnings are gone, and the librarian’s `npcvar:learn` is reported as tested but never written. The seven existing lines over 25 words warn without failing the build.
5. **Tool shell.** The main-menu entry, the character list, the inspector with registry pickers, the problems list, renaming, undo and save. Acceptance: every column of every row in the existing content can be viewed and edited, and saving an unchanged file writes no diff. An unknown column survives a save. Renaming a branch updates its gotos, and renaming one a script names is refused.
6. **Script view.** Acceptance: split and add work in the middle of a branch, word badges change colour over 18 and again over 25, and typed curly quotes become ASCII.
7. **Flow graph.** Acceptance: every existing conversation renders with correct links, links can be made and broken by dragging, paragraphs and choices can be reordered, and moving a node changes only the layout sidecar. An edit in either view shows in the other at once.
8. **Runner and preview.** Extract `ConversationRunner`, then build the preview on it. Acceptance: conversations in the game play exactly as before, including standing lines and script-opened branches. Every existing conversation can be played in the preview from its opening and from any branch. Changing a variable or a language percent changes which choices appear, and no action has a real effect.
9. **Search and shop lines.** Acceptance: a search for a word used in two worlds finds both and jumps to each, and all 22 shop moments are editable for the `merchant` character.
10. **Final report.** List what was built, every deviation from this spec and why, and anything Stage 2 needs to know.

**Tests:** the shared model has no Godot dependency, so cover it with a plain .NET test project: reader and writer round trips, ID assignment, conversion against a copy of today’s sheets, each validator rule, and registry parsing. Test the tool by running it against the converted content.

## Open questions

- [ ] Stage 2: is the export an .xlsx workbook, or should it target Google Sheets directly?
- [ ] Signs, stones and books (`InscriptionData`) stay out of both stages for now. Confirm before Stage 2.
