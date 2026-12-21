using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

// Reads the per-world conversation sheets under
// resources/data/worlds/<world>/conversations/*.tsv.
public static class DialogueSheetReader
{
	static readonly string[] RequiredColumns =
	{
		"character", "name", "description", "options", "player", "conversation key", "goto", "language", "condition", "on start", "on complete", "text",
	};

	// Every world that has a sheet, by name. A world's sheets are read as one.
	public static List<DialogueWorld> ReadWorlds(string repoRoot, DialogueProblemList problems)
	{
		var worlds = new List<DialogueWorld>();
		string worldsDir = DialoguePaths.Worlds(repoRoot);
		if (!Directory.Exists(worldsDir))
		{
			problems.Error(worldsDir, 0, $"worlds folder not found: {worldsDir}");
			return worlds;
		}
		var directories = new List<string>(Directory.GetDirectories(worldsDir));
		directories.Sort(StringComparer.Ordinal);
		foreach (string directory in directories)
		{
			string name = Path.GetFileName(directory);
			string conversations = DialoguePaths.Conversations(repoRoot, name);
			if (!Directory.Exists(conversations))
			{
				continue;
			}
			var sheets = new List<string>(Directory.GetFiles(conversations, "*.tsv", SearchOption.TopDirectoryOnly));
			if (sheets.Count == 0)
			{
				continue;
			}
			sheets.Sort(StringComparer.Ordinal);
			var world = new DialogueWorld { Name = name };
			foreach (string sheet in sheets)
			{
				world.Rows.AddRange(ReadRows(sheet, problems));
			}
			worlds.Add(world);
		}
		return worlds;
	}

	// Reads one sheet export into rows, applying the fill-down rule on the
	// character column (a name is typed once, every row under it belongs to that
	// character until the next name).
	public static List<DialogueRow> ReadRows(string path, DialogueProblemList problems)
	{
		var rows = new List<DialogueRow>();
		List<string> lines;
		try
		{
			lines = ReadAllLinesShared(path);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			problems.Error(path, 0, $"cannot read the sheet - {e.Message}");
			return rows;
		}
		if (lines.Count == 0)
		{
			problems.Error(path, 1, "sheet is empty - the first row must be the header");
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
			problems.Error(path, 1, $"the sheet was saved {format} - re-save it tab-separated (LibreOffice: File > Save As > Text CSV, tick 'Edit filter settings', Field delimiter {{Tab}})");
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
				problems.Error(path, 1, $"header is missing the '{required}' column");
				return rows;
			}
		}

		string character = "";
		for (int i = 1; i < lines.Count; i++)
		{
			string[] cells = lines[i].Split('\t');
			var row = new DialogueRow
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
				problems.Error(row, "no character named yet - the first row of a sheet must name one");
				continue;
			}
			rows.Add(row);
		}
		return rows;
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
		using (var reader = new StringReader(text.TrimStart('\uFEFF')))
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
