using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

// Serializes a resolved DialogueCharacter as the ConversationData .tres the game
// loads, and the npcvar registry beside it. Produces text only; DialogueCompiler
// decides whether it reaches disk.
//
// The file is generated, but its identity is not: placements.tres and
// NpcSpawnEntry reference a conversation by uid, so an existing file's
// [gd_resource uid=...] is carried across a rewrite. A brand-new conversation
// is written without one and Godot assigns it on the next editor scan.
//
// A property is left out where it equals the class's own default. TresContent
// knows the same defaults, so a new class or property here needs a row there.
public sealed class DialogueTresWriter
{
	readonly DialogueNameIndex _index;
	readonly SortedSet<string> _missingScripts = new SortedSet<string>(StringComparer.Ordinal);

	// Per file.
	readonly List<DialogueResource> _externals = new List<DialogueResource>();
	readonly Dictionary<string, string> _externalIds = new Dictionary<string, string>(StringComparer.Ordinal);
	// Inline commands become sub-resources rather than named files, so they need
	// ids of their own.
	readonly StringBuilder _inline = new StringBuilder();
	int _inlineCount;
	readonly HashSet<string> _usedIds = new HashSet<string>(StringComparer.Ordinal);

	public DialogueTresWriter(DialogueNameIndex index)
	{
		_index = index;
	}

	// Classes a file needed that have no .cs.uid sidecar. Text written while this
	// is non-empty points at nothing and must not be used.
	public IEnumerable<string> MissingScripts => _missingScripts;

	// `character` must have been through DialogueResolver without an error.
	public string WriteConversation(DialogueCharacter character, string existingUid)
	{
		_externals.Clear();
		_externalIds.Clear();
		_inline.Clear();
		_inlineCount = 0;
		_usedIds.Clear();

		string dataScript = ScriptId("ConversationData");
		string branchScript = ScriptId("ConversationBranch");
		string lineScript = ScriptId("ConversationLine");
		string entryScript = ScriptId("ConversationEntry");
		string responseScript = ScriptId("ConversationResponse");
		string groupScript = ScriptId("ConversationResponseGroup");

		var body = new StringBuilder();
		var entryIds = new List<string>();
		var branchIds = new List<string>();
		var groupIds = new List<string>();

		for (int i = 0; i < character.Entries.Count; i++)
		{
			DialogueEntry entry = character.Entries[i];
			string id = $"Entry_{i + 1}";
			entryIds.Add(id);
			Open(body, id, entryScript);
			WriteCondition(body, entry.Condition);
			Line(body, $"branch = {Name(entry.Branch)}");
			WriteActions(body, id, "actions", entry.Actions);
			Line(body);
		}

		foreach (DialogueBranch branch in character.Branches)
		{
			// A sub-resource must be declared before anything references it.
			var lineIds = new List<string>();
			for (int i = 0; i < branch.Lines.Count; i++)
			{
				DialogueLine line = branch.Lines[i];
				string lineId = $"Line_{branch.Name}_{i + 1}";
				lineIds.Add(lineId);
				Open(body, lineId, lineScript);
				Line(body, $"locKey = {Name(line.Key)}");
				WriteActions(body, lineId, "startActions", line.StartActions);
				WriteActions(body, lineId, "completeActions", line.CompleteActions);
				Line(body);
			}

			string id = "Branch_" + branch.Name;
			branchIds.Add(id);
			Open(body, id, branchScript);
			Line(body, $"name = {Name(branch.Name)}");
			WriteLanguage(body, branch.LanguageFile);
			if (lineIds.Count > 0)
			{
				Line(body, $"lines = [{SubList(lineIds)}]");
			}
			if (branch.ExitGroup.Length > 0)
			{
				Line(body, $"exitGroup = {Name(branch.ExitGroup)}");
			}
			if (branch.IsPrimaryGroupEntry)
			{
				Line(body, "isPrimaryGroupEntry = true");
			}
			if (!branch.Dismissable)
			{
				Line(body, "dismissable = false");
			}
			Line(body);
		}

		foreach (DialogueGroup group in character.Groups)
		{
			var responseIds = new List<string>();
			for (int i = 0; i < group.Responses.Count; i++)
			{
				DialogueResponse response = group.Responses[i];
				string id = $"Resp_{group.Name}_{i + 1}";
				responseIds.Add(id);
				Open(body, id, responseScript);
				if (response.LocKey.Length > 0)
				{
					Line(body, $"textLocKey = {Name(response.LocKey)}");
				}
				WriteLanguage(body, response.LanguageFile);
				WriteCondition(body, response.Condition);
				if (response.Destination.Length > 0)
				{
					Line(body, $"destination = {Name(response.Destination)}");
				}
				WriteActions(body, id, "startActions", response.StartActions);
				WriteActions(body, id, "completeActions", response.CompleteActions);
				Line(body);
			}

			string groupId = "Group_" + group.Name;
			groupIds.Add(groupId);
			Open(body, groupId, groupScript);
			Line(body, $"name = {Name(group.Name)}");
			Line(body, $"responses = [{SubList(responseIds)}]");
			Line(body);
		}

		Line(body, "[resource]");
		Line(body, $"script = ExtResource(\"{dataScript}\")");
		Line(body, $"entryBranches = [{SubList(entryIds)}]");
		Line(body, $"branches = [{SubList(branchIds)}]");
		Line(body, $"responseGroups = [{SubList(groupIds)}]");
		if (character.NameKey.Length > 0)
		{
			Line(body, $"nameLocKey = {Name(character.NameKey)}");
		}
		if (character.DescriptionKey.Length > 0)
		{
			Line(body, $"descriptionLocKey = {Name(character.DescriptionKey)}");
		}
		if (character.ShopLines.Count > 0)
		{
			var pairs = new List<string>();
			foreach (DialogueShopLine line in character.ShopLines)
			{
				pairs.Add($"{Name(line.Moment)}: {Name(line.Key)}");
			}
			Line(body, "shopLines = Dictionary[StringName, StringName]({");
			Line(body, string.Join(",\n", pairs));
			Line(body, "})");
		}

		var file = new StringBuilder();
		Line(file, Header("ConversationData", existingUid));
		Line(file);
		foreach (DialogueResource external in _externals)
		{
			string type = external.ResPath.EndsWith(".cs", StringComparison.Ordinal) ? "Script" : "Resource";
			string uid = external.Uid != null ? $" uid=\"{external.Uid}\"" : "";
			Line(file, $"[ext_resource type=\"{type}\"{uid} path=\"{external.ResPath}\" id=\"{_externalIds[external.ResPath]}\"]");
		}
		Line(file);
		file.Append(_inline);
		file.Append(body);
		return file.ToString();
	}

