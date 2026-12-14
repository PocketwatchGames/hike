using Godot;
using System;

// Runtime instance of a status effect held by an actor (Player or Mob). One
// per AddStatusEffect call — multiple instances of the same data stack as a
// single HUD icon with a count and tick independently. Mirrors the
// ItemData → ItemState split: shared authored fields on data, mutable
// per-instance bookkeeping here.
public class StatusEffectState
{
	public readonly StatusEffectData data;

	// Upgrade tier for slotted forge upgrades (0 = unleveled / not a forge
	// upgrade). Stamped from the forge's level when applied. Drives the shared
	// per-level power curve (SimData.LevelOutgoingScale / LevelIncomingResist):
	// an upgrade on the Melee/Ranged slot scales that weapon's outgoing damage +
	// buildups, one on the Armor slot scales incoming damage + buildup resist.
	// Read via StatusEffectController.ActiveUpgradeLevel.
	public int level;

	// Per-instance damage/heal magnitude scalar, captured at apply time from the
	// applying source's strength — a weapon/mob's OutgoingLevelScale for combat
	// DoTs, or an authored value for a source that customizes magnitude (a
	// "superior" heal = the base heal at potency 2). The DoT tick multiplies
	// dot.damagePerSecond by this, so a stronger source ticks bigger numbers as ONE
	// stack rather than needing more stacks. Stays per-instance and never merges:
	// a level-1 poison stack keeps ticking at level-1 even while a level-5 stack of
	// the same effect ticks alongside it. 1 = base authored numbers.
	public float potency = 1f;

	// Hazard that applied this instance (trap, fire column, gas cloud), stamped at
	// apply time. Non-null with a dot band replaces dot.damagePerSecond with a
	// per-second fraction of max health, so a hazard's burn stays proportionate to
	// whoever caught it long after they left the hazard. Null — every ordinary
	// weapon / consumable application — leaves the flat DoT path untouched, so the
	// same StatusEffectData ticks differently depending on what landed it.
	public HazardProfileData hazardProfile;

	// Game-time (ms) at which a Timed effect expires. 0 = no ms timer
	// (Persistent, or a paused situational timer — see PauseTimer).
	public ulong expireTimeMs;

	// This instance also ends at the next sunrise: the effect's own
	// data.endsAtDawn, or imposed by whatever applied it (a forge). Saved, so a
	// re-arm after load keeps the cutoff.
	public bool endsAtDawn;

	// The in-world clock value (WorldState.WorldClockDays) at which an endsAtDawn
	// instance expires; 0 = none. Absolute, so it survives save/load exactly as
	// written.
	public double expireClockDays;

	// Seconds since the last per-second damage tick. Counts up to 1.0, then
	// the actor's TickStatusEffects applies one chunk of damagePerSecond and
	// subtracts 1.0. Decoupling the tick from the physics rate keeps damage
	// integer-stable even if dt jitters.
	public float tickAccumulator;

	// Loop fx parented to the actor while the effect is active. Set by the
	// actor's AddStatusEffect path when data.loopFx is set; Stop()'d and
	// nulled by the End path so the trailing audio + particles wind down.
	public Fx loopInstance;

	// Countdown to the next movement-trail drop (data.trailZoneScene), in
	// seconds. Ticked down by StatusEffectController.TickMovementTrail only
	// while the actor is moving (dashing/sprinting); a patch drops and the
	// timer re-arms to data.trailDropInterval when it reaches 0. Unused unless
	// the effect authors a trail.
	public float trailAccumulator;

	// Weapon-modifier scope, stamped when this effect is composed onto an item
	// as a weapon mod (StatusEffectController.AddWeaponMod from an
	// ItemDescriptor). Default AllAttacks so ordinary status effects (poison,
	// wet, ...) — which never set projectilePierceCount / detonate-on-contact —
	// behave as weapon-global no-ops. SpecificCharge restricts the mod to the
	// `weaponModChargeIndex` tier of the wielding weapon's ItemActionProfile.
	public EWeaponModScope weaponModScope = EWeaponModScope.AllAttacks;
	public int weaponModChargeIndex;

