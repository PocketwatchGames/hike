using Godot;
using System;
using System.Collections.Generic;

public partial class Player : CharacterBody3D
{
	public void Heal(float amount) => Heal(amount, overflow: false);

	// `overflow` keeps whatever the heal carries past MaxHealth, up to
	// MaxBonusHealth (a fountain), instead of discarding it (potions, spells, rest).
	public void Heal(float amount, bool overflow)
	{
		if (amount <= 0f)
		{
			return;
		}
		// Healing climbs all the way to MaxHealth regardless of any
		// outstanding blood drain — a potion brings you to full even
		// while a spell's HP debt is still pending. Any drain the heal
		// climbs into is forgiven (the invariant `Health + DrainedHealth
		// <= MaxHealth` is restored), since the bar's dark region
		// represents debt that would be repaid into bright HP — and
		// you've already paid yourself up to the cap.
		float before = _health;
		_health = Mathf.Min(MaxHealth, _health + amount);
		_drainedHealth = Mathf.Min(_drainedHealth, Mathf.Max(0f, MaxHealth - _health));
		float restored = _health - before;
		if (overflow)
		{
			float bonusBefore = _bonusHealth;
			_bonusHealth = Mathf.Max(_bonusHealth, Mathf.Min(MaxBonusHealth, _bonusHealth + amount - restored));
			restored += _bonusHealth - bonusBefore;
		}
		if (restored > 0f)
		{
			GameClient.Current?.onHeal?.Invoke(GlobalPosition, restored, EHudTextType.HealLight);
		}
	}

	// Health loss from a hit or a DoT: the overflow above MaxHealth goes first,
	// then health, clamped at 0.
	private void LoseHealth(float amount)
	{
		if (amount <= 0f)
		{
			return;
		}
		float fromBonus = Mathf.Min(_bonusHealth, amount);
		_bonusHealth -= fromBonus;
		_health = Mathf.Max(0f, _health - (amount - fromBonus));
	}

	// IActionActor — press-time blood gate. Non-mutating peek. Costs of 0
	// or less always pass; otherwise refuses when the cost would drop HP
	// to 0, so a drain can never kill the actor directly.
	public bool HasBlood(float amount)
	{
		if (amount <= 0f)
		{
			return true;
		}
		return _health > amount;
	}

	// IActionActor — unconditional spend at EnterActive. Subtracts from
	// current HP, adds to _drainedHealth, and re-arms the single shared
	// regen delay (PlayerData.bloodRegenDelay). Mirrors armor: every
	// drain pushes _bloodRegenStartMs forward so chained spells hold
	// regen back until the player stops drawing.
	public void DrainBlood(float amount)
	{
		if (amount <= 0f || data == null)
		{
			return;
		}
		float fromBonus = Mathf.Min(_bonusHealth, amount);
		_bonusHealth -= fromBonus;
		_health -= amount - fromBonus;
		_drainedHealth += amount - fromBonus;
		ulong now = _world?.GameTimeMs ?? 0;
		_bloodRegenStartMs = now + (ulong)(data.bloodRegenDelay * 1000f);
	}

	// Per-tick refund. No-op while _drainedHealth is empty or before the
	// shared delay elapses; otherwise pays back bloodRegenSpeed * dt to
	// _health and shrinks _drainedHealth by the same amount so the bright
	// and dark HUD zones meet seamlessly.
	private void TickBloodDrain(float dt)
	{
		if (_drainedHealth <= 0f || data == null)
		{
			return;
		}
		ulong now = _world?.GameTimeMs ?? 0;
		if (now < _bloodRegenStartMs)
		{
			return;
		}
		float refund = Mathf.Min(_drainedHealth, data.bloodRegenSpeed * dt);
		_drainedHealth -= refund;
		_health = Mathf.Min(MaxHealth, _health + refund);
	}

