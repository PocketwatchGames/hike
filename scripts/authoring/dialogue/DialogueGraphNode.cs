using System.Collections.Generic;
using Godot;

// One node of the flow graph: a branch, a group of choices, or the start. It is
// one box with no title bar, since a GraphNode puts its ports only on body rows:
// its first row is its head (name, marks and the branch's toggle), entered at its
// left; below it are its lines, kept between repaints so a box being typed in
// survives.
[GlobalClass]
public partial class DialogueGraphNode : GraphNode
{
	// The first child: the heading and the toggle.
	[Export] public Control head;
	// The name and the node's marks.
	[Export] public DialogueChips heading;
	// Shows or hides a branch's lines.
	[Export] public Button toggle;
	// A branch or the start, and a group of choices: the player's lines look
	// different from the speaker's.
	[Export] public StyleBox branchPanel;
	[Export] public StyleBox branchSelected;
	[Export] public StyleBox groupPanel;
	[Export] public StyleBox groupSelected;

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
	bool _shrinkQueued;

	public override void _Ready()
	{
		HideTitleBar();
	}

	// The title bar's styles are empty in the scene; its label is the engine's own,
	// made in GraphNode's constructor with no path to export, and an empty label
	// still takes a line's height.
	void HideTitleBar()
	{
		foreach (Node child in GetTitlebarHBox().GetChildren())
		{
			if (child is Control control)
			{
				control.Visible = false;
			}
		}
	}

	public void ShowKind(EDialogueNode kind)
	{
		bool group = kind == EDialogueNode.Group;
		AddThemeStyleboxOverride("panel", group ? groupPanel : branchPanel);
		AddThemeStyleboxOverride("panel_selected", group ? groupSelected : branchSelected);
	}

	// A container grows to fit and never shrinks back on its own: once at the end of
	// the frame, after what it holds got smaller.
	public void ShrinkSoon()
	{
		if (_shrinkQueued)
		{
			return;
		}
		_shrinkQueued = true;
		Callable.From(() =>
		{
			_shrinkQueued = false;
			if (IsInstanceValid(this))
			{
				ResetSize();
			}
		}).CallDeferred();
	}

	public DialogueScriptLine LineOf(DialogueRow row)
	{
		return row != null && Lines.TryGetValue(row, out Control line) ? line as DialogueScriptLine : null;
	}
}
