using Godot;
using Godot.Collections;
using System;
using System.Collections.Generic;

// World pickup. The pickup model is decided at run time per (player,
// inventory) pair: if the player already has a same-kind non-full stack and
// the whole pile would top off into those existing stacks, walking near the
// pile is enough — InteractArea.BodyEntered fires and the loot deposits.
// Otherwise (fresh item, full stacks, non-stackable, or explicitly dropped by
// the player) the same area's interact-highlight path takes over and pickup
// runs through the action runner so the player has to press Interact. One
// Area3D drives both — the auto-pickup probe and the interact-highlight scan
// share the same volume so the two modes can't disagree on range.
[GlobalClass]
public partial class Loot : RigidBody3D, IInteractive, IWorldEntity, ISyncsSimState
{
	[Export] private CollisionShape3D _collisionShape;
	[Export] private AnimationPlayer _animationPlayer;
	[Export] private Area3D _interactArea;
	[Export] private HurtBox _hurtBox;
	[Export] private Node3D _hudNode;
	[Export] private Sprite3D _sprite;
	// Anchor a ItemData.worldModel is parented under when the dropped item
	// renders as a 3D mesh instead of the flat sprite (e.g. the elite crown).
	[Export] private Node3D _modelAnchor;
	[Export] private PackedScene _pickupEffectScene;
	[Export] private PackedScene _spawnEffectScene;
	// Played at the loot's position when it expires (ItemData.removeTimeMs).
	// Same Fx.Create one-shot pattern as the pickup/spawn effects; null leaves
	// the despawn silent (e.g. test scenes that don't author a remove cue).
	[Export] private PackedScene _removeEffectScene;
	// How long after spawn an impulse-launched pickup becomes grabbable, even
	// if it's still moving. Lets arrows be recovered mid-flight after the
	// initial firing arc has cleared the shooter; loot that comes to rest
	// before this elapses unlocks pickup at rest via Settle() instead.
	[Export] private float _pickupReadyDelaySeconds = 0.6f;
	// Clearance kept between the top of an arcing pile and a ceiling above its
	// start, so a pile ejected in a low tunnel flattens its arc instead of
	// passing through the roof.
	[Export(PropertyHint.Range, "0,2,0.05")] private float _arcCeilingClearance = 0.6f;

	// Longest-side pixel budget for an auto-derived world pickup sprite. When
	// an item authors no worldSprite, its (full-res) inventory icon is
	// point-downsampled to this many chunky pixels (see GetChunkyPickupTexture)
	// so the dropped pickup reads at the same chunky scale as hand-authored
	// pickup art instead of rendering the big inventory icon 1:1.
	[Export] private int _pickupMaxChunkyPixels = 16;

	// Water physics tuning. Same shape as MobData / PlayerData — small items
	// bob more aggressively to the surface, ride currents readily, and don't
	// sink fast when displaced downward. Defaults chosen for typical
	// stackable loot; per-loot overrides can be authored on derived scenes
	// (e.g. a heavy iron ingot with low buoyancy that just sinks).
	[Export] private float _buoyancyAcceleration = 15f;
	[Export] private float _waterDrag = 5f;
	[Export] private float _waterSinkSpeed = 1f;
	[Export] private float _waterSurfaceOffset = 0.3f;
	[Export] private float _waterCurrentDrag = 3f;

	// Loot magnet. An eligible pickup (CollectsWithoutInteract) inside the player's attract sphere
	// (Player._pickupAttractArea) flies toward them when the path is clear:
	// _magnetAcceleration ramps its speed toward the player up to _magnetMaxSpeed,
	// aimed _magnetTargetHeight up the player's body. The item stays a rigidbody
	// while seeking, so it flies "using collision" (a wall it clips into stops
	// it), and losing line of sight drops it back to normal physics until the
	// path clears. Per-loot so a heavy pickup could feel more sluggish.
	[Export] private float _magnetAcceleration = 45f;
	[Export] private float _magnetMaxSpeed = 14f;
	[Export] private float _magnetTargetHeight = 1.0f;
	// Distance from the aim point at which a seeking pickup counts as collected.
	// The interact box is a few tens of cm across and the loot covers ~20cm per
	// physics tick at full seek speed, so waiting on an area overlap lets a
	// grazing approach slip past — proximity is what actually ends the flight.
	[Export] private float _magnetCaptureRadius = 0.5f;
	// Height above the loot's origin the line-of-sight ray leaves from — lifts
	// the origin off the ground so a lip of terrain right at its feet doesn't
	// read as blocked. (Its own Passive body is never on the Solid ray mask, so
	// the loot can't self-block regardless.)
	[Export] private float _losRayHeight = 0.3f;

	// Authored interaction list. The first entry's events should include an
	// OpenInteractive event that triggers Complete() — that's how the runner
	// signals "the loot has been collected."
	[Export] private Array<InteractiveAction> _actions = new();

	private LootSimState _simState;
	private bool _pickedUp;
	private bool _removed;
	private Sim _world;
	private Vector3 _initialImpulse;
	// Ejected loot flies a scripted parabola to a landing chosen by Sim (a cell
	// the player can walk to) and only becomes a physics body once it lands.
	// Kinematic for the flight, so nothing it brushes can deflect it off course.
	private Vector3? _arcLanding;
	private bool _arcing;
	private Vector3 _arcFrom;
	private Vector3 _arcTo;
	private float _arcLaunchSpeedY;
	private float _arcGravity;
	private float _arcDuration;
	private ulong _arcStartMs;
	private Player _picker;
	private bool _playSpawnEffects;
	// GameTimeMs stamp captured the first frame the pickup ticks, so its
	// pickup-ready delay and ItemData.removeTimeMs despawn run on the sim clock
	// (slow with slow-mo, frame-rate independent, matching the codebase's
	// duration convention) rather than wall-clock frames. Local to the live
	// instance — re-stamps at 0 age if the chunk unloads and re-streams the loot.
	private ulong _spawnTimeMs;
	private bool _spawnStamped;
	// Water-physics state. _swimming flips when the loot's feet voxel is
	// water; _gravityScaleSwimActive tracks whether engine gravity has been
	// zeroed so ApplyWaterPhysics alone controls vertical motion (mirrors
	// Mob's pattern). _gravityScaleAuthored captures the scene-authored
	// gravity_scale once so the value is restored verbatim on water exit.
	private bool _swimming;
	private float _waterSurfaceY;
	private float _gravityScaleAuthored;
	private bool _gravityScaleCaptured;
	private bool _gravityScaleSwimActive;

