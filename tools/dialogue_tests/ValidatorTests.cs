using System;
using System.Collections.Generic;
using System.Linq;
using static TestTree;

// What DialogueValidator says about dialogue that is well formed, and what it
// must stay quiet about.
static class ValidatorTests
{
	const string NoChoice = "has no choice to offer";
	const string Repeats = "happens again every time";
	const string ByCancelling = "again and again by cancelling";
	const string NeverLeave = "the player can never leave";
	const string NeverReached = "is never reached";
	const string NeverWritten = "is tested but never written";
	const string NeverRead = "is written but never read";
	const string WrongLanguage = "they never see it";

	static List<string> ProblemsOf(TestTree tree)
	{
		return tree.Compile().Problems.All.Select(p => $"{p.Severity} {p.Where}: {p.Message}").ToList();
	}

	// Exactly one problem says `message`, on `line` of guard.tsv.
	static string Warns(int line, string message, params string[] rows)
	{
		Shared.Guard(rows);
		return Finds(Shared, $"Warning guard.tsv:{line}: ", message);
	}

	static string Finds(TestTree tree, string start, string message)
	{
		List<string> all = ProblemsOf(tree);
		List<string> found = all.FindAll(p => p.Contains(message));
		Check.True(found.Count == 1 && found[0].StartsWith(start), $"expected '{start}...{message}' once; got:\n     " + string.Join("\n     ", all));
		return found[0];
	}

	static void Quiet(string message, params string[] rows)
	{
		Shared.Guard(rows);
		Silent(Shared, message);
	}

	// Any error would keep most checks from running at all.
	static void Silent(TestTree tree, string message)
	{
		List<string> all = ProblemsOf(tree);
		Check.True(!all.Exists(p => p.Contains(message) || p.StartsWith("Error")), $"expected nothing saying '{message}'; got:\n     " + string.Join("\n     ", all));
	}

	static string Ask(string to = "", string condition = "", string complete = "", string start = "", string text = "Yes.", string language = "", string group = "ask")
	{
		return Row(group, text, player: true, to: to, condition: condition, complete: complete, start: start, language: language);
	}

	static readonly string Greeting = Row("greeting", "Hi.", to: "ask");

	// ---- Text -----------------------------------------------------------------

	public static void CharactersTheFontLacks()
	{
		Shared.Guard(Row("greeting", "Caf\u00e9 - 5\u00b0, \u00ab\u0161\u00bb \u20ac."));
		Silent(Shared, "font");
		Shared.Guard(Row("greeting", "Hi."), Row("", "To the \u2192 east."));
		Finds(Shared, "Error guard.tsv:3: ", "the game's font cannot draw '\u2192' (U+2192)");
		Shared.Guard(Row("greeting", "Smile \U0001F600"));
		Finds(Shared, "Error guard.tsv:2: ", "(U+1F600)");
		Shared.Guard(Row("greeting", "Hi.", name: "B\u014db\u2605"));
		Finds(Shared, "Error guard.tsv:2: ", "(U+2605)");
		Shared.Guard(Row("greeting", "Hi.", description: "\u2605"));
		Finds(Shared, "Error guard.tsv:2: ", "(U+2605)");
		// Notes are never shown.
		Shared.Guard(Row("greeting", "Hi.", notes: "\u2605"));
		Silent(Shared, "font");
	}

	public static void Markup()
	{
		Warns(2, "span left open (missing '[/lang]')", Row("greeting", "[lang:scritch]Hi."));
		Warns(2, "'[/lang]' with no matching open span", Row("greeting", "Hi.[/lang]"));
		Warns(2, "'[lang:' inside another span", Row("greeting", "[narrate]He [lang:scritch]hums[/narrate]"));
		Warns(2, "'[narrate]' inside another span", Row("greeting", "[lang:scritch]He [narrate]hums[/narrate]"));
		Warns(2, "unknown language id 'elvish'", Row("greeting", "[lang:elvish]Hi.[/lang]"));
		Warns(2, "unterminated '[lang:' tag", Row("greeting", "Hi [lang:scritch"));
		Warns(2, "[input:jump]: no control has that id", Row("greeting", "Use [input:jump]."));
		Warns(2, "unknown token starting '[player'", Row("greeting", "Hi [player]."));
		Warns(3, "span left open", Greeting, Ask(text: "[narrate]Nod."));
		Warns(3, "span left open", Greeting, Row("shop:greet_trade", "[narrate]Nod."), Ask());
		Shared.Guard(Row("greeting", "[lang:common]Hi[/lang] [player_name], [lang:scritch]use[/lang] [input:sneak]. [narrate]He nods.[/narrate] [1]"));
		Check.Equal(0, ProblemsOf(Shared).Count, "problems with good markup");
	}

