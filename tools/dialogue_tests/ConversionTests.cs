using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// SheetConversion against old_sheets/: the four sheets as they were, the string
// tables the last sheet build compiled from them, and the script constants of
// the time. Delete all three together.
static class ConversionTests
{
	static readonly string[] Worlds = { "antica", "default_world", "swamp_world", "test_world" };

	static string OldFile(string name)
	{
		return Path.Combine(Check.RepoRoot, "tools", "dialogue_tests", "old_sheets", name);
	}

	static TestTree OldTree()
	{
		var tree = new TestTree();
		foreach (string world in Worlds)
		{
			string sheet = Path.Combine(DialoguePaths.Conversations(tree.Root, world), "conversations.tsv");
			Directory.CreateDirectory(Path.GetDirectoryName(sheet));
			File.Copy(OldFile(world + ".tsv"), sheet);
		}
		tree.Write("scripts/WorldScript.cs", File.ReadAllText(OldFile("script_keys.txt")));
		return tree;
	}

	static List<DialogueWorld> Convert(TestTree tree)
	{
		var problems = new DialogueProblemList();
		SheetConversion.Run(tree.Root, problems);
		List<DialogueWorld> worlds = tree.Read(problems);
		Check.True(problems.All.Count == 0, problems.All.Count > 0 ? problems.All[0].Message : "");
		return worlds;
	}

	public static void EveryOldKeyIsOneRowsId()
	{
		using TestTree tree = OldTree();
		int keys = 0;
		foreach (DialogueWorld world in Convert(tree))
		{
			var found = new Dictionary<string, string>();
			foreach (DialogueDocument document in world.Documents)
			{
				foreach (DialogueRow row in document.Rows)
				{
					if (row.Name.Length > 0)
					{
						found.Add(document.Character + "_name", row.Name);
					}
					if (row.Description.Length > 0)
					{
						found.Add(document.Character + "_description", row.Description);
					}
					found.Add(row.Id, row.Text);
				}
			}
			string[] old = File.ReadAllLines(OldFile(world.Name + ".strings.tsv"));
			for (int i = 1; i < old.Length; i++)
			{
				string[] cells = old[i].Split('\t');
				Check.True(found.Remove(cells[0], out string text), $"{cells[0]} is no row's id");
				Check.Equal(cells[1], text, cells[0]);
				keys++;
			}
			Check.Equal("", string.Join(" ", found.Keys), $"ids in {world.Name} that were not keys");
		}
		Check.Equal(243, keys, "keys");
	}

	// Read back here as plainly as possible, not by the code under test.
	public static void EveryRowIsKeptInOrder()
	{
		using TestTree tree = OldTree();
		List<DialogueWorld> worlds = Convert(tree);
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		int count = 0;
		foreach (string world in Worlds)
		{
			Encoding encoding = world is "antica" or "test_world" ? Encoding.GetEncoding(1252) : Encoding.UTF8;
			string[] lines = File.ReadAllText(OldFile(world + ".tsv"), encoding).Replace("\r", "").Split('\n');
			string[] header = lines[0].Split('\t');
			var old = new Dictionary<string, List<string>>();
			string character = "";
			for (int i = 1; i < lines.Length; i++)
			{
				if (lines[i].Trim().Length == 0)
				{
					continue;
				}
				string[] cells = lines[i].Split('\t');
				character = cells[0].Length > 0 ? cells[0].TrimEnd('_') : character;
				if (!old.ContainsKey(character))
				{
					old[character] = new List<string>();
				}
				var values = new List<string>();
				for (int c = 1; c < 12; c++)
				{
					string value = cells[c].Trim().Replace(" \u2014 ", " - ").Replace("\u2014 ", " - ").Replace("\u2014", " - ")
						.Replace("\u2013", "-").Replace("\u2019", "'").Replace("\u2018", "'").Replace("\u201C", "\"").Replace("\u201D", "\"").Replace("\u2026", "...").Trim();
					values.Add($"{header[c]}={value}");
				}
				old[character].Add(string.Join("|", values));
			}
			List<DialogueDocument> documents = worlds.Find(w => w.Name == world).Documents;
			Check.Equal(old.Count, documents.Count, "characters in " + world);
			foreach (DialogueDocument document in documents)
			{
				Check.Equal(old[document.Character].Count, document.Rows.Count, "rows of " + document.Character);
				for (int i = 0; i < document.Rows.Count; i++)
				{
					var values = new List<string>();
					foreach (string column in header[1..12])
					{
						DialogueColumns.TryParse(column, out EDialogueColumn known);
						string value = document.Rows[i][known];
						values.Add($"{column}={(known == EDialogueColumn.Options ? value.Replace(";scripted", "").Replace("scripted", "") : value)}");
					}
					Check.Equal(old[document.Character][i], string.Join("|", values), document.Rows[i].Where);
					Check.Equal("", document.Rows[i].Notes, "notes");
					count++;
				}
			}
		}
		Check.Equal(218, count, "rows");
	}

	public static void MarksTheBranchesScriptsName()
	{
		using TestTree tree = OldTree();
		var marked = new List<string>();
		foreach (DialogueDocument document in Convert(tree)[0].Documents)
		{
			foreach (DialogueRow row in document.Rows)
			{
				if (row.Options.Contains("scripted"))
				{
					marked.Add($"{document.Character}:{row.Key}:{row.Options}");
				}
			}
		}
		Check.Equal(21, marked.Count, "marks");
		Check.True(marked.Contains("intro_fairy:guts:scripted") && marked.Contains("intro_fairy:shield:undismissable;scripted"), string.Join(" ", marked));
	}

	public static void TheResultIsInItsFinalForm()
	{
		using TestTree tree = OldTree();
		foreach (DialogueWorld world in Convert(tree))
		{
			Check.True(!File.Exists(Path.Combine(DialoguePaths.Conversations(tree.Root, world.Name), "conversations.tsv")), "the sheet is gone");
			foreach (DialogueDocument document in world.Documents)
			{
				Check.True(Encoding.UTF8.GetBytes(DialogueWriter.Write(document)).AsSpan().SequenceEqual(File.ReadAllBytes(document.File)), document.File);
			}
		}
	}

	public static void ChoicesWithNoKeyOrTheSameKey()
	{
		using var tree = new TestTree();
		string row = "guard_\t\t\t\t\tgreeting\task\t\t\t\t\tHi.\n" + "\t\t\t\tx\task\tbye\t\t\t\t\tA.\n" + "\t\t\t\tx\task\tbye\t\t\t\t\tB.\n" + "\t\t\t\tx\task\t\t\t\t\t\t\n" + "\t\t\t\t\tbye\t\t\t\t\t\tBye.\n";
		tree.Write($"resources/data/worlds/{TestTree.World}/conversations/conversations.tsv", "character\tname\tdescription\toptions\tplayer\tconversation key\tgoto\tlanguage\tcondition\ton start\ton complete\ttext\n" + row);
		IReadOnlyList<DialogueRow> rows = Convert(tree)[0].Documents[0].Rows;
		Check.Equal("guard_greeting_01 guard_ask_bye guard_ask_bye_2 guard_bye_01", $"{rows[0].Id} {rows[1].Id} {rows[2].Id} {rows[4].Id}", "ids");
		Check.True(System.Text.RegularExpressions.Regex.IsMatch(rows[3].Id, "^guard_[a-z2-7]{6}$"), rows[3].Id);
	}
}
