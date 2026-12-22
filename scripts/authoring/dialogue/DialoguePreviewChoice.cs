using Godot;

// One choice of the chooser the preview is at: a button when the player would
// see it, and otherwise a dimmed one with why it is hidden beside it.
[GlobalClass]
public partial class DialoguePreviewChoice : HBoxContainer
{
	[Export] public Button button;
	// The condition that failed, or the comprehension score against the roll.
	[Export] public Label reason;

	public ConversationChoice Choice { get; private set; }
	public DialogueRow Row { get; private set; }

	public void Show(ConversationChoice choice, DialogueRow row, string label, bool canPick, string reasonText, Color reasonColor, string hint)
	{
		Choice = choice;
		Row = row;
		button.Text = label;
		button.Disabled = !canPick;
		button.TooltipText = hint ?? "";
		reason.Text = reasonText ?? "";
		reason.Visible = !string.IsNullOrEmpty(reasonText);
		reason.SelfModulate = reasonColor;
		reason.TooltipText = hint ?? "";
	}
}
