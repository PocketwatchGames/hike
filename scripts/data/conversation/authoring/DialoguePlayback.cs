using System;
using System.Collections.Generic;
using System.Linq;

// A variable a character's conversation tests or writes, as the dialogue
// editor's preview offers it to be set.
public sealed class DialoguePlaybackVariable
{
	// The id it is saved under: an npcvar's carries its character's name.
	public string Id;
	// As a cell names it: `npcvar:customs`, `var:bridge_down`.
	public string Written;
	public bool IsBool;
	// Its value in a new game.
	public int Default;
	public bool IsTested;
	public bool IsWritten;
}

// What the preview needs from the model to play a compiled conversation: the
// variables it can set, and the row and commands behind each piece the runner
// reports. DialogueTresWriter writes a character's entries, each branch's lines
// and each group's responses in the model's own order, one action per command,
// so an index into the compiled lists is an index into these.
public static class DialoguePlayback
{
	// In the order the character first names them. `declared` is the
	// compilation's npcvars, which says which are true/false.
	public static List<DialoguePlaybackVariable> Variables(DialogueCharacter character, DialogueVariables declared, DialogueNameIndex index)
	{
		var found = new List<DialoguePlaybackVariable>();
		void Add(DialogueCommand command, bool tested)
		{
			if (command?.VariableId == null || command.Command == null)
			{
				return;
			}
			DialoguePlaybackVariable variable = found.Find(v => v.Id == command.VariableId);
			if (variable == null)
			{
				CommandArgument name = Array.Find(command.Command.Arguments,
					a => a.Parameter.Type is ECommandParameter.Variable or ECommandParameter.SpeakerVariable);
				DialogueAuthoredVariable authored = index.AuthoredVariable(command.VariableId);
				bool speaker = name?.Parameter.Type == ECommandParameter.SpeakerVariable;
				variable = new DialoguePlaybackVariable
				{
					Id = command.VariableId,
					Written = (speaker ? "npcvar:" : "var:") + (name?.Text ?? command.VariableId),
					IsBool = speaker ? !declared.Ids.Contains(command.VariableId) || declared.IsBool(command.VariableId) : authored?.IsBool ?? true,
					Default = speaker ? 0 : authored?.Default ?? 0,
				};
				found.Add(variable);
			}
			variable.IsTested |= tested;
			variable.IsWritten |= !tested;
		}
		// File order: walk the rows, and each row's cells as the model holds them.
		var conditions = new List<(DialogueCommand Command, DialogueRow Row)>(character.Conditions());
		var actions = new List<(DialogueCommand Command, DialogueRow Row)>(character.Actions());
		foreach (DialogueRow row in character.Document.Rows)
		{
			foreach ((DialogueCommand command, DialogueRow on) in conditions)
			{
				if (on == row)
				{
					Add(command, tested: true);
				}
			}
			foreach ((DialogueCommand command, DialogueRow on) in actions)
			{
				if (on == row)
				{
					Add(command, tested: false);
				}
			}
		}
		return found;
	}

	// Null when there is no such piece: the model and the compiled file disagree,
	// which means the conversation was compiled from other rows.
	public static DialogueEntry EntryAt(DialogueCharacter character, int index)
	{
		return index >= 0 && index < character.Entries.Count ? character.Entries[index] : null;
	}

	public static DialogueLine LineAt(DialogueCharacter character, string branch, int index)
	{
		List<DialogueLine> lines = character.FindBranch(branch)?.Lines;
		return lines != null && index >= 0 && index < lines.Count ? lines[index] : null;
	}

	public static DialogueResponse ResponseAt(DialogueCharacter character, string group, int index)
	{
		List<DialogueResponse> responses = character.FindGroup(group)?.Responses;
		return responses != null && index >= 0 && index < responses.Count ? responses[index] : null;
	}
}
