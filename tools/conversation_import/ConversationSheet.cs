using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

// One row of an authored conversation sheet, columns resolved by header name.
class SheetRow
{
	public string File;
	public int Line;
	public string Character = "";
	public string Name = "";
	public string Description = "";
	public string Options = "";
	public string Player = "";
	public string Key = "";
	public string Goto = "";
	public string Language = "";
	public string Condition = "";
	public string OnStart = "";
	public string OnComplete = "";
	public string Text = "";

	public bool IsPlayer => Player.Trim().Length > 0;
	public string Where => $"{Path.GetFileName(File)}:{Line}";
}

// One paragraph of an NPC turn: its generated loc key and the actions that
// bracket it.
class SheetLine
{
	public string Key;
	public List<string> StartActions;
	public List<string> CompleteActions;
	public SheetRow Row;
}

// One NPC turn: its paragraphs, in order.
class SheetBranch
{
	public string Name;
	public string Language;
	public List<SheetLine> Lines = new List<SheetLine>();
	public string ExitGroup = "";
	// Gates opening the conversation on this branch; null when unconditional.
	public string Condition;
	public bool IsPrimaryGroupEntry;
	// From the `options` cell: false when it says `undismissable`.
	public bool Dismissable = true;
	// First row of the branch, and the rows that claimed its one-per-branch
	// fields - kept so a second claim can name where the first one was.
	public SheetRow Row;
	public SheetRow GotoRow;
	public SheetRow LanguageRow;
	public SheetRow ConditionRow;
	public SheetRow OptionsRow;
}

class SheetResponse
{
	public string LocKey = "";
	public string Language;
	public string Condition;
	public string Destination = "";
	public List<string> StartActions = new List<string>();
	public List<string> CompleteActions = new List<string>();
	public SheetRow Row;
}

class SheetGroup
{
	public string Name;
	public List<SheetResponse> Responses = new List<SheetResponse>();
	public SheetRow Row;
}

class SheetEntry
{
	public string Condition;
	public string Branch;
	public List<string> Actions = new List<string>();
	public SheetRow Row;
}

// One `shop:<moment>` row: what this character says at that moment of the
// trade screen.
class SheetShopLine
{
	public string Moment;
	public string Key;
	public SheetRow Row;
}

// Everything one character's rows add up to: the ConversationData to write and
// the loc rows its text becomes.
class SheetCharacter
{
	public string Name;
	public string World;
	public List<SheetBranch> Branches = new List<SheetBranch>();
	public List<SheetGroup> Groups = new List<SheetGroup>();
	public List<SheetEntry> Entries = new List<SheetEntry>();
	public List<SheetShopLine> ShopLines = new List<SheetShopLine>();
	public List<KeyValuePair<string, string>> Strings = new List<KeyValuePair<string, string>>();
	public SheetRow FirstRow;
	// Loc keys of the speaker's name and description, empty when unset; the
	// rows that claimed them, so a second claim can name the first.
	public string NameKey = "";
	public string DescriptionKey = "";
	public SheetRow NameRow;
	public SheetRow DescriptionRow;
}

static class ConversationSheet
{
	// Reserved value in the `conversation key` column: the row declares a
	// ConversationEntry (a conditional way into the conversation) rather than a
	// branch of its own.
	public const string EntryKey = "entry";

	// `options` keyword: the player cannot close the conversation while this
	// branch is showing (its lines, then its chooser).
	const string UndismissableOption = "undismissable";

	static readonly string[] RequiredColumns =
	{
		"character", "name", "description", "options", "player", "conversation key", "goto", "language", "condition", "on start", "on complete", "text",
	};

