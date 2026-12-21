using Godot;

// The selected character's name and description, above the views. They describe
// the character, not a row, so they are not in the inspector; each still writes to
// the row that holds it.
[GlobalClass]
public partial class DialogueCharacterHeader : HBoxContainer, IDialogueView
{
	[Export] public DialogueField nameField;
	[Export] public DialogueField descriptionField;

	DialogueEditor _editor;

	public void Open(DialogueEditor editor)
	{
		_editor = editor;
		nameField.Open(editor);
		descriptionField.Open(editor);
	}

	public void Repaint()
	{
		DialogueFile file = _editor.Workspace.SelectedFile;
		bool canEdit = file?.CanEdit == true && file.Document.Rows.Count > 0;
		// Any row of the file finds the one that holds them.
		DialogueRow row = !canEdit ? null : _editor.Workspace.SelectedRow ?? file.Document.Rows[0];
		nameField.Show(row, canEdit);
		descriptionField.Show(row, canEdit);
	}
}
