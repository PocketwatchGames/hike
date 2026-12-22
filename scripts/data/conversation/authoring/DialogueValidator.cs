using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// What is wrong with dialogue that is well formed: text that will not show as
// meant, and conversations that will not play as meant. Runs after the rows are
// built into characters and everything they name is looked up, on every edit in
// the tool and on every build.
//
// A warning here must be worth a writer's time: anything a check cannot be sure
// of, it leaves out.
public static class DialogueValidator
{
	// A player choice asking whether the speaker knows the common tongue.
	static readonly Regex AsksForCommon = new Regex(@"\b(do|can|could) you\b.*\b(speak|know|understand|talk)\b.*\bcommon\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	public static void Check(IReadOnlyList<DialogueCharacter> characters, DialogueNameIndex index, DialogueLimits limits, DialogueProblemList problems)
	{
		var uses = new DialogueVariableUses(characters, index);
		foreach (DialogueCharacter character in characters)
		{
			CheckText(character, index, limits, problems);
			CheckVariableTypes(character, index, problems);
			// One mistake, one problem: a goto that names nothing would also leave
			// the branch it meant unreached.
			if (character.HasErrors)
			{
				continue;
			}
			CheckReached(character, problems);
			CheckLoops(character, problems);
			CheckOpeners(character, index, problems);
			DialogueFlow.Check(character, index, uses, problems);
		}
		uses.Check(problems);
	}

	// ---- Text -----------------------------------------------------------------

	static void CheckText(DialogueCharacter character, DialogueNameIndex index, DialogueLimits limits, DialogueProblemList problems)
	{
		void CheckShown(DialogueRow row, string text)
		{
			string undrawable = DialogueText.FirstUndrawable(text);
			if (undrawable != null)
			{
				problems.Error(row, $"the game's font cannot draw '{undrawable}' (U+{char.ConvertToUtf32(undrawable, 0):X4}) - use a character it has");
			}
			TextMarkup.Check(text, index.LanguageIds, index.ControlIds, message => problems.Warn(row, message));
		}
		if (character.NameRow != null)
		{
			CheckShown(character.NameRow, character.NameRow.Name);
		}
		if (character.DescriptionRow != null)
		{
			CheckShown(character.DescriptionRow, character.DescriptionRow.Description);
		}
		foreach (DialogueRow row in character.TextRows)
		{
			CheckShown(row, row.Text);
			int words = TextMarkup.CountWords(row.Text);
			ELineLength length = limits.Judge(words);
			if (length != ELineLength.Fits)
			{
				problems.WarnLength(row, length, length == ELineLength.OverCeiling
					? $"{words} words - the limit is {limits.CeilingWords}, so split this line"
					: $"{words} words - aim for {limits.TargetWords} or fewer");
			}
		}
	}

	// ---- Variables ------------------------------------------------------------

	// An npcvar is a number as soon as one use of it is, so only a variable
	// declared by hand can be ordered by mistake.
	static void CheckVariableTypes(DialogueCharacter character, DialogueNameIndex index, DialogueProblemList problems)
	{
		foreach ((DialogueCommand condition, DialogueRow row) in character.Conditions())
		{
			if (condition.VariableId != null && condition.Command.Argument("operator").Text is not ("=" or "!=")
				&& index.AuthoredVariable(condition.VariableId)?.IsBool == true)
			{
				problems.Warn(row, $"'{condition.Token}' compares sizes, but '{condition.VariableId}' is a true/false variable - only = and != mean anything on it");
			}
		}
	}

	// ---- Reachability ---------------------------------------------------------

	// The branches a conversation can get to, from its openings and from the
	// branches a script opens. Conditions are ignored.
	public static HashSet<string> ReachedBranches(DialogueCharacter character)
	{
		var reached = new HashSet<string>(StringComparer.Ordinal);
		foreach (string start in Starts(character))
		{
			Reach(character, start, reached);
		}
		return reached;
	}

	static IEnumerable<string> Starts(DialogueCharacter character)
	{
		foreach (DialogueEntry entry in character.Entries)
		{
			yield return entry.Branch;
		}
		foreach (DialogueBranch branch in character.Branches)
		{
			if (branch.Scripted)
			{
				yield return branch.Name;
			}
		}
	}

	// Adds `branch` and everything after it.
	static void Reach(DialogueCharacter character, string branch, HashSet<string> reached)
	{
		var pending = new Stack<string>();
		pending.Push(branch);
		while (pending.Count > 0)
		{
			string name = pending.Pop();
			if (!reached.Add(name))
			{
				continue;
			}
			foreach (string next in After(character, character.FindBranch(name)))
			{
				pending.Push(next);
			}
		}
	}

	// The branches the choices after `branch` lead to.
	static IEnumerable<string> After(DialogueCharacter character, DialogueBranch branch)
	{
		return Destinations(branch == null ? null : character.FindGroup(branch.ExitGroup));
	}

	static IEnumerable<string> Destinations(DialogueGroup group)
	{
		if (group == null)
		{
			yield break;
		}
		foreach (DialogueResponse response in group.Responses)
		{
			if (response.Destination.Length > 0)
			{
				yield return response.Destination;
			}
		}
	}

	// Only the first of what nothing reaches is reported, not everything after it.
	static void CheckReached(DialogueCharacter character, DialogueProblemList problems)
	{
		HashSet<string> reached = ReachedBranches(character);
		foreach (DialogueGroup group in character.Groups)
		{
			if (!character.Branches.Exists(b => b.ExitGroup == group.Name))
			{
				problems.Warn(group.Row, $"response group '{group.Name}' is never reached - no branch of {character.Name} goes to it");
				foreach (string branch in Destinations(group))
				{
					Reach(character, branch, reached);
				}
			}
		}
		void Report(DialogueBranch branch)
		{
			problems.Warn(branch.Row, $"branch '{branch.Name}' is never reached - no entry or response leads to it (if a world script raises it, put '{DialogueBuilder.ScriptedOption}' in its options)");
			Reach(character, branch.Name, reached);
		}
		var pointedAt = new HashSet<string>(StringComparer.Ordinal);
		foreach (DialogueGroup group in character.Groups)
		{
			pointedAt.UnionWith(Destinations(group));
		}
		foreach (DialogueBranch branch in character.Branches)
		{
			if (!reached.Contains(branch.Name) && !pointedAt.Contains(branch.Name))
			{
				Report(branch);
			}
		}
		// What is left leads only to itself.
		foreach (DialogueBranch branch in character.Branches)
		{
			if (!reached.Contains(branch.Name))
			{
				Report(branch);
			}
		}
	}

	// ---- Loops ----------------------------------------------------------------

	// Undismissable branches whose every choice leads back among themselves. A way
	// out that only sometimes works counts as one.
	static void CheckLoops(DialogueCharacter character, DialogueProblemList problems)
	{
		var leaves = new HashSet<string>(StringComparer.Ordinal);
		bool changed = true;
		while (changed)
		{
			changed = false;
			foreach (DialogueBranch branch in character.Branches)
			{
				if (!leaves.Contains(branch.Name) && CanLeave(character, branch, leaves))
				{
					leaves.Add(branch.Name);
					changed = true;
				}
			}
		}
		var reported = new HashSet<string>(StringComparer.Ordinal);
		foreach (DialogueBranch branch in character.Branches)
		{
			if (leaves.Contains(branch.Name) || reported.Contains(branch.Name))
			{
				continue;
			}
			var after = new HashSet<string>(StringComparer.Ordinal);
			foreach (string next in After(character, branch))
			{
				Reach(character, next, after);
			}
			// Else it only leads into a loop, which is reported at the loop.
			if (after.Contains(branch.Name))
			{
				problems.Warn(branch.Row, $"the player can never leave: '{branch.Name}' is undismissable and every choice after it leads back to it - let one choice end the conversation, or make a branch of the loop dismissable");
				reported.UnionWith(after);
			}
		}
	}

	static bool CanLeave(DialogueCharacter character, DialogueBranch branch, HashSet<string> leaves)
	{
		DialogueGroup group = character.FindGroup(branch.ExitGroup);
		if (branch.Dismissable || group == null || branch.Lines.Exists(l => MayEnd(l.Actions())))
		{
			return true;
		}
		// With nothing to offer, the conversation closes.
		return group.Responses.TrueForAll(r => r.Condition != null)
			|| group.Responses.Exists(r => r.Destination.Length == 0 || leaves.Contains(r.Destination) || MayEnd(r.Actions()));
	}

	static bool MayEnd(IEnumerable<DialogueCommand> actions)
	{
		foreach (DialogueCommand action in actions)
		{
			if (action.Behavior == null || action.Behavior.Flow == EConversationFlow.Closes || action.Behavior.MayRemoveSpeaker)
			{
				return true;
			}
		}
		return false;
	}

	// ---- Languages ------------------------------------------------------------

	// A choice is hidden from a player who does not understand the language it is
	// in, and one that names no language follows the speaker's until the player has
	// picked one that does. That is right for an answer and wrong for a choice
	// meant for exactly that player.
	static void CheckOpeners(DialogueCharacter character, DialogueNameIndex index, DialogueProblemList problems)
	{
		string common = index.Language(character.World, TextMarkup.CommonId)?.ResPath;
		Dictionary<string, HashSet<string>> followed = null;
		foreach (DialogueGroup group in character.Groups)
		{
			foreach (DialogueResponse response in group.Responses)
			{
				bool asks = AsksForCommon.IsMatch(response.Row.Text);
				bool untilLearned = response.Condition?.Command.Descriptor.Syntax == ECommandSyntax.Understands
					&& response.Condition.Command.Argument("operator").Text == "<";
				if (response.Row.Text.Length == 0 || (!asks && !untilLearned))
				{
					continue;
				}
				string tested = untilLearned ? KeyOf(response.Condition.FileOf("language")) : null;
				bool hidden;
				if (response.LanguageFile != null)
				{
					hidden = untilLearned && KeyOf(response.LanguageFile) == tested;
				}
				else
				{
					followed ??= FollowedLanguages(character);
					hidden = followed.TryGetValue(group.Name, out HashSet<string> languages)
						&& ((asks && languages.Any(l => l != common)) || (untilLearned && languages.Contains(tested)));
				}
				if (hidden)
				{
					problems.Warn(response.Row, "this choice is for a player who does not know the speaker's language, but it is in that language, so they never see it - set its language to common");
				}
			}
		}
	}

	// The speaker's own language, whichever that is.
	const string SpeakersOwn = "";

	static string KeyOf(DialogueResource language)
	{
		return language == null ? SpeakersOwn : language.ResPath;
	}

	// By response group, the languages the speaker may be using while the player
	// has not picked one of their own.
	static Dictionary<string, HashSet<string>> FollowedLanguages(DialogueCharacter character)
	{
		var followed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
		var seen = new HashSet<(string Branch, string Language)>();
		var pending = new Stack<(string Branch, string Language)>();
		foreach (string start in Starts(character))
		{
			pending.Push((start, SpeakersOwn));
		}
		while (pending.Count > 0)
		{
			(string Branch, string Language) at = pending.Pop();
			DialogueBranch branch = character.FindBranch(at.Branch);
			DialogueGroup group = character.FindGroup(branch.ExitGroup);
			if (!seen.Add(at) || group == null)
			{
				continue;
			}
			string language = branch.LanguageFile != null ? KeyOf(branch.LanguageFile) : at.Language;
			if (!followed.TryGetValue(group.Name, out HashSet<string> languages))
			{
				languages = new HashSet<string>(StringComparer.Ordinal);
				followed[group.Name] = languages;
			}
			languages.Add(language);
			foreach (DialogueResponse response in group.Responses)
			{
				if (response.Destination.Length > 0 && response.LanguageFile == null)
				{
					pending.Push((response.Destination, language));
				}
			}
		}
		return followed;
	}
}