	// Sums maxArmor across the equipped armor slots — armor is gear, never
	// innate. Current armor is capped at the new max — unequipping
	// a piece can only shrink the available pool, it never grants free armor.
	// Increases leave the current value alone so the recharge logic owns the
	// climb back up to the new max.
	private void RecalculateMaxArmor()
	{
		float total = 0f;
		if (_inventory != null)
		{
			AccumulateArmor(EInventorySlot.Helmet, ref total);
			AccumulateArmor(EInventorySlot.Armor, ref total);
		}
		_maxArmor = total;
		if (_armor > _maxArmor)
		{
			_armor = _maxArmor;
		}
	}

	private void AccumulateArmor(EInventorySlot slot, ref float total)
	{
		if (_inventory.GetEquipped(slot) is ArmorState armor && armor.data != null)
		{
			total += armor.ComposeMaxArmor();
		}
	}

	// Use a carried `kind` tool once (Inventory.FindTool) and wear it. False, with
	// nothing worn, when the member carries none.
	public bool UseTool(EToolKind kind)
	{
		ItemState tool = _inventory?.FindTool(kind, out _);
		if (tool == null)
		{
			return false;
		}
		WearTool(tool, kind);
		return true;
	}

	// Wear `item` by its use as a `kind` tool. Items without durability don't wear.
	public void WearTool(ItemState item, EToolKind kind)
	{
		ToolUse use = item?.data?.FindToolUse(kind);
		if (use != null && use.wear > 0f && item is GearState gear)
		{
			WearGear(gear, use.wear);
		}
	}

	// The one way the player wears gear (see GearState), so every piece plays
	// its cue on the use that tips it into worn or broken.
	public void WearGear(GearState gear, float amount = 1f)
	{
		if (gear == null || !gear.Wears)
		{
			return;
		}
		float warningFraction = Sim.SimData.durabilityWarningFraction;
		GearState.ECondition before = gear.Condition(warningFraction);
		gear.Wear(amount);
		GearState.ECondition after = gear.Condition(warningFraction);
		if (after == GearState.ECondition.Broken && before != after)
		{
			SpawnWorldEffect(_durabilityBrokenFx);
			string name = Sim?.WorldState?.SimState?.GetItemDisplayName(gear) ?? gear.data.displayName.ToString();
			GameClient.Current?.onHudText?.Invoke(GlobalPosition, Loc.Format(Loc.Keys.item_broken, name), EHudTextType.Info);
		}
		else if (after == GearState.ECondition.Worn && before == GearState.ECondition.Sound)
		{
			SpawnWorldEffect(_durabilityWarningFx);
		}
	}

	// Armor wears by the damage its pool soaks, shared between the worn pieces
	// by how much of the pool each one contributes.
	private void WearArmor(float absorbed)
	{
		if (_inventory == null || absorbed <= 0f)
		{
			return;
		}
		ArmorState helmet = _inventory.GetEquipped(EInventorySlot.Helmet) as ArmorState;
		ArmorState body = _inventory.GetEquipped(EInventorySlot.Armor) as ArmorState;
		float helmetShare = helmet?.ComposeMaxArmor() ?? 0f;
		float bodyShare = body?.ComposeMaxArmor() ?? 0f;
		float total = helmetShare + bodyShare;
		if (total <= 0f)
		{
			return;
		}
		WearGear(helmet, absorbed * helmetShare / total);
		WearGear(body, absorbed * bodyShare / total);
	}

	// Broken armor still soaks with what is left of the pool but never refills it.
	private bool IsWornArmorBroken()
	{
		if (_inventory == null)
		{
			return false;
		}
		return (_inventory.GetEquipped(EInventorySlot.Helmet) as ArmorState)?.IsBroken == true
			|| (_inventory.GetEquipped(EInventorySlot.Armor) as ArmorState)?.IsBroken == true;
	}

