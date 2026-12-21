using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using static TestTree;

// The command registry: that it matches the action classes it describes, that
// placement hooks can keep relying on it, and how commands parse and read.
static class CommandTests
{
	static ActionCommand Action(string token)
	{
		ActionCommand command = ActionCommand.Parse(token, out string error);
		Check.True(command != null, $"{token}: {error}");
		return command;
	}

	static ActionCommand Condition(string token)
	{
		ActionCommand command = ActionCommand.ParseCondition(token, out string error);
		Check.True(command != null, $"{token}: {error}");
		return command;
	}

	static IEnumerable<CommandDescriptor> All()
	{
		foreach (CommandDescriptor descriptor in CommandRegistry.Actions)
		{
			yield return descriptor;
		}
		foreach (CommandDescriptor descriptor in CommandRegistry.Conditions)
		{
			yield return descriptor;
		}
	}

	// ---- Against the C# classes -----------------------------------------------

	// Class name -> source without comments, for every subclass of an action or a
	// condition.
	static Dictionary<string, string> Classes()
	{
		var classes = new Dictionary<string, string>();
		foreach (string path in Directory.EnumerateFiles(Path.Combine(Check.RepoRoot, "scripts"), "*.cs", SearchOption.AllDirectories))
		{
			string source = Regex.Replace(File.ReadAllText(path), @"//[^\n]*", "");
			foreach (Match match in Regex.Matches(source, @"\bclass (\w+)\s*:\s*Conversation(Action|Condition)\b"))
			{
				classes[match.Groups[1].Value] = source;
			}
		}
		return classes;
	}

	public static void EveryClassHasADescriptor()
	{
		Dictionary<string, string> classes = Classes();
		Check.True(classes.Count >= 19, "too few classes found");
		foreach (string name in classes.Keys)
		{
			Check.True(CommandRegistry.ForClass(name) != null, $"{name} has no descriptor in CommandRegistry");
		}
		foreach (CommandDescriptor descriptor in All())
		{
			Check.True(descriptor.ClassName == null || classes.ContainsKey(descriptor.ClassName), $"{descriptor.ClassName} is registered but is no action or condition class");
		}
	}

	// What the descriptor says about a class, against what its Execute does.
	public static void BehaviorMatchesTheSource()
	{
		foreach (KeyValuePair<string, string> pair in Classes())
		{
			if (!pair.Value.Contains("void Execute("))
			{
				continue;
			}
			CommandDescriptor descriptor = CommandRegistry.ForClass(pair.Key);
			EConversationFlow flow = pair.Value.Contains("controller?.Close()") ? EConversationFlow.Closes
				: pair.Value.Contains("controller?.Hold()") ? EConversationFlow.Holds
				: EConversationFlow.Continues;
			Check.Equal(flow, descriptor.Flow, $"{pair.Key} flow");
			bool speaker = Regex.IsMatch(pair.Value, @"ctx\.(speaker|conversation)\b|controller\?\.Vocalize\(");
			Check.Equal(speaker, descriptor.NeedsSpeaker, $"{pair.Key} needs a speaker");
		}
	}

	// The writer leaves a property out by its default, and TresContent has to know it.
	public static void EveryWrittenPropertyHasAKnownDefault()
	{
		void Known(CommandResource resource)
		{
			foreach (CommandField field in resource.Fields)
			{
				Check.True(TresContent.Defaults.TryGetValue(resource.ClassName, out IReadOnlyDictionary<string, string> row) && row.ContainsKey(field.Property),
					$"TresContent.Defaults has no {resource.ClassName}.{field.Property}");
				if (field.Child != null)
				{
					Known(field.Child);
				}
			}
		}
		foreach (CommandDescriptor descriptor in All())
		{
			if (descriptor.Prefix != null)
			{
				Known(descriptor.Resource);
			}
		}
	}

