using System.Collections.Generic;
using System.IO;
using System.Linq;
using static TestTree;

// The flow graph's model: the nodes and links it draws, where it places them, and
// the edits it makes (linking, reordering, new branches and groups, moving nodes).
static class GraphTests
{
	static readonly string[] Sample =
	{
		Row("entry", to: "greeting"),
		Row("greeting", "Hi.", id: "guard_1", name: "Bob", language: "scritch", start: "add_status:trait_chef"),
		Row("", "Yes?", id: "guard_2", to: "ask", complete: "npcvar:met=true"),
		Row("ask", "Who?", id: "guard_3", player: true, to: "who"),
		Row(notes: "a note on its own"),
		Row("ask", "Bye.", id: "guard_4", player: true),
		Row("who", "Me.", id: "guard_5", to: "ask"),
		Row("lost", "Never asked.", id: "guard_6", player: true, to: "who"),
		Row("shop:greet_trade", "Buy.", id: "guard_7"),
	};

	static DialogueWorkspace OpenSample(out TestTree tree, out DialogueFile guard, params string[] rows)
	{
		tree = new TestTree();
		tree.Guard(rows.Length > 0 ? rows : Sample);
		DialogueWorkspace workspace = DialogueWorkspace.Open(tree.Root, DialogueLimits.Default, 100);
		guard = workspace.Files[0];
		workspace.Select(guard);
		return workspace;
	}

	static string Name(DialogueNode node)
	{
		return node.Kind == EDialogueNode.Start ? "start" : node.Name;
	}

	static string Links(DialogueGraph graph)
	{
		return string.Join(" ", graph.Links.Select(l => $"{Name(l.From)}.{l.Line}>{(l.To != null ? Name(l.To) : "?" + l.Target)}"));
	}

	static string Errors(DialogueWorkspace workspace)
	{
		return string.Join("; ", workspace.Problems.All.Where(p => p.IsError).Select(p => $"{p.Where}: {p.Message}"));
	}

	static string Line(DialogueRow row)
	{
		return string.Join("\t", DialogueColumns.Names.Select((_, i) => row[(EDialogueColumn)i]));
	}

	// ---- What it draws ---------------------------------------------------------------

	public static void TheGraphIsTheRowsGotos()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		IReadOnlyList<DialogueRow> rows = guard.Document.Rows;
		DialogueGraph graph = DialogueGraph.Of(guard.Document);
		Check.Equal("start greeting ask who lost", string.Join(" ", graph.Nodes.Select(Name)), "nodes, in file order after the start");
		Check.Equal("start branch:greeting group:ask branch:who group:lost", string.Join(" ", graph.Nodes.Select(n => n.LayoutKey)), "layout keys");
		Check.Equal("3,4|5,7|8|9", string.Join("|", graph.Nodes.Skip(1).Select(n => string.Join(",", n.Rows.Select(r => r.Line)))), "each node's lines");
		Check.Equal("start.0>greeting greeting.1>ask ask.0>who who.0>ask lost.0>who", Links(graph), "links");
		Check.True(graph.Links[1].Row == rows[2], "a branch's link is the row that holds its goto");
		Check.True(graph.Openings.Count == 1 && graph.Openings[0].IsEntry && graph.Openings[0].Row == rows[0], "an entry row is an opening");
		Check.True(graph.NodeOf(rows[5]).Name == "ask" && graph.NodeOf(rows[4]) == null && graph.NodeOf(rows[8]) == null, "a note and a shop line are in no node");

