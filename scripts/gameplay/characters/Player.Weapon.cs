using System.Collections.Generic;
using Godot;

// Input shim that maps weapon-attack input actions to ActionRunner calls.
// All timeline / phase / event-walking logic lives in ActionRunner. The
// generalization to consumable Use, channeled actions, and (phase 5)
// interactives all reuse the same runner, so adding a new input is just
// another entry that constructs a context and calls TryStart.
public partial class Player : CharacterBody3D, IActionActor, IAimTarget
{

	// Effective reach of the weapon equipped in `slot`, accounting for live
	// charge state. While the runner is Charging that slot, samples the
	// currently-selected tier and live charge fraction; otherwise samples the
	// snap tier (tier 0) at chargeT=0 — what an immediate fire would produce.
	// Hitscan and projectile range both scale with the tier's `rangeScale01`
	// (projectile scales lifetime, matching DoProjectile); melee range is
	// the authored value (DoMelee ignores the scalar).
	public float GetWeaponRange(EInventorySlot slot)
	{
		WeaponState weapon = _inventory?.GetWeapon(slot);
		ItemActionProfile profile = weapon?.data?.actionProfile;
		if (profile?.chargedActions == null || profile.chargedActions.Count == 0)
		{
			return 0f;
		}

		ItemAction tier;
		float chargeT;
		if (_runner != null
			&& _runner.Phase == EActionPhase.Charging
			&& _runner.Current.context.sourceSlot == slot)
		{
			tier = _runner.Current.selectedTier ?? profile.chargedActions[0];
			chargeT = _runner.CurrentChargeT;
		}
		else
		{
			tier = profile.chargedActions[0];
			chargeT = 0f;
		}

		if (tier?.events == null)
		{
			return 0f;
		}

		// A melee tier reaches as far as its lunge carries the swing.
		float lunge = 0f;
		int eventCount = tier.events.Count;
		for (int i = 0; i < eventCount; i++)
		{
			ItemEvent ev = tier.events[i];
			if (ev != null && (ev.type & EItemEventType.ApplyMotion) != 0)
			{
				lunge += Mathf.Max(0f, ev.motionForwardSpeed) * ev.motionDuration;
			}
		}

		for (int i = 0; i < eventCount; i++)
		{
			ItemEvent ev = tier.events[i];
			if (ev == null)
			{
				continue;
			}
			float rangeScale = ItemEventHandlers.ResolveRangeScale(weapon, tier, chargeT);
			if ((ev.type & EItemEventType.Hitscan) != 0)
			{
				return ev.hitScanRange * rangeScale;
			}
			if ((ev.type & EItemEventType.Projectile) != 0 && ev.projectileScene != null)
			{
				// Arced lobs author reach directly (projectileMaxRange, speed
				// ignored); flat flight derives it as speed × lifetime.
				float baseRange = ev.projectileArcing
					? ev.projectileMaxRange
					: ev.projectileSpeed * ev.projectileLifetimeSeconds;
				return baseRange * rangeScale;
			}
			if ((ev.type & EItemEventType.Melee) != 0)
			{
				return ev.range * ItemEventHandlers.WeaponRangeScale(weapon, tier) + lunge;
			}
		}
		return 0f;
	}

	// Dash press. Dash is a runner-driven action (not item-backed): the press
	// runs gates here, then TryStart fires the dashActionProfile so its
	// ApplyMotion / ApplyStatusEffect / PlayAnim / fx events drive the motion,
	// i-frames, animation, and AV cues. Cooldown lives on the player rather
	// than on an item because dash isn't an inventory entry. Weapon-Active
	// blocks dash (committed swing) — though a press near the swing's end
	// banks as the queued input instead; weapon-Charging and interactive-
	// Active are interrupted so the player can dash out of a draw or out of a
	// chest-open prompt.
	void TryStartDash()
	{
		if (data?.dashActionProfile == null || _runner == null)
		{
			return;
		}
		if (_stamina <= 0f)
		{
			return;
		}
		// A traversal owns position for its span (both branches return early in
		// _PhysicsProcess), so a dash started here would spend stamina and cooldown
		// and move nobody. Dash and traversal are different buttons now, so this
		// catches a dash banked before the wall and fired by _queuedDash.
		if (Climbing || Mantling)
		{
			return;
		}
		ulong now = _world?.GameTimeMs ?? 0;
		// Committed weapon swing (Active phase with a weapon profile): dash can't
		// cut in, but a press inside the queue window of the swing (and the
		// dash's own cooldown) ending banks it as the queued input — fired by
		// ProcessInput the moment the runner frees, replacing any queued attack
		// tap (newest input wins). Earlier presses simply drop. Checked before
		// the cooldown / fall gates: readiness folds the dash cooldown in, and
		// the fall gate re-evaluates at fire time.
		if (_runner.IsBusy
			&& _runner.Phase == EActionPhase.Active
			&& _runner.Current.profile != null
			&& _runner.Current.interactiveAction == null)
		{
			ulong readyMs = _runner.Current.endMs > _dashCooldownEndMs ? _runner.Current.endMs : _dashCooldownEndMs;
			if (data != null && readyMs <= now + (ulong)(data.weaponQueueWindowSeconds * 1000f))
			{
				ClearQueuedInput();
				// Also drop any pending (still-held) attack press — it PREDATES this
				// dash press, and leaving it latched lets its upcoming release bank a
				// queued tap that out-races the dash at the fire blocks (tap fires
				// first and its clear eats the dash). Newest input wins means the
				// dash beats the older attack press, not just older banked inputs.
				_pendingWeaponPressSlot = null;
				_pendingWeaponPressActionName = null;
				_queuedDash = true;
			}
			return;
		}
		if (now < _dashCooldownEndMs)
		{
			return;
		}
		// Prevent dash from cancelling a long fall. Velocity.Y is signed —
		// negative is downward — so this rejects fast descents while allowing
		// upward arcs and gentle falls.
		if (Velocity.Y < -data.dashMaxFallSpeed)
		{
			return;
		}
		// Other busy runner states (Charging, interactive Active) abort cleanly
		// to make room for the dash.
		if (_runner.IsBusy)
		{
			_runner.TryAbort();
		}
		// Equipped weight and EStat.DashDistance scale the dash (not weapon lunges):
		// same speed, different distance.
		var context = new ActionContext { motionDurationMultiplier = WeightDashDistanceMultiplier() * ComposeStat(EStat.DashDistance) };
		if (!_runner.TryStart(data.dashActionProfile, context))
		{
			return;
		}
		_dashCooldownEndMs = now + (ulong)(data.dashCooldown * 1000f);
		// Spend stamina unconditionally — stamina is allowed to go negative,
		// and the recharge delay re-arms either way.
		SpendStamina(data.dashStaminaCost);
		// Dash is an overt action — like the swing/use cluster in
		// ProcessInput's sneak-break list. Cleared here as well so the intent
		// stays local to dash if that list is ever refactored.
		_sneaking = false;
	}

