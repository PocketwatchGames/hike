using System.Collections.Generic;
using Godot;

// Small things the dialogue editor's views share.
public static class DialogueWidgets
{
	public static void Show(LineEdit box, string value)
	{
		if (Holds(box.Text, value))
		{
			return;
		}
		int caret = box.CaretColumn;
		box.Text = value;
		box.CaretColumn = Mathf.Min(caret, value.Length);
	}

	// Typographic punctuation becomes plain as it is typed. DialogueTextBox does
	// the same for itself.
	public static void PlainPunctuation(LineEdit box)
	{
		string plain = DialogueText.PlainPunctuation(box.Text);
		if (plain != box.Text)
		{
			int caret = DialogueText.PlainPunctuation(box.Text.Substring(0, box.CaretColumn)).Length;
			box.Text = plain;
			box.CaretColumn = caret;
		}
	}

	// A cell's `\n` is a line break here.
	public static void Show(TextEdit box, string value)
	{
		if (Holds(box.Text, value))
		{
			return;
		}
		int line = box.GetCaretLine();
		int column = box.GetCaretColumn();
		box.Text = value.Replace("\\n", "\n");
		box.SetCaretLine(Mathf.Min(line, box.GetLineCount() - 1));
		box.SetCaretColumn(column);
	}

	// Whether a box already says what the cell does. Its text may still differ: a
	// space just typed at the end is not in the cell, and must not be taken away.
	static bool Holds(string typed, string value)
	{
		return DialogueText.Clean(typed) == value;
	}

	// Grows or shrinks `shown` to `count` instances of `scene` under `parent`,
	// keeping the ones already there, so one being typed in survives a repaint.
	public static void Resize<T>(List<T> shown, int count, PackedScene scene, Node parent) where T : Control
	{
		while (shown.Count < count)
		{
			T made = scene.Instantiate<T>();
			parent.AddChild(made);
			shown.Add(made);
		}
		while (shown.Count > count)
		{
			shown[^1].QueueFree();
			shown.RemoveAt(shown.Count - 1);
		}
	}

	// Titles and sizes a tree's columns, which a scene cannot do to a Tree. One of
	// width 0 takes the room the others leave.
	public static void SetColumns(Tree tree, int[] widths, params string[] titles)
	{
		for (int i = 0; i < titles.Length; i++)
		{
			tree.SetColumnTitle(i, titles[i]);
			tree.SetColumnTitleAlignment(i, HorizontalAlignment.Left);
			tree.SetColumnExpand(i, widths[i] == 0);
			tree.SetColumnCustomMinimumWidth(i, widths[i]);
		}
	}

	// The same for the lines of a tree that has no nesting.
	public static void Resize(Tree tree, int count)
	{
		TreeItem root = tree.GetRoot() ?? tree.CreateItem();
		int have = root.GetChildCount();
		for (; have < count; have++)
		{
			tree.CreateItem(root);
		}
		for (; have > count; have--)
		{
			root.GetChild(have - 1).Free();
		}
	}
}
