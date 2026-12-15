using Godot;

// Runtime payload passed to HurtBox.Hit. Senders (weapons, traps, damage
// zones, anything else that deals damage) build this from a DamageData
// template plus runtime context (attacker, hit direction). Receivers read
// the fields they care about — health damage routes through armor, status
// effects are appended to the receiver's _statusEffects, etc.
//
// Conditional behavior (crit when target is dizzy, extra knockback on the
// hit that lands dizzy, etc.) is layered via ApplyTrigger: the receiver
// calls it with the trigger that just became true and every matching
// DamageDataModifier from `modifiers` folds onto the live fields here.
// OnDizzy specifically fires when a buildup contribution for a
// StatusEffectData with applyTrigger=OnDizzy (i.e. Dizzy) crosses its
// threshold.
public struct HitInfo
{
	public Node source;
	// Type tags carried from the source template (DamageData.tags /
	// ContinuousDamageData.tags). Receivers fold their TagModifier
	// entries against this mask at multiple gameplay sites — damage scale,
	// armor-penetration-chance, armor chip, knockback magnitude — when applying.
	public EHitTag tags;
	// The template's authored death cause (None = derive from tags).
	public EDeathCause deathCause;
	public float healthDamage;
	// Non-null when the source template is an environmental hazard — the profile
	// whose bands decide this hit's damage, its buildup proc rate, and the DoT of
	// any status it applies, all against the receiver's max health. Receivers fold
	// the damage band via ApplyHazardScaling before their resistance pass and carry
	// the reference into the status path. See DamageData.hazardProfile.
	public HazardProfileData hazardProfile;
	// Physics delta this hit's healthDamage was pre-scaled by, for continuous
	// (per-frame) hits; 0 on discrete hits. A hazard band resolves a per-SECOND
	// rate, so ApplyHazardScaling multiplies by this to land a one-frame chunk.
	public float continuousDeltaSeconds;
	// Multiplier converting healthDamage into aggro on the receiver (and, for a
	// player receiver, relayed to their companion). Sourced from the DamageData
	// template; the continuous-damage path defaults it to 1 so DoT zones still
	// build threat. See DamageData.aggroMultiplier / AggroTracker.
	public float aggroMultiplier;
	public float hitstun;
	// Knockback magnitude (m/s of velocity change) and lockout window;
	// sourced from the DamageData template. The receiver multiplies this
	// by `hitDirection.Normalized()` at apply time, so the sender's
	// hitDirection decides where the push goes and the data decides how
	// strong.
	public float knockbackDistance;
	public float knockbackTime;
	// Chance (0..1) that this hit bypasses the receiver's armor pool and
	// lands directly on health. See DamageData.armorPenetration.
	public float armorPenetration;
	// Anti-armor multiplier on the healthDamage chip — receivers compute
	// armor chip as `healthDamage * (1 + blunt)`. See DamageData.blunt.
	public float blunt;
	// Random sample in [0,1) drawn once at construction. Receivers compare
	// it against the final `armorPenetration` (after modifiers fold) via
	// `ArmorPenetrated` instead of re-rolling, so HurtBox.QueryHit and
	// HurtBox.Hit always agree on whether the same swing penetrated armor.
	public float armorPenetrationRoll;
	// Random sample in [0,1) for the crit decision. Same pattern as armorPenetrationRoll
	// — drawn once at construction so the attacker's QueryHit
	// prediction and the receiver's Hit-time ResolveTriggers agree on whether this
	// swing crits even though crit is now probabilistic (driven by the
	// receiver's `Vulnerable` score).
	public float critRoll;
	// Random sample in [0,1) for the knockback-resistance decision, drawn once so
	// QueryHit and Hit agree. See KnockbackResisted.
	public float knockbackRoll;
	// Attack-side base crit chance carried from DamageData.critChance; the
	// receiver composes it with its Vulnerable score before comparing critRoll
	// (Mob.IsCritEligible). Continuous (per-frame DoT) hits leave it 0 — they
	// carry no modifiers, so a crit could never fold anything.
	public float critChance;
	// Fraction of healthDamage that bypasses armor and lands directly on
	// health, with the remainder routed through armor chip. Set by the
	// continuous-damage path (ContinuousDamageData.armorPenetration) — spreads
	// armor bypass across time instead of rolling per hit. 0 = use the
	// discrete `ArmorPenetrated` path; > 0 = continuous-style split. Discrete
	// hits leave this at 0.
	public float armorBypassFraction;
	// Per-hit effect contributions sourced from DamageData.buildups /
	// ContinuousDamageData.buildups (plus modifier / weapon-mod folds). Receivers
	// apply each entry immediately or fold it into the per-effect buildup meter
	// per StatusEffectBuildup.applyImmediately; the meter, decay timing, and apply
	// trigger live on the StatusEffectData itself. Continuous-damage hits pre-
	// scale `amount` by delta so the rate authored on ContinuousDamageData.buildups
	// is integrated correctly when applied as a one-frame chunk.
	public Godot.Collections.Array<StatusEffectBuildup> buildups;
	// Scalar applied to every buildup entry's `amount` at apply time. Discrete
	// hits leave this at 1; the continuous-damage constructor sets it to the
	// physics delta so a per-second buildup rate authored on
	// ContinuousDamageData.buildups integrates correctly without forcing the
	// receiver to learn about frame timing. The buildups array itself is a
	// direct reference to the authored resource list (never mutated), so the
	// multiplier is the only allocation-free way to convey scaling.
	public float buildupAmountMultiplier;
	// Magnitude scalar the receiver stamps onto any status effect this hit applies
	// (StatusEffectState.potency) — the attacker's OutgoingLevelScale, so a leveled
	// weapon/mob's poison/burn TICKS harder as ONE stack rather than piling more
	// stacks. Distinct from buildupAmountMultiplier: that governs how much METER a
	// hit deposits (proc rate, deliberately level-independent now); this governs how
	// hard the resulting DoT hits. 1 = base authored numbers.
	public float potency;
	// Direction the receiver should be pushed along on a non-zero knockback
	// hit. Set by the sender at hit time — melee/hitscan use the attacker's
	// forward, traps use whatever direction the trap implies (spike → up),
	// static damage zones leave it zero so no knockback applies. Receivers
	// normalize and strip Y before scaling.
	public Vector3 hitDirection;
	// Which way the receiver is SHOVED, when that differs from the strike's own
	// travel — a harpoon drags its catch back up the line. Null = along
	// hitDirection. Kept apart because hitDirection also aims the blood spray and a
	// stuck arrow, which must still follow the strike.
	public Vector3? knockbackDirection;
	public Vector3 KnockbackDirection => knockbackDirection ?? hitDirection;
	// World point where the hit met the receiver's body. Set by senders that
	// strike a place on the body (melee, hitscan, projectiles); null for hits
	// that land on the whole body (zones, traps), which receivers answer from
	// their hurtbox center. Drives where the receiver bleeds.
	public Vector3? hitPoint;
	// Optional conditional override layers carried from the DamageData
	// template. Receivers fold matching entries onto the fields above via
	// ApplyTrigger when they detect the corresponding condition. Null on
	// templates that don't author any modifiers.
	public Godot.Collections.Array<DamageDataModifier> modifiers;
	// Marks this hit as a per-frame damage tick (DamageZone with a fast
	// tickInterval, future per-frame burn etc.). Receivers route DoT hits
	// into a per-second accumulator instead of spawning a floating HUD
	// number every frame.
	public bool dot;
	// Whether this hit may damage hurtboxes allied with the attacker. Sourced
	// from DamageData.friendlyFire (overridden by hazard-level policy on a
	// DamageZone). Receivers read it off the payload via HurtBox.CanHit — true
	// bypasses the team filter so the hit lands on everyone. Continuous-damage
	// hits leave it false unless the sender overrides it.
	public bool friendlyFire;
	// Faction of whoever launched this hit. Set by the sender (melee/hitscan
	// from the actor's team, projectiles from the firer's, DamageZone from the
	// hazard's). Receivers consult it in their HurtBox.CanHit gate — the hit's
	// own carried context is what lets a receiver decide by team without the
	// attacker walking the receiver's tree. Defaults to Hostile when a sender
	// doesn't set it (only matters for senders that actually gate).
	public ETeam attackerTeam;
	// Crit / backstab bonuses that actually applied to this hit (ApplyCrit /
	// ApplyBackstab). Populated receiver-side (Mob.ResolveTriggers) so a receiver
	// can classify its floating HUD number as CRIT! / BACKSTAB! without
	// recomputing the decision. A ranged backstab with no authored bonus leaves
	// Backstab clear — the flag reflects an applied result, not mere geometry.
	// OnDizzy has no HUD-text counterpart so isn't recorded.
	public EDamageTriggerFlags triggers;
	// The striking weapon's runes. Resolved by the RECEIVER (Mob.ApplyResistance)
	// because only it knows its species — a shot is fired before its target is.
	public RuneInscription runes;
	// Copy-on-first-write guard for `buildups` — the first AddBuildups fold
	// clones the authored list before appending so the template is never mutated.
	private bool _buildupsOwned;

