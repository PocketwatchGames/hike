// One part of the dialogue editor's screen. Every view shows the same
// DialogueWorkspace and changes it only through its Edit, Type and other methods,
// so what one view does the rest repaint.
public interface IDialogueView
{
	// Called once, when the workspace has been read.
	void Open(DialogueEditor editor);

	// Shows the workspace as it is now. Called at most once a frame, after any edit
	// or change of selection. A control the writer is typing in must keep its text
	// and caret unless the text under it really changed.
	void Repaint();
}
