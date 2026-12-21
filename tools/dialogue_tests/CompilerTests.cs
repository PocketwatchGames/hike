using System;
using System.Collections.Generic;
using System.IO;
using static TestTree;

static class CompilerTests
{
	// One of every condition and command, so every kind of resource the writer
	// can write appears at least once.
	public static readonly string[] Everything =
	{
		Row("again", "You.", npc: "guard", name: "Bob", description: "A guard", condition: "understands:scritch<50%", to: "ask", options: "undismissable"),
		Row("night", "Dark.", condition: "is_night", language: "scritch", to: "ask"),
		Row("met", "Hm.", condition: "npcvar:met"),
		Row("greeting", "Hi.", to: "ask", start: "npcvar:met=true;npcvar:met=false;npcvar:count+=2;var:bridge_down=true"),
		Row("", "Take this.", start: "spawn_loot:lantern;spawn_loot:lantern 3", complete: "start_quest:find_man;complete_quest:find_man;add_status:trait_chef"),
		Row("", "Listen.", start: "teach:language scritch 10%;teach:language scritch;teach:recipe lantern;teach:region swamp;teach:item lantern;teach:bestiary goblin"),
		Row("", "Bye.", start: "behavior:Escape;reappear:camp;disable:door;enable:door", complete: "open_shop"),
		Row("ask", "Yes.", player: true, to: "bye", language: "scritch", condition: "npcvar:count>=2", start: "open_shop", complete: "npcvar:met=true"),
		Row("ask", "", player: true, condition: "understands>=100%"),
		Row("ask", "No.", player: true, condition: "var:bridge_down"),
		Row("bye", "Go."),
		Row("shop:greet_trade", "Buy."),
		Row("shop:trade_done", "Done."),
	};

	static string Keys(DialogueCharacter character)
	{
		var keys = new List<string>();
		foreach (KeyValuePair<string, string> line in character.Strings)
		{
			keys.Add(line.Key);
		}
		return string.Join(" ", keys);
	}

	public static void BuildsTheGraph()
	{
		using var tree = new TestTree();
		tree.Sheet(Everything);
		DialogueCompilation compilation = tree.Compile();
		Check.Equal(0, compilation.Problems.All.Count, "problems");
		DialogueCharacter guard = compilation.Characters[0];
		Check.Equal("guard_name guard_description guard_again_01 guard_night_01 guard_met_01 guard_greeting_01 guard_greeting_02 guard_greeting_03 guard_greeting_04 guard_ask_bye guard_ask_end guard_bye_01 guard_shop_greet_trade guard_shop_trade_done",
			Keys(guard), "loc keys");
		var openings = new List<string>();
		foreach (DialogueEntry entry in guard.Entries)
		{
			openings.Add($"{entry.Branch}:{entry.Condition?.Token}");
		}
		Check.Equal("again:understands:scritch<50% night:is_night met:npcvar:met greeting:", string.Join(" ", openings), "openings");
		Check.True(guard.Branches[0].IsPrimaryGroupEntry && !guard.Branches[3].IsPrimaryGroupEntry, "the first branch to reach a group is its primary");
		Check.True(!guard.Branches[0].Dismissable && guard.Branches[1].Dismissable, "undismissable applies to its own branch");
		Check.Equal("guard_met guard_count", string.Join(" ", compilation.Variables.Ids), "npcvars");
		Check.True(compilation.Variables.IsBool("guard_met") && !compilation.Variables.IsBool("guard_count"), "variable types");
	}

	public static void RepeatedDestinationsGetSuffixedKeys()
	{
		using var tree = new TestTree();
		tree.Sheet(Row("greeting", "Hi.", npc: "guard", to: "ask"), Row("ask", "A.", player: true), Row("ask", "B.", player: true));
		Check.Equal("guard_greeting_01 guard_ask_end guard_ask_end_2", Keys(tree.Compile().Characters[0]), "keys");
	}

	public static void ATraderNeedsNoBranches()
	{
		using var tree = new TestTree();
		tree.Sheet(Row("shop:greet_trade", "Buy.", npc: "merchant"));
		Check.Equal(0, tree.Compile().Problems.All.Count, "problems");
	}

	public static void CheckFindsTheSameProblemsWithoutOutput()
	{
		using var tree = new TestTree();
		tree.Sheet(Row("greeting", "Hi.", npc: "guard", start: "dance"));
		var problems = new DialogueProblemList();
		List<DialogueWorld> worlds = DialogueSheetReader.ReadWorlds(tree.Root, problems);
		DialogueCompilation compilation = DialogueCompiler.Check(worlds, new DialogueNameIndex(tree.Root, problems), problems);
		Check.Equal(tree.Compile().Problems.All[0].Message, compilation.Problems.All[0].Message, "message");
		Check.Equal(0, compilation.Outputs.Count, "outputs");
	}

