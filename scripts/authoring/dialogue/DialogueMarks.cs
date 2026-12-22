using System.Collections.Generic;
using Godot;

// What a line or a branch does, as the short marks the script view and the graph
// both show beside it: commands as written after their glyph, in red when a name
// does not resolve, with the plain English in the tooltip. One per editor, so the
// two views say the same thing the same way.
public sealed class DialogueMarks
{
	readonly DialogueEditor _editor;
	// Plain-English commands, by (character, command, is a condition): what it says
	// and whether that is an error.
	readonly Dictionary<(string, string, bool), (string, bool)> _described = new Dictionary<(string, string, bool), (string, bool)>();
	DialogueNameIndex _describedWith;

	public DialogueMarks(DialogueEditor editor)
	{
		_editor = editor;
	}

	// Counts the name indexes the marks have been described with: a line shown under
	// an older one may say something else now.
	public int Version { get; private set; }

	DialogueEditorData Settings => _editor.settings;
	DialogueWorkspace Workspace => _editor.Workspace;

	// Before the text: a choice's language, a shop line's moment, and what runs as
	// it starts. A choice's condition is its mark, not text.
	public List<(string, Color, string)> Left(DialogueScriptItem item)
	{
		var marks = new List<(string, Color, string)>();
		DialogueRow row = item.Row;
		Color quiet = Settings.quietColor;
		if (item.Kind == EScriptItem.ShopLine)
		{
			string moment = row.Key.Substring(ShopMoment.KeyPrefix.Length);
			marks.Add((moment, quiet, string.Format(Settings.shopHint, moment)));
		}
		if (row.IsPlayer && row.Language.Length > 0)
		{
			marks.Add((row.Language, quiet, string.Format(Settings.languageHint, row.Language)));
		}
		AddCommands(marks, row, EDialogueColumn.OnStart, Settings.startGlyph, row.IsPlayer ? Settings.offeredHint : Settings.startHint);
		return marks;
	}

	// A choice's condition, for its mark's tooltip.
	public List<(string, Color, string)> Condition(DialogueRow row)
	{
		var marks = new List<(string, Color, string)>();
		AddCommands(marks, row, EDialogueColumn.Condition, Settings.conditionGlyph, Settings.conditionHint);
		return marks;
	}

	// After the text: a grunt when the line has no heading of its own to show it on,
	// and what runs after it.
	public List<(string, Color, string)> Right(DialogueScriptItem item)
	{
		var marks = new List<(string, Color, string)>();
		if (!OpensBranch(item))
		{
			AddVocalize(marks, item.Row);
		}
		AddCommands(marks, item.Row, EDialogueColumn.OnComplete, Settings.completeGlyph, item.Row.IsPlayer ? Settings.pickedHint : Settings.completeHint);
		return marks;
	}

	// An opening's or a branch's settings. A branch's end is always marked; its goto
	// with exitAlways, else (in the graph, where a link draws it) only when it names
	// nothing.
	public List<(string, Color, string)> Heading(DialogueScriptItem item, bool exitAlways)
	{
		var marks = new List<(string, Color, string)>();
		DialogueRow row = item.Row;
		if (item.Kind == EScriptItem.Opening)
		{
			AddCommands(marks, row, EDialogueColumn.Condition, Settings.conditionGlyph, Settings.opensIfHint);
			AddCommands(marks, row, EDialogueColumn.OnStart, Settings.startGlyph, Settings.startHint);
			AddVocalize(marks, row);
		}
		else if (item.Kind == EScriptItem.Branch)
		{
			Color quiet = Settings.quietColor;
			string language = DialogueFields.Home(row, EDialogueColumn.Language).Language;
			if (language.Length > 0)
			{
				marks.Add((language, quiet, string.Format(Settings.languageHint, language)));
			}
			AddCommands(marks, DialogueFields.Home(row, EDialogueColumn.Condition), EDialogueColumn.Condition, Settings.conditionGlyph, Settings.opensIfHint);
			string options = DialogueFields.Home(row, EDialogueColumn.Options).Options;
			if (DialogueFields.HasOption(options, DialogueBuilder.UndismissableOption))
			{
				marks.Add((Settings.undismissableGlyph, quiet, Settings.undismissableHint));
			}
			if (DialogueFields.HasOption(options, DialogueBuilder.ScriptedOption))
			{
				marks.Add((Settings.scriptedGlyph, quiet, Settings.scriptedHint));
			}
			// The branch's first paragraph grunting is a note on the branch.
			AddVocalize(marks, row);
			string exit = DialogueFields.Home(row, EDialogueColumn.Goto).Goto;
			if (exit.Length == 0)
			{
				marks.Add((Settings.endsGlyph, quiet, Settings.endsHint));
			}
			else if (exitAlways)
			{
				marks.Add((string.Format(Settings.gotoFormat, exit), quiet, Settings.thenHint));
			}
			else if (!DialogueFields.Groups(row.Document).Exists(g => g.Text == exit))
			{
				marks.Add((string.Format(Settings.gotoFormat, exit), Settings.errorColor, string.Format(Settings.brokenGotoHint, exit)));
			}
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
		return ActionCommand.SplitCell(row.OnStart).Contains(Settings.vocalizeCommand);
	}

	void AddVocalize(List<(string, Color, string)> marks, DialogueRow row)
	{
		if (Vocalizes(row))
		{
			marks.Add((Settings.vocalizeGlyph, Settings.commandColor, Settings.vocalizeHint));
		}
	}

	// Each command in a cell as written after its glyph.
	public void AddCommands(List<(string, Color, string)> marks, DialogueRow row, EDialogueColumn cell, string glyph, string hint)
	{
		if (_describedWith != Workspace.Index)
		{
			_described.Clear();
			_describedWith = Workspace.Index;
			Version++;
		}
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
			Color color = said.IsError ? Settings.errorColor : Settings.commandColor;
			if (cell == EDialogueColumn.OnStart && token == Settings.vocalizeCommand && !said.IsError)
			{
				// Shown with the notes instead: see AddVocalize.
				continue;
			}
			marks.Add(($"{glyph} {token}", color, $"{glyph} {token}: {string.Format(hint, said.Text)}"));
		}
	}
}
