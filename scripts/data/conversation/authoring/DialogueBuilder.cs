using System;
using System.Collections.Generic;

// Turns rows into characters: branches, response groups, openings and the loc
// keys the text lands under. Reads no files, so it can run on every edit.
public static class DialogueBuilder
{
	// Reserved value in the `conversation key` column: the row declares a
	// ConversationEntry (a conditional way into the conversation) rather than a
	// branch of its own.
	public const string EntryKey = "entry";

	// `options` keyword: the player cannot close the conversation while this
	// branch is showing (its lines, then its chooser).
	const string UndismissableOption = "undismissable";

	// Groups rows into characters and resolves the graph: branches, response
	// groups, entries, and the loc keys the text lands under.
	public static List<DialogueCharacter> Build(List<DialogueRow> rows, string world, DialogueProblemList problems)
	{
		var characters = new List<DialogueCharacter>();
		var byName = new Dictionary<string, DialogueCharacter>(StringComparer.Ordinal);
		DialogueBranch openBranch = null;
		string openCharacter = null;

		foreach (DialogueRow row in rows)
		{
			if (!byName.TryGetValue(row.Character, out DialogueCharacter character))
			{
				character = new DialogueCharacter { Name = row.Character, World = world, FirstRow = row };
				byName[row.Character] = character;
				characters.Add(character);
			}
			if (openCharacter != row.Character)
			{
				openBranch = null;
				openCharacter = row.Character;
			}

			ApplyCharacterFields(character, row, problems);
			if (row.Player.Length == 0 && row.Key.Length == 0 && row.Goto.Length == 0 && row.Language.Length == 0
				&& row.Condition.Length == 0 && row.Options.Length == 0 && row.OnStart.Length == 0 && row.OnComplete.Length == 0 && row.Text.Length == 0)
			{
				// Nothing but the character's own name / description.
				continue;
			}

			if (row.Options.Length > 0 && (row.IsPlayer || row.Key.Equals(EntryKey, StringComparison.OrdinalIgnoreCase)
				|| row.Key.StartsWith(ShopMoment.SheetPrefix, StringComparison.OrdinalIgnoreCase)))
			{
				problems.Error(row, "options describe an NPC branch - put them on one of the branch's own rows");
			}

			if (row.IsPlayer)
			{
				openBranch = null;
				AddResponse(character, row, problems);
				continue;
			}
			if (row.Key.Equals(EntryKey, StringComparison.OrdinalIgnoreCase))
			{
				openBranch = null;
				AddEntry(character, row, problems);
				continue;
			}
			if (row.Key.StartsWith(ShopMoment.SheetPrefix, StringComparison.OrdinalIgnoreCase))
			{
				openBranch = null;
				AddShopLine(character, row, problems);
				continue;
			}
			if (row.Key.Length == 0)
			{
				// Continuation: another paragraph of the branch above.
				if (openBranch == null)
				{
					problems.Error(row, "blank conversation key with no branch above it to continue");
					continue;
				}
				ApplyBranchFields(openBranch, row, problems);
				AddLine(character, openBranch, row, problems);
				continue;
			}
			openBranch = AddBranch(character, row, problems);
		}

		foreach (DialogueCharacter character in characters)
		{
			Resolve(character, problems);
		}
		return characters;
	}

	// name and description describe the CHARACTER, not the row, and may be
	// written on any of its rows - one each per character.
	static void ApplyCharacterFields(DialogueCharacter character, DialogueRow row, DialogueProblemList problems)
	{
		if (row.Name.Length > 0)
		{
			if (character.NameRow != null)
			{
				problems.Error(row, $"{character.Name} is already named at {character.NameRow.Where} - a character has one name");
			}
			else
			{
				character.NameKey = character.Name + "_name";
				character.NameRow = row;
				character.Strings.Add(new KeyValuePair<string, string>(character.NameKey, row.Name));
			}
		}
		if (row.Description.Length > 0)
		{
			if (character.DescriptionRow != null)
			{
				problems.Error(row, $"{character.Name} is already described at {character.DescriptionRow.Where} - a character has one description");
			}
			else
			{
				character.DescriptionKey = character.Name + "_description";
				character.DescriptionRow = row;
				character.Strings.Add(new KeyValuePair<string, string>(character.DescriptionKey, row.Description));
			}
		}
	}

