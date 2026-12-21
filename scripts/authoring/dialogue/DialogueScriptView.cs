using System.Collections.Generic;
using Godot;

// The selected character as a screenplay, for working on the words: branches in
// file order with their paragraphs, each group's choices under the first branch
// that leads to it, every line in a box of its own. Flow is designed in the graph;
// here it is only marked, in glyphs and commands as written, with plain English in
// the tooltips. The only structure changed here is splitting a paragraph, adding a
// line after another, and deleting one.
[GlobalClass]
public partial class DialogueScriptView : Control, IDialogueView
{
	[Export] public ScrollContainer scroll;
	[Export] public Container column;
	[Export] public PackedScene lineScene;
	[Export] public PackedScene headingScene;
	[Export] public Button splitButton;
	[Export] public Button addButton;
	[Export] public Button deleteButton;

	// Pixels per step in.
	[Export] public int indentWidth = 24;
	[Export] public Color playerColor = new Color(0.6f, 0.85f, 1f);
	[Export] public Color headingColor = new Color(1f, 0.95f, 0.8f);
	[Export] public Color selectedColor = new Color(1f, 1f, 0.4f);
	[Export] public Color commandColor = new Color(0.65f, 0.8f, 0.65f);
	// The mark of a choice that has a condition. One whose condition names something
	// that does not resolve takes the editor's errorColor instead.
	[Export] public Color conditionColor = new Color(0.45f, 0.9f, 0.45f);

	// Marks. Each must be in the UI font (dialogue_check holds that), and any can be
	// swapped for icon art later. The font has Latin-1 only, so no arrows or ticks.
	[Export] public string choiceGlyph = ">";
	[Export] public string startGlyph = "\u00BB";
	[Export] public string completeGlyph = "\u00AB";
	[Export] public string conditionGlyph = "?";
	[Export] public string endsGlyph = "\u00D7";
	[Export] public string undismissableGlyph = "#";
	[Export] public string scriptedGlyph = "*";
	[Export] public string problemGlyph = "\u00A4";
	// Shown for the speaker grunting (DialogueEditorData.vocalizeCommand), not its name.
	[Export] public string vocalizeGlyph = "!";
	// {0} is a branch.
	[Export] public string gotoFormat = "-> {0}";

	[Export] public string openingsTitle = "Openings";
	[Export] public string unreachedTitle = "Choices nothing leads to";
	[Export] public string shopTitle = "Shop lines";
	[Export] public string straysTitle = "Rows in no branch or group";
	// {0} is a name.
	[Export] public string branchFormat = "{0}";
	[Export] public string groupFormat = "Choices: {0}";
	[Export] public string openingFormat = "Opens on {0}";

	// Tooltips. {0} is a command in plain English, a language or a count.
	[Export] public string choiceHint = "The player says this";
	[Export] public string vocalizeHint = "Grunts";
	[Export] public string gotoHint = "Leads to this branch. Click to go there";
	[Export] public string endsHint = "The conversation ends";
	[Export] public string thenHint = "Then the player chooses from these";
	[Export] public string undismissableHint = "Undismissable: can only be read through";
	[Export] public string scriptedHint = "Scripted: a world script opens or says this branch";
	[Export] public string languageHint = "Spoken in {0}";
	[Export] public string wordsHint = "{0} words";
	[Export] public string conditionHint = "Only if: {0}";
	[Export] public string opensIfHint = "Opens only if: {0}";
	[Export] public string startHint = "As it starts: {0}";
	[Export] public string completeHint = "After it: {0}";
	[Export] public string offeredHint = "When offered: {0}";
	[Export] public string pickedHint = "When picked: {0}";
	[Export] public string shopHint = "Said when the trade screen is at '{0}'";

	public IEnumerable<string> Glyphs => new[] { choiceGlyph, startGlyph, completeGlyph, conditionGlyph, endsGlyph, undismissableGlyph, scriptedGlyph, problemGlyph, vocalizeGlyph, gotoFormat };

	readonly Dictionary<(DialogueRow, EScriptItem, EScriptSection), Control> _shown = new Dictionary<(DialogueRow, EScriptItem, EScriptSection), Control>();
	// Plain-English commands, by (character, command, is a condition): what it says
	// and whether that is an error.
	readonly Dictionary<(string, string, bool), (string, bool)> _described = new Dictionary<(string, string, bool), (string, bool)>();
	DialogueNameIndex _describedWith;
	// The row last brought into view, and the one whose box takes the caret next.
	DialogueRow _shownRow;
	DialogueRow _focusNext;
	// Counts the name indexes the lines have been described with.
	int _indexes;

