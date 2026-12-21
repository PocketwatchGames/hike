using System;
using System.Collections.Generic;
using System.Linq;
using static TestTree;

// The script view's model: the order it reads in, and the edits it makes to rows
// (split, add, delete). Also the markup scan its text boxes colour from.
static class ScriptTests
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

	static string Texts(DialogueFile file)
	{
		return string.Join("|", file.Document.Rows.Select(r => r.Text));
	}

	// ---- Reading order -------------------------------------------------------------

	public static void TheScriptReadsLikeTheConversation()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		string Shown(DialogueScriptItem item)
		{
			string what = item.Kind == EScriptItem.Section ? item.Section.ToString() : $"{item.Kind}:{item.Row.Line}";
			return new string(' ', item.Depth) + what;
		}
		Check.Equal("Openings Opening:2 Branch:3 Paragraph:3 Paragraph:4  Group:5  Choice:5  Choice:7 Branch:8 Paragraph:8 UnreachedGroups  Group:9  Choice:9 ShopLines ShopLine:10",
			string.Join(" ", DialogueScript.Of(guard.Document).Select(Shown)), "items");
		Check.True(DialogueScript.Destination(guard.Document.Rows[3]) == guard.Document.Rows[6], "a choice links to its branch");
		Check.True(DialogueScript.Destination(guard.Document.Rows[5]) == null, "a choice that ends the conversation links nowhere");

		workspace.Edit("strays", guard, () =>
		{
			guard.Document.Insert(0, new DialogueRow { Text = "Before any branch." });
			guard.Document.Add(new DialogueRow { Player = "x", Text = "In no group." });
		});
		List<DialogueScriptItem> items = DialogueScript.Of(guard.Document);
		Check.Equal("Strays Stray Stray", string.Join(" ", items.Skip(items.Count - 3).Select(i => i.Kind == EScriptItem.Section ? i.Section.ToString() : i.Kind.ToString())), "rows that belong nowhere come last");
	}

	// ---- Splitting ---------------------------------------------------------------

	public static void SplittingMakesTheRestANewParagraph()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		DialogueRow yes = guard.Document.Rows[2];
		workspace.Select(guard, yes);
		workspace.Edit("text", guard, () => yes.Text = "Yes? What now?");
		string before = DialogueWriter.Write(guard.Document);
		Check.Equal(null, workspace.Split(guard, yes, "Yes? ".Length), "refusal");
		DialogueRow second = guard.Document.Rows[3];
		Check.Equal("Yes?|What now?", yes.Text + "|" + second.Text, "texts");
		Check.Equal("guard_2", yes.Id, "the first half keeps its id");
		Check.True(second.Id.StartsWith("guard_") && second.Id != yes.Id, $"the second gets a new id <{second.Id}>");
		Check.Equal("|npcvar:met=true", yes.OnComplete + "|" + second.OnComplete, "on complete goes with the end of the line");
		Check.Equal("ask|", yes.Goto + "|" + second.Goto, "branch fields stay put");
		Check.True(workspace.SelectedRow == second, "the new paragraph is selected");
		Check.Equal("", Errors(workspace), "errors");
		Check.Equal("Paragraph 3 of 'greeting'", DialogueFields.Describe(second), "it joins the branch");
		workspace.Undo();
		Check.Equal(before, DialogueWriter.Write(guard.Document), "one undo puts it back");
		Check.True(workspace.SelectedRow == yes, "and goes back to the row it was split from");
	}

	public static void SomeSplitsAreRefused()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		string before = DialogueWriter.Write(guard.Document);
		Check.True(workspace.Split(guard, guard.Document.Rows[3], 2)?.Contains("Only a paragraph") == true, "a choice");
		Check.True(workspace.Split(guard, guard.Document.Rows[8], 2)?.Contains("Only a paragraph") == true, "a shop line");
		Check.True(workspace.Split(guard, guard.Document.Rows[1], 0)?.Contains("cursor") == true, "at the start");
		Check.True(workspace.Split(guard, guard.Document.Rows[1], 3)?.Contains("cursor") == true, "at the end");
		Check.Equal(before, DialogueWriter.Write(guard.Document), "nothing changed");
		Check.True(workspace.History.NextUndo == null, "nothing to undo");
	}

	// ---- Adding ------------------------------------------------------------------

	public static void AddingAfterALine()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		string before = DialogueWriter.Write(guard.Document);
		Check.Equal(null, workspace.AddAfter(guard, guard.Document.Rows[1]), "refusal");
		DialogueRow paragraph = guard.Document.Rows[2];
		Check.Equal("Paragraph 2 of 'greeting'", DialogueFields.Describe(paragraph), "a paragraph in the middle of the branch");
		Check.True(workspace.SelectedRow == paragraph && paragraph.Id.Length == 0, "selected, with no id until it has text");
		Check.Equal("", Errors(workspace), "an empty paragraph is no error");
		workspace.Type("Edit text", guard, (paragraph, EDialogueColumn.Text), () => paragraph.Text = "Hm.");
		workspace.Commit();
		Check.True(paragraph.Id.StartsWith("guard_"), "an id once it has text");

		Check.Equal(null, workspace.AddAfter(guard, guard.Document.Rows[4]), "refusal");
		DialogueRow choice = guard.Document.Rows[5];
		Check.Equal("Choice in 'ask'", DialogueFields.Describe(choice), "a choice in the same group");
		Check.True(choice.Goto.Length == 0 && choice.Id.Length > 0, "ending the conversation, and keyed like any choice");
		Check.Equal("", Errors(workspace), "a silent choice is no error");

		Check.True(workspace.AddAfter(guard, guard.Document.Rows[0]) != null, "not after an opening");
		Check.True(workspace.AddAfter(guard, guard.Document.Rows[^1]) != null, "not after a shop line");
		workspace.Undo();
		workspace.Undo();
		workspace.Undo();
		Check.Equal(before, DialogueWriter.Write(guard.Document), "undone");
	}

	// ---- Deleting ----------------------------------------------------------------

	public static void DeletingABranchsFirstRowHandsItOn()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		string before = DialogueWriter.Write(guard.Document);
		guard.Layout.Set(DialogueLayout.Branch("greeting"), 1, 2);
		DialogueRow hi = guard.Document.Rows[1];
		DialogueRow yes = guard.Document.Rows[2];
		workspace.Select(guard, hi);
		Check.Equal(null, workspace.DeleteRow(guard, hi), "refusal");
		Check.Equal(Row("greeting", "Yes?", id: "guard_2", name: "Bob", language: "scritch", to: "ask", complete: "npcvar:met=true"), Line(yes), "the next paragraph takes the branch");
		Check.True(hi.Document == null && workspace.SelectedRow == yes, "the row in its place is selected");
		Check.Equal("branch:greeting", string.Join(" ", guard.Layout.Nodes), "the branch is still in the graph");
		Check.Equal("", Errors(workspace), "errors");
		workspace.Undo();
		Check.Equal(before, DialogueWriter.Write(guard.Document), "undone");
		Check.True(workspace.SelectedRow == hi, "the row is back and selected");
	}

	public static void DeletingALaterRowHandsItsBranchFieldsBack()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		Check.Equal(null, workspace.DeleteRow(guard, guard.Document.Rows[2]), "refusal");
		Check.Equal(Row("greeting", "Hi.", id: "guard_1", name: "Bob", language: "scritch", to: "ask", start: "add_status:trait_chef"), Line(guard.Document.Rows[1]), "the goto moved to the first row, the line's own actions did not");
		Check.True(workspace.SelectedRow == guard.Document.Rows[2] && guard.Document.Rows[2].IsPlayer, "the next row is selected");
		Check.Equal("", Errors(workspace), "errors");
	}

	public static void DeletingTheWholeOfABranchOrGroup()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		IReadOnlyList<DialogueRow> rows = guard.Document.Rows;
		guard.Layout.Set(DialogueLayout.Branch("who"), 1, 2);
		guard.Layout.Set(DialogueLayout.Group("lost"), 3, 4);
		string before = DialogueWriter.Write(guard.Document);
		string who = workspace.WhyNotDeleteRow(guard, rows[6]);
		Check.True(who?.Contains("branch 'who'") == true && who.Contains("lines 5, 9"), $"a branch something goes to: {who}");
		string ask = workspace.WhyNotDeleteRow(guard, rows[3]);
		Check.Equal(null, ask, "a choice with another beside it");
		workspace.Edit("one choice", guard, () => guard.Document.Remove(rows[5]));
		ask = workspace.WhyNotDeleteRow(guard, rows[3]);
		Check.True(ask?.Contains("last choice in 'ask'") == true && ask.Contains("lines 4, 7"), $"the last choice of a group something goes to: {ask}");
		workspace.Undo();

		Check.Equal(null, workspace.DeleteRow(guard, rows[7]), "a group nothing goes to");
		Check.Equal(null, workspace.DeleteRow(guard, rows[3]), "the choice going to 'who'");
		Check.Equal(null, workspace.DeleteRow(guard, rows[5]), "and now 'who' itself");
		Check.Equal("", string.Join(" ", guard.Layout.Nodes), "both left the graph");
		Check.Equal("", Errors(workspace), "errors");
		workspace.Undo();
		workspace.Undo();
		workspace.Undo();
		Check.Equal(before, DialogueWriter.Write(guard.Document), "undone");
		Check.Equal("branch:who group:lost", string.Join(" ", guard.Layout.Nodes), "layout undone");
	}

	public static void TheOnlyRowIsNotDeleted()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard, Row("hello", "Hi.", id: "guard_1"));
		using TestTree _ = tree;
		Check.True(workspace.DeleteRow(guard, guard.Document.Rows[0])?.Contains("Delete the character") == true, "the only row");
	}

	public static void ScriptsAreAskedAboutBeforeDeleting()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		workspace.ScriptUse = (world, character, branch) => branch == "who" ? "SomeScript.TalkWho" : null;
		workspace.Edit("nothing goes there", guard, () =>
		{
			guard.Document.Rows[3].Goto = "";
			guard.Document.Rows[7].Goto = "";
		});
		Check.True(workspace.DeleteRow(guard, guard.Document.Rows[6])?.Contains("SomeScript.TalkWho") == true, "a branch a script names");
		Check.Equal(null, workspace.DeleteBreaks(guard.Document.Rows[1]), "an id nothing else names");
		tree.Write("scripts/Somewhere.cs", "const string Key = \"guard_1\";\n");
		workspace.UseIndex(DialogueWorkspace.MakeIndex(tree.Root, new DialogueProblemList()), new DialogueProblemList());
		Check.True(workspace.DeleteBreaks(guard.Document.Rows[1])?.Contains("guard_1") == true, "an id a script names");
	}

	static string Errors(DialogueWorkspace workspace)
	{
		return string.Join("; ", workspace.Problems.All.Where(p => p.IsError).Select(p => $"{p.Where}: {p.Message}"));
	}

	static string Line(DialogueRow row)
	{
		return string.Join("\t", DialogueColumns.Names.Select((_, i) => row[(EDialogueColumn)i]));
	}

	// ---- Markup --------------------------------------------------------------------

	public static void MarkupIsFoundWhereItIs()
	{
		var languages = new HashSet<string> { "scritch" };
		var controls = new HashSet<string> { "sneak" };
		string Pieces(string text)
		{
			var pieces = new List<MarkupPiece>();
			TextMarkup.Scan(text, languages, controls, pieces.Add, null);
			pieces.Sort((a, b) => a.Start.CompareTo(b.Start));
			return string.Join(" ", pieces.Select(p => $"{p.Kind}:{text.Substring(p.Start, p.Length)}").Distinct());
		}
		Check.Equal("Tag:[lang:scritch] Language:Hi [player_name] Token:[player_name] Tag:[/lang]", Pieces("[lang:scritch]Hi [player_name][/lang]!"), "a span with a token in it");
		Check.Equal("Tag:[narrate] Narration:Waves. Tag:[/narrate] Token:[input:sneak]", Pieces("[narrate]Waves.[/narrate] [input:sneak]"), "narration and a control");
		Check.Equal("Mistake:[lang:nope] Language:x", Pieces("[lang:nope]x"), "an unknown language left open");
		Check.Equal("Mistake:[/lang] Mistake:[input:jump] Mistake:[player Mistake:[lang:scr", Pieces("[/lang] [input:jump] [player] [lang:scr"), "mistakes");
		Check.Equal("Tag:[narrate] Narration:a Mistake:[lang:scritch] Language:b Tag:[/lang]", Pieces("[narrate]a[lang:scritch]b[/lang]"), "a nested span");

		var messages = new List<string>();
		TextMarkup.Check("[narrate]a[lang:scritch]b[/narrate] [lang:x", languages, controls, messages.Add);
		Check.Equal("'[lang:' inside another span - spans do not nest|'[/narrate]' with no matching open span|unterminated '[lang:' tag", string.Join("|", messages), "Check still says what it said");
	}

	public static void MarkupIsCompletedFromWhatIsTyped()
	{
		var languages = new HashSet<string> { "scritch", "common" };
		var controls = new HashSet<string> { "sneak", "dash" };
		string Offered(string before) => string.Join(" ", TextMarkup.Completions(before, languages, controls));
		Check.Equal("[narrate] [/narrate] [/lang] [player_name] [lang:common] [lang:scritch] [input:dash] [input:sneak]", Offered("Hi ["), "everything after a '['");
		Check.Equal("[lang:common] [lang:scritch]", Offered("Hi [la"), "a tag begun");
		Check.Equal("[lang:scritch]", Offered("[lang:s"), "an id begun");
		Check.Equal("[/narrate] [/lang]", Offered("[/"), "closing tags");
		Check.Equal("", Offered("Hi"), "outside a tag");
		Check.Equal("", Offered("[narrate] x"), "after a finished tag");
		Check.Equal("", Offered("[narrate]"), "a tag already whole");
	}
}
