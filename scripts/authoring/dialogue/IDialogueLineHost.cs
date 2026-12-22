// A view that shows rows as DialogueScriptLines: the script view and the graph.
// A line asks it for what its keys and links do.
public interface IDialogueLineHost
{
	DialogueEditor Editor { get; }

	// Pixels per step in.
	int IndentWidth { get; }

	// Selects a row and gives its box the caret.
	void Go(DialogueRow row);

	// Ctrl+Enter, Ctrl+Shift+Enter, Ctrl+Shift+Delete.
	void Split(DialogueScriptLine line);
	void AddAfter(DialogueScriptLine line);
	void Delete(DialogueRow row);

	// Alt+Up and Alt+Down: -1 or +1 among the line's branch or group. False leaves
	// the key to the box, in a view that does not reorder.
	bool Move(DialogueScriptLine line, int by);
}