	public DialogueEditor Editor { get; private set; }
	public DialogueLimits Limits { get; private set; }

	DialogueWorkspace Workspace => Editor.Workspace;

	public void Open(DialogueEditor editor)
	{
		Editor = editor;
		Limits = editor.settings.Limits;
		splitButton.Pressed += () => Split(LineOf(Workspace.SelectedRow));
		addButton.Pressed += () => AddAfter(LineOf(Workspace.SelectedRow));
		deleteButton.Pressed += () => Delete(Workspace.SelectedRow);
		VisibilityChanged += () =>
		{
			_shownRow = null;
			Repaint();
		};
	}

	// Not while another view is in front: showing it again repaints it.
	public void Repaint()
	{
		if (!IsVisibleInTree())
		{
			return;
		}
		DialogueFile file = Workspace.SelectedFile;
		DialogueDocument document = file?.CanEdit == true ? file.Document : null;
		List<DialogueScriptItem> items = document != null ? DialogueScript.Of(document) : new List<DialogueScriptItem>();
		if (_describedWith != Workspace.Index)
		{
			_described.Clear();
			_describedWith = Workspace.Index;
			_indexes++;
		}
		// The word count shows the length problems.
		var problems = new Dictionary<DialogueRow, List<DialogueProblem>>();
		foreach (DialogueProblem problem in Workspace.Problems.All)
		{
			if (problem.Row != null && problem.Length == ELineLength.Fits)
			{
				if (!problems.TryGetValue(problem.Row, out List<DialogueProblem> found))
				{
					problems[problem.Row] = found = new List<DialogueProblem>();
				}
				found.Add(problem);
			}
		}

		var unused = new Dictionary<(DialogueRow, EScriptItem, EScriptSection), Control>(_shown);
		_shown.Clear();
		for (int i = 0; i < items.Count; i++)
		{
			DialogueScriptItem item = items[i];
			var key = (item.Row, item.Kind, item.Section);
			if (!unused.Remove(key, out Control shown))
			{
				shown = (IsLine(item.Kind) ? lineScene : headingScene).Instantiate<Control>();
				column.AddChild(shown);
			}
			column.MoveChild(shown, i);
			_shown[key] = shown;
			if (shown is DialogueScriptLine line)
			{
				Color color = item.Row == Workspace.SelectedRow ? selectedColor : playerColor;
				List<DialogueProblem> found = problems.TryGetValue(item.Row, out List<DialogueProblem> f) ? f : new List<DialogueProblem>();
				DialogueRow r = item.Row;
				// Most lines are as they were: one key press changes one row.
				string shownAs = string.Join("\u0001", _indexes, item.Depth, color, file.CanEdit, string.Join("\n", found.ConvertAll(p => p.Message)),
					r.Text, r.Key, r.Goto, r.Language, r.Condition, r.OnStart, r.OnComplete,
					item.Kind == EScriptItem.Choice && DialogueScript.Destination(r) != null);
				if (line.ShownAs != shownAs)
				{
					line.Show(this, item, color, file.CanEdit);
					line.ShowMarks(LeftMarks(item), RightMarks(item), found);
					line.ShownAs = shownAs;
				}
			}
			else
			{
				// A branch's and a group's rows are lines of their own, which show it.
				bool selected = item.Kind == EScriptItem.Opening && item.Row == Workspace.SelectedRow;
				((DialogueScriptHeading)shown).Show(this, item, Title(item), selected ? selectedColor : item.Kind == EScriptItem.Section ? Editor.settings.quietColor : headingColor, HeadingMarks(item));
			}
		}
		foreach (Control gone in unused.Values)
		{
			column.RemoveChild(gone);
			gone.QueueFree();
		}

		DialogueRow row = Workspace.SelectedRow;
		bool canEdit = document != null && row != null;
		splitButton.Disabled = !canEdit || !DialogueStructure.IsParagraph(row);
		addButton.Disabled = !canEdit || DialogueStructure.WhyNotAddAfter(row) != null;
		deleteButton.Disabled = !canEdit;
		if (_focusNext != null && LineOf(_focusNext) is { } next)
		{
			next.FocusStart();
		}
		_focusNext = null;
		if (row != _shownRow && IsVisibleInTree())
		{
			_shownRow = row;
			Control control = (Control)LineOf(row) ?? HeadingOf(row);
			if (control != null)
			{
				Callable.From(() => scroll.EnsureControlVisible(control)).CallDeferred();
			}
		}
	}

