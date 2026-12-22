using Godot;
using System;
using System.Collections.Generic;

public enum EWaterState
{
	None,
	Shallow,
	Swimming,
}

// TODO(refactor): a member's persistent state — inventory, acquired status
// effects, health — lives on this NODE, so the save reads it through each
// member's Player (WriteMemberSave / RestoreMemberSave) and a member can't hold
// gear without a spawned node. It belongs on PlayerState, with the node
// presenting it. Blocked mainly by Inventory's owner-node events.
[GlobalClass]
public partial class Player : CharacterBody3D, IHudAnchored, ILanguageReader
{
	[Export] public PlayerData data;
	// The movement capsule, read for its crown height by the step-up headroom ray.
	[Export] private CollisionShape3D _movementCollision;
	// The character's display name (stats panel, etc.): the hosted member's, which
	// a conversation can rename mid-run (NamePlayerAction). Falls back to a
	// placeholder so the UI always has something to show without spawn data.
	public const string FALLBACK_NAME = "Wyatt Anderson";
	public string PlayerName => string.IsNullOrEmpty(Member?.characterName) ? FALLBACK_NAME : Member.characterName;

	// The party member this Player node is hosting — its identity, appearance,
	// stat sheet, loadout, and traits. Set at Initialize; the camp stats panel
	// reads it and (Phase 2) the switch flow flushes live state back to it.
	public PlayerState Member { get; private set; }

	// Party-control gate. Exactly one Player (the active member) is controlled at
	// a time; inactive members stand where placed and idle, running none of the
	// controlled-player per-frame systems (input, aim, scent, combat, interactive
	// scanning). Defaults true so a lone player / the existing spawn path behaves
	// exactly as before — GameClient flips this per member.
	public bool IsActive { get; private set; } = true;
	[Export] public Area3D interactArea;
	// Larger-than-interact sphere that magnetizes eligible material loot toward
	// the player. On body enter/exit it tells the Loot to start/stop tracking
	// this player as its attractor; the Loot itself runs the line-of-sight check
	// and flight. Monitoring is gated to the active member (SetActive) so idle
	// party members don't vacuum up loot.
	[Export] private Area3D _pickupAttractArea;
	// World-space anchor (head height) used to project a screen-space point
	// above the player for HUD elements that float over the character — e.g.
	// the transient status-effect notification. Mirrors Mob.HudAnchor.
	[Export] public Node3D hudAnchor;
	public Vector3 hudPosition => hudAnchor != null ? hudAnchor.GlobalPosition : GlobalPosition;
	[Export] private HurtBox _hurtBox;
	// Per-gender base model packages, keyed by (int)EGender. Each value is a
	// PlayerModelPackage scene (model + ModelAnimator + HeldItemVisual +
	// PixelSnap, all wired inside it). Initialize instances exactly the spawned
	// gender's package and reads its drivers — so only one rig is ever built,
	// not every gender hidden behind one. A gender with no entry falls back to
	// Female. Adding a body type = author a package scene + add a dictionary
	// entry; no new fields or code branches.
	[Export] private Godot.Collections.Dictionary<int, PackedScene> _modelPackages = new();
	// The live model package instanced for the spawned gender (child of Player),
	// and its animator — resolved in Initialize once the spawn gender is known.
	// The rest of the class drives animation through _animator.
	private PlayerModelPackage _modelPackageInstance;
	private ModelAnimator _animator;
	// The spawned body type, resolved from the hosted member in Initialize. Drives
	// which gender's mesh set an outfit resolves to (OutfitData.GetBodyMeshNames).
	private EGender _gender = EGender.Female;
	// The visual root of the live model subtree — toggled by SetModelVisible for
	// hide / birds-eye.
	private Node3D _activeVisual;
	[Export] private AudioListener3D _audioListener;
	// Authored head-height local pose of _audioListener (player.tscn). Restored
	// when the bird's-eye world-position override is cleared.
	private static readonly Vector3 AUDIO_LISTENER_REST_POS = new Vector3(0f, 1f, 0f);
	[Export] private AimingReticle _aimingReticle;
	// Drives the in-hand 3D model of the wielded weapon / used consumable.
	// Updated event-side from TryStartWeaponAction (weapon swap) and per-tick
	// from UpdateHeldItemVisual (consumable show, weapon conceal). Optional —
	// null on rigs without the socket wired.
	[Export] private HeldItemVisual _heldVisual;
	// Charge glow for the lantern's held heal spell: an OmniLight3D on the player
	// whose energy ramps 0 → _lanternHealLightPeakEnergy with the heal tier's
	// charge fraction, then snaps off when the cast fires or aborts. Authored dark
	// (energy 0) in player.tscn; UpdateLanternHealCharge drives it.
	[Export] private OmniLight3D _lanternHealLight;
	[Export] private float _lanternHealLightPeakEnergy = 6f;
	// Peak magnitude (meters of camera offset) of the building screen shake fed
	// while the heal charges. Ramps in with the charge fraction via per-frame
	// impulses to GameCamera's shake driver; 0 disables the charge shake.
	[Export] private float _lanternHealShakePeakMagnitude = 0.06f;
	// Status effect applied while the player is in water or in unsheltered
	// rain. Authored data lives on the resource (duration, displayName, icon);
	// TickWetEffect arms / pauses the timer so the 30s dry-out only counts
	// while the player is actually drying.
	[Export] private StatusEffectData _wetEffectData;
	// Item-side wet status used for equipped armor's per-piece meter. Has the
	// same icon / arm-disarm shape as `_wetEffectData` but NO modifier list —
	// cold/heat threshold shifts are an actor-side concern and only the
	// player's Wet effect carries them. The cascade in TickWetEffect reads
	// each equipped armor's wet-clothes buildup and contributes that into
	// the player's Wet meter, which is what actually arms the modifier-
	// bearing effect on the wearer. Falls back to `_wetEffectData` if left
	// null in the .tscn so the system still works without authoring.
	[Export] private StatusEffectData _wetClothesEffectData;

	// Whether an owned item's own Wet status is currently armed (what its slot's
	// Wet icon shows).
	public bool IsItemWet(ItemState item)
	{
		StatusEffectData wet = _wetClothesEffectData ?? _wetEffectData;
		return item != null && wet != null && item.statusEffects.HasActive(wet);
	}

	// Status effect armed while the player wears a fully-grimy piece of armor.
	// Carries the Scent modifier (and the HUD icon) — TickDirtyEffect drives
	// its ContinuousArm meter to track the dirtiest worn piece, so the smell
	// penalty turns on once a garment is dirty and off when it's washed clean.
	[Export] private StatusEffectData _dirtyEffectData;
	// Item-side grime status used for each armor piece's per-piece meter. Has
	// the same arm/disarm shape as `_dirtyEffectData` but NO modifier list —
	// the Scent penalty is an actor-side concern that folds once, on the
	// player, when their meter arms (mirrors the wet-clothes split). Falls back
	// to `_dirtyEffectData` if left null in the .tscn.
	[Export] private StatusEffectData _dirtyClothesEffectData;

	// Status effect armed while the player is caked in mud. Carries the
	// MoveSpeed penalty (you slog) and the Scent modifier < 1 (the mud masks
	// your smell), plus the HUD icon. TickMuddyEffect drives its ContinuousArm
	// meter up while the player stands on EGroundType.Mud terrain and snaps it
	// to zero the moment they enter water — mud rinses off when you get wet.
	[Export] private StatusEffectData _muddyEffectData;

	[ExportGroup("FX")]
	// One-shot death cue spawned the moment _health crosses to zero. Blood is
	// PlayerData.blood, spilled per hit including the killing one.
	[Export] private PackedScene _deathFx;
	// One-shot splash spawned when the player first enters a water trigger
	// (overlap count goes 0 → 1 in WaterAreaEntered).
	[Export] private PackedScene _waterEnterSplashFx;
	// Continuous loop scenes (see Fx._loop). Parented to the player
	// so they follow the body; held alive while in the matching state and
	// stopped when leaving so the trailing audio + particles wind down cleanly.
	[Export] private PackedScene _waterMovementLoopFx;
	[Export] private PackedScene _foliageMovementLoopFx;
	// Speed-line streak loop spawned during a dash burst (held alive while
	// _dashTimeRemaining > 0). A trailing particle effect parented to the body
	// so it tracks/rotates with the dash.
	[Export] private PackedScene _dashSpeedLinesFx;
	// Per-ground-type foot-puff loop spawned while sliding / skating /
	// skidding. Tracks the body. Keys must match what GroundTypeResolver
	// returns at the player's position; missing keys silently emit nothing
	// for that surface (so a grass-only authoring pass still works on grass
	// even if Stone is unwired). Re-resolved each tick — walking from grass
	// onto stone mid-skate swaps the loop scene wholesale.
	[Export] private Godot.Collections.Dictionary<EGroundType, PackedScene> _slideLoopFx = new();
	// Hauling up over a ledge. Fires once at the start of the mantle carry.
	[Export] private PackedScene _mantleFx;
	// Landing one-shots. Land fires on every floor reacquisition unless the
	// inbound vertical speed exceeded LandHardSpeedThreshold, in which case
	// landHard takes its place — a heavier impact deserves dust + a harder hit.
	[Export] private PackedScene _landFx;
	[Export] private PackedScene _landHardFx;
	// Height the body last left the ground at — the yardstick for whether
	// regaining it counts as a landing. See the land block in _PhysicsProcess.
	private float _airborneFromY;
	// High-speed water entry. Picked over the standard splash when inbound
	// vertical speed at WaterAreaEntered exceeds WaterPlungeSpeedThreshold.
	[Export] private PackedScene _waterPlungeFx;
	// Per-gender player voice-over banks, keyed by (int)EGender. Each value is a
	// PlayerVoiceData carrying the hurt cry / death cry / out-of-breath gasp
	// scenes — the voice clips ride on top of the shared, gender-agnostic
	// impact / death-splat / breath-puff effects so only the vocal layer varies
	// by body type. Initialize resolves the spawned gender's bank into _voice
	// (Female fallback), mirroring the model-package map. A gender with no entry
	// falls back to Female; a null slot inside a bank just stays silent.
	[Export] private Godot.Collections.Dictionary<int, VoiceData> _voices = new();
	// The live voice bank for the spawned gender, resolved in Initialize.
	private VoiceData _voice;
	// Armor lifecycle one-shots. Depleted plays the moment armor hits zero
	// from damage; rechargeStart plays when the post-hit recharge delay
	// elapses and the bar starts climbing again; recoverStart replaces it
	// when the recharge follows a full depletion (longer recover delay).
	[Export] private PackedScene _armorDepletedFx;
	[Export] private PackedScene _armorRechargeStartFx;
	[Export] private PackedScene _armorRecoverStartFx;
	// Gear durability one-shots: warning when a piece first drops into worn
	// (SimData.durabilityWarningFraction), broken when it breaks.
	[Export] private PackedScene _durabilityWarningFx;
	[Export] private PackedScene _durabilityBrokenFx;
	// Sneak-block guard cues. blockStart plays on the crouch that actually
	// raises a live guard (skipped while the re-engage cooldown holds it down);
	// parryWindowEnd plays when the parry window elapses with the guard still
	// up — together they bracket the parry window as a subtle timing tell.
	[Export] private PackedScene _blockStartFx;
	[Export] private PackedScene _parryWindowEndFx;
	// Per-anim-state loops. UpdateAnimation maps the picked loopAnim down to
	// one of these scenes; only one (or none) is active at a time. Slots can
	// be left null in the .tscn — the actor falls silent for that state,
	// which is the current player default until per-character idle / run /
	// swim_idle audio is authored.
	[Export] private PackedScene _idleLoopFx;
	[Export] private PackedScene _runLoopFx;
	[Export] private PackedScene _swimIdleLoopFx;

	[ExportGroup("Footsteps & Footprints")]
	// Per-ground-type one-shot effect played at the player's feet on each
	// footfall. Authored in the player .tscn; missing keys silently emit
	// nothing.
	[Export] private Godot.Collections.Dictionary<EGroundType, PackedScene> _footstepEffects;
	// Splash effect emitted on footfall while running through Shallow water.
	// Bypasses the per-ground dict because shallow-water detection lives in
	// _waterState (an Area-trigger flag), not the EGroundType resolver — a
	// thin film of water over grass should still trigger water audio.
	[Export] private PackedScene _shallowWaterFootstepFx;
	// Squelchy splash emitted on footfall when standing in a rain puddle on
	// terrain (TerrainWetness.IsPuddleStep). Distinct from the shallow-water FX —
	// a muddy squelch rather than the open-water splash — and bypasses the
	// per-ground dict the same way, since puddles are a weather/noise overlay the
	// EGroundType resolver doesn't know about.
	[Export] private PackedScene _puddleFootstepFx;
	// Radial ripple strength pushed into the shared water-ripple buffer on a
	// puddle footfall (rendered by voxel_clip's puddle pass). Matches the wading
	// footstep stride strength — marks "this is a footstep, not a boulder".
	[Export(PropertyHint.Range, "0,1,0.01")] private float _puddleFootstepRippleStrength = 0.25f;
	// Moving-wake water ripples. Stride is the distance moved between emitted
	// ripples (smaller = more frequent); strength marks "footstep, not a boulder"
	// (kept low — voxel_water amplifies via water_ripple_tilt). Separate swim vs
	// wade values: swimming is a continuous wake (shorter stride), wading discrete
	// step impacts (longer stride).
	[Export(PropertyHint.Range, "0.25,5,0.05")] private float _swimRippleStride = 1.5f;
	[Export(PropertyHint.Range, "0.25,5,0.05")] private float _wadeRippleStride = 2.0f;
	[Export(PropertyHint.Range, "0,1,0.01")] private float _swimRippleStrength = 0.15f;
	[Export(PropertyHint.Range, "0,1,0.01")] private float _wadeRippleStrength = 0.25f;
	// Dirt puff spawned at the player's feet on each shovel scoop, fired from a
	// Call Method Track on the dig clip (ModelAnimator.OnDigDirt). Authored in
	// the player .tscn; null = no synced puff.
	[Export] private PackedScene _digDirtFx;
	// Minimum horizontal speed² to count as "moving" for loop-FX gating
	// (water swim loop, tall-grass rustle). Footstep cadence itself is
	// frame-driven and ignores this.
	[Export] private float _movingMinSpeedSq = 0.25f;
	// Per-character footprint texture projected onto the ground on each
	// footfall. The shared player vs mob footprint scenes (and per-ground
	// tints) live on SimData; this is the only print authoring that varies
	// per character.
	[Export] private Texture2D _footprintTexture;
	// World-space size (meters) of the projected footprint decal — X is the
	// print's width (perpendicular to facing), Y is its length (along facing).
	[Export] private Vector2 _footprintSize = new(0.3f, 0.4f);

	public Action<Node3D> onHighlightChanged;
	public Action<IInteractive> onInteractChanged;
	public Action<Player> OnWaterEnter;
	public Action<Player> OnWaterExit;
	// Fired once on the alive→dead transition (any source: damage, status
	// tick). GameClient subscribes to drive the death screen + audio fade.
	// Re-hits on the corpse do NOT re-fire — gating lives at the call site
	// in OnHurtBoxHit / ApplyStatusHealthDelta, since those are the only
	// places that drop _health.
	public Action<Player> onDied;

	// Fired when a hit or a status tick lands and the player survives it, soaked by
	// armor or not. Not for parries, or for blood the player spends.
	public Action onDamaged;

	// Fired when bird's-eye view begins (true) or the return animation begins
	// (false). GameClient subscribes to drive the camera fly-up/down and the
	// post-process motion blur. Movement stays locked from the begin firing
	// until GameClient calls OnBirdsEyeReturnComplete() once the camera has
	// landed back on the player.
	public Action<bool> onBirdsEye;
	bool _birdsEye;
	public bool IsBirdsEye => _birdsEye;

	// The climbable tree the player is currently perched in, so its highlight
	// tint can be cleared when they drop back down (OnBirdsEyeReturnComplete).
	// May become a freed instance if the tree's chunk streamed out meanwhile —
	// guarded with IsInstanceValid before use.
	ClimbableTree _climbedTree;

	// Mirrors the mob's `burrowed` flag, but for the player: while true the
	// player is unperceivable. MobAI's mob-perceives-player tick zeroes every
	// sense contribution when this is set, so any standing aggro decays and the
	// triggered alert resets — exactly how a burrowed mob drops off the
	// player's own perception. Set true while perched in a [[ClimbableTree]];
	// the climb also hides the model and lifts the camera into bird's-eye.
	bool _hidden;
	public bool IsHidden => _hidden;

	// True while the camp screen (opened at a lit campfire) is up. Drives the
	// SitIdle pose in UpdateAnimation; EnterCamp also conceals the player from
	// mobs so a wandering threat can't attack through the modal. The model stays
	// visible (the player sits by the fire) — distinct from the tree-climb
	// conceal, which hides the model entirely.
	bool _camping;
	public bool IsCamping => _camping;

	// Latches true once the player has actively entered a fight this combat:
	// taken damage from a mob, dealt weapon damage to a mob (any weapon, melee /
	// hitscan / projectile — all route through Mob.Damage), or swung a weapon
	// while a triggered hostile was within _combatEngageRange (TryEngageCombatFromWeaponUse,
	// so the latch flips on a committed miss too). A guard companion reads this
	// (via ThreatPerceivedCondition.requirePlayerCombat) to hold at a wary growl
	// until the player chooses to fight rather than picking fights on the player's
	// behalf. Reset on combat end (GameClient subscribes to CombatTracker.onCombatEnd).
	public bool CombatEngaged { get; private set; }
	public void NotifyCombatEngaged() { CombatEngaged = true; }
	public void ResetCombatEngaged() { CombatEngaged = false; }

	// Radius around the player within which a swung weapon counts as committing to
	// a fight with any triggered (combat-alert) hostile — flips CombatEngaged even
	// on a miss. The player's "I'm clearly fighting this" bubble; companion-agnostic.
	[Export] private float _combatEngageRange = 12f;
	private readonly List<Mob> _combatEngageScratch = new();



