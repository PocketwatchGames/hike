using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using static TestTree;

// Reading, editing and writing one dialogue file, whichever program saved it.
static class DocumentTests
{
	static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

	static DialogueDocument Read(byte[] bytes, out DialogueProblemList problems)
	{
		problems = new DialogueProblemList();
		string path = Shared.PathOf("reader");
		try
		{
			File.WriteAllBytes(path, bytes);
			return DialogueReader.Read(path, World, problems);
		}
		finally
		{
			File.Delete(path);
		}
	}

	static DialogueDocument Read(string text)
	{
		DialogueDocument document = Read(Utf8.GetBytes(text), out DialogueProblemList problems);
		Check.Equal(0, problems.All.Count, $"problems reading <{text}>");
		return document;
	}

	static void Refuses(string text, int line, string message)
	{
		Read(Utf8.GetBytes(text), out DialogueProblemList problems);
		Check.Equal(1, problems.Errors, $"errors reading <{text}>");
		Check.True(problems.All[0].Message.Contains(message), $"expected '{message}' in '{problems.All[0].Message}'");
		Check.Equal(line, problems.All[0].Line, "line");
	}

	static string Lines(params string[] rows)
	{
		return Header + "\n" + string.Join("\n", rows) + "\n";
	}

	// ---- Reading ---------------------------------------------------------------

	public static void ReadsEveryColumn()
	{
		DialogueRow row = Read(Header + "\nguard_a\tBob\tA guard\tundismissable\tx\tkey\tto\tscritch\tcond\tstart\tdone\tnote\tHello.\n").Rows[0];
		Check.Equal("guard_a|Bob|A guard|undismissable|x|key|to|scritch|cond|start|done|note|Hello.|2",
			string.Join("|", row.Id, row.Name, row.Description, row.Options, row.Player, row.Key, row.Goto, row.Language, row.Condition, row.OnStart, row.OnComplete, row.Notes, row.Text, row.Line), "row");
	}

	public static void AcceptsShortRowsAnyLineEndingAndABom()
	{
		foreach (string end in new[] { "\n", "\r\n", "\r" })
		{
			DialogueDocument document = Read("\uFEFF" + Header + end + "\t\t\t\t\tgreeting" + end + end + "\t\t\t\t\tbye" + end);
			Check.Equal("greeting//bye", $"{document.Rows[0].Key}/{document.Rows[1].Key}/{document.Rows[2].Key}", "keys");
			Check.Equal(4, document.Rows[2].Line, "line");
			Check.Equal("", document.Rows[0].Text, "text of a trimmed row");
		}
	}

	public static void ValuesAreCleaned()
	{
		Check.Equal("\"It's\" here - now 1-2...", Read(Lines(Row("a", " \u201CIt\u2019s\u201D here\u2014now 1\u20132\u2026 "))).Rows[0].Text, "text read");
		var row = new DialogueRow { Text = " Well\u2026\r\nno.\tYes. ", Notes = "\u2018hm\u2019" };
		Check.Equal("Well...\\nno. Yes.|'hm'", row.Text + "|" + row.Notes, "text typed");
	}

	public static void UnwrapsOnlyWhatASpreadsheetQuoted()
	{
		void Reads(string cell, string expected)
		{
			DialogueDocument document = Read(Lines(Row("a", cell, notes: cell), Row("b", "Next.")));
			Check.Equal(2, document.Rows.Count, $"rows after <{cell}>");
			Check.Equal(expected + "|" + expected, document.Rows[0].Notes + "|" + document.Rows[0].Text, $"<{cell}>");
			Check.Equal(expected, Read(DialogueWriter.Write(document)).Rows[0].Text, $"<{cell}> written and read again");
		}
		Reads("\"He said \"\"go\"\", so I went.\"", "He said \"go\", so I went.");
		Reads("\"\"\"Go,\"\" he said.\"", "\"Go,\" he said.");
		Reads("\"\"\"Go.\"\"\"", "\"Go.\"");
		Reads("\"\"", "");
		Reads("\"One.\nTwo.\"", "One.\\nTwo.");
		// Typed by hand in a text editor.
		Reads("\"Go,\" he said.", "\"Go,\" he said.");
		Reads("He said \"go\"", "He said \"go\"");
		Reads("\"Go", "\"Go");
		Reads("\"", "\"");
	}

	public static void ALineBreakInACellStillCountsAsALine()
	{
		DialogueDocument document = Read(Header + "\r\n" + Row("a", "\"One.\nTwo.\r\nThree.\"") + "\r\n" + Row("b", "Next.") + "\r\n");
		Check.Equal(5, document.Rows[1].Line, "line in the file as it is");
		document.NumberLines();
		Check.Equal(3, document.Rows[1].Line, "line once written");
	}

