using Godot;

// Sends the party home to where they last slept, banks what they learned as a
// sleep would, and passes the night (healing nothing). The Ruby Rosaries' payload. See GameClient.ReturnHome.
// [Tool]: in the item closure (ItemEvent → ItemData) — see
// the [Tool]-parent rule in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class ReturnHomeEffect : ItemEffect
{
	public override void Apply(IActionActor actor, in ActionContext context)
	{
		if (actor is not Player)
		{
			return;
		}
		GameClient.Current?.ReturnHome();
	}
}