	// Resolve the weapon a press on `slot` should drive. Normally the equipped
	// weapon, but an empty or broken melee slot (WeaponLeft) falls back to the
	// player's unarmed weapon so a bare-handed player still punches; the broken
	// weapon stays equipped. The unarmed
	// WeaponState is built once and cached — it carries its own combo / level
	// state like any inventory weapon. Returns null only when the slot is empty
	// and there's no unarmed fallback (or it's the ranged slot).
	// The equipped shield, else the bare-handed guard (PlayerData.unarmedShield),
	// built once and cached like the unarmed weapon. Null only when neither exists.
	public ShieldState GetShieldOrUnarmed()
	{
		if (_inventory?.GetEquipped(EInventorySlot.Shield) is ShieldState shield)
		{
			return shield;
		}
		if (data?.unarmedShield != null)
		{
			_unarmedShield ??= new ShieldState(data.unarmedShield);
			return _unarmedShield;
		}
		return null;
	}

	// The weapon in `slot` that can actually be used: a broken weapon
	// (WeaponState.CanFire) reads as an empty slot. The HUD keeps reading the
	// equipped item so it still shows, broken.
	public WeaponState GetUsableWeapon(EInventorySlot slot)
	{
		WeaponState weapon = _inventory?.GetWeapon(slot);
		return weapon != null && !weapon.CanFire ? null : weapon;
	}

	public WeaponState GetMeleeWeaponOrUnarmed(EInventorySlot slot)
	{
		WeaponState weapon = GetUsableWeapon(slot);
		if (weapon != null)
		{
			return weapon;
		}
		if (slot == EInventorySlot.WeaponLeft && data?.unarmedWeapon != null)
		{
			_unarmedWeapon ??= new WeaponState(data.unarmedWeapon);
			return _unarmedWeapon;
		}
		return null;
	}

	// Drop the banked queued input — attack tap and dash alike (see
	// _queuedWeaponTapSlot / _queuedDash). Called whenever something supersedes
	// it: a fresh attack press (any slot), another overt button, getting hit,
	// or death.
	void ClearQueuedInput()
	{
		_queuedWeaponTapSlot = null;
		_queuedWeaponTapActionName = null;
		_queuedDash = false;
	}

	// Earliest game-time at which a press on `weapon` could actually start: the
	// later of its own cooldown ending and the runner's current action finishing.
	// Unknowable while the runner is Charging (the player decides when to
	// release), so that returns MaxValue — a tap banked then can't promise a
	// bounded wait and fails the queue-window check.
	ulong WeaponReadyTimeMs(WeaponState weapon)
	{
		ulong ready = weapon?.cooldownExpireMs ?? 0;
		if (_runner != null && _runner.IsBusy)
		{
			if (_runner.Phase == EActionPhase.Charging)
			{
				return ulong.MaxValue;
			}
			if (_runner.Current.endMs > ready)
			{
				ready = _runner.Current.endMs;
			}
		}
		return ready;
	}