	public static void CountsWords()
	{
		void Words(int expected, string text)
		{
			Check.Equal(expected, TextMarkup.CountWords(text), $"words in '{text}'");
		}
		Words(0, "");
		Words(0, "... - !");
		Words(3, " It's  well-made, no? ");
		Words(2, "one\\ntwo");
		Words(4, "[lang:scritch]Hey[/lang], [player_name]: press [input:sneak].");
		Words(2, "[narrate]He nods.[/narrate]");
		Words(1, "[lang:common]Sanc[/lang]tuary");
		Words(1, "[lang:");
	}

	public static void Lengths()
	{
		static string Line(int words) => string.Join(" ", Enumerable.Repeat("word", words)) + ".";
		Shared.Guard(Row("greeting", Line(18), to: "ask"), Row("", Line(19)), Row("", Line(25)), Row("", Line(26)),
			Row("ask", Line(19), player: true), Row("shop:greet_trade", Line(26)));
		DialogueCompilation compilation = Shared.Compile();
		Check.Equal("3 OverTarget, 4 OverTarget, 5 OverCeiling, 6 OverTarget, 7 OverCeiling",
			string.Join(", ", compilation.Problems.All.Select(p => $"{p.Row.Line} {p.Length}")), "lines over a limit");
		Check.Equal("19 words - aim for 18 or fewer", compilation.Problems.All[0].Message, "over the target");
		Check.Equal("26 words - the limit is 25, so split this line", compilation.Problems.All[2].Message, "over the ceiling");
		Check.True(compilation.Outputs.Count > 0, "a long line does not fail the build");

		var problems = new DialogueProblemList();
		var limits = new DialogueLimits { TargetWords = 25, CeilingWords = 30 };
		DialogueCompiler.Check(Shared.Read(problems), new DialogueNameIndex(Shared.Root, problems), problems, limits);
		Check.Equal(2, problems.All.Count(p => p.Length == ELineLength.OverTarget), "lines over a target of 25");
		Check.Equal(2, problems.All.Count, "problems with a ceiling of 30");
	}

	// ---- Reachability ---------------------------------------------------------

	public static void Unreached()
	{
		string hub = Row("greeting", "Hi.");
		// Only the first of what a lost branch leads to.
		Warns(3, NeverReached, hub, Row("aside", "Psst.", to: "whisper"), Ask("deeper", group: "whisper"), Row("deeper", "Shh."));
		// Two branches that lead only to each other.
		Warns(3, "branch 'left' " + NeverReached, hub, Row("left", "L.", to: "go_right"), Ask("right", group: "go_right"),
			Row("right", "R.", to: "go_left"), Ask("left", group: "go_left"));
		Quiet(NeverReached, hub, Row("aside", "Psst.", options: "scripted", to: "whisper"), Ask("deeper", group: "whisper"), Row("deeper", "Shh."));
	}

	public static void Loops()
	{
		string trap = Row("greeting", "Hi.", to: "ask", options: "undismissable");
		string deeper = Row("deeper", "More.", to: "ask", options: "undismissable");
		Warns(2, NeverLeave, trap, Ask("greeting"));
		Warns(2, NeverLeave, trap, Ask("deeper"), Row("deeper", "More.", to: "back", options: "undismissable"), Ask("greeting", group: "back"));
		// The way in is not the loop.
		Warns(4, NeverLeave, trap, Ask("deeper"), deeper);
		Warns(4, NeverLeave, trap, Ask("deeper"), Row("deeper", "More.", to: "stay", options: "undismissable"), Ask("deeper", group: "stay"));
		Quiet(NeverLeave, trap, Ask("deeper"), deeper, Ask());
		Quiet(NeverLeave, trap, Ask("deeper"), Row("deeper", "More.", to: "ask"));
		Quiet(NeverLeave, trap, Ask("deeper", complete: "open_shop"), deeper);
		Quiet(NeverLeave, trap, Ask("deeper"), Row("deeper", "More.", to: "ask", options: "undismissable", start: "kill_speaker"));
		// A way out that is only sometimes there.
		Quiet(NeverLeave, trap, Ask("deeper"), deeper, Ask(condition: "npcvar:done"));
	}