	public static void AWorldsOwnFileShadowsAndAnothersIsHidden()
	{
		using var tree = new TestTree();
		tree.Resource("data/worlds/testworld/items/lantern.tres", "ItemData");
		tree.Resource("data/worlds/otherworld/items/crown.tres", "ItemData");
		tree.Resource("data/worlds/shared/conversation/actions/open_shop.tres", "OpenShopAction");
		tree.Resource("data/worlds/testworld/conversations/actions/wave.tres", "WaveAction");
		tree.Resource("data/dialogue_scripts/actions/wave.tres", "WaveAction");
		var index = new DialogueNameIndex(tree.Root, new DialogueProblemList());
		Check.Equal("res://resources/data/worlds/testworld/items/lantern.tres", index.Find(ECommandParameter.Item, World, "Lantern").ResPath, "own item");
		Check.Equal("res://resources/data/items/lantern.tres", index.Find(ECommandParameter.Item, "otherworld", "lantern").ResPath, "unscoped item");
		Check.True(index.Find(ECommandParameter.Item, World, "crown") == null, "another world's item is not offered");
		Check.Equal("res://resources/data/worlds/shared/conversation/actions/open_shop.tres", index.Find(ECommandParameter.ActionFile, World, "open_shop").ResPath, "shared action over dialogue_scripts");
		Check.Equal("res://resources/data/worlds/testworld/conversations/actions/wave.tres", index.Find(ECommandParameter.ActionFile, World, "wave").ResPath, "own action");
		Check.Equal("scritch", index.Language(World, "Scritchy").Name, "language by display name");
	}

	public static void WritesOnceThenLeavesFilesAlone()
	{
		using var tree = new TestTree();
		tree.Sheet(Everything);
		Check.Equal(3, DialogueCompiler.Write(tree.Compile()), "first write");
		Check.Equal(0, DialogueCompiler.Write(tree.Compile()), "second write");

		string strings = DialoguePaths.CompiledStrings(tree.Root, World);
		string text = File.ReadAllText(strings);
		Check.True(!text.Contains('\r') && text.StartsWith("key\tvalue\nguard_name\tBob\n"), "string table");
		File.WriteAllText(strings, text.Replace("\n", "\r\n"));
		Check.Equal(0, DialogueCompiler.Write(tree.Compile()), "writes for CRLF alone");
		File.WriteAllText(strings, text.Replace("Bob", "Rob"));
		Check.Equal(1, DialogueCompiler.Write(tree.Compile()), "writes for a different string");

		tree.Sheet(string.Join("\n", Everything).Replace("undismissable", ""));
		Check.Equal(1, DialogueCompiler.Write(tree.Compile()), "writes for dropping undismissable");
	}

	public static void KeepsTheUidAndTheEditorsLayout()
	{
		using var tree = new TestTree();
		tree.Sheet(Everything);
		string path = DialoguePaths.CompiledConversation(tree.Root, World, "guard");
		DialogueCompiler.Write(tree.Compile());
		string resaved = TresContentTests.Resave(File.ReadAllText(path)).Replace("format=3]", "format=3 uid=\"uid://guard\"]");
		File.WriteAllText(path, resaved);
		Check.Equal(0, DialogueCompiler.Write(tree.Compile()), "writes over an editor re-save");
		Check.Equal(resaved, File.ReadAllText(path), "the re-saved file");

		tree.Sheet(Row("greeting", "Hi.", npc: "guard"));
		DialogueCompiler.Write(tree.Compile());
		Check.True(File.ReadAllText(path).StartsWith("[gd_resource type=\"Resource\" script_class=\"ConversationData\" format=3 uid=\"uid://guard\"]\n"), "uid kept across a rewrite");
	}

	public static void ReportsAnOutputItCannotRead()
	{
		using var tree = new TestTree();
		tree.Sheet(Everything);
		DialogueCompiler.Write(tree.Compile());
		string path = DialoguePaths.CompiledConversation(tree.Root, World, "guard");
		using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
		DialogueCompilation compilation = tree.Compile();
		Check.True(compilation.Problems.Errors == 1 && compilation.Outputs.Count == 0, "a conversation whose uid is unknown is not compiled");
	}

	public static void ReportsAnOutputItCannotWrite()
	{
		using var tree = new TestTree();
		tree.Sheet(Everything);
		DialogueCompilation compilation = tree.Compile();
		string path = tree.Write("resources/localization/english/dialogue/" + World + ".tsv", "old");
		using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
		Check.Equal(2, DialogueCompiler.Write(compilation), "the other files are still written");
		Check.Equal(1, compilation.Problems.Errors, "errors");
		Check.Equal(path, compilation.Problems.All[0].File, "file");
	}

	public static void QuotesInNamesAreEscaped()
	{
		using var tree = new TestTree();
		tree.Sheet(Row("say \"hi\"\\", "Hi.", npc: "guard"));
		TresDocument document = TresDocument.Parse(tree.Conversation(tree.Compile(), "guard"));
		Check.Equal("say \"hi\"\\", document.SubResources["Branch_say \"hi\"\\"].Properties["name"].Text, "branch name");
	}

	// Compiles the repo's own dialogue in memory. Writes nothing.
	public static void RealContentCompiles()
	{
		var problems = new DialogueProblemList();
		List<DialogueWorld> worlds = DialogueSheetReader.ReadWorlds(Check.RepoRoot, problems);
		DialogueCompilation compilation = DialogueCompiler.Compile(worlds, new DialogueNameIndex(Check.RepoRoot, problems), Check.RepoRoot, problems);
		Check.Equal(0, problems.Errors, "errors");
		foreach (KeyValuePair<string, string> output in compilation.Outputs)
		{
			if (output.Key.EndsWith(".tres"))
			{
				Check.True(TresContent.AreEqual(output.Value, output.Value), $"{output.Key} does not parse");
				Check.True(TresContent.AreEqual(output.Value, TresContentTests.Resave(output.Value)), $"{output.Key} differs from its own re-save");
			}
		}
	}
}
