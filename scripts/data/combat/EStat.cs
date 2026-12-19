// A character stat — one value an actor composes on demand from every
// modifier source (inherent data, class, equipped armor, active status
// effects) via ComposeStat. A plain enum, not flags: a stat is never part of a
// mask. What a hit or an effect IS lives on EHitTag instead.
//
// Composition op is intrinsic to the stat (StatModifierUtil.IsAdditive).
//
// Values are written into .tres as ints, so they are explicit and APPEND-ONLY:
// renumbering one silently re-points every authored StatModifier.
public enum EStat
{
	None = 0,
	OutgoingDamage = 1,       // multiplicative — attacker-side damage scale
	MoveSpeed = 2,            // multiplicative — walking, running, swimming and flying. Never the dash: an impairment that should hamper the dash too is Slowed
	AnimSpeed = 3,            // multiplicative
	Vision = 4,               // multiplicative — scale on the player's visual perception signal (how fast sighted targets fill, and how faint a one still registers). Never the range. Player only
	Hearing = 5,              // multiplicative — scale on the player's hearing perception signal, as Vision. Never the audible distance. Player only
	Noise = 6,                // multiplicative
	Scent = 7,                // multiplicative
	FootprintAlpha = 8,       // multiplicative
	FootprintDuration = 9,    // multiplicative
	Camouflage = 10,          // additive (sense offset)
	MaxStamina = 11,          // additive (flat stamina bonus)
	ColdResist = 12,          // additive (temperature threshold shift)
	HeatResist = 13,          // additive (temperature threshold shift)
	WetnessDryRate = 14,      // multiplicative (drying speed; <1 slows, >1 accelerates)
	NightVision = 15,         // multiplicative (low-light gain; value-1 = relief, e.g. 1.85 = 0.85 relief = light reads ~6.7x brighter; total darkness stays dark)
	MaxHealth = 16,           // additive (flat health bonus)
	MaxArmor = 17,            // additive (flat armor bonus)
	FortitudeResistance = 18, // multiplicative — scale on EVERY combat buildup (<1 = resistant); PlayerState.fortitude folds in here too
	OilCost = 19,             // multiplicative — scale on lantern oil an action tier spends (ItemAction.oilCost)
	DashDistance = 20,        // multiplicative — scale on the dash's travel (not weapon lunges)
	DurabilityWear = 21,      // multiplicative — scale on the durability a piece of gear spends per use (<1 = sturdier). Read off the ITEM's own composed mods (GearState.ComposeWearMultiplier), never the wearer's
	HungerDrainRate = 22,     // multiplicative — scale on how fast the hunger meter empties (Cold sets it)
	ThirstDrainRate = 23,     // multiplicative — scale on how fast the thirst meter empties (Hot sets it)
	FatigueDrainRate = 24,    // multiplicative — scale on how fast the fatigue meter empties
	MaxArmorMultiplier = 25,  // multiplicative — scale on a piece of armor's own armor points. Read off the ITEM's own composed mods (ArmorState.ComposeMaxArmor), never the wearer's
	RainSoak = 26,            // multiplicative — 1 - rain resistance of a garment and its wearer (0.5 = only rain past halfway from lightest to heaviest wets them, 0 = none does). Water soaks regardless
	FeltTemperature = 27,     // additive (°F added to the temperature the body drifts toward; Wet is negative). Unlike Cold/HeatResist it moves the body, not the threshold, so it takes effect at temperatureAcclimationSpeed
	// Additive offsets on a party member's character sheet (PlayerState): each is
	// added to the member's own attribute before that attribute is used, on its
	// scale (0.1 = ten points). Stamina's sheet value is MaxStamina's base, so it
	// takes MaxStamina instead of a stat of its own.
	AttributeHealth = 28,
	AttributeStrength = 29,
	AttributePerception = 30,
	AttributeStealth = 31,
	AttributeFortitude = 32,
	CookedSatiation = 33,     // multiplicative — how long a meal this character cooks keeps its eaters satiated (1.5 = half as long again). Unwired: nothing reads it since meals became items
	CraftTime = 34,           // multiplicative — scale on the hours a station job this character queues takes (<1 = faster). Read off the maker when queued
	SleepHealRate = 35,       // multiplicative — scale on what sleeping heals this character (Player.SleepHealMultiplier)
	AttributeSpeed = 36,      // additive sheet offset, like the Attribute* rows above
	Slowed = 37,              // multiplicative — an impairment on movement AND the dash (webs, caltrops, a root at 0). Clamped to at most 1 where read, so it can only slow
	// Whole slots added to what the player carries (negative takes them away),
	// on top of PlayerData.beltCapacity / backpackCapacity. See Inventory.ApplyCapacity.
	BeltSlots = 38,           // additive. Player only
	BackpackSlots = 39,       // additive. Player only
}