	Sim _world;
	IInteractive _curInteractive;
	// Companion to _curInteractive — names which entry in the interactive's
	// GetActions() list the player has committed to. Future radial-menu UI
	// will overwrite this between highlight and commit so the player can
	// pick Lockpick/Break/Open on a chest.
	int _curInteractiveActionIndex;
	IInteractive _highlightInteractive;
	// Rideable vehicle the player is currently aboard (boat now, mounts later).
	// While non-null the normal locomotion in _PhysicsProcess is suspended — the
	// player is parented under the vehicle's seat anchor and the vehicle drives
	// the transform. See Mount / Dismount.
	IRideable _mount;
	// The player's parent before mounting, restored on dismount so the rider
	// returns to the world layer rather than leaking under the (possibly
	// streamed-out) vehicle.
	Node _preMountParent;
	// Latched at AttackContextSensitive press time so the release routes to
	// the same weapon slot even if the player releases Aim mid-attack.
	EInventorySlot? _contextSensitiveAttackSlot;
	// Press received while the weapon couldn't fire yet — the runner was busy
	// (an attack cycle, a consumable, an interactive) or the weapon was still
	// cooling. Each tick ProcessInput re-checks: still held + runner free +
	// cooldown elapsed → convert to a real start; released → bank as a queued
	// tap if inside the queue window of the weapon becoming ready, else
	// discard. Lets the player hold or mash through the tail of an attack
	// cycle to chain without frame-perfect timing. The action-name is stored
	// alongside the slot so the polling check can re-read the input the player
	// is actually holding.
	EInventorySlot? _pendingWeaponPressSlot;
	string _pendingWeaponPressActionName;
	// Queued input — at most ONE banked follow-up action, newest press wins.
	// Either a completed attack tap (slot + action name, banked when press AND
	// release land while the weapon can't yet fire, released within
	// PlayerData.weaponQueueWindowSeconds of it becoming ready) or a dash
	// (banked when pressed inside the same window of a committed swing
	// ending). ProcessInput fires the banked input the moment the runner and
	// the relevant cooldown allow. Cancelled by any other overt button, a
	// fresh attack press, getting hit, or death — see ClearQueuedInput sites.
	EInventorySlot? _queuedWeaponTapSlot;
	string _queuedWeaponTapActionName;
	bool _queuedDash;
	// Sprint latch: set by a Dash press with stamina in hand, cleared on
	// release, exhaustion, or anything that cancels the dash. _sprinting is
	// the per-tick result (latch AND the body can sprint right now).
	bool _sprintArmed;
	bool _sprinting;
	readonly List<IInteractive> _interactiveCollisions = new();
	readonly List<Foliage> _foliageCollisions = new();
	float _terrainSpeed = 1f;
	bool _grounded;
	// The weapon slot the player is aiming — whose reach, auto-aim and reticle
	// apply this tick. None = not aiming. See the resolve in _PhysicsProcess.
	EInventorySlot _aimSlot = EInventorySlot.None;
	bool _sneaking;
	// Rising-edge tracker for _sneaking, read once per ProcessInput to detect
	// the frame a sneak-block begins (opens the parry window).
	bool _wasSneaking;
	// Sim-clock (GameTimeMs) deadline of the current sneak-block's parry window;
	// a clean block before it elapses counter-strikes the attacker. 0 = no open
	// window. Set on the rising edge of sneak (BeginSneakBlock), consumed by a
	// successful parry in OnHurtBoxHit or by expiry in TickParryWindow (which
	// fires the window-closed cue if the guard is still up).
	ulong _parryDeadlineMs;
	// Sim-clock (GameTimeMs) time before which the guard can't block or parry
	// again after the player stopped blocking. Armed on the falling edge of
	// sneak (ProcessInput) with PlayerData.blockReengageCooldown; gates
	// GetRaisedShield so a re-crouch inside the window neither soaks nor
	// parries.
	ulong _blockCooldownEndMs;
	EWaterState _waterState = EWaterState.None;
	float _waterSurfaceY;
	int _waterOverlapCount;
	readonly WaterRippleEmitter _rippleEmitter = new();
	// Breadcrumb-based scent trail. Constructed in Initialize once `_world`
	// and PlayerData are known. Mobs read Scent.Crumbs in their
	// mob-perceives-player tick.
	ScentEmitter _scent;
	// Active loop instances. Null when the matching state isn't held; created
	// on the first frame state becomes active and Stop()'d when it ends. We
	// drop the reference at Stop() so the next activation creates a fresh
	// node rather than racing with the trailing-audio teardown.
	Fx _waterMovementLoop;
	Fx _foliageMovementLoop;
	Fx _slideLoop;
	Fx _dashLoop;
	// Warm campfire glow shown while the hosted member is well-rested AND seated
	// at the fire. Same create-on-active / Stop-and-drop lifetime as the loops
	// above (see UpdateWellRestedFx).
	Fx _wellRestedLoop;
	// Live handle to the WellRested daily stat buff while the member holds it, so
	// RefreshWellRested can remove exactly that instance when the flag clears.
	StatusEffectState _wellRestedBuff;
	// The trait instances Initialize applied from the member — derived, so a save
	// leaves them out and the next spawn applies them again.
	readonly HashSet<StatusEffectState> _traitEffects = new();
	// Tracked active slide-loop scene so per-ground-type swaps avoid
	// recreating the Fx every tick. Same shape as _animLoopScene.
	PackedScene _slideLoopScene;
	// Live "in contact with a steep slope" flag. Set in UpdateSlideState
	// after MoveAndSlide based on slide-collision normals or a Down probe;
	// drives the slide puff Fx and serves as the gate for skate initiation.
	bool _sliding;
	// True when the current contact is in the extended skate band
	// (any surface from slideSurfaceMinNormalY up to skateContinueMaxNormalY).
	// Superset of _sliding — includes walkable ramps that are still steep
	// enough to keep skate momentum alive. Used by UpdateSkating to decide
	// whether to keep skating; _sliding stays strictly steep-only for FX.
	bool _onSkateSurface;
	// Most recent skate-surface normal — meaningful while _onSkateSurface is
	// true. ApplySkatingMotion projects gravity onto this normal to derive
	// the slope-tangent acceleration each tick.
	Vector3 _slideNormal = Vector3.Up;
	// Skating mode flag. Lifts the runSpeed clamp, applies gravity along the
	// slope tangent, converts move input into steering. Set in TryStartSkating
	// when the player lands on a slide surface with momentum aligned downhill;
	// cleared by the exit conditions in UpdateSkating.
	bool _skating;
	// Grounded "skid" state — true when the gap between the input-target
	// velocity and the actual velocity exceeds moveSpeed (player is making
	// a sharp direction change). Drives the same puff Fx as sliding/skating.
	// Hysteresis: enters at |gap| > moveSpeed, exits at |gap| < 0.5*moveSpeed.
	// Set only from the grounded ApproachXZ sub-branch; cleared in every
	// other velocity branch (dash, knockback, skating, airborne, swim).
	bool _skidding;
	// Game-time at which slide AND ground contact were both first lost while
	// skating. Skating tolerates a brief loss of contact (cresting ridges,
	// voxel face transitions) and only exits once the deadline elapses.
	// Cleared whenever contact is reacquired.
	ulong _skateContactLostMs;
	// Grace window after losing all surface contact while skating before
	// skating exits. Sized to swallow single-tick face-transition gaps.
	const ulong SkateContactGraceMs = 200;
	// Single active anim-loop reference + the scene it was created from.
	// Swapped wholesale on transitions instead of cross-fading.
	Fx _animLoopFx;
	PackedScene _animLoopScene;
	// Ring buffer of recent grounded positions — teleport target for the
	// stuck-in-crevice recovery below. The recovery uses the OLDEST entry
	// so the player respawns ~0.5s back along their path, well clear of
	// the cliff edge that launched them in. Using the most recent grounded
	// position would land them on the edge tile itself and they'd fall
	// straight back into the crevice. Initialized to spawn so recovery has
	// a sane fallback even if the player wedges before ever touching ground.
	const int SafeGroundedHistorySize = 30; // ~0.5s at 60Hz physics
	readonly Vector3[] _safeGroundedHistory = new Vector3[SafeGroundedHistorySize];
	int _safeGroundedHistoryWriteIdx;
	// Position at the end of the previous physics tick. Used by the stuck-
	// recovery to measure actual displacement-per-tick — Velocity can't be
	// trusted in this code path because MoveAndSlide's slide projection
	// barely damps Y against near-vertical wall normals, so Velocity.Y
	// grows to large terminal values even when the body isn't moving.
	Vector3 _lastTickPosition;
	// Deadline (game-time ms) after which the stuck-recovery fires. Pushed
	// forward every airborne tick the player is actually moving; only
	// elapses when displacement has stalled (wedged geometry, pinched capsule).
	// Zero when grounded or when the deadline hasn't been armed yet.
	ulong _stuckCheckDeadlineMs;
	Inventory _inventory;

	// Slope diagnostics published by UpdateSlopeDebug when CVars.debugSlopes
	// is on. Static so DiagnosticsOverlay can read without a Player ref. NaN
	// floor angle = airborne. Wall fields hold the most recent unwalkable
	// upward-facing slope hit; HasWallHit gates whether they've ever been set.
	public static float DebugFloorAngleDeg = float.NaN;
	public static float DebugLastWallAngleDeg;
	public static Vector3 DebugLastWallNormal;
	public static Vector3 DebugLastWallPosition;
	public static ulong DebugLastWallHitMs;
	public static bool DebugHasWallHit;
	float _debugLastLoggedWallAngle = float.NaN;
	ulong _debugLastWallLogMs;
	ActionRunner _runner;
	float _health;
	// Health preserved above MaxHealth (a fountain's overflow), so the player's
	// health is _health + _bonusHealth. Held apart from _health so a capped heal
	// or a MaxHealth change can't clip it; any health loss takes it first, and
	// nothing ever refills it but another overflowing heal.
	float _bonusHealth;
	float _armor;
	float _maxArmor;
	// Per-hit flinch state. _hitstunTime counts down each physics tick while
	// > 0 and holds the hitstun anim's effect on UpdateAnimation; _knockbackTime
	// mirrors it for the knockback lockout window. Independent of any dizzy
	// meter (which the player doesn't have today) — every hit that authors
	// hitstun flinches. _knockbackVelocity is the horizontal velocity forced
	// onto Velocity each physics tick while _knockbackTime > 0 (distance/time
	// at hit time), so the body covers exactly the authored distance.
	float _hitstunTime;
	float _knockbackTime;
	Vector3 _knockbackVelocity;
	// Game-time at which armor recharge can begin. Set to (now + rechargeDelay)
	// on every armor-absorbing hit, and to (now + recoverTime) on the hit that
	// drops armor to zero — the longer recover window is what _armorDepleted
	// tracks so the recharge-begin oneshot can pick the recover variant.
	ulong _armorRechargeStartMs;
	bool _armorRecharging;
	bool _armorDepleted;
	float _stamina;
	// Latched while stamina sits at/below zero so the out-of-breath one-shot
	// fires once on the positive→exhausted crossing rather than every frame at
	// the floor. Cleared when stamina recovers above zero (see TickStaminaExhaustion).
	bool _staminaExhausted;
	// Game-time at which stamina recharge can begin. Set to (now + rechargeDelay)
	// on every ConsumeStamina call; TickStamina is a no-op until now reaches it.
	ulong _staminaRechargeStartMs;
	// "Blood mana" drain — HP paid by an action via TryDrainBlood that
	// refunds itself over time. Modeled on armor: a single shared
	// _bloodRegenStartMs is pushed forward on every drain, after which
	// _drainedHealth pays back at PlayerData.bloodRegenSpeed HP/sec. HUD
	// reads DrainedHealth and renders it as a darker red region anchored
	// to the right edge of the health bar.
	float _drainedHealth;
	ulong _bloodRegenStartMs;
	public float DrainedHealth => _drainedHealth;
	// Dash state machine. Seeded by Player.ApplyMotion (driven by an
	// ApplyMotion event in the dash action profile). While
	// _dashTimeRemaining > 0, _PhysicsProcess overrides the input-driven
	// horizontal velocity with _dashDir * _dashSpeed (terrain-scaled). When the
	// timer hits zero, EndDash clamps velocity in-place to a context-dependent
	// cap (dashExitSpeed on ground, swimDashExitSpeed in water, uncapped in
	// air) so the dash hands off into normal motion without a separate
	// glide window. _dashCooldownEndMs gates re-activation.
	Vector3 _dashDir;
	float _dashSpeed;
	float _dashTimeRemaining;
	ulong _dashCooldownEndMs;
	// Status effects (poison, heal-over-time, hot, wet, ...). Multiple
	// instances of the same StatusEffectData stack — each AddStatusEffect
	// appends a fresh state and ticks independently. The HUD groups by data
	// when rendering. Wired in Initialize once `_world` is known.
	StatusEffectController _statusEffects;
	// Live handle to the player's wet effect (null when dry). Reused across
	// re-wettings so the HUD shows a single Wet stack rather than rolling a
	// fresh icon every time the player enters/leaves rain. Wetness storage
	// lives on the StatusEffectController's buildup meter for _wetEffectData
	// (the Wet effect is authored as EBuildupBehavior.ContinuousArm) — the
	// controller arms / releases the effect via armThreshold / disarmThreshold
	// hysteresis whenever the meter is updated.
	// Count of overlapping active safety zones (starting areas, lit campfires).
	// > 0 marks the player "safe": aggressive mobs break off, stare, and wander
	// away rather than attacking (see IsSafe). Counter (not bool) so overlapping
	// zones don't release the player when they leave just one.
	int _safeZoneCount;
	// Smoothed perceived temperature in degrees F. Drifts toward the sampled
	// environment + warmth bonus at PlayerData.temperatureAcclimationSpeed
	// so a brief gust through a cold patch doesn't trigger Cold.
	float _bodyTemperature = 70f;
	// Live handles to the cold / hot statuses (null when not afflicted).
	// We keep the reference so the safe-band timer arms / pauses on the
	// EXISTING state instead of stacking icons. (Wet uses the controller's
	// ContinuousArm buildup meter for the same effect — no Player-side
	// handle needed.)
	StatusEffectState _coldState;
	StatusEffectState _hotState;
	// Rolls up HitInfo.dot per-frame damage / heal into one onDamage /
	// onHeal invocation per second so a burn or poison zone emits a single
	// floating HUD number per second instead of one per physics frame.
	// Non-DoT hits bypass this and fire onDamage / onHeal immediately.
	readonly DotHudAccumulator _dotHud = new();
	// One-shot animation latch — holds the resolved clip name currently playing
	// as a one-shot (attack / mantle / die / hitstun / weapon block); default = no
	// one-shot, fall back to the state-driven loop. `_oneShotIsHitstun` gates the
	// special hitstun timer release; `_oneShotOverridesCharge` keeps a block
	// reaction alive over a held weapon charge (every other one-shot yields to a
	// charge pose).
	StringName _oneShotClip;
	bool _oneShotIsHitstun;
	bool _oneShotOverridesCharge;
	// The latched one-shot's AnimationData.inputLockFraction (0 = no lock).
	float _oneShotInputLock;
	// The status effect holding the pose last tick, so its endAnim plays the tick
	// it stops (see UpdateAnimation).
	StatusEffectData _poseEffect;
	// The weapon whose WeaponAnimSet currently drives the player's stance / charge
	// / attack poses — the last weapon popped into the hand (swing or aim). Null
	// until the player first draws a weapon; then its set overrides the unarmed
	// clips. Charge/attack poses prefer the runner's in-flight weapon (authoritative
	// during an action); this field is the fallback for the idle/run stance between
	// actions.
	WeaponState _wieldedWeapon;
	// Lazily-built WeaponState wrapping PlayerData.unarmedWeapon — the fists the
	// melee attack falls back to when the WeaponLeft slot is empty. Cached so the
	// unarmed weapon keeps its own runtime state (combo chain, level) across
	// swings instead of being rebuilt each press. Lives on the player, never in
	// the inventory. See GetMeleeWeaponOrUnarmed.
	WeaponState _unarmedWeapon;
	// PlayerData.unarmedShield's state — the guard when the Shield slot is empty.
	// See GetShieldOrUnarmed.
	ShieldState _unarmedShield;
	// Wall-clock time at which the player most recently lost ground contact.
	// Drives the fall-anim grace window — running up/down hills momentarily
	// lifts off, and we don't want a one-frame !_grounded to spike the fall
	// animation. 0 means currently grounded (or never run a frame yet).
	ulong _airborneStartMs;


	public float visibility = 1f;
	// Individual factors that compose into `visibility`, exposed for the
	// mob-perceives-player debug HUD (CVars.debugMobPerception). Written each
	// UpdateVisibility tick alongside the composite.
	public float visibilityLight = 1f;
	// The raw perceived light behind visibilityLight. A mob normalizes this
	// itself so its dark-adaptation gain lands on linear light, before the curve.
	public float perceivedLightRaw = 1f;
	public float visibilitySpeed = 1f;
	public float visibilityCamouflage = 1f; // 1 - (densest foliage + Camouflage stat), clamped
	// Dark-adaptation ("night eyes") state in [0,1]: 0 = light-adapted (bright),
	// 1 = fully dilated (deep dark). Sim-owned — updated each physics tick from
	// the perceived light where the player stands (UpdateEyeDilation), smoothed
	// with asymmetric time constants. GameClient reads this to drive the
	// eye_adaptation render global; PlayerPerception reads it to partially relieve
	// the darkness penalty when noticing things in the gloom.
	public float EyeDilation { get; private set; }
	public ScentEmitter Scent => _scent;
	// Current movement-noise output, in decibels. Sampled by mobs in their
	// mob-perceives-player tick to add a hearing contribution to perception.
	// 0 = silent (stationary); peaks at PlayerData.runDecibels at moveSpeed.
	// Mapped from Velocity in UpdateVisibility once per frame to keep the
	// per-mob perception tick a plain field read.
	public float CurrentDecibels { get; private set; }
	public bool IsAiming => _aimSlot != EInventorySlot.None;
	public EInventorySlot AimSlot => _aimSlot;
	public bool IsSneaking => _sneaking;
	public bool IsDashing => _dashTimeRemaining > 0f;
	public bool IsSprinting => _sprinting;
	public bool IsGrounded => _grounded;
	public bool IsSliding => _sliding;
	public bool IsSkating => _skating;
	public bool IsDead => _health <= 0f;
	public EWaterState WaterState => _waterState;
	// IActionActor — surfaces the swim state through a flat bool so action
	// requirements don't take a hard dependency on EWaterState.
	public bool IsSwimming => _waterState == EWaterState.Swimming;
	// True whenever the player is in water at all (wading in the shallows or
	// swimming) — distinct from IsSwimming, which is deep water only. Read by
	// aquatic mobs whose hearing toward the player sharpens once prey shares
	// their water.
	public bool IsInWater => _waterState != EWaterState.None;
	public bool HasDamagingStatusEffect => _statusEffects?.HasDamagingEffect ?? false;
	public Sim Sim => _world;
	SimData ILanguageReader.SimData => _world?.SimData;
	public Inventory Inventory => _inventory;
	// The active member's roster knowledge store (provisional field knowledge),
	// or null before the roster exists. Language learning writes here and combines
	// it with the permanent party pool on read (the two-tier knowledge model).
	Knowledge ActiveKnowledge => _world?.WorldState?.SimState?.Party?.Active?.Knowledge;
	Knowledge PartyKnowledge => _world?.WorldState?.SimState?.Party?.Knowledge;

