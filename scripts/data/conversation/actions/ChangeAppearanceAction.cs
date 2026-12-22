using Godot;

// The player restyles the character they are controlling — body type, skin
// tone, hair colour, hair style — on the appearance screen, and the
// conversation waits (ConversationRunner.Hold) until it closes, so the
// next line follows the change. The look is the member's (PlayerState) and is
// saved with the party.
[GlobalClass]
public partial class ChangeAppearanceAction : ConversationAction
{
	public override void Execute(ConversationContext ctx)
	{
		Player player = ctx.player;
		AppearanceScreen screen = GameClient.Current?.appearanceScreen;
		if (player?.Member == null || screen == null)
		{
			GD.PushError("ChangeAppearanceAction: no controlled party member or no appearance screen");
			return;
		}
		ConversationRunner runner = ctx.runner;
		runner?.Hold();
		screen.Open(player, () => runner?.Release());
	}
}
