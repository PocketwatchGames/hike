using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// Serializes a SheetCharacter as the ConversationData .tres the game loads.
//
// The file is generated, but its identity is not: placements.tres and
// NpcSpawnEntry reference a conversation by uid, so an existing file's
// [gd_resource uid=...] is carried across a rewrite. A brand-new conversation
// is written without one and Godot assigns it on the next editor scan.
class TresWriter
{
	readonly ResourceIndex _index;
	readonly Report _report;
	readonly VarDeclarations _declarations;

	readonly List<ResRef> _externals = new List<ResRef>();
	readonly Dictionary<string, string> _externalIds = new Dictionary<string, string>(StringComparer.Ordinal);
	// Inline cells (npcvar: / var: / spawn_loot: / teach: / start_quest: /
	// complete_quest: / behavior: / understands) become sub-resources rather
	// than named files, so they need ids of their own. Reset per character alongside
	// the rest.
	readonly StringBuilder _inlineSubResources = new StringBuilder();
	int _inlineCount;
	readonly HashSet<string> _usedIds = new();

	public TresWriter(ResourceIndex index, Report report, VarDeclarations declarations)
	{
		_index = index;
		_report = report;
		_declarations = declarations;
	}

	public string Write(SheetCharacter character, string existingUid)
	{
		_externals.Clear();
		_externalIds.Clear();
		_inlineSubResources.Clear();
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
			SheetEntry entry = character.Entries[i];
			string id = $"Entry_{i + 1}";
			entryIds.Add(id);
			body.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
			body.AppendLine($"script = ExtResource(\"{entryScript}\")");
			AppendCondition(body, character, entry.Condition, entry.Row);
			body.AppendLine($"branch = &\"{entry.Branch}\"");
			AppendActions(body, id, "actions", character, entry.Actions, entry.Row);
			body.AppendLine();
		}

		foreach (SheetBranch branch in character.Branches)
		{
			// A sub-resource must be declared before anything references it.
			var lineIds = new List<string>();
			for (int i = 0; i < branch.Lines.Count; i++)
			{
				SheetLine line = branch.Lines[i];
				string lineId = $"Line_{branch.Name}_{i + 1}";
				lineIds.Add(lineId);
				body.AppendLine($"[sub_resource type=\"Resource\" id=\"{lineId}\"]");
				body.AppendLine($"script = ExtResource(\"{lineScript}\")");
				body.AppendLine($"locKey = &\"{line.Key}\"");
				AppendActions(body, lineId, "startActions", character, line.StartActions, line.Row);
				AppendActions(body, lineId, "completeActions", character, line.CompleteActions, line.Row);
				body.AppendLine();
			}

			string id = "Branch_" + branch.Name;
			branchIds.Add(id);
			body.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
			body.AppendLine($"script = ExtResource(\"{branchScript}\")");
			body.AppendLine($"name = &\"{branch.Name}\"");
			AppendLanguage(body, character, branch.Language, branch.Row);
			if (lineIds.Count > 0)
			{
				body.AppendLine($"lines = [{SubList(lineIds)}]");
			}
			if (branch.ExitGroup.Length > 0)
			{
				body.AppendLine($"exitGroup = &\"{branch.ExitGroup}\"");
			}
			if (branch.IsPrimaryGroupEntry)
			{
				body.AppendLine("isPrimaryGroupEntry = true");
			}
			if (!branch.Dismissable)
			{
				body.AppendLine("dismissable = false");
			}
			body.AppendLine();
		}