	// Loot-magnet state. _attractor is the player whose pickup-attract sphere
	// this loot is currently inside (set/cleared by Player on area enter/exit);
	// _seeking is true only on ticks it's actively flying toward them (eligible +
	// clear LOS). _seekGravityActive tracks whether engine gravity is zeroed for
	// the flight so StopSeeking restores the authored scale exactly once.
	private Player _attractor;
	// Knockback response to being hit (see OnHurtBoxHit). Impulse is scaled by
	// the hit's own knockbackDistance, so a bomb throws loot further than a
	// club tap; the minimum keeps a zero-knockback hit from being a no-op.
	[Export] private float _knockbackImpulse = 2.5f;
	[Export(PropertyHint.Range, "0,2,0.01")] private float _knockbackUpwardBias = 0.6f;
	[Export(PropertyHint.Range, "0,5,0.01")] private float _knockbackMinDistance = 0.5f;
	private bool _seeking;
	private bool _seekGravityActive;
	// Set once the spawn arc has cleared (_pickupReadyDelaySeconds elapsed or the
	// body settled). The magnet waits on it so a chest's burst is seen landing
	// before it is vacuumed up.
	private bool _pickupReady;
	// Scalar flight speed, ramped by _magnetAcceleration. Kept separate from
	// LinearVelocity so the seek direction is re-aimed from scratch every tick
	// (see UpdateMagnet).
	private float _seekSpeed;

	// Timed-emergence state (ItemData.timedEmergence). Drives a buried->risen
	// animation of the visual only — the rigidbody stays settled on the ground.
	// All timing runs on the sim clock (GameTimeMs) so interactivity unlocks
	// deterministically once the rise completes. Inert unless IsTimedEmergent.
	private enum EmergeState { Uninitialized, Hidden, Emerging, Visible, Retracting }
	private EmergeState _emergeState = EmergeState.Uninitialized;
	private ulong _emergeStartMs;   // GameTimeMs the current emerge/retract began.
	private bool _emergePending;    // A staggered transition is scheduled.
	private bool _emergePendingInWindow; // Target window-membership of the pending transition.
	private bool _emergeRawInWindow; // Last-seen window membership, to spot transitions.
	private ulong _emergeDeadlineMs; // GameTimeMs the staggered transition fires.
	private Node3D _emergeVisual;   // Cached sprite (or model anchor) being animated.
	private Vector3 _emergeRestPos; // Authored rest local position/scale, captured once.
	private Vector3 _emergeRestScale;
	private float _emergeFraction;  // 0 = buried/hidden, 1 = fully risen.

	private TimedEmergenceData TimedEmergence =>
		(_simState?.Item?.data ?? _simState?.Data)?.timedEmergence;
	private bool IsTimedEmergent => TimedEmergence != null;

	// How many items are in this pile. World-spawned loot carries only Data and is
	// always a single item.
	public int StackCount => _simState?.Item?.stackCount ?? 1;
	public bool IsStackable => (_simState?.Item?.data ?? _simState?.Data)?.IsStackable ?? false;

	// The item this pile would hand over, for display (the HUD's info panel).
	// World-spawned loot carries only Data, so this allocates a fresh state for it.
	public ItemState CreateDisplayItem()
	{
		return _simState?.Item ?? _simState?.Data?.CreateState();
	}

	public Vector3 hudPosition => _hudNode != null ? _hudNode.GlobalPosition : GlobalPosition;

	public override void _Ready()
	{
		if (_interactArea != null)
		{
			_interactArea.BodyEntered += OnInteractAreaBodyEntered;
		}

		if (_hurtBox != null)
		{
			_hurtBox.OnHit = OnHurtBoxHit;
			_hurtBox.PredictHit = _ => new HitPrediction(EHitResult.Object, EDamageTriggerFlags.None);
		}

		if (_arcLanding.HasValue)
		{
			BeginArc(_arcLanding.Value);
		}
		else if (_initialImpulse != Vector3.Zero)
		{
			CanSleep = false;
			ContactMonitor = true;
			MaxContactsReported = 1;
			ApplyCentralImpulse(_initialImpulse);
		}
		else
		{
			Settle();
		}

		if (IsTimedEmergent)
		{
			// Start buried so there's no one-frame flash of the full sprite
			// before the first _Process tick snaps to the correct phase.
			CacheEmergeVisual();
			ApplyEmergeFraction(0f);
			SetEmergeInteractable(false);
		}
	}

	public override void _Process(double delta)
	{
		using var _prof = Profiler.Sample("Loot.Process");
		if (_pickedUp || _removed || _world == null)
		{
			return;
		}
		ulong now = _world.GameTimeMs;
		if (!_spawnStamped)
		{
			_spawnTimeMs = now;
			_spawnStamped = true;
		}
		ulong ageMs = now - _spawnTimeMs;
		if (IsTimedEmergent)
		{
			// Timed-emergent loot owns its own interact-area gating (only while
			// fully risen), so the standard "enable once the spawn arc clears"
			// path below is skipped for it.
			UpdateEmergence(now);
		}
		// Enable the interact area once the firing arc has cleared without
		// freezing the body — pickup remains available even if the loot is
		// still tumbling. Settle() (called from _IntegrateForces on rest)
		// also sets Monitoring=true, so whichever path fires first wins.
		else if (!_pickupReady && !_arcing
			&& _pickupReadyDelaySeconds > 0f && ageMs >= (ulong)(_pickupReadyDelaySeconds * 1000f))
		{
			_pickupReady = true;
			if (_interactArea != null)
			{
				_interactArea.Monitoring = true;
			}
		}
		ItemData data = _simState?.Item?.data ?? _simState?.Data;
		if (data != null && data.removeTimeMs > 0 && ageMs >= (ulong)data.removeTimeMs)
		{
			Expire();
			return;
		}
	}

