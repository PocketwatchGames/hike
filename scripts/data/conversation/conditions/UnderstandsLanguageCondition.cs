using Godot;

// Conversation predicate on how much of a language the PLAYER has learned —
// the linear share of its lesson weight (Player.ComputeLanguageLearned), the
// number the learn banner shows. A share of the whole tongue, not of any one
// line, so a threshold reads the same for every speaker of it.
//
// Authored inline in a dialogue file's condition cell -
// `understands>=60%`, `understands:vyeshal<100%` - rather than as a .tres per
// threshold.
[GlobalClass]
public partial class UnderstandsLanguageCondition : ConversationCondition
{
    // Language tested. Null = the SPEAKER's own tongue (the resolved
    // IConversationWorld.SpeakerLanguage), the common case: "can the player and
    // this NPC talk?"
    [Export] public LanguageData language;

    // Share of the language, 0..1, compared against.
    [Export(PropertyHint.Range, "0,1,0.01")] public float threshold = 1f;

    // False: true when understood >= threshold. True: when understood < it, the
    // "we can't talk yet" side of the same gate.
    [Export] public bool below;

    public override bool Evaluate(IConversationWorld world)
    {
        ILanguageReader reader = world.Reader;
        if (reader == null)
        {
            return false;
        }
        // A speaker with no language pinned at all speaks the common tongue —
        // universally understood.
        LanguageData target = language ?? world.SpeakerLanguage;
        float understood = reader.ComputeLanguageLearned(target);
        return below ? understood < threshold : understood >= threshold;
    }
}