	void TryStartWeaponAction(EInventorySlot slot, string actionName)
	{
		// A fresh press supersedes any banked queued tap — the newest input wins,
		// whether it's the same weapon (this press re-banks on release if it also
		// lands mid-cooldown) or a different one.
		ClearQueuedInput();
		// Committing to an attack always wins over an in-flight movement burst —
		// cancel any active dash and end sprint before the gate. After the
		// cancel the runner is free (dash tier has canAbort=true), so IsBusy
		// below is true only when ANOTHER action is in flight.
		CancelDash();
		if (_runner == null)
		{
			return;
		}
		WeaponState weapon = GetMeleeWeaponOrUnarmed(slot);
		if (weapon?.data?.actionProfile == null)
		{
			return;
		}
		// A weapon out of rounds blocks the press even if some tier on its
		// profile doesn't flag useAmmo — the bow shouldn't dry-fire just because
		// you walked over to its melee-bash tier. Every press path funnels through
		// here, so this is the one place the empty-weapon cue fires.
		if (_inventory != null && _inventory.RoundsFor(weapon) <= 0)
		{
			ItemEventHandlers.SpawnOnActor(this, weapon.data.dryFireEffect);
			GameClient.Current?.onHudText?.Invoke(ActorWorldPosition, Loc.Get(Loc.Keys.combat_out_of_ammo), EHudTextType.Info);
			return;
		}

		// Can't-start-yet press: the runner is busy (an attack's Active phase, a
		// consumable, an interactive) or this weapon is still cooling — latch as
		// a pending press instead of dropping it. ProcessInput's polling either
		// converts it to a real start when the runner frees and the cooldown ends
		// (button still held), or banks it as a queued tap (released inside the
		// queue window of the weapon becoming ready — see WeaponReadyTimeMs).
		// Charging only begins at conversion time, not at the original press —
		// keeping the chargeT timeline anchored to ready-time (not press-time)
		// is what the runner expects, and lets the player hold through the tail
		// of the previous cycle without burning charge time on the inactive
		// window. Banking while busy is what makes fast mashing land on light
		// attacks whose whole cycle is Active (cooldown 0), and lets a press on
		// the OTHER weapon queue a swap that fires the moment this one finishes.
		ulong now = _world?.GameTimeMs ?? 0;
		if (_runner.IsBusy || weapon.cooldownExpireMs > now)
		{
			_pendingWeaponPressSlot = slot;
			_pendingWeaponPressActionName = actionName;
			return;
		}
		_pendingWeaponPressSlot = null;
		_pendingWeaponPressActionName = null;

		// Point the weapon at the player's own status effects so its weapon-mod reads
		// fold in any active forge upgrade for this slot (a Flaming edge on the melee
		// weapon, Seeking on the bow). The upgrade lives on the player, never composed
		// onto the weapon item — see StatusEffectController.SetWielderUpgradeSource.
		EUpgradeSlot upgradeSlot = slot switch
		{
			EInventorySlot.WeaponLeft => EUpgradeSlot.Melee,
			// A parry's counter-strike is a melee blow.
			EInventorySlot.Shield => EUpgradeSlot.Melee,
			EInventorySlot.WeaponRight => EUpgradeSlot.Ranged,
			_ => EUpgradeSlot.None,
		};
		weapon.statusEffects?.SetWielderUpgradeSource(_statusEffects, upgradeSlot);

		var context = new ActionContext
		{
			primaryItem = weapon,
			source = _inventory,
			sourceSlot = slot,
		};
		if (_runner.TryStart(weapon.data.actionProfile, context))
		{
			// Swinging near a triggered hostile commits the player to the fight,
			// releasing a guard companion to attack even before any hit lands.
			TryEngageCombatFromWeaponUse();
			// The swung weapon pops into the hand and persists there; using the
			// other weapon next swaps it. Re-pushed every swing so a mod gained
			// since the last draw shows its idle fx.
			WieldWeapon(weapon);
		}
	}

	void ReleaseWeaponAction(EInventorySlot slot)
	{
		if (_runner == null || !_runner.IsBusy)
		{
			return;
		}
		// Only the input that started the in-flight action commits its release.
		if (_runner.Current.context.sourceSlot != slot)
		{
			return;
		}
		_runner.OnInputReleased();
	}

	// The item whose timeline a UseItem press started, so the release reaches
	// it even if the hotbar selection has moved on since.
	ItemState _hotbarUseItem;

	// UseItem on the hotbar selection. An unlit lantern is lit; a lit one runs
	// its timeline (tap to douse, hold to cast). A torch is lit or put out. Any
	// other item with an action timeline (a potion's drink) runs it. An
	// instant-use item (mud, a meal) is spent on the spot. Belted gear that isn't
	// equipped is equipped, replacing what its slot pointed at.
	void UseHotbarSelection()
	{
		ItemState item = _inventory?.SelectedHotbarItem;
		if (item?.data == null || _runner == null || _runner.IsBusy)
		{
			return;
		}
		if (item.data.IsEquippable && !_inventory.IsEquipped(item))
		{
			_inventory.Equip(item);
			return;
		}
		if (item is TorchState || (item is LanternState && !_inventory.IsLit(item)))
		{
			ToggleLight(item);
			return;
		}
		if (item.data is IUsableItem usable && usable.ActionProfile != null)
		{
			if (StartUseAction(item))
			{
				_hotbarUseItem = item;
			}
			return;
		}
		if (item.data is IInstantUseItem)
		{
			CancelDash();
			UseInstantItem(item);
		}
	}

