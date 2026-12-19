using Godot;

// Restores one of the player's survival meters (Player.RestoreNeed) — a well's
// drink, which also refills every water flask, or a cooked meal, which clears
// hunger completely. Food that takes away only some hunger uses
// ConsumableData.satiation instead.
// [Tool]: in the item closure (ItemEvent → ItemData) — see
// the [Tool]-parent rule in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class RestoreNeedsEffect : ItemEffect
{
	[Export] public ENeed need = ENeed.Thirst;

	// Stages of deprivation taken away, unless restoresFully clears it all.
	[Export(PropertyHint.Range, "0,3,0.05,or_greater")] public float amount = 1f;
	[Export] public bool restoresFully;

	// Thirst only: also fill every carried water flask (a well).
	[Export] public bool refillsWaterFlasks;

	// Whether drinking `effects` takes away thirst — a well, a waterfall's pool.
	public static bool QuenchesThirst(ItemEffect[] effects)
	{
		if (effects == null)
		{
			return false;
		}
		foreach (ItemEffect effect in effects)
		{
			if (effect is RestoreNeedsEffect { need: ENeed.Thirst })
			{
				return true;
			}
		}
		return false;
	}

	public override void Apply(IActionActor actor, in ActionContext context)
	{
		if (actor is Player player)
		{
			if (restoresFully)
			{
				player.RestoreNeedFully(need);
			}
			else
			{
				player.RestoreNeed(need, amount);
			}
			if (refillsWaterFlasks && need == ENeed.Thirst)
			{
				player.RefillWaterFlasks();
			}
		}
	}
}