	public static void OperatorsAreTheEnumsOrdinals()
	{
		string source = File.ReadAllText(Path.Combine(Check.RepoRoot, "scripts", "data", "scripting", "ScriptVarOps.cs"));
		string[] Members(string name)
		{
			return Regex.Replace(Regex.Match(source, $@"enum {name}\s*\{{([^}}]*)\}}").Groups[1].Value, @"\s", "").Trim(',').Split(',');
		}
		void Writes(ActionCommand command, string op, int operand)
		{
			string[] members = Members(command.Descriptor.ClassName == "SetScriptVarAction" ? "EScriptVarSetOp" : "EScriptVarCompareOp");
			CommandField[] fields = command.Descriptor.Resource.Fields;
			Check.Equal($"{op} {operand}", $"{members[(int)command.ValueOf(fields[1])]} {command.ValueOf(fields[2])}", command.Token);
		}
		Writes(Action("var:a=true"), "Set", 1);
		Writes(Action("var:a=FALSE"), "Set", 0);
		Writes(Action("npcvar:a==3"), "Set", 3);
		Writes(Action("npcvar:a+=-2"), "Add", -2);
		Writes(Condition("var:a"), "IsTrue", 0);
		Writes(Condition("var:a=true"), "IsTrue", 0);
		Writes(Condition("var:a!=false"), "IsTrue", 0);
		Writes(Condition("var:a=false"), "IsFalse", 0);
		Writes(Condition("var:a!=true"), "IsFalse", 0);
		Writes(Condition("npcvar:a==2"), "Equal", 2);
		Writes(Condition("npcvar:a!=2"), "NotEqual", 2);
		Writes(Condition("npcvar:a>2"), "GreaterThan", 2);
		Writes(Condition("npcvar:a>=2"), "GreaterOrEqual", 2);
		Writes(Condition("npcvar:a<2"), "LessThan", 2);
		Writes(Condition("npcvar:a<=2"), "LessOrEqual", 2);
	}

	// ---- Placement hooks ------------------------------------------------------

	// Baked .hike files hold these numbers. Add a line; never change one.
	public static void HookIdsNeverChange()
	{
		var ids = new List<string>();
		foreach (CommandDescriptor descriptor in All())
		{
			if (descriptor.HookId is int id)
			{
				ids.Add($"{id} {descriptor.Prefix ?? "file"}");
				Check.True(CommandRegistry.ForHook(id) == descriptor, $"hook id {id} is used twice");
				Check.True(!descriptor.NeedsSpeaker, $"{descriptor.Form} needs a speaker, and a placement has none");
			}
		}
		Check.Equal("0 var:, 3 start_quest:, 4 complete_quest:, 8 disable:, 9 enable:, 10 add_status:, 7 file", string.Join(", ", ids), "hook ids");
		Check.True(CommandRegistry.ForHook(1) == null, "a retired id is nothing");
	}

	// HookCommand has room for one name, one operator and one whole number, and
	// builds one resource with nothing inside it.
	public static void HookCommandsFitWhatAHikeStores()
	{
		foreach (CommandDescriptor descriptor in CommandRegistry.Actions)
		{
			if (descriptor.HookId == null)
			{
				continue;
			}
			int names = 0;
			int numbers = 0;
			foreach (CommandParameter parameter in descriptor.Parameters)
			{
				Check.True(parameter.Type != ECommandParameter.Percent && parameter.Type != ECommandParameter.Language, $"{descriptor.Form}: hooks cannot hold a {parameter.Type}");
				bool number = parameter.Type is ECommandParameter.Value or ECommandParameter.Number;
				numbers += number ? 1 : 0;
				names += number || parameter.Type == ECommandParameter.Operator ? 0 : 1;
			}
			Check.True(names <= 1 && numbers <= 1, $"{descriptor.Form}: hooks hold one name and one number");
			Check.True(descriptor.Resource == null || Array.TrueForAll(descriptor.Resource.Fields, f => f.Child == null), $"{descriptor.Form}: hooks build one flat resource");
		}
	}