	// Start `item`'s use timeline on this member, spending from `source` (null:
	// the member's own inventory). False when it has none, it is broken gear, the
	// source doesn't hold it, the member is idle (an idle runner doesn't tick, so the action would
	// never finish), or the runner is busy / refuses it.
	public bool StartUseAction(ItemState item, IItemSource source = null)
	{
		source ??= _inventory;
		if (!IsActive || item?.data is not IUsableItem usable || usable.ActionProfile == null
			|| item is GearState { IsBroken: true }
			|| _runner == null || _runner.IsBusy || source == null || !source.Holds(item))
		{
			return false;
		}
		CancelDash();
		var context = new ActionContext
		{
			verb = EActionVerb.Use,
			primaryItem = item,
			source = source,
		};
		return _runner.TryStart(usable.ActionProfile, context);
	}

	// Spend one unit of an instant-use item (mud, a meal) from `source` (null:
	// the member's own inventory) on this member — the shared path for the
	// hotbar and the menus. False when the item isn't one, the source doesn't
	// hold it, or its payload declined to be spent.
	public bool UseInstantItem(ItemState item, IItemSource source = null)
	{
		source ??= _inventory;
		if (item?.data is not IInstantUseItem instant || source == null || !source.Holds(item))
		{
			return false;
		}
		if (!instant.UseOn(this))
		{
			return false;
		}
		ItemEventHandlers.ConsumeOneFromStack(this, item, source);
		return true;
	}

	void ReleaseHotbarUse()
	{
		ItemState item = _hotbarUseItem;
		_hotbarUseItem = null;
		if (item == null || _runner == null || !_runner.IsBusy || _runner.Current.context.primaryItem != item)
		{
			return;
		}
		_runner.OnInputReleased();
	}

	// Drives the crescendo cues while the lantern's held heal spell charges: the
	// player-carried charge glow grows with the hold and the screen shake builds
	// toward the auto-cast, both keyed off the heal tier's charge fraction. The
	// heal tier is identified generically as a lantern-driven Charging tier with a
	// oilCost (the toggle tier has none), so a plain light toggle produces no
	// glow or shake. Called each physics tick right after the runner ticks;
	// resolves to zero (glow off, no shake) whenever the heal isn't charging.
	void UpdateLanternHealCharge()
	{
		float t = 0f;
		if (_runner != null
			&& _runner.Phase == EActionPhase.Charging
			&& _runner.Current.context.primaryItem is LanternState
			&& (_runner.Current.selectedTier?.oilCost ?? 0f) > 0f)
		{
			t = _runner.CurrentChargeT;
		}
		if (_lanternHealLight != null)
		{
			_lanternHealLight.LightEnergy = t * _lanternHealLightPeakEnergy;
			_lanternHealLight.Visible = t > 0f;
		}
		// Build the shake with t² so it stays calm early and rushes in at the
		// end. Fed as a short per-frame impulse (range 0 = full strength) rather
		// than a persistent source, so it needs no scene node and self-clears the
		// instant charging stops. GameCamera.Current is re-checked each call, so
		// this is robust to camera spawn order.
		if (t > 0f && _lanternHealShakePeakMagnitude > 0f)
		{
			float magnitude = t * t * _lanternHealShakePeakMagnitude;
			GameCamera.Current?.Shake?.AddImpulse(magnitude, LanternHealShakeImpulseSeconds, GlobalPosition, 0f, GlobalPosition);
		}
	}

	// Lifetime of each per-frame charge-shake impulse. A hair over two physics
	// frames so successive impulses overlap into a continuous shake, but the tail
	// decays out within ~2 frames once charging ends.
	const float LanternHealShakeImpulseSeconds = 0.05f;

	// Starts the interactive's action at `actionIndex` through the runner and
	// stashes (interactive, actionIndex) on the player so the movement-lock
	// and Interacting-anim checks elsewhere can key off _curInteractive.
	// Returns true on a successful start. _PhysicsProcess clears
	// _curInteractive when the runner finishes the action.
	public bool TryStartInteractiveAction(IInteractive interactive, int actionIndex = 0)
	{
		if (_runner == null || _runner.IsBusy || interactive == null)
		{
			return false;
		}
		var actions = interactive.GetActions(this);
		if (actions == null || actionIndex < 0 || actionIndex >= actions.Count)
		{
			return false;
		}
		InteractiveAction action = actions[actionIndex];
		if (action == null)
		{
			return false;
		}
		var context = new ActionContext
		{
			verb = action.verb,
			primaryInteractive = interactive,
			interactiveActionIndex = actionIndex,
			supportingItems = GatherSupportingItems(action.requirements),
		};
		if (!_runner.TryStart(action, context))
		{
			return false;
		}
		SetCurInteractive(interactive, actionIndex);
		return true;
	}

	// Walk a requirements list and gather any supporting items the action
	// needs from the inventory (e.g. lockpicks). Currently only resolves
	// HasReagentRequirement; future requirement types may add more. Returns
	// null when nothing matches — saves a list allocation in the common case.
	System.Collections.Generic.List<ItemState> GatherSupportingItems(Godot.Collections.Array<ActionRequirement> requirements)
	{
		if (requirements == null || _inventory == null)
		{
			return null;
		}
		System.Collections.Generic.List<ItemState> result = null;
		for (int r = 0; r < requirements.Count; r++)
		{
			if (requirements[r] is not HasReagentRequirement reagentReq) { continue; }
			if (reagentReq.reagent == null) { continue; }
			foreach (ItemState item in _inventory.EnumerateAll())
			{
				if (item != null && item.data == reagentReq.reagent)
				{
					result ??= new System.Collections.Generic.List<ItemState>();
					if (!result.Contains(item))
					{
						result.Add(item);
					}
				}
			}
		}
		return result;
	}

