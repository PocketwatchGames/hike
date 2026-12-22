using System;
using System.Collections.Generic;

// Where dialogue writes and tests each variable, over every character given.
public sealed class DialogueVariableUses
{
	class Use
	{
		// First of each; null when there is none.
		public DialogueRow Write;
		public DialogueRow Test;
		public readonly HashSet<string> Writers = new HashSet<string>(StringComparer.Ordinal);
	}

	readonly DialogueNameIndex _index;
	readonly Dictionary<string, Use> _uses = new Dictionary<string, Use>(StringComparer.Ordinal);
	// In the order they are first met.
	readonly List<string> _order = new List<string>();
	bool _hasErrors;

	public DialogueVariableUses(IEnumerable<DialogueCharacter> characters, DialogueNameIndex index)
	{
		_index = index;
		foreach (DialogueCharacter character in characters)
		{
			_hasErrors |= character.HasErrors;
			foreach ((DialogueCommand command, DialogueRow row) in character.Conditions())
			{
				if (command.VariableId != null)
				{
					Of(command.VariableId).Test ??= row;
				}
			}
			foreach ((DialogueCommand command, DialogueRow row) in character.Actions())
			{
				if (command.VariableId != null)
				{
					Use use = Of(command.VariableId);
					use.Write ??= row;
					use.Writers.Add(character.Name);
				}
			}
		}
	}

	Use Of(string id)
	{
		if (!_uses.TryGetValue(id, out Use use))
		{
			use = new Use();
			_uses[id] = use;
			_order.Add(id);
		}
		return use;
	}

	// Whether anything but this character's own dialogue may write the variable.
	public bool MayBeWrittenElsewhere(string id, string character)
	{
		foreach (string writer in Of(id).Writers)
		{
			if (writer != character)
			{
				return true;
			}
		}
		return _index.MayBeUsedOutsideDialogue(id);
	}

	// Variables only one half of dialogue uses. An error may be the very row that
	// uses the other half, so with one standing nothing is said.
	public void Check(DialogueProblemList problems)
	{
		if (_hasErrors)
		{
			return;
		}
		foreach (string id in _order)
		{
			Use use = _uses[id];
			if ((use.Write != null && use.Test != null) || _index.MayBeUsedOutsideDialogue(id))
			{
				continue;
			}
			problems.Warn(use.Write ?? use.Test, use.Write == null
				? $"variable '{id}' is tested but never written, so it never changes - no dialogue, script or resource sets it"
				: $"variable '{id}' is written but never read - no dialogue, script or resource tests it");
		}
	}
}