		foreach (SheetGroup group in character.Groups)
		{
			var responseIds = new List<string>();
			for (int i = 0; i < group.Responses.Count; i++)
			{
				SheetResponse response = group.Responses[i];
				string id = $"Resp_{group.Name}_{i + 1}";
				responseIds.Add(id);
				body.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
				body.AppendLine($"script = ExtResource(\"{responseScript}\")");
				if (response.LocKey.Length > 0)
				{
					body.AppendLine($"textLocKey = &\"{response.LocKey}\"");
				}
				AppendLanguage(body, character, response.Language, response.Row);
				AppendCondition(body, character, response.Condition, response.Row);
				if (response.Destination.Length > 0)
				{
					body.AppendLine($"destination = &\"{response.Destination}\"");
				}
				AppendActions(body, id, "startActions", character, response.StartActions, response.Row);
				AppendActions(body, id, "completeActions", character, response.CompleteActions, response.Row);
				body.AppendLine();
			}

			string groupId = "Group_" + group.Name;
			groupIds.Add(groupId);
			body.AppendLine($"[sub_resource type=\"Resource\" id=\"{groupId}\"]");
			body.AppendLine($"script = ExtResource(\"{groupScript}\")");
			body.AppendLine($"name = &\"{group.Name}\"");
			body.AppendLine($"responses = [{SubList(responseIds)}]");
			body.AppendLine();
		}

		body.AppendLine("[resource]");
		body.AppendLine($"script = ExtResource(\"{dataScript}\")");
		body.AppendLine($"entryBranches = [{SubList(entryIds)}]");
		body.AppendLine($"branches = [{SubList(branchIds)}]");
		body.AppendLine($"responseGroups = [{SubList(groupIds)}]");
		if (character.NameKey.Length > 0)
		{
			body.AppendLine($"nameLocKey = &\"{character.NameKey}\"");
		}
		if (character.DescriptionKey.Length > 0)
		{
			body.AppendLine($"descriptionLocKey = &\"{character.DescriptionKey}\"");
		}
		if (character.ShopLines.Count > 0)
		{
			var pairs = new List<string>();
			foreach (SheetShopLine line in character.ShopLines)
			{
				pairs.Add($"&\"{line.Moment}\": &\"{line.Key}\"");
			}
			body.AppendLine("shopLines = Dictionary[StringName, StringName]({");
			body.AppendLine(string.Join(",\n", pairs));
			body.AppendLine("})");
		}