	// The generated half of SimData.scriptVariables: one ScriptVariableData per
	// npcvar a sheet named, embedded rather than one file each - these have no
	// authoring surface of their own, the sheet cell is the declaration.
	public string WriteVariables(DialogueVariables variables, string existingUid)
	{
		DialogueResource registryScript = Script("ScriptVariableRegistry");
		DialogueResource dataScript = Script("ScriptVariableData");
		if (registryScript == null || dataScript == null)
		{
			return "";
		}

		var file = new StringBuilder();
		Line(file, Header("ScriptVariableRegistry", existingUid));
		Line(file);
		Line(file, $"[ext_resource type=\"Script\" uid=\"{registryScript.Uid}\" path=\"{registryScript.ResPath}\" id=\"1_registry\"]");
		Line(file, $"[ext_resource type=\"Script\" uid=\"{dataScript.Uid}\" path=\"{dataScript.ResPath}\" id=\"2_variable\"]");
		Line(file);

		var ids = new List<string>();
		foreach (string variable in variables.Ids)
		{
			string id = $"Var_{ids.Count + 1}";
			ids.Add(id);
			Open(file, id, "2_variable");
			Line(file, $"id = {Name(variable)}");
			Line(file, $"type = {(variables.IsBool(variable) ? 0 : 1)}");
			Line(file, $"description = \"{Escape($"Declared by the {variables.Source(variable)} conversation sheet.")}\"");
			Line(file);
		}

		Line(file, "[resource]");
		Line(file, "script = ExtResource(\"1_registry\")");
		Line(file, $"variables = Array[ExtResource(\"2_variable\")]([{SubList(ids)}])");
		return file.ToString();
	}

	void WriteLanguage(StringBuilder body, DialogueResource language)
	{
		if (language != null)
		{
			Line(body, $"language = ExtResource(\"{ExternalId(language, "Lang")}\")");
		}
	}

	void WriteCondition(StringBuilder body, DialogueCommand condition)
	{
		if (condition != null)
		{
			Line(body, $"condition = {Reference(condition, "")}");
		}
	}

	// `owner` is the id of the sub-resource the cell belongs to - deterministic,
	// so anything generated under it can be named after it.
	void WriteActions(StringBuilder body, string owner, string property, List<DialogueCommand> actions)
	{
		if (actions.Count == 0)
		{
			return;
		}
		var references = new List<string>();
		foreach (DialogueCommand action in actions)
		{
			references.Add(Reference(action, $"{owner}_{property}"));
		}
		Line(body, $"{property} = Array[Object]([{string.Join(", ", references)}])");
	}

	// An authored file by reference, anything else as a sub-resource. `cell` names
	// where it was written, e.g. Line_greeting_2_completeActions.
	string Reference(DialogueCommand command, string cell)
	{
		CommandResource resource = command.Command.Descriptor.Resource;
		return resource != null
			? $"SubResource(\"{AddResource(command, resource, cell)}\")"
			: $"ExtResource(\"{ExternalId(command.AuthoredFile, IdPrefix(command.Command.Arguments[0].Parameter.Type))}\")";
	}

