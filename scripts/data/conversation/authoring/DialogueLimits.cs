public enum ELineLength
{
	Fits,
	// Longer than a line should be.
	OverTarget,
	// Longer than a line may be; it should be split.
	OverCeiling,
}

// How long a line of dialogue should be, in words. The length warnings and the
// tool's word badges both ask this.
public sealed class DialogueLimits
{
	public static readonly DialogueLimits Default = new DialogueLimits();

	public int TargetWords = 18;
	public int CeilingWords = 25;

	public ELineLength Judge(int words)
	{
		return words > CeilingWords ? ELineLength.OverCeiling
			: words > TargetWords ? ELineLength.OverTarget
			: ELineLength.Fits;
	}
}