	// Reads one sheet export into rows, applying the fill-down rule on the
	// character column (a name is typed once, every row under it belongs to that
	// character until the next name).
	public static List<SheetRow> ReadRows(string path, Report report)
	{
		var rows = new List<SheetRow>();
		List<string> lines = ReadAllLinesShared(path);
		if (lines.Count == 0)
		{
			report.Error(path, 1, "sheet is empty - the first row must be the header");
			return rows;
		}

		// A spreadsheet's save dialog switches the delimiter with one click, and then
		// every column reads as missing - name the real cause instead.
		if (lines[0].IndexOf('\t') < 0)
		{
			string format = "not tab-separated";
			if (lines[0].IndexOf(',') >= 0)
			{
				format = "comma-separated";
			}
			else if (lines[0].IndexOf(';') >= 0)
			{
				format = "semicolon-separated";
			}
			report.Error(path, 1, $"the sheet was saved {format} - re-save it tab-separated (LibreOffice: File > Save As > Text CSV, tick 'Edit filter settings', Field delimiter {{Tab}})");
			return rows;
		}

		var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		string[] header = lines[0].Split('\t');
		for (int i = 0; i < header.Length; i++)
		{
			string name = header[i].Trim();
			if (name.Length > 0 && !columns.ContainsKey(name))
			{
				columns[name] = i;
			}
		}
		foreach (string required in RequiredColumns)
		{
			if (!columns.ContainsKey(required))
			{
				report.Error(path, 1, $"header is missing the '{required}' column");
				return rows;
			}
		}

		string character = "";
		for (int i = 1; i < lines.Count; i++)
		{
			string[] cells = lines[i].Split('\t');
			var row = new SheetRow
			{
				File = path,
				Line = i + 1,
				Character = Cell(cells, columns, "character"),
				Name = Cell(cells, columns, "name"),
				Description = Cell(cells, columns, "description"),
				Options = Cell(cells, columns, "options"),
				Player = Cell(cells, columns, "player"),
				Key = Cell(cells, columns, "conversation key"),
				Goto = Cell(cells, columns, "goto"),
				Language = Cell(cells, columns, "language"),
				Condition = Cell(cells, columns, "condition"),
				OnStart = Cell(cells, columns, "on start"),
				OnComplete = Cell(cells, columns, "on complete"),
				Text = Cell(cells, columns, "text"),
			};
			if (row.Character.Length == 0 && row.Name.Length == 0 && row.Description.Length == 0 && row.Options.Length == 0 && row.Player.Length == 0 && row.Key.Length == 0
				&& row.Goto.Length == 0 && row.Language.Length == 0 && row.Condition.Length == 0
				&& row.OnStart.Length == 0 && row.OnComplete.Length == 0 && row.Text.Length == 0)
			{
				continue;
			}
			if (row.Character.Length > 0)
			{
				// The sheet writes the prefix ("intro_mayor_"); the trailing
				// separator is the author's punctuation, not part of the name.
				character = row.Character.TrimEnd('_');
			}
			row.Character = character;
			if (character.Length == 0)
			{
				report.Error(row, "no character named yet - the first row of a sheet must name one");
				continue;
			}
			rows.Add(row);
		}
		return rows;
	}

	// Groups rows into characters and resolves the graph: branches, response
	// groups, entries, and the loc keys the text lands under.
	public static List<SheetCharacter> Build(List<SheetRow> rows, string world, Report report)
	{
		var characters = new List<SheetCharacter>();
		var byName = new Dictionary<string, SheetCharacter>(StringComparer.Ordinal);
		SheetBranch openBranch = null;
		string openCharacter = null;

		foreach (SheetRow row in rows)
		{
			if (!byName.TryGetValue(row.Character, out SheetCharacter character))
			{
				character = new SheetCharacter { Name = row.Character, World = world, FirstRow = row };
				byName[row.Character] = character;
				characters.Add(character);
			}
			if (openCharacter != row.Character)
			{
				openBranch = null;
				openCharacter = row.Character;
			}

			ApplyCharacterFields(character, row, report);
			if (row.Player.Length == 0 && row.Key.Length == 0 && row.Goto.Length == 0 && row.Language.Length == 0
				&& row.Condition.Length == 0 && row.Options.Length == 0 && row.OnStart.Length == 0 && row.OnComplete.Length == 0 && row.Text.Length == 0)
			{
				// Nothing but the character's own name / description.
				continue;
			}

			if (row.Options.Length > 0 && (row.IsPlayer || row.Key.Equals(EntryKey, StringComparison.OrdinalIgnoreCase)
				|| row.Key.StartsWith(ShopMoment.SheetPrefix, StringComparison.OrdinalIgnoreCase)))
			{
				report.Error(row, "options describe an NPC branch - put them on one of the branch's own rows");
			}

			if (row.IsPlayer)
			{
				openBranch = null;
				AddResponse(character, row, report);
				continue;
			}
			if (row.Key.Equals(EntryKey, StringComparison.OrdinalIgnoreCase))
			{
				openBranch = null;
				AddEntry(character, row, report);
				continue;
			}
			if (row.Key.StartsWith(ShopMoment.SheetPrefix, StringComparison.OrdinalIgnoreCase))
			{
				openBranch = null;
				AddShopLine(character, row, report);
				continue;
			}
			if (row.Key.Length == 0)
			{
				// Continuation: another paragraph of the branch above.
				if (openBranch == null)
				{
					report.Error(row, "blank conversation key with no branch above it to continue");
					continue;
				}
				ApplyBranchFields(openBranch, row, report);
				AddLine(character, openBranch, row, report);
				continue;
			}
			openBranch = AddBranch(character, row, report);
		}

		foreach (SheetCharacter character in characters)
		{
			Resolve(character, report);
		}
		return characters;
	}