	// ---- Parsing --------------------------------------------------------------

	static string Arguments(ActionCommand command)
	{
		var arguments = new List<string>();
		foreach (CommandArgument argument in command.Arguments)
		{
			arguments.Add($"{argument.Parameter.Name}={argument.Text ?? "-"}");
		}
		return $"{command.Descriptor.Prefix}{command.Descriptor.Kind} {string.Join(" ", arguments)}";
	}

	public static void ReadsTheArguments()
	{
		Check.Equal("spawn_loot: item=lead_ball count=2", Arguments(Action("Spawn_Loot:  lead_ball   2 ")), "item and count");
		Check.Equal("spawn_loot: item=lantern count=1", Arguments(Action("spawn_loot:lantern")), "a default");
		Check.Equal("teach:language name=scritch percent=-", Arguments(Action("teach:language scritch")), "a whole language");
		Check.Equal("teach:language name=scritch percent=12.5%", Arguments(Action("teach:Language scritch 12.5%")), "part of one");
		Check.Equal("teach:bestiary name=goblin", Arguments(Action("teach:bestiary goblin")), "a kind");
		Check.Equal("npcvar: variable=count operator=+= value=2", Arguments(Action("npcvar:count += 2")), "a write");
		Check.Equal("var: variable=met operator=!= value=true", Arguments(Condition("var:met!=TRUE")), "a test");
		Check.Equal("var: variable=met operator== value=true", Arguments(Condition("var:met")), "a bare name");
		Check.Equal("understands language=- operator=>= percent=60", Arguments(Condition("understands>=60%")), "the speaker's language");
		Check.Equal("understands language=scritch operator=< percent=75", Arguments(Condition("understands:scritch < 75")), "a named one");
		Check.Equal(" file=open_shop", Arguments(Action("open_shop")), "an action file");
		Check.Equal(" file=understands", Arguments(Condition("understands")), "a condition file");
	}

	public static void TheFormIsHowItIsWritten()
	{
		Check.Equal("spawn_loot:<item> [count]", Action("spawn_loot:lantern").Descriptor.Form, "form");
		Check.Equal("teach:language <name> [percent]", Action("teach:language scritch").Descriptor.Form, "form");
		Check.Equal("start_quest:<quest>", Action("start_quest:find_man").Descriptor.Form, "form");
	}

	public static void RepeatSafety()
	{
		Check.Equal(ERepeatSafety.Unsafe, Action("spawn_loot:lantern").Repeat, "a gift");
		Check.Equal(ERepeatSafety.Unsafe, Action("npcvar:a+=1").Repeat, "adding");
		Check.Equal(ERepeatSafety.Safe, Action("var:a=1").Repeat, "setting");
		Check.Equal(ERepeatSafety.Safe, Action("teach:language scritch 10%").Repeat, "a lesson");
		Check.Equal(ERepeatSafety.DependsOnFile, Action("add_status:trait_chef").Repeat, "a status effect");
	}

	// ---- Previews -------------------------------------------------------------