	public HitInfo(DamageData template, Node source, Vector3 hitDirection = default, ETeam attackerTeam = ETeam.Hostile)
	{
		this.source = source;
		this.hitDirection = hitDirection;
		knockbackDirection = null;
		this.attackerTeam = attackerTeam;
		_buildupsOwned = false;
		triggers = EDamageTriggerFlags.None;
		// Roll armor penetration + crit once up-front so the prediction and the
		// apply see the same outcome even though modifiers may shift the
		// underlying fields between them.
		armorPenetrationRoll = GD.Randf();
		critRoll = GD.Randf();
		armorBypassFraction = 0f;
		if (template != null)
		{
			tags = template.tags;
			deathCause = template.deathCause;
			// Roll the authored ±variance here, once per hit — downstream readers
			// (prediction, armor chip, aggro) all see the same varied value.
			healthDamage = template.healthDamage * (1f + template.damageVariance * (GD.Randf() * 2f - 1f));
			hazardProfile = template.hazardProfile;
			continuousDeltaSeconds = 0f;
			aggroMultiplier = template.aggroMultiplier;
			hitstun = template.hitstun;
			// A mechanic field counts only when its tag switches it on.
			bool knocks = (tags & EHitTag.Knockback) != 0;
			knockbackDistance = knocks ? template.knockbackDistance : 0f;
			knockbackTime = knocks ? template.knockbackTime : 0f;
			armorPenetration = (tags & EHitTag.ArmorPenetration) != 0 ? template.armorPenetration : 0f;
			critChance = template.critChance;
			blunt = (tags & EHitTag.Blunt) != 0 ? template.blunt : 0f;
			buildups = template.buildups;
			modifiers = template.modifiers;
			dot = template.dot;
			friendlyFire = template.friendlyFire;
		}
		else
		{
			tags = EHitTag.None;
			deathCause = EDeathCause.None;
			healthDamage = 0f;
			hazardProfile = null;
			continuousDeltaSeconds = 0f;
			aggroMultiplier = 1f;
			hitstun = 0f;
			knockbackDistance = 0f;
			knockbackTime = 0f;
			armorPenetration = 0f;
			critChance = 0f;
			blunt = 0f;
			buildups = null;
			modifiers = null;
			dot = false;
			friendlyFire = false;
		}
		buildupAmountMultiplier = 1f;
		potency = 1f;
	}

