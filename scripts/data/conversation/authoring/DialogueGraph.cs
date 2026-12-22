using System;
using System.Collections.Generic;

public enum EDialogueNode
{
	// Where the conversation opens: one port per opening.
	Start,
	// One NPC turn: its paragraphs, then one exit to a group.
	Branch,
	// The player's choices, each with its own way out.
	Group,
}

// One node of a character's flow graph.
public sealed class DialogueNode
{
	public EDialogueNode Kind;
	// A branch's or group's name; empty for the start.
	public string Name = "";
	// Its place in DialogueLayout. Null for a second branch of the same name, which
	// is an error and is never kept in the layout.
	public string LayoutKey;
	// The row it is selected by: the row that declares a branch, a group's first
	// choice, or the start's first opening.
	public DialogueRow Head;
	// What it shows, one line and one port each: a branch's paragraphs, a group's
	// choices, the start's openings.
	public readonly List<DialogueRow> Rows = new List<DialogueRow>();
}

// Where an opening leads: an `entry` row, or (for a character with none) a branch
// that opens by its own condition, which is changed on the branch and not here.
public sealed class DialogueOpening
{
	public DialogueRow Row;
	public string Branch;
	// Its condition as written; empty for the fallback, which opens when no other does.
	public string Condition;
	public bool IsEntry;
}

// What one row's goto says, drawn as a link.
public sealed class DialogueLink
{
	public DialogueNode From;
	// Which of From's lines the link leaves from: a branch's last paragraph, a
	// choice, an opening.
	public int Line;
	// The row whose cell names the destination. For an opening that is a branch's
	// own, the branch's row, and it is not edited through the link.
	public DialogueRow Row;
	public string Target;
	// Null when nothing has that name.
	public DialogueNode To;
}

// A character's rows as the flow graph shows them: a start node wired to the
// branches the conversation opens on, each branch wired to the group of choices
// it ends on, and each choice to the branch it leads to. Shop lines and rows that
// belong nowhere are not in it; the script view has them.
public sealed class DialogueGraph
{
	public const string StartLayoutKey = "start";

	public readonly List<DialogueNode> Nodes = new List<DialogueNode>();
	public readonly List<DialogueLink> Links = new List<DialogueLink>();
	// By the start's rows.
	public readonly List<DialogueOpening> Openings = new List<DialogueOpening>();
	// Null when nothing opens the conversation (a character who only trades).
	public DialogueNode Start;

	public static DialogueGraph Of(DialogueDocument document)
	{
		var graph = new DialogueGraph();
		var branches = new Dictionary<string, DialogueNode>(StringComparer.Ordinal);
		var groups = new Dictionary<string, DialogueNode>(StringComparer.Ordinal);
		var entries = new List<DialogueRow>();
		foreach (DialogueScriptItem item in DialogueScript.Of(document))
		{
			switch (item.Kind)
			{
				case EScriptItem.Opening:
					entries.Add(item.Row);
					break;
				case EScriptItem.Branch:
				{
					var node = new DialogueNode { Kind = EDialogueNode.Branch, Name = item.Name, Head = item.Row };
					if (branches.TryAdd(item.Name, node))
					{
						node.LayoutKey = DialogueLayout.Branch(item.Name);
					}
					graph.Nodes.Add(node);
					break;
				}
				case EScriptItem.Paragraph:
					graph.Nodes[^1].Rows.Add(item.Row);
					break;
				case EScriptItem.Group:
				{
					var node = new DialogueNode { Kind = EDialogueNode.Group, Name = item.Name, Head = item.Row, LayoutKey = DialogueLayout.Group(item.Name) };
					groups.Add(item.Name, node);
					graph.Nodes.Add(node);
					break;
				}
				case EScriptItem.Choice:
					groups[item.Name].Rows.Add(item.Row);
					break;
			}
		}

		// The openings, as DialogueBuilder finds them.
		if (entries.Count > 0)
		{
			entries.ForEach(row => graph.Openings.Add(new DialogueOpening { Row = row, Branch = row.Goto, Condition = row.Condition, IsEntry = true }));
		}
		else
		{
			foreach (DialogueNode branch in graph.Nodes)
			{
				if (branch.Kind != EDialogueNode.Branch || branch.LayoutKey == null)
				{
					continue;
				}
				string condition = DialogueFields.Home(branch.Head, EDialogueColumn.Condition).Condition;
				graph.Openings.Add(new DialogueOpening { Row = branch.Head, Branch = branch.Name, Condition = condition });
				if (condition.Length == 0)
				{
					break;
				}
			}
		}
		if (graph.Openings.Count > 0)
		{
			graph.Start = new DialogueNode { Kind = EDialogueNode.Start, LayoutKey = StartLayoutKey, Head = graph.Openings[0].Row };
			graph.Openings.ForEach(o => graph.Start.Rows.Add(o.Row));
			graph.Nodes.Insert(0, graph.Start);
			for (int i = 0; i < graph.Openings.Count; i++)
			{
				graph.Link(graph.Start, i, graph.Openings[i].Row, graph.Openings[i].Branch, branches);
			}
		}

		foreach (DialogueNode node in graph.Nodes)
		{
			if (node.Kind == EDialogueNode.Branch && node.Rows.Count > 0)
			{
				DialogueRow home = DialogueFields.Home(node.Head, EDialogueColumn.Goto);
				graph.Link(node, node.Rows.Count - 1, home, home.Goto, groups);
			}
			else if (node.Kind == EDialogueNode.Group)
			{
				for (int i = 0; i < node.Rows.Count; i++)
				{
					graph.Link(node, i, node.Rows[i], node.Rows[i].Goto, branches);
				}
			}
		}
		return graph;
	}

