using System;
using System.Collections.Generic;
using System.IO;
using static TestTree;

// Every error and warning dialogue can raise, each from the fewest rows that
// raise it: the message, and the row it points at.
static class ProblemTests
{
	// Line 2 is the first row.
	static readonly string Greeting = Row("greeting", "Hi.");

	static void Raises(EDialogueSeverity severity, int line, string message, params string[] rows)
	{
		Shared.Guard(rows);
		DialogueCompilation compilation = Shared.Compile();
		var found = new List<string>();
		foreach (DialogueProblem problem in compilation.Problems.All)
		{
			found.Add($"{problem.Severity} {problem.Where}: {problem.Message}");
			if (problem.Severity != severity || problem.Line != line || !problem.Message.Contains(message))
			{
				continue;
			}
			Check.Equal(line, problem.Row.Line, "row");
			Check.Equal("guard.tsv:" + line, problem.Where, "where");
			Check.Equal(severity == EDialogueSeverity.Error, compilation.Outputs.Count == 0, "an error, and only an error, stops every output");
			return;
		}
		throw new CheckFailed($"no {severity} on line {line} saying '{message}'; got:\n     " + string.Join("\n     ", found));
	}

	static void Error(int line, string message, params string[] rows)
	{
		Raises(EDialogueSeverity.Error, line, message, rows);
	}

	static void Warning(int line, string message, params string[] rows)
	{
		Raises(EDialogueSeverity.Warning, line, message, rows);
	}

	// An action, written in each of the cells one can be written in.
	static void BadAction(string action, string message)
	{
		string asks = Row("greeting", "Hi.", to: "ask");
		Error(2, message, Row("greeting", "Hi.", start: action));
		Error(2, message, Row("greeting", "Hi.", complete: action));
		Error(3, message, asks, Row("ask", "Yes.", player: true, start: action));
		Error(3, message, asks, Row("ask", "Yes.", player: true, complete: "open_shop;" + action));
		Error(3, message, Greeting, Row("entry", to: "greeting", start: action));
	}

	static void BadCondition(string condition, string message)
	{
		Error(2, message, Row("greeting", "Hi.", condition: condition));
		Error(3, message, Row("greeting", "Hi.", to: "ask"), Row("ask", "Yes.", player: true, condition: condition));
		Error(3, message, Greeting, Row("entry", to: "greeting", condition: condition));
	}

	public static void CharacterFields()
	{
		Error(3, "guard is already named at guard.tsv:2", Row("greeting", "Hi.", name: "Bob"), Row(name: "Rob"));
		Error(3, "guard is already described at guard.tsv:2", Row("greeting", "Hi.", description: "Tall"), Row(description: "Short"));
		using var tree = new TestTree();
		tree.Guard(Row(name: "Bob"));
		Check.Equal("guard has no branches", tree.Compile().Problems.All[0].Message, "message");
	}

	public static void Rows()
	{
		Error(2, "blank conversation key with no branch above it", Row("", "Hi."));
		Error(3, "duplicate branch 'greeting' - it is already declared at guard.tsv:2", Greeting, Row("greeting", "Again."));
		Error(3, "this row has no text", Greeting, Row("", start: "open_shop"));
		Error(3, "a player row needs a conversation key", Greeting, Row("", "Yes.", player: true));
	}

	public static void BranchFields()
	{
		string ask = Row("ask", "Yes.", player: true);
		Error(3, "already goes to 'ask' at guard.tsv:2", Row("greeting", "Hi.", to: "ask"), Row("", "More.", to: "ask"), ask);
		Error(3, "already speaks 'scritch' at guard.tsv:2", Row("greeting", "Hi.", language: "scritch"), Row("", "More.", language: "scritch"));
		Error(3, "already has the condition 'npcvar:a' at guard.tsv:2", Row("greeting", "Hi.", condition: "npcvar:a"), Row("", "More.", condition: "npcvar:b"));
		Error(2, "a branch has one condition slot", Row("greeting", "Hi.", condition: "npcvar:a;npcvar:b"));
		Error(3, "already has its options at guard.tsv:2", Row("greeting", "Hi.", options: "undismissable"), Row("", "More.", options: "undismissable"));
		Error(2, "unknown option 'loud' - the options are: undismissable, scripted", Row("greeting", "Hi.", options: "loud"));
		string stray = "options describe an NPC branch";
		Error(3, stray, Greeting, Row("ask", "Yes.", player: true, options: "undismissable"));
		Error(3, stray, Greeting, Row("entry", to: "greeting", options: "undismissable"));
		Error(3, stray, Greeting, Row("shop:greet_trade", "Buy.", options: "undismissable"));
	}

