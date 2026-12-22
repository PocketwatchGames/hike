using System.Collections.Generic;
using Godot;

// The world the dialogue editor's preview plays a conversation in: variables and
// languages set by hand, text straight from the rows being edited, and a player
// who has only a name. Nothing here touches the game's state.
public sealed class DialoguePreviewWorld : IConversationWorld, ILanguageReader
{
	readonly SimData _simData;
	readonly ScriptVariableBank _variables = new ScriptVariableBank();
	readonly Dictionary<LanguageData, float> _learned = new Dictionary<LanguageData, float>();
	readonly HashSet<string> _seeded = new HashSet<string>();
	Dictionary<string, string> _text = new Dictionary<string, string>();

	public LanguageData speakerLanguage;
	public string playerName = Player.FALLBACK_NAME;

	public DialoguePreviewWorld(SimData simData)
	{
		_simData = simData;
	}

	// The loc text of the character being played, key to text.
	public void UseText(IEnumerable<KeyValuePair<string, string>> strings)
	{
		_text = new Dictionary<string, string>();
		foreach (KeyValuePair<string, string> line in strings)
		{
			_text[line.Key] = line.Value;
		}
	}

	// A variable's value; one not seen before starts at `fallback`, its value in
	// a new game.
	public long Value(string id, int fallback)
	{
		if (_seeded.Add(id))
		{
			_variables.SetInt(id, fallback);
		}
		return _variables.GetInt(id);
	}

	public void SetValue(string id, long value)
	{
		_seeded.Add(id);
		_variables.SetInt(id, value);
	}

	// How much of a language the player has learned, 0 to 1.
	public float Learned(LanguageData language)
	{
		return _learned.TryGetValue(language, out float learned) ? learned : 0f;
	}

	public void SetLearned(LanguageData language, float learned)
	{
		_learned[language] = Mathf.Clamp(learned, 0f, 1f);
	}

	bool IsCommon(LanguageData language)
	{
		return language == null || language == _simData?.commonTongue;
	}

	// ---- IConversationWorld --------------------------------------------------------

	public string Text(StringName key)
	{
		return key != null && _text.TryGetValue(key.ToString(), out string text) ? text : string.Empty;
	}

	public ILanguageReader Reader => this;
	public ScriptVariableBank Variables => _variables;
	public LanguageData SpeakerLanguage => speakerLanguage;
	public SimData SimData => _simData;

	// ---- ILanguageReader -----------------------------------------------------------

	// Sampled, never memoized: the panel can be set to any value.
	public LanguageCoverage GetLanguageCoverage(LanguageData language)
	{
		return IsCommon(language) ? LanguageCoverage.Full : language.SampleCoverage(Learned(language));
	}

	public float ComputeLanguageLearned(LanguageData language)
	{
		return IsCommon(language) ? 1f : Learned(language);
	}

	public string PlayerName => playerName;
}