	// IActionActor — what ActionRunner and ItemEventHandlers read from the
	// player. Position / Forward use the player's body transform; Forward is the
	// aim direction (basis Z axis) composed with the live aim pitch so ranged
	// hitscan / projectile fire along the auto-aimed elevation. The player body
	// itself only rotates around Y — pitch lives purely in this composition so
	// the model, capsule, and basis stay flat.
	public Vector3 ActorWorldPosition => GlobalPosition;
	public Vector3 ActorForward
	{
		get
		{
			Vector3 horizontal = GlobalTransform.Basis.Z;
			if (_aimPitchRadians == 0f)
			{
				return horizontal;
			}
			// basis.Z is always horizontal (player rotates around Y only), so
			// composing with world Up by sin/cos of pitch produces a unit
			// vector tilted in the vertical plane along the facing.
			return horizontal * Mathf.Cos(_aimPitchRadians) + Vector3.Up * Mathf.Sin(_aimPitchRadians);
		}
	}
	public float AimPitchRadians => _aimPitchRadians;

	// IAimTarget — world-space body center ranged attackers aim at. Mirrors
	// Mob.AimCenter: the hurtbox collision shape sits chest-height in player.tscn,
	// so its global position is a true center, well above the feet. Cached in
	// _Ready; falls back to the body origin until then.
	public Vector3 AimCenter => _hurtBoxShape != null ? _hurtBoxShape.GlobalPosition : GlobalPosition;
	CollisionShape3D _hurtBoxShape;
	// Updated each physics tick by UpdateAimAssist. Zero unless the assisting
	// weapon authored a pitch range; otherwise the elevation angle (radians,
	// positive = up) toward the assist target.
	float _aimPitchRadians;
	// The mob the assist is biasing toward this tick, null when none. Held
	// unchanged while an action locks facing, so a committed lunge
	// (EMotionDirection.Target) still drives at what was picked before it.
	Mob _aimAssistTarget;

	bool IsAimAssistTargetLive() => _aimAssistTarget != null && GodotObject.IsInstanceValid(_aimAssistTarget) && _aimAssistTarget.alive;

	// Vertical chest-pivot offset above feet. Must match the +Up shift the
	// hitscan and projectile handlers apply to ActorWorldPosition so the
	// assist origin and the actual shot share an origin.
	const float AimOriginHeight = 1f;

	// Reused across ticks to avoid allocating the candidate list every frame.
	List<Mob> _aimAssistScratch;

