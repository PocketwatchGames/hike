using System.Collections.Generic;
using Godot;

// One line of the script view: its text in a box that takes most of the width,
// with what happens as it starts on the left, what happens after it on the right,
// and a choice's destination at the far right. A choice with a condition is marked
// '?' instead of '>', and the mark's tooltip says the condition. The word count
// shows only over a limit, and problems as one mark with a tooltip.
[GlobalClass]
public partial class DialogueScriptLine : HBoxContainer
{
	[Export] public Control indent;
	[Export] public Label mark;
	[Export] public DialogueChips before;
	[Export] public DialogueTextBox box;
	[Export] public DialogueChips after;
	[Export] public Label badge;
	[Export] public Label problem;
	[Export] public Button link;

	DialogueScriptView _view;

	public DialogueRow Row { get; private set; }
	// Everything it was last shown from, so the view can skip one that is the same.
	public string ShownAs;

	DialogueWorkspace Workspace => _view.Editor.Workspace;

	public override void _Ready()
	{
		box.TextChanged += ApplyTyped;
		box.FocusEntered += () => Workspace.Select(Workspace.SelectedFile, Row);
		box.FocusExited += () => Workspace?.Commit();
		box.GuiInput += OnBoxInput;
		link.Pressed += () => _view.Go(DialogueScript.Destination(Row));
	}

	public void Show(DialogueScriptView view, DialogueScriptItem item, Color markColor, bool canEdit)
	{
		if (_view == null)
		{
			box.Open(view.Editor, markup: true);
		}
		_view = view;
		Row = item.Row;
		indent.CustomMinimumSize = new Vector2(item.Depth * view.indentWidth, 0);
		bool isChoice = item.Kind == EScriptItem.Choice;
		List<(string Text, Color Color, string Hint)> conditions = isChoice ? view.ConditionMarks(Row) : new List<(string, Color, string)>();
		if (conditions.Count > 0)
		{
			bool broken = conditions.Exists(c => c.Color == view.Editor.settings.errorColor);
			mark.Text = view.conditionGlyph;
			mark.SelfModulate = broken ? view.Editor.settings.errorColor : view.conditionColor;
			mark.TooltipText = view.choiceHint + "\n" + string.Join("\n", conditions.ConvertAll(c => c.Hint));
		}
		else
		{
			mark.Text = isChoice ? view.choiceGlyph : "";
			mark.SelfModulate = markColor;
			mark.TooltipText = isChoice ? view.choiceHint : "";
		}
		DialogueWidgets.Show(box, Row.Text);
		box.Editable = canEdit;

		DialogueEditorData settings = view.Editor.settings;
		int words = TextMarkup.CountWords(Row.Text);
		ELineLength length = view.Limits.Judge(words);
		badge.Visible = length != ELineLength.Fits;
		badge.Text = words.ToString();
		badge.SelfModulate = settings.ColorOf(length);
		badge.TooltipText = string.Format(view.wordsHint, words);
		if (length == ELineLength.Fits)
		{
			box.RemoveThemeColorOverride("background_color");
		}
		else
		{
			Color tint = settings.ColorOf(length);
			tint.A = settings.overLimitTint;
			box.AddThemeColorOverride("background_color", tint);
		}

		link.Visible = isChoice;
		bool ends = Row.Goto.Length == 0;
		link.Text = ends ? view.endsGlyph : string.Format(view.gotoFormat, Row.Goto);
		link.TooltipText = ends ? view.endsHint : view.gotoHint;
		link.Disabled = DialogueScript.Destination(Row) == null;
	}

	public void ShowMarks(List<(string, Color, string)> left, List<(string, Color, string)> right, List<DialogueProblem> problems)
	{
		before.Show(left);
		after.Show(right);
		problem.Visible = problems.Count > 0;
		if (problems.Count > 0)
		{
			DialogueEditorData settings = _view.Editor.settings;
			bool error = problems.Exists(p => p.IsError);
			problem.Text = _view.problemGlyph;
			problem.SelfModulate = error ? settings.errorColor : settings.warningColor;
			problem.TooltipText = string.Join("\n", problems.ConvertAll(p => p.Message));
		}
	}

	// Puts what is typed in the row now, rather than when the box gets round to it
	// at the end of the frame.
	public void ApplyTyped()
	{
		string value = DialogueText.Clean(box.Text);
		if (Row?.Document != null && Row.Text != value && box.Editable)
		{
			DialogueRow row = Row;
			Workspace.Type("Edit text", Workspace.SelectedFile, (row, EDialogueColumn.Text), () => row.Text = value);
		}
	}

	// The caret's place in the row's text.
	public int CaretInCell()
	{
		var before = new List<string>();
		int line = box.GetCaretLine();
		for (int i = 0; i < line; i++)
		{
			before.Add(box.GetLine(i));
		}
		before.Add(box.GetLine(line).Substring(0, box.GetCaretColumn()));
		return DialogueText.Clean(string.Join("\n", before)).Length;
	}

	public void FocusStart()
	{
		box.GrabFocus();
		box.SetCaretLine(0);
		box.SetCaretColumn(0);
	}

	void OnBoxInput(InputEvent input)
	{
		if (input is not InputEventKey { Pressed: true } key || !key.IsCommandOrControlPressed() || key.AltPressed)
		{
			return;
		}
		if (key.Keycode is Key.Enter or Key.KpEnter)
		{
			if (key.ShiftPressed)
			{
				_view.AddAfter(this);
			}
			else
			{
				_view.Split(this);
			}
		}
		else if (key.Keycode == Key.Delete && key.ShiftPressed)
		{
			_view.Delete(Row);
		}
		else
		{
			return;
		}
		box.AcceptEvent();
	}
}
