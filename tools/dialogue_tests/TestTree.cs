using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// A throwaway repo in the temp folder with one of everything dialogue can name,
// deleted on Dispose. Its scripts are empty: only their .cs.uid matters here.
sealed class TestTree : IDisposable
{
	public const string World = "testworld";
	public static readonly string Header = string.Join("\t", DialogueColumns.Names);

	public readonly string Root = Path.Combine(Path.GetTempPath(), "hike_dialogue_tests_" + Guid.NewGuid().ToString("N"));

	public TestTree()
	{
		foreach (string className in TresContent.Defaults.Keys)
		{
			Script(className);
		}
		Script("TeachableConcept");
		Resource("languages/scritch.tres", "LanguageData", "id = &\"scritch\"\ndisplayName = \"Scritchy\"\n");
		Resource("languages/common.tres", "LanguageData", "id = &\"common\"\n");
		Resource("data/gui/controls.tres", "ControlSetData", "id = &\"sneak\"\n");
		Resource("data/items/lantern.tres", "ItemData");
		Resource("data/worlds/shared/quests/find_man.tres", "QuestData");
		Resource("data/status/trait_chef.tres", "StatusEffectData");
		Resource("data/regions/swamp.tres", "RegionData");
		Resource("data/species/goblin.tres", "SpeciesData");
		Resource("data/worlds/shared/script_variables/bridge.tres", "ScriptVariableData", "id = &\"bridge_down\"\n");
		Resource("data/dialogue_scripts/actions/open_shop.tres", "OpenShopAction");
		Resource("data/dialogue_scripts/actions/recruit_to_party.tres", "RecruitToPartyAction");
		Resource("data/dialogue_scripts/actions/kill_speaker.tres", "KillSpeakerAction");
		Resource("data/dialogue_scripts/actions/teach_scritch.tres", "TeachAction");
		Resource("data/dialogue_scripts/conditions/is_night.tres", "NightCondition");
		Directory.CreateDirectory(DialoguePaths.Conversations(Root, World));
	}

	// One tree for the many tests that only change the dialogue, deleted at exit.
	public static readonly TestTree Shared = MakeShared();

	static TestTree MakeShared()
	{
		var tree = new TestTree();
		AppDomain.CurrentDomain.ProcessExit += (_, _) => tree.Dispose();
		return tree;
	}

	public string PathOf(string character)
	{
		return DialoguePaths.Dialogue(Root, World, character);
	}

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

	// The dialogue of a character called guard, whom most tests make do with.
	public void Guard(params string[] rows)
	{
		Character("guard", rows);
	}

	public void Character(string name, params string[] rows)
	{
		File.WriteAllText(PathOf(name), Header + "\n" + string.Join("\n", rows) + "\n", new UTF8Encoding(false));
	}

	public static string Row(string key = "", string text = "", string id = "", string name = "", string description = "", string options = "",
		bool player = false, string to = "", string language = "", string condition = "", string start = "", string complete = "", string notes = "")
	{
		return string.Join("\t", id, name, description, options, player ? "x" : "", key, to, language, condition, start, complete, notes, text);
	}

	public List<DialogueWorld> Read(DialogueProblemList problems)
	{
		return DialogueReader.ReadWorlds(Root, problems);
	}

	// What the build does, without writing: rows with no id get one in memory only.
	public DialogueCompilation Compile()
	{
		var problems = new DialogueProblemList();
		List<DialogueWorld> worlds = Read(problems);
		var index = new DialogueNameIndex(Root, problems);
		HashSet<string> taken = DialogueIds.Taken(worlds, index);
		worlds.ForEach(w => w.Documents.ForEach(d => DialogueIds.AssignMissing(d, taken)));
		return DialogueCompiler.Compile(worlds, index, Root, problems);
	}

	public string Conversation(DialogueCompilation compilation, string character)
	{
		return compilation.Outputs[DialoguePaths.CompiledConversation(Root, World, character)];
	}
}
