using System.Collections.Generic;
using System.Text;
using Godot;

// Commands and marks beside a line or on a heading, as written, in one label whose
// tooltip says what each does in full. It is as wide as what it shows up to
// maxWidth: a label that only grew would push the screen past the window. Past
// that it wraps, or with singleLine (beside a line, which must stay one row high)
// it is cut short with an ellipsis.
[GlobalClass]
public partial class DialogueChips : RichTextLabel
{
	[Export] public string separator = "  ";
	// Pixels.
	[Export] public float maxWidth = 320;
	[Export] public bool singleLine;
	// The UI font has no '…'.
	[Export] public string ellipsis = "...";

	public readonly List<(string Text, Color Color, string Hint)> Shown = new List<(string Text, Color Color, string Hint)>();
	// What it takes to show, before anything lines it up with its neighbours.
	public float Width { get; private set; }

	public void Show(List<(string Text, Color Color, string Hint)> shown)
	{
		Shown.Clear();
		Shown.AddRange(shown);
		var pieces = new List<(string Text, Color Color)>();
		var hints = new List<string>();
		foreach ((string said, Color color, string hint) in shown)
		{
			if (pieces.Count > 0)
			{
				pieces.Add((separator, color));
			}
			pieces.Add((said, color));
			if (!string.IsNullOrEmpty(hint))
			{
				hints.Add(hint);
			}
		}
		TooltipText = string.Join("\n", hints);
		Visible = shown.Count > 0;

		Font font = GetThemeFont("normal_font");
		int size = GetThemeFontSize("normal_font_size");
		float width = Measure(font, size, pieces);
		if (singleLine && width > maxWidth)
		{
			pieces = Shorten(font, size, pieces);
			width = Measure(font, size, pieces);
		}
		var text = new StringBuilder();
		foreach ((string said, Color color) in pieces)
		{
			text.Append("[color=#").Append(color.ToHtml(false)).Append(']');
			text.Append(said.Replace("[", "[lb]"));
			text.Append("[/color]");
		}
		Text = text.ToString();
		Width = shown.Count > 0 ? Mathf.Min(Mathf.Ceil(width) + 4, maxWidth) : 0;
		CustomMinimumSize = new Vector2(Width, singleLine ? font.GetHeight(size) : 0);
	}

	static float Measure(Font font, int size, List<(string Text, Color Color)> pieces)
	{
		var plain = new StringBuilder();
		foreach ((string said, Color _) in pieces)
		{
			plain.Append(said);
		}
		return font.GetStringSize(plain.ToString(), HorizontalAlignment.Left, -1, size).X;
	}

	// As much as fits in maxWidth with the ellipsis after it.
	List<(string Text, Color Color)> Shorten(Font font, int size, List<(string Text, Color Color)> pieces)
	{
		var kept = new List<(string Text, Color Color)>(pieces);
		while (kept.Count > 0)
		{
			(string said, Color color) = kept[^1];
			kept[^1] = (said.Substring(0, said.Length - 1), color);
			if (kept[^1].Text.Length == 0)
			{
				kept.RemoveAt(kept.Count - 1);
			}
			var tried = new List<(string Text, Color Color)>(kept) { (ellipsis, color) };
			if (Measure(font, size, tried) + 4 <= maxWidth)
			{
				return tried;
			}
		}
		return kept;
	}
}