	static bool IsLine(EScriptItem kind)
	{
		return kind is EScriptItem.Paragraph or EScriptItem.Choice or EScriptItem.ShopLine or EScriptItem.Stray;
	}

	string Title(DialogueScriptItem item)
	{
		return item.Kind switch
		{
			EScriptItem.Section => item.Section switch
			{
				EScriptSection.Openings => openingsTitle,
				EScriptSection.UnreachedGroups => unreachedTitle,
				EScriptSection.ShopLines => shopTitle,
				_ => straysTitle,
			},
			EScriptItem.Opening => string.Format(openingFormat, item.Name),
			EScriptItem.Group => string.Format(groupFormat, item.Name),
			_ => string.Format(branchFormat, item.Name),
		};
	}

	// ---- Marks ---------------------------------------------------------------------

	// Before the text: a choice's language, a shop line's moment, and what runs as
	// it starts. A choice's condition is its mark, not text.
	List<(string, Color, string)> LeftMarks(DialogueScriptItem item)
	{
		var marks = new List<(string, Color, string)>();
		DialogueRow row = item.Row;
		Color quiet = Editor.settings.quietColor;
		if (item.Kind == EScriptItem.ShopLine)
		{
			string moment = row.Key.Substring(ShopMoment.KeyPrefix.Length);
			marks.Add((moment, quiet, string.Format(shopHint, moment)));
		}
		if (row.IsPlayer)
		{
			if (row.Language.Length > 0)
			{
				marks.Add((row.Language, quiet, string.Format(languageHint, row.Language)));
			}
		}
		AddCommands(marks, row, EDialogueColumn.OnStart, startGlyph, row.IsPlayer ? offeredHint : startHint);
		return marks;
	}

	// A choice's condition, for its mark's tooltip.
	public List<(string, Color, string)> ConditionMarks(DialogueRow row)
	{
		var marks = new List<(string, Color, string)>();
		AddCommands(marks, row, EDialogueColumn.Condition, conditionGlyph, conditionHint);
		return marks;
	}

	// After the text: a grunt when the line has no heading of its own to show it on,
	// and what runs after it.
	List<(string, Color, string)> RightMarks(DialogueScriptItem item)
	{
		var marks = new List<(string, Color, string)>();
		if (!OpensBranch(item))
		{
			AddVocalize(marks, item.Row);
		}
		AddCommands(marks, item.Row, EDialogueColumn.OnComplete, completeGlyph, item.Row.IsPlayer ? pickedHint : completeHint);
		return marks;
	}

	List<(string, Color, string)> HeadingMarks(DialogueScriptItem item)
	{
		var marks = new List<(string, Color, string)>();
		DialogueRow row = item.Row;
		if (item.Kind == EScriptItem.Opening)
		{
			AddCommands(marks, row, EDialogueColumn.Condition, conditionGlyph, opensIfHint);
			AddCommands(marks, row, EDialogueColumn.OnStart, startGlyph, startHint);
			AddVocalize(marks, row);
		}
		else if (item.Kind == EScriptItem.Branch)
		{
			Color quiet = Editor.settings.quietColor;
			string language = DialogueFields.Home(row, EDialogueColumn.Language).Language;
			if (language.Length > 0)
			{
				marks.Add((language, quiet, string.Format(languageHint, language)));
			}
			AddCommands(marks, DialogueFields.Home(row, EDialogueColumn.Condition), EDialogueColumn.Condition, conditionGlyph, opensIfHint);
			string options = DialogueFields.Home(row, EDialogueColumn.Options).Options;
			if (DialogueFields.HasOption(options, DialogueBuilder.UndismissableOption))
			{
				marks.Add((undismissableGlyph, quiet, undismissableHint));
			}
			if (DialogueFields.HasOption(options, DialogueBuilder.ScriptedOption))
			{
				marks.Add((scriptedGlyph, quiet, scriptedHint));
			}
			// The branch's first paragraph grunting is a note on the branch.
			AddVocalize(marks, row);
			string exit = DialogueFields.Home(row, EDialogueColumn.Goto).Goto;
			marks.Add(exit.Length > 0 ? (string.Format(gotoFormat, exit), quiet, thenHint) : (endsGlyph, quiet, endsHint));
		}
		return marks;
	}

