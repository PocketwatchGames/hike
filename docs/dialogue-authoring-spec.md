# NPC dialogue: runtime spec and authoring-tool notes

Describes the code at commit `26e44694` (2026-12-21). Written for someone designing
the dialogue authoring tool without the repository open.

- **Parts 1–8 are fact**: what the game does today, read from the source.
- **Parts 9–12 are input to the design**: gaps, constraints, a proposed shape and
  the decisions still open. Nothing in them is built or agreed.

---

## 1. Context

Hike is an isometric exploration game in Godot 4.6, C# / .NET 8. It is pre-release:
no shipped saves, no external users of any file format. Formats may be changed
freely, with no backward-compatible readers. Content authoring is the long-term
bottleneck, so a harder implementation that makes authoring faster is worth it.

Dialogue is authored today in a spreadsheet:

```
conversations.tsv (one sheet per world, edited in a spreadsheet)
        |
        |  tools/conversation_import  (console program, runs on every dotnet build)
        v
<character>_conversation.tres      one ConversationData per character
english/dialogue/<world>.tsv       the text, keyed by generated localization keys
npc_variables.tres                 every npcvar the sheets mention
        |
        v
NpcData.conversation -> MobSimState.Conversation -> ConversationController (in game)
```

The spreadsheet is the source. All three outputs are generated and committed.

**Current volume** (small, and shaped more like short scripts than big graphs):

| World | Characters | Text rows | Player choices | Words |
|---|---|---|---|---|
| antica (the main world in progress) | 5 | 109 | 31 | ~1,290 |
| test_world | 15 | 62 | 20 | ~710 |
| default_world | 3 | 37 | 5 | ~240 |
| swamp_world | 1 | 10 | 4 | ~100 |

The largest character, `intro_fairy`, has 21 branches, but only 3 response groups:
most of her branches are standalone lines raised by a world script. The most
branching one, `festering_man`, has 12 branches, 4 groups and 11 choices.

---

## 2. Data model

All types are Godot `Resource` classes in `scripts/data/conversation/`. Nodes refer
to each other **by name** within one `ConversationData`.

```
ConversationData                      one per character
  entryBranches    ConversationEntry[]          walked in order to pick the opening
  branches         ConversationBranch[]
  responseGroups   ConversationResponseGroup[]
  nameLocKey       StringName                   "Father Beems"
  descriptionLocKey StringName                  "Glowing Figure", shown until the name is known
  shopLines        Dictionary<moment, locKey>   what they say on the trade screen

ConversationEntry
  condition        ConversationCondition?       null = always
  branch           StringName
  actions          ConversationAction[]

ConversationBranch                    one NPC turn
  name             StringName
  language         LanguageData?                null = keep the NPC's running language
  lines            ConversationLine[]           paragraphs
  exitGroup        StringName                   empty = conversation ends
  isPrimaryGroupEntry bool                      derived by the importer
  dismissable      bool = true                  false = cancel does nothing

ConversationLine                      one paragraph
  locKey           StringName
  startActions     ConversationAction[]
  completeActions  ConversationAction[]

ConversationResponseGroup             one chooser
  name             StringName
  responses        ConversationResponse[]

ConversationResponse                  one player choice
  textLocKey       StringName                   empty = silent choice, drawn as "..."
  language         LanguageData?                null = the player's running language
  condition        ConversationCondition?       null = always
  destination      StringName                   branch name; empty = conversation ends
  startActions     ConversationAction[]
  completeActions  ConversationAction[]
```

The graph is **bipartite**: branch → group → branch. A branch has at most one exit.
Two branches cannot be chained directly; something the player picks sits between them.
Many branches may exit to the same group, which is how "topics" hubs loop.

There is **one speaker per conversation**, plus the player.

### Where a conversation attaches

- `NpcData` (`worlds/<world>/npcs/<name>.tres`) is one named individual: appearance,
  `conversation`, `language`, stock, gifts, `recruitTemplate` and so on. A world
  placement points at an `NpcData`.
