using System.IO;

static class LayoutTests
{
	static DialogueLayout Read(string text, out DialogueProblemList problems)
	{
		problems = new DialogueProblemList();
		return DialogueLayout.Read(TestTree.Shared.Write("test.layout.json", text), problems);
	}

	public static void IsSortedRoundedAndReadBack()
	{
		var layout = new DialogueLayout();
		layout.Set(DialogueLayout.Group("ask"), 10.4, -20.5);
		layout.Set(DialogueLayout.Branch("say \"hi\""), 1, 2);
		layout.Set(DialogueLayout.Branch("ask"), 0.5, 3);
		const string expected = "{\n  \"branch:ask\": [1, 3],\n  \"branch:say \\\"hi\\\"\": [1, 2],\n  \"group:ask\": [10, -21]\n}\n";
		Check.Equal(expected, layout.Write(), "text");
		Check.Equal(expected, Read(expected, out DialogueProblemList problems).Write(), "read and written again");
		Check.Equal(0, problems.All.Count, "problems");

		layout.Rename(DialogueLayout.Branch("ask"), DialogueLayout.Branch("tell"));
		layout.Remove(DialogueLayout.Branch("say \"hi\""));
		Check.Equal("branch:tell group:ask", string.Join(" ", layout.Nodes), "nodes");
		Check.True(layout.TryGet(DialogueLayout.Branch("tell"), out (int X, int Y) at) && at == (1, 3), "a renamed node stays put");
		Check.True(!layout.TryGet(DialogueLayout.Branch("ask"), out _), "a missing entry");
	}

	public static void OneThatCannotBeReadIsAWarning()
	{
		foreach (string text in new[] { "", "<<<<<<< HEAD", "[]", "{\"branch:a\": 1}", "{\"branch:a\": [1]}", "{\"branch:a\": [\"x\", 1]}" })
		{
			Check.Equal(0, Read(text, out DialogueProblemList problems).Nodes.Count, $"nodes of <{text}>");
			Check.Equal("0 1", $"{problems.Errors} {problems.Warnings}", $"errors and warnings of <{text}>");
		}
	}

	public static void AnEmptyLayoutHasNoFile()
	{
		using var tree = new TestTree();
		var problems = new DialogueProblemList();
		string path = DialoguePaths.Layout(tree.Root, TestTree.World, "guard");
		DialogueLayout layout = DialogueLayout.Read(path, problems);
		layout.Save(path, problems);
		Check.True(!File.Exists(path), "an empty layout makes no file");
		layout.Set("branch:a", 1, 2);
		layout.Save(path, problems);
		Check.Equal("{\n  \"branch:a\": [1, 2]\n}\n", File.ReadAllText(path), "file");
		layout.Remove("branch:a");
		layout.Save(path, problems);
		Check.True(!File.Exists(path), "an emptied layout removes its file");
		Check.Equal(0, problems.All.Count, "problems");
	}
}