	public static void Responses()
	{
		Error(3, "a response has one condition slot", Row("greeting", "Hi.", to: "ask"), Row("ask", "Yes.", player: true, condition: "npcvar:a;npcvar:b"));
	}

	public static void Entries()
	{
		Error(3, "an 'entry' row has no text of its own", Greeting, Row("entry", "Hi.", to: "greeting"));
		Error(3, "an 'entry' row needs a goto", Greeting, Row("entry"));
		Error(3, "its actions go in 'on start'", Greeting, Row("entry", to: "greeting", complete: "open_shop"));
		Error(3, "an entry has one condition slot", Greeting, Row("entry", to: "greeting", condition: "npcvar:a;npcvar:b"));
		Error(3, "entry goes to 'nowhere', which is not a branch of guard", Greeting, Row("entry", to: "nowhere"));
		Error(2, "guard declares 'entry' rows", Row("greeting", "Hi.", condition: "npcvar:a"), Row("entry", to: "greeting"));
	}

	public static void ShopLines()
	{
		Error(3, "unknown shop moment 'sing' - the moments are: greet_trade", Greeting, Row("shop:sing", "La."));
		Error(3, "'shop:greet_trade' has no text", Greeting, Row("shop:greet_trade"));
		string extra = "a shop row is only its text";
		Error(3, extra, Greeting, Row("shop:greet_trade", "Buy.", to: "greeting"));
		Error(3, extra, Greeting, Row("shop:greet_trade", "Buy.", language: "scritch"));
		Error(3, extra, Greeting, Row("shop:greet_trade", "Buy.", condition: "npcvar:a"));
		Error(3, extra, Greeting, Row("shop:greet_trade", "Buy.", start: "open_shop"));
		Error(3, extra, Greeting, Row("shop:greet_trade", "Buy.", complete: "open_shop"));
		Error(4, "guard already says 'greet_trade' at guard.tsv:3", Greeting, Row("shop:greet_trade", "Buy."), Row("shop:greet_trade", "Sell."));
	}

	public static void Links()
	{
		Error(2, "branch 'greeting' goes to 'ask', which no player row declares", Row("greeting", "Hi.", to: "ask"));
		Error(3, "response goes to 'nowhere', which is not a branch of guard", Row("greeting", "Hi.", to: "ask"), Row("ask", "Yes.", player: true, to: "nowhere"));
		Error(4, "response goes to 'again', which has a condition at guard.tsv:2",
			Row("again", "You.", condition: "npcvar:a"), Row("greeting", "Hi.", to: "ask"), Row("ask", "Yes.", player: true, to: "again"));
		Error(3, "branch 'again' can never open the conversation - 'greeting' above it", Greeting, Row("again", "You.", condition: "npcvar:a"));
		Warning(3, "response group 'ask' is never reached", Greeting, Row("ask", "Yes.", player: true));
		Warning(3, "branch 'aside' is never reached", Greeting, Row("aside", "Psst."));
		using var tree = new TestTree();
		tree.Guard(Greeting, Row("aside", "Psst.", options: "scripted"));
		Check.Equal(0, tree.Compile().Problems.All.Count, "problems for a branch marked as raised by a script");
	}

