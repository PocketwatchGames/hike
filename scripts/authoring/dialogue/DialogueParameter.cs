using System.Collections.Generic;
using Godot;

// One value of a command: a box to type in, a button offering the names it can be,
// or both.
[GlobalClass]
public partial class DialogueParameter : HBoxContainer
{
	[Export] public LineEdit box;
	[Export] public Button pickButton;
	[Export] public string pickLabel = "...";

	DialogueCommandRow _row;
	int _index;
	CommandDraft _draft;

	CommandParameter Parameter => _draft.Descriptor.Parameters[_index];

	public override void _Ready()
	{
		box.TextChanged += text => _row.SetValue(_index, text, typing: true);
		box.TextSubmitted += _ => _row.Editor.Workspace.Commit();
		box.FocusExited += () => _row.Editor.Workspace.Commit();
		pickButton.Pressed += OnPickPressed;
	}

	public void Show(DialogueCommandRow row, int index, CommandDraft draft, bool canEdit)
	{
		_row = row;
		_index = index;
		_draft = draft;
		string value = draft.Values[index];
		bool isOperator = Parameter.Type == ECommandParameter.Operator;
		box.Visible = !isOperator;
		SizeFlagsHorizontal = isOperator ? SizeFlags.Fill : SizeFlags.ExpandFill;
		DialogueWidgets.Show(box, value);
		// A command ends at the first value left out.
		box.Editable = canEdit && (index == 0 || draft.Descriptor.Syntax != ECommandSyntax.Words || draft.Values[index - 1].Length > 0);
		box.PlaceholderText = Parameter.Optional ? $"{Parameter.Name} (optional)" : Parameter.Name;
		box.TooltipText = Parameter.Name;
		pickButton.Visible = isOperator || HasChoices(Parameter.Type);
		pickButton.Text = isOperator ? value : pickLabel;
		pickButton.Disabled = isOperator ? !canEdit : !box.Editable;
	}

	// The rest are numbers, or names only the map or the speaker's species knows.
	static bool HasChoices(ECommandParameter type)
	{
		return type is not (ECommandParameter.Number or ECommandParameter.Percent or ECommandParameter.Placement or ECommandParameter.BehaviorNode);
	}

	void OnPickPressed()
	{
		DialogueWorkspace workspace = _row.Editor.Workspace;
		IReadOnlyList<DialogueName> choices = Parameter.Type switch
		{
			ECommandParameter.Operator => new List<string>(_draft.Operators).ConvertAll(o => new DialogueName(o)),
			ECommandParameter.Value => new[] { new DialogueName("true"), new DialogueName("false") },
			_ => workspace.Names(workspace.SelectedFile, Parameter.Type),
		};
		_row.Editor.picker.Open(pickButton, choices, Parameter.Optional, name => _row.SetValue(_index, name?.Text ?? "", typing: false));
	}
}