	// Compose a single stat across inherent PlayerData modifiers, the hosted
	// member's class modifiers, equipped armor modifiers, and active
	// status-effect modifiers. Seeds with the stat's neutral identity (1 for
	// multiplicative, 0 for additive) and folds each source. Multiplicative for
	// most stats, additive for the four additive ones (Camouflage / MaxStamina /
	// ColdResist / HeatResist) per StatModifierUtil.IsAdditive.
	public float ComposeStat(EStat stat)
	{
		// All four modifier sources read through their owners' managed mirrors —
		// this runs several times per physics tick (scent, wetness, night vision,
		// thermal, the Max* pools), so folding the Godot arrays directly meant
		// marshaling a Variant per entry per source per call.
		float value = StatModifierUtil.NeutralValue(stat);
		if (data != null)
		{
			value = StatModifierUtil.Fold(stat, data.ModifiersFlat, value);
		}
		if (Member != null)
		{
			value = StatModifierUtil.Fold(stat, Member.ModifiersFlat, value);
		}
		value = FoldGearStat(stat, value);
		value = _statusEffects?.FoldStat(stat, value) ?? value;
		return value * MemberStat(stat);
	}

	// What worn armor alone does to a stat, for the stats panel's gear section.
	public float ComposeGearStat(EStat stat) => FoldGearStat(stat, StatModifierUtil.NeutralValue(stat));

	private float FoldGearStat(EStat stat, float value)
	{
		value = AccumulateArmorStat(EInventorySlot.Helmet, stat, value);
		return AccumulateArmorStat(EInventorySlot.Armor, stat, value);
	}

	// The hosted party member's multiplicative contribution to a composed
	// stat (1 = neutral, or no member hosted). Folded into ComposeStat so the character sheet rides the same pipeline as gear
	// and status modifiers. Returns 1 for every stat the sheet doesn't map
	// (including all additive stats), so multiplying it in is always safe.
	// Melee strength is applied at the hit site (ItemEventHandlers.ResolveHit),
	// not here; health/stamina are pool bases, not composed stats.
	private float MemberStat(EStat stat)
	{
		if (Member is not PlayerState m)
		{
			return 1f;
		}
		switch (stat)
		{
			case EStat.Vision:
			case EStat.Hearing:
				return MemberAttribute(EStat.AttributePerception);
			case EStat.Noise:
			case EStat.Scent:
			{
				// Higher stealth = quieter / less scent, so it divides the
				// louder-is-higher Noise/Scent multipliers.
				float stealth = MemberAttribute(EStat.AttributeStealth);
				return stealth > 0f ? 1f / stealth : 1f;
			}
			case EStat.FortitudeResistance:
			{
				// Higher fortitude = smaller buildup multiplier = more resistant.
				float fortitude = MemberAttribute(EStat.AttributeFortitude);
				return fortitude > 0f ? 1f / fortitude : 1f;
			}
			case EStat.MoveSpeed:
				return MemberAttribute(EStat.AttributeSpeed);
			default:
				return 1f;
		}
	}

	// A sheet attribute as it stands: the member's authored value plus every
	// Attribute* offset (traits). 1 with no member hosted; never below 0.
	public float MemberAttribute(EStat attribute)
	{
		if (Member is not PlayerState m)
		{
			return 1f;
		}
		float authored = attribute switch
		{
			EStat.AttributeHealth => m.health,
			EStat.AttributeStrength => m.strength,
			EStat.AttributePerception => m.perception,
			EStat.AttributeStealth => m.stealth,
			EStat.AttributeFortitude => m.fortitude,
			EStat.AttributeSpeed => m.speed,
			_ => 1f,
		};
		return Mathf.Max(0f, authored + ComposeStat(attribute));
	}

	// Multiplicative compose of every TagModifier overlapping `mask`, across
	// all sources — used at hit-application sites (damage / armor-penetration
	// chance / blunt chip / knockback magnitude) and by the buildup resist.
	public float ComposeTagMul(EHitTag mask)
	{
		float product = 1f;
		if (data != null)
		{
			product = StatModifierUtil.FoldTags(mask, data.ModifiersFlat, product);
		}
		if (Member != null)
		{
			product = StatModifierUtil.FoldTags(mask, Member.ModifiersFlat, product);
		}
		product = FoldGearTags(mask, product);
		product = _statusEffects?.FoldTags(mask, product) ?? product;
		return product;
	}