	// A lesson is identified by what taught it — the inscription, scroll or
	// action resource — so reading one source twice teaches once and two
	// sources always count separately. Its resource path is the key the
	// knowledge stores and saves hold; a source with no path (built in code, or
	// stored by value) cannot be told apart from another and teaches nothing.
	public static string LessonSourceKey(Resource source)
	{
		string key = source?.ResourcePath;
		if (string.IsNullOrEmpty(key))
		{
			GD.PushError($"A language lesson's source has no resource path ({source?.GetType().Name ?? "null"}) — "
				+ "a lesson is identified by the file that teaches it, so it must be authored in one.");
			return null;
		}
		return key;
	}

	// The percent the lesson from `source` taught of `language`, 0 when not
	// held — the permanent party pool and the active member's provisional field
	// store together, the larger of the two.
	public float GetLessonPercent(LanguageData language, Resource source)
	{
		return GetLessonPercent(language, LessonSourceKey(source));
	}

	float GetLessonPercent(LanguageData language, string source)
	{
		float percent = 0f;
		if (language == null || source == null)
		{
			return percent;
		}
		if (PartyKnowledge != null && PartyKnowledge.LearnedLessons.TryGetValue(language, out var banked)
			&& banked.TryGetValue(source, out float b))
		{
			percent = b;
		}
		if (ActiveKnowledge != null && ActiveKnowledge.LearnedLessons.TryGetValue(language, out var field)
			&& field.TryGetValue(source, out float f))
		{
			percent = Mathf.Max(percent, f);
		}
		return percent;
	}

	// How much of `language` the player has learned, in [0, 1]: every held
	// lesson's percent summed (each source once), capped at 100%. Linear — the curves shape what that reads as,
	// not this number. Null and the common tongue are fully learned.
	//
	// SimData.commonTongue is fully known unconditionally: everyone is born
	// speaking it, so it is never entered in a Knowledge store and no world has
	// to remember to grant it. That also keeps it out of the learned-languages
	// UI, where "you know the language you have always known" is noise.
	public float ComputeLanguageLearned(LanguageData language)
	{
		if (language == null || language == _world?.SimData?.commonTongue)
		{
			return 1f;
		}
		float total = 0f;
		Dictionary<string, float> banked = null;
		if (PartyKnowledge != null && PartyKnowledge.LearnedLessons.TryGetValue(language, out banked))
		{
			foreach (KeyValuePair<string, float> lesson in banked)
			{
				total += GetLessonPercent(language, lesson.Key);
			}
		}
		if (ActiveKnowledge != null && ActiveKnowledge.LearnedLessons.TryGetValue(language, out var field))
		{
			foreach (KeyValuePair<string, float> lesson in field)
			{
				if (banked == null || !banked.ContainsKey(lesson.Key))
				{
					total += lesson.Value;
				}
			}
		}
		return Mathf.Clamp(total / LanguageData.FULL_PERCENT, 0f, 1f);
	}

	// How much of each aspect of `language` the player reads.
	public LanguageCoverage GetLanguageCoverage(LanguageData language)
	{
		if (language == null || language == _world?.SimData?.commonTongue)
		{
			return LanguageCoverage.Full;
		}
		return language.ComputeCoverage(ComputeLanguageLearned(language));
	}

	// Records the lesson from `source`: `percent` of `language`, in the active
	// member's store, banked into the party pool when
	// the player camps. Returns true only when this teaches something new — a
	// source already read teaches nothing. Fires onLanguageLearned with the amount learned
	// BEFORE, so a listener can show the change — only when the amount rose.
	public Action<LanguageData, float> onLanguageLearned;
	public bool LearnLanguageLesson(LanguageData language, Resource source, float percent)
	{
		return LearnLanguageLesson(language, LessonSourceKey(source), percent);
	}

	// By lesson key directly, for a lesson with no authored source — only the
	// `learn_language` cheat (DebugVerbs). Gameplay teaches through a Resource.
	public bool LearnLanguageLesson(LanguageData language, string key, float percent)
	{
		if (language == null || percent <= 0f) { return false; }
		Knowledge store = ActiveKnowledge;
		if (key == null || store == null) { return false; }
		if (GetLessonPercent(language, key) >= percent) { return false; }
		float before = ComputeLanguageLearned(language);
		store.RecordLesson(language, key, percent);
		// A lesson past the 100% cap is still recorded, but nothing was learned.
		if (ComputeLanguageLearned(language) > before)
		{
			onLanguageLearned?.Invoke(language, before);
		}
		return true;
	}
	public ActionRunner Runner => _runner;
	public float Health => _health;
	public float BonusHealth => _bonusHealth;
	public float MaxBonusHealth => data?.maxBonusHealth ?? 0f;
	// Base pool = PlayerData baseline scaled by the hosted member's health
	// multiplier (1 when no member), then flat Max* stat modifiers add on top.
	public float MaxHealth => (data?.maxHealth ?? 100f) * MemberAttribute(EStat.AttributeHealth) + ComposeStat(EStat.MaxHealth) - NeedsMaxHealthPenalty();
	public float Armor => _armor;
	public float MaxArmor => _maxArmor + ComposeStat(EStat.MaxArmor);
	public float Stamina => _stamina;
	// Stamina base is the member's flat unit count (PlayerState.stamina), not a
	// multiplier — PlayerData.maxStamina only serves memberless spawns. Flat
	// MaxStamina modifiers (status effects, traits) add whole units on top, and
	// equipped weight over SimData.minWeightPenalty takes units away. Hunger,
	// thirst and fatigue past their first phase take units away (Player.Needs).
	public float MaxStamina => Mathf.Max(0f, (Member?.stamina ?? data?.maxStamina ?? 0f) + ComposeStat(EStat.MaxStamina) - NeedsStaminaPenalty() - PenalizedWeight());
	public IReadOnlyList<StatusEffectState> StatusEffects => _statusEffects.StatusEffects;

	// Catch up status effects by `dt` seconds in one call. Used by the sleep
	// time-skip (Sim.Doze) to integrate DoT, expire timed/time-of-day
	// effects, and drain buildup meters over a skipped span. Identical to the
	// per-frame path so there's no separate catch-up logic to drift.
	public void TickStatusEffects(float dt)
	{
		_statusEffects?.Tick(dt);
		_inventory?.RefreshCapacity();
	}

	// What a save carries for this member's node, inside a shared EntitySerializer
	// table (SaveGame). Only what a sunrise keeps: the inventory, effects acquired
	// in play that outlast the dawn, non-transient buildups, health (the wake heals
	// only the controlled member), the needs meters, the member's oil, and where a
	// fallen member's body lies. Flask contents ride on the flasks in the inventory.
	public void WriteMemberSave(System.IO.BinaryWriter w)
	{
		w.Write(_health);
		w.Write(_bonusHealth);
		WriteNeeds(w);
		w.Write(_oil);
		EntitySerializer.WriteStatusEffects(w, EnumerateAcquiredEffects());
		var buildups = new List<(StatusEffectData data, float amount)>();
		foreach ((StatusEffectData data, float amount) in _statusEffects.EnumerateBuildupsForSave())
		{
			if ((data.category & EEffectCategory.Transient) == 0)
			{
				buildups.Add((data, amount));
			}
		}
		EntitySerializer.WriteBuildups(w, buildups);
		_inventory.Serialize(w);
	}

	// The inverse, on a freshly spawned node (its traits / well-rested buff are
	// already applied).
	public void RestoreMemberSave(System.IO.BinaryReader r)
	{
		float health = r.ReadSingle();
		_bonusHealth = Mathf.Clamp(r.ReadSingle(), 0f, MaxBonusHealth);
		ReadNeeds(r);
		_oil = Mathf.Clamp(r.ReadSingle(), 0f, data.oilCapacity);
		List<EntitySerializer.StatusEffectRecord> effects = EntitySerializer.ReadStatusEffects(r);
		_statusEffects.RestoreBuildups(EntitySerializer.ReadBuildups(r));
		foreach (EntitySerializer.StatusEffectRecord effect in effects)
		{
			effect.AddTo(_statusEffects);
		}
		// After the effects: they can grant the slots it was saved with.
		_inventory.Restore(r);
		RecalculateMaxArmor();
		_armor = MaxArmor;
		_health = Mathf.Clamp(health, 1f, MaxHealth);
	}


	// Effects this member acquired in play and a sunrise keeps. Transient ones end
	// at the wake; traits, the well-rested buff and buildup-armed instances are
	// re-derived on spawn from the member and the restored meters.
	private IEnumerable<StatusEffectState> EnumerateAcquiredEffects()
	{
		foreach (StatusEffectState state in _statusEffects.StatusEffects)
		{
			if (state?.data == null
				|| (state.data.category & EEffectCategory.Transient) != 0
				|| state == _wellRestedBuff
				|| _traitEffects.Contains(state)
				|| _statusEffects.IsArmedByBuildup(state))
			{
				continue;
			}
			yield return state;
		}
	}

	// Fill `dst` with a snapshot of the player's per-effect buildup meters
	// (only entries with amount > 0). Forwards straight through to the
	// controller — Hud uses this each frame to render the buildup bar
	// alongside the active-effect strip without allocating.
	public void FillStatusEffectBuildups(Dictionary<StatusEffectData, float> dst) =>
		_statusEffects.FillBuildupSnapshot(dst);

	public IInteractive HighlightInteractive => _highlightInteractive;
	public IInteractive CurInteractive => _curInteractive;
	public int CurInteractiveActionIndex => _curInteractiveActionIndex;

	// True while the player is riding a vehicle. Suppresses on-foot locomotion
	// and gates the interactive-detect / board path so a mounted player can't
	// board a second vehicle.
	public bool IsMounted => _mount != null;

	// The rider's camera-relative steering intent, exposed so a mounted vehicle
	// can read it from its own _PhysicsProcess (see IRideable / Boat). Same
	// vector the on-foot path uses; the vehicle decides how to apply it.
	public Vector3 MountMoveInput => _inputMove;



	// Hold-to-open-options state. InteractHUD reads InteractHoldProgress to
	// fill its hold bar; it subscribes to onInteractMenuOpenRequested to pop
	// the modal options panel and calls CloseInteractMenu when it dismisses.
	// While InteractMenuOpen, ProcessInput skips the press/release path so
	// the same Interact button can re-confirm a selection without firing a
	// stale tap-start.
	public float InteractHoldProgress { get; private set; }
	public bool InteractMenuOpen { get; private set; }
	public Action onInteractMenuOpenRequested;
	bool _interactPressActive;
	ulong _interactHoldStartMs;
	// Hold threshold (milliseconds) for the interact button's hold gesture —
	// the interact-options menu — sourced from the context_button_hold_time
	// cvar (authored in seconds).
	float ContextButtonHoldMs => CVars.contextButtonHoldTime.Value * 1000f;

	Vector3 _inputMove = Vector3.Zero;
	Vector3 _inputLook = Vector3.Zero;
	// The Aim button, latched by ProcessInput so a modal's InputSuppressed gates
	// it. _PhysicsProcess must read this, never Input.IsActionPressed("Aim").
	bool _inputAimHeld;
	// Mouse positional-aim cursor delta (world XZ, meters), accumulated across
	// motion events and cleared each time the reticle consumes it. Distinct from
	// _inputLook (facing): the mouse drives the ground cursor by displacement, not
	// by an absolute disk position. Gamepad leaves this zero (it's a rate device).
	Vector3 _mouseAimWorldDelta = Vector3.Zero;



	public override void _Ready()
	{
		CollisionLayer = (uint)ECollisionLayer.Player;
		// Player does NOT physically collide with mobs — running into a mob
		// must never slow or deflect the player. The reaction (mob lurches
		// out of the way) is applied in PushTouchedMobs via an overlap
		// query against MobSpatialHash, not through MoveAndSlide contacts.
		// Water walls are always felt, swimming or not: they exist to stop a
		// body crossing into a higher pool from the air side and floating up it.
		CollisionMask = (uint)(ECollisionLayer.Blocking | ECollisionLayer.WaterWall);

		interactArea.AreaEntered += OnInteractAreaEntered;
		interactArea.AreaExited += OnInteractAreaExited;

		if (_pickupAttractArea != null)
		{
			_pickupAttractArea.BodyEntered += OnPickupAttractBodyEntered;
			_pickupAttractArea.BodyExited += OnPickupAttractBodyExited;
		}

		if (_hurtBox != null)
		{
			_hurtBox.OnHit = OnHurtBoxHit;
			_hurtBox.PredictHit = PredictHit;
			// Hit filter: the player is on the Player side, so allied hits
			// (a tamed companion, a friendly NPC) can't land unless friendly-fire.
			_hurtBox.CanHit = (hit) =>
				hit.friendlyFire || !Teams.AreAllied(hit.attackerTeam, ETeam.Player);
			// Cache the hurtbox shape so AimCenter (IAimTarget) reports the
			// chest-height body center, not the feet — mirrors Mob's lookup.
			foreach (Node child in _hurtBox.GetChildren())
			{
				if (child is CollisionShape3D shape)
				{
					_hurtBoxShape = shape;
					break;
				}
			}
		}

		_aimingReticle?.Initialize(this);
		InitSelfActions();
	}





	const ulong FallGraceMs = 400;

	// Inbound vertical speed (m/s, downward positive) at which a land flips
	// from soft to hard. ~10 m/s is the speed a body reaches after falling
	// just over 5 m under 9.8 m/s² — a small ledge hop won't hit it but a
	// roof-height drop will.
	const float LandHardSpeedThreshold = 10f;

	// Slack above the step-down probe's start height, so the floor ray begins
	// clear of the surface even when the sweep started flush against it.
	private const float FloorProbeLift = 0.05f;

	// Inbound vertical speed at which entering water flips from a wade-style
	// splash to a full plunge (deeper SFX + bigger spray). Lower than
	// LandHardSpeedThreshold because water entry tends to feel "splashy" at
	// lower speeds than a hard ground impact reads as heavy.
	const float WaterPlungeSpeedThreshold = 6f;

	// Hysteresis on the move-vs-idle pick. Crossing a single threshold every
	// frame produces twitch when the body sits near it (e.g. ground friction
	// just barely > 0.01). Two thresholds with a hold-current band kill that
	// — fully stop below 0.01 m/s, commit to "moving" only above 0.1 m/s,
	// hold whatever's currently playing in between.
	const float MoveLoopEnterSpeedSq = 0.01f;     // 0.1 m/s
	const float MoveLoopExitSpeedSq = 0.0001f;    // 0.01 m/s


	// Hard teleport. Zeros velocity and floods the safe-grounded history so
	// the stuck-recovery can't yank the player back to a pre-teleport position
	// once the buffer rolls. Used by the ruby slippers' return-to-spawn effect.
	public void TeleportTo(Vector3 position)
	{
		CancelTraversal();
		GlobalPosition = position;
		Velocity = Vector3.Zero;
		for (int i = 0; i < SafeGroundedHistorySize; i++)
		{
			_safeGroundedHistory[i] = position;
		}
		_safeGroundedHistoryWriteIdx = 0;
		_lastTickPosition = position;
		// Seated with the rest of the position history: a body placed in mid-air
		// has left the ground at the height it was placed, and without this its
		// first landing would measure a fall from y=0 and stay silent.
		_airborneFromY = position.Y;
		_stuckCheckDeadlineMs = 0;
	}

	// Append a fresh state for `data`. Multiple instances of the same data
	// are intentional — the HUD shows them as one icon with a count, and each
	// instance ticks independently. Returns the new state so the caller (e.g.
	// the wet-after-swim trigger) can hold a handle and arm the timer later.
	//
	// First runs any apply-time payloads (instant heal, removesOnApply cleanse).
	// An `instantaneous` effect (the Restore blessing) is a one-shot — its
	// payloads fire and no lingering state is kept.
	public StatusEffectState AddStatusEffect(StatusEffectData data) => AddStatusEffect(data, 0);

	// Land a combat buildup contribution (with the player's resistance fold) and
	// report whether it crossed — the receiver-side entry point chain lightning
	// uses to gate its next hop. See StatusEffectController.AddCombatBuildup.
	public bool ApplyCombatBuildup(StatusEffectData effect, float amount) => _statusEffects?.AddCombatBuildup(effect, amount) ?? false;

