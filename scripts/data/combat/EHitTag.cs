using System;

// What a hit or a status effect IS — an OR mask on DamageData /
// ContinuousDamageData (a sword swing is Damage|Physical|Melee|Blunt), a single
// family on StatusEffectData, and the key a TagModifier resists or amplifies.
//
// On a hit, a tag scales the hit at its application sites (damage, armor bypass,
// armor chip, knockback). On a status effect, its FAMILY tag scales the BUILDUP
// feeding it; once landed it runs at full strength — its DoT is never resisted.
// Fire, Poison and Electrical are both, so one resistance covers the hit and the
// burning / poison / shock it causes. Dizzy, Sunlight and Bleeding are families only.
//
// Values are written into .tres as ints: APPEND-ONLY, never reassign a bit.
[Flags]
public enum EHitTag
{
	None = 0,

	// The universal "this damages" marker. Rides on every damaging hit, so a
	// modifier against it scales all direct damage.
	Damage = 1 << 0,
	Fire = 1 << 1,
	Blunt = 1 << 2,
	// Status family (buildup only) — kept at its original bit.
	Dizzy = 1 << 3,
	ArmorPenetration = 1 << 4,
	Electrical = 1 << 5,
	Ranged = 1 << 6,
	Melee = 1 << 7,
	Poison = 1 << 8,
	Magical = 1 << 9,
	Knockback = 1 << 10,
	// Ordinary matter-on-matter damage — a blade, a club, an arrow, a blast's
	// concussion. Exists so "physical" is something a hit can SAY rather than
	// something inferred from carrying no other type: absence can't be
	// resisted, required by a receiver, or validated. Orthogonal to
	// Melee/Ranged, which are delivery.
	Physical = 1 << 11,

	// Bits 12-14 are retired: Burning, Poisoned and Shocked are the Fire, Poison
	// and Electrical families.
	// Harm from direct sunlight — for monsters that burn in the sun (slimes,
	// vampires). Not Fire: a fire-resistant creature is not sun-proof.
	Sunlight = 1 << 15,
	// An open wound bleeding out (knife cuts).
	Bleeding = 1 << 16,
	// A blast — a bomb, an exploding barrel. Said outright because no other
	// combination identifies one: a bomb's Damage|Fire|Blunt|Knockback|Physical
	// is also a burning club. Bomb walls take extra damage from it.
	Explosive = 1 << 17,
}

public static class HitTags
{
	// Tags that scale a hit's healthDamage. Receivers AND this with hit.tags.
	// ArmorPenetration / Blunt / Knockback have their own application sites.
	public const EHitTag DamageScale =
		EHitTag.Damage
		| EHitTag.Fire
		| EHitTag.Magical
		| EHitTag.Poison
		| EHitTag.Electrical
		| EHitTag.Physical
		| EHitTag.Ranged
		| EHitTag.Melee
		| EHitTag.Explosive;

	// What a hit is MADE of, as opposed to delivery (Ranged / Melee), mechanic
	// (Blunt / ArmorPenetration / Knockback) or the universal Damage marker.
	// Every template that sets Damage must set at least one — ResourceCheck
	// enforces it, and Destructible.destroyedBy is authored against it.
	public const EHitTag DamageTypes =
		EHitTag.Physical
		| EHitTag.Fire
		| EHitTag.Electrical
		| EHitTag.Poison
		| EHitTag.Magical;

	// The only tags a StatusEffectData may carry — ResourceCheck enforces it.
	public const EHitTag StatusFamilies =
		EHitTag.Dizzy
		| EHitTag.Fire        // burning
		| EHitTag.Poison      // poison AND food poisoning
		| EHitTag.Electrical  // shocked
		| EHitTag.Sunlight
		| EHitTag.Bleeding;

	// The mechanic tag that switches a damage template's field on — the field
	// is ignored (and hidden in the inspector) on a hit without it. Keyed by
	// field name, shared by DamageData and ContinuousDamageData.
	public static EHitTag MechanicFieldTag(string fieldName)
	{
		return fieldName switch
		{
			nameof(DamageData.blunt) => EHitTag.Blunt,
			nameof(DamageData.armorPenetration) => EHitTag.ArmorPenetration,
			nameof(DamageData.knockbackDistance) or nameof(DamageData.knockbackTime) => EHitTag.Knockback,
			_ => EHitTag.None,
		};
	}
}