	public static void Previews()
	{
		void Reads(string expected, ActionCommand command)
		{
			Check.Equal(expected, command.Describe(), command.Token);
		}
		Reads("Speaker drops 2 lead balls", Action("spawn_loot:lead_ball 2"));
		Reads("Speaker drops 1 lantern", Action("spawn_loot:lantern"));
		Reads("Speaker drops 3 berries", Action("spawn_loot:berry 3"));
		Reads("Speaker drops 2 caltrops", Action("spawn_loot:caltrops 2"));
		Reads("Speaker drops 2 torches", Action("spawn_loot:torch 2"));
		Reads("Player learns all of scritch", Action("teach:language scritch"));
		Reads("Player learns 10% of scritch", Action("teach:language scritch 10"));
		Reads("Player learns how to make berry tart", Action("teach:recipe berry_tart"));
		Reads("Player learns of the region the crowns", Action("teach:region the_crowns"));
		Reads("Player learns what lantern is", Action("teach:item lantern"));
		Reads("Player learns about goblin forest", Action("teach:bestiary goblin_forest"));
		Reads("Starts the quest 'find man'", Action("start_quest:find_man"));
		Reads("Completes the quest 'find man'", Action("complete_quest:find_man"));
		Reads("Player gains 'trait chef'", Action("add_status:trait_chef"));
		Reads("Speaker switches to its 'Escape' behavior", Action("behavior:Escape"));
		Reads("Speaker vanishes and reappears at 'bear_body'", Action("reappear:bear_body"));
		Reads("Switches off 'this_way3_talk'", Action("disable:this_way3_talk"));
		Reads("Switches on 'this_way3_talk'", Action("enable:this_way3_talk"));
		Reads("Sets 'bridge_down' to true", Action("var:bridge_down=true"));
		Reads("Adds 2 to 'stage'", Action("var:stage+=2"));
		Reads("Sets the speaker's 'met' to false", Action("npcvar:met=false"));
		Reads("Adds -1 to the speaker's 'count'", Action("npcvar:count+=-1"));
		Reads("'bridge_down' is true", Condition("var:bridge_down"));
		Reads("The speaker's 'met' is not true", Condition("npcvar:met!=true"));
		Reads("The speaker's 'count' is 2", Condition("npcvar:count=2"));
		Reads("The speaker's 'count' is at least 2", Condition("npcvar:count>=2"));
		Reads("The speaker's 'count' is at most 2", Condition("npcvar:count<=2"));
		Reads("The speaker's 'count' is more than 2", Condition("npcvar:count>2"));
		Reads("Player knows at least 60% of the speaker's language", Condition("understands>=60%"));
		Reads("Player knows less than 75% of scritch", Condition("understands:scritch<75%"));
		Reads("Runs 'open_shop'", Action("open_shop"));
		Reads("'is_night' passes", Condition("is_night"));
	}

	public static void TemplatesNameOnlyTheirOwnParameters()
	{
		foreach (CommandDescriptor descriptor in All())
		{
			string what = descriptor.ClassName ?? descriptor.Form;
			Check.True(!string.IsNullOrEmpty(descriptor.Template), $"{what} has no template");
			foreach (Match match in Regex.Matches(descriptor.Template, @"\{(\w+)\}"))
			{
				descriptor.Parameter(match.Groups[1].Value);
			}
			string file = descriptor.ClassName == null ? "" : CommandRegistry.ForClass(descriptor.ClassName).FileTemplate ?? CommandRegistry.ForClass(descriptor.ClassName).Template;
			Check.True(!file.Contains('{'), $"{what} needs a FileTemplate, for an authored file with no description");
		}
	}

	// An authored file is described by its own words, else by its class's.
	public static void AuthoredFiles()
	{
		using var tree = new TestTree();
		tree.Resource("data/dialogue_scripts/actions/kill.tres", "KillSpeakerAction", "description = \"Dies of shame.\"\n");
		tree.Resource("data/dialogue_scripts/actions/gift.tres", "DropLootAction");
		tree.Resource("data/dialogue_scripts/actions/odd.tres", "OddAction");
		// The script it names wins over the header, which may be missing.
		tree.Write("resources/data/dialogue_scripts/actions/ask.tres", "[gd_resource type=\"Resource\" format=3]\n\n[ext_resource type=\"Script\" path=\"res://scripts/NamePlayerAction.cs\" id=\"1\"]\n\n[resource]\nscript = ExtResource(\"1\")\ndescription = null\n");
		tree.Guard(Row("greeting", "Hi.", start: "open_shop;kill;gift;odd;ask;spawn_loot:lantern;npcvar:a+=1;dance"));
		var problems = new DialogueProblemList();
		DialogueCompilation compilation = DialogueCompiler.Check(tree.Read(problems), new DialogueNameIndex(tree.Root, problems), problems);
		var found = new List<string>();
		foreach (DialogueCommand command in compilation.Characters[0].Branches[0].Lines[0].StartActions)
		{
			found.Add($"{command.Describe()} | {command.Behavior?.Flow} {command.Behavior?.NeedsSpeaker} {command.Repeat}");
		}
		Check.Equal(string.Join("\n", new[]
		{
			"Closes the conversation and opens the speaker's trade screen | Closes True Safe",
			"Dies of shame. | Closes True Safe",
			"Speaker drops items | Continues True Unsafe",
			"Runs 'odd' |   Unsafe",
			"Player names their character | Holds False Safe",
			"Speaker drops 1 lantern | Continues True Unsafe",
			"Adds 1 to the speaker's 'a' | Continues True Unsafe",
			"Runs 'dance' |   Unsafe",
		}), string.Join("\n", found), "descriptions and behavior");
	}

