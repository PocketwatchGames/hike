using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

static class SheetReaderTests
{
	static List<DialogueRow> Read(byte[] bytes, out DialogueProblemList problems)
	{
		problems = new DialogueProblemList();
		string path = Path.GetTempFileName();
		try
		{
			File.WriteAllBytes(path, bytes);
			return DialogueSheetReader.ReadRows(path, problems);
		}
		finally
		{
			File.Delete(path);
		}
	}

	static List<DialogueRow> Read(string text, out DialogueProblemList problems)
	{
		return Read(new UTF8Encoding(false).GetBytes(text), out problems);
	}

	static void Refuses(string text, string message)
	{
		Read(text, out DialogueProblemList problems);
		Check.Equal(1, problems.Errors, $"errors reading <{text}>");
		Check.True(problems.All[0].Message.Contains(message), $"expected '{message}' in '{problems.All[0].Message}'");
		Check.Equal(1, problems.All[0].Line, "line");
	}

	public static void ReadsEveryColumn()
	{
		List<DialogueRow> rows = Read(TestTree.Header + "\nguard_\tBob\tA guard\tundismissable\tx\tkey\tto\tscritch\tcond\tstart\tdone\tHello.\n", out DialogueProblemList problems);
		Check.Equal(0, problems.All.Count, "problems");
		DialogueRow row = rows[0];
		Check.Equal("guard|Bob|A guard|undismissable|x|key|to|scritch|cond|start|done|Hello.|2",
			string.Join("|", row.Character, row.Name, row.Description, row.Options, row.Player, row.Key, row.Goto, row.Language, row.Condition, row.OnStart, row.OnComplete, row.Text, row.Line), "row");
	}

	public static void FindsColumnsByNameInAnyOrder()
	{
		string[] names = TestTree.Header.Split('\t');
		Array.Reverse(names);
		List<DialogueRow> rows = Read("extra\t" + string.Join("\t", names).ToUpperInvariant() + "\nignored\tHello.\t\t\t\t\t\tgreeting\t\t\t\t\tguard\n", out _);
		Check.Equal("guard/greeting/Hello.", $"{rows[0].Character}/{rows[0].Key}/{rows[0].Text}", "row");
	}

	public static void CharacterFillsDownAndBlankRowsAreSkipped()
	{
		List<DialogueRow> rows = Read(TestTree.Header + "\n" + TestTree.Row("a", "One.", npc: "guard_") + "\n\t\t\t\n" + TestTree.Row("b", "Two.") + "\n", out _);
		Check.Equal(2, rows.Count, "rows");
		Check.Equal("guard", rows[1].Character, "filled-down character");
		Check.Equal(4, rows[1].Line, "line number counts the blank row");
	}

	public static void AcceptsShortRowsCrlfAndBom()
	{
		List<DialogueRow> rows = Read("\uFEFF" + TestTree.Header + "\r\nguard\t\t\t\t\tgreeting\r\n", out DialogueProblemList problems);
		Check.Equal(0, problems.All.Count, "problems");
		Check.Equal("greeting", rows[0].Key, "key");
		Check.Equal("", rows[0].Text, "text of a trimmed row");
	}

	public static void MakesPunctuationPlain()
	{
		List<DialogueRow> rows = Read(TestTree.Header + "\n" + TestTree.Row("a", "\u201CIt\u2019s\u201D here\u2014now 1\u20132\u2026", npc: "guard"), out _);
		Check.Equal("\"It's\" here - now 1-2...", rows[0].Text, "text");
	}

	public static void FallsBackToWindows1252()
	{
		var bytes = new List<byte>(Encoding.ASCII.GetBytes(TestTree.Header + "\n" + TestTree.Row("a", "It", npc: "guard")));
		// A curly apostrophe and an e-acute, as Excel's plain text export writes them.
		bytes.AddRange(new byte[] { 0x92, (byte)'s', 0xE9 });
		List<DialogueRow> rows = Read(bytes.ToArray(), out _);
		Check.Equal("It's\u00E9", rows[0].Text, "text");
	}

	public static void RefusesASheetItCannotUse()
	{
		Refuses("", "sheet is empty");
		Refuses(TestTree.Header.Replace('\t', ','), "saved comma-separated");
		Refuses(TestTree.Header.Replace('\t', ';'), "saved semicolon-separated");
		Refuses("character", "saved not tab-separated");
		foreach (string column in TestTree.Header.Split('\t'))
		{
			Refuses(("\t" + TestTree.Header + "\t").Replace("\t" + column + "\t", "\tother\t"), $"header is missing the '{column}' column");
		}
	}

	public static void ReportsALockedSheet()
	{
		using var tree = new TestTree();
		tree.Sheet(TestTree.Row("a", "Hi.", npc: "guard"));
		using var hold = new FileStream(tree.SheetPath, FileMode.Open, FileAccess.Read, FileShare.None);
		DialogueCompilation compilation = tree.Compile();
		Check.Equal(1, compilation.Problems.Errors, "errors");
		Check.True(compilation.Problems.All[0].Message.StartsWith("cannot read the sheet"), compilation.Problems.All[0].Message);
		Check.Equal(0, compilation.Outputs.Count, "outputs");
	}
}