	// `level` stamps the created instance's upgrade tier (0 = none). Forge upgrades
	// pass the forge's level and the concrete `appliedSlot` the forge grants into;
	// the eviction of any same-slot occupant happens inside StatusEffectController.Add.
	// `endsAtDawn` imposes a sunrise cutoff on this application (a forge grant).
	//
	// A trait this member did not already hold is announced (the trait card on
	// the announcement banner). The member's own traits, put back at every
	// spawn, go through AddStatusEffectSilently instead.
	public StatusEffectState AddStatusEffect(StatusEffectData data, int level, EUpgradeSlot appliedSlot = EUpgradeSlot.None, float potency = 1f, bool endsAtDawn = false)
	{
		bool newTrait = data != null
			&& (data.category & EEffectCategory.Trait) != 0
			&& !_statusEffects.HasActive(data);
		StatusEffectState state = AddStatusEffectSilently(data, level, appliedSlot, potency, endsAtDawn);
		if (newTrait && state != null)
		{
			GameClient.Current?.AnnounceDiscovery(new Announcement
			{
				type = EAnnouncementType.TraitGained,
				subject = data,
			});
		}
		return state;
	}

	private StatusEffectState AddStatusEffectSilently(StatusEffectData data, int level = 0, EUpgradeSlot appliedSlot = EUpgradeSlot.None, float potency = 1f, bool endsAtDawn = false)
	{
		if (data == null)
		{
			return null;
		}
		ApplyInstantPayloads(data);
		if (data.instantaneous)
		{
			// One-shot blessing: no lingering state, but still honor its
			// removesOnApply cleanse (Add, which normally runs it, is skipped).
			_statusEffects.ApplyRemovesOnApply(data);
			return null;
		}
		StatusEffectState state = _statusEffects.Add(data, level, appliedSlot, potency, endsAtDawn: endsAtDawn);
		_inventory?.RefreshCapacity();
		return state;
	}

	// The status effect currently occupying the given forge upgrade slot, or null
	// if empty. Read by the forge to show what a new upgrade would replace.
	public StatusEffectData ActiveUpgrade(EUpgradeSlot slot) => _statusEffects.ActiveUpgrade(slot);

	// Tier of the upgrade currently occupying `slot` (0 if empty). Read by the forge
	// to show what level the upgrade being replaced sits at.
	public int ActiveUpgradeLevel(EUpgradeSlot slot) => _statusEffects.ActiveUpgradeLevel(slot);

	// Fire the one-shot apply-time payloads on `data`. Cleanse before heal so a
	// poison tick can't shave the freshly-restored HP.
	void ApplyInstantPayloads(StatusEffectData data)
	{
		if (data.instantHealPercent > 0f)
		{
			Heal(MaxHealth * data.instantHealPercent);
		}
		if (data.instantStaminaRestore > 0f)
		{
			RestoreStamina(data.instantStaminaRestore);
		}
	}

	// Drop a single unit of `item` into the backpack, merging into an existing
	// stack first (Inventory.TryAdd). A unit that doesn't fit is dropped silently
	// — boons don't overflow into the world. Used by the Gold boon's item grant.
	public void GrantItem(ItemData item)
	{
		if (_inventory == null || item == null)
		{
			return;
		}
		_inventory.TryAdd(item.CreateState());
	}

	// True when the player has lost any health (current below max, or has an
	// outstanding blood-drain debt). Read by the fairy upgrade screen to gate
	// the restorative boon — there's no point offering a heal at full health.
	public bool IsInjured => _health < MaxHealth || _drainedHealth > 0f;

	// True when an instance of `data` is currently active. Read by the upgrade
	// screen so a lasting buff the player already carries isn't offered again.
	public bool HasStatusEffect(StatusEffectData data) => _statusEffects.HasActive(data);

	public void RemoveStatusEffect(StatusEffectState state) => _statusEffects.Remove(state);

	public void RemoveStatusEffectsByTagMask(EHitTag mask) => _statusEffects.RemoveByTagMask(mask);

	public void RemoveStatusEffectsOfType(StatusEffectData data) => _statusEffects.RemoveAllOfType(data);

	// True while an active effect flags `incapacitates` (unconscious, stunned):
	// no movement and no action presses. A discrete hit wakes them (OnHurtBoxHit).
	public bool Incapacitated => _statusEffects?.Incapacitated ?? false;

	// 0 would spawn the member dead.
	const float MinStartHealthFraction = 0.01f;

	// A New Game's opening state (WorldStartData.startingCondition), applied once
	// after spawn. Effects first, so health is a fraction of the max they leave.
	public void ApplyStartCondition(StartConditionData condition)
	{
		if (condition == null)
		{
			return;
		}
		SetNeed(ENeed.Hunger, condition.hunger);
		SetNeed(ENeed.Thirst, condition.thirst);
		SetNeed(ENeed.Fatigue, condition.fatigue);
		if (condition.effects != null)
		{
			foreach (StatusEffectData effect in condition.effects)
			{
				AddStatusEffect(effect);
			}
		}
		_health = MaxHealth * Mathf.Clamp(condition.health, MinStartHealthFraction, 1f);
		_drainedHealth = 0f;
	}

	// Wipe ordinary combat states (poison, burning, wet, buildup, timed boons)
	// while sparing permanent traits and elite auras. Used by the sleep-to-sunrise
	// rest, which clears afflictions and full-heals rather than integrating a DoT
	// over the skipped night.
	public void ClearTransientStatusEffects() => _statusEffects.RemoveByCategory(EEffectCategory.Transient);

	// The meal effect (EEffectCategory.Meal) from the last meal eaten, read by the
	// camp screen's per-character meal readout.
	public StatusEffectData ActiveMealEffect => _statusEffects?.ActiveMealEffect;

	// Reconcile the daily WellRested stat buff to the hosted member's flag. Called
	// after the sunrise lottery (GameClient) and from Initialize for a member who
	// spawns already rested. Applied to every party member's node regardless of
	// active state — a modifier on an idle body is inert until they act,
	// so no special-casing on the control switch. The campfire glow particle
	// follows the same flag but is gated on sitting at the fire, so it's driven
	// per-tick in UpdateWellRestedFx rather than here.
	public void RefreshWellRested()
	{
		bool want = Member?.IsWellRested == true;
		StatusEffectData effect = _world?.SimData?.wellRestedEffect;
		if (want && _wellRestedBuff == null && effect != null)
		{
			_wellRestedBuff = AddStatusEffect(effect);
		}
		else if (!want && _wellRestedBuff != null)
		{
			RemoveStatusEffect(_wellRestedBuff);
			_wellRestedBuff = null;
		}
	}


	// How exposed to falling rain are we, in [0, 1]? 0 = sheltered (no
	// perceptible rain, a solid roof overhead, or dense enough tree canopy);
	// 1 = fully open sky. The wet-status path scales rain soak by this, so a
	// thin canopy soaks you slowly and a thick one keeps you dry. Water-state
	// is handled separately by the caller (it snaps wetness to 1 directly).
	//
	// Single signal: WorldState.GetStandingRainExposure01, the non-leaky VERTICAL
	// sky reach of the SkyExposure field, with holed roofs counted as whole. It already folds in solid cover
	// (a roof/overhang/cave ceiling extinguishes the column) AND tree canopy
	// density (canopy attenuates the column proportionally), so one value
	// covers both shelter sources. No physics raycast: the field is immune to
	// the horizontal light leak that would otherwise wet a player standing
	// under solid rock at a cave mouth, and it stays correct underground where
	// the ceiling lives in the chunk above.
	//
	// Mapping: fully dry at/below rainShelterSkyThreshold (a mid-range cover
	// level), ramping linearly to full soak at open sky. So a thin canopy
	// (high exposure) soaks you slowly and a moderate canopy (exposure below
	// the threshold) keeps you dry.
	//
	// Gated on a perceptible-rain floor instead of strict `> 0`. The
	// simRain → palette.RainIntensity formula is `pow(simRain, 1.25)`, and
	// simCloud clipping its rain threshold by epsilon produces a simRain
	// of ~1e-5 (displays as 0.000) that maps to a ~1e-7 RainIntensity. A
	// strict positive check keeps the rain branch active at that value,
	// so wetness never drains. RainPerceptibleFloor filters the noise.
	private const float RainPerceptibleFloor = 0.01f;

	// Chest height above the player's origin, where lantern cues spawn.
	private const float LanternCueHeight = 1.0f;

	private float RainExposure01()
	{
		SkyController sky = SkyController.Current;
		if (sky == null || sky.Palette.RainIntensity < RainPerceptibleFloor)
		{
			return 0f;
		}
		WorldState ws = Sim.Current?.WorldState;
		if (ws == null)
		{
			return 0f;
		}
		float sky01 = ws.GetStandingRainExposure01(GlobalPosition);
		float threshold = data.rainShelterSkyThreshold;
		if (threshold >= 1f)
		{
			return sky01 >= 1f ? 1f : 0f;
		}
		return Mathf.Clamp((sky01 - threshold) / (1f - threshold), 0f, 1f);
	}




	// ---- Summoned pet --------------------------------------------------------

	// The one pet this member has summoned (SummonPetEffect). Owned by the caster
	// rather than the spell item, so it outlives the stack that summoned it.
	// Dismissed by a rest (Sim.RestToSunrise) — so no save ever holds one — and
	// replaced when a different pet is summoned. Cleared on its own if the pet
	// leaves the tree by any other path (death cleanup, eviction).
	public Mob SummonedPet { get; private set; }

	public void AdoptPet(Mob pet)
	{
		SummonedPet = pet;
		if (pet == null)
		{
			return;
		}
		pet.TreeExiting += () =>
		{
			if (SummonedPet == pet)
			{
				SummonedPet = null;
			}
		};
	}

	// Remove the owned pet from the world, live or dead.
	public void DismissPet()
	{
		Mob pet = SummonedPet;
		SummonedPet = null;
		if (pet != null && GodotObject.IsInstanceValid(pet))
		{
			pet.Despawn();
		}
	}

	// ---- Reagents ----------------------------------------------------------

	// The reagent pool reagent-costed interactives draw from: the materials in
	// this member's backpack and on their belt. Read-only.
	public System.Collections.Generic.IEnumerable<ItemState> CarriedMaterials() => Materials(null);

	// The carried materials, then those in `stash` when given — cooking at camp
	// draws on the campsite's stash as well.
	public System.Collections.Generic.IEnumerable<ItemState> Materials(ItemGrid stash)
	{
		if (_inventory != null)
		{
			foreach (ItemState s in _inventory.EnumerateAll())
			{
				if (IsSpendableMaterial(s))
				{
					yield return s;
				}
			}
		}
		if (stash != null)
		{
			foreach (ItemState s in stash.EnumerateAll())
			{
				if (IsSpendableMaterial(s))
				{
					yield return s;
				}
			}
		}
	}

	static bool IsSpendableMaterial(ItemState s) => s?.data != null && s.data.IsMaterial && s.stackCount > 0;

	// IActionActor — non-mutating peek used to gate a reagent-costed interactive
	// (InteractiveAction.reagents) at press. An empty cost is trivially affordable;
	// otherwise the carried materials must cover one full cost.
	public bool HasReagents(IReadOnlyList<MaterialCount> reagents)
	{
		if (reagents == null || reagents.Count == 0)
		{
			return true;
		}
		return Recipes.CountAffordable(reagents, CarriedMaterials()) > 0;
	}

	// Spend one full cost from the carried materials — a spell cast, a
	// reagent-costed interactive. Returns false (spending nothing) if they can't
	// cover it.
	public bool SpendReagents(IReadOnlyList<MaterialCount> reagents, System.Collections.Generic.List<SpentItem> spent = null)
	{
		return SpendReagents(reagents, null, spent);
	}

	// Spend one full cost from the carried materials, then `stash` for what they
	// can't cover (a recipe cooked at camp). Returns false (spending nothing) if
	// the two together can't cover it.
	public bool SpendReagents(IReadOnlyList<MaterialCount> reagents, ItemGrid stash, System.Collections.Generic.List<SpentItem> spent = null)
	{
		if (reagents == null || reagents.Count == 0 || _inventory == null)
		{
			return false;
		}
		if (Recipes.CountAffordable(reagents, Materials(stash)) <= 0)
		{
			return false;
		}
		for (int i = 0; i < reagents.Count; i++)
		{
			MaterialCount r = reagents[i];
			if (r?.item == null || r.count <= 0)
			{
				continue;
			}
			int fromCarried = _inventory.SpendMaterial(r.item, r.count, spent);
			stash?.SpendMaterial(r.item, r.count - fromCarried, spent);
		}
		// Refresh any inventory-backed UI (backpack rows, spell ammo, forge counts)
		// now that pool stacks changed.
		_inventory.NotifyChanged();
		return true;
	}

	// IActionActor — the key gate for a locked interactive, read from this
	// member's backpack only.
	public bool HasKeyFor(LockData lockData)
	{
		return _inventory != null && _inventory.HasKeyFor(lockData);
	}

	public KeyData SpendKeyFor(LockData lockData)
	{
		return _inventory?.SpendKeyFor(lockData);
	}

	// Shows the lit carried light's prop. The HeldTorch prop carries its own world
	// light; placement is HeldItemVisual's job. Runs on every inventory change.
	private void RefreshCarriedLight()
	{
		if (_heldVisual == null)
		{
			return;
		}
		var light = _inventory?.LitLight?.data as CarriedLightData;
		_heldVisual.SetTorch(light?.heldScene, inHand: false);
		_heldVisual.SetTorchLit(light != null, this);
	}

	// Puts the carried light out by circumstance (water, rain, an empty tank, a
	// torch burning down) rather than by the player's hand, so it plays the douse
	// cue. `light` is its data, read before it went out.
	private void DouseLight(CarriedLightData light)
	{
		_inventory.Extinguish();
		SpawnLightCue(light?.douseEffectScene);
	}

	// The player putting the lit carried light out by hand.
	public void SnuffLight()
	{
		var light = _inventory?.LitLight?.data as CarriedLightData;
		if (light == null)
		{
			return;
		}
		_inventory.Extinguish();
		SpawnLightCue(light.extinguishEffect);
	}

	// The player lighting or putting out `light`, a belted lantern or torch (Use
	// on it).
	public void ToggleLight(ItemState light)
	{
		if (_inventory == null || light == null)
		{
			return;
		}
		if (_inventory.IsLit(light))
		{
			SnuffLight();
		}
		else if (Light(light))
		{
			SpawnLightCue((light.data as CarriedLightData)?.lightEffect);
		}
	}

	// True when `light` could be lit now: a carried light on the belt, and a
	// lantern needs oil in it or in the flasks.
	public bool CanLight(ItemState light)
	{
		if (_inventory == null || light?.data is not CarriedLightData || !_inventory.IsBelted(light))
		{
			return false;
		}
		return light is not LanternState || HasLanternOil;
	}

	// Light `light` without the strike cue. False when it can't be lit.
	private bool Light(ItemState light)
	{
		return CanLight(light) && _inventory.Light(light);
	}

	private void SpawnLightCue(PackedScene scene)
	{
		if (scene != null)
		{
			Fx.Create(scene, this, Vector3.Up * LanternCueHeight);
		}
	}

	// Swimming (over the head) or rain past the douse threshold puts the carried
	// light out. Wading in shallows keeps it lit (only Swimming counts).
	private void DouseCarriedLight()
	{
		var light = _inventory?.LitLight?.data as CarriedLightData;
		if (light == null || data == null) { return; }

		bool douse = IsSwimming;
		if (!douse)
		{
			// RainExposure01 already folds in the perceptible-rain floor and the
			// overhead-shelter ramp, so > 0 means the player is genuinely being
			// rained on; only then does raw intensity decide "heavy enough".
			float rainIntensity = SkyController.Current?.Palette.RainIntensity ?? 0f;
			douse = RainExposure01() > 0f && rainIntensity >= data.lanternDouseRainThreshold;
		}
		if (douse)
		{
			DouseLight(light);
		}
	}

	// Oil is the member's own (_oil, out of PlayerData.oilCapacity) backed by
	// every oil flask carried: the member's burns first, then the flasks', and a
	// refill tops up the member's first, then the flasks. Any belted lantern
	// burns from it.
	private float _oil;

	public float MaxLanternOil
	{
		get
		{
			float max = data?.oilCapacity ?? 0f;
			foreach (FlaskState flask in CarriedFlasks(ELiquid.Oil))
			{
				max += flask.data.capacity;
			}
			return max;
		}
	}

	public float LanternOil
	{
		get
		{
			return _oil + FlaskOil();
		}
	}

	private float FlaskOil()
	{
		float oil = 0f;
		foreach (FlaskState flask in CarriedFlasks(ELiquid.Oil))
		{
			oil += flask.amount;
		}
		return oil;
	}

	public bool HasLanternOil => LanternOil > 0f;

	// Sim-clock timestamp of the last burn, so TickCarriedLight spends exactly
	// the elapsed sim time each frame (frame-rate independent, slows under
	// slow-mo). Reset to 0 = "first tick, nothing to spend yet".
	private ulong _lastLightBurnTickMs;

	// Burns the lit carried light on the sim clock: a lantern's oil, put out when
	// it runs dry (by this tick's burn, or an oil-costed action since the last
	// tick); a torch's durability, destroyed and put out when it burns down.
	private void TickCarriedLight()
	{
		ulong now = _world?.GameTimeMs ?? 0;
		ulong last = _lastLightBurnTickMs;
		_lastLightBurnTickMs = now;
		if (last == 0 || now <= last) { return; }
		float seconds = (now - last) / 1000f;

		if (_inventory?.LitLight is TorchState torch)
		{
			WearGear(torch, seconds);
			if (torch.IsBroken)
			{
				// Leaving the belt puts it out (Inventory.ReconcileLit).
				_inventory.Remove(torch);
				SpawnLightCue(torch.data.douseEffectScene);
			}
			return;
		}
		LanternState lantern = _inventory?.LitLantern;
		if (lantern == null) { return; }
		float secondsPerOil = lantern.data.secondsPerOil;
		if (secondsPerOil > 0f)
		{
			SpendLanternOil(seconds / secondsPerOil);
		}
		if (!HasLanternOil)
		{
			DouseLight(lantern.data);
		}
	}

	// IActionActor — ItemAction.oilCost.
	public float ActionOilCost(float baseCost)
	{
		return baseCost <= 0f ? 0f : baseCost * ComposeStat(EStat.OilCost);
	}

	public bool CanAffordLanternOil(float amount)
	{
		return amount <= 0f || LanternOil >= amount;
	}