	private void Expire()
	{
		if (_removed || _pickedUp)
		{
			return;
		}
		_removed = true;
		// Reuse the PickedUp latch on the sim state — the only thing that
		// flag gates is LootSimState.CreateEntity returning null, which is
		// exactly the behavior we want for expired loot (don't respawn it
		// when the chunk re-streams).
		if (_simState != null)
		{
			_simState.PickedUp = true;
			_simState.OnRemovedFromWorld();
		}
		if (_removeEffectScene != null)
		{
			Fx.Create(_removeEffectScene, GetParent(), Position);
		}
		if (_collisionShape != null)
		{
			_collisionShape.Disabled = true;
		}
		if (_interactArea != null)
		{
			_interactArea.Monitoring = false;
		}
		_world?.RemoveEntity(this);
		// Play the PickedUp shrink/lift animation as the despawn outro — same
		// visual outro as a player pickup, so a pickup timing out reads as
		// "vanished" rather than "popped out of existence." OnPickedUpFinished
		// runs QueueFree once the animation ends. No animation player → free
		// immediately.
		if (_animationPlayer != null)
		{
			_animationPlayer.AnimationFinished += OnPickedUpFinished;
			_animationPlayer.Play("PickedUp");
		}
		else
		{
			QueueFree();
		}
	}

	public override void _IntegrateForces(PhysicsDirectBodyState3D state)
	{
		if (_pickedUp || Freeze)
		{
			return;
		}

		// While flying to the player the magnet drives velocity every tick — don't
		// let a graze-contact settle (and freeze) it mid-flight.
		if (_seeking)
		{
			return;
		}

		// Don't settle (and freeze) while in water — buoyancy and currents
		// need to keep acting on the body so it bobs and drifts. The
		// _PhysicsProcess water path will handle wake-up if a settled item
		// later gets submerged (e.g. tide rises into a stash).
		if (_swimming)
		{
			return;
		}

		if (state.LinearVelocity.LengthSquared() < 0.25f && state.GetContactCount() > 0)
		{
			Settle();
		}
	}

	public override void _PhysicsProcess(double delta)
	{
		using var _prof = Profiler.Sample("Loot.PhysicsProcess");
		if (_pickedUp || _removed || _world == null)
		{
			return;
		}

		if (!_gravityScaleCaptured)
		{
			_gravityScaleAuthored = GravityScale;
			_gravityScaleCaptured = true;
		}

		if (_arcing)
		{
			UpdateArc();
			return;
		}

		if (UpdateMagnet((float)delta))
		{
			// Magnet owns the body's motion this tick — skip the water/settle path
			// so buoyancy doesn't fight the seek.
			return;
		}

		UpdateWaterState();

		if (_swimming)
		{
			if (Freeze)
			{
				// Wake the body so buoyancy / currents can move it. Switch
				// off the sprite Bob animation — the rigidbody itself now
				// owns the visible vertical motion, and a sprite-Y bob on
				// top would compete with it.
				Freeze = false;
				_animationPlayer?.Play("Idle");
			}
			if (!_gravityScaleSwimActive)
			{
				GravityScale = 0f;
				_gravityScaleSwimActive = true;
			}
			ApplyWaterPhysics((float)delta);
		}
		else if (_gravityScaleSwimActive)
		{
			GravityScale = _gravityScaleAuthored;
			_gravityScaleSwimActive = false;
		}
	}

	// Mirrors Mob.UpdateWaterState minus the swimDepthThreshold gate — small
	// loot floats in puddles too, so any voxel of water at the body's feet
	// counts as "swimming." _waterSurfaceY is the Y of the first non-water
	// voxel above, used as the buoyancy target.
	private void UpdateWaterState()
	{
		WorldState ws = _world.WorldState;
		Vector3 pos = GlobalPosition;
		int fx = Mathf.FloorToInt(pos.X);
		int fy = Mathf.FloorToInt(pos.Y);
		int fz = Mathf.FloorToInt(pos.Z);
		if (!Blocks.IsWater(ws.GetBlockWorld(fx, fy, fz)))
		{
			_swimming = false;
			return;
		}
		int topY = fy;
		while (Blocks.IsWater(ws.GetBlockWorld(fx, topY + 1, fz)))
		{
			topY++;
		}
		_swimming = true;
		_waterSurfaceY = topY + 1;
	}

	// Mirrors Mob.ApplyWaterPhysics: depth-scaled upward buoyancy toward the
	// surface, vertical drag damping the resulting oscillation, and an XZ
	// impulse that drags horizontal velocity toward the local water current
	// so the item rides the river instead of sitting still in the flow.
	private void ApplyWaterPhysics(float dt)
	{
		Vector3 pos = GlobalPosition;
		Vector3 vel = LinearVelocity;
		Vector3 deltaVel = Vector3.Zero;

		float targetY = _waterSurfaceY - _waterSurfaceOffset;
		float depthBelowSurface = targetY - pos.Y;
		if (depthBelowSurface > 0f)
		{
			deltaVel.Y += Mathf.Min(depthBelowSurface, 1f) * _buoyancyAcceleration * dt;
		}
		else
		{
			deltaVel.Y -= _buoyancyAcceleration * 0.5f * dt;
		}

		deltaVel.Y -= vel.Y * _waterDrag * dt;

		Vector3 current = _world.WorldState.SampleWaterCurrent(pos);
		deltaVel.X += (current.X - vel.X) * _waterCurrentDrag * dt;
		deltaVel.Z += (current.Z - vel.Z) * _waterCurrentDrag * dt;

		ApplyImpulse(deltaVel * Mass);

		if (LinearVelocity.Y < -_waterSinkSpeed)
		{
			Vector3 v = LinearVelocity;
			LinearVelocity = new Vector3(v.X, -_waterSinkSpeed, v.Z);
		}
	}

	// --- Loot magnet -------------------------------------------------------
	// Called by Player when this loot enters/leaves that player's pickup-attract
	// sphere. The per-tick seek in UpdateMagnet decides eligibility + LOS; here we
	// only track which player is in range, preferring the active (controlled)
	// member so an idle party member standing nearby can't claim the magnet.
	public void OnEnterAttractRange(Player player)
	{
		if (player == null)
		{
			return;
		}
		if (_attractor != null && _attractor != player
			&& IsInstanceValid(_attractor) && _attractor.IsActive && !player.IsActive)
		{
			return;
		}
		_attractor = player;
	}