	// The first paragraph of a branch, whose heading carries its notes.
	static bool OpensBranch(DialogueScriptItem item)
	{
		return item.Kind == EScriptItem.Paragraph && DialogueFields.BranchStart(item.Row) == item.Row;
	}

	public bool Vocalizes(DialogueRow row)
	{
		return ActionCommand.SplitCell(row.OnStart).Contains(Editor.settings.vocalizeCommand);
	}

	void AddVocalize(List<(string, Color, string)> marks, DialogueRow row)
	{
		if (Vocalizes(row))
		{
			marks.Add((vocalizeGlyph, commandColor, vocalizeHint));
		}
	}

	// Each command as written after its glyph, red when its name does not resolve;
	// the tooltip says it in plain English.
	void AddCommands(List<(string, Color, string)> marks, DialogueRow row, EDialogueColumn cell, string glyph, string hint)
	{
		bool isCondition = cell == EDialogueColumn.Condition;
		foreach (string token in ActionCommand.SplitCell(row[cell]))
		{
			var key = (row.Document.Character, token, isCondition);
			if (!_described.TryGetValue(key, out (string Text, bool IsError) said))
			{
				DialogueCommand command = DialogueResolver.Read(Workspace.Index, row.Document, row, token, isCondition, out string error);
				said = (error ?? command.Describe(), error != null);
				_described[key] = said;
			}
			Color color = said.IsError ? Editor.settings.errorColor : commandColor;
			if (cell == EDialogueColumn.OnStart && token == Editor.settings.vocalizeCommand && !said.IsError)
			{
				// Shown with the notes instead: see AddVocalize.
				continue;
			}
			marks.Add(($"{glyph} {token}", color, $"{glyph} {token}: {string.Format(hint, said.Text)}"));
		}
	}

	// ---- Finding what shows a row ------------------------------------------------------

	public DialogueScriptLine LineOf(DialogueRow row)
	{
		foreach (EScriptItem kind in new[] { EScriptItem.Paragraph, EScriptItem.Choice, EScriptItem.ShopLine, EScriptItem.Stray })
		{
			if (row != null && _shown.TryGetValue((row, kind, EScriptSection.None), out Control shown))
			{
				return (DialogueScriptLine)shown;
			}
		}
		return null;
	}

	public DialogueScriptHeading HeadingOf(DialogueRow row)
	{
		foreach (EScriptItem kind in new[] { EScriptItem.Branch, EScriptItem.Opening, EScriptItem.Group })
		{
			if (row != null && _shown.TryGetValue((row, kind, EScriptSection.None), out Control shown))
			{
				return (DialogueScriptHeading)shown;
			}
		}
		return null;
	}

	// ---- What the lines ask for ---------------------------------------------------------

	// Selects a row and gives its box the caret, as a link or a heading does.
	public void Go(DialogueRow row)
	{
		if (row == null)
		{
			return;
		}
		_focusNext = row;
		Workspace.Select(Workspace.SelectedFile, row);
		Repaint();
	}

	// Puts every box's typing in its row. Call before anything that must see it.
	public void ApplyTyped()
	{
		foreach (Control shown in _shown.Values)
		{
			if (shown is DialogueScriptLine { } line && line.box.HasFocus())
			{
				line.ApplyTyped();
			}
		}
	}

	public void Split(DialogueScriptLine line)
	{
		if (line == null)
		{
			return;
		}
		line.ApplyTyped();
		Then(Workspace.Split(Workspace.SelectedFile, line.Row, line.CaretInCell()));
	}

	public void AddAfter(DialogueScriptLine line)
	{
		if (line == null)
		{
			return;
		}
		line.ApplyTyped();
		Then(Workspace.AddAfter(Workspace.SelectedFile, line.Row));
	}

	public void Delete(DialogueRow row)
	{
		ApplyTyped();
		Editor.DeleteRow(row, () => _focusNext = Workspace.SelectedRow);
	}

	// After a change that selected the row to go on with.
	void Then(string why)
	{
		if (why != null)
		{
			Editor.Say(why, isProblem: true);
			return;
		}
		_focusNext = Workspace.SelectedRow;
	}
}
