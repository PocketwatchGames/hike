using System.Collections.Generic;
using Godot;

// One command of a cell: which it is and a control for each of its parameters. What
// it does in plain English, or what is wrong with it, is its tooltip; a wrong one
// is coloured as an error.
[GlobalClass]
public partial class DialogueCommandRow : VBoxContainer
{
	[Export] public Button commandButton;
	[Export] public Container parameters;
	[Export] public Button upButton;
	[Export] public Button downButton;
	[Export] public Button removeButton;
	[Export] public PackedScene parameterScene;

	readonly List<DialogueParameter> _shown = new List<DialogueParameter>();
	DialogueCommandList _list;
	int _index;
	// Null when the pickers cannot hold the command; the cell's raw text can.
	CommandDraft _draft;

	public DialogueEditor Editor => _list.Editor;
	// What it does in plain English, or what is wrong with it.
	public string Said { get; private set; } = "";
	public bool IsError { get; private set; }
	// False when the command is wrong, or the pickers cannot hold it.
	public bool Fits => !IsError && _draft != null;

	public override void _Ready()
	{
		commandButton.Pressed += () => _list.PickCommand(commandButton, _index);
		upButton.Pressed += () => _list.MoveToken(_index, -1);
		downButton.Pressed += () => _list.MoveToken(_index, 1);
		removeButton.Pressed += () => _list.RemoveToken(_index);
	}

	public void Show(DialogueCommandList list, int index, string token, int count, bool canEdit)
	{
		_list = list;
		_index = index;
		_draft = CommandDraft.Read(token, list.IsCondition);
		// An authored file is picked whole, so it has nothing to fill in.
		bool isInline = _draft != null && _draft.Descriptor.Syntax != ECommandSyntax.File;
		commandButton.Text = isInline ? _draft.Descriptor.Prefix + _draft.Descriptor.Kind : token;
		commandButton.Disabled = !canEdit;
		upButton.Visible = downButton.Visible = !list.IsCondition;
		upButton.Disabled = !canEdit || index == 0;
		downButton.Disabled = !canEdit || index == count - 1;
		removeButton.Disabled = !canEdit;

		int values = isInline ? _draft.Values.Count : 0;
		DialogueWidgets.Resize(_shown, values, parameterScene, parameters);
		for (int i = 0; i < values; i++)
		{
			_shown[i].Show(this, i, _draft, canEdit);
		}

		DialogueCommand command = DialogueResolver.Read(Editor.Workspace.Index, list.Home.Document, list.Home, token, list.IsCondition, out string error);
		Said = error ?? command.Describe();
		IsError = error != null;
		TooltipText = Said;
		commandButton.TooltipText = Said;
		commandButton.SelfModulate = IsError ? Editor.settings.errorColor : Colors.White;
	}

	public void SetValue(int parameter, string value, bool typing)
	{
		_draft.Set(parameter, value);
		_list.SetToken(_index, _draft.Write(), typing ? parameter : null);
	}
}