	// ComposeGearStat's twin for hit tags.
	public float ComposeGearTagMul(EHitTag mask) => FoldGearTags(mask, 1f);

	private float FoldGearTags(EHitTag mask, float product)
	{
		product = AccumulateArmorTags(EInventorySlot.Helmet, mask, product);
		return AccumulateArmorTags(EInventorySlot.Armor, mask, product);
	}

	// Scale on a combat buildup feeding an effect of `family` (<1 = resistant):
	// the family's TagModifiers, general FortitudeResistance (which carries the
	// member's fortitude), and the Armor upgrade's level resist. The Armor
	// upgrade also reduces direct hits (ApplyResistance), never a landed DoT.
	public float ComposeBuildupResistance(EHitTag family)
	{
		return ComposeTagMul(family) * ComposeStat(EStat.FortitudeResistance) * IncomingLevelResist;
	}

	// Maps a data-authored ETraitCondition to this player's live state for the
	// conditional-modifier fold (ConditionalModifierData). Handed to the
	// StatusEffectController as its condition evaluator, it's consulted at
	// stat-compose time so a trait's situational bonus blinks on/off with the
	// condition without churning the effect list. Unknown conditions read false.
	// `_evaluatingStaminaCondition` guards the StaminaBelowFraction branch: it reads
	// MaxStamina, which composes status effects (a conditional MaxStamina trait like
	// Empathetic among them) and could otherwise recurse; on reentry we treat the
	// condition as unmet rather than loop.
	private bool _evaluatingStaminaCondition;

	private bool EvaluateTraitCondition(ETraitCondition condition, float parameter)
	{
		switch (condition)
		{
			case ETraitCondition.StaminaBelowFraction:
				if (_evaluatingStaminaCondition)
				{
					return false;
				}
				_evaluatingStaminaCondition = true;
				float max = MaxStamina;
				_evaluatingStaminaCondition = false;
				return max > 0f && _stamina < max * parameter;
			default:
				return false;
		}
	}

	// EStat.Slowed as applied: an impairment only, so a stray bonus can't speed anything up.
	public float SlowedMultiplier() => Mathf.Clamp(ComposeStat(EStat.Slowed), 0f, 1f);

	// Summed GearData.weight across every equipment slot.
	public float EquippedWeight()
	{
		if (_inventory == null) { return 0f; }
		float total = 0f;
		for (EInventorySlot slot = EInventorySlot.None + 1; slot < EInventorySlot.Count; slot++)
		{
			total += (_inventory.GetEquipped(slot)?.data as GearData)?.weight ?? 0f;
		}
		return total;
	}

	private float AccumulateArmorStat(EInventorySlot slot, EStat stat, float value)
	{
		if (_inventory == null) { return value; }
		if (_inventory.GetEquipped(slot) is ArmorState armor && armor.data != null)
		{
			value = StatModifierUtil.Fold(stat, armor.data.ModifiersFlat, value);
		}
		return value;
	}

	private float AccumulateArmorTags(EInventorySlot slot, EHitTag mask, float product)
	{
		if (_inventory == null) { return product; }
		if (_inventory.GetEquipped(slot) is ArmorState armor && armor.data != null)
		{
			product = StatModifierUtil.FoldTags(mask, armor.data.ModifiersFlat, product);
		}
		return product;
	}

	// Composite cold / heat resistance from every equipped armor piece plus
	// every active status effect. Used by the temperature path to shift the
	// cold/hot trigger thresholds.
	public void GetThermalResistances(out float coldResistance, out float heatResistance)
	{
		coldResistance = ComposeStat(EStat.ColdResist);
		heatResistance = ComposeStat(EStat.HeatResist);
	}