	public void OnExitAttractRange(Player player)
	{
		if (_attractor == player)
		{
			_attractor = null;
			StopSeeking();
		}
	}

	// Drive the loot toward its attractor when it's an eligible material pickup
	// with a clear line of sight. Returns true on ticks it's actively seeking
	// (the caller then hands motion entirely to the magnet). A blocked path or
	// lost eligibility stops the seek and lets normal physics drop it to ground.
	private bool UpdateMagnet(float dt)
	{
		Player p = _attractor;
		if (p != null && !IsInstanceValid(p))
		{
			p = _attractor = null;
		}
		if (p == null || !IsMagnetEligible(p) || !HasLineOfSight(p) || !IInteractive.CanSee(this, p))
		{
			if (_seeking)
			{
				StopSeeking();
			}
			return false;
		}

		Vector3 target = p.GlobalPosition + Vector3.Up * _magnetTargetHeight;
		Vector3 toTarget = target - GlobalPosition;

		if (!_seeking)
		{
			_seeking = true;
			// Carry over whatever closing speed the loot already had so latching
			// on mid-flight doesn't stop it dead; its sideways momentum is
			// deliberately dropped.
			_seekSpeed = Mathf.Max(0f, LinearVelocity.Dot(toTarget.Normalized()));
			// Guarantee the interact area is probing (timed-emergent loot gates it
			// separately), and stop the idle bob — the magnet owns the loot's
			// vertical motion now.
			if (_interactArea != null)
			{
				_interactArea.Monitoring = true;
			}
			_animationPlayer?.Play("Idle");
		}
		Freeze = false;
		if (!_seekGravityActive)
		{
			GravityScale = 0f;
			_seekGravityActive = true;
		}

		if (toTarget.LengthSquared() <= _magnetCaptureRadius * _magnetCaptureRadius)
		{
			_picker = p;
			FinalizePickup();
			return true;
		}

		// Ramp a scalar speed but re-aim it straight at the target every tick.
		// Accumulating into LinearVelocity instead (a steering "seek") preserves
		// whatever tangential component the spawn impulse or the player's own
		// movement imparted, and the resulting turn radius (v^2/a) is wider than
		// the attract sphere — so the pickup can't converge and orbits instead.
		_seekSpeed = Mathf.Min(_seekSpeed + _magnetAcceleration * dt, _magnetMaxSpeed);
		LinearVelocity = toTarget.Normalized() * _seekSpeed;
		return true;
	}

	// Hand motion back to normal physics after a seek ends (out of range, LOS
	// lost, or no longer fits). Restores the authored gravity so the loot falls
	// and re-settles — the "drop" — and _IntegrateForces re-freezes it at rest.
	private void StopSeeking()
	{
		_seeking = false;
		_seekSpeed = 0f;
		if (_seekGravityActive)
		{
			if (_gravityScaleCaptured)
			{
				GravityScale = _gravityScaleAuthored;
			}
			_seekGravityActive = false;
		}
	}

	// Whether this loot should fly to `player`: one it collects without an
	// interact (CollectsWithoutInteract), not flagged interact-only, and the
	// player is the active (controlled) member. Re-checked every seek tick so it drops the instant the
	// backpack fills or control switches away.
	private bool IsMagnetEligible(Player player)
	{
		if (_pickedUp || _removed || _simState == null || _simState.RequireInteract)
		{
			return false;
		}
		// Timed-emergent loot is only grabbable while fully risen. The seek
		// force-enables the interact area, so without this gate the magnet would
		// vacuum up a mushroom that's still buried outside its window. Everything
		// else waits out its spawn arc.
		if (IsTimedEmergent ? _emergeState != EmergeState.Visible : !_pickupReady)
		{
			return false;
		}
		if (player?.Inventory == null || !player.IsActive)
		{
			return false;
		}
		return CollectsWithoutInteract(player);
	}

	// The one rule for collecting a deposited item without pressing interact: a
	// magnetized apply-on-pickup item (it takes no space), or a stackable item
	// of any category the player ALREADY carries a stack of, whose whole stack
	// fits — or a round the player fired, whatever they carry. Any other kind the
	// player doesn't hold yet is a deliberate pickup.
	private bool CollectsWithoutInteract(Player player)
	{
		ItemData data = _simState.Item?.data ?? _simState.Data;
		if (data is IApplyOnPickup { Magnetized: true })
		{
			return true;
		}
		// A round the player fired comes back on contact, carried kind or not.
		if (data == null || (!_simState.FiredRound && !player.Inventory.HoldsStackOf(data)))
		{
			return false;
		}
		return player.CanTake(data, _simState.Item?.stackCount ?? 1);
	}

	// Clear straight-line path from the loot up to the player's chest. Masks Solid
	// (terrain + porous props) only — the loot's own Passive body and the player's
	// Player-layer body aren't on it, so neither self-blocks the ray.
	private bool HasLineOfSight(Player player)
	{
		Vector3 from = GlobalPosition + Vector3.Up * _losRayHeight;
		Vector3 to = player.GlobalPosition + Vector3.Up * _magnetTargetHeight;
		var query = PhysicsRayQueryParameters3D.Create(from, to, (uint)ECollisionLayer.Solid);
		query.CollideWithAreas = false;
		query.CollideWithBodies = true;
		Dictionary hit = GetWorld3D().DirectSpaceState.IntersectRay(query);
		return hit.Count == 0;
	}

