using System;
using System.Collections.Generic;
using static TestTree;

static class PlaybackTests
{
	static (DialogueCompilation Compilation, DialogueCharacter Guard, DialogueNameIndex Index) CompileGuard(params string[] rows)
	{
		var tree = TestTree.Shared;
		tree.Guard(rows);
		DialogueCompilation compilation = tree.Compile();
		Check.Equal(0, compilation.Problems.Errors, "errors");
		return (compilation, compilation.Characters.Find(c => c.Name == "guard"), new DialogueNameIndex(tree.Root, new DialogueProblemList()));
	}

	// What the preview's state panel offers: each variable once, in the order the
	// file names it, with its type and whether it is tested, written or both.
	public static void VariablesInFileOrder()
	{
		(DialogueCompilation compilation, DialogueCharacter guard, DialogueNameIndex index) = CompileGuard(CompilerTests.Everything);
		List<DialoguePlaybackVariable> variables = DialoguePlayback.Variables(guard, compilation.Variables, index);
		Check.Equal("guard_met:npcvar:met:bool:tw guard_count:npcvar:count:int:tw bridge_down:var:bridge_down:bool:tw",
			string.Join(" ", variables.ConvertAll(v => $"{v.Id}:{v.Written}:{(v.IsBool ? "bool" : "int")}:{(v.IsTested ? "t" : "")}{(v.IsWritten ? "w" : "")}")), "variables");
	}

	public static void AVariableOnlyWrittenIsNotTested()
	{
		(DialogueCompilation compilation, DialogueCharacter guard, DialogueNameIndex index) = CompileGuard(
			Row("greeting", "Hi.", id: "guard_p1", complete: "npcvar:seen=true;npcvar:visits+=1"));
		List<DialoguePlaybackVariable> variables = DialoguePlayback.Variables(guard, compilation.Variables, index);
		Check.Equal("guard_seen:bool:w guard_visits:int:w",
			string.Join(" ", variables.ConvertAll(v => $"{v.Id}:{(v.IsBool ? "bool" : "int")}:{(v.IsTested ? "t" : "")}{(v.IsWritten ? "w" : "")}")), "variables");
	}

	// The preview finds the row and commands behind a compiled entry, line or
	// response by its index. That holds only while the writer keeps the model's
	// order, one action per command: check it against the compiled text.
	public static void CompiledPiecesMatchTheModel()
	{
		(DialogueCompilation compilation, DialogueCharacter guard, _) = CompileGuard(CompilerTests.Everything);
		TresDocument tres = TresDocument.Parse(TestTree.Shared.Conversation(compilation, "guard"));
		Check.True(tres != null, "the compiled conversation parses");

		List<TresValue> entries = tres.Root.Properties["entryBranches"].Items;
		Check.Equal(guard.Entries.Count, entries.Count, "entries");
		for (int i = 0; i < entries.Count; i++)
		{
			TresSection entry = tres.SubResources[entries[i].Text];
			DialogueEntry model = DialoguePlayback.EntryAt(guard, i);
			Check.Equal(model.Branch, entry.Properties["branch"].Text, $"entry {i}");
			Check.Equal(model.Actions.Count, Count(entry, "actions"), $"entry {i} actions");
		}

		foreach (TresValue branchRef in tres.Root.Properties["branches"].Items)
		{
			TresSection branch = tres.SubResources[branchRef.Text];
			string name = branch.Properties["name"].Text;
			List<TresValue> lines = branch.Properties.TryGetValue("lines", out TresValue l) ? l.Items : new List<TresValue>();
			Check.Equal(guard.FindBranch(name).Lines.Count, lines.Count, $"{name} lines");
			for (int i = 0; i < lines.Count; i++)
			{
				TresSection line = tres.SubResources[lines[i].Text];
				DialogueLine model = DialoguePlayback.LineAt(guard, name, i);
				Check.Equal(model.Row.Id, line.Properties["locKey"].Text, $"{name} line {i}");
				Check.Equal(model.StartActions.Count, Count(line, "startActions"), $"{name} line {i} start");
				Check.Equal(model.CompleteActions.Count, Count(line, "completeActions"), $"{name} line {i} complete");
			}
		}

		foreach (TresValue groupRef in tres.Root.Properties["responseGroups"].Items)
		{
			TresSection group = tres.SubResources[groupRef.Text];
			string name = group.Properties["name"].Text;
			List<TresValue> responses = group.Properties["responses"].Items;
			Check.Equal(guard.FindGroup(name).Responses.Count, responses.Count, $"{name} responses");
			for (int i = 0; i < responses.Count; i++)
			{
				TresSection response = tres.SubResources[responses[i].Text];
				DialogueResponse model = DialoguePlayback.ResponseAt(guard, name, i);
				string key = response.Properties.TryGetValue("textLocKey", out TresValue k) ? k.Text : "";
				Check.Equal(model.LocKey, key, $"{name} response {i}");
				Check.Equal(model.StartActions.Count, Count(response, "startActions"), $"{name} response {i} start");
				Check.Equal(model.CompleteActions.Count, Count(response, "completeActions"), $"{name} response {i} complete");
			}
		}
	}