		workspace.Edit("break", guard, () => rows[5].Goto = "nowhere");
		graph = DialogueGraph.Of(guard.Document);
		Check.True(graph.Links.Exists(l => l.Row == rows[5] && l.To == null && l.Target == "nowhere"), "a goto that names nothing is a link to nothing");
	}

	public static void WithNoEntriesTheBranchesOpenByTheirConditions()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard,
			Row("first", "One.", id: "guard_1", condition: "npcvar:met"),
			Row("second", "Two.", id: "guard_2"),
			Row("third", "Three.", id: "guard_3", condition: "npcvar:met=false"));
		using TestTree _ = tree;
		DialogueGraph graph = DialogueGraph.Of(guard.Document);
		Check.Equal("first?npcvar:met second?", string.Join(" ", graph.Openings.Select(o => $"{o.Branch}?{o.Condition}")), "openings up to the first with no condition");
		Check.True(!graph.Openings.Exists(o => o.IsEntry), "none is an entry row");
		Check.Equal("start.0>first start.1>second", Links(graph), "links");
	}

	public static void NothingOpensACharacterWhoOnlyTrades()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard, Row("shop:greet_trade", "Buy.", id: "guard_1"));
		using TestTree _ = tree;
		DialogueGraph graph = DialogueGraph.Of(guard.Document);
		Check.True(graph.Start == null && graph.Nodes.Count == 0, "no nodes");
	}

	// ---- Placing nodes ---------------------------------------------------------------

	public static void NodesArePlacedInColumnsFromTheStart()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		DialogueGraph graph = DialogueGraph.Of(guard.Document);
		string Places(Dictionary<DialogueNode, (int X, int Y)> places)
		{
			return string.Join(" ", graph.Nodes.Select(n => $"{Name(n)}@{places[n].X},{places[n].Y}"));
		}
		var layout = new DialogueLayout();
		Check.Equal("start@0,0 greeting@120,0 ask@240,0 who@360,0 lost@240,60", Places(graph.Place(layout, _ => (100, 50), 20, 10)), "each beside what leads to it; a group nothing leads to under its column");
		layout.Set(DialogueLayout.Branch("greeting"), 500, 500);
		Check.Equal("start@620,500 greeting@500,500 ask@620,560 who@620,680 lost@620,620", Places(graph.Place(layout, _ => (100, 50), 20, 10)), "beside what the writer placed");
	}

	public static void MovingANodeChangesOnlyTheLayout()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		byte[] before = File.ReadAllBytes(guard.Path);
		workspace.Place(guard, new[] { ("branch:greeting", 10.4, 20.0), ("group:ask", 300.0, -5.0) });
		Check.True(guard.IsUnsaved, "unsaved");
		DialogueSaveResult saved = workspace.Save();
		Check.True(saved.Compiled, "saved and compiled");
		Check.True(before.SequenceEqual(File.ReadAllBytes(guard.Path)), "the dialogue file is untouched");
		Check.Equal("{\n  \"branch:greeting\": [10, 20],\n  \"group:ask\": [300, -5]\n}\n", File.ReadAllText(guard.LayoutPath), "the layout");
		workspace.Undo();
		Check.Equal(0, guard.Layout.Nodes.Count, "one undo");
		workspace.Redo();
		workspace.Unplace(guard);
		Check.Equal(0, guard.Layout.Nodes.Count, "arranging forgets every place");
		workspace.Save();
		Check.True(!File.Exists(guard.LayoutPath), "and a layout with no places has no file");
	}

	// ---- Linking ---------------------------------------------------------------------

	public static void LinksAreMadeAndBroken()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		IReadOnlyList<DialogueRow> rows = guard.Document.Rows;
		string before = DialogueWriter.Write(guard.Document);
		Check.Equal(null, workspace.Link(guard, rows[5], "greeting"), "a choice to a branch");
		Check.Equal("greeting", rows[5].Goto, "its goto");
		Check.Equal(null, workspace.Link(guard, rows[1], "lost"), "a branch to a group, from its first paragraph");
		Check.Equal("|lost", rows[1].Goto + "|" + rows[2].Goto, "written where the branch's goto already was");
		Check.Equal(null, workspace.Link(guard, rows[0], "who"), "an opening");
		Check.Equal("who", rows[0].Goto, "the entry's goto");
		Check.Equal(null, workspace.Link(guard, rows[3], ""), "a choice to nowhere");
		Check.Equal("", rows[3].Goto, "ends the conversation");
		Check.Equal("", Errors(workspace), "errors");
		Check.True(workspace.Link(guard, rows[3], "ask")?.Contains("no branch") == true, "a choice to a group");
		Check.True(workspace.Link(guard, rows[1], "who")?.Contains("no group") == true, "a branch to a branch");
		Check.True(workspace.Link(guard, rows[8], "who") != null, "a shop line");
		for (int i = 0; i < 4; i++)
		{
			workspace.Undo();
		}
		Check.Equal(before, DialogueWriter.Write(guard.Document), "one undo each");
	}

	public static void AChoiceCannotLinkPastABranchCondition()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard,
			Row("first", "One.", id: "guard_1", condition: "npcvar:met", to: "ask"),
			Row("second", "Two.", id: "guard_2", to: "ask"),
			Row("ask", "Again?", id: "guard_3", player: true, to: "second"));
		using TestTree _ = tree;
		Check.True(workspace.Link(guard, guard.Document.Rows[2], "first")?.Contains("has a condition") == true, "refused");
		Check.Equal("second", guard.Document.Rows[2].Goto, "unchanged");
	}

	public static void ANewNodeIsLinkedAndPlacedInOneStep()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		IReadOnlyList<DialogueRow> rows = guard.Document.Rows;
		string before = DialogueWriter.Write(guard.Document);
		Check.Equal(null, workspace.NewNode(guard, EDialogueNode.Branch, "later", rows[5], 100, 200), "a new branch from a choice");
		Check.Equal("later", rows[5].Goto, "the choice leads to it");
		Check.Equal(Row("later"), Line(rows[^1]), "an empty branch at the end of the file");
		Check.True(workspace.SelectedRow == rows[^1], "selected");
		Check.True(guard.Layout.TryGet("branch:later", out (int X, int Y) at) && at == (100, 200), "placed where it was dropped");
		Check.Equal("", Errors(workspace), "errors");
		Check.True(workspace.NewNode(guard, EDialogueNode.Group, "ask", rows[^1], 0, 0)?.Contains("already") == true, "a name in use");
		Check.Equal(null, workspace.NewNode(guard, EDialogueNode.Group, "more", rows[^1], 0, 0, new[] { ("branch:later", 300.0, 400.0), ("start", 5.0, 6.0) }), "a new group from the new branch");
		Check.True(guard.Layout.TryGet("start", out at) && at == (5, 6) && guard.Layout.TryGet("branch:later", out at) && at == (300, 400), "the others pinned with it");
		Check.Equal("more|x|more", rows[^2].Goto + "|" + rows[^1].Player + "|" + rows[^1].Key, "an empty choice, led to from the branch");
		Check.Equal("", Errors(workspace), "errors");
		workspace.Undo();
		workspace.Undo();
		Check.Equal(before, DialogueWriter.Write(guard.Document), "one undo each");
		Check.Equal(0, guard.Layout.Nodes.Count, "and the layout with it");
	}

	// ---- Reordering ------------------------------------------------------------------

	public static void MovingABranchsFirstParagraphHandsItTheName()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		IReadOnlyList<DialogueRow> rows = guard.Document.Rows;
		DialogueRow hi = rows[1];
		DialogueRow yes = rows[2];
		string before = DialogueWriter.Write(guard.Document);
		Check.Equal(null, workspace.Move(guard, yes, 0), "refusal");
		Check.Equal(Row("greeting", "Yes?", id: "guard_2", language: "scritch", to: "ask", complete: "npcvar:met=true"), Line(rows[1]), "the new first row names the branch and takes its fields");
		Check.Equal(Row("", "Hi.", id: "guard_1", name: "Bob", start: "add_status:trait_chef"), Line(rows[2]), "the old one keeps its own cells");
		Check.True(workspace.SelectedRow == yes, "the moved row stays selected");
		Check.Equal("", Errors(workspace), "errors");
		Check.Equal(null, workspace.Move(guard, yes, 1), "and back");
		Check.Equal(Row("greeting", "Hi.", id: "guard_1", name: "Bob", language: "scritch", to: "ask", start: "add_status:trait_chef"), Line(rows[1]), "the name goes back, and the branch fields follow the first row");
		Check.Equal(Row("", "Yes?", id: "guard_2", complete: "npcvar:met=true"), Line(rows[2]), "the paragraph keeps its own cells");
		workspace.Undo();
		workspace.Undo();
		Check.Equal(before, DialogueWriter.Write(guard.Document), "one undo each");
	}

	public static void ChoicesSwapPlacesAndNothingElseMoves()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard,
			Row("greeting", "Hi.", id: "guard_1", to: "ask"),
			Row("ask", "A?", id: "guard_2", player: true, to: "greeting"),
			Row("other", "Other.", id: "guard_3", to: "ask"),
			Row("ask", "B?", id: "guard_4", player: true),
			Row("ask", "C?", id: "guard_5", player: true));
		using TestTree _ = tree;
		DialogueRow c = guard.Document.Rows[4];
		Check.Equal(null, workspace.Move(guard, c, 0), "refusal");
		Check.Equal("Hi.|C?|Other.|A?|B?", string.Join("|", guard.Document.Rows.Select(r => r.Text)), "the choices take each other's places");
		Check.Equal("", Errors(workspace), "errors");
		Check.True(workspace.Move(guard, c, -1) != null && workspace.Move(guard, c, 3) != null, "past either end");
		Check.True(workspace.Move(guard, guard.Document.Rows[2], 0) != null, "a branch's only paragraph");
	}
}