- At spawn, the conversation and language are copied onto `MobSimState`. The speaker's
  default language is `MobSimState.Language`, else the species' `MobData.language`.
- A baked world (`.hike`) stores the conversation **by path**. Editing a conversation's
  contents needs no re-bake. Pointing an NPC at a *different* conversation does.
- `SimData.merchantDefaults` is the conversation supplying fallback shop lines (the
  `merchant` character in default_world, which has only shop rows).

---

## 3. Runtime behavior

`scripts/gui/ConversationController.cs` runs a conversation. States: `Hidden`,
`Typing`, `Choosing`.

### 3.1 Opening

1. Something calls `Mob.SpeakDialogue(onClose, openAt)`: the Talk verb, or a world script.
2. If `openAt` is set, that branch opens directly. **Entries, their conditions and their
   actions are all skipped.** Otherwise entries are walked in order and the first whose
   condition passes wins. If none passes, nothing opens and `onClose` runs at once.
3. A speech bubble opens over the speaker and gameplay input is suppressed.
4. The entry's actions fire.
5. The speaker grunts once (`VoiceData.talk`).
6. The branch starts.

The simulation **keeps running** during a conversation; the game is not paused. Taking
damage does not close it. It closes itself if the speaker dies or its chunk unloads.

### 3.2 A branch

For each paragraph:

1. The text is rendered (language scrambling, tokens), then begins typing at
   `dialogue_typing_speed` (40 characters/second).
2. `startActions` fire. Because the text is rendered first, a start action cannot affect
   its own paragraph, only later ones.
3. First accept press: reveal the whole line. Second: fire `completeActions`, then move on.

After the last paragraph the exit group's chooser is built, or the conversation closes
if there is no exit group. Each paragraph renders as it begins, not up front, so later
paragraphs reflect earlier actions (a new name, a language just learned). A branch with
no paragraphs goes straight to its chooser.

### 3.3 The chooser

1. Each response is tested: authored condition first, then the comprehension gate (part 5).
2. **If no response is visible, the conversation closes silently.** This is an easy
   authoring mistake to make and nothing warns about it.
3. `startActions` fire for every response actually offered, every time it is offered.
4. The last NPC bubble stays up while the player chooses.
5. Picking a response sets the player's running language if the response has one, fires
   `completeActions`, then goes to `destination` or closes.

Response labels are never scrambled: they show what the player *means* to say.

### 3.4 Rules that matter for a tool

- **Actions run in array order, and all of them run**, even after one closes the panel.
  `open_shop;npcvar:greeting=true` still writes the variable.
- **An action that closes the conversation suppresses what follows**: the next paragraph,
  the chooser or the destination.
- **An action can hold the conversation** (`Hold()` / `Release()`): input is ignored and
  the next step waits. `name_player` and `change_appearance` do this.
- `undismissable` covers both the branch's paragraphs and its chooser.
- There is no visited tracking. Nothing records which branches were seen or which
  choices were picked; a one-time choice is built by hand with a variable.
- `isPrimaryGroupEntry` marks the branch whose text a group's comprehension is scored
  against, so the visible set does not change when the player loops back through another
  branch. It is the first branch in the sheet that reaches the group.

### 3.5 Standing lines (a second consumer of the same data)

`WorldScriptApi.Say(mob, key)` types a branch over a mob with nothing to press.
Paragraphs advance by themselves and the last stays until replaced or hushed. A branch
used this way must have no exit group and no line actions, except `vocalize` in a
paragraph's start actions; otherwise it is refused with an error at run time.

World scripts also open specific branches as full conversations (`OpenConversation`,
`StartConversationAt`, `StartConversationAtPlayer`). They name branches with C# string
constants tagged `[ConversationKey(speaker)]`. Renaming such a branch breaks the
constant, which is caught by `worldmap_check` and by every world bake, not by the
dialogue importer.

### 3.6 Other consumers

