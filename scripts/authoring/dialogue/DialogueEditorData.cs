using System.Collections.Generic;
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

	// The on-start action that makes the speaker grunt. The views mark it and the
	// inspector ticks it, rather than listing it as a command.
	[Export] public string vocalizeCommand = "vocalize";

	// ---- Marks, shared by the script view and the graph ----------------------------

	[Export] public Color playerColor = new Color(0.6f, 0.85f, 1f);
	[Export] public Color headingColor = new Color(1f, 0.95f, 0.8f);
	[Export] public Color selectedColor = new Color(1f, 1f, 0.4f);
	[Export] public Color commandColor = new Color(0.65f, 0.8f, 0.65f);
	// The mark of a choice that has a condition. One whose condition names something
	// that does not resolve takes errorColor instead.
	[Export] public Color conditionColor = new Color(0.45f, 0.9f, 0.45f);

	// Each must be in the UI font (dialogue_check holds that), and any can be swapped
	// for icon art later. The font has Latin-1 only, so no arrows or ticks.
	[Export] public string choiceGlyph = ">";
	[Export] public string startGlyph = "\u00BB";
	[Export] public string completeGlyph = "\u00AB";
	[Export] public string conditionGlyph = "?";
	[Export] public string endsGlyph = "\u00D7";
	[Export] public string undismissableGlyph = "#";
	[Export] public string scriptedGlyph = "*";
	[Export] public string problemGlyph = "\u00A4";
	// Shown for the speaker grunting (vocalizeCommand), not its name.
	[Export] public string vocalizeGlyph = "!";
	// Where a line can be dragged to reorder it, when it has others to move among.
	[Export] public string gripGlyph = "\u00A6";
	// A graph node's toggle between its name only and its lines.
	[Export] public string expandGlyph = "+";
	[Export] public string collapseGlyph = "-";
	// {0} is a branch.
	[Export] public string gotoFormat = "-> {0}";
	// The preview's: play again from the start chosen, and move past a paragraph.
	[Export] public string restartGlyph = "|<";
	[Export] public string continueGlyph = "...";

	// Tooltips. {0} is a command in plain English, a language or a count.
	[Export] public string choiceHint = "The player says this";
	[Export] public string vocalizeHint = "Grunts";
	[Export] public string gotoHint = "Leads to this branch. Click to go there";
	[Export] public string brokenGotoHint = "Leads to '{0}', which does not exist";
	[Export] public string endsHint = "The conversation ends";
	[Export] public string thenHint = "Then the player chooses from these";
	[Export] public string undismissableHint = "Undismissable: can only be read through";
	[Export] public string scriptedHint = "Scripted: a world script opens or says this branch";
	[Export] public string languageHint = "Spoken in {0}";
	[Export] public string wordsHint = "{0} words";
	[Export] public string conditionHint = "Only if: {0}";
	[Export] public string opensIfHint = "Opens only if: {0}";
	[Export] public string startHint = "As it starts: {0}";
	[Export] public string completeHint = "After it: {0}";
	[Export] public string offeredHint = "When offered: {0}";
	[Export] public string pickedHint = "When picked: {0}";
	[Export] public string shopHint = "Said when the trade screen is at '{0}'";
	[Export] public string gripHint = "Drag to reorder (Alt+Up, Alt+Down)";
	[Export] public string expandHint = "Show its lines";
	[Export] public string collapseHint = "Show only its name";
	[Export] public string expandToLinkHint = "Opened '{0}': drag from the line you mean";

	public IEnumerable<string> Glyphs => new[] { choiceGlyph, startGlyph, completeGlyph, conditionGlyph, endsGlyph, undismissableGlyph, scriptedGlyph, problemGlyph, vocalizeGlyph, gripGlyph, expandGlyph, collapseGlyph, gotoFormat, restartGlyph, continueGlyph };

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