	// The sub-resource a command's descriptor describes, after any it contains;
	// returns its id.
	string AddResource(DialogueCommand command, CommandResource resource, string cell)
	{
		var children = new Dictionary<CommandField, string>();
		foreach (CommandField field in resource.Fields)
		{
			if (field.Child != null)
			{
				children[field] = AddResource(command, field.Child, cell);
			}
		}

		string id = resource.StableId != null ? StableId(command, resource, cell) : NextInlineId();
		string script = ScriptId(resource.ClassName);
		var properties = new List<string>();
		foreach (CommandField field in resource.Fields)
		{
			string value = field.Child == null ? Value(command, field)
				: field.ArrayOf != null ? $"Array[ExtResource(\"{ScriptId(field.ArrayOf)}\")]([SubResource(\"{children[field]}\")])"
				: $"SubResource(\"{children[field]}\")";
			if (value != null)
			{
				properties.Add($"{field.Property} = {value}");
			}
		}

		Open(_inline, id, script);
		foreach (string property in properties)
		{
			Line(_inline, property);
		}
		Line(_inline);
		return id;
	}

	// A property's literal, or null to leave it at its default.
	string Value(DialogueCommand command, CommandField field)
	{
		if (field.Parameter != null)
		{
			CommandParameter parameter = command.Command.Argument(field.Parameter).Parameter;
			if (parameter.FileClass != null)
			{
				DialogueResource file = command.FileOf(field.Parameter);
				return file != null ? $"ExtResource(\"{ExternalId(file, IdPrefix(parameter.Type))}\")" : null;
			}
			if (parameter.Type is ECommandParameter.Variable or ECommandParameter.SpeakerVariable)
			{
				return Name(command.VariableId);
			}
		}
		return command.Command.ValueOf(field) switch
		{
			null => null,
			string name => Name(name),
			bool flag => flag ? "true" : "false",
			int number => number.ToString(CultureInfo.InvariantCulture),
			float number => number.ToString(CultureInfo.InvariantCulture),
			object other => throw new ArgumentException($"{field.Property} holds a {other.GetType().Name}, which has no .tres literal here", nameof(field)),
		};
	}

	// Named after the cell it came from rather than counted: a language lesson is
	// identified by its resource path (Player.LessonSourceKey), so a counted id
	// would make an unrelated edit higher in the sheet re-teach every lesson below
	// it.
	string StableId(DialogueCommand command, CommandResource resource, string cell)
	{
		int named = Array.FindIndex(command.Files, f => f != null);
		string prefix = IdPrefix(command.Command.Arguments[named].Parameter.Type);
		string id = $"{resource.StableId}_{cell}_{prefix}_{command.Files[named].Name}";
		string candidate = id;
		for (int n = 2; !_usedIds.Add(candidate); n++)
		{
			candidate = $"{id}_{n}";
		}
		return candidate;
	}

	// How the [ext_resource] id of a file starts, by what it was named as.
	static string IdPrefix(ECommandParameter type)
	{
		return type switch
		{
			ECommandParameter.ActionFile => "Act",
			ECommandParameter.ConditionFile => "Cond",
			ECommandParameter.StatusEffect => "Status",
			ECommandParameter.Language => "Lang",
			ECommandParameter.Bestiary => "Species",
			_ => type.ToString(),
		};
	}

	string NextInlineId()
	{
		_inlineCount++;
		return $"Inline_{_inlineCount}";
	}

	DialogueResource Script(string className)
	{
		DialogueResource script = _index.Script(className);
		if (script == null)
		{
			_missingScripts.Add(className);
		}
		return script;
	}

	string ScriptId(string className)
	{
		DialogueResource script = Script(className);
		return script != null ? ExternalId(script, "Script") : "";
	}

	string ExternalId(DialogueResource reference, string prefix)
	{
		if (_externalIds.TryGetValue(reference.ResPath, out string id))
		{
			return id;
		}
		id = $"{prefix}_{reference.Name}";
		_externalIds[reference.ResPath] = id;
		_externals.Add(reference);
		return id;
	}

	static string Header(string scriptClass, string existingUid)
	{
		string uid = existingUid != null ? $" uid=\"{existingUid}\"" : "";
		return $"[gd_resource type=\"Resource\" script_class=\"{scriptClass}\" format=3{uid}]";
	}

	static void Open(StringBuilder text, string id, string scriptId)
	{
		Line(text, $"[sub_resource type=\"Resource\" id=\"{Escape(id)}\"]");
		Line(text, $"script = ExtResource(\"{scriptId}\")");
	}

	static string SubList(List<string> ids)
	{
		var parts = new List<string>();
		foreach (string id in ids)
		{
			parts.Add($"SubResource(\"{Escape(id)}\")");
		}
		return string.Join(", ", parts);
	}

	// A StringName literal.
	static string Name(string value)
	{
		return $"&\"{Escape(value)}\"";
	}

	static string Escape(string value)
	{
		return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
	}

	// LF on every platform, not StringBuilder.AppendLine's Environment.NewLine.
	static void Line(StringBuilder text, string line = "")
	{
		text.Append(line).Append('\n');
	}
}