	// --- Eject arc ----------------------------------------------------------
	// A parabola under the body's own gravity (project gravity × GravityScale),
	// so the flight reads the same as the fall physics gives it afterwards. The
	// apex is a rolled height above the higher end, cut down to fit under a
	// ceiling over the start. Timed on the sim clock.
	private void BeginArc(Vector3 landing)
	{
		_arcing = true;
		_arcFrom = GlobalPosition;
		_arcTo = landing;
		FreezeMode = FreezeModeEnum.Kinematic;
		Freeze = true;
		_animationPlayer?.Play("Idle");

		float gravity = (float)ProjectSettings.GetSetting("physics/3d/default_gravity") * GravityScale;
		_arcGravity = Mathf.Max(gravity, 0.01f);

		SimData simData = _world?.SimData;
		float heightMin = simData?.lootArcHeightMin ?? 0f;
		float heightMax = simData?.lootArcHeightMax ?? 0f;
		float floorY = Mathf.Max(_arcFrom.Y, _arcTo.Y);
		float apexY = floorY + Mathf.Lerp(heightMin, heightMax, GD.Randf());
		if (TryCeilingAbove(_arcFrom, apexY + _arcCeilingClearance, out float ceilingY))
		{
			apexY = Mathf.Max(floorY, Mathf.Min(apexY, ceilingY - _arcCeilingClearance));
		}

		_arcLaunchSpeedY = Mathf.Sqrt(2f * _arcGravity * (apexY - _arcFrom.Y));
		float riseTime = _arcLaunchSpeedY / _arcGravity;
		float fallTime = Mathf.Sqrt(2f * (apexY - _arcTo.Y) / _arcGravity);
		_arcDuration = riseTime + fallTime;
		_arcStartMs = _world?.GameTimeMs ?? 0;
	}

	private bool TryCeilingAbove(Vector3 from, float toY, out float ceilingY)
	{
		ceilingY = toY;
		if (toY <= from.Y)
		{
			return false;
		}
		var query = PhysicsRayQueryParameters3D.Create(from + Vector3.Up * 0.1f, new Vector3(from.X, toY, from.Z),
			(uint)ECollisionLayer.Solid);
		query.CollideWithAreas = false;
		Dictionary hit = GetWorld3D().DirectSpaceState.IntersectRay(query);
		if (hit.Count == 0)
		{
			return false;
		}
		ceilingY = ((Vector3)hit["position"]).Y;
		return true;
	}

	private void UpdateArc()
	{
		float t = (_world.GameTimeMs - _arcStartMs) / 1000f;
		if (t >= _arcDuration)
		{
			EndArc();
			return;
		}
		float u = _arcDuration > 0f ? t / _arcDuration : 1f;
		float y = _arcFrom.Y + _arcLaunchSpeedY * t - 0.5f * _arcGravity * t * t;
		GlobalPosition = new Vector3(
			Mathf.Lerp(_arcFrom.X, _arcTo.X, u),
			y,
			Mathf.Lerp(_arcFrom.Z, _arcTo.Z, u));
	}

	// Landed: from here on it is an ordinary settled pile, and anything that
	// hits it (a blast) wakes it into physics.
	private void EndArc()
	{
		_arcing = false;
		GlobalPosition = _arcTo;
		FreezeMode = FreezeModeEnum.Static;
		Settle();
	}

	private void Settle()
	{
		Freeze = true;
		// Timed-emergent loot stays frozen on the ground here, but its
		// monitoring and idle animation are driven by the emergence state
		// machine (only once fully risen) — don't unlock pickup or start the
		// bob while it's still buried outside its window.
		if (IsTimedEmergent)
		{
			return;
		}
		// Enable monitoring after settle so the area only starts probing once
		// the loot is at rest — avoids spurious BodyEntered events from
		// graze-collisions during the post-spawn flight arc.
		_pickupReady = true;
		if (_interactArea != null)
		{
			_interactArea.Monitoring = true;
		}
		if (_animationPlayer == null)
		{
			return;
		}
		if (_simState == null || _simState.BobsAtRest)
		{
			// Random phase so a patch of placed or streamed-in piles doesn't
			// bob in unison.
			_animationPlayer.Play("Bob");
			_animationPlayer.Seek(GD.Randf() * _animationPlayer.CurrentAnimationLength, update: true);
		}
		else
		{
			_animationPlayer.Play("Idle");
		}
	}

	// --- Timed emergence (ItemData.timedEmergence) -------------------------
	// The visual rises out of the ground while the current time-of-day is inside
	// the authored window and sinks back when it leaves. Only the visual (sprite
	// or model anchor) moves — the rigidbody stays settled — and the pickup is
	// interactive only while fully risen. Driven on the sim clock so the
	// interactivity gate is frame-rate independent and slow-mo aware.
	private void UpdateEmergence(ulong now)
	{
		TimedEmergenceData te = TimedEmergence;
		if (te == null)
		{
			return;
		}
		bool inWindow = te.Contains(_world.WorldState.TimeOfDay01);

		if (_emergeState == EmergeState.Uninitialized)
		{
			// Snap to the current phase on first tick (or after a chunk
			// re-stream) so loot loaded inside its window is already risen and
			// loot loaded outside it is already buried — no spurious animation.
			CacheEmergeVisual();
			_emergeRawInWindow = inWindow;
			if (inWindow)
			{
				_emergeState = EmergeState.Visible;
				ApplyEmergeFraction(1f);
				SetEmergeInteractable(true);
				_animationPlayer?.Play("Idle");
			}
			else
			{
				_emergeState = EmergeState.Hidden;
				ApplyEmergeFraction(0f);
				SetEmergeInteractable(false);
				_animationPlayer?.Stop();
			}
			return;
		}

		// Schedule a staggered transition when the window opens or closes, so a
		// patch of mushrooms doesn't emerge/retract in unison.
		if (inWindow != _emergeRawInWindow)
		{
			_emergeRawInWindow = inWindow;
			_emergePending = true;
			_emergePendingInWindow = inWindow;
			float delaySeconds = te.staggerSeconds > 0f ? te.staggerSeconds * GD.Randf() : 0f;
			_emergeDeadlineMs = now + (ulong)(delaySeconds * 1000f);
		}
		if (_emergePending && now >= _emergeDeadlineMs)
		{
			_emergePending = false;
			if (_emergePendingInWindow)
			{
				BeginEmerge(now);
			}
			else
			{
				BeginRetract(now);
			}
		}

		// Advance the active rise/retract on the sim clock.
		float durMs = Mathf.Max(1f, te.emergeSeconds * 1000f);
		if (_emergeState == EmergeState.Emerging)
		{
			float f = Mathf.Min(1f, (now - _emergeStartMs) / durMs);
			ApplyEmergeFraction(f);
			if (f >= 1f)
			{
				_emergeState = EmergeState.Visible;
				SetEmergeInteractable(true);
				_animationPlayer?.Play("Idle");
			}
		}
		else if (_emergeState == EmergeState.Retracting)
		{
			float f = Mathf.Max(0f, 1f - (now - _emergeStartMs) / durMs);
			ApplyEmergeFraction(f);
			if (f <= 0f)
			{
				_emergeState = EmergeState.Hidden;
				_animationPlayer?.Stop();
			}
		}
	}