	// Scale on full run and swim speed (not sneak or tired) and on dash distance from the weight of
	// equipped gear (SimData.weightSpeedModifier / weightDashDistanceModifier).
	public float WeightSpeedMultiplier() => WeightMultiplier(_world?.SimData?.weightSpeedModifier ?? 0f);
	public float WeightDashDistanceMultiplier() => WeightMultiplier(_world?.SimData?.weightDashDistanceModifier ?? 0f);

	private float WeightMultiplier(float perUnit)
	{
		return Mathf.Max(0f, 1f + PenalizedWeight() * perUnit);
	}

	// Total equipped weight over SimData.minWeightPenalty — the part that costs
	// stamina, speed and dash distance.
	public float PenalizedWeight()
	{
		return Mathf.Max(0f, EquippedWeight() - (_world?.SimData?.minWeightPenalty ?? 0f));
	}

	// Pushes the armor recharge window out whenever damage actually touches
	// armor — a direct hit OR a status DoT that chips it (e.g. burn). Damage
	// that fully bypasses armor (poison / heals, armorPenetration=1) never gets
	// here, so it can't stall recovery. `hasArmorLeft` true => a chip landed but
	// armor survived, use the short delay; false => armor is (or already was)
	// empty, use the long recover window and fire the depleted one-shot on the
	// transition. Called even when armor was already at zero so sustained armor
	// damage keeps the recover window from starting mid-fight.
	private void RefreshArmorRecharge(bool hasArmorLeft)
	{
		ulong now = _world?.GameTimeMs ?? 0;
		if (hasArmorLeft)
		{
			_armorDepleted = false;
			_armorRechargeStartMs = now + (ulong)(data.armorRechargeDelay * 1000f);
		}
		else
		{
			if (!_armorDepleted)
			{
				_armorDepleted = true;
				SpawnWorldEffect(_armorDepletedFx);
			}
			_armorRechargeStartMs = now + (ulong)(data.armorRecoverTime * 1000f);
		}
		_armorRecharging = false;
	}

	private void TickArmor(float dt)
	{
		// MaxArmor (not the raw _maxArmor equipment sum) so a MaxArmor stat
		// modifier actually expands the rechargeable pool, not just the readout.
		float maxArmor = MaxArmor;
		if (maxArmor <= 0f || _armor >= maxArmor || IsWornArmorBroken())
		{
			return;
		}
		ulong now = _world?.GameTimeMs ?? 0;
		if (now < _armorRechargeStartMs)
		{
			return;
		}
		if (!_armorRecharging)
		{
			_armorRecharging = true;
			SpawnWorldEffect(_armorDepleted ? _armorRecoverStartFx : _armorRechargeStartFx);
		}
		// Rate derived from the current max so a full refill always takes
		// armorRechargeTime seconds, whatever armor the player has equipped (and
		// so a +MaxArmor buff doesn't slow the refill). armorRechargeDelay /
		// armorRecoverTime stay as flat timing.
		float rechargeTime = data.armorRechargeTime;
		float speed = rechargeTime > 0f ? maxArmor / rechargeTime : 0f;
		_armor = Mathf.Min(maxArmor, _armor + speed * dt);
		if (_armor >= maxArmor)
		{
			_armorDepleted = false;
		}
	}

	// The shield whose guard is currently raised — non-null only while the player
	// is sneaking with a guard (the shield, else bare hands). The crouch is the guard stance: the
	// guard absorbs only while sneaking, but recharges between crouches
	// (TickShieldGuard) so it's topped up for the next block.
	private ShieldState GetRaisedShield()
	{
		if (!_sneaking)
		{
			return null;
		}
		// Re-engage cooldown after stopping a block: the guard is down (no soak,
		// no parry) even while re-crouched until it elapses.
		if ((_world?.GameTimeMs ?? 0) < _blockCooldownEndMs)
		{
			return null;
		}
		// A broken shield guards nothing, and does not fall back to bare hands.
		ShieldState shield = GetShieldOrUnarmed();
		return shield?.data != null && shield.data.CanGuard && !shield.IsBroken ? shield : null;
	}

