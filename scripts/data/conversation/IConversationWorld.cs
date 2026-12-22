using Godot;

// What a conversation reads from the world it is played in: the text, the
// variables, who is listening and in what tongue the speaker talks. Conditions
// and the comprehension gate read only this, so the dialogue editor's preview
// can play a conversation against simulated state (DialoguePreviewWorld) and the
// game against the real one (ConversationContext).
public interface IConversationWorld
{
	// The text of a loc key.
	string Text(StringName key);

	// The listening player. Null: no one, which reads as fluent in everything and
	// fails every `understands` gate.
	ILanguageReader Reader { get; }

	// Null: no world yet, so every variable tests false.
	ScriptVariableBank Variables { get; }

	// The speaker's own tongue, before any branch switches it. Null speaks the
	// common tongue.
	LanguageData SpeakerLanguage { get; }

	// The comprehension gate's tuning. Null falls back to SimData's defaults.
	SimData SimData { get; }
}