	private void BeginEmerge(ulong now)
	{
		if (_emergeState == EmergeState.Visible || _emergeState == EmergeState.Emerging)
		{
			return;
		}
		_emergeState = EmergeState.Emerging;
		// Stay non-interactive until the rise completes, and take the transform
		// back from the idle bob animation for the duration of the rise.
		SetEmergeInteractable(false);
		_animationPlayer?.Stop();
		// Back-date the start by the already-shown fraction so reversing a
		// partial retract continues smoothly instead of snapping.
		_emergeStartMs = BackdatedStart(now, _emergeFraction);
	}

	private void BeginRetract(ulong now)
	{
		if (_emergeState == EmergeState.Hidden || _emergeState == EmergeState.Retracting)
		{
			return;
		}
		_emergeState = EmergeState.Retracting;
		// No longer grabbable the instant it starts sinking.
		SetEmergeInteractable(false);
		_animationPlayer?.Stop();
		_emergeStartMs = BackdatedStart(now, 1f - _emergeFraction);
	}

	// Start time placed `elapsedFraction` of an emerge duration into the past so
	// the animation resumes from the current shown fraction. Clamped so an early
	// transition (small GameTimeMs) can't underflow the unsigned clock.
	private ulong BackdatedStart(ulong now, float elapsedFraction)
	{
		float durMs = Mathf.Max(1f, (TimedEmergence?.emergeSeconds ?? 0f) * 1000f);
		ulong back = (ulong)(Mathf.Clamp(elapsedFraction, 0f, 1f) * durMs);
		return now > back ? now - back : 0;
	}

	private void CacheEmergeVisual()
	{
		if (_emergeVisual != null)
		{
			return;
		}
		// Animate the active visual: the 3D model anchor when this loot renders a
		// mesh, otherwise the flat sprite.
		bool hasModel = (_simState?.Item?.data ?? _simState?.Data)?.worldModel != null;
		_emergeVisual = hasModel ? _modelAnchor : _sprite;
		if (_emergeVisual != null)
		{
			_emergeRestPos = _emergeVisual.Position;
			_emergeRestScale = _emergeVisual.Scale;
		}
	}

	// Pose the visual at `f` along buried(0)->risen(1): scaled from zero and
	// lifted from RiseDistance below the rest pose up to it.
	private void ApplyEmergeFraction(float f)
	{
		_emergeFraction = f;
		if (_emergeVisual == null)
		{
			return;
		}
		float rise = TimedEmergence?.riseDistance ?? 0f;
		_emergeVisual.Visible = f > 0f;
		_emergeVisual.Scale = _emergeRestScale * f;
		_emergeVisual.Position = _emergeRestPos + new Vector3(0f, -rise * (1f - f), 0f);
	}

	private void SetEmergeInteractable(bool on)
	{
		if (_interactArea != null)
		{
			// Gate both the auto-pickup probe (Monitoring) and the
			// interact-highlight detection (Monitorable) so buried loot is
			// neither grabbed nor highlighted.
			_interactArea.Monitoring = on;
			_interactArea.Monitorable = on;
		}
	}

	// Loose loot is scattered by anything that hits it — a bomb blast, a swung
	// weapon. Purely physical: loot has no health, so the hit's damage and status
	// payload are ignored and only its direction + knockback drive the impulse.
	// Reached via the HurtBox on ECollisionLayer.Debris, which only the
	// every-overlap attack queries mask, so this never costs a mob its hit.
	private void OnHurtBoxHit(HitInfo hit)
	{
		// A continuous zone (a gas cloud) hits every physics tick; pushing on each
		// one integrates into a launch that throws the item across the map.
		if (_pickedUp || _removed || _seeking || _arcing || hit.dot)
		{
			return;
		}
		Vector3 dir = hit.KnockbackDirection;
		if (dir.LengthSquared() < 0.0001f)
		{
			return;
		}
		// Bias upward so a flat sweep pops the item into an arc instead of
		// grinding it along the ground.
		Vector3 launch = (dir.Normalized() + Vector3.Up * _knockbackUpwardBias).Normalized();
		float strength = _knockbackImpulse * Mathf.Max(hit.knockbackDistance, _knockbackMinDistance);
		Wake();
		ApplyCentralImpulse(launch * strength);
	}

	// Return a settled (frozen) item to live physics so an
	// impulse actually moves it, and let _IntegrateForces re-Settle it when it
	// comes to rest. Mirrors what the magnet does when it latches on.
	private void Wake()
	{
		if (_interactArea != null)
		{
			_interactArea.Monitoring = true;
		}
		if (_gravityScaleSwimActive && _gravityScaleCaptured)
		{
			GravityScale = _gravityScaleAuthored;
			_gravityScaleSwimActive = false;
		}
		if (Freeze)
		{
			Freeze = false;
			_animationPlayer?.Play("Idle");
		}
		// A settled body has usually gone to sleep, and Jolt drops impulses
		// applied to a sleeping body — wake it or the knockback silently no-ops.
		Sleeping = false;
	}

	private void OnInteractAreaBodyEntered(Node body)
	{
		if (_pickedUp || body is not Player player)
		{
			return;
		}
		// Body entry only acts when the inventory state allows auto-pickup.
		// Otherwise the same area's interact-highlight path is what the
		// player uses, via the action runner.
		if (!CanAutoPickup(player))
		{
			return;
		}
		_picker = player;
		FinalizePickup();
	}

	// Auto-pickup on contact follows CollectsWithoutInteract; everything else
	// falls through to the press-to-interact path.
	private bool CanAutoPickup(Player player)
	{
		if (_simState == null || _simState.RequireInteract)
		{
			return false;
		}
		if (player?.Inventory == null)
		{
			return false;
		}

		return CollectsWithoutInteract(player);
	}

