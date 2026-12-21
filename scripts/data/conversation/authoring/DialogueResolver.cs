using System.Collections.Generic;

// Looks up everything a character's cells name - languages, conditions, actions
// and what they point at - and fills it in on the model, reporting whatever does
// not exist. Writes nothing, so a live check runs exactly what the build runs.
//
// The walk order is the order npcvars are declared in, and so the order
// npc_variables.tres lists them.
public sealed class DialogueResolver
{
	readonly DialogueNameIndex _index;
	readonly DialogueVariables _variables;
	readonly DialogueProblemList _problems;

	public DialogueResolver(DialogueNameIndex index, DialogueVariables variables, DialogueProblemList problems)
	{
		_index = index;
		_variables = variables;
		_problems = problems;
	}

	public void Resolve(DialogueCharacter character)
	{
		foreach (DialogueEntry entry in character.Entries)
		{
			ResolveCondition(character, entry.Condition, entry.Row);
			ResolveActions(character, entry.Actions, entry.Row);
		}
		foreach (DialogueBranch branch in character.Branches)
		{
			foreach (DialogueLine line in branch.Lines)
			{
				ResolveActions(character, line.StartActions, line.Row);
				ResolveActions(character, line.CompleteActions, line.Row);
			}
			// A branch's condition is resolved as its entry's; the two are one object.
			branch.LanguageFile = ResolveLanguage(character, branch.Language, branch.LanguageRow);
		}
		foreach (DialogueGroup group in character.Groups)
		{
			foreach (DialogueResponse response in group.Responses)
			{
				response.LanguageFile = ResolveLanguage(character, response.Language, response.Row);
				ResolveCondition(character, response.Condition, response.Row);
				ResolveActions(character, response.StartActions, response.Row);
				ResolveActions(character, response.CompleteActions, response.Row);
			}
		}
	}

	DialogueResource ResolveLanguage(DialogueCharacter character, string name, DialogueRow row)
	{
		if (name == null)
		{
			return null;
		}
		DialogueResource language = _index.Language(character.World, name);
		if (language == null)
		{
			_problems.Error(row, $"unknown language '{name}' - no LanguageData under resources/ declares it");
		}
		return language;
	}

	void ResolveCondition(DialogueCharacter character, DialogueCondition condition, DialogueRow row)
	{
		if (condition == null)
		{
			return;
		}
		string token = condition.Token;
		if (ActionCommand.IsInlineActionToken(token))
		{
			_problems.Error(row, $"'{token}' is an action, not a condition (the gate for 'does the player know it yet' is e.g. 'understands<100%')");
			return;
		}
		if (UnderstandsTest.IsToken(token))
		{
			condition.Kind = EDialogueCondition.Understands;
			condition.Understands = UnderstandsTest.Parse(token, out string error);
			if (condition.Understands == null)
			{
				_problems.Error(row, error);
				return;
			}
			condition.Target = ResolveLanguage(character, condition.Understands.Language, row);
			return;
		}
		if (ActionCommand.IsVarToken(token))
		{
			condition.Kind = EDialogueCondition.Variable;
			condition.Test = ActionCommand.ParseVarTest(token, out string error);
			if (condition.Test == null)
			{
				_problems.Error(row, error);
				return;
			}
			condition.VariableId = ResolveVariable(character, condition.Test, row);
			return;
		}
		condition.Kind = EDialogueCondition.Named;
		condition.Target = _index.Condition(character.World, token);
		if (condition.Target == null)
		{
			_problems.Error(row, $"unknown condition '{token}' - no .tres by that name in {ScriptFolders(character.World, "conditions")}");
		}
	}

	void ResolveActions(DialogueCharacter character, List<DialogueAction> actions, DialogueRow row)
	{
		foreach (DialogueAction action in actions)
		{
			action.Command = ActionCommand.Parse(action.Token, out string error);
			if (action.Command == null)
			{
				_problems.Error(row, error);
				continue;
			}
			if (action.Command.Kind == EActionCommand.SetVar)
			{
				action.VariableId = ResolveVariable(character, action.Command, row);
				continue;
			}
			action.Target = FindTarget(character.World, action.Command, out string unknown);
			if (unknown != null)
			{
				_problems.Error(row, unknown);
			}
		}
	}