	// The member's oil first, then the flasks'; clamps at empty. Also the
	// continuous while-lit burn.
	public void SpendLanternOil(float amount)
	{
		if (amount <= 0f)
		{
			return;
		}
		float taken = Mathf.Min(_oil, amount);
		_oil -= taken;
		amount -= taken;
		foreach (FlaskState flask in CarriedFlasks(ELiquid.Oil))
		{
			if (amount <= 0f)
			{
				break;
			}
			amount = flask.Draw(amount);
		}
	}

	// The member first, then the flasks; what fits nowhere is lost (a droplet,
	// the Lantern Oil consumable).
	public void AddLanternOil(float amount)
	{
		if (amount <= 0f || data == null)
		{
			return;
		}
		float taken = Mathf.Min(data.oilCapacity - _oil, amount);
		_oil += taken;
		amount -= taken;
		foreach (FlaskState flask in CarriedFlasks(ELiquid.Oil))
		{
			if (amount <= 0f)
			{
				break;
			}
			amount = flask.Fill(amount);
		}
	}

	// Fill the member and every oil flask (an oil fountain).
	public void RefillAllOil()
	{
		_oil = data?.oilCapacity ?? 0f;
		foreach (FlaskState flask in CarriedFlasks(ELiquid.Oil))
		{
			flask.amount = flask.data.capacity;
		}
	}

	// The flasks of `liquid` in the belt and backpack — what extends the thirst
	// and oil pools. Rebuilt only when the inventory changes, since the oil burn
	// and the HUD read it every frame.
	private readonly System.Collections.Generic.List<FlaskState> _waterFlasks = new();
	private readonly System.Collections.Generic.List<FlaskState> _oilFlasks = new();

	private System.Collections.Generic.List<FlaskState> CarriedFlasks(ELiquid liquid) =>
		liquid == ELiquid.Oil ? _oilFlasks : _waterFlasks;

	private void RebuildCarriedFlasks()
	{
		_waterFlasks.Clear();
		_oilFlasks.Clear();
		if (_inventory == null)
		{
			return;
		}
		foreach (ItemState item in _inventory.EnumerateAll())
		{
			if (item is FlaskState flask)
			{
				CarriedFlasks(flask.data.liquid).Add(flask);
			}
		}
	}

	// Put out the carried light without the douse fx — the party lying down for
	// the night (Sim.PutOutPartyLanterns), behind the sleep fade.
	public void PutOutLight()
	{
		_inventory?.Extinguish();
	}

	public void Initialize(Sim sim, PlayerState member, Vector3 position, Vector3 rotation)
	{
		_world = sim;
		Member = member;
		GlobalPosition = position;
		Rotation = rotation;
		_grounded = false;
		for (int i = 0; i < SafeGroundedHistorySize; i++)
		{
			_safeGroundedHistory[i] = position;
		}
		_safeGroundedHistoryWriteIdx = 0;
		_lastTickPosition = position;
		// Seated with the rest of the position history: a body placed in mid-air
		// has left the ground at the height it was placed, and without this its
		// first landing would measure a fall from y=0 and stay silent.
		_airborneFromY = position.Y;
		_stuckCheckDeadlineMs = 0;
		_inventory = new Inventory(this, data);
		_inventory.onSlotChanged += OnInventorySlotChanged;
		_inventory.onChanged += RefreshCarriedLight;
		_inventory.onChanged += RebuildCarriedFlasks;
		_inventory.onChanged += () => _world?.NotifyInventoryChanged(this);
		_runner = new ActionRunner(this);
		_statusEffects = new StatusEffectController(this, sim, ApplyStatusHealthDelta, ComposeBuildupResistance, conditionActive: EvaluateTraitCondition, maxHealth: () => MaxHealth);
		_scent = new ScentEmitter(this, sim, data.scentStrength, data.scentDecayRate,
			data.scentStampInterval, data.scentStampMoveDistance, data.scentMaxCrumbs);
		_health = MaxHealth;
		_oil = data.oilCapacity;
		_needsSettledClock = sim.WorldClockDays;

		// Instance the base model package for the spawned gender, then activate
		// the live visual. Must run before UpdateArmorVisual below, which drives
		// the active model's mesh set.
		EGender spawnGender = member?.gender ?? EGender.Female;
		_gender = spawnGender;
		_voice = ResolveGenderVoice(spawnGender);
		SpawnModelPackage(spawnGender);
		ActivateVisual();

		// Starting loadout is per-character — this member's own gear, seeded
		// into their inventory once, the first time they spawn. A loaded member
		// gets their saved inventory instead (RestoreMemberSave).
		if (member != null)
		{
			// Passive traits (perks / afflictions) intrinsic to this character,
			// applied as status effects. Silently: they are who the member already
			// is, so a recruit or a respawn announces nothing. Before the loadout, which
			// may need the slots a trait grants.
			if (member.traits != null)
			{
				foreach (StatusEffectData trait in member.traits)
				{
					if (trait == null) { continue; }
					StatusEffectState applied = AddStatusEffectSilently(trait);
					if (applied != null) { _traitEffects.Add(applied); }
				}
			}
			if (!member.StartingLoadoutGranted && member.equippedInventory != null)
			{
				foreach (ItemCount ic in member.equippedInventory)
				{
					if (ic?.descriptor?.item == null || ic.count <= 0) { continue; }
					int stackSize = ic.descriptor.item.maxStack > 0 ? ic.descriptor.item.maxStack : 1;
					int remaining = ic.count;
					while (remaining > 0)
					{
						int n = System.Math.Min(remaining, stackSize);
						ItemState state = ic.descriptor.CreateState();
						state.SetCount(n);
						SeedStartingItem(state);
						remaining -= n;
					}
				}
			}
			if (!member.StartingLoadoutGranted && member.startingInventory != null)
			{
				foreach (ItemCount ic in member.startingInventory)
				{
					if (ic?.descriptor?.item == null || ic.count <= 0) { continue; }
					int stackSize = ic.descriptor.item.maxStack > 0 ? ic.descriptor.item.maxStack : 1;
					int remaining = ic.count;
					while (remaining > 0)
					{
						int n = System.Math.Min(remaining, stackSize);
						ItemState state = ic.descriptor.CreateState();
						state.SetCount(n);
						if (_inventory.TryAdd(state) < n)
						{
							_startingOverflow.Add(state);
						}
						remaining -= n;
					}
				}
			}
			member.StartingLoadoutGranted = true;
			// Grant the daily well-rested buff if this member spawns already rested
			// (recruited mid-run, or a save restored with the flag set). The sunrise
			// lottery drives it thereafter.
			RefreshWellRested();
		}

		// Start the player at full armor so freshly-spawned armor reads as
		// "ready" rather than charging up through the HUD on first frame.
		RecalculateMaxArmor();
		_armor = MaxArmor;
		_stamina = MaxStamina;

		// Authoritative first pass so the worn-armor meshes match the spawned
		// loadout even when nothing fired a slot-change (e.g. spawning bare).
		UpdateArmorVisual();
		_heldVisual?.SetShield(GetShieldOrUnarmed()?.data?.heldModel);

		// Seed body temperature to the spawn ambient so the player isn't
		// born already cold / hot just because the default float is 70°F.
		if (_world != null)
		{
			_bodyTemperature = _world.SampleAirTemperature(GlobalPosition);
		}
	}

	// Flip party-control state. The active member is the one GameClient feeds
	// input to and the camera follows; inactive members run only TickInactive
	// (stand + idle). Deactivating stops residual motion and settles to an idle
	// pose immediately so there's no one-frame T-pose / drift before the next
	// physics tick.
	public void SetActive(bool active)
	{
		// Close the span at the rate it ran at: composed while controlled, base
		// while idle (see Player.Needs).
		if (active != IsActive)
		{
			SettleNeeds();
		}
		IsActive = active;
		if (active)
		{
			// The listener follows CONTROL, not node spawn order: every party member
			// carries one, so an inactive member entering the tree (a mid-run recruit
			// standing at camp) must not claim it. Claimed here rather than authored
			// `current` in the .tscn — that claims on tree entry, and a Camera3D in
			// the tree can win it anyway, leaving audio at the far isometric camera.
			_audioListener?.MakeCurrent();
		}
		// Only the controlled member vacuums loot — disable the attract sphere on
		// inactive members so they don't magnetize pickups while standing idle.
		if (_pickupAttractArea != null)
		{
			_pickupAttractArea.Monitoring = active;
		}
		if (!active)
		{
			Velocity = Vector3.Zero;
			ClearInput();
			UpdateAnimation();
		}
	}

	// Toggle the party-select outline on this member's model: adds/removes the
	// OutlineMaskLayer bit on its meshes and drives GameCamera's outline
	// composite — the same silhouette InteractiveMeshHighlight uses. Called by
	// the camp Select-Character screen as the highlight moves between members.
	public void SetHighlighted(bool on)
	{
		_animator?.SetLayerBit(GameCamera.OutlineMaskLayer, on);
		GameCamera.Current?.SetOutlineActive(on);
	}

	// Per-frame tick for an inactive party member — hold horizontal position,
	// settle under gravity so they rest on the ground, and drive the idle loop.
	// Deliberately minimal; the heavy controlled-player systems are skipped.
	private void TickInactive(float dt)
	{
		// A corpse falls to the ground on death, then FREEZES — a dead member stops
		// being re-simulated once it is either grounded OR its chunk has streamed
		// out. The body is left at the death site while the survivors regroup at a
		// distant campfire, which unloads the death-site chunk collision; a corpse
		// still running gravity here would fall through the now-floorless world into
		// the void, leaving its gravestone marker pointing at an empty spot. The
		// grounded check pins a settled body against a LATER unload; the chunk-loaded
		// check catches a body still mid-fall AT the moment its support unloads.
		// Either way it stays where it died — findable and revivable.
		if (_health <= 0f && (_grounded || !(_world?.IsChunkLoadedAt(GlobalPosition) ?? false)))
		{
			UpdateAnimation();
			return;
		}

		Vector3 v = Velocity;
		v.X = 0f;
		v.Z = 0f;
		if (IsOnFloor())
		{
			if (v.Y < 0f) { v.Y = 0f; }
		}
		else
		{
			v.Y -= (_world?.SimData?.gravity ?? 0f) * dt;
		}
		Velocity = v;
		MoveAndSlide();
		_grounded = IsOnFloor();
		UpdateAnimation();
		UpdateWellRestedFx();
	}

	// Whether TakeItem would accept `count` of `data` — the gate a pickup checks
	// before committing. An apply-on-pickup item, or gear going straight into an
	// empty equip slot, never needs backpack room.
	public bool CanTake(ItemData data, int count)
	{
		if (_inventory == null || data == null)
		{
			return false;
		}
		return data is IApplyOnPickup || _inventory.CanAcquire(data, count);
	}

	// Toss a detached stack (out of the backpack or the stash) just in front of
	// this member. It lands interact-only, so walking over it doesn't pick it
	// straight back up.
	public void DropAtFeet(ItemState item)
	{
		if (item?.data == null || item.stackCount <= 0)
		{
			return;
		}
		Vector3 pos = GlobalPosition + Vector3.Up * 0.5f;
		Vector3 forward = -GlobalTransform.Basis.Z;
		Vector3 impulse = forward * 2f + Vector3.Up * 1.5f;
		Sim?.DropItem(item, pos, impulse, requireInteract: true);
	}

	// Take ownership of an item from outside the inventory (a field pickup, a
	// gift, a forged piece): gear whose equip slot is empty is equipped, anything
	// else goes into the backpack. An apply-on-pickup item (a scroll) is applied instead
	// and never enters the backpack. False means the player did
	// NOT take it — the caller must leave it where it is, since a half-taken
	// stack would vanish.
	public bool TakeItem(ItemState item)
	{
		if (_inventory == null || item?.data == null)
		{
			return false;
		}
		if (item.data is IApplyOnPickup onPickup)
		{
			return onPickup.ApplyOnPickup(this, item);
		}
		// Partial adds refuse the whole take — the leftover units have nowhere
		// to go, and the caller (loot) would remove the pile regardless.
		if (!_inventory.CanAcquire(item.data, item.stackCount))
		{
			return false;
		}
		_inventory.Acquire(item);
		return true;
	}

	// Starting gear the backpack had no room for, until DropStartingOverflow.
	private readonly System.Collections.Generic.List<ItemState> _startingOverflow = new();

	// Waits for the chunk underfoot: a member is seeded before any entity is
	// streamed in, and a drop would mark the chunk's entities as already loaded.
	private void DropStartingOverflow()
	{
		if (_startingOverflow.Count == 0 || _world == null || !_world.AreEntitiesResidentAt(GlobalPosition))
		{
			return;
		}
		foreach (ItemState item in _startingOverflow)
		{
			DropAtFeet(item);
		}
		_startingOverflow.Clear();
	}

	// Seed one entry of this member's authored equipped loadout: equipped when
	// its slot is still free, else into the backpack — so a loadout authored with
	// two melee weapons carries the spare unequipped. A lantern is lit if none is
	// yet. What doesn't fit is dropped beside them (DropStartingOverflow).
	private void SeedStartingItem(ItemState item)
	{
		if (item?.data == null)
		{
			return;
		}
		int wanted = item.stackCount;
		if (_inventory.Acquire(item) < wanted)
		{
			_startingOverflow.Add(item);
			return;
		}
		if (item is LanternState && _inventory.LitLight == null)
		{
			Light(item);
		}
	}

	private void OnInventorySlotChanged(EInventorySlot slot)
	{
		if (slot == EInventorySlot.Helmet
			|| slot == EInventorySlot.Armor)
		{
			RecalculateMaxArmor();
			UpdateArmorVisual();
		}
		else if (slot == EInventorySlot.Shield)
		{
			_heldVisual?.SetShield(GetShieldOrUnarmed()?.data?.heldModel);
		}
	}

	// Maps a charge-tier speed cap to the concrete gait speed from the player's
	// speed table. The Charging phase clamps move speed down to this value.
	private static float ChargeSpeedCapToSpeed(EChargeSpeedCap cap, PlayerData data)
	{
		return cap switch
		{
			EChargeSpeedCap.Stationary => 0f,
			EChargeSpeedCap.Sneak => data.sneakSpeed,
			_ => data.moveSpeed,
		};
	}