	public static void RefusesAFileItCannotUse()
	{
		Refuses("", 1, "file is empty");
		Refuses(Header.Replace('\t', ','), 1, "saved comma-separated");
		Refuses(Header.Replace('\t', ';'), 1, "saved semicolon-separated");
		Refuses("id", 1, "saved not tab-separated");
		Refuses(Header + "\tText", 1, "header has two 'Text' columns");
		Refuses(Lines(Row("a", "One."), Row("b", "Two\tparts.")), 3, "more cells than the header");
		foreach (string column in DialogueColumns.Names)
		{
			Refuses(("\t" + Header + "\t").Replace("\t" + column + "\t", "\tother\t"), 1, $"header is missing the '{column}' column");
		}
		foreach (string name in new[] { "Guard", "guard_", "guard (1)", "2guard" })
		{
			var problems = new DialogueProblemList();
			DialogueReader.Read(Shared.PathOf(name), World, problems);
			Check.True(problems.All[0].Message.StartsWith($"'{name}' is not a character name"), problems.All[0].Message);
		}
	}

	public static void ReportsALockedFile()
	{
		using var tree = new TestTree();
		tree.Guard(Row("a", "Hi."));
		using var hold = new FileStream(tree.PathOf("guard"), FileMode.Open, FileAccess.Read, FileShare.None);
		DialogueCompilation compilation = tree.Compile();
		Check.Equal(1, compilation.Problems.Errors, "errors");
		Check.True(compilation.Problems.All[0].Message.StartsWith("cannot read this file"), compilation.Problems.All[0].Message);
		Check.Equal(0, compilation.Outputs.Count, "outputs");
	}

	// ---- Round trips -----------------------------------------------------------

	// Includes the repo's own dialogue.
	public static void ReadingThenWritingGivesTheSameBytes()
	{
		int files = 0;
		foreach (string path in Directory.GetFiles(DialoguePaths.Worlds(Check.RepoRoot), "*.tsv", SearchOption.AllDirectories))
		{
			if (Path.GetFileName(Path.GetDirectoryName(path)) != "conversations")
			{
				continue;
			}
			files++;
			byte[] bytes = File.ReadAllBytes(path);
			Check.True(Utf8.GetBytes(DialogueWriter.Write(Read(bytes, out _))).AsSpan().SequenceEqual(bytes), path);
		}
		Check.True(files >= 24, $"only {files} dialogue files found");
		string everything = Lines(CompilerTests.Everything);
		Check.Equal(everything, DialogueWriter.Write(Read(everything)), "the sample dialogue");
	}

	// Known columns by name; every other one, named or not, where it was.
	public static void UnknownColumnsBlankRowsAndOrderSurvive()
	{
		string text = "mood\t" + Header.Replace("\tgoto\t", "\tgoto\tcamera\t\t") + "\tvoiced\n"
			+ "sad\t\t\t\t\t\ta\t\tclose\u2014up\tx\t\t\t\t\t\tHi.\tyes\n"
			+ new string('\t', 16) + "\n"
			+ new string('\t', 6) + "b" + new string('\t', 9) + "Bye.\t\n";
		DialogueDocument document = Read(text);
		Check.Equal(text, DialogueWriter.Write(document), "file");
		Check.Equal("camera", document.ExtraColumns[1].Name, "column");
		Check.Equal("close\u2014up", document.Rows[0].Extra(1), "an unknown value is kept as it was written");
	}

	// Someone may drag columns about in a spreadsheet; the known ones go back.
	public static void KnownColumnsAreWrittenInTheirOwnOrder()
	{
		DialogueDocument document = Read("TEXT\tcamera\t" + Header.Replace("\ttext", "") + "\nHi.\tnear\tguard_a\t\t\t\t\ta\n");
		Check.Equal(Header + "\tcamera\n" + Row("a", "Hi.", id: "guard_a") + "\tnear\n", DialogueWriter.Write(document), "file");
	}

	public static void ARowKeepsItsIdentityWhileEdited()
	{
		DialogueDocument document = Read(Lines(Row("a", "One.", id: "guard_1"), Row("", "Two.", id: "guard_2"), Row("b", "Three.", id: "guard_3")));
		DialogueRow two = document.Rows[1];
		document.Insert(0, new DialogueRow { Key = "c", Text = "New." });
		document.Move(two, 3);
		two.Text = "Changed.";
		document.Remove(document.Rows[1]);
		Check.True(document.Rows[2] == two && two.Where == "reader.tsv:4", $"moved to {two.Where}");
		Check.Equal(Lines(Row("c", "New."), Row("b", "Three.", id: "guard_3"), Row("", "Changed.", id: "guard_2")), DialogueWriter.Write(document), "file");
	}

