using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// A throwaway repo in the temp folder with one of everything a sheet can name,
// deleted on Dispose. Its scripts are empty: only their .cs.uid matters here.
sealed class TestTree : IDisposable
{
	public const string World = "testworld";
	public static readonly string Header = string.Join("\t", "character", "name", "description", "options", "player", "conversation key", "goto", "language", "condition", "on start", "on complete", "text");

	public readonly string Root = Path.Combine(Path.GetTempPath(), "hike_dialogue_tests_" + Guid.NewGuid().ToString("N"));

	public TestTree()
	{
		foreach (string className in TresContent.Defaults.Keys)
		{
			Script(className);
		}
		Script("TeachableConcept");
		Resource("languages/scritch.tres", "LanguageData", "id = &\"scritch\"\ndisplayName = \"Scritchy\"\n");
		Resource("data/items/lantern.tres", "ItemData");
		Resource("data/worlds/shared/quests/find_man.tres", "QuestData");
		Resource("data/status/trait_chef.tres", "StatusEffectData");
		Resource("data/regions/swamp.tres", "RegionData");
		Resource("data/species/goblin.tres", "SpeciesData");
		Resource("data/worlds/shared/script_variables/bridge.tres", "ScriptVariableData", "id = &\"bridge_down\"\n");
		Resource("data/dialogue_scripts/actions/open_shop.tres", "OpenShopAction");
		Resource("data/dialogue_scripts/conditions/is_night.tres", "NightCondition");
		Directory.CreateDirectory(DialoguePaths.Conversations(Root, World));
	}

	// One tree for the many tests that only change the sheet, deleted at exit.
	public static readonly TestTree Shared = MakeShared();

	static TestTree MakeShared()
	{
		var tree = new TestTree();
		AppDomain.CurrentDomain.ProcessExit += (_, _) => tree.Dispose();
		return tree;
	}

	public string SheetPath => Path.Combine(DialoguePaths.Conversations(Root, World), "conversations.tsv");

	public void Dispose()
	{
		Directory.Delete(Root, true);
	}

	public void Script(string className)
	{
		Write($"scripts/{className}.cs", "");
		Write($"scripts/{className}.cs.uid", $"uid://{className.ToLowerInvariant()}\n");
	}

	// `path` is under resources/.
	public void Resource(string path, string scriptClass, string body = "")
	{
		string uid = "uid://" + path.Replace('/', '0').Replace(".tres", "").Replace("_", "");
		Write("resources/" + path, $"[gd_resource type=\"Resource\" script_class=\"{scriptClass}\" format=3 uid=\"{uid}\"]\n\n[resource]\n{body}");
	}

	public string Write(string path, string text)
	{
		string full = Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));
		Directory.CreateDirectory(Path.GetDirectoryName(full));
		File.WriteAllText(full, text, new UTF8Encoding(false));
		return full;
	}

	public void Sheet(params string[] rows)
	{
		File.WriteAllText(SheetPath, Header + "\n" + string.Join("\n", rows) + "\n", new UTF8Encoding(false));
	}

	// One sheet row. `npc` names the character, which fills down.
	public static string Row(string key = "", string text = "", string npc = "", string name = "", string description = "", string options = "",
		bool player = false, string to = "", string language = "", string condition = "", string start = "", string complete = "")
	{
		return string.Join("\t", npc, name, description, options, player ? "x" : "", key, to, language, condition, start, complete, text);
	}

	public DialogueCompilation Compile()
	{
		var problems = new DialogueProblemList();
		List<DialogueWorld> worlds = DialogueSheetReader.ReadWorlds(Root, problems);
		return DialogueCompiler.Compile(worlds, new DialogueNameIndex(Root, problems), Root, problems);
	}

	public string Conversation(DialogueCompilation compilation, string character)
	{
		return compilation.Outputs[DialoguePaths.CompiledConversation(Root, World, character)];
	}
}
