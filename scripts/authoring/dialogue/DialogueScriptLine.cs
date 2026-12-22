using System.Collections.Generic;
using Godot;

// One line of the script view or of a graph node: its text in a box that takes
// most of the width, with what happens as it starts on the left, what happens
// after it on the right, and a choice's destination at the far right. A choice
// with a condition is marked '?' instead of '>', and the mark's tooltip says the
// condition. The word count shows only over a limit, and problems as one mark with
// a tooltip. Briefed (a graph's choices), the text is one line cut short until
// the line is clicked or gets the caret, and is back to one line when it loses it.
[GlobalClass]
public partial class DialogueScriptLine : HBoxContainer
{
	[Export] public Control indent;
	[Export] public Label mark;
	[Export] public DialogueChips before;
	[Export] public DialogueTextBox box;
	// The text on one line, cut short, in place of the box while briefed.
	[Export] public Label brief;
	[Export] public DialogueChips after;
	[Export] public Label badge;
	[Export] public Label problem;
	[Export] public Button link;

	IDialogueLineHost _view;

	public DialogueRow Row { get; private set; }
	// Everything it was last shown from, so the view can skip one that is the same.
	public string ShownAs;
	// Called when it changes between its brief and its box, so whatever holds it
	// can shrink back.
	public System.Action Reshaped;
	// Pixels the mouse may move between press and release on the brief for it to
	// count as a click, not a drag of the node.
	[Export] public float clickSlop = 4;

	bool _briefed;
	Vector2 _pressedAt;

	public bool Briefed
	{
		get => _briefed;
		set
		{
			_briefed = value;
			ShowBrief();
		}
	}

	DialogueWorkspace Workspace => _view.Editor.Workspace;

	public override void _Ready()
	{
		box.TextChanged += ApplyTyped;
		box.FocusEntered += () => Workspace.Select(Workspace.SelectedFile, Row);
		box.FocusExited += () => Workspace?.Commit();
		box.FocusEntered += ShowBrief;
		box.FocusExited += ShowBrief;
		brief.GuiInput += OnBriefInput;
		box.GuiInput += OnBoxInput;
		link.Pressed += () => _view.Go(DialogueScript.Destination(Row));
	}

	// `grip` puts the grip glyph in a paragraph's empty mark, for a view that
	// reorders.
	public void Show(IDialogueLineHost view, DialogueScriptItem item, Color markColor, bool canEdit, bool grip = false)
	{
		DialogueEditorData settings = view.Editor.settings;
		if (_view == null)
		{
			box.Open(view.Editor, markup: true);
		}
		_view = view;
		Row = item.Row;
		indent.CustomMinimumSize = new Vector2(item.Depth * view.IndentWidth, 0);
		bool isChoice = item.Kind == EScriptItem.Choice;
		List<(string Text, Color Color, string Hint)> conditions = isChoice ? view.Editor.Marks.Condition(Row) : new List<(string, Color, string)>();
		if (conditions.Count > 0)
		{
			bool broken = conditions.Exists(c => c.Color == settings.errorColor);
			mark.Text = settings.conditionGlyph;
			mark.SelfModulate = broken ? settings.errorColor : settings.conditionColor;
			mark.TooltipText = settings.choiceHint + "\n" + string.Join("\n", conditions.ConvertAll(c => c.Hint));
		}
		else
		{
			mark.Text = isChoice ? settings.choiceGlyph : grip ? settings.gripGlyph : "";
			mark.SelfModulate = isChoice ? markColor : settings.quietColor;
			mark.TooltipText = isChoice ? settings.choiceHint : "";
		}
		if (grip)
		{
			mark.TooltipText += (mark.TooltipText.Length > 0 ? "\n" : "") + settings.gripHint;
		}
		mark.MouseDefaultCursorShape = grip ? CursorShape.Move : CursorShape.Arrow;
		DialogueWidgets.Show(box, Row.Text);
		box.Editable = canEdit;
		brief.Text = Row.Text;
		brief.TooltipText = Row.Text;

		int words = TextMarkup.CountWords(Row.Text);
		ELineLength length = settings.Limits.Judge(words);
		badge.Visible = length != ELineLength.Fits;
		badge.Text = words.ToString();
		badge.SelfModulate = settings.ColorOf(length);
		badge.TooltipText = string.Format(settings.wordsHint, words);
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
		bool nowhere = !ends && DialogueScript.Destination(Row) == null;
		link.Text = ends ? settings.endsGlyph : string.Format(settings.gotoFormat, Row.Goto);
		link.TooltipText = ends ? settings.endsHint : nowhere ? string.Format(settings.brokenGotoHint, Row.Goto) : settings.gotoHint;
		link.Disabled = ends || nowhere;
		link.SelfModulate = nowhere ? settings.errorColor : Colors.White;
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
			problem.Text = settings.problemGlyph;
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
		box.Visible = true;
		box.GrabFocus();
		box.SetCaretLine(0);
		box.SetCaretColumn(0);
	}

	// The box while it has the caret, else the brief.
	void ShowBrief()
	{
		bool shown = _briefed && !box.HasFocus();
		if (brief.Visible == shown && box.Visible == !shown)
		{
			return;
		}
		brief.Visible = shown;
		box.Visible = !shown;
		Reshaped?.Invoke();
	}

	// A click puts the caret at the end of the text. The press passes on, so the
	// node can still be dragged by its lines.
	void OnBriefInput(InputEvent input)
	{
		if (input is not InputEventMouseButton { ButtonIndex: MouseButton.Left } button)
		{
			return;
		}
		if (button.Pressed)
		{
			_pressedAt = button.GlobalPosition;
		}
		else if (button.GlobalPosition.DistanceTo(_pressedAt) <= clickSlop)
		{
			box.Visible = true;
			box.GrabFocus();
			int last = box.GetLineCount() - 1;
			box.SetCaretLine(last);
			box.SetCaretColumn(box.GetLine(last).Length);
		}
	}

	void OnBoxInput(InputEvent input)
	{
		if (input is not InputEventKey { Pressed: true } key)
		{
			return;
		}
		if (key.AltPressed && !key.IsCommandOrControlPressed() && !key.ShiftPressed && key.Keycode is Key.Up or Key.Down)
		{
			if (_view.Move(this, key.Keycode == Key.Up ? -1 : 1))
			{
				box.AcceptEvent();
			}
			return;
		}
		if (!key.IsCommandOrControlPressed() || key.AltPressed)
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
