using Godot;

// Where a weapon mod's name affix sits relative to the item's base noun when
// WeaponNameGenerator composes the full name. Prefix → before ("Fragile bomb");
// Suffix → after ("bow of Lightning"). The exact word order / connector for each
// slot is a per-language loc template (weapon_name_prefix / weapon_name_suffix),
// so this enum only picks the slot — the template handles grammar.
public enum EAffixPosition
{
	Prefix = 0,
	Suffix = 1,
}

// Which attack contexts fire a weapon mod's onAttackEvent. A bitmask so a mod
// can do both. OnSwing fires once per attack (even a whiff); OnHit fires once
// per attack that lands on a creature. Wire values are stable: append new bits.
[System.Flags]
public enum EWeaponModAttackTrigger
{
	None = 0,
	OnSwing = 1 << 0,
	OnHit = 1 << 1,
}

// Weapon-modifier payload — the on-attack effects/modifiers a weapon mod adds, meaningful
// only on a WeaponState (see ItemDescriptor / LootSpawnEntry). The player's modded weapons
// and elite mobs carry these the same way: a mob wields real WeaponData weapons
// (Mob.GetWeapon) and the elite mob-mod composes its signature (e.g. Lightning) onto every
// one, so the payload always fires through a weapon, never as a body status effect.
// New weapon-mod fields go here, not on StatusEffectData; group co-dependent ones into a
// nested sub-resource and independent ones with an [ExportGroup].
// [Tool] so the editor can instantiate it as its real type when its [Tool] parent
// StatusEffectData binds the weaponMod property — otherwise the editor loads it as a
// base Resource and the parent's typed setter throws / leaves the field empty.
[Tool]
[GlobalClass]
public partial class WeaponModData : Resource
{
	// Weapon delivery methods this mod is allowed to attach to. None (default) =
	// no restriction, applies to any weapon — the right default for mods that act
	// on any landed hit (Vampiric, Flaming, Knockback). Set it only for a
	// delivery-specific mod: Charged Pierce → Shot, Fragile → Shot | Thrown. A mod
	// attaches when this is None or shares any bit with the weapon's
	// WeaponData.delivery (see ItemDescriptor.ApplyTo).
	[ExportGroup("Compatibility")]
	[Export] public EWeaponDelivery requiredDelivery = EWeaponDelivery.None;

	// Acts only on a charged attack — a tier the attacker had to hold to reach
	// (its start time on the charge timeline is past 0: a bow's Snipe, not its
	// Quickshot). Applies to every field on this mod.
	[Export] public bool chargedOnly = false;

	// Projectiles carrying an impactEvent shatter on first contact instead of bouncing
	// out their fuse. The "Fragile" mod.
	[ExportGroup("Projectile")]
	[Export] public bool projectilesDetonateOnContact = false;

	// Creatures a shot passes through (damaging each) before stopping, composed as a max
	// against the event's base and other mods. The "Charged Pierce" mod. 0 = no change.
	[Export] public int projectilePierceCount = 0;

	// Fraction of the health damage each landed attack deals that is returned to the
	// attacker as healing (lifesteal). The "Vampiric" mod. 0 = no lifesteal.
	[ExportGroup("Lifesteal")]
	[Export(PropertyHint.Range, "0,1,0.01")] public float vampiric = 0f;

	// Flat stamina units refunded to the attacker on each landed hit (1 unit =
	// 1 dash), independent of the damage dealt. The "ranged" stamina-recharge
	// upgrade. Player-only — mobs have no stamina pool, so their RestoreStamina
	// is a no-op. 0 = none.
	[Export(PropertyHint.Range, "0,2,0.1,or_greater")] public float staminaOnHit = 0f;

	// Effects every landed attack adds to the struck target, on top of whatever
	// the weapon's own DamageData.buildups author. Each entry either feeds a
	// buildup meter or applies immediately (StatusEffectBuildup.applyImmediately)
	// — a Flaming mod's Burning applies immediately, a Venomous mob mod feeds
	// Poison buildup so several hits accrue before it procs. Folded into the
	// outgoing hit by ResolveHit / the projectile path like DamageData.buildups.
	[ExportGroup("On-Hit Effects")]
	[Export] public Godot.Collections.Array<StatusEffectBuildup> onHitBuildups;