	// True while a well-timed parry would deflect an incoming blow: the guard is
	// raised, the crouch's parry window is still open, and the guard is off its
	// recharge cooldown — the same gate OnHurtBoxHit checks (minus the per-hit
	// damage cap). Read by the HUD.
	public bool IsParryWindowActive
	{
		get
		{
			if (_parryDeadlineMs == 0 || (_world?.GameTimeMs ?? 0) >= _parryDeadlineMs)
			{
				return false;
			}
			ShieldState shield = GetRaisedShield();
			return shield != null && IsGuardReadyToParry(shield);
		}
	}

	// True when a parry is *possible* — the equipped shield can parry and its guard
	// is off its recharge cooldown — whether or not the crouch's window is open.
	// Read by the HUD to show "parry available" before the window opens.
	public bool IsParryReady
	{
		get
		{
			ShieldState shield = GetShieldOrUnarmed();
			return shield?.data != null && shield.data.CanParry && !shield.IsBroken && IsGuardReadyToParry(shield);
		}
	}

	// Opens the parry window on the frame a sneak-block begins (rising edge of
	// _sneaking, from ProcessInput). A well-timed block before the deadline fully
	// negates the blow and counter-strikes (OnHurtBoxHit → TryParry).
	private void BeginSneakBlock()
	{
		_parryDeadlineMs = 0;
		ShieldState shield = GetRaisedShield();
		if (shield == null)
		{
			// A crouch inside the re-engage cooldown (or with no shield) stays
			// silent, so the cue reliably means "the block is up".
			return;
		}
		SpawnWorldEffect(_blockStartFx);
		if (shield.data.CanParry)
		{
			_parryDeadlineMs = (_world?.GameTimeMs ?? 0) + (ulong)shield.data.parryTimeMs;
		}
	}

	// Fires the subtle "too late to parry" cue on the tick the parry window
	// elapses, consuming the deadline so it's a one-shot (a successful parry
	// zeroed it already). Silent when the guard isn't up at expiry.
	private void TickParryWindow()
	{
		if (_parryDeadlineMs == 0 || (_world?.GameTimeMs ?? 0) < _parryDeadlineMs)
		{
			return;
		}
		bool guardUp = GetRaisedShield() != null;
		_parryDeadlineMs = 0;
		if (guardUp)
		{
			SpawnWorldEffect(_parryWindowEndFx);
		}
	}

	// Level scale shared by the parry cap and the counter-strike: the shield's
	// composed level and the Melee forge upgrade's curve, so parry keeps pace with
	// level-scaled mob damage.
	private float ShieldLevelScale(ShieldState shield)
	{
		return shield.LevelMultiplier * OutgoingLevelScale(EInventorySlot.Shield);
	}

	private float EffectiveMaxParryDamage(ShieldState shield)
	{
		if (shield?.data == null || shield.data.maxParryDamage <= 0f)
		{
			return 0f;
		}
		return shield.data.maxParryDamage * ShieldLevelScale(shield);
	}

	// The guard is free to parry once it's off its recharge delay, which every
	// guard-touching hit and every parry push into the future — so parry and the
	// passive pool share one cooldown.
	private bool IsGuardReadyToParry(ShieldState shield)
	{
		return shield != null && (_world?.GameTimeMs ?? 0) >= shield.guardRechargeStartMs;
	}

	// A parry spends no pool (it negated the hit itself), only the guard's
	// readiness: it re-arms the recharge delay.
	private void SpendParryGuard(ShieldState shield)
	{
		ulong now = _world?.GameTimeMs ?? 0;
		shield.guardRechargeStartMs = now + (ulong)(shield.data.guardRechargeDelay * 1000f);
	}