	public override void _PhysicsProcess(double delta)
	{
		using var _prof = Profiler.Sample("Player.PhysicsProcess");

		float dt = (float)delta;
		base._PhysicsProcess(delta);

		if (dt <= 0)
		{
			return;
		}

		DropStartingOverflow();

		// Ahead of every early return below — riding, mantling and climbing all
		// own the tick, and the let-go prompt has to keep updating (and clear
		// itself) through them rather than freeze on the last thing it offered.
		UpdateClimbReleasePreview(dt);

		// Inactive party members skip the entire controlled-player tick and just
		// stand where placed (settle under gravity + idle pose). None of the
		// input / aim / scent / ripple / combat / status systems below run for
		// them — GameClient drives only the one active member.
		if (!IsActive)
		{
			TickInactive(dt);
			return;
		}

		// Riding a vehicle: the boat / mount owns position, physics, and water
		// handling; the rider just keeps its status effects and seated anim
		// ticking. Began-mounted frames take this gate; the frame mounting
		// completes is handled by the post-runner bail below.
		if (_mount != null)
		{
			TickMounted(dt);
			return;
		}

		// An interact action that resolved to a traversal — a ledge, a wall face,
		// a lip — starts here, once the runner that ran it has finished.
		TickPendingTraversal();
		TickPendingClimbSurface();

		// Mantling a short ledge: the traversal owns position for its duration,
		// same as riding. Input and gravity stay out of the way until it
		// completes.
		if (Mantling)
		{
			TickMantle(dt);
			return;
		}

		// Clinging to a climbable wall. Same bargain as a mantle, held open for
		// as long as the player stays on the face rather than for a fixed span.
		if (Climbing)
		{
			TickClimb(dt);
			return;
		}

		UpdateTerrainSpeed(dt);
		UpdateWaterState();
		TickArmor(dt);
		TickShieldGuard(dt);
		TickParryWindow();
		TickStamina(dt);
		TickSwimStamina(dt);
		TickSprint(dt);
		TickStaminaExhaustion();
		TickBloodDrain(dt);
		TickHitstun(dt);
		_statusEffects.Tick(dt);
		_inventory.RefreshCapacity();
		// Drop movement-trail hazards (e.g. the fairy-corpse buff's burning
		// fairy-fire) while dashing. No-op unless an active effect authors a
		// trailZoneScene.
		_statusEffects.TickMovementTrail(this, IsDashing || _sprinting, GlobalPosition, dt);
		UpdateNightVisionShaderGlobal();
		TickWetEffect(dt);
		DouseCarriedLight();
		TickCarriedLight();
		TickDirtyEffect(dt);
		TickMuddyEffect(dt);
		TickBodyTemperature(dt);
		TickNeeds();
		// The player is always on their own screen — DoT feedback never suppressed.
		DotHudFlush dotFlush = _dotHud.Tick(_world?.GameTimeMs ?? 0, GlobalPosition, showHudFeedback: true);
		if (dotFlush.damage)
		{
			// Continuous damage authors no per-frame fx; its "ouch" rides on
			// the once-per-second HUD rollup instead. Same pacing for the
			// red damage-flash so a slow burn doesn't desaturate the screen
			// permanently — one pulse per HUD-rolled second.
			SpawnVoice(_voice?.hurt);
			GameClient.Current?.FlashDamage(dotFlush.damageAmount);
		}
		// Recompose emitted scent strength each tick so equipment / status
		// modifiers actually change the trail mobs read — a Dirty garment
		// cranks it up (EStat.Scent > 1), a future scent-masking cloak would
		// cut it. Strength feeds both per-crumb potency and crumb lifetime
		// (lifetime = strength / decayRate), so dirtier reads farther and
		// lingers longer. Without this the Scent stat only fed the stats panel.
		if (_scent != null)
		{
			_scent.Strength = data.scentStrength * ComposeStat(EStat.Scent);
		}
		_scent?.Tick(dt);

		// Footstep / wake ripples on the water surface. See the ripple stride/
		// strength exports above for the swim-vs-wade tuning.
		bool inWater = _waterState != EWaterState.None;
		float rippleStride = _waterState == EWaterState.Swimming ? _swimRippleStride : _wadeRippleStride;
		float rippleStrength = _waterState == EWaterState.Swimming ? _swimRippleStrength : _wadeRippleStrength;
		Vector3 ripplePos = new(GlobalPosition.X, _waterSurfaceY, GlobalPosition.Z);
		_rippleEmitter.Update(ripplePos, inWater, rippleStrength, rippleStride);

		// Footsteps and footprints are driven by the model's foot-contact
		// method track (see EmitFootstep), not anything in this method.
		// Movement-gated continuous loops below still key off horizontal speed.
		Vector2 horizVel = new(Velocity.X, Velocity.Z);
		float horizSpeedSq = horizVel.LengthSquared();

		// Movement-gated continuous loops. The water swim loop only plays
		// while actually swimming — shallow wading is covered by the
		// shallow-water footstep FX, so playing the swim loop there too
		// would double-up the audio.
		bool intentMoving = _inputMove.LengthSquared() > 0.0001f;
		bool moving = intentMoving || horizSpeedSq > _movingMinSpeedSq;
		bool waterLoopActive = moving && _waterState == EWaterState.Swimming;
		// Tall-grass and water are mutually exclusive — when wading, the
		// shallow footsteps win so we don't double up on rustle + slosh.
		bool foliageLoopActive = moving && _foliageCollisions.Count > 0 && _waterState == EWaterState.None;
		UpdateLoopEffect(ref _waterMovementLoop, _waterMovementLoopFx, waterLoopActive);
		UpdateLoopEffect(ref _foliageMovementLoop, _foliageMovementLoopFx, foliageLoopActive);
		UpdateWellRestedFx();

		// Dash and sprint suppress aim — the player commits to the movement
		// burst, so look-rotation and the gamepad-stick aim fallback both
		// yield to movement direction. Single gate for both the aim slot below
		// and the rotation block further down.
		//
		// Charging an aimed tier (ItemAction.IsAimed — a shot, a throw, a ground
		// target) aims THAT weapon, in either hand, for the whole hold: the
		// cursor keeps updating (Positional aim wants the player to rest the
		// stick without dropping out of aim) and the reticle stays up. Otherwise
		// the Aim button / right stick aims the ranged hand. The gate still
		// requires `canLook`, so a dash out of a charge still suppresses aim.
		bool canLook = CanLook();
		ItemAction chargingTier = _runner != null && _runner.IsBusy && _runner.Phase == EActionPhase.Charging
			? _runner.Current.selectedTier ?? _runner.Current.profile?.chargedActions[0]
			: null;
		EInventorySlot chargingAimSlot = chargingTier != null && chargingTier.IsAimed
			? _runner.Current.context.sourceSlot ?? EInventorySlot.None
			: EInventorySlot.None;
		if (!canLook)
		{
			_aimSlot = EInventorySlot.None;
		}
		else if (chargingAimSlot != EInventorySlot.None)
		{
			_aimSlot = chargingAimSlot;
		}
		else if (_inputAimHeld
			|| (_inputLook != Vector3.Zero && InputDevice.Current == InputDevice.EDevice.Gamepad))
		{
			_aimSlot = EInventorySlot.WeaponRight;
		}
		else
		{
			_aimSlot = EInventorySlot.None;
		}

		// Stamina-gated speed table:
		//   sneaking      → sneakSpeed
		//   stamina ≤ 0   → tiredRunSpeed
		//   sprinting     → sprintSpeed, slowed by equipped weight but never below sneakSpeed
		//   else          → moveSpeed, likewise
		bool exhausted = _stamina <= 0f;
		float baseSpeed = _sprinting ? data.sprintSpeed : data.moveSpeed;
		float speed = Mathf.Max(data.sneakSpeed, baseSpeed * WeightSpeedMultiplier());
		if (_sneaking)
		{
			speed = data.sneakSpeed;
		}
		else if (exhausted)
		{
			speed = data.tiredRunSpeed;
		}
		speed *= _terrainSpeed;

		if (_waterState == EWaterState.Shallow)
		{
			speed *= data.shallowWaterSpeed;
		}
		else if (_waterState == EWaterState.Swimming)
		{
			// Same stamina gating as run: depleted swimmer drops to
			// tiredSwimSpeed. Swim drain runs whenever swimming + moving
			// (see TickSwimStamina) so an exhausted swimmer can't refill
			// until they stop trying to move.
			speed = exhausted ? data.tiredSwimSpeed : data.swimSpeed * WeightSpeedMultiplier();
		}
		// Every source: the member's Speed attribute, gear and status effects.
		speed *= ComposeStat(EStat.MoveSpeed) * SlowedMultiplier();
		// An in-flight action constrains movement per phase: the Active phase
		// scales by its multiplier (drinking, dash, mob strike); the Charging
		// phase instead caps speed at the tier's named gait (heavy club / ranged
		// draw crawl), applied as a min so it only ever slows the player. Both
		// are no-ops when idle.
		if (_runner != null)
		{
			speed *= _runner.MovementSpeedMultiplier;
			EChargeSpeedCap? chargeCap = _runner.ChargeSpeedCap;
			if (chargeCap.HasValue)
			{
				speed = Mathf.Min(speed, ChargeSpeedCapToSpeed(chargeCap.Value, data));
			}
		}
		// Anim retiming is gated to movement-loop anims only — see
		// UpdateAnimation, which writes effectSpeedMultiplier per-frame based
		// on the currently-picked loopAnim. Attack / hitstun / death anims
		// play at authored speed regardless of status.
		if (_curInteractive != null || _birdsEye)
		{
			speed = 0;
		}

		// Horizontal velocity: knockback wins over everything (dash, glide,
		// input) — _knockbackVelocity is the constant m/s the hit author
		// wants the body to travel at for the duration of _knockbackTime, and
		// only when the timer expires does control return to the rest of the
		// table. Otherwise dash and its glide window override the input-driven
		// rebuild. All paths still honor _terrainSpeed (tall grass slows) and
		// status moveMul (Cold etc.) so dashing through a thicket isn't the
		// same as dashing across open ground — except knockback, which is a
		// fixed-distance shove and ignores those.
		bool prevSkidding = _skidding;
		_skidding = false;
		// Wind drift target, sampled once per tick and reused by both the
		// airborne input target (additive, so input intent stacks on wind
		// rather than fights it) and the airborne drag block below (the
		// drag is computed in the wind-relative frame so a hanging player
		// in strong wind drifts toward the wind's drift target rather than
		// zero). Mirrors the water-current pattern used by the swimming
		// branch. Zero while grounded (feet planted) or under overhead
		// cover (SampleWindSpeed raycasts up and returns 0 under a roof).
		Vector3 windDrift = Vector3.Zero;
		if (!_grounded)
		{
			Vector3 windDir = SkyController.Current?.ZoneState.WindDirection ?? Vector3.Zero;
			if (windDir.LengthSquared() > 0.0001f)
			{
				float windSpeed = _world?.SampleWindSpeed(GlobalPosition) ?? 0f;
				if (windSpeed > 0f)
				{
					windDir.Y = 0f;
					windDrift = windDir.Normalized() * (windSpeed * data.windDragXZ);
				}
			}
		}
		if (_knockbackTime > 0f)
		{
			Velocity = new Vector3(_knockbackVelocity.X, Velocity.Y, _knockbackVelocity.Z);
		}
		else if (_dashTimeRemaining > 0f)
		{
			// Slowed, never MoveSpeed: a speed bonus must not lengthen the dash.
			float dashSpeedActual = _dashSpeed * _terrainSpeed * SlowedMultiplier();
			if (_waterState == EWaterState.Swimming)
			{
				dashSpeedActual *= data.dashSwimSpeedScale;
			}
			Velocity = new Vector3(_dashDir.X * dashSpeedActual, Velocity.Y, _dashDir.Z * dashSpeedActual);
			_dashTimeRemaining -= dt;
			if (_dashTimeRemaining <= 0f)
			{
				// Dash ended this tick — arm the glide so the player doesn't
				// snap from dash speed to input speed.
				EndDash();
			}
		}
		else if (_skating)
		{
			ApplySkatingMotion(dt);
		}
		else
		{
			Vector3 inputVel = _inputMove * speed;
			if (_waterState == EWaterState.Swimming)
			{
				// Linear acceleration toward (input + current × drag). The
				// target folds in the local water current so steady-state
				// matches the previous additive model — player at rest still
				// drifts at current × drag, with input stacked on top — but
				// the transient takes ramp-in time so swimming reads as
				// weighted instead of snapping. ApplyWaterPhysics no longer
				// re-adds current; with acceleration in place the per-tick
				// add would compound across ticks.
				Vector3 waterCurrent = _world.WorldState.SampleWaterCurrent(GlobalPosition);
				Vector3 target = inputVel + new Vector3(waterCurrent.X, 0f, waterCurrent.Z) * data.waterCurrentDrag;
				Vector3 currentXZ = new(Velocity.X, 0f, Velocity.Z);
				Vector3 nextXZ = ApproachXZ(currentXZ, target, data.waterAcceleration * dt);
				Velocity = new Vector3(nextXZ.X, Velocity.Y, nextXZ.Z);
			}
			else
			{
				// Ground / air: linear approach toward input target. Same math
				// as the water branch above minus the current term. Ground uses
				// groundAcceleration (sharp), air uses airAcceleration (drifty
				// so a fall preserves momentum); releasing input decelerates at
				// the same rate rather than snapping to a stop. Airborne stacks
				// windDrift onto the input target so wind nudges a hanging-in-air
				// player without fighting their move intent — input + drift,
				// water-current style.
				// Grip drops while skidding — uses the skid-specific acceleration
				// instead of groundAcceleration so a sharp direction change
				// commits to the existing velocity vector for a beat rather than
				// snapping. `prevSkidding` is the latch from the previous tick;
				// using it here means the same tick that detects skid-entry
				// already runs with the reduced accel.
				float accel;
				if (_grounded)
				{
					accel = prevSkidding ? data.skidGroundAcceleration : data.groundAcceleration;
				}
				else
				{
					accel = data.airAcceleration;
				}
				Vector3 currentXZ = new(Velocity.X, 0f, Velocity.Z);
				Vector3 target = inputVel + windDrift;
				Vector3 nextXZ = ApproachXZ(currentXZ, target, accel * dt);
				Velocity = new Vector3(nextXZ.X, Velocity.Y, nextXZ.Z);
				// Skid detection: gap between desired and actual horizontal
				// velocity. Only meaningful when grounded (airborne intent /
				// actual disagreements aren't a skid — feet aren't touching
				// anything). Hysteresis prevents puff flicker near threshold.
				if (_grounded)
				{
					float gapSq = (inputVel - currentXZ).LengthSquared();
					float enter = data.skidEnterSpeed;
					float exit = data.skidExitSpeed;
					_skidding = prevSkidding
						? gapSq >= exit * exit
						: gapSq > enter * enter;
					if (CVars.debugSlopes.Value && prevSkidding != _skidding)
					{
						string ts = System.DateTime.Now.ToString("HH:mm:ss.fff");
						float gap = Mathf.Sqrt(gapSq);
						GD.Print(_skidding
							? $"[skid] ENTER {ts} gap={gap:F2}m/s input={inputVel.Length():F2} actual={currentXZ.Length():F2} (thr={enter:F2})"
							: $"[skid] EXIT  {ts} gap={gap:F2}m/s (thr={exit:F2})");
					}
				}
			}
		}
		// Speed-line streaks during the dash. Driven outside the velocity
		// if/else chain above so toggling the loop can't skip the glide and
		// input-rebuild branches.
		UpdateLoopEffect(ref _dashLoop, _dashSpeedLinesFx, _dashTimeRemaining > 0f);
		// The streaks are emitted forward (+Z) at the dash speed and damped so
		// they fall behind — GPUParticles3D inherit_velocity is broken in Godot
		// 4.x, so we drive the heading ourselves. The dash can travel a
		// different way than the player faces (look-locked backstep while
		// aiming), so orient the emitter to the real _dashDir rather than facing.
		if (_dashLoop != null)
		{
			_dashLoop.GlobalRotation = new Vector3(0f, Mathf.Atan2(_dashDir.X, _dashDir.Z), 0f);
		}

		// Vertical: a dash never leaves the ground. A grounded dash falls
		// through to the grounded branch's -1 downward so step-down still hugs
		// slopes (and walks off cliffs by clearing _grounded when no floor is
		// found); a swim dash keeps normal water physics so buoyancy and drag
		// still apply.
		if (_waterState == EWaterState.Swimming)
		{
			ApplyWaterPhysics(dt);
		}
		else if (!_grounded)
		{
			Velocity += Vector3.Down * _world.SimData.gravity * dt;
			// Two-axis air drag. Skipped while dashing — the dash action
			// authors its own forced velocity and drag would fight it.
			//   airDragDown: linear, opposes falls only. Velocity.Y > 0
			//   (upward) is left alone so skate-launches keep their full arc.
			//   airDragXZ: QUADRATIC in the wind-relative frame. Per-tick
			//   deceleration scales as airDragXZ * |v_rel|² along v_rel,
			//   where v_rel = velocityXZ − windDrift. The quadratic profile
			//   keeps drag near-imperceptible at sprint speeds and very
			//   strong past them, so skate / dash-launch excess bleeds off
			//   hard without fighting normal flight speed. The wind-frame
			//   computation means the asymptote is windDrift, not zero —
			//   a hanging player parks at the wind's drift target rather
			//   than being yanked back to a standstill.
			if (_dashTimeRemaining <= 0f)
			{
				if (Velocity.Y < 0f)
				{
					float dragY = 1f - data.airDragDown * dt;
					if (dragY < 0f)
					{
						dragY = 0f;
					}
					Velocity = new Vector3(Velocity.X, Velocity.Y * dragY, Velocity.Z);
				}
				Vector3 vXZ = new(Velocity.X, 0f, Velocity.Z);
				Vector3 vRel = vXZ - windDrift;
				float speedRel = vRel.Length();
				if (speedRel > 0.001f)
				{
					float factor = data.airDragXZ * speedRel * dt;
					if (factor > 1f)
					{
						factor = 1f;
					}
					vXZ -= vRel * factor;
					Velocity = new Vector3(vXZ.X, Velocity.Y, vXZ.Z);
				}
			}
		}
		else
		{
			Velocity = new Vector3(Velocity.X, -1f, Velocity.Z); // Small downward force to keep grounded
		}

		// Same CanLook gate as the aim-slot suppression above — during dash or
		// sprint, rotation falls through to move direction. While skating
		// or skidding, yaw locks to the velocity heading rather than the
		// input direction so the model reads as committed to its existing
		// trajectory — the feet are visibly sliding because the body
		// hasn't caught up to the input yet.
		// A committed action (a weapon tier with turnSpeedMultiplierActive = 0)
		// owns the player's facing for its duration — skip stick/look-driven
		// rotation so the swing commits to its starting heading. Default 1 on
		// every tier leaves this false, so normal weapons turn freely.
		bool facingLocked = _runner != null && _runner.LocksFacing;
		if (facingLocked)
		{
			// Facing held by the action — no rotation this tick.
		}
		else if (_skating || _skidding)
		{
			Vector3 lockHoriz = new(Velocity.X, 0f, Velocity.Z);
			if (lockHoriz.LengthSquared() > 0.001f)
			{
				Rotation = new Vector3(0, Mathf.Atan2(lockHoriz.X, lockHoriz.Z), 0);
			}
		}
		else if (CanLook() && _inputLook != Vector3.Zero)
		{
			Rotation = new Vector3(0, Mathf.Atan2(_inputLook.X, _inputLook.Z), 0);
		}
		else if (_inputMove != Vector3.Zero)
		{
			Rotation = new Vector3(0, Mathf.Atan2(_inputMove.X, _inputMove.Z), 0);
		}

		// Ranged aim assist runs after the stick-driven rotation so the yaw
		// cone is evaluated against the just-applied yaw, and so the gentle
		// yaw pull lands before _runner.Tick reads ActorForward to fire.
		UpdateAimAssist();

		_runner?.Tick();
		// Crescendo cues for the lantern's held heal spell — reads the freshly
		// ticked charge fraction to ramp the charge glow + building screen shake.
		UpdateLanternHealCharge();

		// Runner finished the interactive action this tick — clear the
		// player's "engaged with X" state so movement unlocks next frame and
		// the Interacting anim resumes. Also drop the highlight so the
		// player has to walk back into range to re-engage.
		if (_curInteractive != null && _runner != null && !_runner.IsBusy)
		{
			SetCurInteractive(null);
			_highlightInteractive = null;
			onHighlightChanged?.Invoke(null);
		}

		// Mounting completed this tick — the Board interactive's OpenInteractive
		// fired Mount() from inside _runner.Tick above. Bail before MoveAndSlide;
		// the deferred AttachToMount snaps the rider onto the seat and the
		// top-of-frame gate drives every subsequent frame.
		if (_mount != null)
		{
			return;
		}

		// Walking off a ledge is prevented geometrically: invisible barriers are
		// generated at every drop edge (LedgeBarrierMesher) and the player opts
		// into colliding with them while grounded, so MoveAndSlide does the
		// stopping and the sliding.
		UpdateLedgeBarrierMask();

		// Step up: lift the player before moving so they can clear small obstacles.
		// Uses MoveAndCollide so the lift stops at contact; raw teleport would clip
		// the head through low ceilings (e.g. cave interiors) and block
		// horizontal motion because MoveAndSlide then pushes back down.
		//
		// Only lift when the flat move is actually blocked — see IsFlatMoveBlocked.
		// Whether the lift was ALLOWED is judged after the move, by where it lands
		// (StepLiftLandsOnBlockingProp): what blocked the move says nothing about
		// what the lifted body ends up standing on.
		//
		// A swimmer gets the same lift, capped so the feet end no higher than the
		// waterline. Floating is not walking, but the bed of the shallows beside a
		// deep pool sits BELOW the surface the swimmer is already riding, so
		// reaching it is a step and not a climb — without this, leaving deep water
		// for the shallows next to it needed the dash-mantle. The cap is what keeps
		// it from becoming a free climb up any face the swimmer presses into: there
		// is no step-down while swimming to undo an unearned lift, so an unbounded
		// one would ratchet up a cliff a tick at a time. Hauling out ABOVE the
		// waterline stays the climb.
		Vector3 posBeforeStep = GlobalPosition;
		bool swimming = _waterState == EWaterState.Swimming;
		float stepUpLift = swimming
			? Mathf.Min(data.stepHeight, _waterSurfaceY - GlobalPosition.Y)
			: data.stepHeight;
		bool useStepUp = (_grounded || swimming) && stepUpLift > 0f && IsFlatMoveBlocked(dt);
		if (useStepUp)
		{
			// Only now that a lift is actually going to happen — this costs a ray.
			stepUpLift = ClampStepUpToHeadroom(stepUpLift, dt);
		}
		bool lifted = useStepUp && stepUpLift > 0f;
		if (lifted)
		{
			using var stepUpResult = MoveAndCollide(Vector3.Up * stepUpLift);
		}
		// Where the step-down measures its reach from: the height the lift
		// actually reached, which a ceiling may have cut short.
		float liftedY = GlobalPosition.Y;

		bool wasOnFloor = _grounded;
		// Captured before MoveAndSlide because the slide will zero Y on contact
		// and the grounding block below replaces Y outright with 0. This is
		// the speed we approached the ground at — drives the hard-vs-soft land
		// pick after the grounding logic resolves.
		float inboundFallSpeed = -Velocity.Y;
		Vector3 velocityBeforeMove = Velocity;
		MoveAndSlide();
		bool __retakeProp = lifted && StepLiftLandsOnBlockingProp(StepDownDistance(posBeforeStep, liftedY)); // TEMP
		bool __retakeSteep = lifted && !__retakeProp && StepLiftEndsOnSteepFace(StepDownDistance(posBeforeStep, liftedY), posBeforeStep.Y); // TEMP
		Vector3 __afterLiftedSlide = GlobalPosition; // TEMP
		bool retakeUnlifted = __retakeProp || __retakeSteep;
		if (retakeUnlifted)
		{
			// Take the tick again unlifted, so the body slides along the prop or
			// wall exactly as it would have if no lift had been tried.
			GlobalPosition = posBeforeStep;
			Velocity = velocityBeforeMove;
			MoveAndSlide();
			liftedY = posBeforeStep.Y;
		}
		else if (lifted && swimming)
		{
			KeepSwimLiftOnlyIfEarned(posBeforeStep, velocityBeforeMove, stepUpLift);
		}

		if (CVars.debugSlopes.Value)
		{
			UpdateSlopeDebug();
		}

		PushTouchedMobs();
		BrushTouchedPorousBodies(velocityBeforeMove);
		if (_dashTimeRemaining > 0f)
		{
			HandleDashWallCollisions();
		}

		// Step down: snap back to the ground after moving (see StepDownDistance).
		if (wasOnFloor && _waterState != EWaterState.Swimming)
		{
			float stepDownDistance = StepDownDistance(posBeforeStep, liftedY);
			// Where the probe sweep starts. The body is airborne here whenever
			// the step-up lifted it, so this is above the ground by construction
			// — which is what makes it a safe origin for the ray fallback below.
			float yBeforeProbe = GlobalPosition.Y;
			using KinematicCollision3D stepDownResult = MoveAndCollide(Vector3.Down * stepDownDistance);
			// Match the body's own floor classifier — same threshold MoveAndSlide
			// and IsOnFloor use, editor-tunable via FloorMaxAngle on the node.
			float floorDotMin = Mathf.Cos(FloorMaxAngle);
			bool foundFloor = stepDownResult != null && stepDownResult.GetNormal().Dot(Vector3.Up) >= floorDotMin;
			if (foundFloor)
			{
				FallTraceMark("stepdown-floor");
				_grounded = true;
			}
			else if (stepDownResult != null && liftedY > posBeforeStep.Y
				&& IsStepEdge(stepDownResult.GetPosition(), stepDownResult.GetNormal(), posBeforeStep.Y))
			{
				// A lifted body resting on the lip of a step: stay perched there, so
				// the next tick carries it onto the tread. Dropping it to the floor
				// below would leave it inside the riser.
				FallTraceMark("stepdown-edge");
				_grounded = true;
			}
			else if (stepDownResult != null)
			{
				// Hit a non-floor surface during step-down (mob capsule flank,
				// steep slope). The sweep tests the whole capsule, so it also
				// stops on a wall or prop merely GRAZED on the way down with the
				// floor still right below — re-probe along the body's axis
				// before giving up, since a face beside us cannot intercept
				// that. Floor, open air and a steep face are three different
				// situations and must not be collapsed into one refusal.
				EFloorProbe probe = ProbeFloorBelow(yBeforeProbe, stepDownDistance, out float probedFloorY, out _);
				if (probe == EFloorProbe.Floor)
				{
					FallTraceMark("stepdown-probe");
					GlobalPosition = new Vector3(
						GlobalPosition.X,
						probedFloorY,
						GlobalPosition.Z
					);
					_grounded = true;
				}
				else if (probe == EFloorProbe.Open)
				{
					// Nothing within reach below, so there is nothing to be inside
					// of: this is a walk-off, not a wedge, and it falls. Reverting
					// here is an invisible wall the player can neither see nor
					// escape, and a riverbank is where it bites — the probe masks
					// Solid, water is not solid, and the bed is metres out of range,
					// so every attempt to step off a bank into the water was handed
					// straight back. Stopping the player at an edge belongs to the
					// ledge barriers (LedgeBarrierMesher), and they deliberately
					// leave a bank unguarded because wading in is allowed.
					FallTraceMark("stepdown-open");
					if (CVars.debugMoveBlock.Value)
					{
						LogStepDownOutcome("open", stepDownResult, stepDownDistance);
					}
					StepDownWalkOff(posBeforeStep);
					if (CVars.debugSlopes.Value)
					{
						GD.Print($"[stepdown] open below, walking off at "
							+ $"({GlobalPosition.X:F2},{GlobalPosition.Y:F2},{GlobalPosition.Z:F2})");
					}
				}
				else if (IsBodyIntersecting())
				{
					// The body is inside geometry: the horizontal carry has put
					// it into the world, and pinning only its Y would leave it
					// there. Give the whole tick back — a one-tick stall is
					// recoverable, being put inside the world is not. Staying
					// grounded is deliberate too: going airborne here made the
					// land sound fire every other tick while running into a mob.
					FallTraceMark("stepdown-revert");
					if (CVars.debugMoveBlock.Value)
					{
						LogStepDownOutcome("revert", stepDownResult, stepDownDistance);
					}
					GlobalPosition = posBeforeStep;
					_grounded = true;
					if (CVars.debugSlopes.Value)
					{
						GD.Print($"[stepdown] body inside geometry, reverting at "
							+ $"({GlobalPosition.X:F2},{GlobalPosition.Y:F2},{GlobalPosition.Z:F2}) "
							+ $"dash={_dashTimeRemaining > 0f}");
					}
				}
				else
				{
					// A face below too steep to stand on, with the body clear of
					// it. That is a drop, not a wedge — slide off it and fall.
					// Reverting here was an invisible wall at every shoreline:
					// the bank steepens past FloorMaxAngle a step before the
					// water, so the sweep stopped finding floor while the ray
					// still found the bank.
					FallTraceMark("stepdown-steep");
					if (CVars.debugMoveBlock.Value)
					{
						LogStepDownOutcome("steep", stepDownResult, stepDownDistance);
					}
					StepDownWalkOff(posBeforeStep);
					if (CVars.debugSlopes.Value)
					{
						GD.Print($"[stepdown] steep face below, walking off at "
							+ $"({GlobalPosition.X:F2},{GlobalPosition.Y:F2},{GlobalPosition.Z:F2})");
					}
				}
			}
			else
			{
				// No collision at all — we walked off a ledge. The
				// step-down moved us the full stepHeight before stopping,
				// which is fine; gravity will continue the fall next tick.
				//
				// ...unless the body is INSIDE geometry, in which case an empty
				// sweep says nothing about the world — it is the sweep failing to
				// report from a penetrating pose, which is the very distinction
				// IsBodyIntersecting exists to draw. The hit path above already
				// makes it; without it here, a capsule the step-up lift pressed
				// into a doorway jamb was read as having walked off a ledge and
				// went airborne with the floor still under it.
				if (CVars.debugMoveBlock.Value)
				{
					LogStepDownOutcome("nohit", stepDownResult, stepDownDistance);
				}
				if (IsBodyIntersecting())
				{
					// Keep standing. The vertical sweep is handed back exactly as
					// a walk-off hands it back — so the lift does not accumulate —
					// but the horizontal carry stays, which is what it already did
					// here and is what keeps a doorway from turning sticky. The
					// dash is left alone too: it has not run out of floor.
					FallTraceMark("stepdown-wedged");
					StepDownRestoreY(posBeforeStep);
					_grounded = true;
				}
				else
				{
					FallTraceMark("stepdown-nohit");
					StepDownWalkOff(posBeforeStep);
				}
			}
		}
		else
		{
			_grounded = IsOnFloor();
		}

		if (_grounded)
		{
			Velocity = new Vector3(Velocity.X, 0, Velocity.Z);
		}

		// Swimming overrides grounding — player is floating
		if (_waterState == EWaterState.Swimming)
		{
			_grounded = false;
		}
		// Steep-slope sliding & skating. Order matters: detect slide contact
		// from the just-completed MoveAndSlide, then evaluate skating start /
		// exit based on (sliding, _grounded, velocity) so the Fx wiring below
		// sees the resolved state for this tick.
		// TEMP step trace
		if (CVars.debugMoveBlock.Value && _inputMove.LengthSquared() > 0.0001f)
		{
			System.Text.StringBuilder __sb = new();
			int __n = GetSlideCollisionCount();
			for (int __i = 0; __i < __n; __i++)
			{
				using KinematicCollision3D __c = GetSlideCollision(__i);
				Vector3 __cn = __c.GetNormal();
				__sb.Append($" n=({__cn.X:F2},{__cn.Y:F2},{__cn.Z:F2})@{DescribeCollider(__c.GetCollider())}");
			}
			Vector3 __d = GlobalPosition - posBeforeStep;
			GD.Print($"[step] {_world?.GameTimeMs} owner={_fallTraceOwner ?? "-"} wasG={(wasOnFloor ? 1 : 0)} g={(_grounded ? 1 : 0)}"
				+ $" lift={(lifted ? stepUpLift : 0f):F2} retake={(__retakeProp ? "prop" : __retakeSteep ? "steep" : "-")}"
				+ $" start=({posBeforeStep.X:F3},{posBeforeStep.Y:F3},{posBeforeStep.Z:F3}) d=({__d.X:F3},{__d.Y:F3},{__d.Z:F3})"
				+ $" liftedSlide=({__afterLiftedSlide.X - posBeforeStep.X:F3},{__afterLiftedSlide.Y - posBeforeStep.Y:F3},{__afterLiftedSlide.Z - posBeforeStep.Z:F3})"
				+ $" velIn=({velocityBeforeMove.X:F2},{velocityBeforeMove.Z:F2}) vel=({Velocity.X:F2},{Velocity.Y:F2},{Velocity.Z:F2}){__sb}");
		}
		FallTraceTick();
		UpdateSlideState();
		UpdateSkating(wasOnFloor, inboundFallSpeed);
		UpdateSlideLoop((_sliding || _skating || _skidding) && _waterState == EWaterState.None);
		// Ground transitions, and the landing one-shot that hangs off them.
		// Speed-gates a hard-land variant so stepping off small ledges plays the
		// soft sound and only meaningful drops get the dust-and-thud landHard.
		if (wasOnFloor && !_grounded)
		{
			// Left the ground this tick. posBeforeStep is the stance height,
			// captured before the step-up lift, so it is where the fall starts
			// from however far the lift raised us first.
			_airborneFromY = posBeforeStep.Y;
		}
		else if (!wasOnFloor && _grounded && _waterState == EWaterState.None
			&& _airborneFromY - GlobalPosition.Y >= data.landMinFallHeight)
		{
			// Regained it, having actually descended. The test is net DROP, not
			// inbound speed: the player has no jump, so every real airborne
			// episode ends lower than it began, while the step-up lift raises the
			// body and step-down returns it every single tick you brush a doorway
			// jamb — arriving at the floor with genuine downward speed having
			// fallen nowhere at all. Speed still picks the variant, which is the
			// one thing it does answer honestly.
			bool hardLand = inboundFallSpeed >= LandHardSpeedThreshold;
			PackedScene landScene = hardLand ? _landHardFx : _landFx;
			SpawnWorldEffect(landScene);
			if (hardLand)
			{
				_sneaking = false;
			}
		}

		// Stuck-in-crevice recovery. The voxel mesher can produce geometry
		// (e.g. a 1-voxel-wide vertical crevice) where the capsule pinches
		// against wall normals at the bottom and IsOnFloor never trips —
		// gravity keeps pulling into the same wedged contact and the player
		// is frozen airborne. The "still moving" test uses actual per-tick
		// displacement, not Velocity: MoveAndSlide's slide projection only
		// cancels velocity along the contact normal, and near-vertical wall
		// normals barely touch the Y axis, so Velocity.Y runs to a huge
		// terminal value even when the body isn't moving at all. Position
		// delta is the ground truth. Swimming has its own physics and
		// forces _grounded=false so it's excluded from the check.
		if (_waterState != EWaterState.Swimming)
		{
			if (_grounded)
			{
				_safeGroundedHistory[_safeGroundedHistoryWriteIdx] = GlobalPosition;
				_safeGroundedHistoryWriteIdx = (_safeGroundedHistoryWriteIdx + 1) % SafeGroundedHistorySize;
				_stuckCheckDeadlineMs = 0;
			}
			else
			{
				float vt = _world.SimData.playerStuckVelocityThreshold;
				float tickThreshold = vt * dt;
				float displacementSq = (GlobalPosition - _lastTickPosition).LengthSquared();
				if (displacementSq > tickThreshold * tickThreshold || _stuckCheckDeadlineMs == 0)
				{
					_stuckCheckDeadlineMs = _world.GameTimeMs
						+ (ulong)(_world.SimData.playerStuckTimeoutSeconds * 1000);
				}
				else if (_world.GameTimeMs >= _stuckCheckDeadlineMs)
				{
					// Oldest entry — the slot that's about to be overwritten next
					// is the one furthest back in time. Recovers to a position
					// ~SafeGroundedHistorySize ticks ago, well clear of the
					// edge tile that launched the player into the crevice.
					Vector3 safePos = _safeGroundedHistory[_safeGroundedHistoryWriteIdx];
					GlobalPosition = safePos;
					Velocity = Vector3.Zero;
					_grounded = true;
					_stuckCheckDeadlineMs = 0;
					// Flush the history to the recovery point — otherwise the
					// next stuck event could pull the player back to the same
					// pre-recovery edge tile that's still buffered.
					for (int i = 0; i < SafeGroundedHistorySize; i++)
					{
						_safeGroundedHistory[i] = safePos;
					}
					_safeGroundedHistoryWriteIdx = 0;
				}
			}
		}
		_lastTickPosition = GlobalPosition;

		UpdateVisibility();
		UpdateEyeDilation(dt);

		// Update highlight interactive
		UpdateHighlightInteractive(dt);

		UpdateAnimation();

		UpdateHeldItemVisual();
	}
	// What the downward floor probe found. Open and Steep are both "no floor
	// here", but they are not the same situation and the caller must not treat
	// them alike: Open proves there is nothing below to be inside of, while
	// Steep means geometry was found and the body may be against or within it.
	private enum EFloorProbe
	{
		Floor,
		Open,
		Steep,
	}

