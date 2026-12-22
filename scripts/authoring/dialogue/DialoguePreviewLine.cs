using Godot;

// One row of what the preview has played: a branch starting, a paragraph as the
// player reads it, the choice they picked, an action that would run, or the
// end. A mark at the left says which.
[GlobalClass]
public partial class DialoguePreviewLine : HBoxContainer
{
	[Export] public Label mark;
	[Export] public RichTextLabel text;

	// The row it was written on, when it has one. Clicking selects it.
	public DialogueRow Row { get; private set; }
	public System.Action<DialogueRow> onClicked;

	public override void _Ready()
	{
		GuiInput += OnInput;
	}

	// `bbcode` is drawn as it is; plain text must be escaped by the caller.
	public void Show(string markText, Color markColor, string bbcode, Color color, string hint, DialogueRow row)
	{
		Row = row;
		mark.Text = markText;
		mark.SelfModulate = markColor;
		text.Text = bbcode;
		text.SelfModulate = color;
		TooltipText = hint ?? "";
		text.TooltipText = TooltipText;
		mark.TooltipText = TooltipText;
		MouseDefaultCursorShape = row != null ? CursorShape.PointingHand : CursorShape.Arrow;
	}

	void OnInput(InputEvent input)
	{
		if (Row != null && input is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
		{
			onClicked?.Invoke(Row);
			AcceptEvent();
		}
	}
}