	// Continuous-damage constructor. Pre-scales healthDamage by `delta` so the
	// receiver's discrete apply path lands a one-frame chunk; sets
	// `armorBypassFraction` from the template's fractional armorPenetration; flags
	// `dot = true` so the HUD rollup kicks in. Buildups pass through unscaled
	// — `buildupAmountMultiplier` is set to `delta` so the receiver scales
	// per-second rates correctly at apply time without mutating the authored
	// list. No modifiers or status effects — continuous damage authors its
	// status cadence through interval entries on the same DamageZone.
	public HitInfo(ContinuousDamageData template, Node source, float delta, Vector3 hitDirection = default, ETeam attackerTeam = ETeam.Hostile)
	{
		this.source = source;
		this.hitDirection = hitDirection;
		knockbackDirection = null;
		this.attackerTeam = attackerTeam;
		_buildupsOwned = false;
		triggers = EDamageTriggerFlags.None;
		armorPenetrationRoll = GD.Randf();
		critRoll = GD.Randf();
		knockbackRoll = GD.Randf();
		continuousDeltaSeconds = delta;
		if (template != null)
		{
			tags = template.tags;
			deathCause = template.deathCause;
			healthDamage = template.healthDamage * delta;
			hazardProfile = template.hazardProfile;
			blunt = (tags & EHitTag.Blunt) != 0 ? template.blunt : 0f;
			armorBypassFraction = (tags & EHitTag.ArmorPenetration) != 0 ? template.armorPenetration : 0f;
			buildups = template.buildups;
		}
		else
		{
			tags = EHitTag.None;
			deathCause = EDeathCause.None;
			healthDamage = 0f;
			hazardProfile = null;
			blunt = 0f;
			armorBypassFraction = 0f;
			buildups = null;
		}
		// Continuous-damage hits build threat too — default the aggro multiplier
		// to 1 (aggro tracks the per-frame health chunk) since ContinuousDamageData
		// doesn't author its own. healthDamage is already delta-scaled above.
		aggroMultiplier = 1f;
		hitstun = 0f;
		knockbackDistance = 0f;
		knockbackTime = 0f;
		armorPenetration = 0f;
		critChance = 0f;
		modifiers = null;
		dot = true;
		friendlyFire = false;
		// Per-second buildup rates on ContinuousDamageData scale by delta so a
		// body that stays in the zone for one second accumulates `amount`
		// units regardless of frame rate.
		buildupAmountMultiplier = delta;
		// Continuous zones (gas, trap fields) default to base magnitude; a leveled
		// source (a zone-scaled trap) overrides this after construction.
		potency = 1f;
	}