		var file = new StringBuilder();
		string uidAttribute = existingUid != null ? $" uid=\"{existingUid}\"" : "";
		file.AppendLine($"[gd_resource type=\"Resource\" script_class=\"ConversationData\" format=3{uidAttribute}]");
		file.AppendLine();
		foreach (ResRef external in _externals)
		{
			string type = external.ResPath.EndsWith(".cs", StringComparison.Ordinal) ? "Script" : "Resource";
			string uid = external.Uid != null ? $" uid=\"{external.Uid}\"" : "";
			file.AppendLine($"[ext_resource type=\"{type}\"{uid} path=\"{external.ResPath}\" id=\"{_externalIds[external.ResPath]}\"]");
		}
		file.AppendLine();
		file.Append(_inlineSubResources);
		file.Append(body);
		return file.ToString();
	}

	void AppendLanguage(StringBuilder body, SheetCharacter character, string name, SheetRow row)
	{
		if (name == null)
		{
			return;
		}
		ResRef language = _index.Language(character.World, name);
		if (language == null)
		{
			_report.Error(row, $"unknown language '{name}' - no LanguageData under resources/ declares it");
			return;
		}
		body.AppendLine($"language = ExtResource(\"{ExternalId(language, "Lang")}\")");
	}

	void AppendCondition(StringBuilder body, SheetCharacter character, string name, SheetRow row)
	{
		if (name == null)
		{
			return;
		}
		if (ActionCommand.IsInlineActionToken(name))
		{
			_report.Error(row, $"'{name}' is an action, not a condition (the gate for 'does the player know it yet' is e.g. 'understands<100%')");
			return;
		}
		if (UnderstandsCell.IsUnderstandsToken(name))
		{
			UnderstandsRef gate = UnderstandsCell.Parse(name, _index, character.World, row, _report);
			if (gate != null)
			{
				body.AppendLine($"condition = SubResource(\"{AppendUnderstands(gate)}\")");
			}
			return;
		}
		if (ScriptVarCell.IsVarToken(name))
		{
			ScriptVarRef reference = ScriptVarCell.ParseCondition(name, character.Name, row, _report);
			if (reference == null)
			{
				return;
			}
			string id = DeclareVar(reference, character, row, "ScriptVarCondition");
			if (id != null)
			{
				body.AppendLine($"condition = SubResource(\"{id}\")");
			}
			return;
		}
		ResRef condition = _index.Condition(character.World, name);
		if (condition == null)
		{
			_report.Error(row, $"unknown condition '{name}' - no .tres by that name in {ConditionFolders(character.World)}");
			return;
		}
		body.AppendLine($"condition = ExtResource(\"{ExternalId(condition, "Cond")}\")");
	}

	// Writes the sub-resource for one inline npcvar: / var: cell and returns its
	// id. npcvars are declared by their use here; a var: must already be
	// authored, so a name that is not is the typo it looks like.
	string DeclareVar(ScriptVarRef reference, SheetCharacter character, SheetRow row, string className)
	{
		if (reference.IsNpcVar)
		{
			if (_index.IsAuthoredVariable(reference.Id))
			{
				_report.Error(row, $"npcvar '{reference.Id}' collides with a variable authored in resources/data/worlds/shared/script_variables/ - rename one of them");
				return null;
			}
			_declarations.Declare(reference, character.World, character.Name);
		}
		else if (!_index.IsAuthoredVariable(reference.Id))
		{
			_report.Error(row, $"unknown variable '{reference.Id}' - no ScriptVariableData in resources/data/worlds/shared/script_variables/ declares it (an NPC's own flag is 'npcvar:', which declares itself)");
			return null;
		}

		string id = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId(className)}\")");
		_inlineSubResources.AppendLine($"variable = &\"{reference.Id}\"");
		_inlineSubResources.AppendLine($"op = {reference.Op}");
		_inlineSubResources.AppendLine($"operand = {reference.Operand}");
		_inlineSubResources.AppendLine();
		return id;
	}

	// `owner` is the id of the sub-resource the cell belongs to — deterministic,
	// so anything generated under it can be named after it.
	void AppendActions(StringBuilder body, string owner, string property, SheetCharacter character, List<string> names, SheetRow row)
	{
		if (names.Count == 0)
		{
			return;
		}
		var ids = new List<string>();
		foreach (string name in names)
		{
			ActionCommand command = ActionCommand.Parse(name, out string error);
			if (command == null)
			{
				_report.Error(row, error);
				continue;
			}
			switch (command.Kind)
			{
				case EActionCommand.SpawnLoot:
				{
					SpawnLootRef gift = SpawnLootCell.Resolve(command, _index, character.World, row, _report);
					if (gift != null)
					{
						ids.Add($"SubResource(\"{AppendGift(gift)}\")");
					}
					continue;
				}
				case EActionCommand.StartQuest:
				case EActionCommand.CompleteQuest:
				{
					QuestRef quest = QuestCell.Resolve(command, _index, character.World, row, _report);
					if (quest != null)
					{
						ids.Add($"SubResource(\"{AppendQuest(quest)}\")");
					}
					continue;
				}
				case EActionCommand.AddStatus:
				{
					ResRef effect = _index.StatusEffect(character.World, command.Name);
					if (effect == null)
					{
						_report.Error(row, $"unknown status effect '{command.Name}' - no StatusEffectData .tres by that basename under resources/ (or worlds/{character.World}/)");
						continue;
					}
					ids.Add($"SubResource(\"{AppendAddStatus(effect)}\")");
					continue;
				}
				case EActionCommand.Behavior:
					ids.Add($"SubResource(\"{AppendBehavior(command.Name)}\")");
					continue;
				case EActionCommand.Reappear:
					ids.Add($"SubResource(\"{AppendReappear(command.Name)}\")");
					continue;
				case EActionCommand.Disable:
				case EActionCommand.Enable:
					ids.Add($"SubResource(\"{AppendSetDisabled(command.Name, command.Kind == EActionCommand.Disable)}\")");
					continue;
				case EActionCommand.Teach:
				{
					TeachRef lesson = TeachCell.Resolve(command, _index, character.World, row, _report);
					if (lesson != null)
					{
						ids.Add($"SubResource(\"{AppendLesson(lesson, $"{owner}_{property}")}\")");
					}
					continue;
				}
				case EActionCommand.SetVar:
				{
					string varId = DeclareVar(ScriptVarCell.FromCommand(command, character.Name), character, row, "SetScriptVarAction");
					if (varId != null)
					{
						ids.Add($"SubResource(\"{varId}\")");
					}
					continue;
				}
			}
			ResRef action = _index.Action(character.World, name);
			if (action == null)
			{
				_report.Error(row, $"unknown action '{name}' - no .tres by that name in {ActionFolders(character.World)}");
				continue;
			}
			ids.Add($"ExtResource(\"{ExternalId(action, "Act")}\")");
		}
		if (ids.Count == 0)
		{
			return;
		}
		body.AppendLine($"{property} = Array[Object]([{string.Join(", ", ids)}])");
	}

	// One anonymous gift as the three nested resources a DropLootAction needs.
	// Written flat here because there is nothing to author: the item's name and
	// a count are the whole content, and anything richer (mods, a level) has
	// earned an authored .tres of its own.
	string AppendGift(SpawnLootRef gift)
	{
		string descriptorId = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{descriptorId}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId("ItemDescriptor")}\")");
		_inlineSubResources.AppendLine($"item = ExtResource(\"{ExternalId(gift.Item, "Item")}\")");
		_inlineSubResources.AppendLine();

		string countId = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{countId}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId("ItemCount")}\")");
		_inlineSubResources.AppendLine($"descriptor = SubResource(\"{descriptorId}\")");
		if (gift.Count != 1)
		{
			_inlineSubResources.AppendLine($"count = {gift.Count}");
		}
		_inlineSubResources.AppendLine();

		string dropId = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{dropId}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId("DropLootAction")}\")");
		_inlineSubResources.AppendLine($"loot = Array[ExtResource(\"{ScriptId("ItemCount")}\")]([SubResource(\"{countId}\")])");
		_inlineSubResources.AppendLine();
		return dropId;
	}

	// One anonymous lesson as the TeachAction and the single TeachableConcept it
	// grants. Written flat here for the same reason a gift is: naming the thing
	// taught is the whole content. TeachAction.learnEffect is deliberately left
	// unset - an fx is a presentation choice with nowhere to live in a cell, and
	// a lesson that wants one has earned an authored .tres.
	//
	// The concept's id is named after the cell it came from (`cell`, e.g.
	// Line_greeting_2_completeActions) rather than counted: a language lesson is
	// identified by its resource path (Player.LessonSourceKey), so a counted id
	// would make an unrelated edit higher in the sheet re-teach every lesson
	// below it.
	string AppendLesson(TeachRef lesson, string cell)
	{
		string conceptId = UniqueId($"Teach_{cell}_{lesson.Prefix}_{lesson.Target.Name}");
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{conceptId}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId(lesson.Teachable)}\")");
		_inlineSubResources.AppendLine($"{lesson.Property} = ExtResource(\"{ExternalId(lesson.Target, lesson.Prefix)}\")");
		if (lesson.Percent >= 0f)
		{
			_inlineSubResources.AppendLine($"percent = {lesson.Percent.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
		}
		_inlineSubResources.AppendLine();

		string teachId = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{teachId}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId("TeachAction")}\")");
		_inlineSubResources.AppendLine($"concepts = Array[ExtResource(\"{ScriptId("TeachableConcept")}\")]([SubResource(\"{conceptId}\")])");
		_inlineSubResources.AppendLine();
		return teachId;
	}

	string AppendQuest(QuestRef quest)
	{
		string id = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId(quest.ActionClass)}\")");
		_inlineSubResources.AppendLine($"quest = ExtResource(\"{ExternalId(quest.Quest, "Quest")}\")");
		_inlineSubResources.AppendLine();
		return id;
	}

	string AppendAddStatus(ResRef effect)
	{
		string id = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId("AddStatusEffectAction")}\")");
		_inlineSubResources.AppendLine($"effect = ExtResource(\"{ExternalId(effect, "Status")}\")");
		_inlineSubResources.AppendLine();
		return id;
	}

	string AppendBehavior(string node)
	{
		string id = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId("SetSpeakerBehaviorAction")}\")");
		_inlineSubResources.AppendLine($"behavior = &\"{node}\"");
		_inlineSubResources.AppendLine();
		return id;
	}

	string AppendReappear(string place)
	{
		string id = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId("ReappearAction")}\")");
		_inlineSubResources.AppendLine($"place = &\"{place}\"");
		_inlineSubResources.AppendLine();
		return id;
	}

	// The name is a painter placement, which the importer cannot see;
	// worldmap_check holds it against the world's placements.
	string AppendSetDisabled(string entity, bool disabled)
	{
		string id = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId("SetEntityDisabledAction")}\")");
		_inlineSubResources.AppendLine($"entity = &\"{entity}\"");
		if (!disabled)
		{
			_inlineSubResources.AppendLine("disabled = false");
		}
		_inlineSubResources.AppendLine();
		return id;
	}

	string AppendUnderstands(UnderstandsRef gate)
	{
		string id = NextInlineId();
		_inlineSubResources.AppendLine($"[sub_resource type=\"Resource\" id=\"{id}\"]");
		_inlineSubResources.AppendLine($"script = ExtResource(\"{ScriptId("UnderstandsLanguageCondition")}\")");
		if (gate.Language != null)
		{
			_inlineSubResources.AppendLine($"language = ExtResource(\"{ExternalId(gate.Language, "Lang")}\")");
		}
		_inlineSubResources.AppendLine($"threshold = {gate.Threshold.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}");
		if (gate.Below)
		{
			_inlineSubResources.AppendLine("below = true");
		}
		_inlineSubResources.AppendLine();
		return id;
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

	static string ConditionFolders(string world)
	{
		return $"resources/data/dialogue_scripts/conditions/, resources/data/worlds/shared/conversation/conditions/ or resources/data/worlds/{world}/conversations/conditions/";
	}

	static string ActionFolders(string world)
	{
		return $"resources/data/dialogue_scripts/actions/, resources/data/worlds/shared/conversation/actions/ or resources/data/worlds/{world}/conversations/actions/";
	}

	string ScriptId(string className)
	{
		ResRef script = _index.Script(className);
		if (script == null)
		{
			throw new InvalidOperationException($"No .cs.uid sidecar found for {className} - run tools/validate_uids --fix");
		}
		return ExternalId(script, "Script");
	}

	string ExternalId(ResRef reference, string prefix)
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

	static string SubList(List<string> ids)
	{
		var parts = new List<string>();
		foreach (string id in ids)
		{
			parts.Add($"SubResource(\"{id}\")");
		}
		return string.Join(", ", parts);
	}

	// Writes only when the bytes actually change, so a build that imports
	// nothing new leaves mtimes (and Godot's importer) alone.
	public static bool WriteIfChanged(string path, string contents)
	{
		if (File.Exists(path) && File.ReadAllText(path, Encoding.UTF8) == contents)
		{
			return false;
		}
		Directory.CreateDirectory(Path.GetDirectoryName(path));
		File.WriteAllText(path, contents, new UTF8Encoding(false));
		return true;
	}
}