	// Concrete forge upgrade slot this instance was applied to (Melee / Ranged /
	// Armor), or None for a non-forge effect. A SINGLE value — unlike
	// StatusEffectData.upgradeSlot, which is the eligibility FLAGS of which slots the
	// upgrade MAY go in: a ranged forge offering a Melee|Ranged-eligible upgrade
	// stamps Ranged here. Drives slot exclusivity (Add evicts the same-slot occupant)
	// and weapon-mod matching (a weapon folds in upgrades whose appliedUpgradeSlot
	// equals its slot).
	public EUpgradeSlot appliedUpgradeSlot = EUpgradeSlot.None;

	public StatusEffectState(StatusEffectData data, ulong nowMs, WorldState world, bool endsAtDawn)
	{
		this.data = data;
		this.endsAtDawn = endsAtDawn || (data?.endsAtDawn ?? false);
		ArmTimer(nowMs, world);
	}

	// True when this instance carries an active expiry of either kind. False for
	// Persistent effects and paused situational timers.
	public bool IsTimed => expireTimeMs != 0 || expireClockDays != 0.0;

	// Whether the HUD should render a shrinking countdown bar: a plain Timed
	// ms-expiry only. An effect that ends at dawn reads "Until sunrise" on its
	// info panel instead (icon only, no bar).
	public bool ShowsCountdownBar => expireTimeMs != 0;

	public bool IsExpiredAt(ulong nowMs, double nowClockDays)
	{
		return (expireTimeMs != 0 && nowMs >= expireTimeMs)
			|| (expireClockDays != 0.0 && nowClockDays >= expireClockDays);
	}

	// Fraction of a Timed effect's lifetime remaining in [0, 1] for the HUD bar;
	// 1 when it carries no ms timer.
	public float RemainingProgress(ulong nowMs)
	{
		if (expireTimeMs == 0)
		{
			return 1f;
		}
		float total = (data?.duration ?? 0f) * 1000f;
		if (total <= 0f)
		{
			return 0f;
		}
		float remaining = expireTimeMs > nowMs ? expireTimeMs - nowMs : 0f;
		return Mathf.Clamp(remaining / total, 0f, 1f);
	}

	// Pause / resume the expiry timer for situational effects (e.g. wet pauses
	// while the player is in water and re-arms when they reach dry land).
	// Clears the ms timer only — a sunrise cutoff holds regardless — and ArmTimer
	// rebuilds it, so each dry-out runs the full window even if a previous
	// countdown was partially elapsed before the player got wet again.
	public void PauseTimer()
	{
		expireTimeMs = 0;
	}

	// Bring a running ms timer `seconds` closer. A paused or untimed one stays so.
	public void HastenExpiry(float seconds)
	{
		if (expireTimeMs == 0)
		{
			return;
		}
		ulong ms = (ulong)Mathf.RoundToInt(seconds * 1000f);
		// 0 would mean "no timer".
		expireTimeMs = expireTimeMs > ms ? expireTimeMs - ms : 1;
	}

	// (Re)arm the expiry per data.durationType. Timed → now + duration;
	// Persistent (and Timed with duration 0) → no timer, so the arming system or
	// explicit Remove owns lifetime. endsAtDawn adds a deadline at the next
	// sunrise on top of either, and whichever comes first ends it. `world` is null
	// off the sim (item-side controllers before a world exists), which arms no
	// clock deadline.
	public void ArmTimer(ulong nowMs, WorldState world)
	{
		expireTimeMs = 0;
		expireClockDays = 0.0;
		if (data == null)
		{
			return;
		}
		switch (data.durationType)
		{
			// Sustained arms the same grace ms-timer as Timed. While the sustaining
			// condition holds the external system (temperature) calls PauseTimer each
			// tick; this arm runs only once the condition clears, counting down the grace.
			case EDurationType.Timed:
			case EDurationType.Sustained:
				if (data.duration > 0f)
				{
					expireTimeMs = nowMs + (ulong)(data.duration * 1000f);
				}
				break;
		}
		if (endsAtDawn && world != null)
		{
			expireClockDays = world.NextClockAt(WorldState.SunriseTimeOfDay01);
		}
	}
}