	// Replace an environmental hazard's damage with its profile's band, resolved
	// against the receiver's max health — the authored healthDamage plays no part
	// (the profile's `strength` is the dial). A frail target takes the ceiling
	// fraction, a tough one converges on the floor, so one trap reads consistently
	// wherever it sits and never one-shots from full.
	//
	// A band is a per-SECOND fraction for continuous hits, so the result is scaled
	// by the frame's delta to land a one-frame chunk. A zero damage band is legal
	// and lands a zero-damage hit: a pure-buildup hazard (poison gas) still needs
	// the payload to deliver its buildups. Receivers call this once, ahead of their
	// resistance fold, so armor / tag resistances scale the converted number.
	public void ApplyHazardScaling(float maxHealth, SimData simData)
	{
		if (hazardProfile == null || simData == null || maxHealth <= 0f)
		{
			return;
		}
		float t = hazardProfile.Outmatch(maxHealth, simData.hazardDamageHalfPointPercent);
		float dt = continuousDeltaSeconds > 0f ? continuousDeltaSeconds : 1f;
		healthDamage = maxHealth * hazardProfile.DamageFraction(t) * dt;
	}

	// True when the rolled chance landed inside the (possibly modifier-
	// boosted) armor-penetration window. `armorPenetrationRoll` is sampled in
	// [0,1), so an armorPenetration of 0 never fires and an armorPenetration
	// of 1 always fires.
	public bool ArmorPenetrated => armorPenetrationRoll < armorPenetration;

	// Knockback resistance is a CHANCE to shrug the knockback off, never a shorter
	// one: the receiver's composed Knockback multiplier, clamped to 0..1, is the
	// probability it lands at full authored distance. A multiplier above 1 (weak to
	// knockback) always lands but never travels farther — a harpoon's pull must
	// stop exactly at its standoff. Clears the knockback when resisted.
	public void ApplyKnockbackResistance(float multiplier)
	{
		if (knockbackRoll < Mathf.Clamp(multiplier, 0f, 1f))
		{
			return;
		}
		knockbackDistance = 0f;
		knockbackTime = 0f;
	}

	// A crit: the standard bonus (SimData.critMultiplier), then any OnCrit
	// modifiers the weapon authors on top.
	public void ApplyCrit(float standardMultiplier)
	{
		triggers |= EDamageTriggerFlags.Crit;
		ScaleImpact(standardMultiplier);
		ApplyTrigger(EDamageTrigger.OnCrit);
	}

	// A backstab: the standard bonus (SimData.backstabMultiplier) for a melee hit
	// only, then any OnBackstab modifiers the weapon authors on top.
	public void ApplyBackstab(float standardMultiplier)
	{
		if ((tags & EHitTag.Melee) != 0)
		{
			triggers |= EDamageTriggerFlags.Backstab;
			ScaleImpact(standardMultiplier);
		}
		ApplyTrigger(EDamageTrigger.OnBackstab);
	}