- `MerchantScreen` reads `shopLines` for 22 fixed moments, in the merchant's language:
  `greet_trade greet_gift offer_trade offer_gift offer_partial offer_unwanted pick_stock
  deal_bad deal_fair deal_generous take_back empty_sack trade_nothing trade_refused
  trade_done trade_done_gift gift_nothing_offered gift_nothing_to_return
  gift_none_accepted gift_rewarded gift_partial gift_thanks`
- Signs, stones and books are **not** conversations. They use `InscriptionData` files and
  share only the text markup and rendering.

---

## 4. Conditions and actions

### 4.1 Conditions

One slot per entry and per response. **There is no AND, OR or NOT.** Three forms exist:

| Written | Tests |
|---|---|
| `npcvar:x`, `npcvar:x=false`, `npcvar:x!=true`, `npcvar:n>=2` | the speaking character's own variable |
| `var:x` (same operators) | a globally authored variable |
| `understands>=60%`, `understands<100%`, `understands:scritch<75%` | share of a language learned; the speaker's own unless named |
| `<name>` | an authored condition `.tres`; supported, but none exist today |

Operators: `=`, `==`, `!=`, `>`, `>=`, `<`, `<=`. Only `=` and `!=` apply to a true/false
variable. `understands` accepts only `>=` and `<`, with whole percents from 0 to 100.

### 4.2 Actions

`;`-separated in a cell. The grammar is one plain C# file, `scripts/data/scripting/
ActionCommand.cs`, compiled into both the importer and the game. World placements use it
too ("hooks": a door opening can run the same commands), minus those needing a speaker.

| Written | Effect | Needs speaker | Repeat-safe |
|---|---|---|---|
| `npcvar:x=true` / `=3` / `+=1` | write the character's variable | yes | `+=` is not |
| `var:x=…` | write a global variable | no | `+=` is not |
| `spawn_loot:<item> [count]` | speaker drops an item | yes | **no** |
| `teach:language <id> [percent%]` | language lesson; no percent = whole tongue | no | yes |
| `teach:recipe\|region\|item\|bestiary <name>` | teach that knowledge | no | yes |
| `start_quest:<name>` | add a quest; no-op if active or completed | no | yes |
| `complete_quest:<name>` | complete it if in the log | no | yes |
| `add_status:<name>` | status effect or trait on the player | no | per effect's max stack |
| `behavior:<node>` | switch the speaker's AI to a node | yes | – |
| `reappear:<place>` | speaker vanishes, fades in at a named placement | yes | – |
| `disable:<name>` / `enable:<name>` | switch a named placement off / on | no | yes |
| `<name>` | an authored action `.tres` | depends | depends |

Authored action files available everywhere:

| Name | Effect |
|---|---|
| `open_shop` | closes the conversation, opens the trade screen |
| `recruit_to_party` | closes the conversation, speaker joins the party |
| `kill_speaker` | closes the conversation, speaker dies |
| `vanish` | speaker fades out and stays hidden until a script brings it back |
| `vocalize` | speaker grunts |
| `learn_name` | name tab switches from description to name |
| `name_player` | text box to name the player; holds the conversation |
| `change_appearance` | appearance screen; holds the conversation |
| `wake_up` | removes the player's unconscious effect |

Shared story actions: `give_lantern`, `teach_scritch`.

Used in content today, most to least: `vocalize` 20, `npcvar:` 14 (reads and writes),
`open_shop` 10, `add_status:` 6, `spawn_loot:` 4, `understands` 4, `recruit_to_party` 3,
`var:` 2, and one each of `wake_up`, `vanish`, `name_player`, `change_appearance`,
`disable:`, `learn_name`, `kill_speaker`.

Adding an action type means a new `ConversationAction` subclass overriding `Execute(ctx)`.
Adding an inline form also means a case in `ActionCommand` and one in the importer.

### 4.3 Variables

- One saved bank, all values stored as integers; `Bool` or `Int` is declared per variable.
- `npcvar:customs` on `intro_watchman` becomes `intro_watchman_customs`. **Using it
  declares it.** It is an `Int` if any use is numeric.
- `var:` must already be authored in `worlds/shared/script_variables/`, else import error.
- One NPC **cannot** read another's `npcvar` from the sheet: `var:` accepts only authored
  variables. Anything outside the sheets can use the full name: `intro_fairy_spoken` is named
  by a test scenario and by Antica's world-script resource.

### 4.4 Name resolution

Names are file basenames, except languages, which use their `id`. Anything under
`worlds/<name>/` is visible only to that world and shadows an unscoped file of the same
name; `worlds/shared/` and everything outside `worlds/` is visible to all. The same rule
drives the existing authoring tools' pickers (`WorldScope`).

---

## 5. Languages and the comprehension gate

The most unusual part of the system, and the hardest to author blind.

NPCs may speak a language the player has not learned. Such text renders in an alien
script and resolves as lessons are found. Registered today: `common` (always understood),
`scritch`, `muddish`.

**Running languages.** The NPC starts in their default language, and a branch with a
`language` switches them until another branch does. The player starts by *following* the
NPC; once they pick a response with a `language`, they keep that one.

**The gate.** On top of its condition, a response with text is offered only if the player
understands enough:

```
lang      = response.language, else player's running language, else NPC's running language
respScore = comprehension of the response text in lang                       (0..1)
npcScore  = average comprehension of the group's PRIMARY branch paragraphs   (0..1)