	static DialogueBranch AddBranch(DialogueCharacter character, DialogueRow row, DialogueProblemList problems)
	{
		foreach (DialogueBranch existing in character.Branches)
		{
			if (existing.Name == row.Key)
			{
				problems.Error(row, $"duplicate branch '{row.Key}' - it is already declared at {existing.Row.Where}");
				return existing;
			}
		}
		var branch = new DialogueBranch { Name = row.Key, Row = row };
		character.Branches.Add(branch);
		ApplyBranchFields(branch, row, problems);
		AddLine(character, branch, row, problems);
		return branch;
	}

	// goto, language, condition and options describe the whole branch, not the paragraph
	// they sit beside, and may be written on ANY of its rows - one each per
	// branch, and a second claim is an error rather than a silent overwrite.
	// `on start` / `on complete` are the exception: they belong to the paragraph
	// on their own row (AddLine).
	static void ApplyBranchFields(DialogueBranch branch, DialogueRow row, DialogueProblemList problems)
	{
		if (row.Goto.Length > 0)
		{
			if (branch.GotoRow != null)
			{
				problems.Error(row, $"branch '{branch.Name}' already goes to '{branch.ExitGroup}' at {branch.GotoRow.Where} - a branch has one exit");
			}
			else
			{
				branch.ExitGroup = row.Goto;
				branch.GotoRow = row;
			}
		}
		if (row.Language.Length > 0)
		{
			if (branch.LanguageRow != null)
			{
				problems.Error(row, $"branch '{branch.Name}' already speaks '{branch.Language}' at {branch.LanguageRow.Where} - a branch has one default language (switch tongue mid-line with a [lang:...] span instead)");
			}
			else
			{
				branch.Language = row.Language;
				branch.LanguageRow = row;
			}
		}
		if (row.Condition.Length > 0)
		{
			List<string> conditions = ActionCommand.SplitCell(row.Condition);
			if (branch.ConditionRow != null)
			{
				problems.Error(row, $"branch '{branch.Name}' already has the condition '{branch.Condition.Token}' at {branch.ConditionRow.Where} - a branch has one condition");
			}
			else if (conditions.Count > 1)
			{
				problems.Error(row, "a branch has one condition slot - there is no way to and two together yet");
			}
			else if (conditions.Count == 1)
			{
				branch.Condition = new DialogueCondition { Token = conditions[0] };
				branch.ConditionRow = row;
			}
		}
		if (row.Options.Length > 0)
		{
			if (branch.OptionsRow != null)
			{
				problems.Error(row, $"branch '{branch.Name}' already has its options at {branch.OptionsRow.Where} - put them all in one cell, ';'-separated");
				return;
			}
			branch.OptionsRow = row;
			foreach (string option in ActionCommand.SplitCell(row.Options))
			{
				if (option.Equals(UndismissableOption, StringComparison.OrdinalIgnoreCase))
				{
					branch.Dismissable = false;
				}
				else
				{
					problems.Error(row, $"unknown option '{option}' - the options are: {UndismissableOption}");
				}
			}
		}
	}

	static void AddLine(DialogueCharacter character, DialogueBranch branch, DialogueRow row, DialogueProblemList problems)
	{
		if (row.Text.Length == 0)
		{
			if (row.OnStart.Length > 0 || row.OnComplete.Length > 0)
			{
				problems.Error(row, "'on start' / 'on complete' belong to the paragraph on their row, and this row has no text - put them beside a line");
			}
			return;
		}
		string key = $"{character.Name}_{branch.Name}_{(branch.Lines.Count + 1):00}";
		branch.Lines.Add(new DialogueLine
		{
			Key = key,
			StartActions = DialogueAction.FromCell(row.OnStart),
			CompleteActions = DialogueAction.FromCell(row.OnComplete),
			Row = row,
		});
		character.Strings.Add(new KeyValuePair<string, string>(key, row.Text));
	}

	static void AddResponse(DialogueCharacter character, DialogueRow row, DialogueProblemList problems)
	{
		if (row.Key.Length == 0)
		{
			problems.Error(row, "a player row needs a conversation key - it names the response group this choice belongs to");
			return;
		}
		DialogueGroup group = null;
		foreach (DialogueGroup existing in character.Groups)
		{
			if (existing.Name == row.Key)
			{
				group = existing;
				break;
			}
		}
		if (group == null)
		{
			group = new DialogueGroup { Name = row.Key, Row = row };
			character.Groups.Add(group);
		}

		var response = new DialogueResponse
		{
			Language = NullIfEmpty(row.Language),
			Destination = row.Goto,
			StartActions = DialogueAction.FromCell(row.OnStart),
			CompleteActions = DialogueAction.FromCell(row.OnComplete),
			Row = row,
		};
		List<string> conditions = ActionCommand.SplitCell(row.Condition);
		if (conditions.Count > 1)
		{
			problems.Error(row, "a response has one condition slot - there is no way to and two together yet");
		}
		if (conditions.Count > 0)
		{
			response.Condition = new DialogueCondition { Token = conditions[0] };
		}
		if (row.Text.Length > 0)
		{
			// Keyed by destination rather than group position, so inserting a
			// choice above this one does not renumber its text.
			string stem = row.Goto.Length > 0 ? row.Goto : "end";
			string key = $"{character.Name}_{group.Name}_{stem}";
			int suffix = 2;
			while (HasKey(character, key))
			{
				key = $"{character.Name}_{group.Name}_{stem}_{suffix}";
				suffix++;
			}
			response.LocKey = key;
			character.Strings.Add(new KeyValuePair<string, string>(key, row.Text));
		}
		group.Responses.Add(response);
	}