	public static void Languages()
	{
		string unknown = "unknown language 'elvish'";
		Error(2, unknown, Row("greeting", "Hi.", language: "elvish"));
		Error(3, unknown, Greeting, Row("", "More.", language: "elvish"));
		Error(3, unknown, Row("greeting", "Hi.", to: "ask"), Row("ask", "Yes.", player: true, language: "elvish"));
		BadCondition("understands:elvish>=50%", unknown);
	}

	public static void Conditions()
	{
		BadCondition("is_day", "unknown condition 'is_day' - no .tres by that name in resources/data/dialogue_scripts/conditions/");
		BadCondition("spawn_loot:lantern", "'spawn_loot:lantern' is an action, not a condition");
		BadCondition("understands:scritch", "has no threshold");
		BadCondition("understands:>=50%", "name a language as");
		BadCondition("understands>50%", "an understanding gate is '>=' or '<'");
		BadCondition("understands<=50%", "an understanding gate is '>=' or '<'");
		BadCondition("understands>=lots", "not a whole percent from 0 to 100");
		BadCondition("understands>=101%", "not a whole percent from 0 to 100");
		BadCondition("npcvar:=true", "names no variable");
		BadCondition("npcvar:a>=", "ends on '>=' with nothing after it");
		BadCondition("npcvar:a+=1", "a condition reads one, it does not write it");
		BadCondition("npcvar:a<true", "orders a true/false variable");
		BadCondition("npcvar:a=lots", "compares against 'lots'");
		BadCondition("var:missing", "unknown variable 'missing'");
	}

	public static void Actions()
	{
		BadAction("dance", "unknown action 'dance' - no .tres by that name in resources/data/dialogue_scripts/actions/");
		BadAction("dance:jig", "'dance:jig' is not a command");
		BadAction("understands>=50%", "that is a condition, not an action");
		BadAction("var:missing=true", "unknown variable 'missing'");
		BadAction("npcvar:a", "names a variable but not what to write");
		BadAction("npcvar:a+=lots", "adds 'lots'");
		BadAction("npcvar:a>=1", "an action writes");
		BadAction("npcvar:a=lots", "writes 'lots'");
		BadAction("spawn_loot:", "names no item");
		BadAction("spawn_loot:lantern 2 3", "more than an item and a count");
		BadAction("spawn_loot:lantern 0", "has a count of '0'");
		BadAction("spawn_loot:crown", "unknown item 'crown'");
		BadAction("start_quest:", "must name exactly one quest");
		BadAction("start_quest:none", "unknown quest 'none'");
		BadAction("complete_quest:none", "unknown quest 'none'");
		BadAction("add_status:", "must name one status effect");
		BadAction("add_status:none", "unknown status effect 'none'");
		BadAction("behavior:", "must name one behavior node");
		BadAction("reappear:", "must name one place");
		BadAction("disable:", "must name one entity");
		BadAction("enable:", "must name one entity");
	}

	public static void Lessons()
	{
		BadAction("teach:", "names nothing");
		BadAction("teach:song tune", "teaches a 'song'");
		BadAction("teach:item", "names a kind but nothing to teach");
		BadAction("teach:item lantern 2", "more than a kind and a name");
		BadAction("teach:language scritch 10% 5%", "a partial lesson is");
		BadAction("teach:language scritch 0%", "say how much of the language");
		foreach (CommandDescriptor lesson in CommandRegistry.Actions)
		{
			if (lesson.Kind != null)
			{
				BadAction($"teach:{lesson.Kind} none", $"unknown {lesson.Kind} 'none'");
			}
		}
	}

	public static void Variables()
	{
		using var tree = new TestTree();
		tree.Resource("data/worlds/shared/script_variables/clash.tres", "ScriptVariableData", "id = &\"guard_met\"\n");
		tree.Guard(Row("greeting", "Hi.", start: "npcvar:met=true"));
		DialogueProblemList problems = tree.Compile().Problems;
		Check.Equal(1, problems.Errors, "errors");
		Check.True(problems.All[0].Message.StartsWith("npcvar 'guard_met' collides with a variable authored in"), problems.All[0].Message);
	}

