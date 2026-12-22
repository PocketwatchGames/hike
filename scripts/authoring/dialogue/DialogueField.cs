using System;
using System.Collections.Generic;
using Godot;

// One column of the selected row as a text box. The box edits the row that holds
// the value, which for a branch's or a character's columns may be another one; the
// hint says which.
[GlobalClass]
public partial class DialogueField : VBoxContainer
{
	[Export] public EDialogueColumn column;
	[Export] public string title = "";
	[Export] public Label titleLabel;
	[Export] public Label hintLabel;
	// Exactly one of these is set: `area` for long text.
	[Export] public LineEdit line;
	[Export] public TextEdit area;
	[Export] public Button pickButton;
	// No title or hint above the box: the title is its placeholder and the hint its
	// tooltip.
	[Export] public bool compact;

	// The names the column can hold for a row; null for no pick button.
	public Func<DialogueRow, IReadOnlyList<DialogueName>> Choices;
	// Set for a value that moves other rows with it, such as a branch's name. It is
	// then applied when the box is left, not at each key. Returns why not, or null.
	public Func<DialogueRow, string, string> Apply;

	DialogueEditor _editor;
	// The selected row, and the one whose cell the box holds.
	DialogueRow _row;
	DialogueRow _home;
	// The cell's value when the box last showed it.
	string _shown;

	Control Box => line != null ? line : area;
	string Typed => DialogueText.Clean(line != null ? line.Text : area.Text);
	string EditName => $"Edit {title.ToLowerInvariant()}";

	public override void _Ready()
	{
		titleLabel.Text = title;
		if (compact)
		{
			((Control)titleLabel.GetParent()).Visible = false;
			if (line != null)
			{
				line.PlaceholderText = title;
			}
		}
		if (line != null)
		{
			line.TextChanged += _ =>
			{
				DialogueWidgets.PlainPunctuation(line);
				OnTyped();
			};
			line.TextSubmitted += _ => OnLeft();
		}
		else
		{
			area.TextChanged += OnTyped;
		}
		Box.FocusExited += OnLeft;
		pickButton.Pressed += OnPickPressed;
	}

	public void Open(DialogueEditor editor)
	{
		_editor = editor;
		if (area is DialogueTextBox box)
		{
			box.Open(editor, markup: column == EDialogueColumn.Text);
		}
	}

	public void Show(DialogueRow row, bool canEdit)
	{
		bool moved = row != _row;
		// A value deleted while typing would otherwise move the box to another row.
		if (moved || !Box.HasFocus() || _home?.Document == null)
		{
			_row = row;
			_home = row == null ? null : DialogueFields.Home(row, column);
		}
		// Something typed and not applied yet stays, unless the cell changed under it.
		if (Apply == null || moved || !Box.HasFocus() || _shown != ValueOf(_home))
		{
			ShowValue();
		}
		if (line != null)
		{
			line.Editable = canEdit;
		}
		else
		{
			area.Editable = canEdit;
		}
		pickButton.Visible = Choices != null;
		pickButton.Disabled = !canEdit;
		hintLabel.Text = HintFor(_row, _home, column);
		hintLabel.SelfModulate = _editor.settings.quietColor;
		if (compact)
		{
			Box.TooltipText = hintLabel.Text.Length > 0 ? $"{title}, {hintLabel.Text}" : title;
		}
	}

	public static string HintFor(DialogueRow row, DialogueRow home, EDialogueColumn column)
	{
		return row == null ? ""
			: !DialogueFields.IsUsed(row, column) ? "not used on this kind of row"
			: home != row ? $"on line {home.Line}"
			: "";
	}

	string ValueOf(DialogueRow row)
	{
		return row?[column] ?? "";
	}

	void ShowValue()
	{
		_shown = ValueOf(_home);
		if (line != null)
		{
			DialogueWidgets.Show(line, _shown);
		}
		else
		{
			DialogueWidgets.Show(area, _shown);
		}
	}

	void OnTyped()
	{
		string value = Typed;
		if (Apply == null && _home?.Document != null && _home[column] != value)
		{
			DialogueRow home = _home;
			_editor.Workspace.Type(EditName, _editor.Workspace.SelectedFile, (home, column), () => home[column] = value);
		}
	}

	void OnLeft()
	{
		if (Apply != null)
		{
			ApplyTyped();
		}
		else
		{
			_editor?.Workspace?.Commit();
		}
	}

	// Applies what has been typed, for a box that waits until it is left.
	public void ApplyTyped()
	{
		if (Apply == null || _home?.Document == null || !line.Editable || Typed == _home[column])
		{
			return;
		}
		string why = Apply(_home, Typed);
		ShowValue();
		if (why != null)
		{
			_editor.Say(why, isProblem: true);
		}
	}

	void OnPickPressed()
	{
		DialogueRow home = _home;
		_editor.picker.Open(pickButton, Choices(home), allowNone: Apply == null, name =>
		{
			string value = name?.Text ?? "";
			if (Apply != null)
			{
				line.Text = value;
				ApplyTyped();
			}
			else
			{
				_editor.Workspace.Edit(EditName, _editor.Workspace.SelectedFile, () => home[column] = value);
			}
		});
	}
}
