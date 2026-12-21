using System;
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

	// One command as `document` would read it, for showing on its own. `error` is
	// what is wrong with it, or null.
	public static DialogueCommand Read(DialogueNameIndex index, DialogueDocument document, DialogueRow row, string token, bool isCondition, out string error)
	{
		var problems = new DialogueProblemList();
		var resolver = new DialogueResolver(index, new DialogueVariables(), problems);
		var character = new DialogueCharacter { Document = document };
		var command = new DialogueCommand { Token = token };
		if (isCondition)
		{
			resolver.ResolveCondition(character, command, row);
		}
		else
		{
			resolver.ResolveActions(character, new List<DialogueCommand> { command }, row);
		}
		error = problems.All.Count > 0 ? problems.All[0].Message : null;
		return command;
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
			_problems.Error(row, UnknownLanguage(name));
		}
		return language;
	}

	void ResolveCondition(DialogueCharacter character, DialogueCommand condition, DialogueRow row)
	{
		if (condition == null)
		{
			return;
		}
		condition.Command = ActionCommand.ParseCondition(condition.Token, out string error);
		ResolveArguments(character, condition, error, row);
	}

	void ResolveActions(DialogueCharacter character, List<DialogueCommand> actions, DialogueRow row)
	{
		foreach (DialogueCommand action in actions)
		{
			action.Command = ActionCommand.Parse(action.Token, out string error);
			ResolveArguments(character, action, error, row);
		}
	}

	// Looks up what a parsed command names, by the type of each parameter. A brain
	// node depends on the species and a placement on the map, neither of which is
	// known here, so those stay text.
	void ResolveArguments(DialogueCharacter character, DialogueCommand command, string error, DialogueRow row)
	{
		if (command.Command == null)
		{
			_problems.Error(row, error);
			return;
		}
		CommandArgument[] arguments = command.Command.Arguments;
		command.Files = new DialogueResource[arguments.Length];
		for (int i = 0; i < arguments.Length; i++)
		{
			CommandParameter parameter = arguments[i].Parameter;
			if (parameter.Type is ECommandParameter.Variable or ECommandParameter.SpeakerVariable)
			{
				command.VariableId = ResolveVariable(character, command.Command, arguments[i], row);
				continue;
			}
			if (parameter.FileClass == null || arguments[i].Text == null)
			{
				continue;
			}
			command.Files[i] = _index.Find(parameter.Type, character.World, arguments[i].Text);
			if (command.Files[i] == null)
			{
				_problems.Error(row, Unknown(command.Command, arguments[i], character.World));
			}
		}
	}

	// What is missing, and where it was looked for.
	static string Unknown(ActionCommand command, CommandArgument argument, string world)
	{
		string name = argument.Text;
		switch (argument.Parameter.Type)
		{
			case ECommandParameter.Item:
				return $"unknown item '{name}' - no .tres by that basename under resources/data/items/ or worlds/{world}/items/ (the same names `spawn_loot ?` lists in the console)";
			case ECommandParameter.Recipe:
				return $"unknown recipe '{name}' - no item .tres by that basename under resources/data/items/ or worlds/{world}/items/";
			case ECommandParameter.Quest:
				return $"unknown quest '{name}' - no .tres by that basename under worlds/shared/quests/ or worlds/{world}/quests/";
			case ECommandParameter.StatusEffect:
				return $"unknown status effect '{name}' - no StatusEffectData .tres by that basename under resources/ (or worlds/{world}/)";
			case ECommandParameter.Language:
				return command.Descriptor.Kind != null
					? $"unknown language '{name}' - no LanguageData under resources/ declares that id"
					: UnknownLanguage(name);
			case ECommandParameter.Region:
				return $"unknown region '{name}' - no RegionData .tres has that basename";
			case ECommandParameter.Bestiary:
				return $"unknown bestiary '{name}' - no SpeciesData .tres has that basename";
			case ECommandParameter.ActionFile:
				return $"unknown action '{name}' - no .tres by that name in {ScriptFolders(world, "actions")}";
			case ECommandParameter.ConditionFile:
				return $"unknown condition '{name}' - no .tres by that name in {ScriptFolders(world, "conditions")}";
			default:
				throw new ArgumentException($"a {argument.Parameter.Type} names no file", nameof(argument));
		}
	}

	static string UnknownLanguage(string name)
	{
		return $"unknown language '{name}' - no LanguageData under resources/ declares it";
	}

	// The variable's saved id, or null once reported. An npcvar is declared by
	// this use of it; a var: must already be authored, so a name that is not is
	// the typo it looks like.
	string ResolveVariable(DialogueCharacter character, ActionCommand command, CommandArgument variable, DialogueRow row)
	{
		string id = DialogueVariables.IdOf(variable, character.Name);
		DialogueAuthoredVariable authored = _index.AuthoredVariable(id);
		if (variable.Parameter.Type == ECommandParameter.SpeakerVariable)
		{
			if (authored != null)
			{
				_problems.Error(row, $"npcvar '{id}' collides with a variable authored in resources/data/worlds/shared/script_variables/ - rename one of them");
				return null;
			}
			bool isBool = Array.Exists(command.Arguments, a => a.Parameter.Type == ECommandParameter.Value && a.IsBool);
			_variables.Declare(id, isBool, character.World, character.Name);
		}
		else if (authored == null)
		{
			_problems.Error(row, $"unknown variable '{id}' - no ScriptVariableData in resources/data/worlds/shared/script_variables/ declares it (an NPC's own flag is 'npcvar:', which declares itself)");
			return null;
		}
		return id;
	}

	static string ScriptFolders(string world, string kind)
	{
		return $"resources/data/dialogue_scripts/{kind}/, resources/data/worlds/shared/conversation/{kind}/ or resources/data/worlds/{world}/conversations/{kind}/";
	}
}
