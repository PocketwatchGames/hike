using System.Collections.Generic;
using Godot;

// One node of the flow graph: a branch, a group of choices, or the start. Its
// name and marks are one label in the title bar, so they share a baseline; its
// lines are its children, one port each, kept between repaints so a box being
// typed in survives.
[GlobalClass]
public partial class DialogueGraphNode : GraphNode
{
	// The name and the node's marks. Moved into the title bar when it is made.
	[Export] public DialogueChips heading;
	// Shows or hides the lines. Moved into the title bar after the heading.
	[Export] public Button toggle;
	// The only child while the lines are hidden, so the node still has a port each
	// side for its links.
	[Export] public Control stub;

	const float TitleStretch = 1000;

	public DialogueNode Node;
	// By row: DialogueScriptLines, or DialogueScriptHeadings for the start's openings.
	public readonly Dictionary<DialogueRow, Control> Lines = new Dictionary<DialogueRow, Control>();
	// In the order they are shown.
	public readonly List<Control> Ordered = new List<Control>();
	// What its slots were last set from.
	public string SlotsShownAs;
	public bool Expanded;
	// Its key in the view: the layout key, or one made up for a duplicate.
	public string Key;

	public override void _Ready()
	{
		heading.Reparent(GetTitlebarHBox(), keepGlobalTransform: false);
		heading.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		// The bar's own title label is empty but expands too; this keeps the
		// heading at the left instead of sharing the bar with it.
		heading.SizeFlagsStretchRatio = TitleStretch;
		toggle.Reparent(GetTitlebarHBox(), keepGlobalTransform: false);
	}

	public override void _ExitTree()
	{
		// Out of the tree while the lines show.
		if (stub.GetParent() == null)
		{
			stub.QueueFree();
		}
	}

	// The stub as the only child, or out of the way of the lines.
	public void ShowStub(bool shown)
	{
		if (shown && stub.GetParent() == null)
		{
			AddChild(stub);
			MoveChild(stub, 0);
		}
		else if (!shown && stub.GetParent() == this)
		{
			RemoveChild(stub);
		}
	}

	public DialogueScriptLine LineOf(DialogueRow row)
	{
		return row != null && Lines.TryGetValue(row, out Control line) ? line as DialogueScriptLine : null;
	}
}