	// ---- Variables ------------------------------------------------------------

	public static void VariablesHalfUsed()
	{
		Warns(3, $"variable 'guard_met' {NeverWritten}", Greeting, Ask(condition: "npcvar:met"), Ask());
		Warns(2, $"variable 'guard_met' {NeverRead}", Row("greeting", "Hi.", start: "npcvar:met=true"));
		Quiet("variable '", Row("greeting", "Hi.", to: "ask", start: "npcvar:met=true"), Ask(condition: "npcvar:met"), Ask());
		// With an error standing, the other half may be in the broken row.
		Shared.Guard(Greeting, Ask(condition: "npcvar:met"), Ask(complete: "npcvar:met"));
		Check.Equal(1, ProblemsOf(Shared).Count, "problems beside a broken write");
	}

	public static void VariablesUsedElsewhere()
	{
		using var tree = new TestTree();
		string tests = Row("greeting", "Hi.", to: "ask");
		tree.Guard(tests, Ask(condition: "var:bridge_down"), Ask(condition: "var:bridge_down=false"));
		Finds(tree, "Warning guard.tsv:3: ", NeverWritten);
		tree.Character("witch", Row("greeting", "Hi.", start: "var:bridge_down=true"));
		Silent(tree, NeverWritten);
		tree.Character("witch", Row("greeting", "Hi."));
		tree.Write("scripts/world.cs", "const string Down = \"bridge_down\";");
		Silent(tree, NeverWritten);
		tree.Write("scripts/world.cs", "// not bridge_down_now");
		Finds(tree, "Warning guard.tsv:3: ", NeverWritten);
		tree.Write("scenes/bridge.tscn", "disabledVariable = &\"bridge_down\"\n");
		Silent(tree, NeverWritten);
	}

	public static void OrderingATrueFalseVariable()
	{
		Warns(3, "'bridge_down' is a true/false variable", Greeting, Ask(condition: "var:bridge_down>=2"), Ask());
		Quiet("true/false variable", Greeting, Ask(condition: "var:bridge_down!=true"), Ask(condition: "npcvar:count>=2", complete: "npcvar:count+=1"), Ask());
	}

	// ---- Empty choosers -------------------------------------------------------

	public static void EmptyChooser()
	{
		string says = Warns(3, NoChoice, Greeting, Ask("map", "npcvar:map=false"), Row("map", "Here.", to: "ask", complete: "npcvar:map=true"));
		Check.True(says.Contains("'ask' has no choice to offer when npcvar:map is true"), says);
		says = Warns(3, NoChoice, Greeting, Ask(condition: "npcvar:count>=2", complete: "npcvar:count+=1"));
		Check.True(says.Contains("when npcvar:count is 0,"), says);
		says = Warns(3, NoChoice, Greeting, Ask(condition: "understands:scritch>=40%"));
		Check.True(says.Contains("when the player knows 0% of scritch"), says);
		// Two conditions that leave a gap between them.
		says = Warns(3, NoChoice, Greeting, Ask(condition: "understands:scritch>=60%"), Ask(condition: "understands:scritch<40%"));
		Check.True(says.Contains("when the player knows 40% of scritch"), says);
		says = Warns(3, NoChoice, Greeting, Ask(condition: "npcvar:a"), Ask(condition: "npcvar:b", complete: "npcvar:a=true;npcvar:b=true"));
		Check.True(says.Contains("npcvar:a is false and npcvar:b is false"), says);
		// A script changes this one.
		using var tree = new TestTree();
		tree.Write("scripts/world.cs", "\"bridge_down\"");
		tree.Guard(Greeting, Ask(condition: "var:bridge_down=false"));
		Finds(tree, "Warning guard.tsv:3: ", "when var:bridge_down is true");
	}

