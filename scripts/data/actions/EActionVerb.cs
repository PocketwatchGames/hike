// Names a player action. Selection layer (input mapping, charge tier, hold-menu)
// resolves the verb; the runner then runs the profile authored for that verb.
// Mostly diagnostic at runtime — by the time an action is in flight, the
// profile fully describes the behavior. Names appear in saved data and combat
// logs, so be specific (Light/Heavy/Use/Open/Break/Lockpick) rather than
// generic (Primary/Secondary).
public enum EActionVerb
{
	Use,
	// NPC conversation — the interactive's Complete spawns a chatter HUD
	// bubble anchored to the speaker. Authored as an InteractiveAction with
	// verb=Talk on a friendly mob's _interactiveActions array.
	Talk,
	// Open the cooking screen at a standalone station (a lit Cookpot) — the
	// default on an empty pot, the hold-menu alternate on a full one. Cooking
	// at a campfire is the camp screen's Cook tab instead (see Camp).
	Cook,
	// Ignite an unlit fire / torch / campfire — the interactive's Complete
	// flips the active state on and runs the on-fx.
	Light,
	// Extinguish a lit fire / torch / campfire — the secondary action on a
	// lit campfire so the player can re-cool the station without cycling
	// through the cooking screen.
	Douse,
	// Open the merchant screen in trade mode — present on every friendly
	// NPC (any mob authored with Talk) as a second interactive verb. The
	// trade mode shows the merchant-inventory and get-side panels so the
	// player can trade or gift items.
	GiveItem,
	// Open the merchant screen in two-way trade mode — replaces GiveItem
	// on mobs whose MobSimState.WillTrade is true. The merchant-inventory
	// and get-side panels stay visible so the player can stage a swap; the
	// commit button still falls back to a gift when nothing is requested
	// from the merchant's side.
	Trade,
	// Climb a ClimbableTree — the interactive's Complete lifts the player into
	// the bird's-eye overlook, hides the model, and conceals them from mobs
	// until they take damage or end the overlook.
	Climb,
	// Board a rideable vehicle (boat, future mounts) — the interactive's
	// Complete parents the player onto the vehicle and suspends on-foot
	// locomotion (see RideableVehicle / Player.Mount).
	Mount,
	// Interact with a camp — opens the camp screen. Authored on campfire
	// interactives.
	Camp,
	// Retired: digging is the belted shovel's Use timeline (EItemEventType.Dig),
	// not an interaction. Kept so the members after it keep their stored ints.
	Dig,
	// Search a body placed dead that still carries something (Mob.SearchBody):
	// its carried loot spills out as ordinary pickups.
	Search,
	// Eat the meal in a Cookpot (MealData.Eat). Eating never empties the pot.
	Eat,
	// Open the crafting screen at a lit CraftingStation.
	Craft,
}