score = respScore                  if lang differs from the NPC's running language
        min(npcScore, respScore)   otherwise

roll  = 0.5 + 0.5 * hash(response loc key)      stable, never re-rolled
visible = roll < score
```

- The 0.5 is `SimData.conversationVisibilityFloor`. Comprehension also takes a word-order
  penalty weighted by `SimData.languageGrammarWeight` (0.2).
- Silent responses always pass. Text in `common` always scores 1.
- **The roll comes from the localization key**, so renaming a branch or group can change
  how much language a choice needs.
- An opener such as "Do you speak the common tongue?" must have its language set to
  `common`, or it is hidden from exactly the player who needs it.

`debug_conversation 1` shows hidden choices as disabled buttons with `[score% / roll%]`.

`understands` conditions are separate: they read the share of the language learned overall,
not comprehension of a particular line.

---

## 6. Text

### 6.1 Markup

| Markup | Meaning |
|---|---|
| `[lang:scritch]…[/lang]` | span in another language; `common` is a valid id |
| `[narrate]…[/narrate]` | stage direction: italics, never scrambled, not scored |
| `[input:sneak]` | the current device's button for that control, bold |
| `[player_name]` | the controlled character's name |

Spans do not nest. Tokens may sit inside spans. Control ids today: `dash interact sneak
aim ranged melee spell select_spell camera ceiling map`. Bad markup is a build **warning**
and a run-time error log, never a build failure. Literal `[` elsewhere is escaped.

### 6.2 Localization keys

| Row | Key |
|---|---|
| paragraph | `<character>_<branch>_<NN>` (01, 02, …) |
| response | `<character>_<group>_<destination>`, or `_end`, plus `_2`, `_3` on a clash |
| name / description | `<character>_name` / `<character>_description` |
| shop line | `<character>_shop_<moment>` |

All `.tsv` files share one flat key namespace. Values are one line; a line break is
written `\n`. The importer writes only `english/`; no other language's dialogue exists.

**Keys depend on names and positions**, which matters for a tool. Inserting a paragraph
renumbers those after it, and renaming a branch moves its keys. Three things hang on
that identity: any future translation or voice recording, the comprehension roll above,
and a language lesson's identity (named after the line or choice that teaches it, and
saved as "already learned").

### 6.3 Style rules the tool should support

- About 25 words per line is a ceiling, and 20 or under is the target. The bubble wraps
  at 560 px.
- The importer converts curly quotes, long dashes and ellipses to plain ASCII, because
  the pixel UI font has no glyphs for them. A tool must do the same on input.

---

## 7. The spreadsheet format

Tab-separated, header row required, columns found by name (extra columns are ignored):

`character  name  description  options  player  conversation key  goto  language
condition  on start  on complete  text`

| Column | NPC row (`player` blank) | Player row (`player` non-blank) |
|---|---|---|
| conversation key | branch name; blank continues the branch above | the group this choice is in |
| goto | exit group | destination branch |
| language | branch language | response language |
| condition | gates *opening* on this branch | gates the choice |
| on start / on complete | this paragraph's actions | when offered / when picked |
| text | one paragraph | the choice; blank = silent |

- `character` fills down. `goto`, `language`, `condition` and `options` belong to the whole
  branch, on any one of its rows. `options` has one keyword: `undismissable`.
- Opening: the first branch in sheet order whose condition passes; the first unconditional
  one is the fallback. Or reserved `entry` rows declare the openings explicitly. Mixing
  the two is an error.
- `shop:<moment>` rows supply shop lines.

Example:

```
character      name  description        player  conversation key  goto       language  condition                on complete                text
festering_man        The Festering Man          greeting          language   scritch   npcvar:return=false      disable:this_way3_talk     Another! Sea spat you out too, eh?
                                                greeting_return   mates      scritch   npcvar:return=true                                  Hee! The sodden one returns.
                                        x       language          gestures   common    understands:scritch<75%                             Do you speak the common tongue?
                                        x       language          convo      scritch   understands:scritch>=75%                            Aye.
                                                gestures                                                                                   [narrate]He shakes his head.[/narrate]
                                                convo             mates                                         npcvar:return=true         My cookpot's empty as my belly.
```

(Shortened; `options` and `on start` omitted.)

---

## 8. Validation that exists today

**Import errors** (nothing is written, build fails):

- a goto, destination or entry naming something that does not exist
- duplicate branch; a second goto, language, condition or options on one branch
- more than one condition in a cell
- a response leading to a branch that has a condition (the condition would be ignored)
- a conditional branch below the unconditional fallback (it can never open)
- unknown language, condition, action, item, quest, status effect, variable, option or shop moment
- actions on a row with no text; malformed commands

**Import warnings**: a group nothing reaches; a branch nothing reaches. Branches raised by
world scripts always trigger the second one, so the antica sheet produces 21 warnings, all
of which are intended. A real orphan would be hard to spot among them.

**Checked elsewhere**: markup and duplicate keys (`tools/loc_generator`, warnings); variable
references (`tools/validate_script_vars`, warnings); `disable:` / `enable:` / `reappear:`
targets and script branch keys (`worldmap_check` and every world bake).

**Not checked anywhere**: `behavior:` node names; a chooser that can end up empty; a loop
with no way out; line length; a repeatable choice that gives an item every time; a flag
that is tested but never written (test_world's librarian tests `npcvar:learn`, which
nothing sets).

---

## 9. Problems a tool should solve

1. **Slow loop.** Changing a word means: edit the sheet, export TSV, `dotnet build`, run
   the game, walk to the NPC. Nothing reloads dialogue in a running game.
2. **The graph is invisible.** Flow is reconstructed by reading names across rows.
3. **Errors arrive late**, at build or world bake, split across four different checkers.
4. **Comprehension cannot be previewed** without actually learning the language.
5. **Actions and conditions are typed from memory.** There is no completion or picker.
6. **Renames are unsafe.** Names appear in gotos, loc keys, C# constants, world data and
   test scenarios. Renaming a character also leaves the old `.tres` behind and breaks the
   NPC's link to it.
7. **The generated `.tres` files churn.** When the Godot editor re-saves one, it writes the
   same content in a different layout, and the next import rewrites it back. Four files
   in the working tree are in this state now.
8. **Spreadsheet export hazards**: wrong delimiter, Windows-1252 text (two of the four
   sheets are), autocorrected punctuation. The importer handles each, but only because
   each one has already gone wrong.

---

## 10. Constraints on the tool

- **It must share one implementation with the build.** The game cannot reference
  `tools/` (it is excluded from the game's project). The working pattern is plain C# files
  under `scripts/`, with no Godot types, linked into the console tool. `ActionCommand.cs`
  and `ShopMoment.cs` already do this. The importer's model, validation and name index
  would move the same way, returning a list of problems instead of printing them.
- **Conversation classes are not `[Tool]`.** A Godot *editor plugin* that opened them as
  typed resources would need `[Tool]` on everything reachable from an action (items,
  effects, quests); a gap makes the editor silently drop references on save. An
  *in-game* tool does not have this problem.
- **Undo is not reusable as is.** Both existing histories (`EditorHistory`, `MapHistory`)
  are tied to their own documents. The pattern to copy: open an edit, snapshot what is
  about to change, commit, drop it if nothing changed. Text applies per keystroke but is
  one undo step until the field loses focus.
- **UI is authored in scenes.** Layouts are `.tscn` files wired through `[Export]` fields.
  Tuning values are exported properties, not constants.
- **Development builds only.** Exported builds cannot write to `res://`; hide the tool with
  `OS.HasFeature("template")`, as the Scenarios list does.
- **Keep each conversation's uid** when rewriting its `.tres`; NPC files refer to it.
- **New dialogue files must reach git as readable text.** Diffs are how changes are reviewed.

### What preview needs

- `ConversationController` cannot run without a live speaker in the world: with no bubble
  anchor it closes on the next frame. Conditions, text rendering and comprehension read a
  live `Player`; with none, variables test false and everything reads as fluent.
- Actions have real effects (items, quests, deaths, saved variables), so a preview must
  not simply execute them.
- To swap dialogue into a running game: text can be re-read from disk by setting the
  `language` cvar again. The `ConversationData` is cached by Godot and held by reference on
  each NPC, so it must be replaced there. The replacement needs the original's resource
  path: known names are keyed by the resource and saved by path, and a language lesson
  with no path is refused with an error. This swap has not been tried.

---

## 11. Proposed shape

A recommendation, not a decision.

### 11.1 From-scratch design

**One authoring document per character**, in a readable text format, owned by the tool.
The build compiles it to the same runtime `ConversationData` and text files as today. The
spreadsheets are converted once and retired as the source.

The document differs from the spreadsheet in one important way: **every paragraph and
response has a permanent id**, assigned at creation and used for its localization key.
Text can then be reordered, and branches renamed, without disturbing translations, voice
files, comprehension rolls or saved lessons.

The runtime data model (part 2) can stay as it is for the first version.

### 11.2 Pieces

| Piece | What it is |
|---|---|
| **Dialogue model** | plain C#: the document, its reader/writer, name lookup, validation, compile. Used by the build and the tool |
| **Conversation runner** | the flow logic extracted from `ConversationController`, with no UI. The controller drives it in game; preview and automated checks drive it with fake state |
| **Tool** | in-game screen opened from the main menu, beside the painter and the scene editor |
| **Live bridge** | optional: open the tool on the NPC you are standing next to, apply edits to the running game |

### 11.3 Tool layout

Because conversations are short and text-heavy, the main view should read like a **script**:
branches in order, paragraphs as editable text, choices indented beneath with links to
where they go. A **graph** alongside it shows the shape and handles navigation. A graph of
small boxes as the *primary* view would make the prose, which is most of the work, the
hardest thing to edit. (Godot's `GraphEdit` control works at run time but is marked
experimental.)

- **Left**: characters in this world, with problem counts
- **Centre**: script view, graph toggle
- **Right**: inspector for the selected branch, line or choice; conditions and actions as
  pickers built from the command grammar and the name index, with raw text still available
- **Bottom**: problems list, updated live, click to jump

### 11.4 Preview

- Plays from the opening or from any branch, using the real text rendering.
- A state panel sets variables and percent learned per language, with a slider that
  shows choices appearing as comprehension rises.
- Shows *why* a choice is hidden: failed condition, or score against roll.
- Lists actions as they would fire instead of running them. Variable writes apply to the
  preview's own state, so branching can be followed.

### 11.5 New checks worth adding

- a chooser that can be empty in some reachable state
- an undismissable loop with no exit
- a repeatable choice with a non-repeatable action (`spawn_loot`, `+=`)
- a variable tested but never written, or written but never read
- `behavior:` names against the speaker's species
- "raised by script" as an explicit mark on a branch, checking it obeys the standing-line
  rules and removing the 21 false warnings
- line length and unsupported characters

### 11.6 Suggested order

1. Move the model and validation into shared code; the build keeps working from the sheets.
2. Extract the runner; the game plays exactly as before.
3. New document format with permanent ids; convert the sheets.
4. Tool: script view, inspector, live problems, undo, save.
5. Preview with simulated state.
6. Graph view, safe rename, live bridge.

Steps 1 and 2 are useful on their own and carry no design risk from the rest.

---

## 12. Open decisions

| # | Decision | Recommendation | Why it matters |
|---|---|---|---|
| 1 | Does the spreadsheet survive as an input? | No. Offer a read-only export for prose review | Two sources need merging. But bulk line review happens in the sheet today, so the tool must replace that, e.g. with a whole-world text table |
| 2 | In-game tool or Godot editor plugin? | In-game | Preview needs the running game, and it avoids the `[Tool]` problem |
| 3 | Permanent line ids? | Yes, before any translation or voice work | Costly to retrofit afterwards |
| 4 | Are compiled outputs committed? | Keep committing for now | They are referenced by uid; ignoring them would end the churn but needs a build before the editor opens |
| 5 | Combine conditions with AND? | Yes, AND only at first | Today a second requirement needs an extra variable |
| 6 | Built-in "once" / "already seen"? | Yes, as options on a choice | Replaces hand-made variables; needs save data |
| 7 | Do shop lines belong in the tool? | Yes, as a simple form of 22 fields | Same characters, same files |
| 8 | Do sign and book texts belong? | Not in the first version | Different data, but same markup and languages |

### Possible runtime extensions

None of these exist or are agreed. They are listed so the document format leaves room.

- Conditions on quest state, carried items, party traits, time of day, loyalty
- Reading another NPC's variables
- More than one speaker in a conversation
- Going from one branch to another with no choice between them
- Random or rotating greetings
- Per-line animation, facing, camera or voice clip
- Dialogue in other languages. Chinese and Japanese also need work in the scrambler, which
  splits words on spaces

### Existing leftovers to ignore or clean up

- Comments and docs mention `teach:meal` and a language called `vyeshal`. Neither works in
  a sheet today: meals are `teach:recipe`, and the language ids are those in part 5.

---

## 13. Source map

| Area | File |
|---|---|
| Data types | `scripts/data/conversation/*.cs` |
| Actions | `scripts/data/conversation/actions/`, `scripts/data/scripting/actions/` |
| Conditions | `scripts/data/conversation/conditions/`, `scripts/data/scripting/conditions/` |
| Command grammar | `scripts/data/scripting/ActionCommand.cs` |
| Runtime flow | `scripts/gui/ConversationController.cs` |
| Bubble and typing | `scripts/gui/SpeechBubble.cs`, `scripts/gui/TypingText.cs` |
| Comprehension gate | `scripts/data/conversation/ConversationVisibility.cs` |
| Markup and scrambling | `scripts/utils/LanguageText.cs`, `scripts/utils/TextScrambler.cs` |
| Variables | `scripts/gameplay/scripting/ScriptVariableBank.cs` |
| Script access | `scripts/gameplay/scripting/WorldScriptApi.cs`, `scripts/gameplay/characters/Mob.Scripted.cs` |
| Importer | `tools/conversation_import/` |
| Text checks | `tools/loc_generator/`, `tools/validate_script_vars/` |
| World reference checks | `scripts/worldmap/WorldMapCheck.cs` (`ReportReferences`) |
| Existing tools to copy from | `scripts/authoring/`, `scripts/worldmap/`, `scripts/editor/` |
| Sheets | `resources/data/worlds/<world>/conversations/conversations.tsv` |