	// name and description describe the CHARACTER, not the row, and may be
	// written on any of its rows - one each per character.
	static void ApplyCharacterFields(SheetCharacter character, SheetRow row, Report report)
	{
		if (row.Name.Length > 0)
		{
			if (character.NameRow != null)
			{
				report.Error(row, $"{character.Name} is already named at {character.NameRow.Where} - a character has one name");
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
				report.Error(row, $"{character.Name} is already described at {character.DescriptionRow.Where} - a character has one description");
			}
			else
			{
				character.DescriptionKey = character.Name + "_description";
				character.DescriptionRow = row;
				character.Strings.Add(new KeyValuePair<string, string>(character.DescriptionKey, row.Description));
			}
		}
	}

	static SheetBranch AddBranch(SheetCharacter character, SheetRow row, Report report)
	{
		foreach (SheetBranch existing in character.Branches)
		{
			if (existing.Name == row.Key)
			{
				report.Error(row, $"duplicate branch '{row.Key}' - it is already declared at {existing.Row.Where}");
				return existing;
			}
		}
		var branch = new SheetBranch { Name = row.Key, Row = row };
		character.Branches.Add(branch);
		ApplyBranchFields(branch, row, report);
		AddLine(character, branch, row, report);
		return branch;
	}

	// goto, language, condition and options describe the whole branch, not the paragraph
	// they sit beside, and may be written on ANY of its rows - one each per
	// branch, and a second claim is an error rather than a silent overwrite.
	// `on start` / `on complete` are the exception: they belong to the paragraph
	// on their own row (AddLine).
	static void ApplyBranchFields(SheetBranch branch, SheetRow row, Report report)
	{
		if (row.Goto.Length > 0)
		{
			if (branch.GotoRow != null)
			{
				report.Error(row, $"branch '{branch.Name}' already goes to '{branch.ExitGroup}' at {branch.GotoRow.Where} - a branch has one exit");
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
				report.Error(row, $"branch '{branch.Name}' already speaks '{branch.Language}' at {branch.LanguageRow.Where} - a branch has one default language (switch tongue mid-line with a [lang:...] span instead)");
			}
			else
			{
				branch.Language = row.Language;
				branch.LanguageRow = row;
			}
		}
		if (row.Condition.Length > 0)
		{
			List<string> conditions = SplitNames(row.Condition);
			if (branch.ConditionRow != null)
			{
				report.Error(row, $"branch '{branch.Name}' already has the condition '{branch.Condition}' at {branch.ConditionRow.Where} - a branch has one condition");
			}
			else if (conditions.Count > 1)
			{
				report.Error(row, "a branch has one condition slot - there is no way to and two together yet");
			}
			else
			{
				branch.Condition = conditions[0];
				branch.ConditionRow = row;
			}
		}
		if (row.Options.Length > 0)
		{
			if (branch.OptionsRow != null)
			{
				report.Error(row, $"branch '{branch.Name}' already has its options at {branch.OptionsRow.Where} - put them all in one cell, ';'-separated");
				return;
			}
			branch.OptionsRow = row;
			foreach (string option in SplitNames(row.Options))
			{
				if (option.Equals(UndismissableOption, StringComparison.OrdinalIgnoreCase))
				{
					branch.Dismissable = false;
				}
				else
				{
					report.Error(row, $"unknown option '{option}' - the options are: {UndismissableOption}");
				}
			}
		}
	}

