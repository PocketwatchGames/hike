using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

// Row ids. An id is permanent and is also the row's localization key, so it is
// unique across every world and every other string the game loads.
public static class DialogueIds
{
	const int RandomLength = 6;
	const string Base32 = "abcdefghijklmnopqrstuvwxyz234567";
	static readonly Regex Shape = new Regex("^[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant);

	// Whether anything is keyed by this row: a line of text, a choice (silent ones
	// too), or a lesson, which is named after its row.
	public static bool IsNeeded(DialogueRow row)
	{
		if (row.IsPlayer)
		{
			return true;
		}
		return row.IsEntry ? Teaches(row.OnStart) : row.Text.Length > 0;
	}

	static bool Teaches(string cell)
	{
		foreach (string token in ActionCommand.SplitCell(cell))
		{
			if (ActionCommand.Parse(token, out _)?.Descriptor.Resource?.HasStableId == true)
			{
				return true;
			}
		}
		return false;
	}

	// Reports ids that are malformed or not unique, and characters whose generated
	// keys would clash. A missing id is not a problem: AssignMissing fills it in.
	public static void Check(IEnumerable<DialogueWorld> worlds, DialogueNameIndex index, DialogueProblemList problems)
	{
		var characters = new Dictionary<string, DialogueDocument>(StringComparer.Ordinal);
		foreach (DialogueWorld world in worlds)
		{
			foreach (DialogueDocument document in world.Documents)
			{
				if (!characters.TryAdd(document.Character, document))
				{
					problems.Error(document.File, 0, $"{characters[document.Character].World} already has a character called '{document.Character}' - names are shared by every world, because a character's npcvars and name are keyed by them");
				}
			}
		}
		var owners = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (string character in characters.Keys)
		{
			owners[DialogueCharacter.NameKeyOf(character)] = character;
			owners[DialogueCharacter.DescriptionKeyOf(character)] = character;
		}
		var rows = new Dictionary<string, DialogueRow>(StringComparer.Ordinal);
		foreach (DialogueWorld world in worlds)
		{
			foreach (DialogueDocument document in world.Documents)
			{
				foreach (DialogueRow row in document.Rows)
				{
					if (row.Name.Length > 0)
					{
						CheckOwnKey(row, DialogueCharacter.NameKeyOf(document.Character), index, problems);
					}
					if (row.Description.Length > 0)
					{
						CheckOwnKey(row, DialogueCharacter.DescriptionKeyOf(document.Character), index, problems);
					}
					if (row.Id.Length == 0)
					{
						continue;
					}
					if (!Shape.IsMatch(row.Id))
					{
						problems.Error(row, $"'{row.Id}' is not an id - lowercase letters, digits and underscores, starting with a letter. Clear the cell and the build gives the row a new one");
					}
					else if (!rows.TryAdd(row.Id, row))
					{
						problems.Error(row, $"id '{row.Id}' is already used at {rows[row.Id].Where} - clear the cell on whichever row is the copy and the build gives it a new one");
					}
					else if (owners.TryGetValue(row.Id, out string owner))
					{
						problems.Error(row, $"id '{row.Id}' is the key of {owner}'s own name or description");
					}
					else if (index.LocKeys.TryGetValue(row.Id, out string file))
					{
						problems.Error(row, $"id '{row.Id}' is already a text key in {file}");
					}
				}
			}
		}
	}

	static void CheckOwnKey(DialogueRow row, string key, DialogueNameIndex index, DialogueProblemList problems)
	{
		if (index.LocKeys.TryGetValue(key, out string file))
		{
			problems.Error(row, $"this character's text key '{key}' is already a text key in {file} - rename one of them");
		}
	}

	// Every key a new id must avoid.
	public static HashSet<string> Taken(IEnumerable<DialogueWorld> worlds, DialogueNameIndex index)
	{
		var taken = new HashSet<string>(index.LocKeys.Keys, StringComparer.Ordinal);
		foreach (DialogueWorld world in worlds)
		{
			foreach (DialogueDocument document in world.Documents)
			{
				taken.Add(DialogueCharacter.NameKeyOf(document.Character));
				taken.Add(DialogueCharacter.DescriptionKeyOf(document.Character));
				foreach (DialogueRow row in document.Rows)
				{
					taken.Add(row.Id);
				}
			}
		}
		return taken;
	}

	// <character>_<6 random characters>, added to `taken`.
	public static string New(string character, HashSet<string> taken)
	{
		var random = new char[RandomLength];
		while (true)
		{
			for (int i = 0; i < random.Length; i++)
			{
				random[i] = Base32[Random.Shared.Next(Base32.Length)];
			}
			string id = $"{character}_{new string(random)}";
			if (taken.Add(id))
			{
				return id;
			}
		}
	}

	// Gives every row that needs an id and has none a new one, in memory. Returns
	// those rows.
	public static List<DialogueRow> AssignMissing(DialogueDocument document, HashSet<string> taken)
	{
		var assigned = new List<DialogueRow>();
		foreach (DialogueRow row in document.Rows)
		{
			if (row.Id.Length == 0 && IsNeeded(row))
			{
				row.Id = New(document.Character, taken);
				assigned.Add(row);
			}
		}
		return assigned;
	}

	// Writes the ids of `rows` into the document's file and touches nothing else in
	// it, so a hand edit keeps its own layout and encoding. The document must be
	// otherwise unchanged since it was read. False, with an error reported, when
	// the file cannot be written.
	public static bool WriteAssigned(DialogueDocument document, IReadOnlyCollection<DialogueRow> rows, DialogueProblemList problems)
	{
		List<DialogueTsv.Record> records = document.Source.Records;
		int column = records[0].Cells.FindIndex(c => DialogueColumns.TryParse(c.Value.Trim(), out EDialogueColumn known) && known == EDialogueColumn.Id);
		var edits = new List<DialogueTsv.Edit>();
		foreach (DialogueRow row in rows)
		{
			edits.Add(new DialogueTsv.Edit { Record = records.Find(r => r.Line == row.Line), Column = column, Value = row.Id });
		}
		byte[] bytes = document.Source.With(edits);
		try
		{
			if (!document.Source.Bytes.AsSpan().SequenceEqual(DialogueTsv.ReadBytes(document.File)))
			{
				problems.Error(document.File, 0, "this file changed while it was being read - build again");
				return false;
			}
			File.WriteAllBytes(document.File, bytes);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			problems.Error(document.File, 0, $"{rows.Count} row(s) need an id and this file cannot be written - close whatever has it open and build again ({e.Message})");
			return false;
		}
		document.Source = new DialogueTsv(bytes);
		return true;
	}
}
