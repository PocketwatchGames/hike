using System.Collections.Generic;
using Godot;

// A box for a line of dialogue. Typographic punctuation becomes plain as it is
// typed, and with markup on, the markup is coloured (its highlighter) and offered
// for completion after a '[' or on Ctrl+Space.
[GlobalClass]
public partial class DialogueTextBox : CodeEdit
{
	DialogueEditor _editor;
	bool _markup;

	public override void _Ready()
	{
		// Dialogue is prose: an apostrophe opens no string.
		ClearStringDelimiters();
		ClearCommentDelimiters();
		// Where a tag, or the next part of one, begins.
		CodeCompletionPrefixes = new Godot.Collections.Array<string> { "[", ":", "/" };
		TextChanged += PlainPunctuation;
	}

	// Without markup it is a plain text box.
	public void Open(DialogueEditor editor, bool markup)
	{
		_editor = editor;
		_markup = markup;
		CodeCompletionEnabled = markup;
		if (SyntaxHighlighter is DialogueMarkupHighlighter highlighter)
		{
			if (markup)
			{
				highlighter.Use(editor.settings, () => editor.Workspace?.Index);
			}
			else
			{
				SyntaxHighlighter = null;
			}
		}
	}

	// Ahead of anything else listening: they all see the plain text.
	void PlainPunctuation()
	{
		string text = Text;
		string plain = DialogueText.PlainPunctuation(text);
		if (plain != text)
		{
			int line = GetCaretLine();
			var before = new List<string>();
			for (int i = 0; i < line; i++)
			{
				before.Add(GetLine(i));
			}
			before.Add(GetLine(line).Substring(0, GetCaretColumn()));
			string caret = DialogueText.PlainPunctuation(string.Join("\n", before));
			Text = plain;
			int lastBreak = caret.LastIndexOf('\n');
			SetCaretLine(caret.Length - caret.Replace("\n", "").Length);
			SetCaretColumn(caret.Length - lastBreak - 1);
		}
		// Colours can depend on other lines: a span may be closed further down.
		SyntaxHighlighter?.ClearHighlightingCache();
	}

	public override void _RequestCodeCompletion(bool force)
	{
		DialogueNameIndex index = _editor?.Workspace?.Index;
		if (!_markup || index == null)
		{
			return;
		}
		string before = GetLine(GetCaretLine()).Substring(0, GetCaretColumn());
		List<string> forms = TextMarkup.Completions(before, index.LanguageIds, index.ControlIds);
		if (forms.Count == 0)
		{
			CancelCodeCompletion();
			return;
		}
		// The box replaces the word just before the caret with what is inserted.
		string typed = before.Substring(before.LastIndexOf('['));
		int word = 0;
		while (word < typed.Length && IsWordCharacter(typed[typed.Length - 1 - word]))
		{
			word++;
		}
		foreach (string form in forms)
		{
			AddCodeCompletionOption(CodeCompletionKind.PlainText, form, form.Substring(typed.Length - word), _editor.settings.ColorOf(EMarkup.Tag));
		}
		UpdateCodeCompletionOptions(force);
	}

	// What the box counts as part of a word: anything but ASCII punctuation and
	// spaces.
	static bool IsWordCharacter(char c)
	{
		return c == '_' || char.IsAsciiLetterOrDigit(c) || c >= 128;
	}
}