	static void AddLine(SheetCharacter character, SheetBranch branch, SheetRow row, Report report)
	{
		if (row.Text.Length == 0)
		{
			if (row.OnStart.Length > 0 || row.OnComplete.Length > 0)
			{
				report.Error(row, "'on start' / 'on complete' belong to the paragraph on their row, and this row has no text - put them beside a line");
			}
			return;
		}
		string key = $"{character.Name}_{branch.Name}_{(branch.Lines.Count + 1):00}";
		branch.Lines.Add(new SheetLine
		{
			Key = key,
			StartActions = SplitNames(row.OnStart),
			CompleteActions = SplitNames(row.OnComplete),
			Row = row,
		});
		character.Strings.Add(new KeyValuePair<string, string>(key, row.Text));
	}

	static void AddResponse(SheetCharacter character, SheetRow row, Report report)
	{
		if (row.Key.Length == 0)
		{
			report.Error(row, "a player row needs a conversation key - it names the response group this choice belongs to");
			return;
		}
		SheetGroup group = null;
		foreach (SheetGroup existing in character.Groups)
		{
			if (existing.Name == row.Key)
			{
				group = existing;
				break;
			}
		}
		if (group == null)
		{
			group = new SheetGroup { Name = row.Key, Row = row };
			character.Groups.Add(group);
		}

		var response = new SheetResponse
		{
			Language = NullIfEmpty(row.Language),
			Destination = row.Goto,
			StartActions = SplitNames(row.OnStart),
			CompleteActions = SplitNames(row.OnComplete),
			Row = row,
		};
		List<string> conditions = SplitNames(row.Condition);
		if (conditions.Count > 1)
		{
			report.Error(row, "a response has one condition slot - there is no way to and two together yet");
		}
		if (conditions.Count > 0)
		{
			response.Condition = conditions[0];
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

	static void AddEntry(SheetCharacter character, SheetRow row, Report report)
	{
		if (row.Text.Length > 0)
		{
			report.Error(row, "an 'entry' row has no text of its own - it points at the branch that speaks");
		}
		if (row.Goto.Length == 0)
		{
			report.Error(row, "an 'entry' row needs a goto naming the branch it opens on");
			return;
		}
		var entry = new SheetEntry
		{
			Branch = row.Goto,
			Actions = SplitNames(row.OnStart),
			Row = row,
		};
		if (row.OnComplete.Length > 0)
		{
			report.Error(row, "an 'entry' row fires as the conversation opens - its actions go in 'on start'");
		}
		List<string> conditions = SplitNames(row.Condition);
		if (conditions.Count > 1)
		{
			report.Error(row, "an entry has one condition slot - there is no way to and two together yet");
		}
		if (conditions.Count > 0)
		{
			entry.Condition = conditions[0];
		}
		character.Entries.Add(entry);
	}

	// A shop line is one paragraph spoken in the merchant's own tongue at a fixed
	// moment of the trade screen, so everything a branch could add is refused
	// rather than silently dropped.
	static void AddShopLine(SheetCharacter character, SheetRow row, Report report)
	{
		string moment = row.Key.Substring(ShopMoment.SheetPrefix.Length).Trim();
		if (!ShopMoment.IsKnown(moment))
		{
			report.Error(row, $"unknown shop moment '{moment}' - the moments are: {string.Join(", ", ShopMoment.All)}");
			return;
		}
		if (row.Text.Length == 0)
		{
			report.Error(row, $"'{row.Key}' has no text - a shop row is the line the merchant says");
		}
		if (row.Goto.Length > 0 || row.Language.Length > 0 || row.Condition.Length > 0 || row.OnStart.Length > 0 || row.OnComplete.Length > 0)
		{
			report.Error(row, "a shop row is only its text - it has no goto, language, condition or actions");
		}
		foreach (SheetShopLine existing in character.ShopLines)
		{
			if (existing.Moment == moment)
			{
				report.Error(row, $"{character.Name} already says '{moment}' at {existing.Row.Where} - a moment has one line");
				return;
			}
		}
		string key = $"{character.Name}_shop_{moment}";
		character.ShopLines.Add(new SheetShopLine { Moment = moment, Key = key, Row = row });
		character.Strings.Add(new KeyValuePair<string, string>(key, row.Text));
	}

	// Cross-checks the graph and fills in what the sheet leaves implicit: the
	// fallback entry and which branch is a group's canonical introduction.
	static void Resolve(SheetCharacter character, Report report)
	{
		var branchNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (SheetBranch branch in character.Branches)
		{
			branchNames.Add(branch.Name);
		}
		var groupNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (SheetGroup group in character.Groups)
		{
			groupNames.Add(group.Name);
		}

		foreach (SheetBranch branch in character.Branches)
		{
			if (branch.ExitGroup.Length > 0 && !groupNames.Contains(branch.ExitGroup))
			{
				report.Error(branch.Row, $"branch '{branch.Name}' goes to '{branch.ExitGroup}', which no player row declares as a response group");
			}
		}
		foreach (SheetGroup group in character.Groups)
		{
			foreach (SheetResponse response in group.Responses)
			{
				if (response.Destination.Length == 0)
				{
					continue;
				}
				SheetBranch destination = FindBranch(character, response.Destination);
				if (destination == null)
				{
					report.Error(response.Row, $"response goes to '{response.Destination}', which is not a branch of {character.Name}");
				}
				else if (destination.ConditionRow != null)
				{
					// The runtime has no branch condition - it gates only the opening,
					// so a goto would walk straight past it.
					report.Error(response.Row, $"response goes to '{response.Destination}', which has a condition at {destination.ConditionRow.Where} - a branch's condition gates only opening the conversation on it, and a goto would ignore it; put the condition on this response instead, or goto an unconditioned branch");
				}
			}
		}
		foreach (SheetEntry entry in character.Entries)
		{
			if (!branchNames.Contains(entry.Branch))
			{
				report.Error(entry.Row, $"entry goes to '{entry.Branch}', which is not a branch of {character.Name}");
			}
		}

		if (character.Entries.Count > 0)
		{
			// Two ways of writing the openings would leave the reader to work out
			// how they interleave.
			foreach (SheetBranch branch in character.Branches)
			{
				if (branch.ConditionRow != null)
				{
					report.Error(branch.ConditionRow, $"{character.Name} declares 'entry' rows, so its openings are written there - move this condition onto an 'entry' row, or replace the 'entry' rows with conditions on the branches");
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
					report.Error(character.FirstRow, $"{character.Name} has no branches");
				}
				return;
			}
			SheetBranch fallback = null;
			foreach (SheetBranch branch in character.Branches)
			{
				if (fallback != null)
				{
					if (branch.ConditionRow != null)
					{
						report.Error(branch.ConditionRow, $"branch '{branch.Name}' can never open the conversation - '{fallback.Name}' above it has no condition and always opens first; move this branch above it");
					}
					continue;
				}
				character.Entries.Add(new SheetEntry { Branch = branch.Name, Condition = branch.Condition, Row = branch.ConditionRow ?? branch.Row });
				if (branch.ConditionRow == null)
				{
					fallback = branch;
				}
			}
		}

		// The runtime scores a group's response visibility against ONE canonical
		// branch; the first branch that reaches a group is that branch.
		var claimed = new HashSet<string>(StringComparer.Ordinal);
		foreach (SheetBranch branch in character.Branches)
		{
			if (branch.ExitGroup.Length > 0 && claimed.Add(branch.ExitGroup))
			{
				branch.IsPrimaryGroupEntry = true;
			}
		}

		// Reachability, as warnings: a typo'd goto is an error above, but an
		// orphan is usually a half-finished edit rather than a mistake.
		var reachedGroups = new HashSet<string>(StringComparer.Ordinal);
		foreach (SheetBranch branch in character.Branches)
		{
			if (branch.ExitGroup.Length > 0)
			{
				reachedGroups.Add(branch.ExitGroup);
			}
		}
		foreach (SheetGroup group in character.Groups)
		{
			if (!reachedGroups.Contains(group.Name))
			{
				report.Warn(group.Row, $"response group '{group.Name}' is never reached - no branch of {character.Name} goes to it");
			}
		}
		var reachedBranches = new HashSet<string>(StringComparer.Ordinal);
		foreach (SheetEntry entry in character.Entries)
		{
			reachedBranches.Add(entry.Branch);
		}
		foreach (SheetGroup group in character.Groups)
		{
			foreach (SheetResponse response in group.Responses)
			{
				if (response.Destination.Length > 0)
				{
					reachedBranches.Add(response.Destination);
				}
			}
		}
		foreach (SheetBranch branch in character.Branches)
		{
			if (!reachedBranches.Contains(branch.Name))
			{
				report.Warn(branch.Row, $"branch '{branch.Name}' is never reached - no entry or response goes to it (fine if a world script says it: WorldScriptApi.Say)");
			}
		}
	}

	static SheetBranch FindBranch(SheetCharacter character, string name)
	{
		foreach (SheetBranch branch in character.Branches)
		{
			if (branch.Name == name)
			{
				return branch;
			}
		}
		return null;
	}

	static bool HasKey(SheetCharacter character, string key)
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

	// Condition / action cells name authored .tres files; several are separated
	// by ';'.
	static List<string> SplitNames(string cell)
	{
		var names = new List<string>();
		if (cell.Length == 0)
		{
			return names;
		}
		foreach (string part in cell.Split(';'))
		{
			string name = part.Trim();
			if (name.Length > 0)
			{
				names.Add(name);
			}
		}
		return names;
	}

	static string NullIfEmpty(string value)
	{
		return value.Length > 0 ? value : null;
	}

	static string Cell(string[] cells, Dictionary<string, int> columns, string name)
	{
		int index = columns[name];
		return index < cells.Length ? PlainPunctuation(cells[index]).Trim() : "";
	}

	// Spreadsheets autocorrect to typographic punctuation the pixel UI font has no
	// glyphs for; the OS font substituted for one is taller and pushes its whole
	// row of text down. Runs per cell, after splitting, so a converted quote is
	// never read as a cell delimiter.
	static string PlainPunctuation(string text)
	{
		// An em dash set tight between words would read as a hyphen.
		text = Regex.Replace(text, " *\u2014 *", " - ");
		return text
			.Replace('\u2018', '\'')
			.Replace('\u2019', '\'')
			.Replace('\u201C', '"')
			.Replace('\u201D', '"')
			.Replace('\u2013', '-')
			.Replace("\u2026", "...");
	}

	const int WINDOWS_1252 = 1252;

	// FileShare.ReadWrite: a sheet export is routinely still open in the
	// spreadsheet, and that holder's write handle fails the default request.
	// Excel's plain "Text (Tab delimited)" export is Windows-1252, not UTF-8, and
	// read as UTF-8 its curly quotes and ellipses become U+FFFD in game. Bytes that
	// fail strict UTF-8 are therefore decoded as 1252 - 1252 text containing any of
	// that punctuation is never valid UTF-8, so the fallback cannot misfire.
	static List<string> ReadAllLinesShared(string path)
	{
		byte[] bytes;
		using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
		using (var buffer = new MemoryStream())
		{
			stream.CopyTo(buffer);
			bytes = buffer.ToArray();
		}

		string text;
		try
		{
			text = new UTF8Encoding(false, true).GetString(bytes);
		}
		catch (DecoderFallbackException)
		{
			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
			text = Encoding.GetEncoding(WINDOWS_1252).GetString(bytes);
		}

		var lines = new List<string>();
		using (var reader = new StringReader(text.TrimStart('﻿')))
		{
			string line;
			while ((line = reader.ReadLine()) != null)
			{
				lines.Add(line);
			}
		}
		return lines;
	}
}