	// ---- The game's own content ------------------------------------------------

	public static void EveryInlineFormIsInTheSampleDialogue()
	{
		var used = new HashSet<CommandDescriptor>();
		using var tree = new TestTree();
		tree.Guard(CompilerTests.Everything);
		foreach (DialogueCommand command in CommandsIn(tree.Compile()))
		{
			used.Add(command.Command.Descriptor);
		}
		foreach (CommandDescriptor descriptor in All())
		{
			Check.True((descriptor.Prefix == null && descriptor.ClassName != null) || used.Contains(descriptor), $"CompilerTests.Everything does not use {descriptor.Form}");
		}
	}

	static IEnumerable<DialogueCommand> CommandsIn(DialogueCompilation compilation)
	{
		var commands = new List<DialogueCommand>();
		void Add(DialogueCommand condition, params List<DialogueCommand>[] actions)
		{
			if (condition != null)
			{
				commands.Add(condition);
			}
			foreach (List<DialogueCommand> list in actions)
			{
				commands.AddRange(list);
			}
		}
		foreach (DialogueCharacter character in compilation.Characters)
		{
			character.Entries.ForEach(e => Add(e.Condition, e.Actions));
			character.Branches.ForEach(b => b.Lines.ForEach(l => Add(null, l.StartActions, l.CompleteActions)));
			character.Groups.ForEach(g => g.Responses.ForEach(r => Add(r.Condition, r.StartActions, r.CompleteActions)));
		}
		return commands;
	}

	public static void EveryCommandInTheDialogueIsRegistered()
	{
		var problems = new DialogueProblemList();
		DialogueCompilation compilation = DialogueCompiler.Check(DialogueReader.ReadWorlds(Check.RepoRoot, problems), new DialogueNameIndex(Check.RepoRoot, problems), problems);
		Check.Equal(0, problems.Errors, "errors");
		int count = 0;
		foreach (DialogueCommand command in CommandsIn(compilation))
		{
			Check.True(command.Behavior != null, $"{command.Token} is not registered");
			Check.True(!command.Describe().Contains('{') && command.Describe() != command.Token, $"{command.Token} reads '{command.Describe()}'");
			count++;
		}
		Check.True(count >= 50, $"only {count} commands found");
	}

