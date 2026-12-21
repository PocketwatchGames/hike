using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

// What every authored cell is reduced to, whether typed in the tool or read from
// a file: one trimmed line of the characters the UI font can draw.
public static class DialogueText
{
	static readonly Regex LineBreak = new Regex("\r\n|\r|\n", RegexOptions.CultureInvariant);
	static readonly Regex EmDash = new Regex(" *\u2014 *", RegexOptions.CultureInvariant);

	// What the UI font (m5x7) has glyphs for: first and last code point of each run.
	// font_check holds this against the font. A language's own script is not here,
	// because text is never authored in it.
	public static readonly IReadOnlyList<(int First, int Last)> Drawable = new[]
	{
		(0x20, 0x7E), (0xA0, 0xAC), (0xAE, 0x17E), (0x20AC, 0x20AC), (0x3000, 0x3000),
	};

	// The first character of `text` the UI font has no glyph for, or null.
	public static string FirstUndrawable(string text)
	{
		foreach (Rune rune in text.EnumerateRunes())
		{
			bool drawable = false;
			foreach ((int first, int last) in Drawable)
			{
				drawable |= rune.Value >= first && rune.Value <= last;
			}
			if (!drawable)
			{
				return rune.ToString();
			}
		}
		return null;
	}

	public static string Clean(string value)
	{
		return SingleLine(PlainPunctuation(value));
	}

	// The file has one line per row and tabs between cells, so neither can be in a
	// value. A line break is written `\n`, which the game turns back into one.
	public static string SingleLine(string value)
	{
		return LineBreak.Replace(value, "\\n").Replace('\t', ' ').Trim();
	}

	// Spreadsheets and phones autocorrect to typographic punctuation the pixel UI
	// font has no glyphs for; the OS font substituted for one is taller and pushes
	// its whole row of text down.
	public static string PlainPunctuation(string text)
	{
		// An em dash set tight between words would read as a hyphen.
		return EmDash.Replace(text, " - ")
			.Replace('\u2018', '\'')
			.Replace('\u2019', '\'')
			.Replace('\u201C', '"')
			.Replace('\u201D', '"')
			.Replace('\u2013', '-')
			.Replace("\u2026", "...");
	}
}