	public static void ChooserThatIsNeverEmpty()
	{
		string write = Row("", "Now.", complete: "npcvar:a=true;npcvar:count+=1");
		Quiet(NoChoice, Greeting, write, Ask(condition: "npcvar:a"), Ask());
		Quiet(NoChoice, Greeting, write, Ask(condition: "npcvar:a"), Ask(condition: "npcvar:a=false"));
		Quiet(NoChoice, Greeting, write, Ask(condition: "npcvar:a"), Ask(condition: "npcvar:a!=true"));
		Quiet(NoChoice, Greeting, write, Ask(condition: "npcvar:count>=2"), Ask(condition: "npcvar:count<2"));
		Quiet(NoChoice, Greeting, write, Ask(condition: "npcvar:count>3"), Ask(condition: "npcvar:count<=3"));
		Quiet(NoChoice, Greeting, Ask(condition: "understands>=60%"), Ask(condition: "understands<60%"));
		Quiet(NoChoice, Greeting, Ask(condition: "understands:common>=60%"));
		// Always written on the way in.
		Quiet(NoChoice, Greeting, write, Ask(condition: "npcvar:a"));
		// Only reached by a choice or an opening with the same condition.
		Quiet(NoChoice, Greeting, Ask(), Ask("inner", "npcvar:a", start: "npcvar:a=true"), Row("inner", "In.", to: "more"), Ask(group: "more", condition: "npcvar:a"));
		Quiet(NoChoice, Row("again", "You.", to: "ask", condition: "npcvar:a"), Row("greeting", "Hi.", complete: "npcvar:a=true"), Ask(condition: "npcvar:a"));
	}

	public static void ChoosersItCannotJudge()
	{
		Quiet(NoChoice, Greeting, Ask(condition: "is_night"));
		Quiet(NoChoice, Greeting, Ask(condition: "npcvar:a", start: "npcvar:a=true"), Ask(condition: "is_night"));
		// The speaker's language may be the named one.
		Quiet(NoChoice, Greeting, Ask(condition: "understands>=60%"), Ask(condition: "understands:scritch<60%"));
		// A file that may teach the language.
		Quiet(NoChoice, Greeting, Row("", "Listen.", start: "teach_scritch"), Ask(condition: "understands:scritch>=10%"));
		// What the script checked before opening it is not known.
		Quiet(NoChoice, Row("greeting", "Hi.", start: "npcvar:a=true"), Row("reward", "Here.", to: "ask", options: "scripted"), Ask(condition: "npcvar:a"));
	}

	public static void LessonsAddUp()
	{
		string lesson = Row("", "Listen.", start: "teach:language scritch 50%");
		Quiet(NoChoice, Greeting, lesson, Ask(condition: "understands:scritch>=50%"));
		Warns(4, NoChoice, Greeting, lesson, Ask(condition: "understands:scritch>=60%"));
		Quiet(NoChoice, Greeting, Row("", "Listen.", start: "teach:language scritch"), Ask(condition: "understands:scritch>=100%"));
	}

	// ---- Repeats --------------------------------------------------------------

	const string Gift = "spawn_loot:lantern";

	public static void RepeatableGifts()
	{
		string says = Warns(3, Repeats, Greeting, Ask(complete: Gift));
		Check.True(says.Contains($"'{Gift}' happens again every time the player picks this choice"), says);
		Warns(3, Repeats, Greeting, Ask("greeting", complete: Gift));
		Warns(3, Repeats, Greeting, Ask(start: Gift));
		Warns(3, "'npcvar:count+=1' happens again", Greeting, Ask(complete: "npcvar:count+=1"));
		Warns(2, "every time this line is reached", Row("greeting", "Hi.", complete: Gift));
		Warns(3, "every time the conversation opens this way", Row("greeting", "Hi."), Row("entry", to: "greeting", start: Gift));
		// A flag that does not guard it.
		Warns(4, Repeats, Greeting, Ask("give"), Row("give", "Here.", complete: Gift + ";npcvar:given=true"), Ask(condition: "npcvar:given"));
		// One that is set back again.
		Warns(3, Repeats, Greeting, Ask(condition: "npcvar:given=false", complete: Gift + ";npcvar:given=true"), Ask(complete: "npcvar:given=false"));
		// A script opens it, and the choices lead round.
		Warns(4, Repeats, Row("greeting", "Hi."), Row("reward", "Here.", to: "ask", options: "scripted"), Ask("reward", complete: Gift));
	}

