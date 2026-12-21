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
	// Inline cells (npcvar: / var: / spawn_loot: / teach: / start_quest: /
	// complete_quest: / behavior: / understands...) become sub-resources rather
	// than named files, so they need ids of their own.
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

	void WriteCondition(StringBuilder body, DialogueCondition condition)
	{
		if (condition == null)
		{
			return;
		}
		string value = condition.Kind switch
		{
			EDialogueCondition.Understands => $"SubResource(\"{AddUnderstands(condition)}\")",
			EDialogueCondition.Variable => $"SubResource(\"{AddVariable("ScriptVarCondition", condition.VariableId, condition.Test)}\")",
			_ => $"ExtResource(\"{ExternalId(condition.Target, "Cond")}\")",
		};
		Line(body, $"condition = {value}");
	}

	// `owner` is the id of the sub-resource the cell belongs to - deterministic,
	// so anything generated under it can be named after it.
	void WriteActions(StringBuilder body, string owner, string property, List<DialogueAction> actions)
	{
		if (actions.Count == 0)
		{
			return;
		}
		var references = new List<string>();
		foreach (DialogueAction action in actions)
		{
			references.Add(action.Command.Kind == EActionCommand.Named
				? $"ExtResource(\"{ExternalId(action.Target, "Act")}\")"
				: $"SubResource(\"{AddAction(action, $"{owner}_{property}")}\")");
		}
		Line(body, $"{property} = Array[Object]([{string.Join(", ", references)}])");
	}

	// The sub-resource for one inline command; returns its id. `cell` names where
	// it was written, e.g. Line_greeting_2_completeActions.
	string AddAction(DialogueAction action, string cell)
	{
		ActionCommand command = action.Command;
		switch (command.Kind)
		{
			case EActionCommand.SetVar:
				return AddVariable("SetScriptVarAction", action.VariableId, command);
			case EActionCommand.SpawnLoot:
				return AddGift(action);
			case EActionCommand.Teach:
				return AddLesson(action, cell);
			case EActionCommand.StartQuest:
				return AddTargeted("StartQuestAction", "quest", action.Target, "Quest");
			case EActionCommand.CompleteQuest:
				return AddTargeted("CompleteQuestAction", "quest", action.Target, "Quest");
			case EActionCommand.AddStatus:
				return AddTargeted("AddStatusEffectAction", "effect", action.Target, "Status");
			case EActionCommand.Behavior:
				return AddInline("SetSpeakerBehaviorAction", $"behavior = {Name(command.Name)}");
			case EActionCommand.Reappear:
				return AddInline("ReappearAction", $"place = {Name(command.Name)}");
			case EActionCommand.Disable:
				return AddInline("SetEntityDisabledAction", $"entity = {Name(command.Name)}");
			case EActionCommand.Enable:
				return AddInline("SetEntityDisabledAction", $"entity = {Name(command.Name)}", "disabled = false");
			default:
				throw new ArgumentException($"{command.Kind} has no inline resource", nameof(action));
		}
	}

	string AddVariable(string className, string id, ActionCommand command)
	{
		return AddInline(className, $"variable = {Name(id)}", $"op = {command.Op}", $"operand = {command.Operand}");
	}

	string AddTargeted(string className, string property, DialogueResource target, string prefix)
	{
		string id = NextInlineId();
		string script = ScriptId(className);
		AddInlineAs(id, script, $"{property} = ExtResource(\"{ExternalId(target, prefix)}\")");
		return id;
	}

	// One anonymous gift as the three nested resources a DropLootAction needs.
	// Written flat here because there is nothing to author: the item's name and
	// a count are the whole content, and anything richer (mods, a level) has
	// earned an authored .tres of its own.
	string AddGift(DialogueAction action)
	{
		string descriptorId = AddTargeted("ItemDescriptor", "item", action.Target, "Item");

		var count = new List<string> { $"descriptor = SubResource(\"{descriptorId}\")" };
		if (action.Command.Count != 1)
		{
			count.Add($"count = {action.Command.Count}");
		}
		string countId = AddInline("ItemCount", count.ToArray());

		string dropId = NextInlineId();
		string dropScript = ScriptId("DropLootAction");
		AddInlineAs(dropId, dropScript, $"loot = Array[ExtResource(\"{ScriptId("ItemCount")}\")]([SubResource(\"{countId}\")])");
		return dropId;
	}

	// One anonymous lesson as the TeachAction and the single TeachableConcept it
	// grants. Written flat here for the same reason a gift is: naming the thing
	// taught is the whole content. An authored .tres is still the answer for a
	// lesson reused across NPCs, one that grants several things, or one whose
	// payload is authored text.
	//
	// The concept's id is named after the cell it came from rather than counted:
	// a language lesson is identified by its resource path
	// (Player.LessonSourceKey), so a counted id would make an unrelated edit
	// higher in the sheet re-teach every lesson below it.
	string AddLesson(DialogueAction action, string cell)
	{
		(string teachable, string property, string prefix) = action.Command.TeachKind switch
		{
			"language" => ("LanguageTeachable", "language", "Lang"),
			"recipe" => ("RecipeTeachable", "recipe", "Recipe"),
			"region" => ("RegionTeachable", "region", "Region"),
			"item" => ("ItemTeachable", "item", "Item"),
			"bestiary" => ("MobTeachable", "species", "Species"),
			_ => throw new ArgumentException($"no concept teaches a '{action.Command.TeachKind}'", nameof(action)),
		};
		string conceptId = UniqueId($"Teach_{cell}_{prefix}_{action.Target.Name}");
		string conceptScript = ScriptId(teachable);
		var concept = new List<string> { $"{property} = ExtResource(\"{ExternalId(action.Target, prefix)}\")" };
		if (action.Command.Percent >= 0f)
		{
			concept.Add($"percent = {action.Command.Percent.ToString(CultureInfo.InvariantCulture)}");
		}
		AddInlineAs(conceptId, conceptScript, concept.ToArray());

		string teachId = NextInlineId();
		string teachScript = ScriptId("TeachAction");
		AddInlineAs(teachId, teachScript, $"concepts = Array[ExtResource(\"{ScriptId("TeachableConcept")}\")]([SubResource(\"{conceptId}\")])");
		return teachId;
	}

	string AddUnderstands(DialogueCondition condition)
	{
		string id = NextInlineId();
		string script = ScriptId("UnderstandsLanguageCondition");
		var properties = new List<string>();
		if (condition.Target != null)
		{
			properties.Add($"language = ExtResource(\"{ExternalId(condition.Target, "Lang")}\")");
		}
		properties.Add($"threshold = {condition.Understands.Threshold.ToString("0.##", CultureInfo.InvariantCulture)}");
		if (condition.Understands.Below)
		{
			properties.Add("below = true");
		}
		AddInlineAs(id, script, properties.ToArray());
		return id;
	}

	string AddInline(string className, params string[] properties)
	{
		string id = NextInlineId();
		AddInlineAs(id, ScriptId(className), properties);
		return id;
	}

	void AddInlineAs(string id, string scriptId, params string[] properties)
	{
		Open(_inline, id, scriptId);
		foreach (string property in properties)
		{
			Line(_inline, property);
		}
		Line(_inline);
	}

	string NextInlineId()
	{
		_inlineCount++;
		return $"Inline_{_inlineCount}";
	}

	// `id`, or `id_2`, `id_3`... if this file already used it.
	string UniqueId(string id)
	{
		string candidate = id;
		for (int n = 2; !_usedIds.Add(candidate); n++)
		{
			candidate = $"{id}_{n}";
		}
		return candidate;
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