	// Extra knockback every landed attack imparts, on top of the weapon's own
	// DamageData. The "Knockback" mod. Added (summed across reaching mods) to the
	// outgoing hit's knockbackDistance; the hit direction is the attacker's facing
	// (set by ResolveHit / the projectile's flight), so the shove goes the right way.
	[ExportGroup("Knockback")]
	[Export(PropertyHint.Range, "0,20,0.5,or_greater")] public float knockbackBonus = 0f;

	// Extra stagger/lockout seconds added alongside knockbackBonus. 0 = shove the
	// target without lengthening its knockback lockout window.
	[Export(PropertyHint.Range, "0,2,0.05,or_greater")] public float knockbackTimeBonus = 0f;

	// Multiplier on the weapon's reach: a melee swing's length (ItemEvent.range)
	// and a hitscan / projectile's range, on top of the tier's chargedRangeScale.
	// Multiplied across reaching mods. 1 = no change.
	[ExportGroup("Reach & Speed")]
	[Export(PropertyHint.Range, "0.25,3,0.05")] public float rangeScale = 1f;

	// Multiplier on the speed of the weapon's whole action timeline — charge, swing,
	// events, animation and recovery. Multiplied across reaching mods. 1 = no change.
	[Export(PropertyHint.Range, "0.25,3,0.05")] public float attackSpeed = 1f;

	// Extra blunt added to every landed hit (armor chip = healthDamage * (1 +
	// blunt); see DamageData.blunt), which also tags the hit Blunt so blunt
	// resistance applies. Summed across reaching mods. 0 = none.
	[ExportGroup("Blunt")]
	[Export(PropertyHint.Range, "0,3,0.05,or_greater")] public float bluntBonus = 0f;

	// On each landed attack, arc lightning between nearby enemies from the impact
	// point. The "Shocking" weapon mod (player) and the elite "Lightning" signature
	// (composed onto a mob's natural weapon) both ride this. Null = none. See
	// ChainLightningData.
	[ExportGroup("Chain Lightning")]
	[Export] public ChainLightningData chainLightning;

	// Looping Fx attached to the weapon model while this mod is on the wielded
	// weapon — a Flaming sword's flame, a glowing enchant aura. Pushed onto the
	// in-hand HeldWeapon scene (parented to its idleFxAnchor) whenever the weapon
	// is drawn; it fades out when the weapon is swapped away. Author it as a loop
	// Fx (_loop = true) so it sustains. Null = no held-weapon fx. Not charge-
	// scoped — the idle visual rides the weapon at rest, independent of tier.
	[ExportGroup("Visual Fx")]
	[Export] public PackedScene idleFx;

	// Looping Fx attached to every projectile this weapon fires while the mod
	// reaches the firing charge tier — a Flaming bow's flaming arrows. Rides the
	// projectile and fades at impact, exactly like the event's own
	// projectileLoopEffect (layered on top of it). Null = no projectile fx.
	[Export] public PackedScene projectileFx;

	// An extra projectile this mod launches off the wielding actor on an attack,
	// independent of the weapon's own delivery — e.g. a "Seeking" sword that
	// flings homing missiles on each swing. Authored as an ItemEvent with the
	// Projectile flag set (so projectileScene etc. are editable); the Melee /
	// Hitscan handlers dispatch it through the normal DoProjectile path, so it
	// reuses spread / aim / damage-profile resolution and inherits this weapon's
	// other mods (the missiles fly with the sword's Flaming/Vampiric enchant).
	// Its damage resolves against the wielding weapon's damageProfiles via the
	// event's damageProfileKey. Null = no on-attack projectile.
	[ExportGroup("On-Attack Projectile")]
	[Export] public ItemEvent onAttackEvent;
	// Intrinsic damage for onAttackEvent's projectiles, used when this mod rides
	// a BODY status effect (a Fairy boon) instead of a weapon — there's no
	// wielding-weapon damageProfiles dict to resolve the event's damageProfileKey
	// against, so the missiles carry their own damage. Null = resolve from the
	// firing weapon as usual (the weapon-composed Seeking mod path).
	[Export] public DamageData projectileDamage;
	// Which attack contexts fire onAttackEvent (see EWeaponModAttackTrigger).
	// OnSwing fires on every attack; OnHit only when the attack connects with a
	// creature; combine for both. Ignored when onAttackEvent is null.
	[Export, CompactFlags] public EWeaponModAttackTrigger onAttackTrigger = EWeaponModAttackTrigger.OnSwing;

