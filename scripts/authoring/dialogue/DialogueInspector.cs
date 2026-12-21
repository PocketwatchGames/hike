using System.Collections.Generic;
using Godot;

// Every column of the selected row. A branch's and a character's columns are shown
// on all of their rows, wherever the value is written.
[GlobalClass]
public partial class DialogueInspector : Control, IDialogueView
{
	[Export] public Label heading;
	[Export] public LineEdit idBox;
	// Shown only for a broken id: a good one never changes.
	[Export] public Button newIdButton;
	[Export] public CheckBox playerBox;
	[Export] public DialogueField keyField;
	[Export] public Button renameButton;
	[Export] public DialogueField gotoField;
	[Export] public DialogueField languageField;
	[Export] public CheckBox undismissableBox;
	[Export] public CheckBox scriptedBox;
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
		heading.Text = row != null ? $"Line {row.Line}: {DialogueFields.Describe(row)}"
			: file != null ? $"{file.Character} could not be read. Fix it in a text editor."
			: "No character selected";
		_fields.ForEach(f => f.Show(row, canEdit));
		foreach (DialogueCommandList list in commandLists)
		{
			list.Show(row, canEdit);
		}
		idBox.Text = row?.Id ?? "";
		newIdButton.Visible = canEdit && Workspace.HasBadId(row);
		playerBox.Disabled = !canEdit;
		playerBox.SetPressedNoSignal(row?.IsPlayer == true);
		renameButton.Disabled = !canEdit || NameOf(row) == null;
		string options = row == null ? "" : DialogueFields.Home(row, EDialogueColumn.Options).Options;
		undismissableBox.SetPressedNoSignal(DialogueFields.HasOption(options, DialogueBuilder.UndismissableOption));
		scriptedBox.SetPressedNoSignal(DialogueFields.HasOption(options, DialogueBuilder.ScriptedOption));
		undismissableBox.Disabled = scriptedBox.Disabled = !canEdit || !DialogueFields.IsUsed(row, EDialogueColumn.Options);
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
