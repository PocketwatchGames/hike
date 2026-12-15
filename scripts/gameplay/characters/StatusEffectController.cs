using Godot;
using System;
using System.Collections.Generic;

// Per-actor status-effect manager shared by Player and Mob. Owns the live
// list, ticks per-second damage chunks, prunes expired effects, and runs the
// per-effect fx lifecycle (start one-shot, looping middle, end one-shot) so
// both actor classes stay in sync. Player and Mob each own an instance and
// expose thin pass-through methods for their callers (HUD, hit handling,
// thermal logic, wet trigger).
public class StatusEffectController
{
	// Per-effect buildup meter. Keyed by StatusEffectData reference so multiple
	// damage sources feeding the same effect (a poison sword + a poison cloud)
	// share one pool on the receiver. Allocated lazily — entries appear when
	// the first contribution lands.
	//
	// `armedInstance` is used only by ContinuousArm effects (Wet) — the meter
	// IS the effect intensity, so the controller holds onto the live state
	// it armed so it can release it when the meter falls below disarmThreshold.
	// Null for ThresholdCross effects, which produce discrete stacked instances
	// instead of a single meter-driven one.
	private class BuildupState
	{
		public float amount;
		public ulong decayStartMs;
		public StatusEffectState armedInstance;
	}

	readonly Node3D _actor;
	readonly Sim _world;
	// (signed health delta, armor penetration in [0, 1]). ArmorPenetration is
	// meaningful only for the damage path (delta < 0): it splits the chunk
	// between armor chip and direct HP loss. Heals (delta > 0) ignore it.
	readonly Action<float, float, EHitTag> _applyHealthDelta;
	// The owning actor's full resistance to buildup of a status family (<1 =
	// resistant): its TagModifiers for the family, FortitudeResistance, and its
	// defensive level. The actor owns the inherent / armor sources, so the
	// controller asks rather than sums. Only buildup is resisted — a landed
	// effect's DoT ticks at full strength. Null = no resistance (item-side).
	readonly Func<EHitTag, float> _buildupResistance;
	// (max-health drain amount). Reduces the actor's MAXIMUM health, clamping
	// current health down to follow and killing the actor when max hits 0. Null
	// on actors that don't model a drainable max (items, and the player today —
	// only the Mob controller wires it). Kept separate from _applyHealthDelta so
	// max decay never routes through the damage/DoT path (no floating number).
	readonly Action<float> _applyMaxHealthDelta;
	// Evaluates an authored ETraitCondition against the owning actor's live state
	// (stamina fraction, party) so conditionalModifiers fold in only while active.
	// Null on actors that don't carry conditional traits (Mob, item-side
	// controllers) — those skip every conditional group. See Player.EvaluateTraitCondition.
	readonly Func<ETraitCondition, float, bool> _conditionActive;
	// Live current-max-health accessor. Drives every percent-of-max path:
	// DamageOverTimeData.fractionMaxHealthPerSecond (sunburn) and the hazard proc /
	// dot bands. Wired by Player and Mob; null on item-side controllers, where those
	// paths go inert.
	readonly Func<float> _maxHealth;
	readonly List<StatusEffectState> _statusEffects = new();
	readonly Dictionary<StatusEffectData, BuildupState> _buildups = new();
	// Rendered-visibility gate for every loop fx, driven by the owning actor
	// (Mob.UpdateVisibility) so a status loop hides when the body is culled by
	// perception. Stays true for actors that never drive it (the player). Cached
	// so Add can apply it to a loop spawned while the actor is already hidden.
	bool _loopFxVisible = true;

	// What the actor's surroundings do to fire on it. See SetFireExposure.
	bool _submerged;
	float _burnOutSpeed = 1f;

	public IReadOnlyList<StatusEffectState> StatusEffects => _statusEffects;

	// `actor` and `applyHealthDelta` may be null for item-owned controllers
	// (ArmorState.statusEffects etc.) — items have no world position to spawn
	// fx at and no health to chip away. `world` may also be null; the meter
	// machinery falls back to a zero game-time which is fine for ContinuousArm
	// (it doesn't read time) and degrades gracefully for ThresholdCross decay.
	public StatusEffectController(Node3D actor, Sim sim, Action<float, float, EHitTag> applyHealthDelta, Func<EHitTag, float> buildupResistance = null, Action<float> applyMaxHealthDelta = null, Func<ETraitCondition, float, bool> conditionActive = null, Func<float> maxHealth = null)
	{
		_actor = actor;
		_world = sim;
		_applyHealthDelta = applyHealthDelta;
		_buildupResistance = buildupResistance;
		_applyMaxHealthDelta = applyMaxHealthDelta;
		_conditionActive = conditionActive;
		_maxHealth = maxHealth;
	}

	public bool Contains(StatusEffectState state) => state != null && _statusEffects.Contains(state);