	// Ray probe for the floor under the body, used when the step-down SWEEP is
	// stopped by something that isn't a floor. The sweep tests the whole capsule,
	// so a wall or prop alongside it counts as a contact even when the motion is
	// parallel to that face; a ray down the body's axis only sees what is
	// actually underfoot. Cast from the pre-sweep height (the body is airborne
	// there whenever the step-up lifted it) down the same distance the sweep had.
	// Masks Solid, so ledge barriers can never answer as ground.
	private EFloorProbe ProbeFloorBelow(float fromY, float distance, out float floorY, out GodotObject floorCollider)
	{
		floorY = 0f;
		floorCollider = null;
		Vector3 from = new(GlobalPosition.X, fromY + FloorProbeLift, GlobalPosition.Z);
		Vector3 to = from + Vector3.Down * (distance + FloorProbeLift);
		using var query = PhysicsRayQueryParameters3D.Create(from, to, (uint)ECollisionLayer.Solid);
		PhysicsDirectSpaceState3D space = GetWorld3D().DirectSpaceState;
		Godot.Collections.Dictionary hit = space.IntersectRay(query);
		if (hit.Count == 0)
		{
			if (CVars.debugMoveBlock.Value)
			{
				LogOpenFloorProbe(space, query, from, to);
			}
			return EFloorProbe.Open;
		}
		if (hit["normal"].AsVector3().Dot(Vector3.Up) < Mathf.Cos(FloorMaxAngle))
		{
			return EFloorProbe.Steep;
		}
		floorY = hit["position"].AsVector3().Y;
		floorCollider = hit["collider"].As<GodotObject>();
		return EFloorProbe.Floor;
	}

	// An Open probe while the body overlaps something contradicts itself. The
	// retest with HitFromInside says whether the ray started inside a collider
	// and so never reported it.
	private void LogOpenFloorProbe(PhysicsDirectSpaceState3D space, PhysicsRayQueryParameters3D query,
		Vector3 from, Vector3 to)
	{
		query.HitFromInside = true;
		Godot.Collections.Dictionary inside = space.IntersectRay(query);
		query.HitFromInside = false;
		string insideDesc = inside.Count == 0
			? "<none>"
			: $"{DescribeCollider(inside["collider"].As<GodotObject>())} at {inside["position"].AsVector3()}";
		GD.Print($"[move_block] floor probe open from ({from.X:F2},{from.Y:F2},{from.Z:F2})"
			+ $" to y={to.Y:F2}; retest hitFromInside={insideDesc}");
	}

