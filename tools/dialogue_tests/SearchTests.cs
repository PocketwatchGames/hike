using System.Collections.Generic;
using System.IO;
using static TestTree;

// Searching dialogue: what is searched, and across which worlds.
static class SearchTests
{
	static DialogueDocument Document(params string[] rows)
	{
		var problems = new DialogueProblemList();
		Shared.Character("searched", rows);
		try
		{
			DialogueDocument document = DialogueReader.Read(Shared.PathOf("searched"), World, problems);
			Check.True(problems.Errors == 0, "the sample reads");
			return document;
		}
		finally
		{
			File.Delete(Shared.PathOf("searched"));
		}
	}

	public static void EveryAuthoredCellIsSearched()
	{
		DialogueDocument document = Document(
			Row("greeting", "The BRIDGE is down.", id: "g_1", notes: "bridge tone: weary", to: "bridge_talk"),
			Row("bridge_talk", "Why?", id: "g_2", player: true, condition: "npcvar:bridge", complete: "npcvar:bridge=true"),
			Row("bridge_talk", "Bye.", id: "bridge_id", player: true, language: "bridge", options: "bridge"));
		List<DialogueSearchHit> hits = DialogueSearch.Find(new[] { document }, "  Bridge ");
		var found = hits.ConvertAll(h => $"{h.Row.Id}:{h.Column}:{h.At}");
		Check.Equal("g_1:Text:4, g_1:Notes:0, g_1:Goto:0, g_2:Key:0, g_2:Condition:7, g_2:OnComplete:7, bridge_id:Key:0",
			string.Join(", ", found), "the hits, case ignored, and never the id, language or options");
		Check.True(DialogueSearch.Find(new[] { document }, " ").Count == 0, "a blank search finds nothing");
	}

	public static void AnExcerptStartsNearTheMatch()
	{
		DialogueDocument document = Document(Row("greeting", "One two three four five six seven bridge.", id: "g_1"));
		DialogueSearchHit hit = DialogueSearch.Find(new[] { document }, "bridge")[0];
		Check.Equal("...six seven bridge.", DialogueSearch.Excerpt(hit, 11), "cut at a word");
		Check.Equal(hit.Cell, DialogueSearch.Excerpt(hit, 100), "short enough to show whole");
	}

	public static void TheWorkspaceSearchesOneWorldOrAll()
	{
		using var tree = new TestTree();
		tree.Guard(Row("greeting", "Find the sanctuary.", id: "guard_1"));
		tree.Write("resources/data/worlds/other/conversations/monk.tsv", Header + "\n" + Row("greeting", "Sanctuary? No.", id: "monk_1") + "\n");
		DialogueWorkspace workspace = DialogueWorkspace.Open(tree.Root, DialogueLimits.Default, 100);
		Check.Equal(2, workspace.Search("SANCTUARY").Count, "both worlds");
		List<DialogueSearchHit> one = workspace.Search("sanctuary", "other");
		Check.True(one.Count == 1 && one[0].Row.Id == "monk_1", "one world only");
		Check.True(workspace.FindFile(one[0].Row.File) != null, "a hit's file is open, so it can be jumped to");
	}
}