	// What the dialogue tool's pickers do to a cell: read it, set each value to what
	// it already is, write it back.
	public static void ADraftWritesBackWhatItRead()
	{
		var tokens = new HashSet<(string, bool)>();
		void Add(DialogueRow row)
		{
			ActionCommand.SplitCell(row.Condition).ForEach(t => tokens.Add((t, true)));
			ActionCommand.SplitCell(row.OnStart).ForEach(t => tokens.Add((t, false)));
			ActionCommand.SplitCell(row.OnComplete).ForEach(t => tokens.Add((t, false)));
		}
		using var tree = new TestTree();
		tree.Guard(CompilerTests.Everything);
		foreach (DialogueDocument document in DialogueReader.ReadWorlds(Check.RepoRoot, new DialogueProblemList()).Concat(tree.Read(new DialogueProblemList())).SelectMany(w => w.Documents))
		{
			document.Rows.ToList().ForEach(Add);
		}
		foreach ((string token, bool condition) in tokens)
		{
			CommandDraft draft = CommandDraft.Read(token, condition);
			Check.True(draft != null, $"'{token}' cannot be drafted");
			for (int i = 0; i < draft.Values.Count; i++)
			{
				draft.Set(i, draft.Values[i]);
			}
			Check.Equal(token.Replace(" ", "").Replace("=true", ""), draft.Write().Replace(" ", "").Replace("=true", ""), "written back");
			CommandDraft again = CommandDraft.Read(draft.Write(), condition);
			Check.Equal(draft.Write(), again?.Write(), "read again");
		}
		Check.True(tokens.Count > 30, $"only {tokens.Count} commands");
	}

	// Picking a kind must not lose the row to an unreadable cell, or let one value
	// spill into the next.
	public static void ANewDraftCanBeReadBack()
	{
		foreach (CommandDescriptor descriptor in CommandRegistry.Actions.Concat(CommandRegistry.Conditions))
		{
			if (descriptor.Prefix == null)
			{
				continue;
			}
			bool condition = CommandRegistry.Conditions.Contains(descriptor);
			CommandDraft draft = CommandDraft.New(descriptor);
			CommandDraft again = CommandDraft.Read(draft.Write(), condition);
			Check.True(again != null && again.Descriptor == descriptor, $"a new {descriptor.Template} writes '{draft.Write()}'");
			for (int i = 0; i < draft.Values.Count; i++)
			{
				if (descriptor.Parameters[i].Type != ECommandParameter.Operator)
				{
					draft.Set(i, "a b;c\"");
				}
			}
			Check.Equal(1, ActionCommand.SplitCell(draft.Write()).Count, $"{descriptor.Template} is one command whatever is typed");
		}
	}

	// Placement hooks, the actions authored inline on trigger boxes, and every
	// authored action and condition file.
	public static void EveryCommandInResourcesIsRegistered()
	{
		int hooks = 0;
		int actions = 0;
		foreach (string path in Directory.EnumerateFiles(Path.Combine(Check.RepoRoot, "resources"), "*.tres", SearchOption.AllDirectories))
		{
			string text = File.ReadAllText(path);
			if (!Regex.IsMatch(text, @"/EntityHook\.cs|scripts/data/(conversation|scripting)/(actions|conditions)/"))
			{
				continue;
			}
			TresDocument document = TresDocument.Parse(text);
			Check.True(document != null, $"cannot read {path}");
			foreach (TresSection section in new List<TresSection>(document.SubResources.Values) { document.Root })
			{
				if (section.ClassName == "EntityHook")
				{
					foreach (string token in ActionCommand.SplitCell(section.Properties["commands"].Text))
					{
						Check.True(Action(token).Descriptor.HookId != null, $"{token} in {path} cannot run on a hook");
						hooks++;
					}
				}
				else if (section.ClassName != null && Regex.IsMatch(section.Properties["script"].Text, @"/(conversation|scripting)/(actions|conditions)/") && !section.ClassName.EndsWith("Transition"))
				{
					Check.True(CommandRegistry.ForClass(section.ClassName) != null, $"{section.ClassName} in {path} is not registered");
					actions++;
				}
			}
			if (Regex.IsMatch(path, @"[\\/](dialogue_scripts|conversation|conversations)[\\/](actions|conditions)[\\/]"))
			{
				Check.True(document.Root.Properties.TryGetValue("description", out TresValue description) && description.Text.Length > 0, $"{path} has no description");
			}
		}
		Check.True(hooks >= 6 && actions >= 11, $"only {hooks} hook commands and {actions} actions found");
	}
}