	static void AddEntry(DialogueCharacter character, DialogueRow row, DialogueProblemList problems)
	{
		if (row.Text.Length > 0)
		{
			problems.Error(row, "an 'entry' row has no text of its own - it points at the branch that speaks");
		}
		if (row.Goto.Length == 0)
		{
			problems.Error(row, "an 'entry' row needs a goto naming the branch it opens on");
			return;
		}
		var entry = new DialogueEntry
		{
			Branch = row.Goto,
			Actions = DialogueAction.FromCell(row.OnStart),
			Row = row,
		};
		if (row.OnComplete.Length > 0)
		{
			problems.Error(row, "an 'entry' row fires as the conversation opens - its actions go in 'on start'");
		}
		List<string> conditions = ActionCommand.SplitCell(row.Condition);
		if (conditions.Count > 1)
		{
			problems.Error(row, "an entry has one condition slot - there is no way to and two together yet");
		}
		if (conditions.Count > 0)
		{
			entry.Condition = new DialogueCondition { Token = conditions[0] };
		}
		character.Entries.Add(entry);
	}

	// A shop line is one paragraph spoken in the merchant's own tongue at a fixed
	// moment of the trade screen, so everything a branch could add is refused
	// rather than silently dropped.
	static void AddShopLine(DialogueCharacter character, DialogueRow row, DialogueProblemList problems)
	{
		string moment = row.Key.Substring(ShopMoment.SheetPrefix.Length).Trim();
		if (!ShopMoment.IsKnown(moment))
		{
			problems.Error(row, $"unknown shop moment '{moment}' - the moments are: {string.Join(", ", ShopMoment.All)}");
			return;
		}
		if (row.Text.Length == 0)
		{
			problems.Error(row, $"'{row.Key}' has no text - a shop row is the line the merchant says");
		}
		if (row.Goto.Length > 0 || row.Language.Length > 0 || row.Condition.Length > 0 || row.OnStart.Length > 0 || row.OnComplete.Length > 0)
		{
			problems.Error(row, "a shop row is only its text - it has no goto, language, condition or actions");
		}
		foreach (DialogueShopLine existing in character.ShopLines)
		{
			if (existing.Moment == moment)
			{
				problems.Error(row, $"{character.Name} already says '{moment}' at {existing.Row.Where} - a moment has one line");
				return;
			}
		}
		string key = $"{character.Name}_shop_{moment}";
		character.ShopLines.Add(new DialogueShopLine { Moment = moment, Key = key, Row = row });
		character.Strings.Add(new KeyValuePair<string, string>(key, row.Text));
	}

