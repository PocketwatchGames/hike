using Godot;

// A conversation as the game plays it: the world its conditions read
// (IConversationWorld) and what its actions act on. Add fields here (rather
// than overloading Execute) as new actions need more — every subclass picks out
// only the fields it cares about.
public struct ConversationContext : IConversationWorld
{
	public Sim sim;
	public Player player;
	// The mob the player is talking to; the speech bubble hangs over its
	// hudPosition. Null for an inscription (ConversationController.ShowReadable).
	public Mob speaker;
	// Resolved default language for the speaker. Branches with a null
	// `language` fall back to this — Mob populates it from
	// (MobSimState.Language ?? MobData.language). Null when the speaker has
	// no language pinned at all (universal speech, never scrambled).
	public LanguageData speakerLanguage;
	// The speaker's voice bank; its `talk` clip plays on each line. Null = silent.
	public VoiceData speakerVoice;
	// The conversation running this one. Actions that end it (OpenShop etc.)
	// call runner.Close() before their side effect so the conversation panel
	// doesn't overlay the new UI; one that needs the player first Holds it.
	// Set by ConversationController.Show; null outside a conversation (a
	// placement hook).
	public ConversationRunner runner;
	// The conversation being run - the identity whose name LearnNameAction
	// teaches. Set by ConversationController.Show.
	public ConversationData conversation;
	// The branch to open on, in place of the entry walk (and its actions).
	// Set by whoever opens the conversation; null = walk the entries.
	public StringName openAt;

	readonly string IConversationWorld.Text(StringName key)
	{
		return Loc.Get(key);
	}

	readonly ILanguageReader IConversationWorld.Reader => player;
	readonly ScriptVariableBank IConversationWorld.Variables => sim?.WorldState?.SimState?.ScriptVars;
	readonly LanguageData IConversationWorld.SpeakerLanguage => speakerLanguage;
	readonly SimData IConversationWorld.SimData => sim?.SimData;
}