	// Which equipped weapon slot's attacks fire onAttackEvent — WeaponLeft (the
	// melee slot) or WeaponRight (the ranged slot) — so a Fairy boon can augment
	// only melee-slot weapons or only ranged-slot weapons, regardless of which
	// weapon occupies the slot. Only consulted when this mod rides a BODY status
	// effect (a boon), where it must distinguish slots across every weapon; a
	// weapon-composed mod (the Seeking sword) ignores it, scoped already by living
	// on one weapon. None = any slot. Default WeaponLeft. Ignored when
	// onAttackEvent is null.
	[Export] public EInventorySlot onAttackSlot = EInventorySlot.WeaponLeft;

	// Fired at the corpse of each creature a hit from this weapon kills — the
	// "Explosive Corpse" mod drops a fused bomb there. Dispatched at a point
	// (ItemEventHandlers.DispatchAtPosition), so a Projectile event launches
	// straight up at projectileSpeed from the corpse; its damage scales with the
	// killing weapon's level. Whatever it spawns carries no on-kill payload of its
	// own, so kills it makes never chain. Null = none.
	[ExportGroup("On Kill")]
	[Export] public ItemEvent onKillEvent;

	// Whether this mod changes an attack at all. An item quality (Brittle) carries an
	// otherwise empty mod just to name the piece.
	public bool ChangesAttacks => projectilesDetonateOnContact
		|| projectilePierceCount != 0
		|| vampiric != 0f
		|| staminaOnHit != 0f
		|| onHitBuildups is { Count: > 0 }
		|| knockbackBonus != 0f
		|| knockbackTimeBonus != 0f
		|| rangeScale != 1f
		|| attackSpeed != 1f
		|| bluntBonus != 0f
		|| chainLightning != null
		|| onAttackEvent != null
		|| onKillEvent != null;

	// ============================ Naming ============================
	// How this mod names the weapons it's attached to (see WeaponNameGenerator).

	// Surface word/phrase the mod injects into the composed name. Empty falls back
	// to the owning effect's displayName, so a plain adjective mod (Fragile) names
	// the weapon with no extra authoring. Set it explicitly when the name word
	// differs from the effect's UI name — e.g. a suffix "of Lightning" whose
	// effect displayName is just "Lightning".
	[ExportGroup("Naming")]
	[Export] public StringName affix = "";

	// Whether the affix reads before the noun ("Fragile bomb") or after it
	// ("bow of Lightning").
	[Export] public EAffixPosition affixPosition = EAffixPosition.Prefix;
}

// The firing charge tier a weapon-mod read is scoped to: its index in the weapon's
// action profile (what a composed mod's SpecificCharge scope matches) and whether
// the attacker had to hold to reach it (what WeaponModData.chargedOnly matches).
public readonly struct WeaponModTier
{
	public readonly int index;
	public readonly bool charged;

	// No resolvable tier: matches only AllAttacks-scoped, non-chargedOnly mods.
	public static readonly WeaponModTier None = new WeaponModTier(-1, false);

	public WeaponModTier(int index, bool charged)
	{
		this.index = index;
		this.charged = charged;
	}

	// `tier` is compared by reference against the weapon's own profile entries.
	public static WeaponModTier Of(WeaponState weapon, ItemAction tier)
	{
		ItemActionProfile profile = weapon?.data?.actionProfile;
		Godot.Collections.Array<ItemAction> tiers = profile?.chargedActions;
		if (tiers == null || tier == null)
		{
			return None;
		}
		int count = tiers.Count;
		for (int i = 0; i < count; i++)
		{
			if (tiers[i] == tier)
			{
				return new WeaponModTier(i, ItemActionProfile.GetTierStartTime(profile, i, tier.comboIndex) > 0f);
			}
		}
		return None;
	}
}
