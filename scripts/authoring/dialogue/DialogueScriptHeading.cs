using System.Collections.Generic;
using Godot;

// A heading in the script view (a branch, a group of choices, an opening, or a
// part of the script), or an opening in the graph. Clicking one selects its row.
[GlobalClass]
public partial class DialogueScriptHeading : HBoxContainer
{
	[Export] public Control indent;
	[Export] public DialogueChips chips;

	IDialogueLineHost _view;

	// Null for a part of the script.
	public DialogueRow Row { get; private set; }

	public override void _Ready()
	{
		GuiInput += OnInput;
	}

	public void Show(IDialogueLineHost view, DialogueScriptItem item, string text, Color color, List<(string Text, Color Color, string Hint)> shown)
	{
		_view = view;
		Row = item.Row;
		indent.CustomMinimumSize = new Vector2(item.Depth * view.IndentWidth, 0);
		// The name is drawn in the same label as its marks, so they share a baseline.
		var all = new List<(string Text, Color Color, string Hint)> { (text, color, "") };
		all.AddRange(shown);
		chips.Show(all);
		MouseDefaultCursorShape = Row != null ? CursorShape.PointingHand : CursorShape.Arrow;
	}

	void OnInput(InputEvent input)
	{
		if (Row != null && input is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
		{
			_view.Go(Row);
			AcceptEvent();
		}
	}
}
