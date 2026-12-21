using System.Collections.Generic;
using Godot;

// Every column of the selected row but the character's name and description, which
// are above the views. A branch's columns are shown on all of its rows, wherever
// the value is written. Flags are checkboxes over the cells that hold them: the
// row's grunt (an on-start action) and the branch's options. The options text is
// shown only when it holds something the checkboxes cannot.
[GlobalClass]
public partial class DialogueInspector : Control, IDialogueView
{
	// Shown only when there is no row to show: what the row is, the fields say.
	[Export] public Label heading;
	// Shown only for an id that needs fixing; otherwise the id is in the key's tooltip.
	[Export] public Control idRow;
	[Export] public LineEdit idBox;
	// Shown only for a broken id: a good one never changes.
	[Export] public Button newIdButton;
	[Export] public CheckBox playerBox;
	[Export] public DialogueField keyField;
	[Export] public Button renameButton;
	[Export] public DialogueField gotoField;
	[Export] public DialogueField languageField;
	[Export] public CheckBox gruntsBox;
	[Export] public CheckBox undismissableBox;
	[Export] public CheckBox scriptedBox;
	[Export] public DialogueField optionsField;
	// Why the branch's flags are off on a row that is not in a branch. {0} is what it is.
	[Export] public string noBranchFormat = "Only a branch's rows have these, and this is {0}";
	[Export] public string idHint = "Permanent: the text, its translations and its lessons are kept under it";
	[Export] public string noGruntsHint = "Nothing is said as this row starts";
	// The columns that need nothing but their box.
	[Export] public DialogueField[] plainFields = System.Array.Empty<DialogueField>();
	[Export] public DialogueCommandList[] commandLists = System.Array.Empty<DialogueCommandList>();

	readonly List<DialogueField> _fields = new List<DialogueField>();
	DialogueEditor _editor;

	DialogueWorkspace Workspace => _editor.Workspace;

	public void Open(DialogueEditor editor)
	{
		_editor = editor;
		_fields.AddRange(new[] { keyField, gotoField, languageField });
		_fields.AddRange(plainFields);
		_fields.ForEach(f => f.Open(editor));
		foreach (DialogueCommandList list in commandLists)
		{
			list.Open(editor);
		}
		keyField.Choices = KeyChoices;
		keyField.Apply = (row, key) => Workspace.SetKey(Workspace.SelectedFile, row, key);
		gotoField.Choices = DialogueFields.Destinations;
		languageField.Choices = _ => Workspace.Names(Workspace.SelectedFile, ECommandParameter.Language);
		newIdButton.Pressed += () => Workspace.ReplaceId(Workspace.SelectedFile, Workspace.SelectedRow);
		playerBox.Pressed += OnPlayerPressed;
		renameButton.Pressed += OnRenamePressed;
		undismissableBox.Pressed += () => SetOption(DialogueBuilder.UndismissableOption, undismissableBox.ButtonPressed);
		scriptedBox.Pressed += () => SetOption(DialogueBuilder.ScriptedOption, scriptedBox.ButtonPressed);
		gruntsBox.Pressed += () => SetGrunts(gruntsBox.ButtonPressed);
	}

	// Applies a name typed and not yet left. Call before anything that must see it.
	public void ApplyTyped()
	{
		keyField.ApplyTyped();
	}

