using System.Collections.Generic;
using Godot;

// A condition or action cell as a list of commands with pickers, and the same cell
// as raw text behind a toggle. The raw text opens by itself, and stays open, while
// a command in it is wrong or one the pickers cannot hold, so a broken cell can
// always be reached. The cell's text is the only copy: the pickers read it and
// write it. The on-start list leaves out the grunt, which is a flag.
[GlobalClass]
public partial class DialogueCommandList : VBoxContainer
{
	[Export] public EDialogueColumn column;
	[Export] public string title = "";
	[Export] public Label titleLabel;
	[Export] public Label hintLabel;
	[Export] public Button addButton;
	[Export] public Container rows;
	[Export] public LineEdit raw;
	[Export] public Button textButton;
	[Export] public PackedScene rowScene;

	readonly List<DialogueCommandRow> _shown = new List<DialogueCommandRow>();
	DialogueRow _row;
	// Every command in the cell, and the places in it of those shown as rows.
	List<string> _all = new List<string>();
	readonly List<int> _listed = new List<int>();

	// A condition cell holds one condition, an action cell any number of actions.
	public bool IsCondition => column == EDialogueColumn.Condition;
	public DialogueEditor Editor { get; private set; }
	// The row whose cell this edits.
	public DialogueRow Home { get; private set; }

	string EditName => $"Edit {title.ToLowerInvariant()}";

	public override void _Ready()
	{
		titleLabel.Text = title;
		addButton.Pressed += () => PickCommand(addButton, _listed.Count);
		textButton.Toggled += on => raw.Visible = on;
		raw.TextChanged += OnRawTyped;
		raw.TextSubmitted += _ => Editor.Workspace.Commit();
		raw.FocusExited += () => Editor?.Workspace?.Commit();
	}

	public void Open(DialogueEditor editor)
	{
		Editor = editor;
	}

	public void Show(DialogueRow row, bool canEdit)
	{
		// As in DialogueField: emptying the cell must not move it to another row.
		if (row != _row || !raw.HasFocus() || Home?.Document == null)
		{
			if (row != _row)
			{
				textButton.ButtonPressed = false;
			}
			_row = row;
			Home = row == null ? null : DialogueFields.Home(row, column);
		}
		string cell = Home?[column] ?? "";
		DialogueWidgets.Show(raw, cell);
		raw.Editable = canEdit;
		_all = ActionCommand.SplitCell(cell);
		_listed.Clear();
		string hidden = column == EDialogueColumn.OnStart ? Editor.settings.vocalizeCommand : null;
		for (int i = 0; i < _all.Count; i++)
		{
			if (_all[i] != hidden)
			{
				_listed.Add(i);
			}
		}
		addButton.Disabled = !canEdit || (IsCondition && _all.Count > 0);
		DialogueWidgets.Resize(_shown, _listed.Count, rowScene, rows);
		bool broken = false;
		for (int i = 0; i < _listed.Count; i++)
		{
			_shown[i].Show(this, i, _all[_listed[i]], _listed.Count, canEdit);
			broken |= !_shown[i].Fits;
		}
		if (broken)
		{
			textButton.ButtonPressed = true;
		}
		textButton.Disabled = broken;
		textButton.TooltipText = broken ? "Open because a command here is wrong or can only be written as text" : "Edit as text";
		raw.Visible = textButton.ButtonPressed;
		hintLabel.Text = DialogueField.HintFor(row, Home, column);
		hintLabel.SelfModulate = Editor.settings.quietColor;
	}

	void OnRawTyped(string text)
	{
		string value = DialogueText.Clean(text);
		if (Home?.Document != null && Home[column] != value)
		{
			DialogueRow home = Home;
			Editor.Workspace.Type(EditName, Editor.Workspace.SelectedFile, (home, column), () => home[column] = value);
		}
	}

	// ---- Called by the rows ----------------------------------------------------------

	// `typingInto` is the parameter being typed in, or null for a whole change.
	public void SetToken(int index, string token, int? typingInto = null)
	{
		if (_all[_listed[index]] != token)
		{
			_all[_listed[index]] = token;
			Write(typingInto == null ? null : (Home, column, index, typingInto));
		}
	}

	public void MoveToken(int index, int by)
	{
		int from = _listed[index];
		int to = _listed[index + by];
		(_all[from], _all[to]) = (_all[to], _all[from]);
		Write();
	}

	public void RemoveToken(int index)
	{
		_all.RemoveAt(_listed[index]);
		Write();
	}

	void Write(object typingInto = null)
	{
		DialogueRow home = Home;
		string cell = ActionCommand.JoinCell(_all);
		DialogueFile file = Editor.Workspace.SelectedFile;
		if (typingInto != null)
		{
			Editor.Workspace.Type(EditName, file, typingInto, () => home[column] = cell);
		}
		else
		{
			Editor.Workspace.Edit(EditName, file, () => home[column] = cell);
		}
	}

	// Offers every command and every authored file for the one at `index`; one past
	// the end is added.
	public void PickCommand(Button under, int index)
	{
		var drafts = new Dictionary<DialogueName, CommandDraft>();
		foreach (CommandDescriptor descriptor in IsCondition ? CommandRegistry.Conditions : CommandRegistry.Actions)
		{
			if (descriptor.Prefix != null)
			{
				drafts.Add(new DialogueName(descriptor.Form, descriptor.Template), CommandDraft.New(descriptor));
			}
		}
		ECommandParameter files = IsCondition ? ECommandParameter.ConditionFile : ECommandParameter.ActionFile;
		foreach (DialogueName file in Editor.Workspace.Names(Editor.Workspace.SelectedFile, files))
		{
			drafts.Add(file, CommandDraft.File(file.Text, IsCondition));
		}
		Editor.picker.Open(under, new List<DialogueName>(drafts.Keys), allowNone: false, name =>
		{
			string token = drafts[name].Write();
			if (index < _listed.Count)
			{
				SetToken(index, token);
			}
			else
			{
				_all.Add(token);
				Write();
			}
		});
	}
}