	// The file a command names, or null with `unknown` saying what is missing.
	// Both null for a command that names no file: a brain node depends on the
	// species and a placement on the map, neither of which is known here.
	DialogueResource FindTarget(string world, ActionCommand command, out string unknown)
	{
		unknown = null;
		DialogueResource target;
		string complaint;
		switch (command.Kind)
		{
			case EActionCommand.Behavior:
			case EActionCommand.Reappear:
			case EActionCommand.Disable:
			case EActionCommand.Enable:
				return null;
			case EActionCommand.SpawnLoot:
				target = _index.Item(world, command.Name);
				complaint = $"unknown item '{command.Name}' - {NoItem(world)} (the same names `spawn_loot ?` lists in the console)";
				break;
			case EActionCommand.StartQuest:
			case EActionCommand.CompleteQuest:
				target = _index.Quest(world, command.Name);
				complaint = $"unknown quest '{command.Name}' - no .tres by that basename under worlds/shared/quests/ or worlds/{world}/quests/";
				break;
			case EActionCommand.AddStatus:
				target = _index.StatusEffect(world, command.Name);
				complaint = $"unknown status effect '{command.Name}' - no StatusEffectData .tres by that basename under resources/ (or worlds/{world}/)";
				break;
			case EActionCommand.Teach:
				target = FindTaught(world, command, out complaint);
				break;
			default:
				target = _index.Action(world, command.Name);
				complaint = $"unknown action '{command.Name}' - no .tres by that name in {ScriptFolders(world, "actions")}";
				break;
		}
		if (target == null)
		{
			unknown = complaint;
		}
		return target;
	}

	// What a `teach:` names. The kind picks the folder, because the five kinds
	// are drawn from different ones and may share a basename.
	DialogueResource FindTaught(string world, ActionCommand command, out string complaint)
	{
		string name = command.Name;
		DialogueResource target;
		string where;
		switch (command.TeachKind)
		{
			case "language":
				target = _index.Language(world, name);
				where = "no LanguageData under resources/ declares that id";
				break;
			case "recipe":
				target = _index.Item(world, name);
				where = $"no item .tres by that basename under resources/data/items/ or worlds/{world}/items/";
				break;
			case "region":
				target = _index.Region(world, name);
				where = "no RegionData .tres has that basename";
				break;
			case "item":
				target = _index.Item(world, name);
				where = $"{NoItem(world)} (the same names `spawn_loot ?` lists in the console)";
				break;
			case "bestiary":
				target = _index.Species(world, name);
				where = "no SpeciesData .tres has that basename";
				break;
			default:
				complaint = $"'{command.Token}' teaches a '{command.TeachKind}', which this importer has no concept for";
				return null;
		}
		complaint = $"unknown {command.TeachKind} '{name}' - {where}";
		return target;
	}

	// The variable's saved id, or null once reported. An npcvar is declared by
	// this use of it; a var: must already be authored, so a name that is not is
	// the typo it looks like.
	string ResolveVariable(DialogueCharacter character, ActionCommand command, DialogueRow row)
	{
		string id = DialogueVariables.IdOf(command, character.Name);
		bool authored = _index.IsAuthoredVariable(id);
		if (command.NpcVar)
		{
			if (authored)
			{
				_problems.Error(row, $"npcvar '{id}' collides with a variable authored in resources/data/worlds/shared/script_variables/ - rename one of them");
				return null;
			}
			_variables.Declare(id, command.IsBool, character.World, character.Name);
		}
		else if (!authored)
		{
			_problems.Error(row, $"unknown variable '{id}' - no ScriptVariableData in resources/data/worlds/shared/script_variables/ declares it (an NPC's own flag is 'npcvar:', which declares itself)");
			return null;
		}
		return id;
	}

	static string NoItem(string world)
	{
		return $"no .tres by that basename under resources/data/items/ or worlds/{world}/items/";
	}

	static string ScriptFolders(string world, string kind)
	{
		return $"resources/data/dialogue_scripts/{kind}/, resources/data/worlds/shared/conversation/{kind}/ or resources/data/worlds/{world}/conversations/{kind}/";
	}
}