	public void Repaint()
	{
		DialogueFile file = Workspace.SelectedFile;
		DialogueRow row = Workspace.SelectedRow;
		bool canEdit = file?.CanEdit == true && row != null;
		heading.Text = row != null ? ""
			: file != null ? $"{file.Character} could not be read. Fix it in a text editor."
			: "No character selected";
		heading.Visible = heading.Text.Length > 0;
		_fields.ForEach(f => f.Show(row, canEdit));
		foreach (DialogueCommandList list in commandLists)
		{
			list.Show(row, canEdit);
		}
		idBox.Text = row?.Id ?? "";
		string about = row == null ? "" : $"Line {row.Line} of {file.Character}.tsv, id {(row.Id.Length > 0 ? row.Id : "none")}. {idHint}";
		idBox.TooltipText = about;
		keyField.line.TooltipText = row == null ? "" : $"{keyField.title}\n{about}";
		idRow.Visible = newIdButton.Visible = canEdit && Workspace.HasBadId(row);
		playerBox.Disabled = !canEdit;
		playerBox.SetPressedNoSignal(row?.IsPlayer == true);
		renameButton.Disabled = !canEdit || NameOf(row) == null;
		string options = row == null ? "" : DialogueFields.Home(row, EDialogueColumn.Options).Options;
		undismissableBox.SetPressedNoSignal(DialogueFields.HasOption(options, DialogueBuilder.UndismissableOption));
		scriptedBox.SetPressedNoSignal(DialogueFields.HasOption(options, DialogueBuilder.ScriptedOption));
		bool hasBranch = row != null && DialogueFields.IsUsed(row, EDialogueColumn.Options);
		undismissableBox.Disabled = scriptedBox.Disabled = !canEdit || !hasBranch;
		string why = row == null || hasBranch ? "" : string.Format(noBranchFormat, row.IsPlayer ? "a choice" : row.IsEntry ? "an opening" : "a shop line");
		undismissableBox.TooltipText = why.Length > 0 ? why : "The player cannot close the conversation in this branch";
		scriptedBox.TooltipText = why.Length > 0 ? why : "A world script opens or says this branch, so nothing in the file leads to it";
		optionsField.Visible = row != null && OptionsNeedText(row);

		string vocalize = _editor.settings.vocalizeCommand;
		bool grunts = row != null && ActionCommand.SplitCell(row.OnStart).Contains(vocalize);
		// An opening already grunts; one written there by hand can still be taken off.
		bool canGrunt = row != null && DialogueFields.IsUsed(row, EDialogueColumn.OnStart) && (!row.IsEntry || grunts);
		gruntsBox.SetPressedNoSignal(grunts);
		gruntsBox.Disabled = !canEdit || !canGrunt;
		gruntsBox.TooltipText = canGrunt ? $"The speaker grunts as this {(row.IsPlayer ? "choice is offered" : "line starts")} ({vocalize})" : noGruntsHint;
	}

	static IReadOnlyList<DialogueName> KeyChoices(DialogueRow row)
	{
		return row.IsPlayer ? DialogueFields.Groups(row.Document) : new[] { new DialogueName(DialogueBuilder.EntryKey, "A way to open the conversation") };
	}

	// The group a choice is in, or the branch any other row is in; null for neither.
	static string NameOf(DialogueRow row)
	{
		return !row.IsPlayer ? DialogueFields.BranchStart(row)?.Key : row.Key.Length > 0 ? row.Key : null;
	}

	void OnPlayerPressed()
	{
		string why = Workspace.SetPlayer(Workspace.SelectedFile, Workspace.SelectedRow, playerBox.ButtonPressed);
		if (why != null)
		{
			playerBox.SetPressedNoSignal(Workspace.SelectedRow.IsPlayer);
			_editor.Say(why, isProblem: true);
		}
	}

	// Options that a checkbox cannot show: an unknown keyword, or options on a row
	// that takes none. Then the text is the only way to fix them.
	static bool OptionsNeedText(DialogueRow row)
	{
		if (!DialogueFields.IsUsed(row, EDialogueColumn.Options))
		{
			return row.Options.Length > 0;
		}
		foreach (string option in ActionCommand.SplitCell(DialogueFields.Home(row, EDialogueColumn.Options).Options))
		{
			if (!DialogueFields.HasOption(option, DialogueBuilder.UndismissableOption) && !DialogueFields.HasOption(option, DialogueBuilder.ScriptedOption))
			{
				return true;
			}
		}
		return false;
	}

	// The grunt is one action in the row's own on-start cell; the rest stay as they are.
	void SetGrunts(bool on)
	{
		DialogueRow row = Workspace.SelectedRow;
		string vocalize = _editor.settings.vocalizeCommand;
		List<string> actions = ActionCommand.SplitCell(row.OnStart);
		actions.RemoveAll(a => a == vocalize);
		if (on)
		{
			actions.Insert(0, vocalize);
		}
		Workspace.Edit(on ? "Grunt" : "Stop grunting", Workspace.SelectedFile, () => row.OnStart = ActionCommand.JoinCell(actions));
	}

	void SetOption(string option, bool on)
	{
		DialogueRow home = DialogueFields.Home(Workspace.SelectedRow, EDialogueColumn.Options);
		Workspace.Edit("Edit options", Workspace.SelectedFile, () => home.Options = DialogueFields.WithOption(home.Options, option, on));
	}

	void OnRenamePressed()
	{
		DialogueFile file = Workspace.SelectedFile;
		string name = NameOf(Workspace.SelectedRow);
		if (Workspace.SelectedRow.IsPlayer)
		{
			_editor.namePrompt.Ask($"Rename group '{name}'", name, to => DialogueRename.WhyNotGroup(file.Document, to), to => Workspace.RenameGroup(file, name, to));
		}
		else
		{
			_editor.namePrompt.Ask($"Rename branch '{name}'", name, to => Workspace.WhyNotRenameBranch(file, name, to), to => Workspace.RenameBranch(file, name, to));
		}
	}
}
