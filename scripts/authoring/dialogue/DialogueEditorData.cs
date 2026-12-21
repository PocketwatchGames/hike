using Godot;

// The dialogue editor's tuning, shared by all of its views.
[GlobalClass]
public partial class DialogueEditorData : Resource
{
	// Words per line: a warning over the first, another over the second.
	[Export] public int targetWords = 18;
	[Export] public int ceilingWords = 25;
	[Export] public Color overTargetColor = new Color(1f, 0.75f, 0.3f);
	[Export] public Color overCeilingColor = new Color(1f, 0.45f, 0.4f);

	[Export] public Color errorColor = new Color(1f, 0.45f, 0.4f);
	[Export] public Color warningColor = new Color(1f, 0.85f, 0.5f);
	[Export] public Color quietColor = new Color(0.65f, 0.65f, 0.7f);

	// How strongly a text box over a word limit is tinted with that limit's colour.
	[Export(PropertyHint.Range, "0,1,0.01")] public float overLimitTint = 0.2f;

	// Markup in a line's text. A mistake in it takes errorColor.
	[Export] public Color markupTagColor = new Color(0.55f, 0.75f, 1f);
	[Export] public Color markupTokenColor = new Color(0.6f, 0.9f, 0.6f);
	[Export] public Color markupLanguageColor = new Color(0.85f, 0.75f, 1f);
	[Export] public Color markupNarrationColor = new Color(0.7f, 0.7f, 0.75f);

	[Export] public int undoSteps = 200;

	// The on-start action that makes the speaker grunt. The script view marks it and
	// the inspector ticks it, rather than listing it as a command.
	[Export] public string vocalizeCommand = "vocalize";

	public DialogueLimits Limits => new DialogueLimits { TargetWords = targetWords, CeilingWords = ceilingWords };

	// A word badge's colour, and its box's tint: none while it fits.
	public Color ColorOf(ELineLength length)
	{
		return length switch
		{
			ELineLength.OverCeiling => overCeilingColor,
			ELineLength.OverTarget => overTargetColor,
			_ => quietColor,
		};
	}

	public Color ColorOf(EMarkup markup)
	{
		return markup switch
		{
			EMarkup.Tag => markupTagColor,
			EMarkup.Token => markupTokenColor,
			EMarkup.Language => markupLanguageColor,
			EMarkup.Narration => markupNarrationColor,
			_ => errorColor,
		};
	}

	public Color ColorOf(DialogueProblem problem)
	{
		return problem.IsError ? errorColor
			: problem.Length == ELineLength.OverTarget ? overTargetColor
			: problem.Length == ELineLength.OverCeiling ? overCeilingColor
			: warningColor;
	}
}
