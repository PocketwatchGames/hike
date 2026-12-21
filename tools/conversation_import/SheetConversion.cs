using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

// `--convert`: splits each world's retired conversations.tsv into one file per
// character, then deletes the sheet. Every row that had a localization key keeps
// it as its id.
//
// Run once, on 2026-12-21. Nothing else uses this, so it can be deleted along
// with its test (ConversionTests) and that test's old_sheets/.
public static class SheetConversion
{
	// The old sheet had these columns, `character` first and no `id` or `notes`.
	const string CharacterColumn = "character";
	const string SheetName = "conversations.tsv";

	// Returns how many characters were converted. With any error nothing is
	// changed on disk, short of a file that could not be written.
	public static int Run(string repoRoot, DialogueProblemList problems)
	{
		var sheets = new List<string>();
		var documents = new List<DialogueDocument>();
		foreach (string worldFolder in Directory.GetDirectories(DialoguePaths.Worlds(repoRoot)))
		{
			string world = Path.GetFileName(worldFolder);
			string sheet = Path.Combine(DialoguePaths.Conversations(repoRoot, world), SheetName);
			if (File.Exists(sheet))
			{
				sheets.Add(sheet);
				documents.AddRange(Split(repoRoot, world, sheet, problems));
			}
		}
		MarkScripted(repoRoot, documents, problems);
		foreach (DialogueDocument document in documents)
		{
			if (File.Exists(document.File))
			{
				problems.Error(document.File, 0, "this file already exists");
			}
		}
		if (problems.Errors > 0)
		{
			return 0;
		}
		foreach (DialogueDocument document in documents)
		{
			DialogueWriter.Save(document, problems);
		}
		if (problems.Errors == 0)
		{
			sheets.ForEach(File.Delete);
		}
		return documents.Count;
	}

	static List<DialogueDocument> Split(string repoRoot, string world, string sheetPath, DialogueProblemList problems)
	{
		var documents = new List<DialogueDocument>();
		var byCharacter = new Dictionary<string, DialogueDocument>(StringComparer.Ordinal);
		var sheet = new DialogueTsv(DialogueTsv.ReadBytes(sheetPath));
		List<string> header = sheet.Records[0].Cells.ConvertAll(c => c.Value.Trim());
		DialogueDocument document = null;
		for (int i = 1; i < sheet.Records.Count; i++)
		{
			List<DialogueTsv.Cell> cells = sheet.Records[i].Cells;
			var row = new DialogueRow();
			string character = "";
			for (int c = 0; c < cells.Count && c < header.Count; c++)
			{
				if (header[c].Equals(CharacterColumn, StringComparison.OrdinalIgnoreCase))
				{
					character = cells[c].Value.Trim();
				}
				else if (DialogueColumns.TryParse(header[c], out EDialogueColumn column))
				{
					row[column] = cells[c].Value;
				}
			}
			if (character.Length > 0)
			{
				// A name is typed once and fills down. The sheets wrote it as a key
				// prefix, "intro_mayor_".
				character = character.TrimEnd('_');
				if (!byCharacter.TryGetValue(character, out document))
				{
					document = new DialogueDocument(DialoguePaths.Dialogue(repoRoot, world, character), world, character);
					byCharacter[character] = document;
					documents.Add(document);
				}
			}
			if (row.IsBlank)
			{
				continue;
			}
			if (document == null)
			{
				problems.Error(sheetPath, sheet.Records[i].Line, "no character named yet");
				continue;
			}
			document.Add(row);
		}
		documents.ForEach(KeepKeys);
		return documents;
	}

	// The keys the importer used to derive from names and positions.
	static void KeepKeys(DialogueDocument document)
	{
		var taken = new HashSet<string>(StringComparer.Ordinal);
		var paragraphs = new Dictionary<string, int>(StringComparer.Ordinal);
		string branch = "";
		foreach (DialogueRow row in document.Rows)
		{
			if (row.Name.Length > 0)
			{
				taken.Add(DialogueCharacter.NameKeyOf(document.Character));
			}
			if (row.Description.Length > 0)
			{
				taken.Add(DialogueCharacter.DescriptionKeyOf(document.Character));
			}
			if (row.IsPlayer)
			{
				if (row.Text.Length > 0)
				{
					string stem = $"{document.Character}_{row.Key}_{(row.Goto.Length > 0 ? row.Goto : "end")}";
					row.Id = stem;
					for (int suffix = 2; !taken.Add(row.Id); suffix++)
					{
						row.Id = $"{stem}_{suffix}";
					}
				}
				continue;
			}
			if (row.IsShopLine)
			{
				row.Id = $"{document.Character}_shop_{row.Key.Substring(ShopMoment.KeyPrefix.Length).Trim()}";
			}
			else if (!row.IsEntry)
			{
				branch = row.Key.Length > 0 ? row.Key : branch;
				if (row.Text.Length > 0)
				{
					paragraphs[branch] = paragraphs.GetValueOrDefault(branch) + 1;
					row.Id = $"{document.Character}_{branch}_{paragraphs[branch]:00}";
				}
			}
			if (row.Id.Length > 0)
			{
				taken.Add(row.Id);
			}
		}
		// A silent choice never had a key; it gets a new id. DialogueBuild checks
		// that it is unique everywhere.
		DialogueIds.AssignMissing(document, taken);
	}

	// Puts `scripted` on every branch a [ConversationKey] constant names. Read off
	// the source, because this program cannot load the game's classes. The
	// attribute names a placement, which in every case so far is also the name of
	// the character placed there.
	static void MarkScripted(string repoRoot, List<DialogueDocument> documents, DialogueProblemList problems)
	{
		foreach (string path in Directory.EnumerateFiles(Path.Combine(repoRoot, "scripts"), "*.cs", SearchOption.AllDirectories))
		{
			string source = File.ReadAllText(path);
			var constants = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (Match constant in Regex.Matches(source, @"\bconst string (\w+) = ""([^""]*)"""))
			{
				constants[constant.Groups[1].Value] = constant.Groups[2].Value;
			}
			foreach (Match key in Regex.Matches(source, @"\[ConversationKey\((\w+)\)\][\w\s]* = ""([^""]*)"""))
			{
				string character = constants.GetValueOrDefault(key.Groups[1].Value);
				string branch = key.Groups[2].Value;
				List<DialogueRow> rows = documents.Find(d => d.Character == character)?.Rows is IReadOnlyList<DialogueRow> all
					? new List<DialogueRow>(all)
					: new List<DialogueRow>();
				int first = rows.FindIndex(r => !r.IsPlayer && r.Key == branch);
				if (first < 0)
				{
					problems.Error(path, 0, $"no character '{character}' with a branch '{branch}'");
					continue;
				}
				int end = rows.FindIndex(first + 1, r => r.IsPlayer || r.Key.Length > 0);
				DialogueRow row = rows.GetRange(first, (end < 0 ? rows.Count : end) - first).Find(r => r.Options.Length > 0) ?? rows[first];
				row.Options = row.Options.Length > 0 ? row.Options + ";scripted" : "scripted";
			}
		}
	}
}