	public static void GiftsGivenOnce()
	{
		string bye = Ask();
		Quiet(Repeats, Greeting, Ask(condition: "npcvar:given=false", complete: Gift + ";npcvar:given=true"), bye);
		Quiet(Repeats, Greeting, Ask("give", "npcvar:given!=true"), Row("give", "Here.", complete: "npcvar:given=true;" + Gift), bye);
		// Guarded by which way the conversation opens.
		Quiet(Repeats, Row("again", "You.", condition: "npcvar:given"), Row("greeting", "Hi.", complete: Gift + ";npcvar:given=true"));
		// As often as a counter allows.
		Quiet(Repeats, Greeting, Ask(condition: "npcvar:count<3", complete: Gift + ";npcvar:count+=1"), bye);
		Quiet(Repeats, Greeting, Ask(condition: "understands:scritch<50%", language: "common", complete: Gift + ";teach:language scritch"), bye);
		// The speaker is gone.
		Quiet(Repeats, Greeting, Ask(complete: Gift + ";recruit_to_party"), bye);
		Quiet(Repeats, Row("greeting", "Ugh.", complete: "kill_speaker;" + Gift));
		// Not reached again unless a script says so.
		Quiet(Repeats, Row("greeting", "Hi."), Row("reward", "Here.", options: "scripted", complete: Gift));
		// Counting visits is meant to happen every time.
		Quiet(Repeats, Row("greeting", "Hi.", start: "npcvar:visits+=1"));
	}

	public static void ActionsSafeToRepeat()
	{
		foreach (string action in new[] { "npcvar:met=true", "teach:item lantern", "start_quest:find_man", "open_shop", "add_status:trait_chef", "disable:door" })
		{
			Quiet(Repeats, Greeting, Ask(complete: action));
		}
	}

	public static void GiftsRepeatedByCancelling()
	{
		string bye = Ask();
		string give = Ask("give", "npcvar:given=false");
		Warns(4, ByCancelling, Greeting, give, Row("give", "Here.", start: Gift), Row("", "Bye.", complete: "npcvar:given=true"), bye);
		Quiet(ByCancelling, Greeting, give, Row("give", "Here.", start: Gift, options: "undismissable"), Row("", "Bye.", complete: "npcvar:given=true"), bye);
		Quiet(ByCancelling, Greeting, give, Row("give", "Here.", start: Gift + ";npcvar:given=true"), Row("", "Bye."), bye);
	}

	// ---- Languages ------------------------------------------------------------

	public static void ChoicesHiddenFromWhoNeedsThem()
	{
		const string question = "Do you speak the common tongue?";
		Warns(3, WrongLanguage, Greeting, Ask(text: question));
		Warns(3, WrongLanguage, Row("greeting", "Hi.", to: "ask", language: "scritch"), Ask(text: question));
		Warns(3, WrongLanguage, Greeting, Ask(condition: "understands<30%"), Ask());
		Warns(3, WrongLanguage, Greeting, Ask(condition: "understands:scritch<30%", language: "scritch"), Ask());
		Quiet(WrongLanguage, Greeting, Ask(text: question, language: "common"));
		// Asked in another tongue on purpose.
		Quiet(WrongLanguage, Greeting, Ask(text: question, language: "scritch"));
		Quiet(WrongLanguage, Row("greeting", "Hi.", to: "ask", language: "common"), Ask(text: question), Ask(condition: "understands<30%"));
		Quiet(WrongLanguage, Greeting, Ask(condition: "understands<30%", language: "common"), Ask(condition: "understands>=30%"));
		// The player has been speaking common since an earlier choice.
		Quiet(WrongLanguage, Greeting, Ask("more", language: "common"), Row("more", "Hm.", to: "deeper"), Ask(text: question, group: "deeper"));
		Quiet(WrongLanguage, Greeting, Ask(text: "You speak well, for a common guard."));
	}

	// ---- The real content -----------------------------------------------------

	// Its warnings come and go with the writing; what must hold is that it
	// compiles and that every problem can be jumped to.
	public static void RealContent()
	{
		var problems = new DialogueProblemList();
		List<DialogueWorld> worlds = DialogueReader.ReadWorlds(Check.RepoRoot, problems);
		DialogueCompiler.Check(worlds, new DialogueNameIndex(Check.RepoRoot, problems), problems);
		Check.Equal(0, problems.Errors, "errors");
		foreach (DialogueProblem problem in problems.All)
		{
			Check.True(problem.Row != null, $"no row for: {problem.Message}");
		}
	}
}
