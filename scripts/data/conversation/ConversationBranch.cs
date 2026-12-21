using Godot;
using Godot.Collections;

// A single NPC turn: one or more paragraphs (ConversationLine) plus a
// pointer to the player ConversationResponseGroup shown after the last
// paragraph. `name` is the identifier other branches /
// entries / responses link to.
//
// In the bipartite flow model, branches and response groups alternate as
// graph nodes. A branch has at most one outgoing edge — its `exitGroup`.
// Multiple branches may name the same exitGroup (loops / return flows);
// one of them must be flagged `isPrimaryGroupEntry` so the runtime knows
// which branch's text to use as the visibility context for that group.
[GlobalClass]
public partial class ConversationBranch : Resource
{
    [Export] public StringName name;

    // Language the NPC speaks for this branch's lines. The controller pipes
    // each resolved line through TextScrambler against the listening
    // player's learned components, so untaught portions render as gibberish.
    // Null = whatever the NPC last spoke in this conversation, starting from
    // ConversationContext.speakerLanguage (the speaker's default, normally
    // MobSimState.Language ?? MobData.language). Set this when the NPC switches
    // tongue — e.g. a wizard greets in Common, then chants in Elvish — and the
    // NPC keeps that tongue until another branch switches it again.
    [Export] public LanguageData language;

    // The NPC's spoken paragraphs, typed in order; ui_accept reveals then
    // advances. Advancing past the last one fires its completeActions and then
    // shows the exitGroup's chooser (or closes if exitGroup is empty).
    [Export] public Array<ConversationLine> lines = new();

    // Name of the ConversationResponseGroup shown after the last paragraph.
    // Empty = the conversation ends after this branch with no chooser.
    [Export] public StringName exitGroup;

    // Marks this branch as the canonical introduction to its exitGroup.
    // The runtime resolves response visibility for that group using
    // THIS branch's lines + language, regardless of which branch
    // the player actually arrived from — so a loop-back path through
    // "tell_more" or "beard" still scores responses against the
    // greeting's text. Only one branch per group should set this; if
    // none does, the first branch whose exitGroup names the group is
    // used as an implicit fallback.
    [Export] public bool isPrimaryGroupEntry;

    // False = ui_cancel does nothing while this branch is showing — its lines
    // and then its chooser — so the player can only read it through. Set by the
    // dialogue file's `options` column (`undismissable`).
    [Export] public bool dismissable = true;

    // Whether a mob can say this as a standing line (Mob.Say). One has nobody to
    // answer it and no moment the player moves past it, so choices and line
    // actions have nowhere to happen. The one exception is `vocalize` on a
    // paragraph's start: it needs only the speaker.
    public bool CanBeSaid(out string why)
    {
        if (exitGroup != null && !exitGroup.IsEmpty)
        {
            why = $"it goes on to the choices '{exitGroup}'";
            return false;
        }
        bool hasText = false;
        foreach (ConversationLine line in lines ?? new())
        {
            if ((line?.completeActions?.Count ?? 0) > 0)
            {
                why = "a paragraph has 'on complete' actions";
                return false;
            }
            foreach (ConversationAction action in line?.startActions ?? new())
            {
                if (action is not VocalizeAction)
                {
                    why = "a paragraph has 'on start' actions other than vocalize";
                    return false;
                }
            }
            hasText |= line?.locKey != null && !line.locKey.IsEmpty;
        }
        why = hasText ? null : "it has no text";
        return hasText;
    }
}
