using System.Collections.Generic;
using System.Linq;
using Godot;

// Stat-entry generators for inventory / tooltip / HUD readouts. Each
// method walks the relevant data shape and yields (name, value) tuples;
// the consumer decides what to render (StatPanel widget, tooltip line,
// debug log). Display names come from GameClient.statNames; per-value
// formatting goes through StatFormat. Centralizing here means a new UI
// surface only needs to iterate — it doesn't reimplement the rules for
// which fields to suppress, what unit suffix to use, etc.
public static class StatList
{
	// Knockback below this reads as a flinch, not a shove that relocates the
	// target, so it gets no stat row.
	const float MinShownKnockback = 3f;
	// A tier's forward motion below this is a step into the swing, not a lunge.
	const float MinShownLunge = 3f;

	// Direct-hit damage block: Damage / ArmorPenetration / Knockback, plus one entry
	// per inflicted status effect and one per buildup contribution.
	// `hits` is how many times one use of the attack lands this profile
	// (CountHits, at least 1): damage and buildups read as the attack's total; chances and
	// per-hit effects (crit, armor pen, knockback) stay per hit.
	// `action` is the tier that lands it: a charge ramp on damage or armor pen
	// renders as a span ("3-6", "50-100%") the way Range does.
	public static IEnumerable<(string name, string value)> BaseDamage(DamageData damage, int hits = 1, ItemAction action = null)
	{
		if (damage == null)
		{
			yield break;
		}
		hits = Mathf.Max(1, hits);
		Dictionary<EStatName, string> names = GameClient.Current.statNames;
		if (damage.healthDamage > 0f)
		{
			string value = DamageValue(damage, hits);
			float damageScale = ItemAction.SampleDamageScale(action, 1f);
			if (damageScale > 1f)
			{
				value += "-" + Mathf.CeilToInt(damage.healthDamage * hits * damageScale);
			}
			yield return (names[EStatName.Damage], value);
		}
		if (damage.critChance > 0f)
		{
			yield return (names[EStatName.CritChance], StatFormat.Percent(damage.critChance));
		}
		// A mechanic field counts only when its tag switches it on, as in HitInfo;
		// a charge bonus switches armor penetration on by itself.
		float armorPenetration = (damage.tags & EHitTag.ArmorPenetration) != 0 ? damage.armorPenetration : 0f;
		float maxArmorPenetration = armorPenetration + ItemAction.SampleArmorPenetrationBonus(action, 1f);
		if (maxArmorPenetration > 0f)
		{
			yield return (names[EStatName.ArmorPenetration], StatFormat.PercentSpan(armorPenetration, maxArmorPenetration));
		}
		if ((damage.tags & EHitTag.Blunt) != 0 && damage.blunt > 0f)
		{
			yield return (names[EStatName.ArmorChip], StatFormat.ScaleDelta(1f + damage.blunt));
		}
		if ((damage.tags & EHitTag.Knockback) != 0 && damage.knockbackDistance >= MinShownKnockback)
		{
			yield return (names[EStatName.Knockback], StatFormat.Number(damage.knockbackDistance));
		}
		foreach (var entry in Buildups(damage.buildups, hits))
		{
			yield return entry;
		}
	}