	// Cross-checks the graph and fills in what the sheet leaves implicit: the
	// fallback entry and which branch is a group's canonical introduction.
	static void Resolve(DialogueCharacter character, DialogueProblemList problems)
	{
		var branchNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (DialogueBranch branch in character.Branches)
		{
			branchNames.Add(branch.Name);
		}
		var groupNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (DialogueGroup group in character.Groups)
		{
			groupNames.Add(group.Name);
		}

		foreach (DialogueBranch branch in character.Branches)
		{
			if (branch.ExitGroup.Length > 0 && !groupNames.Contains(branch.ExitGroup))
			{
				problems.Error(branch.Row, $"branch '{branch.Name}' goes to '{branch.ExitGroup}', which no player row declares as a response group");
			}
		}
		foreach (DialogueGroup group in character.Groups)
		{
			foreach (DialogueResponse response in group.Responses)
			{
				if (response.Destination.Length == 0)
				{
					continue;
				}
				DialogueBranch destination = FindBranch(character, response.Destination);
				if (destination == null)
				{
					problems.Error(response.Row, $"response goes to '{response.Destination}', which is not a branch of {character.Name}");
				}
				else if (destination.ConditionRow != null)
				{
					// The runtime has no branch condition - it gates only the opening,
					// so a goto would walk straight past it.
					problems.Error(response.Row, $"response goes to '{response.Destination}', which has a condition at {destination.ConditionRow.Where} - a branch's condition gates only opening the conversation on it, and a goto would ignore it; put the condition on this response instead, or goto an unconditioned branch");
				}
			}
		}
		foreach (DialogueEntry entry in character.Entries)
		{
			if (!branchNames.Contains(entry.Branch))
			{
				problems.Error(entry.Row, $"entry goes to '{entry.Branch}', which is not a branch of {character.Name}");
			}
		}

		if (character.Entries.Count > 0)
		{
			// Two ways of writing the openings would leave the reader to work out
			// how they interleave.
			foreach (DialogueBranch branch in character.Branches)
			{
				if (branch.ConditionRow != null)
				{
					problems.Error(branch.ConditionRow, $"{character.Name} declares 'entry' rows, so its openings are written there - move this condition onto an 'entry' row, or replace the 'entry' rows with conditions on the branches");
				}
			}
		}
		else
		{
			// No explicit entry rows: the conversation opens on the first branch,
			// in sheet order, whose condition passes. The first unconditional
			// branch is the fallback and ends the walk.
			if (character.Branches.Count == 0)
			{
				// A character who only trades (the merchant defaults) has nothing
				// to open a conversation on, and needs nothing.
				if (character.ShopLines.Count == 0 || character.Groups.Count > 0)
				{
					problems.Error(character.FirstRow, $"{character.Name} has no branches");
				}
				return;
			}
			DialogueBranch fallback = null;
			foreach (DialogueBranch branch in character.Branches)
			{
				if (fallback != null)
				{
					if (branch.ConditionRow != null)
					{
						problems.Error(branch.ConditionRow, $"branch '{branch.Name}' can never open the conversation - '{fallback.Name}' above it has no condition and always opens first; move this branch above it");
					}
					continue;
				}
				character.Entries.Add(new DialogueEntry { Branch = branch.Name, Condition = branch.Condition, Row = branch.ConditionRow ?? branch.Row });
				if (branch.ConditionRow == null)
				{
					fallback = branch;
				}
			}
		}

		// The runtime scores a group's response visibility against ONE canonical
		// branch; the first branch that reaches a group is that branch.
		var claimed = new HashSet<string>(StringComparer.Ordinal);
		foreach (DialogueBranch branch in character.Branches)
		{
			if (branch.ExitGroup.Length > 0 && claimed.Add(branch.ExitGroup))
			{
				branch.IsPrimaryGroupEntry = true;
			}
		}

		// Reachability, as warnings: a typo'd goto is an error above, but an
		// orphan is usually a half-finished edit rather than a mistake.
		var reachedGroups = new HashSet<string>(StringComparer.Ordinal);
		foreach (DialogueBranch branch in character.Branches)
		{
			if (branch.ExitGroup.Length > 0)
			{
				reachedGroups.Add(branch.ExitGroup);
			}
		}
		foreach (DialogueGroup group in character.Groups)
		{
			if (!reachedGroups.Contains(group.Name))
			{
				problems.Warn(group.Row, $"response group '{group.Name}' is never reached - no branch of {character.Name} goes to it");
			}
		}
		var reachedBranches = new HashSet<string>(StringComparer.Ordinal);
		foreach (DialogueEntry entry in character.Entries)
		{
			reachedBranches.Add(entry.Branch);
		}
		foreach (DialogueGroup group in character.Groups)
		{
			foreach (DialogueResponse response in group.Responses)
			{
				if (response.Destination.Length > 0)
				{
					reachedBranches.Add(response.Destination);
				}
			}
		}
		foreach (DialogueBranch branch in character.Branches)
		{
			if (!reachedBranches.Contains(branch.Name))
			{
				problems.Warn(branch.Row, $"branch '{branch.Name}' is never reached - no entry or response goes to it (fine if a world script says it: WorldScriptApi.Say)");
			}
		}
	}

	static DialogueBranch FindBranch(DialogueCharacter character, string name)
	{
		foreach (DialogueBranch branch in character.Branches)
		{
			if (branch.Name == name)
			{
				return branch;
			}
		}
		return null;
	}

	static bool HasKey(DialogueCharacter character, string key)
	{
		foreach (KeyValuePair<string, string> pair in character.Strings)
		{
			if (pair.Key == key)
			{
				return true;
			}
		}
		return false;
	}

	static string NullIfEmpty(string value)
	{
		return value.Length > 0 ? value : null;
	}
}
