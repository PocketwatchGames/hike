using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

// Reads the authored dialogue, resources/data/worlds/<world>/conversations/
// <character>.tsv, as saved by the in-game tool, a text editor or a spreadsheet.
public static class DialogueReader
{
	// The file name is the character, and starts the keys of its name, its
	// description and its npcvars.
	static readonly Regex CharacterName = new Regex("^[a-z][a-z0-9]*(_[a-z0-9]+)*$", RegexOptions.CultureInvariant);

	public static bool IsCharacterName(string name)
	{
		return CharacterName.IsMatch(name);
	}

	// Every world folder in name order, shared/ included.
	public static List<string> WorldNames(string repoRoot, DialogueProblemList problems)
	{
		var names = new List<string>();
		string worldsDir = DialoguePaths.Worlds(repoRoot);
		if (!Directory.Exists(worldsDir))
		{
			problems.Error(worldsDir, 0, $"worlds folder not found: {worldsDir}");
			return names;
		}
		foreach (string directory in Directory.GetDirectories(worldsDir))
		{
			names.Add(Path.GetFileName(directory));
		}
		names.Sort(StringComparer.Ordinal);
		return names;
	}

	// The full paths of a world's dialogue files, in the order they are compiled.
	public static List<string> FilesOf(string repoRoot, string world)
	{
		string conversations = DialoguePaths.Conversations(repoRoot, world);
		var files = new List<string>();
		if (Directory.Exists(conversations))
		{
			files.AddRange(Directory.GetFiles(conversations, "*.tsv", SearchOption.TopDirectoryOnly));
			files.Sort(StringComparer.Ordinal);
		}
		return files;
	}

	// Every world that has dialogue, by name, each with its characters by name.
	public static List<DialogueWorld> ReadWorlds(string repoRoot, DialogueProblemList problems)
	{
		var worlds = new List<DialogueWorld>();
		foreach (string name in WorldNames(repoRoot, problems))
		{
			List<string> files = FilesOf(repoRoot, name);
			if (files.Count == 0)
			{
				continue;
			}
			var world = new DialogueWorld { Name = name };
			foreach (string file in files)
			{
				DialogueDocument document = Read(file, name, problems);
				if (document != null)
				{
					world.Documents.Add(document);
				}
			}
			worlds.Add(world);
		}
		return worlds;
	}

	// Null, with an error reported, when the file cannot be used at all.
	public static DialogueDocument Read(string path, string world, DialogueProblemList problems)
	{
		string character = Path.GetFileNameWithoutExtension(path);
		if (!CharacterName.IsMatch(character))
		{
			problems.Error(path, 0, $"'{character}' is not a character name - the file name is the character: lowercase letters, digits and single underscores, starting with a letter");
			return null;
		}
		DialogueTsv source;
		try
		{
			source = new DialogueTsv(DialogueTsv.ReadBytes(path));
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
		{
			problems.Error(path, 0, $"cannot read this file - {e.Message}");
			return null;
		}
		var document = new DialogueDocument(path, world, character) { Source = source };
		int[] targets = ReadHeader(document, problems);
		if (targets == null)
		{
			return null;
		}
		ReadRows(document, targets, problems);
		return document;
	}

	// What each column of the file holds: an EDialogueColumn, or ~index for one of
	// document.ExtraColumns. Null when the header cannot be used.
	static int[] ReadHeader(DialogueDocument document, DialogueProblemList problems)
	{
		List<DialogueTsv.Record> records = document.Source.Records;
		if (records.Count == 0)
		{
			problems.Error(document.File, 1, "file is empty - the first row must be the header");
			return null;
		}
		List<DialogueTsv.Cell> header = records[0].Cells;

		// A spreadsheet's save dialog switches the delimiter with one click, and then
		// every column reads as missing - name the real cause instead.
		if (header.Count == 1)
		{
			string format = header[0].Value.Contains(',') ? "comma-separated"
				: header[0].Value.Contains(';') ? "semicolon-separated"
				: "not tab-separated";
			problems.Error(document.File, 1, $"the file was saved {format} - re-save it tab-separated (LibreOffice: File > Save As > Text CSV, tick 'Edit filter settings', Field delimiter {{Tab}})");
			return null;
		}

		// Spreadsheets pad every row to the widest one they ever held.
		int count = header.Count;
		while (count > 0 && header[count - 1].Value.Trim().Length == 0 && !HasValues(records, count - 1))
		{
			count--;
		}

		var targets = new int[count];
		var found = new HashSet<EDialogueColumn>();
		EDialogueColumn? after = null;
		for (int i = 0; i < count; i++)
		{
			string name = DialogueText.SingleLine(header[i].Value);
			if (!DialogueColumns.TryParse(name, out EDialogueColumn column))
			{
				targets[i] = ~document.ExtraColumns.Count;
				document.ExtraColumns.Add(new DialogueExtraColumn { Name = name, After = after });
				continue;
			}
			if (!found.Add(column))
			{
				problems.Error(document.File, 1, $"header has two '{name}' columns");
				return null;
			}
			targets[i] = (int)column;
			after = column;
		}
		for (int i = 0; i < DialogueColumns.Names.Count; i++)
		{
			if (!found.Contains((EDialogueColumn)i))
			{
				problems.Error(document.File, 1, $"header is missing the '{DialogueColumns.Names[i]}' column");
				return null;
			}
		}
		return targets;
	}

	static bool HasValues(List<DialogueTsv.Record> records, int column)
	{
		for (int i = 1; i < records.Count; i++)
		{
			if (column < records[i].Cells.Count && records[i].Cells[column].Value.Trim().Length > 0)
			{
				return true;
			}
		}
		return false;
	}

	static void ReadRows(DialogueDocument document, int[] targets, DialogueProblemList problems)
	{
		var rows = new List<(DialogueRow Row, int Line)>();
		int end = 0;
		for (int i = 1; i < document.Source.Records.Count; i++)
		{
			DialogueTsv.Record record = document.Source.Records[i];
			var row = new DialogueRow();
			for (int c = 0; c < record.Cells.Count; c++)
			{
				string value = record.Cells[c].Value;
				if (c >= targets.Length)
				{
					if (value.Trim().Length > 0)
					{
						problems.Error(document.File, record.Line, "this row has more cells than the header - a value cannot have a tab in it");
						break;
					}
				}
				else if (targets[c] >= 0)
				{
					row[(EDialogueColumn)targets[c]] = value;
				}
				else
				{
					row.SetExtra(~targets[c], value);
				}
			}
			rows.Add((row, record.Line));
			if (!row.IsBlank)
			{
				end = rows.Count;
			}
		}
		// Blank rows separate things; ones at the end only show how far down a
		// spreadsheet once went.
		for (int i = 0; i < end; i++)
		{
			document.Add(rows[i].Row);
		}
		for (int i = 0; i < end; i++)
		{
			rows[i].Row.Line = rows[i].Line;
		}
	}
}