	// Per-physics-tick aim assist: the aimed weapon while aiming, the melee
	// weapon while one of its actions charges or swings. Stateless: every tick
	// reads the stick-driven yaw, picks the best mob inside the weapon's
	// yaw + pitch cones (LOS-checked), and applies a static bias to yaw +
	// pitch. Nothing accumulates across ticks — the effect is a pure
	// spatial function of (stickYaw, target).
	//
	// Curve: bias = strength × smoothstep-falloff(yawDistanceOutsideSilhouette).
	// Inside the target's silhouette (yaw delta ≤ halfWidth) the bias is at
	// max strength; at the cone edge it's zero. The same scalar drives both
	// yaw and pitch so they fade in/out together as the player pans across
	// the target.
	//
	// Target selection scores by max(0, sqrt(Δyaw² + Δpitch²) − halfWidth);
	// targets the aim already covers tie at 0 and the closer one wins
	// (the "aiming at the target ⇒ closer wins" rule). Distance is the
	// tiebreak.
	//
	// Must run AFTER the stick-driven rotation block in _PhysicsProcess so
	// the cone is evaluated against the just-applied yaw and the bias lands
	// before _runner.Tick reads ActorForward.
	void UpdateAimAssist()
	{
		EInventorySlot slot;
		bool aimed = _aimSlot != EInventorySlot.None;
		if (aimed)
		{
			slot = _aimSlot;
		}
		else if (_runner != null && _runner.IsBusy
			&& _runner.Current.context.sourceSlot == EInventorySlot.WeaponLeft
			&& (_runner.Phase == EActionPhase.Charging || _runner.Phase == EActionPhase.Active))
		{
			slot = EInventorySlot.WeaponLeft;
			// A released throw is still an aimed shot while it flies out.
			aimed = _runner.Current.selectedTier?.IsAimed ?? false;
		}
		else
		{
			ClearAimAssist();
			return;
		}
		// The action owns facing — neither bias it nor re-pick.
		if (_runner.LocksFacing)
		{
			return;
		}
		WeaponData weaponData = GetUsableWeapon(slot)?.data;
		if (weaponData == null)
		{
			ClearAimAssist();
			return;
		}
		// Pitch assist is for aimed shots only: a melee swing reads the pitched
		// ActorForward too, and must stay level even on a weapon that also throws.
		float pitchRangeRad = aimed ? Mathf.DegToRad(weaponData.pitchRangeDegrees) : 0f;
		float yawAssistRad = Mathf.DegToRad(weaponData.yawAssistDegrees);
		float strength = Mathf.Clamp(weaponData.aimAssistStrength, 0f, 1f);
		if (yawAssistRad <= 0f || strength <= 0f)
		{
			// Without a yaw cone or any strength there's no assist to apply.
			ClearAimAssist();
			return;
		}
		float range = GetWeaponRange(slot);
		World3D world3D = GetWorld3D();
		if (range <= 0f || world3D == null || _world?.MobSpatialHash == null)
		{
			ClearAimAssist();
			return;
		}

		Vector3 origin = GlobalPosition + Vector3.Up * AimOriginHeight;
		float stickYaw = Rotation.Y;
		var spaceState = world3D.DirectSpaceState;
		var selfBodyExclude = new Godot.Collections.Array<Rid> { GetRid() };

		_aimAssistScratch ??= new List<Mob>(16);
		_aimAssistScratch.Clear();
		_world.MobSpatialHash.QueryRadius(origin, range, _aimAssistScratch);

		Mob bestMob = null;
		float bestCost = float.PositiveInfinity;
		float bestDistSq = float.PositiveInfinity;
		float bestPitch = 0f;
		float bestYaw = 0f;
		float bestHalfWidth = 0f;

		for (int i = 0; i < _aimAssistScratch.Count; i++)
		{
			Mob mob = _aimAssistScratch[i];
			if (mob == null || !mob.CanTarget(weaponData))
			{
				continue;
			}
			Vector3 center = mob.AimCenter;
			Vector3 delta = center - origin;
			float horizontalDistSq = delta.X * delta.X + delta.Z * delta.Z;
			if (horizontalDistSq < 1e-6f)
			{
				continue;
			}
			float horizontalDist = Mathf.Sqrt(horizontalDistSq);
			// Range gate = true 3D distance, matching the shot's reach exactly. The
			// shot flies a straight line of length `range`, so the hittable set is a
			// sphere of radius `range`; gating the assist on that same sphere means
			// it only ever pitches toward a target the shot can actually reach — no
			// "aim pulls up at it but the arrow falls short" zone. (A per-axis XZ/Y
			// gate would be a taller cylinder whose far-high rim sits out at
			// range*sqrt(2), outside the sphere.) distSq is reused below as the
			// closest-candidate tiebreak.
			float distSq = horizontalDistSq + delta.Y * delta.Y;
			if (distSq > range * range)
			{
				continue;
			}
			float targetPitch = Mathf.Atan2(delta.Y, horizontalDist);
			if (pitchRangeRad > 0f && Mathf.Abs(targetPitch) > pitchRangeRad)
			{
				continue;
			}
			float targetYaw = Mathf.Atan2(delta.X, delta.Z);
			float deltaYaw = Mathf.AngleDifference(stickYaw, targetYaw);
			if (Mathf.Abs(deltaYaw) > yawAssistRad)
			{
				continue;
			}
			// LOS clip against environment — keeps the assist from acquiring
			// a mob behind a wall.
			// we already have the exact target point; if the env ray hits
			// before reaching AimCenter, the mob is occluded.
			using var envQuery = PhysicsRayQueryParameters3D.Create(origin, center, (uint)ECollisionLayer.Impact);
			envQuery.CollideWithBodies = true;
			envQuery.CollideWithAreas = false;
			envQuery.Exclude = selfBodyExclude;
			var envResult = spaceState.IntersectRay(envQuery);
			if (envResult.Count > 0)
			{
				continue;
			}
			// Width-aware angular cost: mobs the aim already covers score 0
			// and tie-break on distance. clearanceRadius is the authored
			// mob half-width used for path clearance — same physical width
			// as the silhouette we want to "stick to".
			float radius = mob.mobData != null ? mob.mobData.clearanceRadius : 0.4f;
			float halfWidth = Mathf.Atan2(radius, horizontalDist);
			float angular = Mathf.Sqrt(deltaYaw * deltaYaw + targetPitch * targetPitch);
			float cost = Mathf.Max(0f, angular - halfWidth);
			if (cost < bestCost || (cost == bestCost && distSq < bestDistSq))
			{
				bestCost = cost;
				bestDistSq = distSq;
				bestMob = mob;
				bestPitch = targetPitch;
				bestYaw = targetYaw;
				bestHalfWidth = halfWidth;
			}
		}

		if (bestMob == null)
		{
			// No candidate in the cone → no bias at all. The next tick will
			// re-evaluate; this is a pure spatial function of stickYaw and
			// the world, no time-domain memory.
			ClearAimAssist();
			return;
		}
		_aimAssistTarget = bestMob;

		// Curve input: how far the stick yaw is OUTSIDE the target's
		// silhouette. Inside the silhouette → 0 (max assist); at the cone
		// edge → coneExcess (zero assist). Same scalar drives both yaw and
		// pitch bias so they fade in/out together as the player pans across
		// the target.
		float stickDeltaYaw = Mathf.Abs(Mathf.AngleDifference(stickYaw, bestYaw));
		float excessYaw = Mathf.Max(0f, stickDeltaYaw - bestHalfWidth);
		float coneExcess = yawAssistRad - bestHalfWidth;
		float t01 = coneExcess <= 0f ? 1f : (1f - Mathf.SmoothStep(0f, coneExcess, excessYaw));
		float bias = strength * t01;

		if (bias > 0f)
		{
			Rotation = new Vector3(0f, Mathf.LerpAngle(stickYaw, bestYaw, bias), 0f);
		}
		// Pitch has NO manual counterpart — the stick only drives yaw — so the
		// assist must commit fully to the target's elevation, otherwise a steeply
		// elevated target (a perched bird overhead) is unhittable: scaling pitch
		// by the yaw-nudge strength would leave the aim line short of it with no
		// way to finish the aim. Fade it in with cone proximity (t01) only, not
		// `strength`, so it eases in as the player pans onto the target and
		// reaches the true target pitch at full lock. A weapon with no pitch
		// range fires flat.
		_aimPitchRadians = pitchRangeRad > 0f ? t01 * bestPitch : 0f;
	}

