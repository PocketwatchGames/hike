using System;
using System.Collections.Generic;
using Godot;

// Colours the markup in a dialogue text box: tags, tokens, the text of language
// and narration spans, and mistakes. What is markup is TextMarkup's say, so the
// colours and the build's warnings never disagree.
//
// One per box: a scene that holds one marks it local to the scene.
[GlobalClass]
public partial class DialogueMarkupHighlighter : SyntaxHighlighter
{
	DialogueEditorData _settings;
	Func<DialogueNameIndex> _index;
	// The text the colours were worked out for, and each character's colour; null
	// for the box's own.
	string _scanned;
	Color?[] _colors = Array.Empty<Color?>();
	// Where each line starts in the text.
	readonly List<int> _lineStarts = new List<int>();

	public void Use(DialogueEditorData settings, Func<DialogueNameIndex> index)
	{
		_settings = settings;
		_index = index;
		_scanned = null;
	}

	public override Godot.Collections.Dictionary _GetLineSyntaxHighlighting(int line)
	{
		var colors = new Godot.Collections.Dictionary();
		TextEdit box = GetTextEdit();
		DialogueNameIndex index = _index?.Invoke();
		if (box == null || index == null)
		{
			return colors;
		}
		string text = box.Text;
		if (text != _scanned)
		{
			Scan(text, index);
		}
		if (line >= _lineStarts.Count)
		{
			return colors;
		}
		Color plain = box.GetThemeColor("font_color");
		int start = _lineStarts[line];
		int end = line + 1 < _lineStarts.Count ? _lineStarts[line + 1] - 1 : text.Length;
		Color? current = null;
		for (int i = start; i < end; i++)
		{
			Color color = _colors[i] ?? plain;
			if (current != color)
			{
				colors[i - start] = new Godot.Collections.Dictionary { ["color"] = color };
				current = color;
			}
		}
		return colors;
	}

	void Scan(string text, DialogueNameIndex index)
	{
		_scanned = text;
		_colors = new Color?[text.Length];
		_lineStarts.Clear();
		_lineStarts.Add(0);
		for (int i = 0; i < text.Length; i++)
		{
			if (text[i] == '\n')
			{
				_lineStarts.Add(i + 1);
			}
		}
		var pieces = new List<MarkupPiece>();
		TextMarkup.Scan(text, index.LanguageIds, index.ControlIds, pieces.Add, null);
		// A span's text first, so the tags and tokens inside it keep their own colour.
		pieces.Sort((a, b) => IsSpanText(b.Kind).CompareTo(IsSpanText(a.Kind)));
		foreach (MarkupPiece piece in pieces)
		{
			Color color = _settings.ColorOf(piece.Kind);
			for (int i = piece.Start; i < piece.Start + piece.Length; i++)
			{
				_colors[i] = color;
			}
		}
	}

	static bool IsSpanText(EMarkup kind)
	{
		return kind is EMarkup.Language or EMarkup.Narration;
	}
}
