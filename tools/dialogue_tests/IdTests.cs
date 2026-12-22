using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using static TestTree;

// Giving rows their ids, and the build writing them into the source files.
static class IdTests
{
	const string NewId = "guard_[a-z2-7]{6}";

	static DialogueBuildResult Build(TestTree tree, out DialogueProblemList problems)
	{
		problems = new DialogueProblemList();
		return DialogueBuild.Run(tree.Root, problems);
	}

	static string Counts(DialogueBuildResult result, DialogueProblemList problems)
	{
		return $"{problems.Errors} errors, {result.AssignedIds.Count} ids, {result.Written} written";
	}

	public static void OnlyRowsThatNeedAnIdGetOne()
	{
		using var tree = new TestTree();
		tree.Guard(
			Row("greeting", "Hi.", to: "ask"),
			Row("quiet", to: "ask", language: "scritch"),
			Row("ask", player: true),
			Row("entry", to: "greeting", start: "open_shop", condition: "npcvar:a"),
			Row("entry", to: "quiet", start: "open_shop;teach:language scritch 10%"),
			Row("shop:greet_trade", "Buy."),
			Row(name: "Bob"),
			Row(notes: "A note."),
			Row("last", "Kept.", id: "guard_kept", options: "scripted"));
		DialogueBuildResult result = Build(tree, out DialogueProblemList problems);
		Check.Equal("0 errors, 4 ids, 3 written", Counts(result, problems), "build");
		var lines = new List<int>();
		foreach (DialogueRow row in result.AssignedIds)
		{
			Check.True(Regex.IsMatch(row.Id, $"^{NewId}$"), row.Id);
			lines.Add(row.Line);
		}
		Check.Equal("2 4 6 7", string.Join(" ", lines), "lines given an id");
	}

	// Whatever program saved the file, and a second build must find nothing to do.
	public static void TheBuildChangesOnlyTheBlankCells()
	{
		string text = Header + "\r\n"
			+ "{0}" + Row("greeting", "\"\"\"Hi,\"\" he said \u2014 \u201Cgo\u201D\"") + "\r\n"
			+ "\r\n"
			+ Row("", "Kept.", id: "guard_kept") + "\r\n"
			+ "{1}\t\t\t\t\tbye\t\t\t\t\t\t\tBye\u2026\t\r\n"
			+ "\t\t\r\n";
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		foreach (Encoding encoding in new[] { new UTF8Encoding(true), new UTF8Encoding(false), Encoding.GetEncoding(1252), Encoding.Unicode })
		{
			byte[] Bytes(string first, string second)
			{
				var bytes = new List<byte>(encoding.GetPreamble());
				bytes.AddRange(encoding.GetBytes(text.Replace("{0}", first).Replace("{1}", second)));
				return bytes.ToArray();
			}
			using var tree = new TestTree();
			string path = tree.PathOf("guard");
			File.WriteAllBytes(path, Bytes("", "\"\""));

			DialogueBuildResult result = Build(tree, out DialogueProblemList problems);
			// guard's 'bye' is reached by nothing, which is only a warning.
			Check.Equal("0 errors, 2 ids, 3 written", Counts(result, problems), "build");
			byte[] expected = Bytes(result.AssignedIds[0].Id, result.AssignedIds[1].Id);
			Check.True(expected.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"more than the ids changed in {encoding.WebName}");
			Check.True(result.Compilation.Outputs[DialoguePaths.CompiledStrings(tree.Root, World)].Contains(result.AssignedIds[1].Id + "\tBye...\n"), "compiled under the new id");

			result = Build(tree, out problems);
			Check.Equal("0 errors, 0 ids, 0 written", Counts(result, problems), "second build");
			Check.True(expected.AsSpan().SequenceEqual(File.ReadAllBytes(path)), "source after a second build");
		}
	}

