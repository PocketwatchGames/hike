// Inputs handed to ConversationCondition.Evaluate and the conversation
// runner. Add fields here (rather than overloading Evaluate) as new
// conditions need more context — every subclass picks out only the fields
// it cares about.
public struct ConversationContext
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
    // The controller running this conversation. Actions that need to take
    // over the screen (OpenShop, etc.) call controller.Close() before their
    // side effect so the conversation panel doesn't overlay the new UI.
    // Populated by ConversationController.Show — null when an evaluator is
    // called outside an active conversation (e.g. preview tooling).
    public ConversationController controller;
    // The conversation being run - the identity whose name LearnNameAction
    // teaches. Populated by ConversationController.Show.
    public ConversationData conversation;
    // The branch to open on, in place of the entry walk (and its actions).
    // Set by whoever opens the conversation; null = walk the entries.
    public Godot.StringName openAt;
}