	public static void ASeparatorAloneIsAnEmptyCell()
	{
		using var tree = new TestTree();
		tree.Guard(Row("greeting", "Hi.", condition: ";", start: ";", options: ";"));
		Check.Equal(0, tree.Compile().Problems.All.Count, "problems");
	}

	public static void Ids()
	{
		Error(2, "'Guard 1' is not an id", Row("greeting", "Hi.", id: "Guard 1"));
		Error(2, "id 'guard_name' is the key of guard's own name", Row("greeting", "Hi.", id: "guard_name"));
		Error(4, "id 'guard_a' is already used at guard.tsv:2", Row("greeting", "Hi.", id: "guard_a"), "", Row("", "More.", id: "guard_a"));

		using var tree = new TestTree();
		tree.Write("resources/localization/english/hike_strings.tsv", "key\tvalue\nmenu_quit\tQuit\n");
		tree.Write("resources/data/worlds/shared/localization/english.tsv", "key\tvalue\r\nsign_keep_out\tKeep out\r\n");
		tree.Guard(Row("greeting", "Hi.", id: "guard_a"), Row("", "Go.", id: "sign_keep_out"));
		string other = tree.Write("resources/data/worlds/zworld/conversations/witch.tsv", Header + "\n" + Row("greeting", "Hi.", id: "guard_a") + "\n" + Row("", "Hi.", id: "menu_quit"));
		IReadOnlyList<DialogueProblem> problems = tree.Compile().Problems.All;
		Check.Equal("guard.tsv:3 id 'sign_keep_out' is already a text key in res://resources/data/worlds/shared/localization/english.tsv", $"{problems[0].Where} {problems[0].Message}", "a sign's text");
		Check.True(problems[1].Where == "witch.tsv:2" && problems[1].Message.StartsWith("id 'guard_a' is already used at guard.tsv:2"), "across worlds: " + problems[1].Message);
		Check.True(problems[2].Message.EndsWith("in res://resources/localization/english/hike_strings.tsv"), problems[2].Message);

		File.Move(other, other.Replace("witch", "guard"));
		Check.True(tree.Compile().Problems.All[0].Message.StartsWith("testworld already has a character called 'guard'"), "one character name in two worlds");
	}

	public static void MissingWorldsFolder()
	{
		var problems = new DialogueProblemList();
		DialogueReader.ReadWorlds(Path.Combine(Path.GetTempPath(), "hike_no_such_repo"), problems);
		Check.Equal(1, problems.Errors, "errors");
		Check.True(problems.All[0].Message.StartsWith("worlds folder not found"), problems.All[0].Message);
	}

	public static void MissingSidecarIsReportedOnce()
	{
		using var tree = new TestTree();
		tree.Guard(Greeting);
		tree.Character("witch", Row("b", "Hi."));
		File.Delete(Path.Combine(tree.Root, "scripts", "ConversationLine.cs.uid"));
		File.Delete(Path.Combine(tree.Root, "scripts", "ScriptVariableData.cs.uid"));
		DialogueCompilation compilation = tree.Compile();
		Check.Equal(2, compilation.Problems.Errors, "errors");
		Check.Equal("no .cs.uid sidecar found for ConversationLine - run tools/validate_uids --fix", compilation.Problems.All[0].Message, "message");
		Check.Equal(0, compilation.Outputs.Count, "outputs");
	}

	public static void UnreadableFilesAreReported()
	{
		using var tree = new TestTree();
		tree.Guard(Row("greeting", "Hi.", start: "spawn_loot:lantern"));
		string item = Path.Combine(tree.Root, "resources", "data", "items", "lantern.tres");
		using var hold = new FileStream(item, FileMode.Open, FileAccess.Read, FileShare.None);
		DialogueProblemList problems = tree.Compile().Problems;
		Check.Equal(1, problems.Warnings, "warnings");
		Check.True(problems.All[0].Message.StartsWith("cannot read this file"), problems.All[0].Message);
		Check.True(problems.All[1].Message.StartsWith("unknown item 'lantern'"), problems.All[1].Message);
	}
}
