using System;
using System.Collections.Generic;

// Every npcvar the dialogue names, accumulated across all worlds so the compiler
// can write the one generated ScriptVariableRegistry that declares them. An
// npcvar is declared by being used, because a per-NPC quest flag has no content
// beyond that use; a `var:` is not, and is checked against the authored
// declarations instead.
public sealed class DialogueVariables
{
	class Declaration
	{
		public bool IsBool = true;
		public string Source;
	}

	readonly Dictionary<string, Declaration> _byId = new Dictionary<string, Declaration>(StringComparer.Ordinal);
	readonly List<string> _order = new List<string>();

	// The id a variable is saved under: `npcvar:customs` on
	// intro_watchman is `intro_watchman_customs`.
	public static string IdOf(CommandArgument variable, string character)
	{
		return variable.Parameter.Type == ECommandParameter.SpeakerVariable ? character + "_" + variable.Text : variable.Text;
	}

	public void Declare(string id, bool isBool, string world, string character)
	{
		if (!_byId.TryGetValue(id, out Declaration declaration))
		{
			declaration = new Declaration { Source = $"{world}/{character}" };
			_byId[id] = declaration;
			_order.Add(id);
		}
		// One integer use anywhere makes the variable an Int.
		declaration.IsBool = declaration.IsBool && isBool;
	}

	public int Count => _order.Count;

	public IReadOnlyList<string> Ids => _order;

	public bool IsBool(string id)
	{
		return _byId[id].IsBool;
	}

	// "<world>/<character>" of the first use.
	public string Source(string id)
	{
		return _byId[id].Source;
	}
}
