using Godot;

// Base class for conversation predicates. Subclass this and override Evaluate
// to add new authoring rules, with a CommandRegistry descriptor saying how the
// rule is written and read. Each
// subclass should be a [GlobalClass] so it surfaces in the editor's resource
// picker for ConversationEntry.condition and ConversationResponse.condition.
//
// A null condition slot is treated as "always true" by the runtime — only
// instantiate a subclass when you actually want to gate something.
[GlobalClass]
public partial class ConversationCondition : Resource
{
    // What this file tests, in plain English, for the dialogue editor's pickers
    // and previews. Empty: its class's own wording is shown.
    [Export(PropertyHint.MultilineText)] public string description = "";

    // Reads only `world`, so the dialogue editor's preview can ask it of simulated
    // state as the game asks it of the real one.
    public virtual bool Evaluate(IConversationWorld world)
    {
        GD.PushError($"ConversationCondition subclass '{GetType().Name}' did not override Evaluate");
        return false;
    }
}