	// With the columns moved, a trimmed row can stop short of the id column.
	public static void AnIdColumnThatIsNotFirst()
	{
		using var tree = new TestTree();
		string header = Header.Substring("id\t".Length).Replace("\ttext", "").Insert(0, "text\t") + "\tid";
		string path = tree.PathOf("guard");
		File.WriteAllText(path, header + "\nHi.\t\t\t\t\tgreeting\n");
		string id = Build(tree, out _).AssignedIds[0].Id;
		Check.Equal(header + "\nHi.\t\t\t\t\tgreeting\t\t\t\t\t\t\t" + id + "\n", File.ReadAllText(path), "file");
	}

	public static void NothingIsWrittenWhileThereIsAnError()
	{
		using var tree = new TestTree();
		tree.Guard(Row("greeting", "Hi."));
		tree.Character("witch", Row("greeting", "Hi.", to: "nowhere"));
		string before = File.ReadAllText(tree.PathOf("guard"));
		DialogueBuildResult result = Build(tree, out DialogueProblemList problems);
		Check.Equal("1 errors, 0 ids, 0 written", Counts(result, problems), "build");
		Check.Equal(before, File.ReadAllText(tree.PathOf("guard")), "the file with no error of its own");
	}

	// Open in a program that lets others read it but not write it.
	public static void AFileThatCannotBeWrittenIsReported()
	{
		using var tree = new TestTree();
		tree.Guard(Row("greeting", "Hi."));
		using (new FileStream(tree.PathOf("guard"), FileMode.Open, FileAccess.Read, FileShare.Read))
		{
			DialogueBuildResult result = Build(tree, out DialogueProblemList problems);
			Check.Equal("1 errors, 0 ids, 0 written", Counts(result, problems), "build");
			Check.True(problems.All[0].Message.StartsWith("1 row(s) need an id and this file cannot be written"), problems.All[0].Message);
		}
		Check.Equal(1, Build(tree, out _).AssignedIds.Count, "ids once it is closed");
	}

	public static void AFileThatChangedSinceItWasReadIsLeftAlone()
	{
		using var tree = new TestTree();
		tree.Guard(Row("greeting", "Hi."));
		var problems = new DialogueProblemList();
		DialogueDocument document = tree.Read(problems)[0].Documents[0];
		tree.Guard(Row("greeting", "Ho."));
		List<DialogueRow> rows = DialogueIds.AssignMissing(document, new HashSet<string>());
		Check.True(!DialogueIds.WriteAssigned(document, rows, problems) && problems.Errors == 1, "refused");
		Check.True(File.ReadAllText(tree.PathOf("guard")).Contains("Ho."), "the newer text");
	}

	public static void NewIdsAreUnique()
	{
		var taken = new HashSet<string>();
		for (int i = 0; i < 1000; i++)
		{
			taken.Add(DialogueIds.New("guard", taken));
		}
		Check.Equal(1000, taken.Count, "ids");
		using var tree = new TestTree();
		tree.Write("resources/localization/english/hike_strings.tsv", "key\tvalue\nmenu_quit\tQuit\n");
		tree.Guard(Row("greeting", "Hi.", id: "guard_a"));
		var problems = new DialogueProblemList();
		taken = DialogueIds.Taken(tree.Read(problems), new DialogueNameIndex(tree.Root, problems));
		Check.True(taken.IsSupersetOf(new[] { "guard_a", "guard_name", "guard_description", "menu_quit" }), "ids, names and other text are all taken");
	}

	// Only the build and a save fill ids in; compiling without them is refused.
	public static void ARowWithNoIdIsNotCompiled()
	{
		using var tree = new TestTree();
		tree.Guard(Row("greeting", "Hi."));
		var problems = new DialogueProblemList();
		var index = new DialogueNameIndex(tree.Root, problems);
		DialogueCompilation compilation = DialogueCompiler.Compile(tree.Read(problems), index, tree.Root, problems);
		Check.Equal("this row has no id yet", problems.All[0].Message, "message");
		Check.Equal(0, compilation.Outputs.Count, "outputs");
	}
}