	public bool CanInteract() => !_pickedUp && !_arcing && (!IsTimedEmergent || _emergeState == EmergeState.Visible);
	public bool CanActorInteract(Player player)
	{
		if (_pickedUp || _arcing || player?.Inventory == null)
		{
			return false;
		}
		// Timed-emergent loot is only grabbable once fully risen.
		if (IsTimedEmergent && _emergeState != EmergeState.Visible)
		{
			return false;
		}
		// Auto-pickup loot suppresses its own interact highlight — body entry
		// will commit the pickup on the next physics frame, so showing the
		// "press to interact" affordance would just flicker.
		// Backpack room is deliberately NOT gated here: loot that won't fit stays
		// targetable so the press can be refused with a reason (PickupFitsRequirement
		// on the Pick Up action) instead of the pile silently ignoring the player.
		return !CanAutoPickup(player);
	}

	// Whether picking this up would land in `player`'s backpack in full.
	public bool FitsIn(Player player)
	{
		if (player?.Inventory == null)
		{
			return false;
		}
		// A boon-offering pickup (fairy corpse) opens the upgrade screen and
		// never deposits an item, so the backpack-fit gate below doesn't apply.
		if (OffersBoons)
		{
			return true;
		}
		ItemData data = _simState?.Item?.data ?? _simState?.Data;
		if (data == null)
		{
			return true;
		}
		return player.CanTake(data, _simState.Item?.stackCount ?? 1);
	}

	public Array<InteractiveAction> GetActions(Player player)
	{
		if (_actions == null || _actions.Count == 0)
		{
			return null;
		}
		_picker = player;
		return _actions;
	}

	// Called from the action's OpenInteractive event handler at the
	// authored t=N moment. Deposits the carried item into the picker's
	// inventory (if any) and removes the loot from the world.
	public void Complete(InteractiveAction action)
	{
		if (_pickedUp || _picker == null)
		{
			return;
		}
		// A boon-offering pickup (fairy corpse) doesn't enter the inventory —
		// interacting opens the upgrade screen and the corpse stays put until a
		// boon is actually claimed. Only fall through to the normal deposit when
		// the offering can't be started.
		if (TryOfferBoons(_picker))
		{
			return;
		}
		FinalizePickup(announce: true);
	}

	// True when this loot hands the player a choice of boons on interact instead
	// of depositing an item (the fairy corpse — possibleBoons composed onto its
	// state at spawn, see Sim.ComposeFairyBoons).
	private bool OffersBoons => _simState?.Item != null && _simState.Item.possibleBoons.Count > 0;

	// Open the boon-pick screen for `player` in place of an inventory deposit.
	// The corpse is spent only if a boon is chosen — the completion callback then
	// removes it from the world. Backing out (or taking damage, which GameClient
	// cancels the screen for) leaves it here to try again. Returns false when
	// this loot offers no boons or no selection UI is available, so the caller
	// falls back to the normal pickup.
	private bool TryOfferBoons(Player player)
	{
		if (!OffersBoons || player == null)
		{
			return false;
		}
		Action<List<BoonData>, Action<BoonData>> start = GameClient.Current?.startUpgradeSelection;
		if (start == null)
		{
			return false;
		}
		var choices = new List<BoonData>(_simState.Item.possibleBoons);
		start.Invoke(choices, chosen =>
		{
			// Guard against the corpse having despawned (chunk unloaded) while the
			// modal was open — the picked boon then just doesn't land.
			if (!GodotObject.IsInstanceValid(this) || _pickedUp)
			{
				return;
			}
			ApplyStatusEffect.ApplyBoon(player, chosen);
			RemovePickedUp();
		});
		return true;
	}

	// `announce` logs the pickup to the event log — only a deliberate interact
	// press does; contact and magnet pickups stay quiet.
	private void FinalizePickup(bool announce = false)
	{
		if (_pickedUp)
		{
			return;
		}
		if (!TryDepositItem(_picker, announce))
		{
			return;
		}
		RemovePickedUp();
	}

	// Shared pickup teardown: latch the sim state removed, play the pickup fx +
	// shrink/lift outro, and drop the body from the world. Deposit (or boon
	// application) is the caller's concern — this only removes the loot.
	private void RemovePickedUp()
	{
		if (_pickedUp)
		{
			return;
		}
		_pickedUp = true;
		// Kill any magnet flight velocity so a fast-seeking pickup stops dead at
		// the player instead of drifting on (gravity is zeroed mid-seek) under the
		// PickedUp shrink animation, which would fling the sprite off the body.
		_seeking = false;
		LinearVelocity = Vector3.Zero;
		AngularVelocity = Vector3.Zero;
		Freeze = true;
		if (_simState != null)
		{
			_simState.PickedUp = true;
			_simState.OnRemovedFromWorld();
		}
		PackedScene pickupFx = (_simState?.Item?.data ?? _simState?.Data)?.pickupFx ?? _pickupEffectScene;
		if (pickupFx != null)
		{
			Fx.Create(pickupFx, GetParent(), Position);
		}
		_collisionShape.Disabled = true;
		_world?.RemoveEntity(this);
		if (_animationPlayer != null)
		{
			_animationPlayer.AnimationFinished += OnPickedUpFinished;
			_animationPlayer.Play("PickedUp");
		}
		else
		{
			QueueFree();
		}
	}

	// Returns true if the pickup should proceed. World-spawned loot with no
	// attached Item synthesizes a fresh ItemState from Data; legacy entries
	// with neither Data nor Item still pick up cleanly (deposit nothing).
	private bool TryDepositItem(Player player, bool announce)
	{
		if (_simState == null)
		{
			return true;
		}
		ItemState toAdd = _simState.Item ?? _simState.Data?.CreateState();
		if (toAdd == null)
		{
			return true;
		}
		if (player?.Inventory == null)
		{
			return false;
		}
		// Resolved before the take: a merge into an existing stack drains `toAdd`.
		string line = announce ? FormatPickupLine(toAdd) : null;
		ItemData taken = toAdd.data;
		// Where the item lands is the player's decision, not the loot's. A refusal
		// leaves the pile in the world.
		if (!player.TakeItem(toAdd))
		{
			return false;
		}
		_world?.DispatchItemPickedUp(taken);
		if (line != null)
		{
			GameClient.Current?.Announce(new Announcement
			{
				type = EAnnouncementType.ItemPickedUp,
				title = Loc.Get(Loc.Keys.picked_up),
				subtitle = line,
				icon = toAdd.data.inventorySprite,
			});
		}
		return true;
	}