	public static void SaveWritesOnlyWhatChanged()
	{
		using var tree = new TestTree();
		var problems = new DialogueProblemList();
		var document = new DialogueDocument(tree.PathOf("guard"), World, "guard");
		document.Add(new DialogueRow { Key = "a", Text = "Hi.", Id = "guard_a" });
		Check.True(DialogueWriter.Save(document, problems), "first save");
		var old = new DateTime(2020, 1, 1);
		File.SetLastWriteTime(document.File, old);
		DialogueWriter.Save(document, problems);
		Check.Equal(old, File.GetLastWriteTime(document.File), "an unchanged document is not written");
		document.Rows[0].Text = "Ho.";
		using (new FileStream(document.File, FileMode.Open, FileAccess.Read, FileShare.Read))
		{
			Check.True(!DialogueWriter.Save(document, problems) && problems.Errors == 1, "a file it cannot write is reported");
		}
		Check.True(DialogueWriter.Save(document, problems), "second save");
		Check.Equal(Lines(Row("a", "Ho.", id: "guard_a")), File.ReadAllText(document.File), "file");
	}

	// ---- Files saved by a spreadsheet --------------------------------------------

	static readonly string Original = Lines(
		Row("greeting", "Hello, you.", id: "guard_1", name: "Bob", to: "ask", notes: "He says \"hm\" a lot"),
		new string('\t', 12),
		Row("", "\"\"\"Go,\"\" he said, and I went.\"", id: "guard_2", start: "vocalize; open_shop"),
		Row("ask", "Yes.", id: "guard_3", player: true));

	// Opens Original in a pretend spreadsheet, changes the last line's text, saves
	// it as `save` does, reads that back and writes it: the edited line must be the
	// whole difference.
	static void OneEditIsOneLine(string program, Func<List<string[]>, byte[]> save)
	{
		var cells = new List<string[]>();
		foreach (DialogueTsv.Record record in new DialogueTsv(Utf8.GetBytes(Original)).Records)
		{
			cells.Add(record.Cells.ConvertAll(c => c.Value).ToArray());
		}
		cells[^1][^1] = "Yes, \u201Cfriend\u201D\u2026";
		DialogueDocument document = Read(save(cells), out DialogueProblemList problems);
		Check.Equal(0, problems.All.Count, program + " problems");
		Check.Equal(Original.Replace("Yes.", "Yes, \"friend\"..."), DialogueWriter.Write(document), program);
	}

	// Quotes any cell holding a quote, a comma or a line break, ends lines with
	// CRLF, and pads to the widest and lowest cell the sheet ever had.
	static string Excel(List<string[]> rows)
	{
		var text = new StringBuilder();
		foreach (string[] row in rows)
		{
			foreach (string cell in row)
			{
				text.Append(cell.IndexOfAny(new[] { '"', ',', '\n' }) >= 0 ? Wrapped(cell) : cell).Append('\t');
			}
			text.Append("\r\n");
		}
		return text.Append(new string('\t', DialogueColumns.Names.Count)).Append("\r\n\t\t\r\n").ToString();
	}

	static string LibreOffice(List<string[]> rows, Predicate<string> quoted, string end)
	{
		return string.Concat(rows.ConvertAll(row => string.Join('\t', Array.ConvertAll(row, c => quoted(c) ? Wrapped(c) : c)) + end));
	}

	static string Wrapped(string cell)
	{
		return $"\"{cell.Replace("\"", "\"\"")}\"";
	}

	static byte[] WithBom(Encoding encoding, string text)
	{
		return encoding.GetBytes("\uFEFF" + text);
	}

	public static void AHandEditInASpreadsheetIsOneChangedLine()
	{
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		OneEditIsOneLine("Excel, Text (Tab delimited)", rows => Encoding.GetEncoding(1252).GetBytes(Excel(rows)));
		OneEditIsOneLine("Excel, Unicode Text", rows => WithBom(Encoding.Unicode, Excel(rows)));
		OneEditIsOneLine("UTF-16, big-endian", rows => WithBom(Encoding.BigEndianUnicode, Excel(rows)));
		OneEditIsOneLine("LibreOffice, quoting where needed", rows => Utf8.GetBytes(LibreOffice(rows, c => c.Contains('"'), "\n")));
		OneEditIsOneLine("LibreOffice, quoting all text", rows => Utf8.GetBytes(LibreOffice(rows, c => c.Length > 0, "\r\n")));
	}
}