	// AoE block. Sums continuous DPS + per-interval DPS (each entry's
	// healthDamage / tickInterval) into one rolled-up Dps row, then lists
	// per-entry status effects / buildups, then radius / duration. Continuous
	// damage already reads as DPS in its authoring (healthDamage per
	// second); interval damage is per-tick and gets divided.
	public static IEnumerable<(string name, string value)> AreaEffect(ItemEvent areaEvent, WeaponData weapon)
	{
		if (areaEvent == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;
		// An instant blast reads as a plain hit: its damage, then its reach.
		if ((areaEvent.type & EItemEventType.AreaBurst) != 0 && areaEvent.areaBurst != null)
		{
			foreach (var entry in BaseDamage(areaEvent.areaBurst.damage))
			{
				yield return entry;
			}
			yield return (names[EStatName.Radius], StatFormat.Meters(areaEvent.areaBurst.radius));
			yield break;
		}
		float totalDps = 0f;
		ContinuousDamageData continuous = weapon?.GetContinuousDamage(areaEvent.areaContinuousKey);
		if (continuous != null && continuous.healthDamage > 0f)
		{
			totalDps += continuous.healthDamage;
		}
		if (areaEvent.areaIntervals != null)
		{
			for (int i = 0; i < areaEvent.areaIntervals.Count; i++)
			{
				AreaIntervalSpec spec = areaEvent.areaIntervals[i];
				if (spec == null || spec.tickInterval <= 0f)
				{
					continue;
				}
				DamageData d = weapon?.GetDamage(spec.damageProfileKey);
				if (d == null || d.healthDamage <= 0f)
				{
					continue;
				}
				totalDps += d.healthDamage / spec.tickInterval;
			}
		}
		if (totalDps > 0f)
		{
			// Round to the nearest int — sub-decimal precision on a derived
			// "damage per second" reads as false precision.
			yield return (names[EStatName.Dps], StatFormat.Number(Mathf.Round(totalDps)));
		}
		// Per-interval status effects + buildups. Per-second buildup rates on
		// the continuous source read as a meter the player can't time, so
		// they're omitted — interval entries are the player-legible CC channel.
		if (areaEvent.areaIntervals != null)
		{
			for (int i = 0; i < areaEvent.areaIntervals.Count; i++)
			{
				AreaIntervalSpec spec = areaEvent.areaIntervals[i];
				if (spec == null)
				{
					continue;
				}
				DamageData d = weapon?.GetDamage(spec.damageProfileKey);
				if (d == null)
				{
					continue;
				}
				foreach (var entry in Buildups(d.buildups))
				{
					yield return entry;
				}
			}
		}
		if (areaEvent.areaRadius > 0f)
		{
			yield return (names[EStatName.Radius], StatFormat.Meters(areaEvent.areaRadius));
		}
		if (areaEvent.areaDurationSeconds > 0f)
		{
			yield return (names[EStatName.Duration], StatFormat.Seconds(areaEvent.areaDurationSeconds));
		}
	}

	// A blood cost is the one action cost shown as a stat row; attack time,
	// stamina and oil sit on the action's title line (ItemActionPanel).
	public static IEnumerable<(string name, string value)> BloodCost(ItemAction action)
	{
		if (action != null && action.bloodCost > 0f)
		{
			yield return (GameClient.Current.statNames[EStatName.BloodCost], StatFormat.Number(action.bloodCost));
		}
	}

	// Press until the weapon can fire again: the hold to reach this tier, the
	// swing, and the recovery tail.
	public static float AttackTime(ItemActionProfile profile, int tierIndex, ItemAction action)
	{
		return ItemActionProfile.GetTierFireTime(profile, tierIndex)
			+ action.activeDurationSeconds + action.cooldownSeconds;
	}

	// How far the tier carries the wielder forward, when it's far enough to count.
	public static IEnumerable<(string name, string value)> Lunge(ItemAction action)
	{
		float distance = action?.ComputeLungeDistance() ?? 0f;
		if (distance >= MinShownLunge)
		{
			yield return (GameClient.Current.statNames[EStatName.Lunge], StatFormat.Meters(distance));
		}
	}

	// Range for a ranged damage event (melee reach isn't shown). Range scales
	// with how long the tier was held — SampleRangeScale lerps base →
	// base*chargedRangeScale across the hold. Renders as a span ("8-16m") when
	// the tier actually ramps.
	public static IEnumerable<(string name, string value)> Range(ItemAction action, ItemEvent damageEvent)
	{
		if (action == null || damageEvent == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;
		float scale = Mathf.Max(1f, action.chargedRangeScale);
		if ((damageEvent.type & EItemEventType.Hitscan) != 0)
		{
			if (damageEvent.hitScanRange > 0f)
			{
				yield return (names[EStatName.Range], StatFormat.MeterSpan(damageEvent.hitScanRange, scale));
			}
		}
		else if ((damageEvent.type & EItemEventType.Projectile) != 0)
		{
			// Arced lobs author reach directly (projectileMaxRange, speed ignored);
			// flat flight derives it as speed × lifetime.
			float baseRange = damageEvent.projectileArcing
				? damageEvent.projectileMaxRange
				: damageEvent.projectileSpeed * damageEvent.projectileLifetimeSeconds;
			if (baseRange > 0f)
			{
				yield return (names[EStatName.Range], StatFormat.MeterSpan(baseRange, scale));
			}
		}
	}

	// AoE "where can you place it?" range. Distinct from damage-event
	// range (which is how far the hit reaches) — Target Range is how far
	// the player can pick the AoE's center. Positional tiers only: Arced
	// throws have no placeable target (reach rides the Range stat) and
	// Directional tiers ignore positionalRange entirely.
	public static IEnumerable<(string name, string value)> TargetRange(ItemAction action)
	{
		if (action == null || action.aimType != EAimType.Positional || action.positionalRange <= 0f)
		{
			yield break;
		}
		yield return (GameClient.Current.statNames[EStatName.TargetRange], StatFormat.Meters(action.positionalRange));
	}

	// One entry per on-hit effect contribution — name = "<effect>". An
	// immediate-apply entry reads as the effect's authored duration (like a flat
	// status effect); a meter entry reads as the percent of the meter the attack
	// fills, uncapped — past 100% a stacking effect applies again, and a
	// clear-on-apply one (Stun) starts refilling between hits. Null entries and zero-amount meter entries are skipped.
	public static IEnumerable<(string name, string value)> Buildups(Godot.Collections.Array<StatusEffectBuildup> buildups, int hits = 1)
	{
		if (buildups == null)
		{
			yield break;
		}
		foreach (StatusEffectBuildup entry in buildups)
		{
			if (entry == null || entry.effect == null)
			{
				continue;
			}
			string effectName = entry.effect.displayName.ToString();
			if (string.IsNullOrEmpty(effectName))
			{
				effectName = entry.effect.ResourceName;
			}
			if (entry.applyImmediately)
			{
				yield return (effectName, StatFormat.Duration(entry.effect));
			}
			else if (entry.amount > 0f)
			{
				yield return (effectName, StatFormat.UncappedPercent(entry.amount * hits));
			}
		}
	}

	// The centre of the ±damageVariance roll, which is the authored damage itself,
	// summed over `hits` and rounded up.
	static string DamageValue(DamageData damage, int hits)
	{
		return Mathf.CeilToInt(damage.healthDamage * hits).ToString();
	}

	// Conditional damage layer (On Crit / On Dizzy / On Backstab). Only what the
	// modifier changes beyond the standard bonus gets a row.
	// `standardMultiplier` is that bonus (StandardMultiplier), folded into an
	// authored Damage multiplier so the row reads the total.
	public static IEnumerable<(string name, string value)> DamageModifier(DamageDataModifier mod, float standardMultiplier = 1f)
	{
		if (mod == null || mod.overrides == EDamageFields.None)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;
		if ((mod.overrides & EDamageFields.HealthDamage) != 0 && mod.healthDamage > 0f)
		{
			yield return (names[EStatName.Damage], StatFormat.Number(mod.healthDamage));
		}
		if ((mod.overrides & EDamageFields.DamageMultiplier) != 0 && mod.damageMultiplier != 1f)
		{
			yield return (names[EStatName.Damage], StatFormat.Multiplier(standardMultiplier * mod.damageMultiplier));
		}
		if ((mod.overrides & EDamageFields.ArmorPenetration) != 0 && mod.armorPenetration > 0f)
		{
			yield return (names[EStatName.ArmorPenetration], StatFormat.Percent(mod.armorPenetration));
		}
		if ((mod.overrides & EDamageFields.Blunt) != 0 && mod.blunt > 0f)
		{
			yield return (names[EStatName.ArmorChip], StatFormat.ScaleDelta(1f + mod.blunt));
		}
		if ((mod.overrides & EDamageFields.KnockbackDistance) != 0 && mod.knockbackDistance >= MinShownKnockback)
		{
			yield return (names[EStatName.Knockback], StatFormat.Number(mod.knockbackDistance));
		}
		if ((mod.overrides & EDamageFields.AddBuildups) != 0)
		{
			foreach (var entry in Buildups(mod.addBuildups))
			{
				yield return entry;
			}
		}
	}

	// The standard bonus a hit of `damage` gets on `trigger` (HitInfo.ApplyCrit /
	// ApplyBackstab): SimData's crit multiplier, its backstab multiplier for a
	// melee hit, else 1.
	public static float StandardMultiplier(EDamageTrigger trigger, DamageData damage)
	{
		SimData simData = Sim.Current?.SimData;
		if (simData == null)
		{
			return 1f;
		}
		return trigger switch
		{
			EDamageTrigger.OnCrit => simData.critMultiplier,
			EDamageTrigger.OnBackstab when damage != null && (damage.tags & EHitTag.Melee) != 0 => simData.backstabMultiplier,
			_ => 1f,
		};
	}

	// Full readout for one StatusEffectData — the dials it actually moves.
	// Lifecycle / payload fields (duration, dps) render with bespoke
	// formatting; everything else (move speed, sense modifiers, temperature
	// thresholds, type-tag damage scales) lives on `modifiers` and folds
	// through the generalized renderer below.
	// `endsAtDawn`: the source imposes a sunrise cutoff the effect may not carry
	// itself (a forge offer, a live instance).
	public static IEnumerable<(string name, string value)> StatusEffectInfo(StatusEffectData effect, bool endsAtDawn = false)
	{
		if (effect == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;
		string duration = StatFormat.Duration(effect, endsAtDawn);
		if (!string.IsNullOrEmpty(duration))
		{
			yield return (names[EStatName.Duration], duration);
		}
		float dps = effect.dot?.damagePerSecond ?? 0f;
		if (dps > 0f)
		{
			yield return (names[EStatName.Dps], StatFormat.Number(dps));
		}
		else if (dps < 0f)
		{
			// Healing is authored as negative damagePerSecond — flip the sign
			// so the player sees a positive heal-rate number under the Healing
			// label rather than a "Damage: -3".
			yield return (names[EStatName.Heal], StatFormat.Number(-dps));
		}
		foreach (var entry in Modifiers(effect.modifiers))
		{
			yield return entry;
		}
	}

	// Whether `effect` does something StatusEffectInfo has no row for, so only its
	// description can tell the player. Keep in step with the rows above.
	public static bool NeedsDescription(StatusEffectData effect)
	{
		return effect.conditionalModifiers is { Count: > 0 }
			|| effect.weaponMod is { ChangesAttacks: true }
			|| effect.attackImpact != null
			|| effect.dashBurst != null
			|| effect.trail != null
			|| effect.onDamagedEffect != null
			|| effect.onDamagedRetaliation != null
			|| effect.instantHealPercent != 0f
			|| effect.instantStaminaRestore != 0f
			|| effect.removesOnApply is { Count: > 0 }
			|| effect.removedOnAttack
			|| effect.incapacitates
			|| effect.vulnerable != 0f
			|| (effect.dot != null && (effect.dot.fractionMaxHealthPerSecond != 0f || effect.dot.maxHealthDrainPerSecond != 0f));
	}

	// Level-derived combat scaling for a forge upgrade of tier `level` applied to
	// the concrete `slot`. Offense slots (Melee/Ranged) surface the outgoing
	// damage+buildup multiplier; the Armor slot surfaces incoming damage reduction.
	// Both come from the shared SimData curve (see LevelOutgoingScale /
	// LevelIncomingResist). Level 0 (neutral ×1) and non-upgrade slots yield nothing.
	public static IEnumerable<(string name, string value)> UpgradeLevelInfo(int level, EUpgradeSlot slot)
	{
		SimData simData = Sim.Current?.SimData;
		if (level <= 0 || simData == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;
		if (slot == EUpgradeSlot.Armor)
		{
			yield return (names[EStatName.DamageReduction], StatFormat.Percent(1f - simData.LevelIncomingResist(level)));
		}
		else if (slot == EUpgradeSlot.Melee || slot == EUpgradeSlot.Ranged)
		{
			yield return (names[EStatName.DamageScale], StatFormat.Multiplier(simData.LevelOutgoingScale(level)));
		}
	}

	// Map a modifier target onto its UI label key. A value with no label falls
	// back to EStatName.Damage — every value has one today, so the fallback
	// only guards a future addition landing before its label.
	private static EStatName ToStatName(EStat stat)
	{
		return stat switch
		{
			EStat.OutgoingDamage => EStatName.OutgoingDamage,
			EStat.MoveSpeed => EStatName.MoveSpeed,
			EStat.Slowed => EStatName.Slowed,
			EStat.AnimSpeed => EStatName.AnimSpeed,
			EStat.Vision => EStatName.Vision,
			EStat.NightVision => EStatName.NightVision,
			EStat.Hearing => EStatName.Hearing,
			EStat.Noise => EStatName.Noise,
			EStat.Scent => EStatName.Scent,
			EStat.FootprintAlpha => EStatName.FootprintAlpha,
			EStat.FootprintDuration => EStatName.FootprintDuration,
			EStat.Camouflage => EStatName.Camouflage,
			EStat.MaxStamina => EStatName.MaxStamina,
			EStat.MaxArmor => EStatName.Armor,
			EStat.MaxArmorMultiplier => EStatName.Armor,
			EStat.MaxHealth => EStatName.Health,
			EStat.ColdResist => EStatName.ColdResist,
			EStat.HeatResist => EStatName.HeatResist,
			EStat.WetnessDryRate => EStatName.DryingSpeed,
			EStat.RainSoak => EStatName.WetResist,
			EStat.FeltTemperature => EStatName.FeltTemperature,
			EStat.FortitudeResistance => EStatName.Fortitude,
			EStat.OilCost => EStatName.OilCost,
			EStat.DashDistance => EStatName.DashDistance,
			EStat.DurabilityWear => EStatName.DurabilityWear,
			EStat.HungerDrainRate => EStatName.HungerDrain,
			EStat.ThirstDrainRate => EStatName.ThirstDrain,
			EStat.FatigueDrainRate => EStatName.FatigueDrain,
			EStat.AttributeHealth => EStatName.Health,
			EStat.AttributeStrength => EStatName.Strength,
			EStat.AttributePerception => EStatName.Perception,
			EStat.AttributeStealth => EStatName.Stealth,
			EStat.AttributeFortitude => EStatName.Fortitude,
			EStat.AttributeSpeed => EStatName.Speed,
			EStat.CookedSatiation => EStatName.CookedSatiation,
			EStat.CraftTime => EStatName.CraftTime,
			EStat.SleepHealRate => EStatName.SleepHealing,
			EStat.BeltSlots => EStatName.BeltSlots,
			EStat.BackpackSlots => EStatName.BackpackSlots,
			_ => EStatName.Damage,
		};
	}

	private static EStatName ToStatName(EHitTag tag)
	{
		return tag switch
		{
			EHitTag.Damage => EStatName.Damage,
			EHitTag.Fire => EStatName.Fire,
			EHitTag.Blunt => EStatName.Blunt,
			EHitTag.Dizzy => EStatName.Dizzy,
			EHitTag.ArmorPenetration => EStatName.ArmorPenetration,
			EHitTag.Electrical => EStatName.Electrical,
			EHitTag.Ranged => EStatName.Ranged,
			EHitTag.Melee => EStatName.Melee,
			EHitTag.Poison => EStatName.Poison,
			EHitTag.Magical => EStatName.Magical,
			EHitTag.Knockback => EStatName.Knockback,
			EHitTag.Physical => EStatName.Physical,
			EHitTag.Sunlight => EStatName.Sunlight,
			EHitTag.Bleeding => EStatName.Bleeding,
			_ => EStatName.Damage,
		};
	}

	// Walk a modifier list and yield (label, formatted-value) tuples for every
	// entry off its neutral identity. Multiplicative entries render as scale
	// deltas ("MoveSpeed: -25%"); additive stats as signed offsets
	// ("Camouflage: +5"). Resistances are authored as a scale on what is received,
	// so they render inverted: ×0.5 Poison is "Poison Resist: +50%". Used by StatusEffectInfo, ArmorStats and the bestiary.
	public static IEnumerable<(string name, string value)> Modifiers(Godot.Collections.Array<Modifier> modifiers)
	{
		if (modifiers == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;
		int count = modifiers.Count;
		for (int i = 0; i < count; i++)
		{
			switch (modifiers[i])
			{
				case StatModifier m when m.stat != EStat.None:
					if (!Mathf.IsEqualApprox(m.value, StatModifierUtil.NeutralValue(m.stat)))
					{
						yield return (names[ToStatName(m.stat)], StatValue(m.stat, m.value));
					}
					break;
				case TagModifier t when t.tag != EHitTag.None && !Mathf.IsEqualApprox(t.value, 1f):
					yield return (Loc.Format(Loc.Keys.stat_resist, names[ToStatName(t.tag)]), StatFormat.ResistDelta(t.value));
					break;
			}
		}
	}

	// The character section of the player-stats panel: who this member is. The
	// attributes are the authored sheet (PlayerState), untouched by gear
	// (PlayerGear's rows) or effects (each effect's own panel). Always shown, so members are
	// comparable.
	// `includePools` false drops the Health / Stamina / Armor rows for a screen
	// that already shows them as bars (PlayerVitalsHud).
	// Health and stamina read current/max; the attributes as they stand, traits
	// included (Player.MemberAttribute).
	public static IEnumerable<(string name, string value)> PlayerCharacter(Player player, bool includeArmor)
	{
		if (player == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;

		yield return (names[EStatName.Health], StatFormat.Whole(player.Health) + "/" + StatFormat.Whole(player.MaxHealth));
		yield return (names[EStatName.MaxStamina], StatFormat.Number(Mathf.Floor(player.Stamina * 10f) / 10f) + "/" + StatFormat.Number(player.MaxStamina));
		if (includeArmor)
		{
			yield return (names[EStatName.Armor], StatFormat.Whole(player.MaxArmor));
		}

		if (player.Member is PlayerState)
		{
			yield return (names[EStatName.Strength], StatFormat.Attribute(player.MemberAttribute(EStat.AttributeStrength)));
			yield return (names[EStatName.Perception], StatFormat.Attribute(player.MemberAttribute(EStat.AttributePerception)));
			yield return (names[EStatName.Stealth], StatFormat.Attribute(player.MemberAttribute(EStat.AttributeStealth)));
			yield return (names[EStatName.Fortitude], StatFormat.Attribute(player.MemberAttribute(EStat.AttributeFortitude)));
			yield return (names[EStatName.Speed], StatFormat.Attribute(player.MemberAttribute(EStat.AttributeSpeed)));
		}
	}

	private static readonly EStat[] AllStats = System.Enum.GetValues<EStat>();
	private static readonly EHitTag[] AllHitTags = System.Enum.GetValues<EHitTag>();

	// The gear section: what worn armor and equipped weight change, summed over
	// the pieces. Status effects are left out because each lists its own numbers
	// directly below, and a figure counted in both places reads as two bonuses.
	public static IEnumerable<(string name, string value)> PlayerGear(Player player)
	{
		if (player == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;

		foreach (EStat stat in AllStats)
		{
			if (stat == EStat.None)
			{
				continue;
			}
			float value = player.ComposeGearStat(stat);
			if (stat == EStat.MoveSpeed)
			{
				value *= player.WeightSpeedMultiplier();
			}
			else if (stat == EStat.DashDistance)
			{
				value *= player.WeightDashDistanceMultiplier();
			}
			else if (stat == EStat.MaxStamina)
			{
				value -= player.PenalizedWeight();
			}
			if (!Mathf.IsEqualApprox(value, StatModifierUtil.NeutralValue(stat)))
			{
				yield return (names[ToStatName(stat)], StatValue(stat, value));
			}
		}
		foreach (EHitTag tag in AllHitTags)
		{
			float value = player.ComposeGearTagMul(tag);
			if (!Mathf.IsEqualApprox(value, 1f))
			{
				yield return (Loc.Format(Loc.Keys.stat_resist, names[ToStatName(tag)]), StatFormat.ResistDelta(value));
			}
		}
	}

	private static string StatValue(EStat stat, float value)
	{
		switch (stat)
		{
			case EStat.AttributeHealth:
				// The health attribute scales the max-health pool, so it reads as a
				// share of it rather than in points next to a flat MaxHealth row.
				return StatFormat.ScaleDelta(1f + value);
			case EStat.AttributeStrength:
			case EStat.AttributePerception:
			case EStat.AttributeStealth:
			case EStat.AttributeFortitude:
			case EStat.AttributeSpeed:
				// On the sheet's points scale (StatFormat.Attribute): 0.1 is "+10".
				return StatFormat.SignedNumber(value * 100f);
		}
		if (StatModifierUtil.IsAdditive(stat))
		{
			return StatFormat.SignedNumber(value);
		}
		return stat is EStat.FortitudeResistance or EStat.RainSoak ? StatFormat.ResistDelta(value) : StatFormat.ScaleDelta(value);
	}

	// Composite base-species readout for the bestiary detail page. Mirrors
	// PlayerCharacter — the core character-sheet dials a player would compare
	// across creatures: health, armor (only when the species has any), move
	// speed, and sight range. Weapon and loot loadouts are spawn-time
	// composition (SpeciesData), not base traits, so they're
	// intentionally excluded.
	public static IEnumerable<(string name, string value)> MobStats(MobData mob)
	{
		if (mob == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;

		yield return (names[EStatName.Health], StatFormat.Number(mob.maxHealth));
		if (mob.maxArmor > 0f)
		{
			yield return (names[EStatName.Armor], StatFormat.Number(mob.maxArmor));
		}
		yield return (names[EStatName.MoveSpeed], StatFormat.Number(mob.maxSpeed));
		yield return (names[EStatName.Vision], StatFormat.Meters(mob.visionRange));
	}

	// Per-armor readout: max armor capacity + every modifier the piece
	// authors. Resistances and sense modifiers are suppressed at their
	// neutral values (0 additive, 1 multiplicative) so a plain piece of
	// armor reads as just "Armor: N". Vision / hearing / noise / scent are
	// shown as percent-of-base scalars rather than effective absolute
	// values — the player can't know the base without looking at the panel
	// stats screen, so "Noise: 50%" reads cleaner as "this piece halves my
	// noise" than a raw decibels number.
	public static IEnumerable<(string name, string value)> ArmorStats(ArmorState armor)
	{
		ArmorData data = armor?.data;
		if (data == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;
		float maxArmor = armor.ComposeMaxArmor();
		if (maxArmor > 0f)
		{
			yield return (names[EStatName.Armor], StatFormat.Number(maxArmor));
		}
		foreach (var entry in Modifiers(data.modifiers))
		{
			yield return entry;
		}
	}

	// Per-consumable readout: walks the consumable's action profile, finds
	// every ApplyStatusEffect event, and yields what the use will do —
	// heals (HealEffect → "Healing: N"), inflicted status effects (one
	// StatusEffectInfoPanel-style row per StatusEffectData with the
	// authored duration as the value). Unknown ItemEffect subclasses are
	// silently skipped; the panel surfaces meaningful outcomes only.
	public static IEnumerable<(string name, string value)> ConsumableStats(ItemActionProfile profile)
	{
		if (profile?.chargedActions == null)
		{
			yield break;
		}
		Dictionary<EStatName, string> names = GameClient.Current.statNames;
		foreach (ItemAction action in profile.chargedActions)
		{
			if (action?.events == null)
			{
				continue;
			}
			foreach (ItemEvent ev in action.events)
			{
				if (ev?.effects == null)
				{
					continue;
				}
				foreach (ItemEffect effect in ev.effects)
				{
					if (effect is HealEffect heal && heal.amount > 0f)
					{
						yield return (names[EStatName.Heal], StatFormat.Number(heal.amount));
					}
					else if (effect is ApplyStatusEffect apply && apply.statusEffect != null)
					{
						StatusEffectData sed = apply.statusEffect;
						string effectName = sed.displayName.ToString();
						if (string.IsNullOrEmpty(effectName))
						{
							effectName = sed.ResourceName;
						}
						string value = StatFormat.Duration(sed);
						yield return (effectName, value);
					}
				}
			}
		}
	}

	// How much of the hunger meter a food restores; a cooked meal clears it.
	public static IEnumerable<(string name, string value)> Food(ItemData item)
	{
		if (item is not ConsumableData food)
		{
			yield break;
		}
		foreach (ItemEffect effect in food.effects)
		{
			if (effect is RestoreNeedsEffect { need: ENeed.Hunger, restoresFully: true })
			{
				yield return (GameClient.Current.statNames[EStatName.Satiation], Loc.Get(Loc.Keys.meal_fills));
				yield break;
			}
		}
		if (food.satiation > 0f)
		{
			yield return (GameClient.Current.statNames[EStatName.Satiation], StatFormat.Percent(food.satiation));
		}
	}

	// How full a flask is: water in hours, oil in units.
	public static IEnumerable<(string name, string value)> Contents(ItemState item)
	{
		string label = GameClient.Current.statNames[EStatName.Contents];
		if (item is FlaskState flask)
		{
			string held = $"{StatFormat.Number(flask.amount)} / {StatFormat.Number(flask.data.capacity)}";
			yield return (label, flask.data.liquid == ELiquid.Water ? held + " h" : held);
		}
	}

	// In-world time until the oldest units spoil, as "2d 5h". A perishable whose
	// clock hasn't started (loot not yet picked up) shows its full spoilDays.
	public static IEnumerable<(string name, string value)> Spoilage(ItemState item)
	{
		if (item?.data == null || item.data.spoilDays <= 0)
		{
			yield break;
		}
		double spoilAt = item.SoonestSpoilClock;
		double daysLeft = spoilAt > 0.0
			? spoilAt - (GameClient.Current.Sim?.WorldClockDays ?? 0.0)
			: item.data.spoilDays;
		int hoursLeft = Mathf.Max(0, Mathf.CeilToInt((float)(daysLeft * HoursPerDay)));
		int days = hoursLeft / HoursPerDay;
		int hours = hoursLeft % HoursPerDay;
		string value = days > 0 ? $"{days}d {hours}h" : $"{hours}h";
		yield return (GameClient.Current.statNames[EStatName.SpoilsIn], value);
	}
	private const int HoursPerDay = 24;

	// The kind of round a ranged weapon fires, or a round's own type.
	public static IEnumerable<(string name, string value)> Ammo(ItemData item)
	{
		EAmmoType type = item switch
		{
			WeaponData weapon => weapon.ammoType,
			AmmoData ammo => ammo.ammoType,
			_ => EAmmoType.None,
		};
		if (GameClient.Current.ammoTypeNames.TryGetValue(type, out string typeName))
		{
			yield return (GameClient.Current.statNames[EStatName.Ammo], typeName);
		}
	}

	// A round's odds of breaking where it lands. 0 = no row; 1 = spent on firing,
	// which is no chance at all, so no row either.
	public static IEnumerable<(string name, string value)> BreakChance(ItemData item)
	{
		float chance = item switch
		{
			AmmoData ammo => ammo.breakChance,
			WeaponData { thrown: true } thrown => thrown.thrownBreakChance,
			_ => 0f,
		};
		if (chance > 0f && chance < 1f)
		{
			yield return (GameClient.Current.statNames[EStatName.BreakChance], StatFormat.Percent(chance));
		}
	}

	// A shield's Block row: the guard pool capacity. 0 = no row. Parry is NOT
	// here — its counter-strike is a triggered effect shown as a "Parry" context
	// panel (see ParryCounter), the same way Crit / Backstab render as contexts.
	public static IEnumerable<(string name, string value)> ShieldStats(ShieldData shield)
	{
		if (shield != null && shield.guardArmor > 0f)
		{
			yield return (GameClient.Current.statNames[EStatName.Block], StatFormat.Number(shield.guardArmor));
		}
	}

	// The counter-strike a parry deals back, or null when the shield can't parry
	// or its counter shows nothing. Feed it through BaseDamage to render the
	// "Parry" context — damage plus every rider (armor penetration, knockback,
	// Dizzy); a damage-free counter (a tower shield's shove) still renders.
	public static DamageData ParryCounter(ShieldData shield)
	{
		if (shield == null || !shield.CanParry)
		{
			return null;
		}
		return Displayable(shield.parryCounter);
	}

	// The thorns a block deals back (ShieldData.blockCounter), or null when the
	// shield can't block or its counter shows nothing. Rendered like ParryCounter.
	public static DamageData BlockCounter(ShieldData shield)
	{
		if (shield == null || shield.guardArmor <= 0f)
		{
			return null;
		}
		return Displayable(shield.blockCounter);
	}

	private static DamageData Displayable(DamageData counter)
	{
		return counter != null && BaseDamage(counter).Any() ? counter : null;
	}

	// Compact combat readout for one mob weapon (bestiary). Summarizes the
	// first action that actually attacks: an AoE action's DPS / radius /
	// duration + target range, or a direct hit's damage / range / on-hit
	// effects. A non-attacking weapon (a pure buff like a battle cry) yields
	// nothing, so the caller can skip it.
	public static IEnumerable<(string name, string value)> WeaponSummary(WeaponData weapon)
	{
		if (weapon?.actionProfile?.chargedActions == null)
		{
			yield break;
		}
		foreach (ItemAction action in weapon.actionProfile.chargedActions)
		{
			if (action == null)
			{
				continue;
			}
			ItemEvent areaEvent = FindAreaEffectEvent(action);
			if (areaEvent != null)
			{
				foreach (var entry in AreaEffect(areaEvent, weapon))
				{
					yield return entry;
				}
				foreach (var entry in TargetRange(action))
				{
					yield return entry;
				}
				yield break;
			}
			ItemEvent damageEvent = FindDamageEvent(action);
			if (damageEvent == null)
			{
				continue;
			}
			DamageData damage = weapon.GetDamage(damageEvent.damageProfileKey ?? new StringName("primary"));
			foreach (var entry in BaseDamage(damage, CountHits(action, damageEvent.damageProfileKey), action))
			{
				yield return entry;
			}
			foreach (var entry in Range(action, damageEvent))
			{
				yield return entry;
			}
			yield break;
		}
	}

	private const EItemEventType DamageEventFlags = EItemEventType.Melee | EItemEventType.Hitscan | EItemEventType.Projectile;

	// Walks an action's events and returns the first one that actually deals
	// damage (Melee, Hitscan, or Projectile). That event's authored damage
	// override (if any) wins over the weapon-level default — same resolution
	// order the runtime uses in ItemEventHandlers.
	// How many of the action's damage events resolve `profileKey` — each sweeps its
	// own target set (ActionRunner.RentSwingHitSet), so one target takes every hit.
	public static int CountHits(ItemAction action, StringName profileKey)
	{
		if (action?.events == null)
		{
			return 0;
		}
		int hits = 0;
		foreach (ItemEvent ev in action.events)
		{
			if (ev != null && (ev.type & DamageEventFlags) != 0 && ev.damageProfileKey == profileKey)
			{
				hits++;
			}
		}
		return hits;
	}

	public static ItemEvent FindDamageEvent(ItemAction action)
	{
		if (action?.events == null)
		{
			return null;
		}
		foreach (ItemEvent ev in action.events)
		{
			if (ev == null)
			{
				continue;
			}
			if ((ev.type & DamageEventFlags) != 0)
			{
				return ev;
			}
		}
		return null;
	}

	// Walks an action's events (and any projectile impactEvent chained off
	// them) looking for a SpawnAreaEffect or AreaBurst entry. Used to switch a stat row
	// into AoE mode — Rain of Arrows reads its DPS / radius / duration from
	// the impactEvent on its arcing projectile.
	private const EItemEventType AreaEventFlags = EItemEventType.SpawnAreaEffect | EItemEventType.AreaBurst;

	public static ItemEvent FindAreaEffectEvent(ItemAction action)
	{
		if (action?.events == null)
		{
			return null;
		}
		foreach (ItemEvent ev in action.events)
		{
			if (ev == null)
			{
				continue;
			}
			if ((ev.type & AreaEventFlags) != 0)
			{
				return ev;
			}
			if (ev.impactEvent != null && (ev.impactEvent.type & AreaEventFlags) != 0)
			{
				return ev.impactEvent;
			}
		}
		return null;
	}
}