	void ClearAimAssist()
	{
		_aimPitchRadians = 0f;
		_aimAssistTarget = null;
	}
	// Device-tagged aim input for the reticle's positional cursor, snapshotted
	// once per reticle frame. The active device travels WITH the value so
	// AimingReticle interprets it correctly without re-querying
	// InputDevice.Current at each read site (the value's MEANING is
	// device-dependent — gamepad is a rate basis, mouse is consumed motion —
	// which is exactly the context a bare Vector2 loses). Camera-yaw-rotated at
	// the input boundary. Directional aim doesn't read this — its heading flows
	// through the player's body facing (_inputLook) — so this serves only the
	// positional/arced path. "Consume" because the mouse value is a per-frame
	// motion delta that this read clears; the gamepad value is an idempotent
	// re-sample of the stick.
	public AimInput ConsumeAimInput()
	{
		if (InputDevice.Current == InputDevice.EDevice.Gamepad)
		{
			// Stick deflection (rate basis); re-sampled each frame, nothing to clear.
			// While an aimed charge roots the player the left stick has nothing else
			// to do, so it aims too; the right stick wins when both are deflected.
			Vector3 stick = _inputLook;
			if (stick == Vector3.Zero && _aimSlot != EInventorySlot.None && _runner != null && _runner.LocksMovement)
			{
				stick = _inputMove;
			}
			return new AimInput(InputDevice.EDevice.Gamepad, new Vector2(stick.X, stick.Z));
		}
		// Mouse: hand off the accumulated motion delta and reset, so the next frame
		// starts fresh (a frame with no motion contributes zero, not a stale repeat).
		Vector2 delta = new(_mouseAimWorldDelta.X, _mouseAimWorldDelta.Z);
		_mouseAimWorldDelta = Vector3.Zero;
		return new AimInput(InputDevice.EDevice.KeyboardMouse, delta);
	}

	// Snap the player's body yaw to face `worldPos`. Used by the aiming
	// reticle when a charge tier transitions from Positional to Directional
	// so the next directional raycast fires through the previous cursor
	// instead of the previously-held facing. No-op if the target sits on
	// top of the player (sub-millimeter offset → no defined direction).
	public void SnapAimYawToward(Vector3 worldPos)
	{
		Vector3 delta = worldPos - GlobalPosition;
		if (delta.X * delta.X + delta.Z * delta.Z < 1e-6f)
		{
			return;
		}
		Rotation = new Vector3(0f, Mathf.Atan2(delta.X, delta.Z), 0f);
	}

	public ulong GameTimeMs => _world?.GameTimeMs ?? 0;
	public uint AttackHurtboxMask => (uint)ECollisionLayer.HurtBox;
	public HurtBox SelfHurtBox => _hurtBox;
	public Node3D AttackerNode => this;
	public float BodyScale => 1f;
	public float OutgoingDamageMultiplier => _statusEffects?.FoldStat(EStat.OutgoingDamage, 1f) ?? 1f;
	// IActionActor — melee-only damage scale from the hosted member's strength.
	public float MeleeDamageMultiplier => MemberAttribute(EStat.AttributeStrength);

	// IActionActor — per-level offense scale from the forge upgrade occupying the
	// firing weapon's slot (Melee/Ranged); other slots (consumables, unarmed) carry
	// no upgrade and resolve to a neutral 1. Scales outgoing damage + delivered
	// buildups via the shared SimData curve. See StatusEffectController.ActiveUpgradeLevel.
	public float OutgoingLevelScale(EInventorySlot slot)
	{
		EUpgradeSlot upgradeSlot = slot switch
		{
			EInventorySlot.WeaponLeft => EUpgradeSlot.Melee,
			// A parry's counter-strike is a melee blow.
			EInventorySlot.Shield => EUpgradeSlot.Melee,
			EInventorySlot.WeaponRight => EUpgradeSlot.Ranged,
			_ => EUpgradeSlot.None,
		};
		if (upgradeSlot == EUpgradeSlot.None)
		{
			return 1f;
		}
		int level = _statusEffects?.ActiveUpgradeLevel(upgradeSlot) ?? 0;
		return _world?.SimData?.LevelOutgoingScale(level) ?? 1f;
	}