	// Routes the armor-touchable slice of an incoming hit through the raised
	// shield's guard before central armor. Overflow model: the guard absorbs up to
	// its remaining charge and passes only the unabsorbed overflow on, so a partial
	// block genuinely reduces what armor/health take. `absorbable` is lowered by
	// the absorbed damage; the return is the pool consumed (> 0 whenever the guard
	// stopped anything, so the caller shows "BLOCKED!" on a partial block). Any
	// guard-touchable hit re-arms the recharge delay — even at an empty pool — while
	// a fully-bypassing hit (absorbable == 0) leaves it alone. Null shield no-ops.
	private float AbsorbShieldBlock(ShieldState shield, ref float absorbable, float blunt)
	{
		if (shield == null || absorbable <= 0f)
		{
			return 0f;
		}
		ulong now = _world?.GameTimeMs ?? 0;
		shield.guardRechargeStartMs = now + (ulong)(shield.data.guardRechargeDelay * 1000f);
		if (shield.guard <= 0f)
		{
			return 0f;
		}
		float blockDamage = absorbable * (1f + blunt);
		if (blockDamage <= shield.guard)
		{
			shield.guard -= blockDamage;
			absorbable = 0f;
			return blockDamage;
		}
		// The guard breaks: convert the consumed pool back to damage units (undo
		// the blunt multiplier) so the leftover `absorbable` is the true overflow.
		float absorbed = shield.guard;
		absorbable -= absorbed / (1f + blunt);
		shield.guard = 0f;
		return absorbed;
	}

	// Per-tick guard recharge, independent of central armor's. Runs whether or not
	// the guard is raised, so it refills between crouches. The HUD bar carries the
	// feedback.
	private void TickShieldGuard(float dt)
	{
		ShieldState shield = GetShieldOrUnarmed();
		if (shield?.data == null)
		{
			return;
		}
		float max = shield.data.guardArmor;
		if (max <= 0f || shield.guard >= max)
		{
			return;
		}
		if ((_world?.GameTimeMs ?? 0) < shield.guardRechargeStartMs)
		{
			return;
		}
		// Rate derived from the pool size so a full refill takes guardRechargeTime
		// seconds regardless of capacity.
		float rechargeTime = shield.data.guardRechargeTime;
		float speed = rechargeTime > 0f ? max / rechargeTime : 0f;
		shield.guard = Mathf.Min(max, shield.guard + speed * dt);
	}

	// Everything this member holds whose deadline has passed: status effects and
	// spoiled food cohorts in the inventory. Run for every member by
	// Sim.SweepDeadlines — idle members don't tick their own effects — so the
	// wake's autosave never records what is already over. Collect-then-remove so
	// Inventory.Remove (which mutates slots and fires onChanged) isn't called
	// mid-enumeration.
	public void ExpireDue(ulong nowMs, double nowClock)
	{
		_statusEffects.ExpireDue(nowMs, nowClock);
		if (_inventory == null)
		{
			return;
		}
		_inventory.RefreshCapacity();
		System.Collections.Generic.List<ItemState> expired = null;
		foreach (ItemState item in _inventory.EnumerateAll())
		{
			// A half-spoiled pile loses only its old batch; the item is pulled once
			// its last cohort is gone.
			item.PruneExpired(nowClock);
			if (item.stackCount <= 0)
			{
				(expired ??= new System.Collections.Generic.List<ItemState>()).Add(item);
			}
		}
		if (expired == null)
		{
			return;
		}
		foreach (ItemState item in expired)
		{
			_inventory.Remove(item);
		}
	}

	// IActionActor — press-time stamina gate. Non-mutating peek. Same rule as
	// the dash: any positive stamina affords the whole cost, and the spend
	// overdraws into the negative. Costs of 0 or less always pass.
	public bool HasStamina(float amount)
	{
		if (amount <= 0f)
		{
			return true;
		}
		return _stamina > 0f;
	}