	// How far the step-down sweeps: stepHeight (matching the step-up at the start
	// of the tick) PLUS the slope-induced floor drop across this tick's horizontal
	// motion — on a downhill walk the floor at the new XZ has moved DOWN by
	// horizDist * tan(slope), and a pure stepHeight sweep misses it, leaving the
	// player floating one tick. tan(FloorMaxAngle) is the worst walkable drop.
	// PLUS whatever the slide itself climbed above liftedY: sliding into a steep
	// face rises along it, and a reach that ignores that falls short of the very
	// floor the tick started on — reading flat ground as a walk-off.
	private float StepDownDistance(Vector3 posBeforeStep, float liftedY)
	{
		Vector3 horizDelta = GlobalPosition - posBeforeStep;
		horizDelta.Y = 0f;
		float slideRise = Mathf.Max(0f, GlobalPosition.Y - liftedY);
		return data.stepHeight + slideRise + horizDelta.Length() * Mathf.Tan(FloorMaxAngle);
	}

	// A swimmer's lift has no step-down to undo it, so a lift that clears
	// nothing — pressing into a cliff face or a water wall — leaves the body
	// hoisted to its waterline, and buoyancy then drags it back: a visible pop on
	// every push. Keep the lift only when it got further along the intended
	// direction than the same tick taken unlifted.
	//
	// Measured against the unlifted re-run rather than a fixed fraction of the
	// intended motion, because sliding along a wall makes the same partial
	// progress lifted or not, and that must not count as the lift earning it.
	private void KeepSwimLiftOnlyIfEarned(Vector3 posBeforeStep, Vector3 velocityBeforeMove, float lift)
	{
		Vector3 dir = new(velocityBeforeMove.X, 0f, velocityBeforeMove.Z);
		if (dir.LengthSquared() < 0.0001f)
		{
			return;
		}
		dir = dir.Normalized();
		float liftedProgress = (GlobalPosition - posBeforeStep).Dot(dir);

		GlobalPosition = posBeforeStep;
		Velocity = velocityBeforeMove;
		MoveAndSlide();
		float unliftedProgress = (GlobalPosition - posBeforeStep).Dot(dir);
		if (liftedProgress > unliftedProgress + SwimLiftMinGain)
		{
			// The lift was a real step (the shallows' bed): take it again.
			// Re-run rather than restore, so the slide collisions read later
			// this tick are the lifted move's.
			GlobalPosition = posBeforeStep;
			Velocity = velocityBeforeMove;
			using var redo = MoveAndCollide(Vector3.Up * lift);
			MoveAndSlide();
		}
	}

	// How much further a lifted swim move must get than an unlifted one for the
	// lift to count, in metres. Above float noise from two slides along the
	// same wall, far below a real step's gain.
	private const float SwimLiftMinGain = 0.005f;

	// A prop the step-up lift must not put the player on. The lift is blind
	// geometry that hoists the body onto anything shorter than stepHeight, so a
	// prop opts in (PorousBody.steppable) and everything else is refused.
	private static bool IsBlockingProp(GodotObject collider)
	{
		return collider is PorousBody prop && !prop.steppable;
	}

	// Would the step-down after this lifted move leave the player on (or inside)
	// a blocking prop? A test-only copy of the step-down's own sweep, so it
	// predicts the real one rather than approximating it.
	//
	// A sweep that stops on the prop's FLANK is not a landing on terrain beside
	// it: the real step-down then re-probes along the body's axis, and when that
	// finds no floor it keeps the lifted horizontal carry and drops the body
	// back to stance height — inside the prop, from where depenetration pops it
	// out on top. So a flank hit is refused unless the axis finds real floor.
	private bool StepLiftLandsOnBlockingProp(float sweepDistance)
	{
		using KinematicCollision3D hit = MoveAndCollide(Vector3.Down * sweepDistance, testOnly: true);
		if (hit == null || !IsBlockingProp(hit.GetCollider()))
		{
			return false;
		}
		if (hit.GetNormal().Dot(Vector3.Up) >= Mathf.Cos(FloorMaxAngle))
		{
			return true;
		}
		EFloorProbe probe = ProbeFloorBelow(GlobalPosition.Y, sweepDistance, out _, out GodotObject floorCollider);
		return probe != EFloorProbe.Floor || IsBlockingProp(floorCollider);
	}

	// Would the step-down after this lifted move come to rest on a face too steep
	// to stand on? Then the lift carried the body over the fillet at the foot of
	// a wall, further in than it could reach unlifted, and keeping it puts the
	// body back at floor height inside that fillet: the step-down either reads
	// the face as a drop and walks off, or snaps down the body's axis to the
	// floor still beneath it — and the next tick creeps in again, until
	// depenetration throws the player back out. Either is a jitter for as long
	// as they push into the wall.
	//
	// A steep face below stance with no floor under it is a real drop (a
	// riverbank) and stays the step-down's to walk off; one merely grazed beside
	// a real tread is a step, as long as the body fits standing on that tread.
	private bool StepLiftEndsOnSteepFace(float sweepDistance, float stanceY)
	{
		using KinematicCollision3D hit = MoveAndCollide(Vector3.Down * sweepDistance, testOnly: true);
		if (hit == null)
		{
			return false;
		}
		Vector3 n = hit.GetNormal();
		if (n.Y <= 0f || n.Y >= Mathf.Cos(FloorMaxAngle))
		{
			return false;
		}
		if (IsStepEdge(hit.GetPosition(), n, stanceY))
		{
			return false;
		}
		if (ProbeFloorBelow(GlobalPosition.Y, sweepDistance, out float floorY, out _) == EFloorProbe.Floor)
		{
			Transform3D standing = GlobalTransform;
			// Lifted clear of the tread, so only the face can register.
			standing.Origin = new Vector3(standing.Origin.X, floorY + StepLiftFitTestLift, standing.Origin.Z);
			return TestMove(standing, Vector3.Zero, null, 0.001f, true);
		}
		float restY = GlobalPosition.Y + hit.GetTravel().Y;
		return restY > stanceY + StepLiftSteepRiseEpsilon;
	}

	// Is a steep contact the lip of a step rather than the face of a wall? The
	// capsule meeting a tread's edge reports the corner's normal, which reads as
	// steep, so the normal cannot tell them apart; what can is the tread itself —
	// walkable floor just past the contact, at its height, above stance. The foot
	// of a wall has no tread behind it, only more wall.
	private bool IsStepEdge(Vector3 contact, Vector3 normal, float stanceY)
	{
		Vector3 into = new(-normal.X, 0f, -normal.Z);
		if (into.LengthSquared() < 1e-6f)
		{
			return false;
		}
		into = into.Normalized();
		Vector3 from = contact + into * StepEdgeTreadReach + Vector3.Up * StepEdgeTreadRise;
		Vector3 to = from + Vector3.Down * (StepEdgeTreadRise * 2f);
		using var query = PhysicsRayQueryParameters3D.Create(from, to, (uint)ECollisionLayer.Solid);
		// From inside a wall a back face would answer, and with the wall's own
		// normal — never a tread.
		query.HitBackFaces = false;
		Godot.Collections.Dictionary hit = GetWorld3D().DirectSpaceState.IntersectRay(query);
		if (hit.Count == 0)
		{
			return false;
		}
		Vector3 treadNormal = hit["normal"].AsVector3();
		Vector3 tread = hit["position"].AsVector3();
		if (treadNormal.Dot(Vector3.Up) < Mathf.Cos(FloorMaxAngle) || tread.Y <= stanceY + StepLiftSteepRiseEpsilon)
		{
			return false;
		}
		// The prop rule holds here as on any other landing: a table's edge is a
		// step only to a prop that opted into being stood on.
		if (IsBlockingProp(hit["collider"].As<GodotObject>()))
		{
			return false;
		}
		// A tread under a lintel (a window sill, a crawlspace) is a step the body
		// cannot finish: taking it wedges the capsule between sill and lintel
		// until depenetration throws it back. Test where the body would stand —
		// its back edge on the lip — not just a ray, so a ceiling low over only
		// part of the tread still counts.
		float radius = _movementCollision?.Shape is CapsuleShape3D capsule ? capsule.Radius : 0f;
		Vector3 standAt = new(
			contact.X + into.X * (radius + StepEdgeStandInset),
			tread.Y + StepEdgeStandLift,
			contact.Z + into.Z * (radius + StepEdgeStandInset));
		return BodyFitsAt(standAt);
	}

	// Where the stand test puts the body on a step, in metres: its back edge this
	// far in from the lip, and its feet this far above the tread so the tread
	// itself does not register.
	private const float StepEdgeStandInset = 0.02f;
	private const float StepEdgeStandLift = 0.02f;

	// How far past a step's lip the tread probe looks, and how far above and
	// below the contact it searches, in metres. Small: the tread sits at the
	// lip's own height, and the probe must not reach a ledge further up a wall.
	private const float StepEdgeTreadReach = 0.05f;
	private const float StepEdgeTreadRise = 0.1f;

	// How far above the tread the fit test stands the body, in metres. Clears
	// the tread's own contact; far less than the fillet penetration one tick of
	// creep produces.
	private const float StepLiftFitTestLift = 0.02f;

	// How far above stance a steep-face rest must be to count as climbing it, in
	// metres. Above float noise from the sweep, far below any real step.
	private const float StepLiftSteepRiseEpsilon = 0.01f;

	// Resolve a step-down that found no floor as walking off an edge: keep the
	// horizontal carry, hand back the vertical sweep, and let gravity own the
	// rest. Shared by both no-floor outcomes so they cannot drift apart.
	// Hands back the vertical sweep and keeps the horizontal carry. Split out so
	// walking off an edge and holding ground while wedged cannot drift apart on
	// how they place the body — they differ only in what they conclude from it.
	private void StepDownRestoreY(Vector3 posBeforeStep)
	{
		GlobalPosition = new Vector3(
			GlobalPosition.X,
			posBeforeStep.Y,
			GlobalPosition.Z
		);
	}

	private void StepDownWalkOff(Vector3 posBeforeStep)
	{
		StepDownRestoreY(posBeforeStep);
		_grounded = false;
		// There is no way to ASK to leave the ground, so a dash that has just
		// run out of floor stops driving the body forward — gravity takes it
		// from here rather than the dash carrying it across the gap at full
		// speed.
		if (_dashTimeRemaining > 0f)
		{
			EndDash();
		}
	}


	// Gate for the per-tick step-up lift: is this tick's horizontal motion
	// obstructed at the UNLIFTED position? The lift exists only to climb
	// obstacles, so a tick with a clear path must not change the player's
	// vertical extent. Lifting unconditionally put the capsule at
	// stepHeight..stepHeight+capsuleHeight during MoveAndSlide, so walking into
	// any opening shorter than that sum bounced off the lintel — a 2m voxel gap
	// was impassable to a 1.5m capsule. MoveAndCollide caps the lift under a
	// ceiling directly overhead, but not one that is still ahead of us.
	//
	// TestMove is a query — it never moves the body, so there is no rewind and
	// nothing downstream (step-down, grounding, land sounds) has to change.
	// Reach floors at stepProbeReach: one tick of travel is shorter than the
	// recovery margin, and a wall has to be seen before we are flush against it.
	private bool IsFlatMoveBlocked(float dt)
	{
		Vector3 dir = new(Velocity.X, 0f, Velocity.Z);
		if (dir.LengthSquared() < 0.0001f)
		{
			return false;
		}
		float reach = Mathf.Max(dir.Length() * dt, data.stepProbeReach);
		Vector3 motion = dir.Normalized() * reach;
		bool blocked = TestMove(GlobalTransform, motion);
		if (blocked && CVars.debugMoveBlock.Value)
		{
			LogFlatMoveBlocker(motion);
		}
		return blocked;
	}

	// How often the move-block diagnostics may print, in sim milliseconds. They
	// fire from per-tick paths, so without this a single stuck second is 60
	// identical lines.
	private const ulong MoveBlockLogIntervalMs = 500;
	private ulong _moveBlockFlatLogMs;
	private ulong _moveBlockStepLogMs;

	// True at most every MoveBlockLogIntervalMs. Each diagnostic carries its own
	// stamp: they fire from different stages of the same tick, and sharing one
	// budget would let whichever ran first silence the other.
	private bool WantsMoveBlockLog(ref ulong lastMs)
	{
		ulong nowMs = _world?.GameTimeMs ?? 0;
		if (nowMs != 0 && nowMs - lastMs < MoveBlockLogIntervalMs)
		{
			return false;
		}
		lastMs = nowMs;
		return true;
	}

	private static string DescribeCollider(GodotObject collider)
	{
		if (collider == null)
		{
			return "<null>";
		}
		string name = collider is Node node ? node.Name.ToString() : collider.GetType().Name;
		uint layer = collider is CollisionObject3D body ? body.CollisionLayer : 0u;
		return $"{name} [{collider.GetType().Name}] layer=0x{layer:X}";
	}

	// Names what is stopping the flat move, from inside the real per-tick test.
	// An invisible stop is otherwise indistinguishable between a ledge barrier,
	// terrain and a prop — and the barrier-excluded retest answers which in one
	// line rather than a bisect.
	private void LogFlatMoveBlocker(Vector3 motion)
	{
		if (!WantsMoveBlockLog(ref _moveBlockFlatLogMs))
		{
			return;
		}
		using var hit = new KinematicCollision3D();
		if (!TestMove(GlobalTransform, motion, hit))
		{
			return;
		}
		Vector3 n = hit.GetNormal();
		Vector3 pos = hit.GetPosition();
		uint bit = (uint)ECollisionLayer.FeltOnly;
		uint saved = CollisionMask;
		CollisionMask = saved & ~bit;
		bool withoutBarriers = TestMove(GlobalTransform, motion);
		CollisionMask = saved;
		GD.Print($"[move_block] flat move blocked by {DescribeCollider(hit.GetCollider())}"
			+ $" normal=({n.X:F2},{n.Y:F2},{n.Z:F2}) at ({pos.X:F2},{pos.Y:F2},{pos.Z:F2})"
			+ $" barrierMasked={(saved & bit) != 0} blockedWithoutBarriers={withoutBarriers}");
	}

	// Reports how the step-down resolved, with the geometry each stage actually
	// saw. Both no-floor outcomes end movement, so which one fired — and what
	// the sweep hit on the way — is the whole diagnosis.
	private void LogStepDownOutcome(string branch, KinematicCollision3D sweep, float probeDistance)
	{
		if (!WantsMoveBlockLog(ref _moveBlockStepLogMs))
		{
			return;
		}
		string sweepDesc = "<none>";
		if (sweep != null)
		{
			Vector3 sn = sweep.GetNormal();
			sweepDesc = $"{DescribeCollider(sweep.GetCollider())} normal=({sn.X:F2},{sn.Y:F2},{sn.Z:F2})";
		}
		GD.Print($"[move_block] stepdown={branch} at "
			+ $"({GlobalPosition.X:F2},{GlobalPosition.Y:F2},{GlobalPosition.Z:F2})"
			+ $" probeDist={probeDistance:F2} sweep={sweepDesc}"
			+ $" intersecting={IsBodyIntersecting()}");
	}

	// Is the body overlapping world geometry right now? Zero-motion sweep with
	// recovery reported as a collision, which is the only direct answer — a
	// downward probe cannot tell "nothing below" from "already inside
	// something", and that is exactly the distinction the revert needs.
	private bool IsBodyIntersecting()
	{
		using KinematicCollision3D overlap = MoveAndCollide(
			Vector3.Zero, testOnly: true, safeMargin: 0.001f, recoveryAsCollision: true);
		return overlap != null;
	}

	// Trims the step-up lift to the ceiling clearance available ONE TICK AHEAD,
	// which is the half MoveAndCollide cannot cover: it caps the lift under a
	// ceiling directly overhead, but a doorway's lintel is ahead of the body, not
	// above it, at the moment the lift is taken.
	//
	// The capsule spans GlobalPosition.Y .. +1.5, so a full stepHeight lift puts
	// its crown at 2.0 — exactly the height of a 2-voxel opening, with nothing
	// spare. Taking it at the threshold left the crown inside the lintel as soon
	// as MoveAndSlide carried the body forward, and a body wedged between lintel
	// and floor with no margin depenetrates whichever way the solver picks —
	// sometimes DOWN, dropping the player through the floor. Authoring the
	// opening 3m tall hid it by giving the lift somewhere to go; this is why 2m
	// could not work.
	//
	// A ray, not a shape sweep: the origin is the air the body is about to move
	// into (the doorway itself), never the wall beside it, and a lintel spans the
	// whole opening — so a single crown ray meets it. The player sits on the
	// Player layer and the query masks Solid, so it cannot self-hit.
	private float ClampStepUpToHeadroom(float lift, float dt)
	{
		Vector3 dir = new(Velocity.X, 0f, Velocity.Z);
		if (dir.LengthSquared() < 0.0001f || _movementCollision?.Shape is not CapsuleShape3D)
		{
			return lift;
		}
		float crown = CrownHeight();
		float reach = Mathf.Max(dir.Length() * dt, data.stepProbeReach);
		Vector3 from = GlobalPosition + dir.Normalized() * reach + Vector3.Up * crown;
		Vector3 to = from + Vector3.Up * (lift + data.stepUpCeilingClearance);
		using var query = PhysicsRayQueryParameters3D.Create(from, to, (uint)ECollisionLayer.Solid);
		Godot.Collections.Dictionary hit = GetWorld3D().DirectSpaceState.IntersectRay(query);
		if (hit.Count == 0)
		{
			return lift;
		}
		float ceilingY = ((Vector3)hit["position"]).Y;
		return Mathf.Max(0f, ceilingY - data.stepUpCeilingClearance - from.Y);
	}

	bool TryGetWeaponState(EInventorySlot slot, out WeaponState weapon)
	{
		weapon = _inventory?.GetWeapon(slot);
		return weapon != null;
	}





}
