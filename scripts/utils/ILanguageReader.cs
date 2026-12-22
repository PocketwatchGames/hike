// Whoever reads a line of in-world text: how much of each language they follow,
// and the name [player_name] stands for. The controlled Player in the game; the
// dialogue editor's preview supplies a simulated one. Null wherever one is asked
// for means no reader at all, which reads as fluent in everything.
public interface ILanguageReader
{
	// How much of each aspect of `language` they read.
	LanguageCoverage GetLanguageCoverage(LanguageData language);

	// How much of `language` they have learned, in [0, 1].
	float ComputeLanguageLearned(LanguageData language);

	string PlayerName { get; }

	// Resolves the language ids in [lang:] markup. Null when there is none.
	SimData SimData { get; }
}