	// Scales what the hit DOES to the receiver: damage (and the armor chip and
	// aggro derived from it) and every buildup it deposits — including ones a
	// modifier appends afterwards, since the multiplier applies on receipt.
	// Knockback is NOT scaled: the authored distance is exact, and a weapon that
	// should shove harder on a crit/backstab overrides it with a modifier.
	private void ScaleImpact(float multiplier)
	{
		healthDamage *= multiplier;
		buildupAmountMultiplier *= multiplier;
	}

	// Fold every modifier whose trigger equals `trigger` onto the live
	// fields. Callers fire one trigger per condition crossing (OnCrit when
	// this hit crits, OnDizzy when this hit landed dizzy, etc.); a
	// modifier authored for a different trigger is skipped.
	public void ApplyTrigger(EDamageTrigger trigger)
	{
		if (modifiers == null) { return; }
		for (int i = 0; i < modifiers.Count; i++)
		{
			DamageDataModifier mod = modifiers[i];
			if (mod == null) { continue; }
			if (mod.trigger != trigger) { continue; }
			// A modifier for this trigger actually folded — record the flag from
			// the real result so a receiver's HUD text / impact overlay reflects an
			// applied crit/backstab rather than mere geometric eligibility.
			if (trigger == EDamageTrigger.OnCrit) { triggers |= EDamageTriggerFlags.Crit; }
			else if (trigger == EDamageTrigger.OnBackstab) { triggers |= EDamageTriggerFlags.Backstab; }
			EDamageFields f = mod.overrides;
			if ((f & EDamageFields.HealthDamage) != 0) { healthDamage = mod.healthDamage; }
			if ((f & EDamageFields.DamageMultiplier) != 0) { healthDamage *= mod.damageMultiplier; }
			if ((f & EDamageFields.Hitstun) != 0) { hitstun = mod.hitstun; }
			// Overriding a mechanic field switches its tag on, so the receiver's
			// resistance to it applies as it would to an authored one.
			if ((f & EDamageFields.KnockbackDistance) != 0) { knockbackDistance = mod.knockbackDistance; tags |= EHitTag.Knockback; }
			if ((f & EDamageFields.KnockbackTime) != 0) { knockbackTime = mod.knockbackTime; tags |= EHitTag.Knockback; }
			if ((f & EDamageFields.ArmorPenetration) != 0) { armorPenetration = mod.armorPenetration; tags |= EHitTag.ArmorPenetration; }
			if ((f & EDamageFields.Blunt) != 0) { blunt = mod.blunt; tags |= EHitTag.Blunt; }
			if ((f & EDamageFields.AddBuildups) != 0)
			{
				AddBuildups(mod.addBuildups);
			}
		}
	}

	// Floating-HUD classification for this hit's damage number. Backstab takes
	// precedence over Crit (an unaware-mob backstab folds both, but BACKSTAB! is
	// the rarer, more meaningful callout); a plain hit reads as DamageLight.
	// Shared by the mob and player damage-received paths so both label crits and
	// backstabs identically.
	public EHudTextType HudDamageType()
	{
		if ((triggers & EDamageTriggerFlags.Backstab) != 0) { return EHudTextType.Backstab; }
		if ((triggers & EDamageTriggerFlags.Crit) != 0) { return EHudTextType.Crit; }
		return EHudTextType.DamageLight;
	}

	// Append effect contributions to this hit (conditional-modifier adds like a
	// backstab's extra dizzy buildup, weapon-mod on-hit enchants like a Flaming
	// weapon's Burning). Copies the source template's array on first write so the
	// authored DamageData.buildups list is never mutated; subsequent appends reuse
	// the owned copy. Folds fire before the receiver's ApplyHitBuildups pass
	// (OnBackstab/OnCrit in Mob.Hit), so appended entries land on the same swing.
	public void AddBuildups(Godot.Collections.Array<StatusEffectBuildup> extra)
	{
		if (extra == null || extra.Count == 0)
		{
			return;
		}
		if (!_buildupsOwned)
		{
			var copy = new Godot.Collections.Array<StatusEffectBuildup>();
			if (buildups != null)
			{
				for (int j = 0; j < buildups.Count; j++)
				{
					copy.Add(buildups[j]);
				}
			}
			buildups = copy;
			_buildupsOwned = true;
		}
		for (int j = 0; j < extra.Count; j++)
		{
			buildups.Add(extra[j]);
		}
	}
}