	// True iff at least one live state of `data` exists on this actor. Cheap
	// reference-equality scan; used by callers (Mob's "dizzy?" anim / behavior
	// gating) that hold an [Export] StatusEffectData ref instead of a state
	// handle.
	public bool HasActive(StatusEffectData data)
	{
		if (data == null)
		{
			return false;
		}
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			if (_statusEffects[i]?.data == data)
			{
				return true;
			}
		}
		return false;
	}

	// True if any active effect is dealing positive damage-over-time (poison,
	// burning, bleeding, ...). Heals are authored as negative damagePerSecond,
	// so they don't count. Read by NoDamagingEffectRequirement to refuse "rest"
	// actions while the actor is taking damage over time.
	public bool HasDamagingEffect
	{
		get
		{
			for (int i = 0; i < _statusEffects.Count; i++)
			{
				StatusEffectState s = _statusEffects[i];
				if (s?.data?.dot != null && (s.data.dot.damagePerSecond > 0f || s.data.dot.fractionMaxHealthPerSecond > 0f))
				{
					return true;
				}
			}
			return false;
		}
	}

	// True when any active effect's `incapacitates` flag is set. Read by Mob
	// to suppress AI / yells while in a heavy CC state (dizzy today; future
	// frozen / knocked-down compose freely without Mob needing to know about
	// each one). Walks the list on access for the same reason every other
	// accumulator does — refcounts add Add/Remove/Clear bug surface for a
	// list that's typically < 10 entries.
	public bool Incapacitated
	{
		get
		{
			for (int i = 0; i < _statusEffects.Count; i++)
			{
				if (_statusEffects[i]?.data?.incapacitates == true)
				{
					return true;
				}
			}
			return false;
		}
	}

	// --- Wielder upgrade source (forge weapon upgrades) ---
	// A wielder points its equipped weapon's controller at its own controller so the
	// WeaponMod* reads below also fold in the wielder's slot-matching forge upgrades
	// (a Flaming edge, Venomous tips). The upgrade effect lives on the WIELDER — never
	// composed onto the weapon item, which would mutate the shared inventory item and
	// persist through save/load (EntitySerializer writes an item's statusEffects). Set
	// per wield with the weapon's slot (see Player.TryStartWeaponAction); null folds in
	// nothing (mob weapons, un-wielded items). Upgrade mods aren't index-scoped — an
	// upgrade modifies every attack the weapon makes, unless it is chargedOnly — so
	// ForEachWielderUpgradeMod skips the ModReachesCharge gate the weapon's own mods use.
	private StatusEffectController _wielderUpgradeSource;
	private EUpgradeSlot _wielderUpgradeSlot;

	public void SetWielderUpgradeSource(StatusEffectController wielder, EUpgradeSlot slot)
	{
		_wielderUpgradeSource = wielder;
		_wielderUpgradeSlot = slot;
	}

	// The mods of the round this weapon is firing (AmmoData.ModSource), folded in
	// beside its own. Set on every round spend (ItemEventHandlers.SpendShotRounds),
	// so it always names the round of the shot being resolved; null = none.
	private StatusEffectController _loadedRoundSource;

	public void SetLoadedRoundSource(StatusEffectController round)
	{
		_loadedRoundSource = round;
	}

	// Invoke `fold` for each of the wielder's active upgrade weaponMods applied to
	// this weapon's slot (appliedUpgradeSlot). No-op when no wielder source is set.
	private void ForEachWielderUpgradeMod(WeaponModTier tier, System.Action<WeaponModData> fold, bool allCharges)
	{
		StatusEffectController src = _wielderUpgradeSource;
		if (src == null || _wielderUpgradeSlot == EUpgradeSlot.None)
		{
			return;
		}
		for (int i = 0; i < src._statusEffects.Count; i++)
		{
			StatusEffectState s = src._statusEffects[i];
			WeaponModData mod = s?.data?.weaponMod;
			if (mod != null && s.appliedUpgradeSlot == _wielderUpgradeSlot && (allCharges || ReachesChargedScope(mod, tier)))
			{
				fold(mod);
			}
		}
	}

	// Invoke `fold` for every weapon mod that applies at charge tier `tier`:
	// this actor's own composed mods that reach the tier (ModReachesCharge), the
	// loaded round's mods (same rule), plus the wielder's slot-matching forge
	// upgrade mods (not index-scoped). Any kind is skipped off a charged tier when
	// it is chargedOnly. The single walk behind every WeaponMod* read below. Pass
	// allCharges: true to skip the tier gate — the idle-fx visual rides the weapon
	// at rest, independent of tier.
	private void ForEachWeaponMod(WeaponModTier tier, System.Action<WeaponModData> fold, bool allCharges = false)
	{
		ForEachOwnWeaponMod(tier, fold, allCharges);
		_loadedRoundSource?.ForEachOwnWeaponMod(tier, fold, allCharges);
		ForEachWielderUpgradeMod(tier, fold, allCharges);
	}

	private void ForEachOwnWeaponMod(WeaponModTier tier, System.Action<WeaponModData> fold, bool allCharges)
	{
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectState s = _statusEffects[i];
			WeaponModData mod = s?.data?.weaponMod;
			if (mod == null || (!allCharges && (!ModReachesCharge(s, tier.index) || !ReachesChargedScope(mod, tier))))
			{
				continue;
			}
			fold(mod);
		}
	}

	// A chargedOnly mod acts only on a tier the attacker had to hold to reach.
	private static bool ReachesChargedScope(WeaponModData mod, WeaponModTier tier)
	{
		return !mod.chargedOnly || tier.charged;
	}

	// True when any active weapon mod reaching charge tier `tier` sets
	// projectilesDetonateOnContact (the "Fragile" mod).
	public bool ProjectilesDetonateOnContact(WeaponModTier tier)
	{
		bool detonate = false;
		ForEachWeaponMod(tier, mod => detonate |= mod.projectilesDetonateOnContact);
		return detonate;
	}

	// Largest projectilePierceCount among active weapon mods reaching charge tier
	// `tier` (0 if none); DoProjectile maxes it against the event's base.
	public int ProjectilePierceCount(WeaponModTier tier)
	{
		int max = 0;
		ForEachWeaponMod(tier, mod => { if (mod.projectilePierceCount > max) { max = mod.projectilePierceCount; } });
		return max;
	}

	// Largest vampiric (lifesteal) fraction among active weapon mods reaching
	// charge tier `tier` (0 if none); the melee/hitscan handlers heal the
	// attacker by this fraction of the health damage a landed hit deals.
	public float Vampiric(WeaponModTier tier)
	{
		float max = 0f;
		ForEachWeaponMod(tier, mod => { if (mod.vampiric > max) { max = mod.vampiric; } });
		return max;
	}

	// Largest flat stamina-on-hit refund among active weapon mods reaching charge
	// tier `tier` (0 if none); the melee/hitscan/projectile handlers refill
	// the attacker by this many stamina points on each landed creature hit.
	public float StaminaOnHit(WeaponModTier tier)
	{
		float max = 0f;
		ForEachWeaponMod(tier, mod => { if (mod.staminaOnHit > max) { max = mod.staminaOnHit; } });
		return max;
	}

	// Buildup contributions every active weapon mod reaching charge tier
	// `tier` funnels into the struck target's meters (a Venomous mob's
	// Poison buildup, etc.). Returns null when no reaching mod authors any, so
	// the common no-mod hot path allocates nothing.
	public Godot.Collections.Array<StatusEffectBuildup> WeaponModOnHitBuildups(WeaponModTier tier)
	{
		Godot.Collections.Array<StatusEffectBuildup> result = null;
		ForEachWeaponMod(tier, mod =>
		{
			Godot.Collections.Array<StatusEffectBuildup> onHit = mod.onHitBuildups;
			if (onHit == null || onHit.Count == 0)
			{
				return;
			}
			result ??= new Godot.Collections.Array<StatusEffectBuildup>();
			for (int j = 0; j < onHit.Count; j++)
			{
				result.Add(onHit[j]);
			}
		});
		return result;
	}

	// Chain-lightning payloads on active weapon mods reaching charge tier
	// `tier` (the Shocking mod). Returns null when none reach, so the
	// common no-mod hot path allocates nothing.
	public Godot.Collections.Array<ChainLightningData> WeaponModChainLightning(WeaponModTier tier)
	{
		Godot.Collections.Array<ChainLightningData> result = null;
		ForEachWeaponMod(tier, mod =>
		{
			if (mod.chainLightning == null)
			{
				return;
			}
			result ??= new Godot.Collections.Array<ChainLightningData>();
			result.Add(mod.chainLightning);
		});
		return result;
	}

	// On-kill events on active weapon mods reaching charge tier `tier`
	// (the Explosive Corpse mod). Returns null when none reach, so the common
	// no-mod hot path allocates nothing.
	public Godot.Collections.Array<ItemEvent> WeaponModOnKillEvents(WeaponModTier tier)
	{
		Godot.Collections.Array<ItemEvent> result = null;
		ForEachWeaponMod(tier, mod =>
		{
			if (mod.onKillEvent == null)
			{
				return;
			}
			result ??= new Godot.Collections.Array<ItemEvent>();
			result.Add(mod.onKillEvent);
		});
		return result;
	}

	// Summed extra knockback distance (m/s) from active weapon mods reaching
	// charge tier `tier` (the Knockback mod); the melee/hitscan/projectile
	// paths add it to the hit's knockbackDistance. 0 if none reach.
	public float WeaponModKnockbackBonus(WeaponModTier tier)
	{
		float sum = 0f;
		ForEachWeaponMod(tier, mod => sum += mod.knockbackBonus);
		return sum;
	}

	// Summed extra knockback lockout (seconds) from active weapon mods reaching
	// charge tier `tier`; added to the hit's knockbackTime. 0 if none reach.
	public float WeaponModKnockbackTimeBonus(WeaponModTier tier)
	{
		float sum = 0f;
		ForEachWeaponMod(tier, mod => sum += mod.knockbackTimeBonus);
		return sum;
	}

	// Product of rangeScale across active weapon mods reaching `tier`; the handlers
	// multiply it into melee reach and into hitscan / projectile range. 1 if none.
	public float WeaponModRangeScale(WeaponModTier tier)
	{
		float product = 1f;
		ForEachWeaponMod(tier, mod => product *= mod.rangeScale);
		return product;
	}

	// Product of attackSpeed across active weapon mods reaching `tier`; the
	// ActionRunner divides the action's timeline by it. 1 if none.
	public float WeaponModAttackSpeed(WeaponModTier tier)
	{
		float product = 1f;
		ForEachWeaponMod(tier, mod => product *= mod.attackSpeed);
		return product;
	}

	// Summed bluntBonus from active weapon mods reaching `tier`; added to the hit's
	// blunt (armor chip). 0 if none reach.
	public float WeaponModBluntBonus(WeaponModTier tier)
	{
		float sum = 0f;
		ForEachWeaponMod(tier, mod => sum += mod.bluntBonus);
		return sum;
	}

	// Idle Fx scenes from every active weapon mod (the held-weapon visual a mod
	// adds, e.g. a Flaming sword's flame). NOT charge-filtered — the idle fx
	// rides the weapon at rest, independent of which tier would fire. Returns
	// null when no mod authors one, so the common no-mod case allocates nothing.
	public Godot.Collections.Array<PackedScene> WeaponModIdleFx()
	{
		Godot.Collections.Array<PackedScene> result = null;
		ForEachWeaponMod(WeaponModTier.None, mod =>
		{
			if (mod.idleFx == null)
			{
				return;
			}
			result ??= new Godot.Collections.Array<PackedScene>();
			result.Add(mod.idleFx);
		}, allCharges: true);
		return result;
	}

	// Projectile-loop Fx scenes from active weapon mods reaching charge tier
	// `tier` (a Flaming bow's flaming arrows). Layered on top of the
	// intrinsic trail authored as a child Fx of the projectile scene. Returns null when none
	// reach, so the common no-mod hot path allocates nothing.
	public Godot.Collections.Array<PackedScene> WeaponModProjectileFx(WeaponModTier tier)
	{
		Godot.Collections.Array<PackedScene> result = null;
		ForEachWeaponMod(tier, mod =>
		{
			if (mod.projectileFx == null)
			{
				return;
			}
			result ??= new Godot.Collections.Array<PackedScene>();
			result.Add(mod.projectileFx);
		});
		return result;
	}

	// On-attack projectile events from active weapon mods reaching charge tier
	// `tier` whose onAttackTrigger overlaps `trigger` (a "Seeking" sword's
	// homing missiles). The Melee / Hitscan handlers pass OnSwing for every
	// attack and add OnHit when it connects, then dispatch each event through
	// DoProjectile. Returns null when none reach, so the common no-mod hot path
	// allocates nothing.
	public Godot.Collections.Array<ItemEvent> WeaponModOnAttackEvents(WeaponModTier tier, EWeaponModAttackTrigger trigger)
	{
		Godot.Collections.Array<ItemEvent> result = null;
		ForEachWeaponMod(tier, mod =>
		{
			if (mod.onAttackEvent == null || (mod.onAttackTrigger & trigger) == 0)
			{
				return;
			}
			result ??= new Godot.Collections.Array<ItemEvent>();
			result.Add(mod.onAttackEvent);
		});
		return result;
	}

	// On-attack projectile mods carried as BODY status effects (a Fairy boon's
	// homing missiles) whose trigger overlaps `trigger` and whose onAttackSlot
	// matches `slot` (the equipped weapon slot the firing attack came from), so a
	// melee-slot boon and a ranged-slot boon stay distinct. A mod with onAttackSlot
	// == None matches any slot. Distinct from WeaponModOnAttackEvents: body mods
	// aren't charge-scoped (they fire on every attack regardless of weapon), and
	// the caller needs the mod itself to read its intrinsic projectileDamage —
	// there's no wielding weapon to resolve the event's damageProfileKey against.
	// Returns null when none, so the common no-boon hot path allocates nothing.
	public Godot.Collections.Array<WeaponModData> BodyOnAttackMods(EWeaponModAttackTrigger trigger, EInventorySlot slot)
	{
		Godot.Collections.Array<WeaponModData> result = null;
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			// Forge weapon upgrades (upgradeSlot != None) route through the wielded
			// weapon's WeaponMod* reads, folded by weapon slot — skip them on the body
			// path so a Seeking upgrade doesn't ALSO fire here (slot-agnostically), which
			// would double up its missiles and fire them with the wrong weapon.
			if (data == null || data.upgradeSlot != EUpgradeSlot.None)
			{
				continue;
			}
			WeaponModData mod = data.weaponMod;
			if (mod?.onAttackEvent == null || (mod.onAttackTrigger & trigger) == 0)
			{
				continue;
			}
			if (mod.onAttackSlot != EInventorySlot.None && mod.onAttackSlot != slot)
			{
				continue;
			}
			result ??= new Godot.Collections.Array<WeaponModData>();
			result.Add(mod);
		}
		return result;
	}

	// A composed weapon mod reaches a given firing charge tier when it's scoped
	// to every attack, or scoped to the specific tier being fired. A negative
	// chargeIndex (the weapon has no resolvable firing tier) only matches
	// AllAttacks mods.
	private static bool ModReachesCharge(StatusEffectState state, int chargeIndex)
	{
		return state.weaponModScope == EWeaponModScope.AllAttacks
			|| state.weaponModChargeIndex == chargeIndex;
	}

	// Composite vulnerability in [0, 1]. Composes per-effect contributions as
	// 1 - product(1 - v_i) so multiple vulnerabilities chain as independent
	// probabilities; any single effect with vulnerable=1 pins the result at
	// 1 (always crit on a triggered receiver). Attackers fold this into their
	// crit roll: `final = baseCrit + (1 - baseCrit) * vulnerable`.
	public float Vulnerable
	{
		get
		{
			float survival = 1f;
			for (int i = 0; i < _statusEffects.Count; i++)
			{
				StatusEffectData data = _statusEffects[i]?.data;
				if (data == null || data.vulnerable <= 0f)
				{
					continue;
				}
				survival *= 1f - Mathf.Clamp(data.vulnerable, 0f, 1f);
			}
			return 1f - survival;
		}
	}

	// Drop every active state whose data flags `incapacitates`. Called from
	// the hit pipeline as the generalized "any hit wakes a CC'd actor" rule.
	// Their buildup meters are also zeroed so the very next hit doesn't
	// immediately re-cross the threshold from residual charge. Receivers call it
	// AFTER the hit's buildup pass, and only if the actor was incapacitated before
	// the hit, so the waking blow can't re-stun (Dizzy ignores buildup while active).
	public void ClearIncapacitating()
	{
		for (int i = _statusEffects.Count - 1; i >= 0; i--)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data == null || !data.incapacitates)
			{
				continue;
			}
			if (CVars.debugBuildup.Value)
			{
				GD.Print($"[buildup] {_actor?.Name} {data.displayName}: woken by hit, meter cleared");
			}
			EndFx(_statusEffects[i]);
			_statusEffects.RemoveAt(i);
			if (_buildups.TryGetValue(data, out BuildupState bs))
			{
				bs.amount = 0f;
				bs.armedInstance = null;
			}
		}
	}

	// First active effect's loopAnimOverride, or EAnimation.None when no
	// effect authors one. The actor's UpdateAnimation reads this before
	// falling through to its movement-state loop pick so Dizzy / future
	// override-bearing effects (knocked-down, frozen, etc.) hold a fixed
	// clip without each actor needing a hardcoded check. First-wins iteration
	// — effects authored with overrides should be mutually exclusive in
	// practice (Dizzy can't stack with itself, can't co-apply with another
	// override-bearer in current content), so ordering ambiguity is moot.
	public EAnimation LoopAnimOverride => PoseHoldingEffect()?.loopAnimOverride ?? EAnimation.None;

	// The effect LoopAnimOverride is read from, or null.
	public StatusEffectData PoseHoldingEffect()
	{
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data != null && data.loopAnimOverride != EAnimation.None)
			{
				return data;
			}
		}
		return null;
	}

	// Data of the first active effect whose category overlaps `mask`, or null.
	// Used by the mob HUD to pick the elite badge's icon (the first
	// Elite-category effect on the mob). First-wins matches the rest of the
	// controller's single-pass composition; an elite carries one signature in
	// practice, so ordering ambiguity is moot.
	public StatusEffectData FirstOfCategory(EEffectCategory mask)
	{
		if (mask == EEffectCategory.None)
		{
			return null;
		}
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data != null && (data.category & mask) != 0)
			{
				return data;
			}
		}
		return null;
	}

	// Remove every active instance whose category overlaps `mask`. The category
	// axis is orthogonal to RemoveByTagMask's tag axis: tags say "what kind of
	// effect" (Poison, Fire) for cure-by-element; category says "what bucket"
	// (Transient / Trait / Elite) so a clear can spare an elite signature
	// or a permanent quirk while wiping ordinary combat states. Matching buildup
	// meters are zeroed so a partially-charged effect doesn't immediately
	// re-apply after the clear.
	public void RemoveByCategory(EEffectCategory mask)
	{
		if (mask == EEffectCategory.None)
		{
			return;
		}
		for (int i = _statusEffects.Count - 1; i >= 0; i--)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data == null || (data.category & mask) == 0)
			{
				continue;
			}
			EndFx(_statusEffects[i]);
			_statusEffects.RemoveAt(i);
		}
		foreach (var kv in _buildups)
		{
			if (kv.Key != null && (kv.Key.category & mask) != 0 && kv.Value != null)
			{
				kv.Value.amount = 0f;
				kv.Value.armedInstance = null;
			}
		}
	}

	// The character's currently-active meal effect (EEffectCategory.Meal), or null.
	// At most one is active at a time (Add evicts the prior meal), so the first
	// match is the meal.
	public StatusEffectData ActiveMealEffect
	{
		get
		{
			for (int i = 0; i < _statusEffects.Count; i++)
			{
				StatusEffectData data = _statusEffects[i]?.data;
				if (data != null && (data.category & EEffectCategory.Meal) != 0)
				{
					return data;
				}
			}
			return null;
		}
	}

	// Current buildup meter for `data` in [0, 1+). Returns 0 when no
	// contribution has landed (no entry allocated yet). Read-only — HUD /
	// debug overlays use this.
	public float GetBuildup(StatusEffectData data)
	{
		if (data == null)
		{
			return 0f;
		}
		return _buildups.TryGetValue(data, out BuildupState s) ? s.amount : 0f;
	}

	// Snapshot every effect with a non-zero buildup meter into `dst`. Caller
	// owns the dictionary so we don't allocate per frame; HUD reuses one
	// across UpdateStatusEffects ticks. Entries with amount == 0 are skipped
	// (a buildup can be allocated lazily by AddBuildup and then drained back
	// to zero by decay — keeping the entry in the controller's map is
	// harmless, but the HUD shouldn't render a zero-fill bar).
	public void FillBuildupSnapshot(Dictionary<StatusEffectData, float> dst)
	{
		if (dst == null)
		{
			return;
		}
		dst.Clear();
		foreach (var kv in _buildups)
		{
			if (kv.Value == null || kv.Value.amount <= 0f || kv.Key == null)
			{
				continue;
			}
			dst[kv.Key] = kv.Value.amount;
		}
	}

	// Apply every effect contribution in `hit` to this actor — immediate-apply
	// entries (applyImmediately) land the effect directly; the rest funnel into
	// the per-effect buildup meter, folding each crossed-threshold effect's
	// applyTrigger back onto the HitInfo. Receivers call this between armor
	// resolution and the hitstun/knockback reads so an OnDizzy modifier can
	// amplify those reads on the same hit that landed dizzy. Passed by ref
	// because ApplyTrigger mutates the struct in-place; by value would discard it.
	// Returns whether the hit deposited any buildup — an immediate-apply effect
	// landed, or a meter entry contributed a positive amount. Callers use this to
	// tell an inert "MISS!" hit (zero damage AND no buildup) from one that chipped
	// a status meter without visible damage.
	// `healthDamage` is what the hit took off health after armor and guard, which
	// gates Wound-delivered entries.
	public bool ApplyHitBuildups(ref HitInfo hit, float healthDamage)
	{
		if (hit.buildups == null)
		{
			return false;
		}
		bool appliedAny = false;
		// A hazard bands its proc rate the same way it bands its damage: the tougher
		// the receiver, the slower every meter this payload feeds. One factor for the
		// whole payload, so a hazard applying several effects keeps their relative
		// rates (see HazardProfileData.procFloorPercent).
		float hazardProcScale = HazardProcScale(hit.hazardProfile);
		for (int i = 0; i < hit.buildups.Count; i++)
		{
			StatusEffectBuildup entry = hit.buildups[i];
			if (entry == null || entry.effect == null)
			{
				continue;
			}
			if (entry.delivery == EBuildupDelivery.Wound && healthDamage <= 0f)
			{
				continue;
			}
			if (IgnoresBuildupNow(entry.effect))
			{
				continue;
			}
			// Immediate apply: land the effect now (Burning, Poison), bypassing
			// the meter, `amount`, and applyTrigger. Same Add path a meter cross
			// uses, so removesOnApply / maxStack / fx lifecycle all run.
			if (entry.applyImmediately)
			{
				// No meter to scale, but a zero resistance is immunity and still holds.
				if (_buildupResistance != null && _buildupResistance(entry.effect.tags) <= 0f)
				{
					continue;
				}
				Add(entry.effect, potency: hit.potency, hazard: hit.hazardProfile);
				appliedAny = true;
				continue;
			}
			// Buildup contributions are tagged by the receiving effect, not
			// the carrier hit — kun-kun's Dizzy vulnerability lifts any
			// buildup feeding a Dizzy-tagged effect regardless of what hit
			// landed it. effect.tags == None falls through to a 1x
			// multiplier (untagged buildups take no resistance scaling).
			// Only combat-delivered buildup routes through here — ambient meters
			// (rain Wet) call AddBuildup directly and are intentionally untouched.
			float amount = entry.amount * hit.buildupAmountMultiplier * hazardProcScale;
			// A positive contribution reaches the meter (resistance may still
			// scale it down inside AddCombatBuildup, but the hit did land buildup),
			// so it's not a miss even when this tick doesn't cross the threshold.
			if (amount > 0f)
			{
				appliedAny = true;
			}
			bool applied = AddCombatBuildup(entry.effect, amount, hit.potency, hit.hazardProfile);
			if (applied && entry.effect.applyTrigger != EDamageTrigger.None)
			{
				hit.ApplyTrigger(entry.effect.applyTrigger);
			}
		}
		return appliedAny;
	}

	private bool IgnoresBuildupNow(StatusEffectData data)
	{
		return data.ignoresBuildupWhileActive
			&& data.buildupBehavior == EBuildupBehavior.ThresholdCross
			&& HasActive(data);
	}

	// Land one combat-delivered buildup contribution, folding the receiver's
	// resistance onto `amount` exactly as the ApplyHitBuildups meter path does,
	// and report whether it armed / crossed. Split out so out-of-band combat
	// sources that need the crossing result (chain lightning, which gates its
	// next hop on whether this link discharged) can share the identical scaling
	// the ref-HitInfo path can't hand back.
	public bool AddCombatBuildup(StatusEffectData effect, float amount, float potency = 1f, HazardProfileData hazard = null)
	{
		if (effect == null || amount == 0f)
		{
			return false;
		}
		float resistance = _buildupResistance?.Invoke(effect.tags) ?? 1f;
		if (!CVars.debugBuildup.Value)
		{
			return AddBuildup(effect, amount * resistance, potency, hazard);
		}
		float before = GetBuildup(effect);
		bool crossed = AddBuildup(effect, amount * resistance, potency, hazard);
		GD.Print($"[buildup] {_actor?.Name} {effect.displayName}: +{amount:0.###} x resist {resistance:0.###} = {amount * resistance:0.###} | meter {before:0.###} -> {GetBuildup(effect):0.###}{(crossed ? " APPLIED" : "")}");
		return crossed;
	}

	// Per-second damage a hazard-applied instance ticks, as a fraction of this
	// actor's CURRENT max health (so a withering or buffed pool tracks). 0 when the
	// instance came from an ordinary source, when its hazard authored no dot band,
	// or on a controller with no max-health accessor — all of which fall back to the
	// flat damagePerSecond path.
	private float HazardDotPerSecond(StatusEffectState s)
	{
		HazardProfileData hazard = s?.hazardProfile;
		if (hazard == null || !hazard.HasDotBand || _maxHealth == null || _world?.SimData == null)
		{
			return 0f;
		}
		float maxHealth = _maxHealth();
		return maxHealth * hazard.DotFraction(hazard.Outmatch(maxHealth, _world.SimData.hazardDamageHalfPointPercent));
	}

	// This actor's proc-rate multiplier for `hazard` (1 when there's no hazard, or
	// on a controller with no max-health accessor — items). Public so out-of-band
	// hazard sources that call AddCombatBuildup directly can apply the same band the
	// ref-HitInfo path does.
	public float HazardProcScale(HazardProfileData hazard)
	{
		if (hazard == null || _maxHealth == null || _world?.SimData == null)
		{
			return 1f;
		}
		return hazard.ProcScale(hazard.Outmatch(_maxHealth(), _world.SimData.hazardDamageHalfPointPercent));
	}

	// Add a signed contribution to `data`'s buildup meter and run the per-
	// behavior arming check. Returns true when this call armed (or re-armed)
	// a fresh instance — the caller (HurtBox hit path) uses that to fire the
	// effect's applyTrigger so modifier folds (OnDizzy extra knockback, etc.)
	// land on the same hit.
	//
	// ThresholdCross — only positive contributions are accepted (auto-decay
	// in Tick handles drainage). A single fat contribution can cross 1.0
	// multiple times: the loop reapplies until the meter is under 1 (or
	// clearBuildupOnApply zeros it on the first cross).
	//
	// ContinuousArm — both signs are accepted; external code drives the meter
	// (rain adds, drying subtracts). Meter is clamped to [0, 1]. The effect
	// arms when the meter rises through armThreshold and releases when it
	// falls through disarmThreshold (hysteresis prevents flapping). The armed
	// instance's duration timer is held paused so the meter, not a countdown,
	// owns lifecycle.
	public bool AddBuildup(StatusEffectData data, float amount, float potency = 1f, HazardProfileData hazard = null)
	{
		if (data == null || amount == 0f || CannotIgnite(data) || IgnoresBuildupNow(data))
		{
			return false;
		}
		bool isContinuous = data.buildupBehavior == EBuildupBehavior.ContinuousArm;
		if (!isContinuous && amount <= 0f)
		{
			return false;
		}
		if (!_buildups.TryGetValue(data, out BuildupState state))
		{
			state = new BuildupState();
			_buildups[data] = state;
		}
		state.amount += amount;
		ulong now = _world?.GameTimeMs ?? 0;
		if (isContinuous)
		{
			if (state.amount < 0f) { state.amount = 0f; }
			else if (state.amount > 1f) { state.amount = 1f; }
			return UpdateContinuousArm(data, state, now, potency, hazard);
		}
		state.decayStartMs = now + (ulong)(data.buildupRemovalDelay * 1000f);
		bool applied = false;
		while (state.amount >= 1f)
		{
			Add(data, potency: potency, hazard: hazard);
			applied = true;
			if (data.clearBuildupOnApply)
			{
				state.amount = 0f;
				break;
			}
			state.amount -= 1f;
		}
		return applied;
	}

	// ContinuousArm hysteresis: arm when the meter rises through armThreshold,
	// release when it falls through disarmThreshold. The armed instance's
	// duration timer is paused immediately so the meter (not a countdown)
	// controls lifecycle — a stray non-zero `data.duration` from authoring
	// won't auto-expire on us. Returns true on the arm transition; release
	// returns false (only fresh arms are meaningful to ApplyHitBuildups, and
	// ContinuousArm effects don't carry an applyTrigger in any case).
	private bool UpdateContinuousArm(StatusEffectData data, BuildupState state, ulong now, float potency = 1f, HazardProfileData hazard = null)
	{
		if (state.armedInstance != null && !_statusEffects.Contains(state.armedInstance))
		{
			state.armedInstance = null;
		}
		if (state.armedInstance == null)
		{
			if (state.amount >= data.armThreshold)
			{
				state.armedInstance = Add(data, potency: potency, hazard: hazard);
				state.armedInstance?.PauseTimer();
				return true;
			}
			return false;
		}
		if (state.amount <= data.disarmThreshold)
		{
			Remove(state.armedInstance);
			state.armedInstance = null;
		}
		else
		{
			state.armedInstance.PauseTimer();
		}
		return false;
	}


	// Fire each active effect's attackImpact burst at `position`. Called by the
	// Melee / Hitscan handlers when an attack resolves its impact point — the
	// actor-side on-attack aura (an AreaBurstData). `attacker` scopes the
	// area-damage team / self-exclusion. (Chain lightning is NOT fired here: it's
	// a weapon-mod payload that rides the primaryItem WeaponState through
	// ItemEventHandlers.TriggerWeaponModChains, for player and elite mob alike.)
	public void TriggerAttackImpact(IActionActor attacker, Vector3 position)
	{
		if (attacker == null)
		{
			return;
		}
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data == null)
			{
				continue;
			}
			AreaBurst.Fire(data.attackImpact, _world, position, attacker.AttackerNode, attacker.ActorTeam, attacker.SelfHurtBox?.GetRid());
		}
	}

	// End every active effect flagged removedOnAttack. Called when the bearer
	// delivers an attack (IActionActor.OnAttack).
	public void RemoveOnAttack()
	{
		for (int i = _statusEffects.Count - 1; i >= 0; i--)
		{
			if (_statusEffects[i]?.data?.removedOnAttack == true)
			{
				Remove(_statusEffects[i]);
			}
		}
	}

	// Fire each active effect's dashBurst at the dashing actor. Called from
	// Player.ApplyMotion when a dash begins.
	public void TriggerDashBurst(IActionActor attacker, Vector3 position)
	{
		if (attacker == null)
		{
			return;
		}
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			AreaBurst.Fire(_statusEffects[i]?.data?.dashBurst, _world, position,
				attacker.AttackerNode, attacker.ActorTeam, attacker.SelfHurtBox?.GetRid());
		}
	}

	// Drop a trail hazard patch for each active effect with a `trail`, paced by its
	// dropInterval. Called per physics frame with `moving` = dashing OR sprinting.
	// While not moving the timer is held armed so the next step lays a patch promptly.
	public void TickMovementTrail(IActionActor actor, bool moving, Vector3 position, float dt)
	{
		if (_world == null || _statusEffects.Count == 0)
		{
			return;
		}
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectState state = _statusEffects[i];
			MovementTrailData trail = state?.data?.trail;
			if (trail?.zoneScene == null)
			{
				continue;
			}
			float interval = Mathf.Max(0.01f, trail.dropInterval);
			if (!moving)
			{
				state.trailAccumulator = interval;
				continue;
			}
			state.trailAccumulator -= dt;
			if (state.trailAccumulator > 0f)
			{
				continue;
			}
			state.trailAccumulator = interval;
			Node3D patch = trail.zoneScene.Instantiate<Node3D>();
			_world.AddChild(patch);
			patch.GlobalPosition = position;
		}
	}

	// Add a status effect as a weapon mod, stamping the descriptor's scope/charge onto
	// the live state so the firing path can filter by tier. Used by ItemDescriptor.ApplyTo.
	public StatusEffectState AddWeaponMod(StatusEffectData data, EWeaponModScope scope, int chargeIndex)
	{
		StatusEffectState state = Add(data);
		if (state != null)
		{
			state.weaponModScope = scope;
			state.weaponModChargeIndex = chargeIndex;
		}
		return state;
	}

	// Drop every active state (and zero the buildup meter) listed in `data`'s
	// removesOnApply. Called by Add for lingering effects, and by the actor
	// AddStatusEffect path for `instantaneous` effects (which skip Add but still
	// need their cleanse to land). Null list = no-op.
	public void ApplyRemovesOnApply(StatusEffectData data)
	{
		if (data?.removesOnApply == null)
		{
			return;
		}
		for (int j = 0; j < data.removesOnApply.Count; j++)
		{
			StatusEffectData removed = data.removesOnApply[j];
			if (removed == null)
			{
				continue;
			}
			for (int i = _statusEffects.Count - 1; i >= 0; i--)
			{
				if (_statusEffects[i]?.data == removed)
				{
					EndFx(_statusEffects[i]);
					_statusEffects.RemoveAt(i);
				}
			}
			if (_buildups.TryGetValue(removed, out BuildupState bs))
			{
				bs.amount = 0f;
				bs.armedInstance = null;
			}
		}
	}

	// Remove any active upgrade occupying the concrete `slot` (its fx wound down).
	// No-op for EUpgradeSlot.None so ordinary effects are unaffected. Called by Add
	// before inserting a slotted upgrade, giving the swap-not-stack semantics.
	private void EvictUpgradeSlot(EUpgradeSlot slot)
	{
		if (slot == EUpgradeSlot.None)
		{
			return;
		}
		for (int i = _statusEffects.Count - 1; i >= 0; i--)
		{
			if (_statusEffects[i]?.appliedUpgradeSlot == slot)
			{
				EndFx(_statusEffects[i]);
				_statusEffects.RemoveAt(i);
			}
		}
	}

	// Currently-active upgrade occupying the concrete `slot`, or null if none.
	// Lets the forge show what a new upgrade would replace.
	public StatusEffectData ActiveUpgrade(EUpgradeSlot slot)
	{
		if (slot == EUpgradeSlot.None)
		{
			return null;
		}
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			if (_statusEffects[i]?.appliedUpgradeSlot == slot)
			{
				return _statusEffects[i].data;
			}
		}
		return null;
	}

	// Upgrade tier (StatusEffectState.level) of the upgrade occupying the concrete
	// `slot`, or 0 when none. Drives the per-level offense/defense scaling: the
	// firing weapon's slot picks the Melee/Ranged upgrade for outgoing damage +
	// buildup, and the Armor slot picks the defensive resist. Since a slot holds at
	// most one upgrade (Add evicts the prior occupant), the first match is definitive.
	public int ActiveUpgradeLevel(EUpgradeSlot slot)
	{
		if (slot == EUpgradeSlot.None)
		{
			return 0;
		}
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			if (_statusEffects[i]?.appliedUpgradeSlot == slot)
			{
				return _statusEffects[i].level;
			}
		}
		return 0;
	}

	// `level` is the upgrade tier stamped on the created instance (0 = none). Only
	// meaningful for slotted forge upgrades; ordinary callers omit it. `appliedSlot`
	// is the concrete slot a forge applies the upgrade to (None for ordinary effects
	// and weapon mods) — it drives the swap-not-stack slot exclusivity and is stamped
	// onto the instance for weapon-mod matching (see StatusEffectState.appliedUpgradeSlot).
	// `endsAtDawn` imposes a sunrise cutoff the data may not carry itself (a forge
	// grant); see StatusEffectState.endsAtDawn.
	public StatusEffectState Add(StatusEffectData data, int level = 0, EUpgradeSlot appliedSlot = EUpgradeSlot.None, float potency = 1f, HazardProfileData hazard = null, bool endsAtDawn = false)
	{
		if (data == null || CannotIgnite(data))
		{
			return null;
		}
		ulong now = _world?.GameTimeMs ?? 0;
		WorldState worldState = _world?.WorldState;
		// suppressStackFx: a many-stack effect (Webbed) fires its start/loop fx only
		// on the first stack. Computed before the add so it's true for every later
		// stack or timer-refresh while at least one instance is already live.
		bool suppressFx = data.suppressStackFx && HasActive(data);
		// Mutual-exclusion pass — drop any active states (and their charging
		// buildup meters) listed in this effect's removesOnApply. Runs before the
		// stack-cap branch so a same-frame re-add of `data` itself can't get
		// tangled with its own removal.
		ApplyRemovesOnApply(data);
		// One meal at a time: eating evicts whatever the character last ate.
		if ((data.category & EEffectCategory.Meal) != 0)
		{
			RemoveByCategory(EEffectCategory.Meal);
		}
		// Slot-exclusive upgrades: applying one evicts the current occupant of the
		// same concrete slot (melee/ranged/armor/helmet), so a forge visit swaps that
		// slot rather than stacking. None-slotted effects skip this entirely.
		EvictUpgradeSlot(appliedSlot);
		// Enforce data.maxStack by refreshing the oldest still-alive instance
		// instead of appending. List order is insertion order (Tick prunes in
		// place via RemoveAt) so the first match is the oldest. ArmTimer is a
		// no-op for persistent effects (duration == 0), which is fine — the
		// stack cap still suppresses the duplicate add. Slotted forge upgrades
		// skip this: per-slot exclusivity (the eviction above) is their cap, so a
		// maxStack-1 upgrade can still sit on two different slots at once (Vampiric
		// on both the melee and ranged weapon).
		if (appliedSlot == EUpgradeSlot.None && data.maxStack > 0)
		{
			int count = 0;
			StatusEffectState oldest = null;
			for (int i = 0; i < _statusEffects.Count; i++)
			{
				if (_statusEffects[i]?.data == data)
				{
					count++;
					if (oldest == null)
					{
						oldest = _statusEffects[i];
					}
				}
			}
			if (count >= data.maxStack && oldest != null)
			{
				// The latest application decides the sunrise cutoff.
				oldest.endsAtDawn = endsAtDawn || data.endsAtDawn;
				oldest.ArmTimer(now, worldState);
				if (!suppressFx)
				{
					SpawnStartFx(data);
				}
				return oldest;
			}
		}
		var state = new StatusEffectState(data, now, worldState, endsAtDawn) { level = level, appliedUpgradeSlot = appliedSlot, potency = potency, hazardProfile = hazard };
		_statusEffects.Add(state);
		if (!suppressFx)
		{
			SpawnStartFx(data);
		}
		if (!suppressFx && data.loopFx != null && _actor != null)
		{
			state.loopInstance = Fx.Create(data.loopFx, _actor, Vector3.Zero);
			// Match the body's current cull state so an effect applied to an
			// unseen mob doesn't pop its loop fx into view.
			if (!_loopFxVisible && state.loopInstance != null)
			{
				state.loopInstance.Visible = false;
			}
		}
		return state;
	}

	// Fx spawning is conditional on having a world + an actor with a world
	// position. Item-side controllers (the ones held by ArmorState etc.) pass
	// null actor + null world, so wet armor in the backpack doesn't try to
	// spawn the splash effect — the player's own status effect, armed via
	// the cascade contribution, is what surfaces the audiovisual cue.
	private void SpawnStartFx(StatusEffectData data)
	{
		if (data.startFx == null || _world == null || _actor == null)
		{
			return;
		}
		Fx.Create(data.startFx, _world, _actor.GlobalPosition);
	}

	// Snapshot every nonzero buildup meter for save serialization. Returns
	// (data, amount) pairs only — decayStartMs deliberately isn't surfaced
	// because it's a game-time stamp that's meaningless across a save/load
	// boundary (loaded saves should get a fresh decay window, not inherit a
	// wall-clock from the prior session). Active instances are saved separately
	// (EntitySerializer.WriteStatusEffects).
	public IEnumerable<(StatusEffectData data, float amount)> EnumerateBuildupsForSave()
	{
		foreach (var kv in _buildups)
		{
			if (kv.Key == null || kv.Value == null || kv.Value.amount <= 0f)
			{
				continue;
			}
			yield return (kv.Key, kv.Value.amount);
		}
	}

	// Bulk restore from save. Replaces the buildup meters only — active states
	// are left alone, since a spawned actor already carries its derived ones
	// (a player's traits). Seeds each loaded meter and re-arms any ContinuousArm
	// effect whose meter is at or above its arm threshold so the controller and
	// the actor's derived state (modifier folds, HUD strip) agree on lifecycle.
	// decayStartMs is reset to "now + delay" so ThresholdCross decay starts fresh
	// from load time rather than inheriting a stale stamp.
	public void RestoreBuildups(IReadOnlyList<(StatusEffectData data, float amount)> entries)
	{
		_buildups.Clear();
		if (entries == null)
		{
			return;
		}
		ulong now = _world?.GameTimeMs ?? 0;
		for (int i = 0; i < entries.Count; i++)
		{
			var (data, amount) = entries[i];
			if (data == null || amount <= 0f)
			{
				continue;
			}
			var state = new BuildupState
			{
				amount = amount,
				decayStartMs = now + (ulong)(data.buildupRemovalDelay * 1000f),
			};
			_buildups[data] = state;
		}
		foreach (var kv in _buildups)
		{
			StatusEffectData data = kv.Key;
			if (data == null || data.buildupBehavior != EBuildupBehavior.ContinuousArm)
			{
				continue;
			}
			BuildupState state = kv.Value;
			if (state.amount >= data.armThreshold)
			{
				state.armedInstance = Add(data);
				state.armedInstance?.PauseTimer();
			}
		}
	}

	// True when `state` is the instance a ContinuousArm meter armed — derived from
	// the meter, so a save restores the meter rather than the instance.
	public bool IsArmedByBuildup(StatusEffectState state)
	{
		foreach (var kv in _buildups)
		{
			if (kv.Value?.armedInstance == state)
			{
				return true;
			}
		}
		return false;
	}

	// Every instance no meter armed: what a save or a copy carries beside the
	// meters. An armed instance carried without its meter would never be released.
	public IEnumerable<StatusEffectState> EnumerateUnmetered()
	{
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			if (!IsArmedByBuildup(_statusEffects[i]))
			{
				yield return _statusEffects[i];
			}
		}
	}

	public void Remove(StatusEffectState state)
	{
		if (state == null)
		{
			return;
		}
		if (_statusEffects.Remove(state))
		{
			EndFx(state);
		}
		// Drop the armed-instance handle if a ContinuousArm caller (or any
		// external code holding a state ref) removed our armed copy out from
		// under us — without this the meter would believe the effect is
		// still armed and skip the re-arm branch.
		if (state.data != null && _buildups.TryGetValue(state.data, out BuildupState bs) && bs.armedInstance == state)
		{
			bs.armedInstance = null;
		}
	}

	// Driven by the actor each environment tick. In water every Fire-family status
	// goes out and none can land or build up; otherwise their timers run
	// `burnOutSpeed` times as fast (Sim.RainBurnOutSpeed).
	public void SetFireExposure(bool submerged, float burnOutSpeed)
	{
		if (submerged && !_submerged)
		{
			RemoveByTagMask(EHitTag.Fire);
		}
		_submerged = submerged;
		_burnOutSpeed = burnOutSpeed;
	}

	private bool CannotIgnite(StatusEffectData data) => _submerged && (data.tags & EHitTag.Fire) != 0;

	// Remove every active instance whose data.tags overlaps `mask`. Used by
	// cure-style consumables (cure-poison potion clears any effect tagged
	// Poison). Matching buildup meters are also zeroed so a partially-charged
	// effect doesn't immediately re-apply after the cure.
	public void RemoveByTagMask(EHitTag mask)
	{
		if (mask == EHitTag.None)
		{
			return;
		}
		for (int i = _statusEffects.Count - 1; i >= 0; i--)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data == null || (data.tags & mask) == 0)
			{
				continue;
			}
			EndFx(_statusEffects[i]);
			_statusEffects.RemoveAt(i);
		}
		foreach (var kv in _buildups)
		{
			if (kv.Key != null && (kv.Key.tags & mask) != 0 && kv.Value != null)
			{
				kv.Value.amount = 0f;
				kv.Value.armedInstance = null;
			}
		}
	}

	// Remove every active instance whose data == `data`. Used by callers that
	// only hold the StatusEffectData reference (e.g. Mob's wake-on-hit clears
	// Dizzy without tracking the state handle). Doesn't touch the buildup
	// meter — callers that want a clean slate handle the meter separately.
	public void RemoveAllOfType(StatusEffectData data)
	{
		if (data == null)
		{
			return;
		}
		for (int i = _statusEffects.Count - 1; i >= 0; i--)
		{
			if (_statusEffects[i]?.data == data)
			{
				EndFx(_statusEffects[i]);
				_statusEffects.RemoveAt(i);
			}
		}
		if (_buildups.TryGetValue(data, out BuildupState bs))
		{
			bs.armedInstance = null;
		}
	}

	// Drop every active effect, running the per-effect EndFx so loop instances
	// stop and end cues fire. Used by Player.Respawn so a cold / wet / poisoned
	// corpse comes back clean. Buildup meters are also cleared so a respawned
	// player doesn't start with charged pre-states from their last life.
	public void Clear()
	{
		for (int i = _statusEffects.Count - 1; i >= 0; i--)
		{
			EndFx(_statusEffects[i]);
		}
		_statusEffects.Clear();
		_buildups.Clear();
	}

	// Drop every instance whose deadline has passed, without ticking anything —
	// for an actor that isn't ticking (an idle party member) after the clock has
	// moved (Sim.SweepDeadlines). Tick does the same for an actor that is.
	public void ExpireDue(ulong nowMs, double nowClockDays)
	{
		for (int i = _statusEffects.Count - 1; i >= 0; i--)
		{
			StatusEffectState s = _statusEffects[i];
			if (s.IsExpiredAt(nowMs, nowClockDays))
			{
				_statusEffects.RemoveAt(i);
				EndFx(s);
			}
		}
	}

	// Per-second damagePerSecond chunks + expiry pruning. Iterates backwards
	// so a mid-loop removal doesn't shift indices for unvisited entries.
	// Persistent effects (no timer) survive forever and rely on gameplay code to
	// call Remove explicitly. Also drains the buildup meters past their per-effect
	// decay delay so a partially-charged state empties when the source stops hitting.
	public void Tick(float dt)
	{
		ulong now = _world?.GameTimeMs ?? 0;
		double nowClock = _world?.WorldClockDays ?? 0.0;
		// Buildup decay — runs even when _statusEffects is empty so a meter
		// charged by one stray hit still drains back to zero. After the
		// decay delay elapses, drop `buildupRemovalSpeed` units/sec; 0 speed
		// means the meter holds indefinitely (no decay authored).
		if (_buildups.Count > 0)
		{
			foreach (var kv in _buildups)
			{
				BuildupState bs = kv.Value;
				if (bs.amount <= 0f || now < bs.decayStartMs)
				{
					continue;
				}
				// ContinuousArm meters are externally driven (signed AddBuildup
				// deltas from rain / drying / cascade); no automatic decay
				// path. Drainage IS the caller calling AddBuildup(-rate * dt).
				if (kv.Key?.buildupBehavior == EBuildupBehavior.ContinuousArm)
				{
					continue;
				}
				float speed = kv.Key?.buildupRemovalSpeed ?? 0f;
				if (speed <= 0f)
				{
					continue;
				}
				bs.amount = Mathf.Max(0f, bs.amount - speed * dt);
			}
		}
		if (_statusEffects.Count == 0)
		{
			return;
		}
		for (int i = _statusEffects.Count - 1; i >= 0; i--)
		{
			// A DoT tick below can kill the actor, whose death cascade clears this
			// list mid-loop (Mob.Die → Clear). Re-clamp so the next read doesn't
			// run off the now-shorter list.
			if (i >= _statusEffects.Count)
			{
				continue;
			}
			StatusEffectState s = _statusEffects[i];
			if (s.data == null)
			{
				_statusEffects.RemoveAt(i);
				continue;
			}
			if (_burnOutSpeed > 1f && (s.data.tags & EHitTag.Fire) != 0)
			{
				s.HastenExpiry(dt * (_burnOutSpeed - 1f));
			}
			DamageOverTimeData dot = s.data.dot;
			if (dot == null)
			{
				if (s.IsExpiredAt(now, nowClock))
				{
					_statusEffects.RemoveAt(i);
					EndFx(s);
				}
				continue;
			}
			s.tickAccumulator += dt;
			while (s.tickAccumulator >= 1f)
			{
				s.tickAccumulator -= 1f;
				if (_applyHealthDelta != null)
				{
					// Never scaled by resistance: resistance decides whether
					// and how fast an effect lands (the buildup), not how hard
					// it hits once it has. Item-side controllers pass null
					// _applyHealthDelta — items don't take damage from their
					// own status effects.
					// Per-instance potency scales both damage and heal magnitude — a
					// level-5 poison stack ticks ~5.6x, a superior heal ticks 2x — so
					// stronger sources show bigger numbers rather than more stacks.
					float dps = dot.damagePerSecond * s.potency;
					// A hazard-applied instance (trap burn, gas poison) REPLACES that
					// flat rate with its profile's per-second fraction of max health,
					// so the burn stays proportionate to whoever caught it — the same
					// effect landed by a weapon keeps the authored flat number above.
					float hazardDps = HazardDotPerSecond(s);
					if (hazardDps > 0f)
					{
						dps = hazardDps;
					}
					// Percentage-of-max-health damage (sunburn), added on top and
					// deliberately UNSCALED by resistance/level so the melt time is
					// the same regardless of the health pool. armorPenetration still
					// controls the armor split.
					if (dot.fractionMaxHealthPerSecond > 0f && _maxHealth != null)
					{
						dps += _maxHealth() * dot.fractionMaxHealthPerSecond;
					}
					if (dps != 0f)
					{
						_applyHealthDelta(-dps, dot.armorPenetration, s.data.tags);
					}
				}
				// Max-health decay (withering / summon self-expiry). Separate
				// channel from the damage path above so it surfaces no DoT
				// number; the actor's callback clamps current HP and handles
				// death at zero max.
				if (dot.maxHealthDrainPerSecond != 0f && _applyMaxHealthDelta != null)
				{
					_applyMaxHealthDelta(dot.maxHealthDrainPerSecond);
				}
			}
			if (s.IsExpiredAt(now, nowClock))
			{
				// The damage tick above may have shifted or emptied the list (a
				// kill cascade), so `i` can no longer point at `s` — remove by
				// identity. -1 means a cascade already dropped it.
				int idx = _statusEffects.IndexOf(s);
				if (idx >= 0)
				{
					_statusEffects.RemoveAt(idx);
					EndFx(s);
				}
			}
		}
	}

	// Fold every active effect's StatModifier entries for a single stat into
	// the running value. Caller seeds with their inherent + equipment
	// composition (or the stat's neutral identity for a fresh compose);
	// the controller adds the status-effect layer. Multiplicative for most
	// stats, additive for the four additive ones (Camouflage / MaxStamina /
	// ColdResist / HeatResist) — the op is intrinsic to the stat and lives
	// on StatModifierUtil.IsAdditive.
	public float FoldStat(EStat stat, float running)
	{
		if (stat == EStat.None)
		{
			return running;
		}
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data == null)
			{
				continue;
			}
			running = StatModifierUtil.Fold(stat, data.ModifiersFlat, running);
			running = FoldConditional(data, running, stat, EHitTag.None);
		}
		return running;
	}

	// Multiplicative fold across every active effect's TagModifier entries
	// whose tag overlaps `mask` (a hit tagged Damage|Fire pulls in both the
	// Damage and Fire entries). Used at the hit application sites and for
	// buildup. Caller seeds with their inherent + equipment product; the
	// controller adds the status-effect layer.
	public float FoldTags(EHitTag mask, float product)
	{
		if (mask == EHitTag.None)
		{
			return product;
		}
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data == null)
			{
				continue;
			}
			product = StatModifierUtil.FoldTags(mask, data.ModifiersFlat, product);
			product = FoldConditional(data, product, EStat.None, mask);
		}
		return product;
	}

	// Fold an effect's conditionalModifiers into `running` for whichever fold is in
	// flight — a single-stat Fold (`stat` set) or a tag fold (`tags` set). Each group is included only when the owning
	// actor's evaluator reports its condition active; without an evaluator (mobs,
	// items) or a conditionalModifiers list, this is a no-op.
	private float FoldConditional(StatusEffectData data, float running, EStat stat, EHitTag tags)
	{
		Godot.Collections.Array<ConditionalModifierData> groups = data.conditionalModifiers;
		if (groups == null || _conditionActive == null)
		{
			return running;
		}
		// Count is a native call on a Godot array — hoist it out of the condition.
		int groupCount = groups.Count;
		for (int g = 0; g < groupCount; g++)
		{
			ConditionalModifierData group = groups[g];
			if (group?.modifiers == null || !_conditionActive(group.condition, group.parameter))
			{
				continue;
			}
			running = tags != EHitTag.None
				? StatModifierUtil.FoldTags(tags, group.ModifiersFlat, running)
				: StatModifierUtil.Fold(stat, group.ModifiersFlat, running);
		}
		return running;
	}

	// Self-apply each active effect's onDamagedEffect (Thin Skinned) when the wearer
	// loses health or armor to any source: a hit, a zone, or a status tick.
	// `hitTags` is None for a status tick, which only an unfiltered effect answers.
	// The applied effect's own maxStack governs whether repeats stack or refresh.
	// Snapshots first because Add mutates _statusEffects mid-scan.
	public void ApplyOnDamaged(EHitTag hitTags)
	{
		List<StatusEffectData> toApply = null;
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data?.onDamagedEffect != null && MatchesOnDamaged(data, hitTags))
			{
				(toApply ??= new List<StatusEffectData>()).Add(data.onDamagedEffect);
			}
		}
		if (toApply == null)
		{
			return;
		}
		for (int i = 0; i < toApply.Count; i++)
		{
			Add(toApply[i]);
		}
	}

	// Strike the attacker back with each matching effect's onDamagedRetaliation.
	// Discrete hits only, and answered even when armor or a shield took the blow.
	public void RetaliateOnHit(in HitInfo hit, IActionActor wearer)
	{
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectData data = _statusEffects[i]?.data;
			if (data?.onDamagedRetaliation != null && MatchesOnDamaged(data, hit.tags))
			{
				Retaliate(data.onDamagedRetaliation, hit.source, wearer);
			}
		}
	}

	private static bool MatchesOnDamaged(StatusEffectData data, EHitTag hitTags)
	{
		return data.onDamagedTags == EHitTag.None || (data.onDamagedTags & hitTags) != 0;
	}

	// Hit `attacker` back with `damage`, attributed to `wearer`. Only an actor that
	// struck in person is answered — a trap, zone or orphaned projectile has no
	// body to return the blow to. Deferred: this runs inside the attacker's own
	// swing dispatch, and a synchronous Hit would re-enter its ActionRunner
	// (TryInterrupt) mid-event.
	private static void Retaliate(DamageData damage, Node attacker, IActionActor wearer)
	{
		if (wearer == null || attacker is not IActionActor attackerActor || attacker == wearer.AttackerNode)
		{
			return;
		}
		HurtBox target = attackerActor.SelfHurtBox;
		if (target == null)
		{
			return;
		}
		Vector3 dir = attackerActor.ActorWorldPosition - wearer.ActorWorldPosition;
		dir.Y = 0f;
		HitInfo retaliation = new HitInfo(damage, wearer.AttackerNode, dir, wearer.ActorTeam);
		Callable.From(() =>
		{
			if (GodotObject.IsInstanceValid(target) && target.CanBeHit(retaliation))
			{
				target.Hit(retaliation);
			}
		}).CallDeferred();
	}

	// Show / hide every active effect's loop fx, following the owning body's
	// render-visibility. The Mob calls this from UpdateVisibility so a loop fx
	// — parented to the actor root, a sibling of the mesh, not under it — hides
	// when the mob is culled by perception instead of floating as orphaned
	// particles where an unseen body stands. Audio is intentionally left running:
	// AudioStreamPlayer3D already attenuates by distance, so an out-of-sight loop
	// is quiet on its own without a second cull seam. No-op when unchanged.
	public void SetLoopFxVisible(bool visible)
	{
		if (_loopFxVisible == visible)
		{
			return;
		}
		_loopFxVisible = visible;
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			Fx loop = _statusEffects[i]?.loopInstance;
			if (loop != null && GodotObject.IsInstanceValid(loop))
			{
				loop.Visible = visible;
			}
		}
	}

	// Stop the loop fx and spawn the one-shot end cue. Called from both the
	// explicit Remove path and the Tick expiry branch so end-of-effect is
	// uniform regardless of how the effect was cleared.
	private void EndFx(StatusEffectState state)
	{
		// suppressStackFx effects own ONE loop for the whole stack (Add spawns it
		// only for the first instance), so end-of-fx is end-of-EFFECT, not
		// end-of-instance: hand the loop to a surviving instance instead of
		// stopping it. Callers run this while `state` is still in the list, so the
		// scan has to skip it by identity. Without this the loop dies when the
		// OLDEST instance expires — for Webbed that pulled the web skirt off a
		// player who was still webbed, on every stack turnover.
		StatusEffectState heir = state.data != null && state.data.suppressStackFx
			? FindOtherInstance(state)
			: null;
		if (state.loopInstance != null && GodotObject.IsInstanceValid(state.loopInstance))
		{
			if (heir != null)
			{
				heir.loopInstance = state.loopInstance;
			}
			else
			{
				state.loopInstance.Stop();
			}
		}
		state.loopInstance = null;
		if (heir == null && state.data?.endFx != null && _world != null && _actor != null)
		{
			Fx.Create(state.data.endFx, _world, _actor.GlobalPosition);
		}
	}

	// Another live instance of the same effect, or null if `state` is the last one.
	private StatusEffectState FindOtherInstance(StatusEffectState state)
	{
		for (int i = 0; i < _statusEffects.Count; i++)
		{
			StatusEffectState other = _statusEffects[i];
			if (other != null && other != state && other.data == state.data)
			{
				return other;
			}
		}
		return null;
	}
}