	// IActionActor — unconditional spend at EnterActive. Allowed to drive
	// stamina negative; sprint / swim gating already keys off `_stamina <= 0`
	// and the recharge tick re-fills from negative without special handling.
	// Arms the recharge delay so a heavy action doesn't begin refilling
	// immediately after firing.
	public void ConsumeStamina(float amount)
	{
		if (amount <= 0f)
		{
			return;
		}
		SpendStamina(amount);
	}

	// Every stamina spend — actions, the dash, sprint and swim drain. Overdraws
	// into the negative, re-arms the recharge delay, and costs the needs meters.
	private void SpendStamina(float amount)
	{
		_stamina -= amount;
		ulong now = _world?.GameTimeMs ?? 0;
		_staminaRechargeStartMs = now + (ulong)(data.staminaRechargeDelay * 1000f);
		SpendNeedsForStamina(amount);
	}

	// IActionActor — refill stamina from the stamina-on-hit weapon mod. Clamped at
	// the current cap. Unlike ConsumeStamina it leaves the recharge delay alone, so
	// a landed hit tops up without stalling the passive refill.
	public void RestoreStamina(float amount)
	{
		if (amount <= 0f)
		{
			return;
		}
		_stamina = Mathf.Min(MaxStamina, _stamina + amount);
	}

	private void TickStamina(float dt)
	{
		float max = MaxStamina;
		// The cap shrinks as a MaxStamina effect expires or the needs meters
		// drain. Clamp before the recharge
		// early-out so a higher-than-cap value comes back down to the new max.
		if (_stamina > max)
		{
			_stamina = max;
		}
		if (max <= 0f || _stamina >= max)
		{
			return;
		}
		ulong now = _world?.GameTimeMs ?? 0;
		if (now < _staminaRechargeStartMs)
		{
			return;
		}
		// staminaRechargeTime is the 0-to-full duration; convert to a flat
		// per-second rate. A partial spend then refills proportionally faster.
		float rechargeTime = data.staminaRechargeTime;
		float rate = rechargeTime > 0f ? max / rechargeTime : max;
		_stamina = Mathf.Min(max, _stamina + rate * dt);
	}

	// Swimming + active move input drains stamina at a flat per-second rate
	// and re-arms the recharge delay each tick (mirrors the dash pattern:
	// spend is unconditional, stamina is allowed to go negative, movement is
	// never gated on it).
	private void TickSwimStamina(float dt)
	{
		if (data == null || _waterState != EWaterState.Swimming)
		{
			return;
		}
		if (_inputMove.LengthSquared() <= 0.0001f)
		{
			return;
		}
		SpendStamina(data.swimStaminaDrainPerSecond * dt);
	}

	// Resolves _sprinting for this tick and drains for it. Runs before the
	// speed table reads _sprinting. The sprint is on foot only and waits for
	// the dash itself to finish; running dry drops the latch, so recovering
	// stamina while still holding Dash does not restart it.
	private void TickSprint(float dt)
	{
		if (_sprintArmed && _stamina <= 0f)
		{
			_sprintArmed = false;
		}
		_sprinting = _sprintArmed
			&& data != null
			&& _health > 0f
			&& _dashTimeRemaining <= 0f
			&& !_sneaking
			&& _hitstunTime <= 0f
			&& _waterState != EWaterState.Swimming
			&& _mount == null
			&& _curInteractive == null
			&& !Climbing
			&& !Mantling
			&& _inputMove.LengthSquared() > 0.0001f;
		if (!_sprinting)
		{
			return;
		}
		SpendStamina(data.sprintStaminaDrainPerSecond * dt);
	}

	// Fires the out-of-breath one-shot on the positive→exhausted crossing.
	// Run after the stamina drains/recharge each tick so it reads the settled
	// value. The latch clears only once stamina climbs back above zero, so the
	// gasp plays once per exhaustion instead of every frame the bar is empty.
	private void TickStaminaExhaustion()
	{
		bool exhausted = _stamina <= 0f;
		if (exhausted && !_staminaExhausted)
		{
			SpawnVoiceSelf(_voice?.outOfBreath);
		}
		_staminaExhausted = exhausted;
	}
}