	void Link(DialogueNode from, int line, DialogueRow row, string target, Dictionary<string, DialogueNode> named)
	{
		if (target.Length == 0)
		{
			return;
		}
		named.TryGetValue(target, out DialogueNode to);
		Links.Add(new DialogueLink { From = from, Line = line, Row = row, Target = target, To = to });
	}

	// The node a row is a line of, or null.
	public DialogueNode NodeOf(DialogueRow row)
	{
		foreach (DialogueNode node in Nodes)
		{
			if (node.Kind != EDialogueNode.Start && node.Rows.Contains(row))
			{
				return node;
			}
		}
		return Start != null && Start.Rows.Contains(row) ? Start : null;
	}

	public DialogueNode Find(string layoutKey)
	{
		return Nodes.Find(n => n.LayoutKey == layoutKey);
	}

	// ---- Placing nodes ---------------------------------------------------------------

	// Where every node goes: the layout's place for each it has one for, and a place
	// worked out for the rest. Unplaced nodes are put in columns by how far they are
	// from the start, each beside the node that first leads to it. When the layout
	// already places some, the rest go to the right of them, so nothing is covered.
	// `size` is a node's width and height in pixels.
	public Dictionary<DialogueNode, (int X, int Y)> Place(DialogueLayout layout, Func<DialogueNode, (int W, int H)> size, int gapX, int gapY)
	{
		var placed = new Dictionary<DialogueNode, (int X, int Y)>();
		int pinnedRight = int.MinValue;
		int pinnedTop = int.MaxValue;
		foreach (DialogueNode node in Nodes)
		{
			if (node.LayoutKey != null && layout.TryGet(node.LayoutKey, out (int X, int Y) at))
			{
				placed[node] = at;
				pinnedRight = Math.Max(pinnedRight, at.X + size(node).W);
				pinnedTop = Math.Min(pinnedTop, at.Y);
			}
		}
		if (placed.Count == Nodes.Count)
		{
			return placed;
		}
		Dictionary<DialogueNode, (int Column, int Y)> auto = Arrange(size, gapY);
		var columnX = new List<int>();
		var widths = new List<int>();
		foreach ((DialogueNode node, (int column, int _)) in auto)
		{
			while (widths.Count <= column)
			{
				widths.Add(0);
			}
			widths[column] = Math.Max(widths[column], size(node).W);
		}
		int x = placed.Count > 0 ? pinnedRight + gapX : 0;
		foreach (int width in widths)
		{
			columnX.Add(x);
			x += width + gapX;
		}
		if (placed.Count == 0)
		{
			foreach ((DialogueNode node, (int column, int y)) in auto)
			{
				placed[node] = (columnX[column], y);
			}
			return placed;
		}
		// Beside what the writer has placed: the new nodes in one column, in the
		// order the arrangement reads.
		int top = pinnedTop;
		var order = new List<DialogueNode>(auto.Keys);
		order.Sort((a, b) => auto[a].Column != auto[b].Column ? auto[a].Column.CompareTo(auto[b].Column) : auto[a].Y.CompareTo(auto[b].Y));
		foreach (DialogueNode node in order)
		{
			if (!placed.ContainsKey(node))
			{
				placed[node] = (pinnedRight + gapX, top);
				top += size(node).H + gapY;
			}
		}
		return placed;
	}

	// Every node's column and height: the start first, then each branch nothing
	// leads to in file order, then anything left (a group nothing leads to). Each
	// node follows the one that first leads to it, a column on and no higher.
	Dictionary<DialogueNode, (int Column, int Y)> Arrange(Func<DialogueNode, (int W, int H)> size, int gapY)
	{
		var arranged = new Dictionary<DialogueNode, (int Column, int Y)>();
		var cursors = new List<int>();
		var incoming = new HashSet<DialogueNode>();
		foreach (DialogueLink link in Links)
		{
			if (link.To != null && link.To != link.From)
			{
				incoming.Add(link.To);
			}
		}
		var roots = new List<DialogueNode>();
		if (Start != null)
		{
			roots.Add(Start);
		}
		roots.AddRange(Nodes.FindAll(n => n.Kind == EDialogueNode.Branch && !incoming.Contains(n) && n != Start));
		roots.AddRange(Nodes);
		int offset = Start != null ? 1 : 0;
		foreach (DialogueNode root in roots)
		{
			if (arranged.ContainsKey(root))
			{
				continue;
			}
			int rootColumn = root.Kind == EDialogueNode.Start ? 0 : root.Kind == EDialogueNode.Branch ? offset : offset + 1;
			var queue = new Queue<(DialogueNode Node, int Column, int Y)>();
			queue.Enqueue((root, rootColumn, 0));
			arranged[root] = (-1, 0);
			while (queue.Count > 0)
			{
				(DialogueNode node, int column, int floor) = queue.Dequeue();
				while (cursors.Count <= column)
				{
					cursors.Add(0);
				}
				int y = Math.Max(cursors[column], floor);
				arranged[node] = (column, y);
				cursors[column] = y + size(node).H + gapY;
				foreach (DialogueLink link in Links)
				{
					if (link.From == node && link.To != null && !arranged.ContainsKey(link.To))
					{
						arranged[link.To] = (-1, 0);
						queue.Enqueue((link.To, column + 1, y));
					}
				}
			}
		}
		return arranged;
	}
}