	public static void AnIndexPastTheEndIsNothing()
	{
		(_, DialogueCharacter guard, _) = CompileGuard(CompilerTests.Everything);
		Check.True(DialoguePlayback.EntryAt(guard, guard.Entries.Count) == null && DialoguePlayback.EntryAt(guard, -1) == null, "entry");
		Check.True(DialoguePlayback.LineAt(guard, "greeting", 4) == null && DialoguePlayback.LineAt(guard, "nobody", 0) == null, "line");
		Check.True(DialoguePlayback.ResponseAt(guard, "ask", 3) == null && DialoguePlayback.ResponseAt(guard, "nobody", 0) == null, "response");
	}

	// The preview's speaker starts in the language of the NpcData that speaks the
	// conversation; one that leaves it to the species names none.
	public static void TheSpeakerSpeaksItsNpcsLanguage()
	{
		using var tree = new TestTree();
		const string npc = "[gd_resource type=\"Resource\" script_class=\"NpcData\" format=3]\n\n"
			+ "[ext_resource type=\"Resource\" uid=\"uid://abc\" path=\"res://resources/data/worlds/testworld/conversations/guard_conversation.tres\" id=\"2_c\"]\n"
			+ "[ext_resource type=\"Resource\" path=\"res://resources/languages/scritch.tres\" id=\"3_l\"]\n\n"
			+ "[resource]\nconversation = ExtResource(\"2_c\")\nlanguage = ExtResource(\"3_l\")\n";
		tree.Write("resources/data/worlds/testworld/npcs/guard.tres", npc);
		tree.Write("resources/data/worlds/testworld/npcs/mute.tres", npc.Replace("guard_", "mute_").Replace("language = ExtResource(\"3_l\")\n", ""));
		tree.Write("resources/data/worlds/testworld/npcs/not_npc.tres", npc.Replace("NpcData", "MobData").Replace("guard_", "other_"));
		Dictionary<string, string> languages = DialogueSpeakers.Read(tree.Root);
		Check.Equal(1, languages.Count, "conversations with a language");
		Check.Equal("res://resources/languages/scritch.tres", languages["res://resources/data/worlds/testworld/conversations/guard_conversation.tres"], "guard's language");
		Check.Equal("res://resources/data/worlds/testworld/conversations/guard_conversation.tres",
			DialogueSpeakers.ResPath(tree.Root, DialoguePaths.CompiledConversation(tree.Root, World, "guard")), "res path");
	}

	static int Count(TresSection section, string property)
	{
		return section.Properties.TryGetValue(property, out TresValue value) ? value.Items.Count : 0;
	}
}
