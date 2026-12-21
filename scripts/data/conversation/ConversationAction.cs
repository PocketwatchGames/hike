using Godot;

// Side effect fired at a transition point in a conversation:
//   ConversationEntry.actions               — when the entry opens the conversation
//   ConversationLine.startActions           — as a paragraph starts typing
//   ConversationLine.completeActions        — when the player advances past it
//   ConversationResponse.startActions       — when the response is offered
//   ConversationResponse.completeActions    — when the player picks it
//
// Subclass this, override Execute and add a CommandRegistry descriptor to author
// a new action type; the descriptor says whether it needs a speaker, closes the
// conversation and so on. Each subclass should be a [GlobalClass] so it surfaces
// in the editor's resource picker for every slot.
//
// Actions fire in array order, BEFORE the destination / chooser is built —
// so an OpenShop action that closes the conversation will suppress the
// unread branch or chooser entirely.
//
// An action that needs the player before the conversation goes on calls
// ctx.controller.Hold() and Release() once answered (NamePlayerAction); what
// follows the actions waits for it.
//
// The runtime calls Execute once per traversal; idempotency /
// repeat-suppression is the subclass's responsibility.
[GlobalClass]
public partial class ConversationAction : Resource
{
    // What this file does, in plain English, for the dialogue editor's pickers
    // and previews. Empty: its class's own wording is shown.
    [Export(PropertyHint.MultilineText)] public string description = "";

    public virtual void Execute(ConversationContext ctx)
    {
        GD.PushError($"ConversationAction subclass '{GetType().Name}' did not override Execute");
    }
}
