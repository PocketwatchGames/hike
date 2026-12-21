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

	[Export] public int undoSteps = 200;

	public DialogueLimits Limits => new DialogueLimits { TargetWords = targetWords, CeilingWords = ceilingWords };

	public Color ColorOf(DialogueProblem problem)
	{
		return problem.IsError ? errorColor
			: problem.Length == ELineLength.OverTarget ? overTargetColor
			: problem.Length == ELineLength.OverCeiling ? overCeilingColor
			: warningColor;
	}
}