	private static string FormatPickupLine(ItemState item)
	{
		SimState sim = Sim.Current?.WorldState?.SimState;
		string name = sim != null ? sim.GetItemDisplayName(item) : item.data.displayName.ToString();
		return item.stackCount > 1 ? Loc.Format(Loc.Keys.picked_up_count, name, item.stackCount) : name;
	}

	private void OnPickedUpFinished(StringName animName)
	{
		QueueFree();
	}

	public void OnSpawned(Sim sim)
	{
		if (_playSpawnEffects && _spawnEffectScene != null)
		{
			Fx.Create(_spawnEffectScene, GetParent(), Position);
		}
	}

	// `arcTo` (world position of the resting body's origin) makes the pile fly
	// there instead of taking `impulse`.
	public static Loot Create(Sim sim, LootSimState data, PackedScene scene, Vector3 impulse = default,
		Vector3? arcTo = null)
	{
		var instance = scene.Instantiate<Loot>();
		data.SeatTransform(instance);
		instance._simState = data;
		instance._world = sim;
		instance._initialImpulse = impulse;
		instance._arcLanding = arcTo;
		// Only the FIRST materialization of a given pile announces itself — see
		// LootSimState.PlaySpawnEffects. Chunk streaming re-runs this factory
		// for loot that has been lying there all along.
		instance._playSpawnEffects = data.PlaySpawnEffects;
		ItemData itemData = data.Item?.data ?? data.Data;
		PackedScene worldModel = itemData?.worldModel;
		if (worldModel != null && instance._modelAnchor != null)
		{
			// 3D-model loot (the elite crown halo) renders its authored mesh
			// instead of the flat sprite. The model brings its own material /
			// x-ray stack and idle spin/bob, so hide the sprite quad to avoid a
			// doubled visual rather than swap its texture.
			if (instance._sprite != null)
			{
				instance._sprite.Visible = false;
			}
			instance._modelAnchor.AddChild(worldModel.Instantiate<Node3D>());
		}
		else
		{
			// Swap the world-pickup sprite to the carried item's icon. Prefer an
			// authored worldSprite (already drawn at chunky-pixel resolution);
			// when none is set, point-downsample the full-res inventory icon to
			// the loot's chunky-pixel budget so it reads at the right size and
			// stays crisp (rather than rendering the big icon 1:1 — oversized —
			// or live-minifying it, which swims as the loot bobs). RegionEnabled
			// =false makes SpriteBase.Apply recompute the quad size + center
			// offset for whatever texture lands here.
			Texture2D texture = itemData?.worldSprite
				?? GetChunkyPickupTexture(itemData?.inventorySprite, instance._pickupMaxChunkyPixels);
			if (instance._sprite != null && texture != null)
			{
				instance._sprite.RegionEnabled = false;
				instance._sprite.Texture = texture;
			}
		}
		sim.AddChild(instance);
		return instance;
	}

	// Cache of point-downsampled world-pickup textures, keyed by the source
	// (inventory) texture. Lets an item with no authored worldSprite render a
	// chunky-reduced copy of its inventory icon without hand-authoring a
	// separate small pickup PNG per item. Pure render derivation — the same
	// spirit as SpriteBase's shared-material cache, not authored game data — so
	// it lives in code rather than a .tres. Reduced once per icon per run.
	private static readonly System.Collections.Generic.Dictionary<Texture2D, Texture2D> _chunkyPickupCache = new();

	// Point-downsample `source` so its longest side is ~maxChunkyPixels,
	// snapping to an integer reduction factor so output texels map cleanly onto
	// the chunky-pixel grid the sprite shader fetches per source texel (a 1:1
	// fetch, so the baked-down icon is as shimmer-free as hand-authored pickup
	// art — no fractional live minification to swim as the loot bobs). Returns
	// `source` unchanged when it's already within budget or can't be decoded.
	private static Texture2D GetChunkyPickupTexture(Texture2D source, int maxChunkyPixels)
	{
		if (source == null || maxChunkyPixels <= 0)
		{
			return source;
		}
		if (_chunkyPickupCache.TryGetValue(source, out Texture2D cached))
		{
			return cached;
		}
		Image img = source.GetImage();
		if (img == null)
		{
			return source;
		}
		int longest = Mathf.Max(img.GetWidth(), img.GetHeight());
		if (longest <= maxChunkyPixels)
		{
			// Already chunky enough (also covers tiny placeholder art) — keep
			// the source so it shares the existing 1:1 fetch path untouched.
			_chunkyPickupCache[source] = source;
			return source;
		}
		// Resize needs an uncompressed image; lossless-imported icons decode
		// fine, but bail to the source if some format can't be decompressed.
		if (img.IsCompressed() && img.Decompress() != Error.Ok)
		{
			_chunkyPickupCache[source] = source;
			return source;
		}
		int factor = Mathf.Max(1, Mathf.RoundToInt((float)longest / maxChunkyPixels));
		int w = Mathf.Max(1, Mathf.RoundToInt(img.GetWidth() / (float)factor));
		int h = Mathf.Max(1, Mathf.RoundToInt(img.GetHeight() / (float)factor));
		img.Resize(w, h, Image.Interpolation.Nearest);
		Texture2D reduced = ImageTexture.CreateFromImage(img);
		_chunkyPickupCache[source] = reduced;
		return reduced;
	}

	public void SyncToSimState()
	{
		if (_simState != null && !_pickedUp)
		{
			// Mid-flight, record where it is going: a pile saved or streamed out
			// in the air would come back frozen there.
			_simState.WorldPosition = _arcing ? _arcTo : Position;
		}
	}

	public override void _ExitTree()
	{
		SyncToSimState();
		base._ExitTree();
	}
}
