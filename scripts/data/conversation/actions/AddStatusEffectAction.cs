using Godot;

// Puts a status effect on the player being spoken to — the sheet's
// `add_status:<name>` cell. A trait (category Trait, Persistent) given this way
// is part of the member from then on: it is saved with the member's other
// acquired effects and no rest clears it.
//
// Re-applying an effect already held stacks or refreshes it per its own
// maxStack, like any other source; a trait (maxStack 1) is not doubled.
[GlobalClass]
public partial class AddStatusEffectAction : ConversationAction
{
	[Export] public StatusEffectData effect;

	public override void Execute(ConversationContext ctx)
	{
		if (effect == null)
		{
			GD.PushError("AddStatusEffectAction: no effect set.");
			return;
		}
		ctx.player?.AddStatusEffect(effect);
	}
}