	// Receiver-side per-level resistance (<=1) from the forge upgrade on the Armor
	// slot, applied to incoming damage (Player.ApplyResistance) and combat buildup
	// (StatusEffectController via the incomingLevelResist callback). Neutral 1 when
	// no Armor upgrade is slotted.
	public float IncomingLevelResist => _world?.SimData?.LevelIncomingResist(_statusEffects?.ActiveUpgradeLevel(EUpgradeSlot.Armor) ?? 0) ?? 1f;
	public ETeam ActorTeam => ETeam.Player;
	// IActionActor — fire any active status effect's on-attack-impact burst at
	// the swing/ray impact point. Shares the controller path with Mob so an
	// enchant authored as a StatusEffectData works identically on the player.
	public void TriggerAttackImpact(Vector3 position) => _statusEffects?.TriggerAttackImpact(this, position);
	public void OnAttack() => _statusEffects?.RemoveOnAttack();
	// IActionActor — body-carried on-attack projectile mods (a Fairy boon's
	// homing missiles), fired by the Melee / Hitscan handlers regardless of the
	// wielded weapon. Shares the controller path with Mob.
	public Godot.Collections.Array<WeaponModData> BodyOnAttackMods(EWeaponModAttackTrigger trigger, EInventorySlot slot) => _statusEffects?.BodyOnAttackMods(trigger, slot);
	// Positional-aim handlers (DoSpawnAreaEffect) read the live aim cursor
	// off the reticle. Nullable in case Initialize hasn't run; callers check
	// HasAimWorldPosition before reading AimWorldPosition.
	public AimingReticle AimingReticle => _aimingReticle;
	public void PlayAnim(EAnimation anim, float animDuration)
	{
		PlayOneShot(anim, animDuration: animDuration);
	}

	// Seeded from an ApplyMotion event. Direction resolves per the event's
	// EMotionDirection: Movement prefers active move input (lets a dash go
	// sideways / backward independent of facing) and falls back to facing
	// when there's no input; Facing always commits to body yaw (a weapon
	// lunge strikes where the player aims, not where the stick is pushed).
	// A negative forwardSpeed (a hop-back / recoil event) is folded into
	// _dashDir so the body travels the reverse axis while _dashSpeed stays a
	// positive magnitude — this keeps the wall-slide reprojection, head-on
	// test, and speed-line emitter (all keyed off _dashDir as the true travel
	// heading) correct. The dash state machine in _PhysicsProcess consumes
	// these fields.
	// Target drives at the aim-assist pick and turns the body onto it first, so
	// a facing-locked lunge strikes where it is going; the duration is cut so
	// the motion ends at the target's body edge (clearanceRadius) instead of
	// carrying past it.
	// `freezeGravity` is ignored: the player cannot leave the ground under their
	// own power, so there is no dash hang to suppress gravity for. Mobs (fliers
	// in particular) still honour it.
	public void ApplyMotion(float forwardSpeed, float duration, float durationMultiplier, bool freezeGravity, EMotionDirection direction)
	{
		duration *= durationMultiplier;
		Vector3 dir = new Vector3(Mathf.Sin(Rotation.Y), 0f, Mathf.Cos(Rotation.Y));
		if (direction == EMotionDirection.Movement && _inputMove.LengthSquared() > 0f)
		{
			dir = _inputMove.Normalized();
		}
		else if (direction == EMotionDirection.Target && IsAimAssistTargetLive() && forwardSpeed > 0f)
		{
			Vector3 toTarget = _aimAssistTarget.GlobalPosition - GlobalPosition;
			toTarget.Y = 0f;
			float dist = toTarget.Length();
			if (dist > 0.001f)
			{
				dir = toTarget / dist;
				Rotation = new Vector3(0f, Mathf.Atan2(dir.X, dir.Z), 0f);
				float bodyRadius = _aimAssistTarget.mobData?.clearanceRadius ?? 0f;
				duration = Mathf.Min(duration, Mathf.Max(0f, dist - bodyRadius) / forwardSpeed);
			}
		}
		if (forwardSpeed < 0f)
		{
			dir = -dir;
			forwardSpeed = -forwardSpeed;
		}
		_dashDir = dir;
		_dashSpeed = forwardSpeed;
		_dashTimeRemaining = duration;
		// A dash has just begun — let any held status effect (e.g. the fairy-
		// corpse buff) fire its on-dash burst: a radial knockback + Dizzy
		// shockwave around the player. No-op unless an active effect authors one.
		_statusEffects?.TriggerDashBurst(this, GlobalPosition);
	}
}

// Device-tagged aim input consumed by AimingReticle's positional cursor. The
// device is carried alongside the value because the positional cursor advances
// the two devices by DIFFERENT accumulation laws — and only the device tells
// the reticle which to apply:
//   • Gamepad: Value is the right-stick deflection (camera-yaw-rotated, 0..1).
//     A RATE basis — the cursor integrates it as velocity (× range × speed × dt),
//     so it keeps moving while the stick is held. Range-coupled by design.
//   • Mouse: Value is the cursor's world-XZ delta accumulated since the last
//     reticle frame (camera-yaw-rotated, meters). An absolute DELTA the cursor
//     adds directly — it moves only when the mouse moves, and the gain is
//     range-independent (range only clamps the result).
public readonly record struct AimInput(InputDevice.EDevice Device, Vector2 Value);
