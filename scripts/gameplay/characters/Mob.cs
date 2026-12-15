using System;
using System.Collections.Generic;
using Godot;

[GlobalClass]
public partial class Mob : RigidBody3D, IWorldEntity, IActionActor, IInteractive, IAimTarget, ISyncsSimState, IHideable
{
    [Export] private CollisionShape3D _collisionShape;
    // Live map/minimap marker child (talkable NPCs only — authored into the
    // NPC's scene with its icon + tint). Null on mob scenes that aren't NPCs.
    [Export] private LiveMapMarker _liveMapMarker;
    // The mob's 3D skinned-model animator. Wired in every mob .tscn; _Ready
    // activates it as the live visual and subscribes its footstep hooks.
    [Export] private ModelAnimator _modelAnimator;
    [Export] private Node3D _mesh;
    // Wrapper holding the model mesh AND the HudAnchor as siblings; this is the
    // node frozen for the memory silhouette so the HUD anchor rides the freeze
    // while _mesh.Visible can still toggle independently. Optional — species
    // without a freezing model (e.g. the fairy orb) leave it null and the pin
    // falls back to _mesh, preserving the live-tracking HUD.
    [Export] private Node3D _visuals;
    // Optional in-hand prop renderer (hand-bone sockets). Only the held-torch
    // channel is used for mobs; null on species that never carry a held prop.
    [Export] private HeldItemVisual _heldVisual;
    [Export] private HurtBox _hurtBox;
    [Export] public Node3D hudAnchor;
    [Export] public PackedScene hudScene;
    // Per-species authored interaction verbs (e.g. species-specific Trade,
    // Inspect). Talk and GiveItem are NOT authored here — they auto-inject
    // from SimData for any mob whose SimState carries a Conversation; see
    // GetActions below. Empty on mobs that aren't interactable and don't
    // talk — the InteractiveBox on the mob's .tscn shouldn't be wired in
    // that case so the player never highlights them.
    [Export] private Godot.Collections.Array<InteractiveAction> _interactiveActions = new();

    [ExportGroup("FX")]
    // One-shot death cue (the death splat). Blood is not here — it is the
    // creature's MobData.blood, spilled per hit including the killing one.
    [Export] private PackedScene _deathFx;
    // One-shot burst played the moment this mob enters the world (OnSpawned).
    // World-parented so it stays put as the mob moves off. Null on species that
    // shouldn't announce their arrival.
    [Export] private PackedScene _spawnFx;
    // One-shot splash on the alive→in-water transition (voxel-detected).
    [Export] private PackedScene _waterEnterSplashFx;
    // Continuous loop scenes (see Fx._loop). Parented to the mob
    // so they track the body; held alive while in the matching state and
    // Stop()'d when leaving.
    [Export] private PackedScene _waterMovementLoopFx;
    [Export] private PackedScene _foliageMovementLoopFx;
    // Burrow lifecycle effects. Loop runs while the mob is mid-descent
    // (`burrowing` flag); complete fires on the burrowing→burrowed transition;
    // emerge fires when the mob leaves either burrow state and re-surfaces.
    [Export] private PackedScene _burrowLoopFx;
    [Export] private PackedScene _burrowCompleteFx;
    [Export] private PackedScene _burrowEmergeFx;
    // Dirt-mound prop shown at the surface while the mob is fully burrowed.
    // Parented to the mob (not the world) so it tracks the mob and is freed
    // automatically the moment the mob emerges, dies, or despawns.
    [Export] private PackedScene _burrowMoundScene;
    // Per-anim-state loops. Driven by the loopAnim picked in UpdateAnimation —
    // exactly one (or none) is active at a time, swapped on state change.
    // Authored per-species so each mob can have its own breathing / footstep
    // signature.
    [Export] private PackedScene _idleLoopFx;
    [Export] private PackedScene _runLoopFx;
    [Export] private PackedScene _swimIdleLoopFx;
    // Per-species voice bank — the hurt / death / yell clips that ride on top
    // of the shared blood / death-splat / yell-particle effects. Same VoiceData
    // resource the player uses (the player keys a per-gender map; a mob has one
    // bank per species). Any slot may be null — the asset library doesn't
    // always include a hurt VO for every species, and not every species yells.
    // pitchShift on the bank re-voices shared clips per species / villager.
    [Export] private VoiceData _voice;
    // Per-vocalization one-shot effect, played when a behavior emits an
    // AIOutput.vocalization intent (growl / snarl / bark / whimper). Authored in
    // each mob .tscn; missing keys silently emit nothing. This is the seam that
    // keeps the behavior layer free of client content — behaviors name the
    // vocalization, this map turns it into sound/anim.
    [Export] private Godot.Collections.Dictionary<EVocalization, PackedScene> _vocalizationEffects;
    // One-shot dust/scuff spawned at the mob's feet when it dodge-dashes (see
    // BehaviorDodge / AIOutput.dash). World-parented so it stays put as the mob
    // slides away. Null on species that never dodge.
    [Export] private PackedScene _dashFx;
    // Armor lifecycle one-shots. See Player for the lifecycle: depleted on
    // the hit that drains the bar to zero; rechargeStart when the post-hit
    // delay elapses; recoverStart when the recharge follows a full depletion.
    [Export] private PackedScene _armorDepletedFx;
    [Export] private PackedScene _armorRechargeStartFx;
    [Export] private PackedScene _armorRecoverStartFx;

    [ExportGroup("Footsteps & Footprints")]
    // Per-ground-type one-shot effect played at the mob's feet on each
    // footfall. Authored in each mob .tscn; missing keys silently emit
    // nothing.
    [Export] private Godot.Collections.Dictionary<EGroundType, PackedScene> _footstepEffects;
    // Radial ripple strength pushed into the shared water-ripple buffer on a
    // puddle footfall (rendered by voxel_clip's puddle pass), mirroring the
    // player's puddle footstep ripple.
    [Export(PropertyHint.Range, "0,1,0.01")] private float _puddleFootstepRippleStrength = 0.25f;
    // Moving-wake water ripples while wading/swimming. Stride is the distance
    // moved between emitted ripples (smaller = more frequent); strength marks
    // "footstep, not a boulder" (voxel_water amplifies via water_ripple_tilt).
    [Export(PropertyHint.Range, "0.25,5,0.05")] private float _waterRippleStride = 0.5f;
    [Export(PropertyHint.Range, "0,1,0.01")] private float _waterRippleStrength = 0.8f;
    // Minimum horizontal speed² to count as "moving" for loop-FX gating
    // (water swim loop, tall-grass rustle). Footstep cadence itself is
    // frame-driven and ignores this.
    [Export] private float _movingMinSpeedSq = 0.25f;
    // Per-mob footprint texture projected onto the ground on each footfall.
    // Batched by GroundMarkScatter into one MultiMesh per texture; the shared
    // material, per-ground tints, and mob-print discovery gate live on SimData.
    [Export] private Texture2D _footprintTexture;
    // World-space size (meters) of the projected footprint decal — X is the
    // print's width (perpendicular to facing), Y is its length (along facing).
    [Export] private Vector2 _footprintSize = new(0.3f, 0.4f);

    // Seconds to lerp visibility/silhouette toward their target. 0.1s is
    // short enough that transitions read as "now" rather than a slow fade
    // (this is an awareness cue, not a visual flourish) while still giving
    // the dither pattern a chance to resolve rather than popping.
    private const float VisibilityFadeTime = 0.3f;

    // Bounds on move-cycle playback when terrain retimes the stride (foliage drag
    // + the ground block's speed multiplier). The floor keeps a heavily slowed
    // step animating — and firing footsteps — fast enough to read as a slow
    // trudge rather than a freeze; the ceiling stops a hastened surface from
    // spinning the legs into a silly blur.
    private const float MinMoveAnimSpeed = 0.5f;
    private const float MaxMoveAnimSpeed = 1.5f;

    // Height (base/mesh-local units) of the elite crown above the mob's HUD
    // anchor (≈ head top). Parented under the elite-scaled mesh, so this rides
    // the 25% bump into world space and the halo floats just over the head.
    private const float CrownHeadMargin = 0.4f;

    public float discoveryProgress
    {
        get
        {
            MobData md = mobData;
            if (md == null)
            {
                return 0f;
            }
            float span = Mathf.Max(0.0001f, md.discoveredThreshold - md.detectedThreshold);
            return Mathf.Clamp((_simState.PlayerPerception - md.detectedThreshold) / span, 0f, 1f);
        }
    }

    // Canonical sim state lives in MobSimState. The Mob node is a view; these
    // properties forward through so call sites and animations stay terse.
    public bool alive { get => _simState.Alive; set => _simState.Alive = value; }
    // Live cap — the drainable, persisted base (_simState.MaxHealth, shrunk by
    // DrainMaxHealth's withering mechanic) plus any MaxHealth stat modifier from
    // active status effects, so a buff applied mid-life raises the cap and HUD
    // bar immediately. The per-frame clamp in Tick pulls current health down
    // when the buff expires and this shrinks.
    public float maxHealth => (_simState.MaxHealth + ComposeStat(EStat.MaxHealth)) * LevelMultiplier;
    public float health { get => _simState.Health; set => _simState.Health = value; }
    // Sim-clock (GameTimeMs) of the most recent damaging hit. Transient runtime
    // state — behaviors read it to react to being attacked (BehaviorRetreat
    // skips its stare and bolts; HurtWhileTargetSafeCondition routes an
    // idle/wandering mob into Retreat when sniped from a safety zone).
    public ulong LastDamagedMs { get; private set; }
    // Live cap — base armor plus any MaxArmor stat modifier from active status
    // effects (e.g. Stoneskin), so a buff applied mid-life raises the recharge
    // ceiling and the HUD bar immediately. TickArmor clamps current armor down
    // when the buff expires and this shrinks.
    public float maxArmor => ((mobData?.maxArmor ?? 0f) + (IsElite ? (mobData?.eliteMaxArmor ?? 0f) : 0f) + ComposeStat(EStat.MaxArmor)) * LevelMultiplier;
    // Difficulty tier stamped at spawn (MobSimState.Level). Drives LevelMultiplier
    // below, the per-level offense/defense scaling (OutgoingLevelScale /
    // IncomingLevelResist), and the HUD level pips (Level+1 of them). Immutable
    // after spawn.
    public int Level => _simState?.Level ?? 0;
    // The flat multiplier a mob's level applies to its health and armor POOLS —
    // the mob's ONLY level-defense (there is no per-hit resist; see
    // IncomingLevelResist). Folded into the maxHealth/maxArmor caps so current
    // vitals fill to the scaled max at spawn. Outgoing DAMAGE routes through the
    // shared SimData curve (OutgoingLevelScale) so mob and player leveling stay in
    // lockstep. Base (Level 0) mobs get 1. Sourced from the one levelScalePerLevel
    // knob (default √2), matching the spawn-time bake in MobSimState.
    public float LevelMultiplier => _world?.SimData?.LevelPoolMultiplier(Level) ?? PoolLevelMultiplier(1.5f, Level);

    // Static fallback for contexts without a live SimData (a bare spawn before the
    // world's SimData is reachable). `scalePerLevel` is levelScalePerLevel; callers
    // that have SimData should prefer SimData.LevelPoolMultiplier.
    public static float PoolLevelMultiplier(float scalePerLevel, int level) => level <= 0 ? 1f : Mathf.Pow(scalePerLevel, level);
    public float armor { get => _simState.Armor; set => _simState.Armor = value; }
    // Elite marker, authored on the spawning MobSpawnEntry. Drives the crown,
    // shared elite buff, and crown-trophy loot; the signature effect rides
    // StatusEffects and the HUD icon rides Badge. Immutable after spawn.
    public bool IsElite => _simState?.Elite ?? false;
    // HUD badge icon authored on the spawn's EliteData (null = none), read
    // once by MobHUD at init.
    public Texture2D Badge => _simState?.Badge;

    // Runtime WeaponState per WeaponData this mob attacks with (claw, battle cry,
    // bite, ...). Created lazily by GetWeapon the first time BehaviorAttack swings
    // that weapon, then set as the attack action's primaryItem so the item-side
    // damage + weapon-mod path (chain lightning, pierce, on-hit enchants) fires
    // for mobs exactly as it does for the player. The weapons are authored next to
    // the mob's data resource and referenced from the brain's AttackBehaviorData.
    private readonly Dictionary<WeaponData, WeaponState> _weapons = new();
    // Elite signature weapon-mod (or null) applied to every weapon this mob wields.
    // Captured at spawn (Initialize) before any WeaponState exists, then composed
    // onto each as GetWeapon creates it.
    private StatusEffectData _eliteWeaponMod;

    // Resolve — creating + caching on first use — the runtime WeaponState backing
    // one of this mob's authored weapons. Null WeaponData yields null. A pending
    // elite weapon-mod is composed onto the state on creation so its on-attack
    // payload (e.g. Lightning) rides the mob's attacks.
    public WeaponState GetWeapon(WeaponData data)
    {
        if (data == null)
        {
            return null;
        }
        if (!_weapons.TryGetValue(data, out WeaponState state))
        {
            state = (WeaponState)data.CreateState();
            if (_eliteWeaponMod != null)
            {
                state.statusEffects.AddWeaponMod(_eliteWeaponMod, EWeaponModScope.AllAttacks, 0);
            }
            _weapons[data] = state;
        }
        return state;
    }
    // True when at least one active status effect flags `incapacitates`.
    // Drives AI suppression and the no-yell-while-CC'd path. Dizzy authors
    // the flag; future Frozen / Knocked-Down would too without touching Mob.
    public bool incapacitated => _statusEffects?.Incapacitated ?? false;

    // Composite crit-vulnerability in [0, 1] from active status effects.
    // Folded into the crit decision against HitInfo.critRoll. Dizzy authors
    // vulnerable=1 so a dizzied mob always crits on a triggered hit.
    public float vulnerable => _statusEffects?.Vulnerable ?? 0f;
    public EPlayerPerceptionState playerPerceptionState { get => _simState.DiscoveryState; set => _simState.DiscoveryState = value; }
    // Sim-side test for "the player currently sees this mob": discovered with
    // unexpired perception memory. A gameplay rule, not a render-fade check —
    // safe to gate world-state decisions (e.g. despawning a mob only while it is
    // out of the player's sight).
    public bool IsPerceivedByPlayer => _simState.DiscoveryState == EPlayerPerceptionState.Discovered
        && _simState.MemoryTimeMs > _world.GameTimeMs;
    // A dangerous mob on a team hostile to the player and still alive — the base
    // filter for "could this thing hurt the player." Whether it actually gates an
    // interaction is decided per-object by the danger scan (Sim.FindDanger),
    // which adds proximity, line-of-sight, and engagement (see IsEngaging).
    public bool IsDangerousHostile => alive && mobData != null && mobData.dangerous
        && !Teams.AreAllied(ActorTeam, ETeam.Player);
    // Composed behavior stance from the last AI tick (authored base + runtime
    // bits). See EBehaviorFlags.
    public EBehaviorFlags CurrentBehaviorFlags => _simState?.CurrentBehaviorFlags ?? EBehaviorFlags.None;
    // True when the mob's current behavior is an engaged/pursuing posture (Attack,
    // Investigate, Wary, …) as opposed to fleeing or idle. Deliberately behavior-
    // driven, not perception-driven: a mob hunting the player behind cover still
    // counts; one you merely glimpsed once and that never reacted does not. This
    // replaces the old triggered/memory-latch danger test, which flagged a
    // long-remembered stationary mob as a threat from across the map.
    public bool IsEngaging => (CurrentBehaviorFlags & EBehaviorFlags.Engaging) != 0;
    // Circumstances this mob required to spawn (see ESpawnConditions). Read by
    // Sim.CleanupOffConditionMobs to despawn a mob whose conditions have
    // lapsed once the player is far and unaware. None = unconditional, never
    // cleaned up on this account.
    public ESpawnConditions spawnConditions => _simState.SpawnConditions;
    public MobData mobData => _simState.MobData;
    // Grounding-shadow blob strength for GroundShadowScatter. A contact shadow
    // belongs to a physically-present, actively-seen body — so gate it on the
    // mobShadows CVar, the discovery fade-in (_visibility), AND the inverse of the
    // memory-silhouette ramp (1 - _silhouette). As a mob leaves line of sight and
    // converts to a pinned "last seen here" silhouette the blob fades out with it,
    // rather than lingering as a shadow on the ground near the player (the top-down
    // stain projector covers a radius around the player regardless of camera facing,
    // so a pinned silhouette can leave the frame while its blob stays on visible
    // ground). Zero when MobData.groundShadowRadius is 0.
    public float GroundShadowAlpha => CVars.debugMobShadows.Value ? _visibility * (1f - _silhouette) : 0f;
    // The persistent sim state backing this mob. Exposed so Sim's companion
    // chunk-unload rescue can re-file the state under a new chunk (see
    // Sim.RescueCompanion / WorldState.MoveEntityToChunk).
    public MobSimState SimState => _simState;

    // MobSpawnEntry.invulnerable: no damage, and never a threat target.
    public bool IsInvulnerable => _simState?.Invulnerable ?? false;
    // Per-instance language override (set by WorldGen / world files) takes
    // precedence over MobData.language. Mirrors SpeakDialogue's resolution
    // order so dialogue and any other UI surface (merchant screen, etc.)
    // agree on which language to scramble against.
    public LanguageData SpokenLanguage => _simState?.Language ?? mobData?.language;
    // Resting behavior the mob starts in and returns to when the current one
    // completes. Instance override (InitialBehavior) wins, then the per-species
    // MobData.defaultBehavior, then the brain's idleBehavior — each falling through
    // when empty. InitBehaviors seeds the same value so start and return-to agree.
    public StringName defaultBehavior
    {
        get
        {
            if (!IsEmptyName(_simState?.InitialBehavior)) { return _simState.InitialBehavior; }
            if (!IsEmptyName(mobData?.defaultBehavior)) { return mobData.defaultBehavior; }
            return Brain?.idleBehavior;
        }
    }

    // The species' brain where it overrides one, else the mob's.
    public BrainData Brain => SpeciesData.BrainFor(_simState?.Species, mobData);

    // The species' team where it overrides one, else the mob's. Before taming.
    public ETeam BaseTeam => SpeciesData.TeamFor(_simState?.Species, mobData);

    private static bool IsEmptyName(StringName n) => n == null || n.ToString().Length == 0;
    // True when this mob is the player's companion/pet (drives the follow/stay
    // brain and World companion tracking). Companion-ness IS being tamed: a mob
    // becomes a companion the moment its loyalty crosses MobData.tameLoyalty
    // (or it spawns pre-tamed, like the starter pet). See Tame / ActorTeam.
    public bool IsCompanion => _simState != null && _simState.Tamed;
    // Exempt from player perception: always drawn, never faded to a memory
    // silhouette. The player's own companion or summon — not merely an ally
    // (see MobData.alwaysKnownToPlayer).
    public bool IsKnownToPlayer => IsCompanion || (mobData?.alwaysKnownToPlayer ?? false);

    // Party-member template for a recruitable NPC (null = not recruitable). When
    // set, a RecruitToPartyAction in this mob's conversation hands the mob to
    // GameClient.RecruitToParty, which clones the template into the roster and
    // despawns this mob. See MobSimState.RecruitTemplate.
    public PlayerState RecruitTemplate => _simState?.RecruitTemplate;
    // Companion follow/stay command state, read by the companion brain's
    // transition conditions. Backed by sim state so it persists across
    // streaming. Toggled by the player's command input.
    public bool StayCommanded
    {
        get => _simState != null && _simState.StayCommanded;
        set { if (_simState != null) { _simState.StayCommanded = value; } }
    }
    public void ToggleStayCommand()
    {
        StayCommanded = !StayCommanded;
    }
    // Per-instance merchant stock — the MerchantScreen reads this to
    // populate its shop side, filtering out secret entries. Null on mobs
    // that were never seeded with stock (any non-merchant mob).
    public List<MobInventoryItem> Inventory => _simState?.Inventory;
    public Vector3 weaponPosition => GlobalPosition;
    public Vector3 spawnPosition => _simState.SpawnPosition;
    public float spawnRotationY => _simState.SpawnRotationY;
    public InvestigateState? investigation { get => _simState.Investigation; set => _simState.Investigation = value; }
    public bool yelled { get => _simState.Yelled; set => _simState.Yelled = value; }
    // True when any perception slot has latched the combat-alert (triggered)
    // state — i.e. this mob is actively engaged with a target. Read by
    // companion threat acquisition (ThreatScan) so a dog only attacks enemies
    // that are in combat, not ones idling unaware.
    public bool IsTriggered
    {
        get
        {
            PerceptionState[] targets = _simState?.PerceptionTargets;
            if (targets == null)
            {
                return false;
            }
            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i].triggered)
                {
                    return true;
                }
            }
            return false;
        }
    }

    // ---- Cross-faction threat awareness (see ThreatScan) ----
    // Accumulated by MobAI.AccumulateThreatPerception against the nearest enemy
    // mob; read by the companion brain's tier conditions and BehaviorWary /
    // BehaviorDogAttack so the wary/attack response and the target agree.
    public Mob ThreatTarget
    {
        get
        {
            // Null out a dead / freed target so behaviors never swing at or stare
            // down a corpse in the window between a kill (60Hz) and the next
            // perception tick (~10Hz) clearing the slot. See AccumulateThreatPerception.
            Mob t = _simState?.ThreatPerception.target as Mob;
            return (t != null && GodotObject.IsInstanceValid(t) && t.alive) ? t : null;
        }
    }
    // Perception has crossed the lower "wary" tier (but not necessarily Alert).
    public bool ThreatWary => mobData != null && _simState != null
        && _simState.ThreatPerception.perception >= mobData.perceptionThresholdWary;
    // Perception has latched the full alert/combat tier (>= perceptionThresholdAlert).
    public bool ThreatTriggered => _simState != null && _simState.ThreatPerception.triggered;
    public bool ThreatCanSee => _simState != null && _simState.ThreatPerception.canSee;
    public Vector3 ThreatLastKnownPosition => _simState?.ThreatPerception.lastKnownPosition ?? GlobalPosition;

    // ---- Aggro (per-enemy threat priority, MobSimState.Aggro) ----
    // Damage-driven, decoupled from perception: who has hurt this mob (or its
    // master) most. Added from Mob.Damage and the player→companion relay,
    // decayed each perception tick, and read by target selection.
    public void AddAggro(Node3D source, float amount) => _simState?.Aggro.Add(source, amount);
    public float GetAggro(Node3D target) => _simState?.Aggro.Get(target) ?? 0f;

    public bool burrowed { get => _simState.Burrowed; set => _simState.Burrowed = value; }
    public bool burrowing { get => _simState.Burrowing; set => _simState.Burrowing = value; }
    // A mob can only dig into solid ground beneath it — not while swimming
    // and not mid-fall. Gates both the AI transition into the burrow behavior
    // (CanBurrowAndOutOfRangeCondition) and the per-frame descent start in
    // _PhysicsProcess, so a mob fleeing across water or off a ledge keeps
    // running instead of freezing into a do-nothing burrow pose.
    public bool CanBurrowNow => !_swimming && !IsInWater()
        && LinearVelocity.Y > -mobData.fallEnterSpeed;
    // Shared "is this a valid target for `weapon` right now" predicate used by
    // both the aiming reticle's mob-lock styling and the ranged auto-aim, so
    // the visual telegraph and the assist always agree. Hidden / Detected
    // mobs aren't yet "real" to the player's awareness so neither path should
    // acknowledge them; direct hits remain possible because the actual
    // hitscan/projectile code doesn't gate on this. Player-side mobs (a tamed
    // companion's effective team is Friendly) are excluded — a normal swing
    // can't hurt them, so the assist must not pull toward them. Takes the
    // weapon so future weapon-specific targeting rules (e.g. a weapon that can
    // lock burrowed prey) can land here without churn at the call sites.
    public bool CanTarget(WeaponData weapon)
    {
        return alive && !burrowed
            && playerPerceptionState == EPlayerPerceptionState.Discovered
            && !Teams.AreAllied(ActorTeam, ETeam.Player);
    }
    public float skyBrightness => _simState.SkyBrightness;
    public float sunExposure => _simState.SunExposure;
    public float ambientLight => _simState.AmbientLight;
    public ulong burrowTimeMs { get => _simState.BurrowTimeMs; set => _simState.BurrowTimeMs = value; }
    public bool playerCanSee => _world.GameTimeMs < _simState.VisibleTimeMs;
    // Perception/triggered forward through the first perception slot (the player
    // in singleplayer). Multi-target logic operates directly on PerceptionTargets
    // in TickAI; these accessors exist for the HUD and inline Mob logic that only
    // cares about the primary target.
    public float perception
    {
        get => _simState.PerceptionTargets[0].perception;
        set => _simState.PerceptionTargets[0].perception = value;
    }
    public bool triggered
    {
        get => _simState.PerceptionTargets[0].triggered;
        set => _simState.PerceptionTargets[0].triggered = value;
    }
    // Whether this mob currently has line-of-sight to the player on its own
    // perception slot (mob→player). Distinct from playerCanSee, which is the
    // player→mob direction. Diagnostics-only accessor (debug_danger).
    public bool CanSeePlayer => _simState.PerceptionTargets[0].canSee;

    // Per-mob per-frame perception breakdowns for the debug HUD overlay.
    // Written each perception tick from UpdatePerception; consumed by
    // MobHUD when CVars.debugPlayerPerception / debugMobPerception is set.
    public PerceptionDebug playerToMobDebug;
    public PerceptionDebug mobToPlayerDebug;

    // Alias for _modelAnimator, bound in _Ready. The EAnimation state machine
    // drives animation through this.
    private ModelAnimator _animator;

    private MobSimState _simState;
    Sim _world;
    public Sim Sim => _world;

    // Navigation controller — owns this mob's pathfinding/steering intent.
    // Behaviors call _navigator.Goto/Wander/Stop; the navigator writes
    // output.pathTarget at the bottom of TickAI. Lazily created the first
    // time TickAI runs after Initialize so it's available before the first
    // Behavior.Run call (mobData and Sim are required for construction).
    private MobNavigator _navigator;
    public MobNavigator Navigator => _navigator;

    // debug_mob_behavior readout, written only while that cvar is on: what this
    // tick's AI output asked the body to do, and the loop anim picked from it.
    public struct LocomotionDebug
    {
        public bool aiRan;
        public bool suspended;
        public float aiSpeed;
        public Vector3? pathTarget;
        public float pathSuccessDistance;
        public bool intentRaw;
        public bool intentFinal;
        public float horizSpeed;
        // Measured XZ displacement per second, smoothed.
        public float movedSpeed;
        public EAnimation oneShot;
        public EAnimation loopAnim;
        public StringName requestedClip;
        public StringName playingClip;
    }
    public LocomotionDebug locomotionDebug;
    private Vector3 _debugPrevPos;
    // Per-tick blend for LocomotionDebug.movedSpeed — smooths out a body
    // jittering in place so the readout is legible.
    private const float DebugMovedSmoothing = 0.2f;

    // Shared action timeline runner (same class the player uses). Populated
    // each frame from AIOutput.attackProfile by BehaviorAttack; the runner
    // walks the timeline, fires combat events, and gates re-entry via its
    // own busy state. Per-attack cadence is enforced upstream by the
    // BehaviorAttack cooldown so mobs don't spam attacks every frame.
    private ActionRunner _runner;
    public ActionRunner Runner => _runner;

    // Status effects (poison, heal-over-time, hot, wet, ...). Same lifecycle
    // model as Player — multiple instances of the same data stack and tick
    // independently. Mob has no HUD currently, but the data is exposed for
    // future debug / HUD work. Wired in Initialize once `_world` is known.
    StatusEffectController _statusEffects;
    public IReadOnlyList<StatusEffectState> StatusEffects => _statusEffects.StatusEffects;

    // Catch up status effects by `dt` seconds in one call — the sleep
    // time-skip (Sim.Doze) bulk-ticks every loaded mob over the
    // skipped span. Same path as the per-frame tick, just one coarse step.
    public void TickStatusEffects(float dt) => _statusEffects?.Tick(dt);

    // Rolls up HitInfo.dot per-frame damage / heal into one onDamage / onHeal
    // invocation per second. Same shape as the player's accumulator — a fast
    // poison or burn zone shouldn't spawn a floating number every physics
    // frame above the mob.
    readonly DotHudAccumulator _dotHud = new();

    readonly List<Foliage> _foliageCollisions = new();
    float _terrainSpeed = 1f;
    // Local ground normal under the mob, refreshed each physics tick from a voxel
    // heightfield gradient. Only computed for mobs that visually tilt to the
    // terrain (MobData.alignPitchToGroundNormal > 0); stays Vector3.Up otherwise.
    // Drives the mesh pitch tilt — see UpdateGroundNormal / UpdateGroundPitch.
    Vector3 _groundNormal = Vector3.Up;

    // Rounds stuck in this mob (StickArrow). Die drops each as loose loot; a mob
    // that unloads alive frees them with itself.
    readonly List<ArrowStuck> _stuckArrows = new();
    readonly WaterRippleEmitter _rippleEmitter = new();
    // Active loop instances. See Player for the lifecycle pattern — null
    // when the matching state isn't held; created on activation, Stop()'d
    // and dropped on deactivation.
    Fx _waterMovementLoop;
    Fx _foliageMovementLoop;
    Fx _burrowLoop;
    // Live dirt-mound instance while burrowed (null otherwise).
    Node3D _burrowMound;
    // Single active anim-loop reference + the scene it was created from. We
    // swap wholesale on transitions instead of cross-fading — simple, and
    // the listener barely registers the gap in practice.
    Fx _animLoopFx;
    PackedScene _animLoopScene;
    // Previous-tick burrow flags so we can detect the false→true edges that
    // drive the complete and emerge one-shots.
    bool _prevBurrowing;
    bool _prevBurrowed;
    // Tracks the previous frame's water-at-feet sample so we can detect the
    // false→true transition and fire one splash, not one per frame.
    bool _wasInWaterPrev;
    // True when the water above this mob's feet is at least
    // MobData.swimDepthThreshold meters deep — swimming physics is applied
    // and nav clamps to swimSpeed. Wading (in water but below the
    // threshold) leaves both off; the existing footstep / loop fx still
    // run from the simpler voxel-at-feet check.
    bool _swimming;
    float _waterSurfaceY;
    // Set by TryWaterExit on a tick the mob is hauling out onto a bank; tells
    // ApplyWaterPhysics to yield the vertical axis so buoyancy doesn't damp the
    // climb back down. Reset every tick alongside UpdateWaterState.
    bool _exitingWater;
    // The perch this flying mob is resting on (or inbound to and has claimed),
    // or null when grounded / free-flying. Set by the flight behaviors via
    // SettleOnPerch / LeavePerch.
    private Perch _claimedPerch;
    public Perch ClaimedPerch => _claimedPerch;
    // True while resting on a perch — drives the per-frame re-snap to the
    // perch's (camera-dependent) visual landing point in _Process.
    private bool _perched;
    // True while the flier's movement collision is suppressed for flight (mask
    // zeroed). Edge-tracked so we only touch the mask on takeoff / landing.
    private bool _flightCollisionDisabled;
    // Seconds a solid flier (FliesSolid) has been pinned against terrain —
    // intending to move horizontally but held near-stationary by collision.
    // Drives the reactive climb-over / duck-under escape in ApplyFlightUnstick.
    private float _flightStuckSeconds;
    // Reused scratch buffer for the yell broadcast's spatial-hash query so a
    // periodic alarm doesn't allocate a list every call.
    private readonly List<Mob> _yellReceivers = new();
    // Upper bound on any mob's hearingRange, used only to size the yell
    // broadcast's spatial query (audible reach = decibels * hearingRange). The
    // exact per-receiver audibility gate runs inside BroadcastInvestigation, so
    // this just has to be generous, not tuned.
    private const float MaxListenerHearingRange = 20f;
    // Current fade values, stepped toward their target every _Process tick.
    // Start at 0 so a freshly-spawned mob dithers IN rather than popping on
    // its first frame; if it's already within visible time the target snaps
    // to 1 and the fade plays out over VisibilityFadeTime.
    private float _visibility;
    private float _silhouette;

    // Memory-silhouette position pin. Once _silhouette ramps fully to black the
    // mob reads as a static "last seen here" marker, so we decouple the visual
    // subtree (the _visuals wrapper — model mesh AND HudAnchor as siblings —
    // falling back to _mesh) from the still-simulating body (TopLevel) and freeze
    // it at the world pose it had when it went black. Because HudAnchor lives
    // under that frozen wrapper, the on-screen HUD tracks the silhouette for free.
    // _meshPinnedLocal stores the normal body-relative local transform to restore
    // when the pin releases (LOS regained). See UpdateVisibility.
    private bool _meshPinned;
    private Transform3D _meshPinnedLocal;

    // Last values written through to Godot setters in _Process / PostTickMove.
    // Each Godot property assignment marshals into native — at high mob count
    // the bulk of these methods is the cost of setters firing every frame
    // even when the value hasn't changed since last frame. Cache + skip-on-
    // equal cuts the per-mob cost ~10× for stable mobs. NaN sentinels force
    // the first frame through so initial state is always pushed.
    private bool _lastMeshVisible;
    private bool _lastMeshVisibleInit;
    private bool _lastAnimProcess;
    private bool _lastAnimProcessInit;
    // Per-frame mob-animation census, published as readable gauges (mob_count /
    // mob_anim_active / mob_anim_frozen) — instantaneous counts, not the
    // per-window sums a plain counter gives. The first mob to run its gate each
    // process frame publishes the prior frame's tally and resets.
    private static ulong _animCensusFrame = ulong.MaxValue;
    private static int _animCensusActive;
    private static int _animCensusFrozen;
    private bool _lastHudVisible;
    private bool _lastHudVisibleInit;
    // Last discovery-presentation values pushed to the 3D model. The model push
    // isn't self-gating, so cache here and only push on change.
    private bool _lastModelVisualsInit;
    private float _lastModelVisibility;
    private float _lastModelSilhouette;
    private float _lastModelXray;
    private bool _lastModelCastShadow;
    // Spinning emissive halo over an elite mob; null on non-elites. Spawned in
    // Initialize, fed the same discovery presentation as the body each frame,
    // freed on death.
    private EliteCrown _crown;
    private float _lastLinearDamp = float.NaN;
    private float _lastGravityScale = float.NaN;
    // Authored GravityScale captured on first swim entry. The swim gate
    // sets GravityScale=0 (buoyancy + drag own vertical motion; without
    // this engine gravity bleeds in alongside, and the net force at
    // moderate depth wasn't enough to keep mobs from sinking to the
    // seafloor); on exit we restore this original value so a mob with a
    // non-default scale in its .tscn keeps it.
    private float _gravityScaleAuthored = 1f;
    private bool _gravityScaleCaptured;
    private bool _gravityScaleSwimActive;
    private bool _impulseApplied;
    // Tracks the last observed debug_mob_physics CVar value so the bisection
    // toggle's force-freeze / force-unfreeze block only fires on actual
    // CVar transitions, not every physics tick. Without this, the block
    // unconditionally undoes the per-mob auto-freeze every tick (auto-
    // freeze sets Freeze=true at end of tick N, top of tick N+1 sees
    // physicsEnabled && Freeze and unfreezes — defeating the auto-freeze).
    // Initialized to the CVar default so a mob that boots with the CVar
    // already set doesn't trigger a spurious transition on first tick.
    private bool _lastMobPhysicsCvar = true;

    // Last loop name resolved by UpdateAnimation and whether the animator
    // actually has it — see the HasAnimation note at that call site.
    private StringName _lastLoopName;
    private bool _lastLoopNamePlayable;

    // Latched one-shot animation. Same model as Player: PlayOneShot pins the
    // animator on a non-looping clip; UpdateAnimation defers the loop pick
    // until the animator's Finished flips. Behaviors emit via
    // AIOutput.oneShotAnim; combat events route here through PlayAnim.
    private EAnimation? _oneShotAnim;
    // Game-time at which the mob first started falling fast (vel.Y below the
    // FallEnterSpeed threshold). Cleared as soon as the body is no longer
    // descending. Used to gate the "fall" loop behind a sustained-fall grace
    // window — short pops off geometry while running don't earn the anim.
    private ulong _airborneStartMs;

    // Game-time at which the mob first went "intent-moving but pinned" — the
    // navigator still wants to move yet the body is sitting at ~0 speed. Cleared
    // the moment it makes progress (or stops wanting to move). Gates the
    // run-in-place masking behind a grace window so a brief jam against a wall
    // keeps the run anim, but a goblin genuinely wedged against the player / a
    // prop / an unreachable ring position falls back to idle instead of running
    // forever in place.
    private ulong _intentStuckStartMs;

    public static Mob Create(Sim sim, MobSimState data)
    {
        var instance = data.Scene.Instantiate<Mob>();
        instance.Initialize(sim, data);
        return instance;
    }

    public override void _Ready()
    {
        CollisionLayer = (uint)ECollisionLayer.Mob;
        // Mob-vs-mob is on so crowds physically separate — combined with
        // the existing LinearDamp the body falls into a stable pack with
        // its neighbors rather than overlapping or stacking. Player bit
        // is kept because the player's CollisionMask no longer carries
        // Mob; keeping it here is harmless and leaves a single audit
        // point if we ever want one-way physical interaction.
        CollisionMask = (uint)(ECollisionLayer.Blocking | ECollisionLayer.Player | ECollisionLayer.Mob);
        AxisLockAngularY = true;
        // Contact reporting feeds the steering slide (_IntegrateForces).
        ContactMonitor = true;
        MaxContactsReported = SlideMaxContacts;

        if (_hurtBox != null)
        {
            _hurtBox.OnHit = Hit;
            _hurtBox.PredictHit = PredictHit;
            // Hit filter: ActorTeam is read per-hit so a tamed companion's
            // Friendly override (and any future runtime team change) applies.
            _hurtBox.CanHit = (hit) =>
                hit.friendlyFire || !Teams.AreAllied(hit.attackerTeam, ActorTeam);
            _hurtBoxShape = _hurtBox.Shape;
        }

        // Activate the model as the live visual. It lives under _mesh
        // (MeshContainer), so the discovery visibility/scale logic in _Process
        // still gates it when parented there.
        _animator = _modelAnimator;
        if (_modelAnimator != null)
        {
            _modelAnimator.SetActive(true);
            // Base recolor + ability tell: one model, many looks. The base
            // palette gives the species its identity (descriptor override wins,
            // else the species/mob default); the ability tell then shifts it
            // toward a shared accent for the mob's standout ability, so color
            // keys on what the mob DOES, not the region it spawned in. Null tell
            // (no telling ability) = the plain base palette.
            AbilityTellData tell = AbilityTellData.Select(_simState.Weapons, _simState.StatusEffects);
            _modelAnimator.ApplyPalette(_simState.Palette ?? mobData?.palette, tell);
            // Level tell: tint the species' designated accent mesh(es) — eyes,
            // armor — with the shared per-level color so a mob's difficulty tier
            // reads at a glance, consistently across species. Layered on top of the
            // biome palette (which recolors other meshes). No-op when unnamed.
            if (mobData != null && mobData.levelColorMeshNames.Length > 0)
            {
                _modelAnimator.SetMeshRecolor(mobData.levelColorMeshNames, GameClient.MobLevelColor(Level));
            }
            // Per-individual look (NpcSpawnEntry.appearance). Unset leaves the
            // scene's authored outfit standing.
            if (_simState.Appearance != null)
            {
                _modelAnimator.ApplyAppearance(_simState.Appearance);
            }
            // Footfalls fire from a Call Method Track authored on the model's
            // movement clips (OnFootstep) at the exact foot-contact frame.
            _modelAnimator.OnFootstep += EmitFootstep;
        }

        // Held weapon prop, instanced in-hand at spawn (the mob analog of the
        // player's HeldItemVisual.SetWeapon). The scene is latched even before
        // the hand sockets finish their deferred build. The prop is the held model
        // of the mob's primary weapon — so a spawn loadout that swaps the claw for
        // a burning torch (MobSimState.Weapons) shows the torch automatically.
        WeaponData primary = PrimaryHeldWeapon();
        if (_heldVisual != null && primary?.heldModel != null)
        {
            _heldVisual.SetWeapon(primary.heldModel, primary.wieldHand);
            // An elite signature with an idleFx (e.g. a Flaming elite's flame)
            // shows on the in-hand prop. The mob's per-weapon WeaponState isn't
            // built until its first attack, so read the captured elite mod
            // directly rather than through a controller.
            PackedScene eliteIdleFx = _eliteWeaponMod?.weaponMod?.idleFx;
            if (eliteIdleFx != null)
            {
                _heldVisual.SetWeaponIdleFx(new Godot.Collections.Array<PackedScene> { eliteIdleFx });
            }
        }
    }

    // The mob's weapon loadout, stamped onto MobSimState.Weapons at spawn from
    // SpeciesData.weapons (weapons are a per-variant species trait). Read by
    // BehaviorAttack and the held-prop pick. Null/empty = never attacks.
    public Godot.Collections.Array<WeaponData> Weapons => _simState?.Weapons;

    // The mob's weapon that supplies its in-hand prop: the highest-priority
    // weapon (WeaponData.priority) that defines a held model. Null when the mob
    // has no weapons or none carries a held model (an empty-handed / natural-
    // attack creature).
    private WeaponData PrimaryHeldWeapon()
    {
        Godot.Collections.Array<WeaponData> weapons = Weapons;
        if (weapons == null)
        {
            return null;
        }
        WeaponData best = null;
        for (int i = 0; i < weapons.Count; i++)
        {
            WeaponData w = weapons[i];
            if (w == null || w.heldModel == null)
            {
                continue;
            }
            if (best == null || w.priority > best.priority)
            {
                best = w;
            }
        }
        return best;
    }

    // Spawn one footstep + footprint at the current foot position, fired from
    // the model's foot-contact method track. Skip while
    // in water (the wading ripple covers it). The debug_mob_footstep_fx CVar gates
    // the audible/visible FX puff for perf bisection; the perception gate
    // suppresses footsteps the player has no awareness of. Footprints are
    // always laid (subject to the discoverability gate) regardless of CVar.
    private void EmitFootstep()
    {
        if (_world == null)
        {
            return;
        }
        WorldState ws = _world.WorldState;
        if (ws == null)
        {
            return;
        }
        Vector3 pos = GlobalPosition;
        int fx = Mathf.FloorToInt(pos.X);
        int fy = Mathf.FloorToInt(pos.Y);
        int fz = Mathf.FloorToInt(pos.Z);
        bool inWater = Blocks.IsWater(ws.GetBlockWorld(fx, fy, fz));
        if (inWater)
        {
            return;
        }
        EGroundType ground = GroundTypeResolver.Resolve(ws, pos);
        bool perceived = _simState.PlayerPerception > 0f;
        if (perceived && CVars.debugMobFootstepFx.Value)
        {
            FootstepEmitter.Emit(_world, pos, ground, _footstepEffects);
        }
        // Puddle footfall: ring a ripple on the standing-water surface (the
        // voxel_clip puddle pass renders it), same as the player. floorNormalY
        // comes from the measured slope grade — voxel floors read flat-topped
        // from the collision normal even on hills (see _slopeGrade). Gated by
        // perception so a fully-hidden mob doesn't betray itself rippling water.
        if (perceived)
        {
            float floorNormalY = 1f / Mathf.Sqrt(1f + _slopeGrade * _slopeGrade);
            if (TerrainWetness.IsPuddleStep(ws, pos, floorNormalY))
            {
                SkyController.Current?.EmitWaterRipple(new Vector2(pos.X, pos.Z), _puddleFootstepRippleStrength);
            }
        }
        float fpAlphaMul = ComposeStat(EStat.FootprintAlpha);
        float fpDurMul = ComposeStat(EStat.FootprintDuration);
        bool perceivedAtEmit = _simState.PlayerPerception > 0f || _simState.MemoryTimeMs > _world.GameTimeMs;
        FootprintEmitter.Emit(_world, pos, GlobalRotation.Y, ground, _footprintTexture, _footprintSize, fpAlphaMul, fpDurMul, gated: !perceivedAtEmit);
    }

    public void OnSpawned(Sim sim)
    {
        if (_simState.Hidden)
        {
            // Saved hidden: stays out of sight, and out of everyone's
            // perception, until a script brings it back.
            EnterHidden();
        }
        else
        {
            sim.MobSpatialHash.Add(this);
        }
        if (alive)
        {
            SpawnWorldEffect(_spawnFx);
        }
        if (IsCompanion)
        {
            sim.RegisterCompanion(this);
        }
        // The live map marker (authored into NPC scenes) self-registers; gate its
        // draw on a living, un-recruited mob that carries a conversation and that
        // the player has seen — the map reveals no one the world hasn't.
        if (_liveMapMarker != null)
        {
            _liveMapMarker.ActiveCondition = () => alive && !IsCompanion && !IsHidden && _simState != null
                && _simState.SeenByPlayer && _simState.Conversation != null;
        }
        TreeExiting += () =>
        {
            SyncToSimState();
            if (_dormant)
            {
                _dormant = false;
                sim.RemoveDormantMob(this);
            }
            sim.MobSpatialHash.Remove(this);
            sim.UnregisterCorpse(this);
            if (IsCompanion)
            {
                sim.UnregisterCompanion(this);
            }
            // A live mob despawned mid-fight still holds its place on the encircle ring
            // (a dead one released it in Die).
            sim.EncircleAllocator.Leave(this);
            sim.onMobRemoved?.Invoke(this);
        };
        sim.onMobSpawned?.Invoke(this);
    }

    public void Initialize(Sim sim, MobSimState simState)
    {
        _world = sim;
        _simState = simState;
        simState.SeatTransform(this);
        // Navigator depends on mobData (for the traversal profile) and World
        // (for voxel queries), so construct here after both are wired.
        _navigator = new MobNavigator(this);
        _runner = new ActionRunner(this);
        _statusEffects = new StatusEffectController(this, sim, ApplyStatusHealthDelta, ComposeBuildupResistance, DrainMaxHealth, maxHealth: () => maxHealth);
        InitBehaviors();
        sim.AddChild(this);
        // A mob loaded mid-burrow (from save data) needs its rigid body +
        // collision layer to match — _Ready (run during AddChild above)
        // applied the default Mob/Env|Player setup, and SimState is the
        // only authority on burrow state at this point.
        if (burrowing || burrowed)
        {
            SetBurrowed(true);
        }
        // A body placed dead (MobSimState.PlacedDead — nothing else spawns a node
        // for a dead state): the corpse Die leaves, without the dying. Nothing a
        // living mob wears at spawn applies, and UpdateAnimation holds Dead.
        if (!alive)
        {
            EnterCorpseBody();
            sim.RegisterCorpse(this);
            return;
        }
        // Elite mobs get the shared elite buff + crown. The elite's own signature
        // effect rides the descriptor StatusEffects list applied just below.
        // Applied here, after AddChild above, so the mob is already in the tree and
        // the effect's start/loop Fx parent and position correctly.
        if (_simState.Elite)
        {
            // Shared elite buff applied to every elite. Its category is None
            // (not Elite), so it never collides with a signature Elite-category
            // effect from the descriptor.
            StatusEffectData sharedElite = _world?.SimData?.eliteStatusEffect;
            if (sharedElite != null)
            {
                _statusEffects.Add(sharedElite);
            }
            // Crown first: it is parented under _mesh at the unscaled head
            // height, so the scale carries it up with the body.
            SpawnEliteCrown();
            ScaleMob(mobData?.eliteScale ?? 1f);
        }

        // Per-instance status effects authored on the spawning SpeciesData
        // (MobSimState.StatusEffects) — a buff/aura channel independent of the
        // elite signature, applied whether or not the mob is elite. Routed the
        // same way (weapon-mod onto weapons, else onto the body) and re-applied
        // every spawn since the status controller isn't serialized.
        if (_simState.StatusEffects != null)
        {
            foreach (StatusEffectData effect in _simState.StatusEffects)
            {
                ApplySpawnStatusEffect(effect);
            }
        }

        // Intrinsic spawn-time effect (e.g. a summoned minion's lifelong self-
        // drain). Applied here alongside the elite effects so it's in place
        // before vitals finalize and its start/loop Fx parent correctly. The
        // status controller is not serialized (see the StatusEffects loop above),
        // so this re-applies on every spawn, restored or not.
        if (mobData?.spawnStatusEffect != null)
        {
            _statusEffects.Add(mobData.spawnStatusEffect);
        }

        // Finalize vitals now that every spawn-time modifier is in place —
        // inherent MobData.modifiers plus any elite status effects added just
        // above — so a mob whose vitals have never been composed (elites
        // included) starts at its full modified max. Mobs store MaxHealth rather
        // than recomposing it per access (unlike the player), so this is the one
        // point those MaxHealth/MaxArmor bonuses fold into the pool.
        //
        // Gated on the PERSISTED VitalsFinalized, not on "did this come off
        // disk": a mob baked into a .hike by worldgen has never been through here
        // either, and skipping it left every baked elite at its base pool against
        // a cap that already counted the elite buff. A mob written by a save has
        // been, and keeps the Health / MaxHealth / Armor it was persisted with.
        if (!_simState.VitalsFinalized)
        {
            // Store the drainable BASE max only — the MaxHealth/MaxArmor stat
            // modifiers fold in live through the maxHealth/maxArmor properties,
            // so a buff gained or lost later moves the cap. Fill current vitals
            // to the full modified cap at spawn.
            _simState.MaxHealth = mobData.maxHealth;
            _simState.Health = maxHealth;
            _simState.Armor = maxArmor;
            _simState.VitalsFinalized = true;
        }
        SyncArmorMeshes();
    }

    // Apply one spawn-time status effect, routed by kind: a weapon-mod effect
    // (e.g. Lightning) is composed onto the mob's natural weapons — the same
    // item-side path the player's modded weapons use, so its on-attack payload
    // fires through the weapon rather than as a body aura — while any other
    // effect is added to the mob's own status controller. Null is a no-op.
    private void ApplySpawnStatusEffect(StatusEffectData effect)
    {
        if (effect == null)
        {
            return;
        }
        if (effect.weaponMod != null)
        {
            // Stamped onto each weapon as GetWeapon creates it (no weapon states
            // exist yet at spawn — they're built on first attack).
            _eliteWeaponMod = effect;
        }
        else
        {
            _statusEffects.Add(effect);
        }
    }

    // Instantiate the spinning emissive halo over an elite mob. Parented under
    // the mesh container so it rides the body's transform, sitting just above
    // the head. Shares the mob's
    // render stack via crown_lit.tres, so it silhouettes / X-rays in lockstep —
    // the per-frame discovery push happens in _Process alongside the body's.
    // The elite's own signature (EliteData.crownScene) overrides the
    // shared SimData.EliteCrownScene when set, so a signature can carry its own
    // crown. No-op (and no marker) when neither authors a crown scene.
    private void SpawnEliteCrown()
    {
        PackedScene scene = _simState.EliteCrownScene ?? _world?.SimData?.eliteCrownScene;
        if (scene == null || _mesh == null)
        {
            return;
        }
        _crown = scene.Instantiate<EliteCrown>();
        _mesh.AddChild(_crown);
        float headY = hudAnchor != null ? hudAnchor.Position.Y : 2f;
        _crown.Position = new Vector3(0f, headY + CrownHeadMargin, 0f);
    }

    // Grow a mob uniformly by `scale`. The visual mesh scales uniformly (it's
    // base-anchored at the mob origin, so it grows upward and the feet stay on
    // the ground). The body capsule scales the same amount but is re-grounded —
    // its bottom is pinned to its original Y so the larger mob still rests on
    // terrain rather than spawning half-buried or floating. The hurtbox is NOT
    // scaled by percent: it's resized to keep the same absolute clearance
    // (radial + top/bottom) it had over the body capsule before the bump, so the
    // "reach past the body to land a hit" margin is identical regardless of
    // scale. Both shapes are duplicated first because Godot shares a scene's
    // embedded sub-resources across every instance — mutating the shared shape
    // would resize every mob of this species.
    // The HUD anchor sits outside _mesh, so it is raised by hand to stay above
    // the taller head.
    private void ScaleMob(float scale)
    {
        float k = scale;
        if (Mathf.IsEqualApprox(k, 1f))
        {
            return;
        }
        BodyScale = k;
        if (_mesh != null)
        {
            _mesh.Scale = Vector3.One * k;
        }
        if (hudAnchor != null)
        {
            SetLocalY(hudAnchor, hudAnchor.Position.Y * k);
        }

        CapsuleShape3D bodyCap = DuplicateCapsule(_collisionShape);
        if (_collisionShape == null || bodyCap == null)
        {
            return;
        }

        // Original body extents (capsule is centered on its CollisionShape3D's
        // local origin, whose parent shares the mob frame).
        float rBody = bodyCap.Radius;
        float hBody = bodyCap.Height;
        float bodyBottom = _collisionShape.Position.Y - hBody * 0.5f;

        // Capture the hurtbox's clearance over the body before resizing either.
        CapsuleShape3D hurtCap = DuplicateCapsule(_hurtBoxShape);
        float radialClearance = 0f;
        float bottomClearance = 0f;
        float topClearance = 0f;
        if (hurtCap != null)
        {
            float hurtBottom = _hurtBoxShape.Position.Y - hurtCap.Height * 0.5f;
            float hurtTop = _hurtBoxShape.Position.Y + hurtCap.Height * 0.5f;
            radialClearance = hurtCap.Radius - rBody;
            bottomClearance = bodyBottom - hurtBottom;
            topClearance = hurtTop - (_collisionShape.Position.Y + hBody * 0.5f);
        }

        // Scale the body, keeping its bottom grounded.
        float rBodyNew = rBody * k;
        float hBodyNew = hBody * k;
        bodyCap.Radius = rBodyNew;
        bodyCap.Height = hBodyNew;
        SetLocalY(_collisionShape, bodyBottom + hBodyNew * 0.5f);

        // Rebuild the hurtbox from the scaled body + the original clearances.
        if (hurtCap != null)
        {
            float hurtBottomNew = bodyBottom - bottomClearance;
            float hurtTopNew = (bodyBottom + hBodyNew) + topClearance;
            hurtCap.Radius = rBodyNew + radialClearance;
            hurtCap.Height = hurtTopNew - hurtBottomNew;
            SetLocalY(_hurtBoxShape, (hurtTopNew + hurtBottomNew) * 0.5f);
        }
    }

    // Per-instance copy of a CollisionShape3D's CapsuleShape3D, assigned back so
    // edits don't bleed into other instances sharing the embedded resource.
    // Returns null (and leaves the shape untouched) for a missing node or a
    // non-capsule shape, so a species authored with a different shape type just
    // skips the resize rather than crashing.
    private static CapsuleShape3D DuplicateCapsule(CollisionShape3D node)
    {
        if (node?.Shape is not CapsuleShape3D capsule)
        {
            return null;
        }
        var copy = (CapsuleShape3D)capsule.Duplicate();
        node.Shape = copy;
        return copy;
    }

    private static void SetLocalY(Node3D node, float y)
    {
        Vector3 p = node.Position;
        p.Y = y;
        node.Position = p;
    }

    // IActionActor — what ActionRunner and ItemEventHandlers read. Forward
    // is the mob's facing direction (basis Z, matching how Mob updates
    // Rotation.Y from its yaw target). AttackHurtboxMask matches the
    // player's hurtbox layer so mob attacks land on the player; SelfHurtBox
    // excludes the mob's own hurtbox from its own attack queries.
    public Vector3 ActorWorldPosition => GlobalPosition;
    public Vector3 ActorForward => GlobalTransform.Basis.Z;
    public ulong GameTimeMs => _world?.GameTimeMs ?? 0;
    public uint AttackHurtboxMask => (uint)ECollisionLayer.HurtBox;
    public HurtBox SelfHurtBox => _hurtBox;

    // World-space body center used by the player's aim assist as the "where to
    // pull toward" point. Falls back to the body root if the hurtbox or its
    // collision shape isn't authored (early in setup, or a malformed mob).
    public Vector3 AimCenter
    {
        get
        {
            if (_hurtBoxShape != null)
            {
                return _hurtBoxShape.GlobalPosition;
            }
            return GlobalPosition;
        }
    }
    CollisionShape3D _hurtBoxShape;

    // World position the player currently ASSOCIATES with this mob. While the mob
    // is a frozen memory silhouette (pinned out of sight) that's the remembered
    // last-seen pose, not the still-simulating live body. The aiming lock tracks
    // this so the reticle stays on the silhouette the player can see rather than
    // chasing the invisible body. Falls back to the live position when not pinned.
    public Vector3 RememberedPosition
    {
        get
        {
            if (_meshPinned)
            {
                Node3D pin = _visuals != null ? _visuals : _mesh;
                if (pin != null)
                {
                    return pin.GlobalPosition;
                }
            }
            return GlobalPosition;
        }
    }
    public Node3D AttackerNode => this;
    // Set by ScaleMob; 1 for an ordinary spawn.
    public float BodyScale { get; private set; } = 1f;
    // A weapon's authored AI ranges at this body's scale. The AI reads them
    // only through these, so a grown mob closes to and fires from its own reach.
    public float MaxAttackRange(WeaponData w) => w.maxAttackRange * BodyScale;
    public float DesiredAttackRange(WeaponData w) => w.desiredAttackRange * BodyScale;
    public float MaxVerticalAttackRange(WeaponData w) => w.maxVerticalAttackRange * BodyScale;
    public void PlayAnim(EAnimation anim, float animDuration)
    {
        PlayOneShot(anim, animDuration);
    }

    // Seeded from an ApplyMotion event in the mob's attack profile (e.g. a
    // goblin claw's dart). Direction is the mob's current forward at the
    // moment the event fires — the per-tick force in ApplyMotionPhysics
    // holds that vector for `duration` seconds even if BehaviorAttack keeps
    // rotating the body to track the player. Zero duration no-ops so a
    // profile authoring a motionless event doesn't pin the body.
    // `direction` is ignored: a mob always lunges along its facing. While an
    // attack runs its body is movement-locked, so its move input is ~zero and
    // Movement would resolve back to facing anyway.
    public void ApplyMotion(float forwardSpeed, float duration, float durationMultiplier, bool freezeGravity, EMotionDirection direction)
    {
        duration *= durationMultiplier;
        // A negative forwardSpeed reverses the vector (a hop-back); only a
        // zero speed or zero duration is a true no-op.
        if (duration <= 0f || forwardSpeed == 0f)
        {
            return;
        }
        Vector3 forward = ActorForward;
        forward.Y = 0f;
        if (forward.LengthSquared() < 0.0001f)
        {
            return;
        }
        _simState.MotionVelocity = forward.Normalized() * forwardSpeed;
        _simState.MotionTime = duration;
        _simState.MotionFreezeGravity = freezeGravity;
        _simState.MotionGroundStick = StartsMotionOnGround(freezeGravity);
    }

    // Earliest game-time (ms) the mob may begin another projectile reaction
    // (dodge / perch-flee). Set by the reacting behavior, read by
    // IncomingProjectileCondition so a mob doesn't chain reactions every tick
    // while shots keep arriving. Transient combat state — not serialized.
    public ulong ReactionReadyMs;

    // Drive a dodge dash along an arbitrary horizontal world direction WITHOUT
    // touching facing — unlike ApplyMotion, which always lunges along the body's
    // forward axis. Used by BehaviorDodge to slip sideways / backward out of a
    // shot's path while the mob keeps facing the player. Reuses the same
    // MotionVelocity channel. A grounded mob leaves gravity ON (freezeGravity
    // false) so the dash follows terrain; a flier passes freezeGravity true so
    // the air-strafe holds altitude instead of dropping. Zero direction /
    // duration is a no-op.
    public void ApplyDodge(Vector3 worldDir, float speed, float duration, bool freezeGravity = false)
    {
        worldDir.Y = 0f;
        if (duration <= 0f || speed <= 0f || worldDir.LengthSquared() < 0.0001f)
        {
            return;
        }
        _simState.MotionVelocity = worldDir.Normalized() * speed;
        _simState.MotionTime = duration;
        _simState.MotionFreezeGravity = freezeGravity;
        _simState.MotionGroundStick = StartsMotionOnGround(freezeGravity);
        PlayAnim(DodgeAnimFor(worldDir), 0f);
    }

    // The dodge slot for a dash along `worldDir`: back when it runs mostly
    // behind the body, else the side it runs toward. There is no forward slot —
    // a dodge slips out of a shot's path, so a forward-ish dash reads as a side
    // step.
    private EAnimation DodgeAnimFor(Vector3 worldDir)
    {
        Vector3 forward = ActorForward;
        forward.Y = 0f;
        Vector3 right = forward.Cross(Vector3.Up);
        float along = worldDir.Dot(forward);
        float side = worldDir.Dot(right);
        if (along < -Mathf.Abs(side))
        {
            return EAnimation.DodgeBack;
        }
        return side >= 0f ? EAnimation.DodgeRight : EAnimation.DodgeLeft;
    }

    // Whether a motion beginning now is a GROUND move — one StickMotionToGround
    // should hold down for its duration. A gravity-frozen motion is airborne by
    // authoring (a flier's air-strafe, the player-style dash hang) and a swimmer
    // has no footing, so neither sticks; anything else sticks only if it starts
    // with ground under it, so a mob knocked into the air mid-swing keeps its arc.
    private bool StartsMotionOnGround(bool freezeGravity)
    {
        return !freezeGravity && !_swimming && TryFindFootingY(MotionGroundStickStartDrop, out _);
    }

    // Mobs don't have a stamina pool yet; attack tiers always pass the gate
    // and the spend is a no-op. If mob stamina is ever authored, both can
    // route into a MobSimState pool the same way the player's does.
    public bool HasStamina(float amount) => true;
    public void ConsumeStamina(float amount) { }
    public void RestoreStamina(float amount) { }

    // Mobs don't have a blood-mana pool — attack tiers with bloodCost
    // always pass the gate and the spend is a no-op.
    public bool HasBlood(float amount) => true;
    public void DrainBlood(float amount) { }
    public bool CanAffordLanternOil(float amount) => true;
    public void SpendLanternOil(float amount) { }
    public float ActionOilCost(float baseCost) => baseCost;

    // Mobs never run reagent-costed interactives (those are player-only), so the
    // ingredient gate always passes and the spend has nothing to deduct from.
    public bool HasReagents(System.Collections.Generic.IReadOnlyList<MaterialCount> reagents) => true;
    public bool SpendReagents(System.Collections.Generic.IReadOnlyList<MaterialCount> reagents, System.Collections.Generic.List<SpentItem> spent = null) => false;
    public bool HasKeyFor(LockData lockData) => false;
    public KeyData SpendKeyFor(LockData lockData) => null;

    // Mob locomotion has no airborne distinction yet, so IsGrounded is a
    // stable default. IsSwimming reflects the real water state (_swimming,
    // set in UpdateWaterState) so ActorStateRequirement.forbidSwimming gates
    // mob attacks the same as the player's.
    public bool IsGrounded => true;
    public bool IsSwimming => _swimming;
    public bool HasDamagingStatusEffect => _statusEffects?.HasDamagingEffect ?? false;

    // Composed outgoing scale (MobData, species, status effects). The Level damage factor moved to
    // OutgoingLevelScale (the shared per-level curve applied in ResolveHit /
    // Projectile), so a mob and the player scale outgoing damage identically.
    public float OutgoingDamageMultiplier => ComposeStat(EStat.OutgoingDamage);
    // IActionActor — mobs have no strength stat; melee scale is neutral.
    public float MeleeDamageMultiplier => 1f;

    // IActionActor — per-level offense scale from the mob's difficulty Level (slot
    // is irrelevant — a mob has no weapon slots). Scales outgoing damage + delivered
    // buildups via the same SimData curve (levelScalePerLevel^Level) the player's
    // forge upgrades use, so mob and player leveling stay in lockstep.
    public float OutgoingLevelScale(EInventorySlot slot) => _world?.SimData?.LevelOutgoingScale(Level) ?? 1f;

    // Neutral (1) by design: a mob's level-defense is its level-scaled health/armor
    // POOL alone (LevelMultiplier), NOT a per-hit resist. A separate resist would
    // stack with the pool and square the durability gain per star; the pool alone
    // gives a clean per-star factor. Kept as a property (not deleted) because the shared StatusEffectController
    // and ApplyResistance both source the receiver's level resist through it — the
    // player overrides with its real Armor-upgrade resist; the mob stays 1.
    public float IncomingLevelResist => 1f;

    // IActionActor — fire any active status effect's on-attack-impact burst
    // (elite lightning aura, etc.) at the swing/ray impact point. Forwarded to
    // the shared controller so mobs and the player run identical logic.
    public void TriggerAttackImpact(Vector3 position) => _statusEffects?.TriggerAttackImpact(this, position);
    public void OnAttack() => _statusEffects?.RemoveOnAttack();

    // IActionActor — body-carried on-attack projectile mods (a boon's homing
    // missiles), forwarded to the shared controller so player and mob run
    // identical logic.
    public Godot.Collections.Array<WeaponModData> BodyOnAttackMods(EWeaponModAttackTrigger trigger, EInventorySlot slot) => _statusEffects?.BodyOnAttackMods(trigger, slot);

    // Compose a single stat across inherent MobData modifiers, the species
    // variant's own modifiers, and active status-effect modifiers. Mobs don't
    // currently equip armor, so the shape is two source lists (the base MobData
    // and the SpeciesData variant) + the controller's contribution.
    // Both sources read through their resource-owned managed mirrors — see
    // MobData.ModifiersFlat. Nothing is cached per mob: 139 mobs sharing five
    // MobData assets should share five flattened arrays, not allocate their own.
    public float ComposeStat(EStat stat)
    {
        float value = StatModifierUtil.NeutralValue(stat);
        MobData md = mobData;
        if (md != null)
        {
            value = StatModifierUtil.Fold(stat, md.ModifiersFlat, value);
        }
        SpeciesData species = _simState?.Species;
        if (species != null)
        {
            value = StatModifierUtil.Fold(stat, species.ModifiersFlat, value);
        }
        value = _statusEffects?.FoldStat(stat, value) ?? value;
        return value;
    }

    // Multiplicative compose of every TagModifier overlapping `mask`, across
    // all sources. Used at hit application sites and by the buildup resist.
    public float ComposeTagMul(EHitTag mask)
    {
        float product = 1f;
        MobData md = mobData;
        if (md != null)
        {
            product = StatModifierUtil.FoldTags(mask, md.ModifiersFlat, product);
        }
        SpeciesData species = _simState?.Species;
        if (species != null)
        {
            product = StatModifierUtil.FoldTags(mask, species.ModifiersFlat, product);
        }
        product = _statusEffects?.FoldTags(mask, product) ?? product;
        return product;
    }

    // Scale on a combat buildup feeding an effect of `family` (<1 = resistant).
    // Handed to the StatusEffectController; a landed effect's DoT is never
    // resisted.
    public float ComposeBuildupResistance(EHitTag family)
    {
        float product = ComposeTagMul(family) * ComposeStat(EStat.FortitudeResistance) * IncomingLevelResist;
        // Per-species Dizzy resistance: 2 needs twice the buildup to land.
        if ((family & EHitTag.Dizzy) != 0 && mobData != null && mobData.dizzyResistance > 0f)
        {
            product /= mobData.dizzyResistance;
        }
        return product;
    }

    // Fold receiver resistances onto the live hit in place. Damage tags
    // (Damage / Fire / Magical / Poison / Electrical / Ranged / Melee) scale
    // healthDamage; ArmorPenetration scales bypass-chance; Blunt scales the armor-chip
    // multiplier; Knockback is a chance to resist the knockback outright. Mirrors the
    // Player-side ApplyResistance shape.
    private void ApplyResistance(ref HitInfo hit)
    {
        // Environmental hazards deal a band of max health rather than a flat number
        // — convert first so everything below scales the percent-derived damage.
        hit.ApplyHazardScaling(maxHealth, _world?.SimData);
        // General per-level defensive resistance (mob Level), applied to all incoming
        // damage regardless of tag — mirrors the player's Armor-upgrade resist and the
        // combat-buildup resist in StatusEffectController. Ahead of the tags==None
        // guard so even an untagged damaging hit is reduced.
        float levelResist = IncomingLevelResist;
        if (levelResist != 1f)
        {
            hit.healthDamage *= levelResist;
        }
        // The striking weapon's runes against this mob's species — an offense
        // bonus, but only the receiver knows its species.
        if (hit.runes != null && _world?.SimData != null)
        {
            float affinity = hit.runes.AffinityFor(_simState?.Species);
            if (affinity > 0f)
            {
                hit.healthDamage *= 1f + affinity * _world.SimData.runeDamageBonus;
            }
        }
        if (hit.tags == EHitTag.None)
        {
            return;
        }
        EHitTag damageTags = hit.tags & HitTags.DamageScale;
        if (damageTags != EHitTag.None)
        {
            hit.healthDamage *= ComposeTagMul(damageTags);
        }
        if ((hit.tags & EHitTag.ArmorPenetration) != 0)
        {
            hit.armorPenetration *= ComposeTagMul(EHitTag.ArmorPenetration);
        }
        if ((hit.tags & EHitTag.Blunt) != 0)
        {
            hit.blunt *= ComposeTagMul(EHitTag.Blunt);
        }
        if ((hit.tags & EHitTag.Knockback) != 0)
        {
            hit.ApplyKnockbackResistance(ComposeTagMul(EHitTag.Knockback));
        }
    }
    // Effective faction. A tamed companion overrides its authored wild team
    // (Prey) to Friendly — joining the player's side for friendly-fire and
    // HUD purposes (see Teams.AreAllied). All other mobs use BaseTeam.
    public ETeam ActorTeam => (_simState != null && _simState.Tamed) ? ETeam.Friendly : BaseTeam;

    // `animDuration` > 0 retimes the clip to run for exactly that many seconds
    // (an attack filling its action's Active window — see ItemEvent.animDuration);
    // 0 plays at authored speed.
    public void PlayOneShot(EAnimation anim, float animDuration = 0f)
    {
        if (_animator == null || mobData == null)
        {
            return;
        }
        StringName name = mobData.GetAnimationName(anim);
        if (name == default || !_animator.HasAnimation(name))
        {
            return;
        }
        _oneShotAnim = anim;
        // restart: a re-fired one-shot (e.g. repeated attacks on the same clip)
        // must replay from the start rather than no-op on the in-flight clip.
        _animator.Play(name, restart: true, animDuration: animDuration);
    }

    // IInteractive — a mob is interactable only when it offers a verb: authored
    // _interactiveActions, Talk, or a shop verb (see ShopAction); a body placed
    // dead offers only Search. The InteractiveBox on the mob's .tscn drives detection;
    // CanInteract / CanActorInteract gate the press itself.
    public Vector3 hudPosition => hudAnchor != null ? hudAnchor.GlobalPosition : GlobalPosition;

    // Gate for floating damage / heal numbers. Suppress them for a mob the
    // player can't actually see right now, so a number never floats over empty
    // space or the ceiling:
    //   - mesh not drawn (culled / faded out), or a remembered-silhouette mob
    //     that's outside the line-of-sight window (playerCanSee false) and not
    //     known to the player — you can't see where it really is.
    //   - cut away by the ceiling cutaway (see IsCutAway).
    public bool ShowsHudFeedback()
    {
        if (_mesh == null || !_mesh.Visible)
        {
            return false;
        }
        if (!IsKnownToPlayer && !playerCanSee)
        {
            return false;
        }
        return !IsCutAway();
    }

    // Whether the ceiling cutaway is hiding this mob — standing on an upper floor
    // or a roof removed overhead. The cutaway is a shader discard, so the mesh
    // stays Visible and only this can say so. Tested at the feet, not the HUD
    // anchor: under a low ceiling the anchor sits above the clip while the mob
    // itself is plainly in view. Inert outdoors.
    public bool IsCutAway()
    {
        return GameClient.Current?.IsCutAway(GlobalPosition) ?? false;
    }

    public bool CanInteract()
    {
        if (IsHidden)
        {
            return false;
        }
        if (!alive)
        {
            return CanBeSearched();
        }
        // A burrowed mob offers nothing — it is dug up by the belted shovel
        // (Sim.TryDig), so no prompt gives away where it went to ground.
        if (burrowed || burrowing)
        {
            return false;
        }
        bool hasAuthored = _interactiveActions != null && _interactiveActions.Count > 0;
        return hasAuthored || _simState?.Conversation != null || ShopAction() != null;
    }

    // Give, or Trade for a merchant — offered only while gifting this mob can
    // reach something: a loyalty gift, stock, a trade, or taming. Loyalty feeds
    // nothing else, so a mob with none of those has no shop verb.
    private InteractiveAction ShopAction()
    {
        SimData simData = _world?.SimData;
        if (simData == null || _simState == null)
        {
            return null;
        }
        bool tameable = mobData != null && mobData.tameLoyalty > 0f && !_simState.Tamed;
        bool reachesAnything = _simState.WillTrade
            || _simState.Inventory.Count > 0
            || _simState.LoyaltyGifts.Count > 0
            || tameable;
        if (!reachesAnything)
        {
            return null;
        }
        return _simState.WillTrade ? simData.tradeAction : simData.giveItemAction;
    }

    // A mob the player hasn't perceived offers nothing, or the interact prompt
    // would give away a creature the perception model is still hiding.
    public bool CanActorInteract(Player player)
    {
        if (!CanInteract())
        {
            return false;
        }
        if (!alive)
        {
            return IsKnownToPlayer || _simState.DiscoveryState == EPlayerPerceptionState.CorpseDiscovered;
        }
        return IsKnownToPlayer || _simState.DiscoveryState == EPlayerPerceptionState.Discovered;
    }

    // Only a body PLACED dead is searched: one killed in play dropped everything
    // in Die.
    private bool CanBeSearched()
    {
        return _simState != null
            && _simState.PlacedDead
            && _simState.Loot != null
            && _simState.Loot.Count > 0
            && _world?.SimData?.searchAction != null;
    }

    // Spill what the body carries as ordinary pickups. Clearing Loot is what
    // makes it stick: the save's entity content diff records an emptied body.
    private void SearchBody()
    {
        if (!CanBeSearched())
        {
            return;
        }
        // The search action's own body-roll fx is the cue; a chime per pile
        // would bury it.
        _world.EjectLoot(_simState.Loot, GlobalPosition + Vector3.Up, announce: false);
        _simState.Loot = null;
    }

    // Talk (with a conversation) and the shop verb, then the authored actions.
    // Cached so the merged array isn't allocated per HUD refresh, and rebuilt
    // when the verbs change — the shop verb comes and goes as gifts run out or
    // a conversation turns the mob into a trader.
    private Godot.Collections.Array<InteractiveAction> _resolvedActions;
    private InteractiveAction _resolvedTalk;
    private InteractiveAction _resolvedShop;
    private bool _resolvedActionsBuilt;
    private Godot.Collections.Array<InteractiveAction> _corpseActions;

    // The action list for the mob's current state: a body's Search, or its
    // authored actions behind whichever social verbs it offers.
    private Godot.Collections.Array<InteractiveAction> ResolveActions()
    {
        if (!alive)
        {
            _corpseActions ??= new Godot.Collections.Array<InteractiveAction> { _world?.SimData?.searchAction };
            return _corpseActions;
        }
        InteractiveAction talk = _simState?.Conversation != null ? _world?.SimData?.talkAction : null;
        InteractiveAction shop = ShopAction();
        if (talk == null && shop == null)
        {
            return _interactiveActions;
        }
        if (!_resolvedActionsBuilt || talk != _resolvedTalk || shop != _resolvedShop)
        {
            _resolvedActionsBuilt = true;
            _resolvedTalk = talk;
            _resolvedShop = shop;
            _resolvedActions = new Godot.Collections.Array<InteractiveAction>();
            if (talk != null)
            {
                _resolvedActions.Add(talk);
            }
            if (shop != null)
            {
                _resolvedActions.Add(shop);
            }
            if (_interactiveActions != null)
            {
                foreach (InteractiveAction a in _interactiveActions)
                {
                    _resolvedActions.Add(a);
                }
            }
        }
        return _resolvedActions;
    }

    public Godot.Collections.Array<InteractiveAction> GetActions(Player player)
    {
        if (!CanActorInteract(player))
        {
            return null;
        }
        Godot.Collections.Array<InteractiveAction> result = ResolveActions();
        if (result == null || result.Count == 0)
        {
            return null;
        }
        return result;
    }

    public void Complete(InteractiveAction action)
    {
        if (action == null)
        {
            return;
        }
        switch (action.verb)
        {
            case EActionVerb.Talk:
                SpeakDialogue();
                break;
            case EActionVerb.GiveItem:
                OpenMerchantScreen(trade: false, onClose: null);
                break;
            case EActionVerb.Trade:
                OpenMerchantScreen(trade: true, onClose: null);
                break;
            case EActionVerb.Search:
                SearchBody();
                break;
        }
    }

    public void OpenMerchantScreen(bool trade, Action onClose)
    {
        GameClient gc = GameClient.Current;
        Player player = gc?.Player;
        if (gc?.merchantScreen == null || player == null)
        {
            return;
        }
        gc.merchantScreen.Open(player, this, trade, onClose);
        _simState.WillTrade |= trade;
    }

    // ---- Loyalty gifting ----
    // The merchant screen's gift and trade modes route through these.
    // Loyalty + remaining-gift state lives on MobSimState (so it persists
    // with the mob across chunk unloads / saves); the per-mob preference
    // math lives here so a species can override PerUnitValue with its own
    // taste model (vegetarian villager, hoarder dragon) without changing
    // the SimState shape.

    // Subjective worth (to this mob) of a single unit of `item`. Starts from
    // the item's authored value and folds this species' taste model over it
    // (MobData.itemPreferences, keyed on ItemData.typeTags) — so a dog values
    // only Meat and an NPC has its own likes/dislikes without any per-mob
    // code. Items whose authored value is 0, or whose preference-folded value
    // drops to 0, are uninteresting to the mob — CalculatePersonalValue and
    // AcceptableUnits short-circuit them to zero. Still virtual so a derived
    // mob type can replace the taste model wholesale if it ever needs to.
    public virtual float PerUnitValue(ItemData item)
    {
        if (item == null)
        {
            return 0f;
        }
        MobData md = mobData;
        float value = md != null ? md.ApplyItemPreferences(item.value, item.typeTags) : item.value;
        // Layer this mob's per-instance taste overrides (NpcSpawnEntry) on top of
        // the species base — composes multiplicatively, so a specific merchant
        // values wares differently without forking MobData.
        return ItemTagPreference.Fold(value, item.typeTags, _simState?.ItemPreferences);
    }

    // How many units of `offered` worth of `item` the mob will value right
    // now. Items past the per-type gift cap (3) are zero-value — once the
    // mob has already received MaxGiftsPerItemType of this kind, further
    // units don't count, so this returns 0. For a stack that partially
    // crosses the cap the caller is expected to split — accept this many
    // units, leave the rest in staging.
    public int AcceptableUnits(ItemData item, int offered)
    {
        if (item == null || _simState == null || offered <= 0)
        {
            return 0;
        }
        if (PerUnitValue(item) <= 0 && !Wants(item))
        {
            return 0;
        }
        _simState.GiftCounts.TryGetValue(item, out int already);
        int room = Mathf.Max(0, MobSimState.MaxGiftsPerItemType - already);
        return Mathf.Min(offered, room);
    }

    // Cap-aware total worth of an offering from the mob's perspective.
    // Sum across the offered stacks (`count` = the units of each on offer) of
    // PerUnitValue * AcceptableUnits, so
    // items past the per-type cap or with zero base value contribute
    // nothing. Used for the give-side of a transaction (gift loyalty, the
    // give half of a trade); the get-side of a trade should NOT route
    // through here because the cap only tracks the mob's incoming history.
    public virtual float CalculatePersonalValue(IEnumerable<(ItemState item, int count)> items)
    {
        if (items == null) { return 0f; }
        float total = 0f;
        foreach ((ItemState item, int count) in items)
        {
            if (item?.data == null) { continue; }
            float value = PerUnitValue(item.data);
            if (value <= 0) { continue; }
            total += value * AcceptableUnits(item.data, count);
        }
        return total;
    }

    // A gift with no item gives nothing.
    private static bool IsGiftRedundant(LoyaltyGiftState gift, Player player)
    {
        return gift?.item == null;
    }

    // NpcData.wantedItems: taken whenever offered, even at no value, and never sold.
    public bool Wants(ItemData item)
    {
        return item != null && _simState != null && _simState.WantedItems.Contains(item);
    }

    // Any gift with an item left in the mob's reserve. Drives the "nothing of
    // value to give back" rejection case at the merchant screen.
    public bool HasReciprocableGift(Player player)
    {
        if (_simState == null) { return false; }
        foreach (LoyaltyGiftState gift in _simState.LoyaltyGifts)
        {
            if (!IsGiftRedundant(gift, player)) { return true; }
        }
        return false;
    }

    // Records a successful gift offering: adds `loyaltyGained` to the
    // running Loyalty (the caller computes this — full personal value for
    // a one-sided gift, give-minus-get for an accepted trade), tallies the
    // item counts toward the per-type cap (using stackCount on each entry,
    // so the caller is expected to pre-split partial stacks down to just
    // the accepted units), and pops every loyalty gift whose threshold the
    // new total now crosses (skipping redundant language gifts the player
    // already covers). Returns the list of unlocked gifts in authored
    // order so MerchantScreen can hand them back; player-side application
    // (item dropped at the merchant's feet, language learn, HUD announcement)
    // is the caller's job.
    public List<LoyaltyGiftState> AcceptGift(IList<ItemState> items, float loyaltyGained, Player player)
    {
        List<LoyaltyGiftState> awarded = new();
        if (_simState == null)
        {
            return awarded;
        }
        if (loyaltyGained > 0f)
        {
            _simState.Loyalty += loyaltyGained;
            MaybeTame();
        }
        if (items != null)
        {
            foreach (ItemState s in items)
            {
                if (s?.data == null) { continue; }
                _simState.GiftCounts.TryGetValue(s.data, out int prior);
                _simState.GiftCounts[s.data] = prior + s.stackCount;
            }
        }
        for (int i = 0; i < _simState.LoyaltyGifts.Count;)
        {
            LoyaltyGiftState gift = _simState.LoyaltyGifts[i];
            if (gift == null)
            {
                _simState.LoyaltyGifts.RemoveAt(i);
                continue;
            }
            if (_simState.Loyalty < gift.requiredLoyalty)
            {
                i++;
                continue;
            }
            _simState.LoyaltyGifts.RemoveAt(i);
            if (!IsGiftRedundant(gift, player))
            {
                awarded.Add(gift);
            }
        }
        return awarded;
    }

    // Flips this mob to tamed once its loyalty crosses MobData.tameLoyalty.
    // Call after any change to _simState.Loyalty. No-op for untameable mobs
    // (tameLoyalty <= 0) and for mobs already tamed.
    private void MaybeTame()
    {
        if (_simState == null || _simState.Tamed || mobData == null || mobData.tameLoyalty <= 0f)
        {
            return;
        }
        if (_simState.Loyalty >= mobData.tameLoyalty)
        {
            Tame();
        }
    }

    // Makes this mob the player's companion: effective team flips to Friendly
    // (Mob.ActorTeam reads _simState.Tamed) and it registers as Sim's command
    // target. Used by MaybeTame at runtime; the starter pet spawns with Tamed
    // already set and registers via OnSpawned instead.
    public void Tame()
    {
        if (_simState == null || _simState.Tamed)
        {
            return;
        }
        _simState.Tamed = true;
        _world?.RegisterCompanion(this);
        // Lift this mob out of chunk streaming into the persistent store so it
        // can't be destroyed when its spawn chunk evicts (it's now player-
        // attached state, not world content). Starter pets spawn pre-tamed
        // straight into that store, so they never hit this path.
        _world?.PromoteMobToPersistent(this);
    }

    // Opens this mob's conversation — the Talk verb, or a world script
    // (WorldScriptApi.StartConversation). False when it has none; otherwise
    // `onClose` runs once the conversation closes.
    // `openAt`: see ConversationContext.
    public bool SpeakDialogue(System.Action onClose = null, StringName openAt = null)
    {
        ConversationData conversation = _simState?.Conversation;
        if (conversation == null)
        {
            return false;
        }
        // Per-instance Language on the SimState wins over MobData.language —
        // lets WorldGen pin a language onto a shared MobData without
        // mutating the resource. Branches with their own `language` field
        // override this; null branches fall back to it.
        LanguageData spokenLanguage = _simState?.Language ?? mobData?.language;
        ConversationContext ctx = new ConversationContext
        {
            sim = _world,
            player = GameClient.Current?.Player,
            speaker = this,
            speakerLanguage = spokenLanguage,
            speakerVoice = _voice,
            openAt = openAt,
        };
        GameClient.Current?.onConversation?.Invoke(conversation, ctx, onClose);
        return true;
    }

    private void UpdateAnimation()
    {
        if (_animator == null || mobData == null)
        {
            return;
        }
        // Default the animator back to authored speed every tick — the
        // movement-loop branch below re-enables status retiming when (and
        // only when) it picks a speed-scaled loop. One-shots take the early
        // return below, so this default sticks for them.
        _animator.effectSpeedMultiplier = 1f;
        bool debugLoco = CVars.debugMobBehavior.Value;
        if (debugLoco)
        {
            locomotionDebug.oneShot = _oneShotAnim ?? EAnimation.None;
            locomotionDebug.loopAnim = EAnimation.None;
            locomotionDebug.requestedClip = _animator.CurrentAnimation;
            locomotionDebug.playingClip = _animator.player?.AssignedAnimation;
        }
        if (_oneShotAnim.HasValue)
        {
            EAnimation oneShot = _oneShotAnim.Value;
            // Hitstun is gated solely by HitstunTime — when the timer hits
            // zero the latch releases regardless of the clip's loop flag or
            // Finished state, so a looping hitstun clip doesn't trap the mob
            // in the anim past the flinch window. Other one-shots hold while
            // the animator says the clip is still playing.
            if (oneShot == EAnimation.Hitstun)
            {
                if (_simState.HitstunTime > 0f)
                {
                    return;
                }
                _oneShotAnim = null;
            }
            else
            {
                StringName oneShotName = mobData.GetAnimationName(oneShot);
                if (_animator.CurrentAnimation == oneShotName && !_animator.Finished)
                {
                    return;
                }
                _oneShotAnim = null;
            }
        }

        EAnimation loopAnim;
        EAnimation statusOverride = _statusEffects?.LoopAnimOverride ?? EAnimation.None;
        if (!alive)
        {
            loopAnim = EAnimation.Dead;
        }
        else if (statusOverride != EAnimation.None)
        {
            loopAnim = statusOverride;
        }
        else if (burrowed)
        {
            loopAnim = EAnimation.Burrowed;
        }
        else if (burrowing)
        {
            loopAnim = EAnimation.Burrowing;
        }
        else
        {
            Vector3 vel = LinearVelocity;
            Vector3 horizVel = new(vel.X, 0f, vel.Z);
            float horizSpeedSq = horizVel.LengthSquared();
            // Mob "intent to move" — navigator has an active goal/path AND
            // hasn't yet reached it. Lets a mob jammed against a wall while
            // pursuing keep playing the run anim (LinearVelocity may zero out
            // from collision, but the navigator still hasn't arrived), while
            // a mob holding station on its standoff slot drops back to idle.
            bool intentMoving = _navigator != null
                && _navigator.CurrentState != MobNavigator.State.Idle
                && !_navigator.HasArrived;
            bool intentRaw = intentMoving;

            // Sustained-fall tracking. Without the grace window, hopping over
            // small ledges or being shoved by another mob flickers the fall
            // anim for a frame.
            ulong now = _world?.GameTimeMs ?? 0;

            // Stuck-grace on the run-in-place masking. intentMoving deliberately
            // keeps Run playing while a pursuing mob is momentarily jammed
            // (collision zeroes LinearVelocity but the navigator hasn't arrived).
            // If the body stays pinned at ~0 speed past the grace window it's
            // genuinely wedged — drop intentMoving so the velocity-driven pick
            // below falls back to Idle instead of running forever in place.
            if (intentMoving && horizSpeedSq < StuckRunSpeedSq)
            {
                if (_intentStuckStartMs == 0)
                {
                    _intentStuckStartMs = now;
                }
                else if (now - _intentStuckStartMs >= StuckRunGraceMs)
                {
                    intentMoving = false;
                }
            }
            else
            {
                _intentStuckStartMs = 0;
            }
            if (debugLoco)
            {
                locomotionDebug.intentRaw = intentRaw;
                locomotionDebug.intentFinal = intentMoving;
                locomotionDebug.horizSpeed = Mathf.Sqrt(horizSpeedSq);
                // What the body actually covered, beside what the engine
                // reports: a body pinned by a contact can report full speed
                // while going nowhere.
                Vector3 p = GlobalPosition;
                float dt = (float)GetPhysicsProcessDeltaTime();
                Vector3 moved = p - _debugPrevPos;
                moved.Y = 0f;
                float movedSpeed = dt > 0f ? moved.Length() / dt : 0f;
                locomotionDebug.movedSpeed = Mathf.Lerp(locomotionDebug.movedSpeed, movedSpeed, DebugMovedSmoothing);
                _debugPrevPos = p;
            }
            bool fallingFast = vel.Y < -mobData.fallEnterSpeed;
            if (fallingFast)
            {
                if (_airborneStartMs == 0)
                {
                    _airborneStartMs = now;
                }
            }
            else
            {
                _airborneStartMs = 0;
            }
            ulong fallGraceMs = (ulong)(mobData.fallGraceTime * 1000f);
            bool fallReady = fallingFast && _airborneStartMs != 0 && now - _airborneStartMs >= fallGraceMs;

            if (_simState.Airborne)
            {
                // Flight is travel-only, so airborne always means flapping —
                // there's no in-air idle. Falls through to Fly regardless of
                // horizontal speed.
                loopAnim = EAnimation.Fly;
            }
            else if (IsInWater())
            {
                loopAnim = PickMoveLoop(horizSpeedSq, intentMoving, EAnimation.Swim, EAnimation.SwimIdle);
            }
            else if (fallReady)
            {
                loopAnim = EAnimation.Fall;
            }
            else
            {
                loopAnim = PickMoveLoop(horizSpeedSq, intentMoving, EAnimation.Run, EAnimation.Idle);
            }
        }
        StringName loopName = mobData.GetAnimationName(loopAnim);
        // Per-individual idle override: NPCs sharing one MobData each rest in a
        // distinct pose (neutral / happy / nervous / …). Falls back to the
        // species idle binding if this rig's library lacks the override clip.
        if (loopAnim == EAnimation.Idle && _simState.IdleAnimation != default
            && _animator.HasAnimation(_simState.IdleAnimation))
        {
            loopName = _simState.IdleAnimation;
        }
        // HasAnimation is a string-keyed lookup through the AnimationPlayer's
        // libraries — a marshaled call that answers the same thing every tick,
        // since a mob's animation set is fixed once its model is bound. Cache
        // the answer per resolved name. Play() itself still runs every tick: it
        // no-ops internally on an unchanged clip, but must stay outside this
        // gate so a one-shot that stole CurrentAnimation resumes the loop when
        // it ends.
        if (loopName != _lastLoopName)
        {
            _lastLoopName = loopName;
            _lastLoopNamePlayable = loopName != default && _animator.HasAnimation(loopName);
        }
        if (_lastLoopNamePlayable)
        {
            _animator.Play(loopName);
        }
        if (debugLoco)
        {
            locomotionDebug.loopAnim = loopAnim;
            locomotionDebug.requestedClip = _animator.CurrentAnimation;
            locomotionDebug.playingClip = _animator.player?.AssignedAnimation;
        }

        // Status retiming is gated per-anim by AnimationData — only loops
        // authored with affectedBySpeedMultiplier track statusAnimMul. Idle /
        // fall / burrow / dead / dizzy default to authored speed.
        if (mobData.IsAnimationSpeedAffected(loopAnim))
        {
            // Retime the move cycle to the terrain speed scalar (foliage + ground
            // block) so a mud-slowed / road-hastened stride doesn't foot-slide and
            // its footstep events slow down or speed up with it. Floored so a very
            // slow surface still reads as walking, not a freeze.
            float moveAnimSpeed = Mathf.Clamp(_terrainSpeed, MinMoveAnimSpeed, MaxMoveAnimSpeed);
            _animator.effectSpeedMultiplier = ComposeStat(EStat.AnimSpeed) * moveAnimSpeed;
        }

        // Drive the anim-audio loop off the same loopAnim. Burrowing mobs
        // are mid-dig and shouldn't simultaneously hum the surface idle, so
        // the burrow flags suppress the anim-loop entirely until they
        // resurface.
        PackedScene animLoopTarget = null;
        if (alive && !burrowing && !burrowed)
        {
            // The idle loop is gated to a per-species time-of-day window
            // (MobData.IsIdleLoopActiveAt) and a rain ceiling (idleLoopMaxRain)
            // so e.g. sparrows only chirp during the day and clam up once it's
            // more than a drizzle; the move/swim loops play regardless.
            if (loopAnim == EAnimation.Idle)
            {
                if (mobData.IsIdleLoopActiveAt(_world?.WorldState?.TimeOfDay01 ?? 0.0)
                    && (_world?.CurrentRainAmount() ?? 0f) <= mobData.idleLoopMaxRain)
                {
                    animLoopTarget = _idleLoopFx;
                }
            }
            else if (loopAnim == EAnimation.Run) animLoopTarget = _runLoopFx;
            else if (loopAnim == EAnimation.SwimIdle) animLoopTarget = _swimIdleLoopFx;
        }
        UpdateAnimLoop(animLoopTarget);
    }

    // Swap the active anim-loop wholesale on state change. No-op when target
    // matches the currently-playing scene, so this is safe to call every frame.
    private void UpdateAnimLoop(PackedScene scene)
    {
        if (scene == _animLoopScene)
        {
            return;
        }
        // Only profiled on actual transitions so `calls` reflects loop churn,
        // not the (expected-cheap) per-frame no-op path. A high call count
        // here at high mob density is the smoking gun for state oscillation
        // — every swap tears down + spawns a fresh Fx (instantiate, AddChild,
        // wire audio + particles).
        using var _profSwap = Profiler.Sample("Mob.UpdateAnimLoop.Swap");
        if (!CVars.debugMobAnimLoopFx.Value)
        {
            _animLoopScene = scene;
            return;
        }
        if (_animLoopFx != null)
        {
            _animLoopFx.Stop();
            _animLoopFx = null;
        }
        if (scene != null)
        {
            _animLoopFx = Fx.Create(scene, this, Vector3.Zero);
        }
        _animLoopScene = scene;
    }

    // Hysteresis on the move-vs-idle pick — see Player.PickMoveLoop. Mob
    // navigators apply impulses every tick, so the body sits near the
    // friction floor a lot; without the dead band, idle/run flicker
    // every other frame.
    const float MoveLoopEnterSpeedSq = 0.01f;     // 0.1 m/s
    const float MoveLoopExitSpeedSq = 0.0001f;    // 0.01 m/s
    // A mob with an active nav goal moving slower than this counts as pinned,
    // not progressing — feeds the run-in-place stuck-grace in UpdateAnimation.
    const float StuckRunSpeedSq = 0.0025f;        // 0.05 m/s
    // How long a pinned-but-intent-moving mob tolerates the run anim before it
    // drops to idle. Long enough to ride out a momentary collision bump, short
    // enough that a genuinely wedged mob stops running on the spot promptly.
    const ulong StuckRunGraceMs = 300;
    private EAnimation PickMoveLoop(float speedSq, bool intentMoving, EAnimation moveAnim, EAnimation idleAnim)
    {
        if (intentMoving || speedSq > MoveLoopEnterSpeedSq)
        {
            return moveAnim;
        }
        if (speedSq < MoveLoopExitSpeedSq)
        {
            return idleAnim;
        }
        // Hold-current band — compare the animator's currently-playing clip
        // against each candidate's authored name to decide which side of the
        // band to stick to.
        StringName current = _animator.CurrentAnimation;
        if (current == mobData.GetAnimationName(moveAnim))
        {
            return moveAnim;
        }
        if (current == mobData.GetAnimationName(idleAnim))
        {
            return idleAnim;
        }
        return idleAnim;
    }

    // Cheap voxel sample at the body's feet — same data the ripple emitter
    // already reads. Used by UpdateAnimation to pick swim vs run; we don't
    // need the full surface-Y scan here, only "is the mob standing in water".
    private bool IsInWater()
    {
        WorldState ws = _world?.WorldState;
        if (ws == null)
        {
            return false;
        }
        Vector3 pos = GlobalPosition;
        return Blocks.IsWater(ws.GetBlockWorld(
            Mathf.FloorToInt(pos.X),
            Mathf.FloorToInt(pos.Y),
            Mathf.FloorToInt(pos.Z)));
    }

    // Local water "muddiness" (ZoneData.WaterOpacity, 0 = glassy → 1 = opaque)
    // for the chunk this mob stands in — the signal behind water-clarity
    // camouflage. Reads the chunk's dominant zone directly (no kernel blend;
    // the per-chunk zone is plenty for a perception scalar). 0 when no zone
    // data is loaded.
    private float LocalWaterMuddiness()
    {
        WorldState ws = _world?.WorldState;
        if (ws?.Zones == null || ws.Zones.Length == 0)
        {
            return 0f;
        }
        Vector3 pos = GlobalPosition;
        ChunkState chunk = ws.GetChunk(new Vector3I(
            Mathf.FloorToInt(pos.X / ChunkState.SIZE),
            Mathf.FloorToInt(pos.Y / ChunkState.SIZE),
            Mathf.FloorToInt(pos.Z / ChunkState.SIZE)));
        if (chunk == null)
        {
            return 0f;
        }
        int zi = chunk.ZoneIndex;
        if (zi < 0 || zi >= ws.Zones.Length)
        {
            return 0f;
        }
        return ws.Zones[zi].Data?.waterOpacity ?? 0f;
    }

    // Set _swimming when the contiguous water column at this mob's XZ is
    // at least swimDepthThreshold voxels deep. Walks the column up and
    // down from the feet voxel so the decision is independent of where the
    // mob currently sits within the column: a mob that's just splashed in
    // and hasn't risen to the surface yet still tests as swimming because
    // the column it landed in is deep. Probing only below feet (the prior
    // approach) failed at the seafloor — the voxel below is the floor, so
    // _swimming never turned on and buoyancy never fired. Matches the
    // pathfinder's wade/swim cost split in WalkabilityGrid.SampleColumn.
    private void UpdateWaterState()
    {
        WorldState ws = _world?.WorldState;
        MobData md = _simState?.MobData;
        if (ws == null || md == null)
        {
            _swimming = false;
            return;
        }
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
        int bottomY = fy;
        while (Blocks.IsWater(ws.GetBlockWorld(fx, bottomY - 1, fz)))
        {
            bottomY--;
        }
        int columnDepth = topY - bottomY + 1;
        int thresholdVoxels = Mathf.Max(1, Mathf.FloorToInt(md.swimDepthThreshold));
        _swimming = columnDepth >= thresholdVoxels;
        if (_swimming)
        {
            _waterSurfaceY = topY + 1;
        }
    }

    // Circumstantial wetness for mobs. Drives the SAME shared status_wet
    // ContinuousArm meter the player does (Player.TickWetEffect) — identical
    // arm/disarm mechanism, so the effect means the same thing on both — and
    // differs only in the input signal: a mob is wet ONLY while its current
    // situation makes it so (feet in water / swimming, or standing in the open
    // under rain), and snaps to fully wet INSTANTLY rather than soaking in on a
    // curve. Leaving the water / rain drains the meter over mobWetDrySeconds; the
    // meter's disarm hysteresis is the anti-flicker grace, so a mob straddling a
    // water edge (re-snapped to full each in-water tick) never blinks wet/dry.
    // Call after UpdateWaterState so _swimming reflects this tick.
    private void UpdateMobWet(float dt)
    {
        SimData simData = _world?.SimData;
        StatusEffectData wet = simData?.mobWetStatusEffect;
        if (wet == null)
        {
            return;
        }
        bool inWater = _swimming || IsInWater();
        bool rainedOn = !inWater && RainedOn();
        _statusEffects.SetFireExposure(inWater, _world.RainBurnOutSpeed(rainedOn ? 1f : 0f));
        float delta;
        if (inWater || rainedOn)
        {
            // Snap the meter to full so the effect arms this tick — mobs are
            // instantly wet in water or rain, no gradual soak.
            delta = 1f - _statusEffects.GetBuildup(wet);
        }
        else
        {
            // Dry circumstance: drain toward 0 over mobWetDrySeconds. The disarm
            // hysteresis releases the effect once the meter passes disarmThreshold.
            delta = simData.mobWetDrySeconds > 0f ? -dt / simData.mobWetDrySeconds : -1f;
        }
        if (delta != 0f)
        {
            _statusEffects.AddBuildup(wet, delta);
        }
    }

    // True when soaking rain is actually reaching this mob: light-or-heavier
    // rain AND enough open sky overhead (a roof / dense canopy / cave ceiling
    // shelters it). Drizzle is too fine to wet a mob, matching the player's
    // wet-status gate. The boolean counterpart of the player's RainExposure01
    // gate — mob wetness is all-or-nothing, so this is a threshold not a ramp.
    private bool RainedOn()
    {
        ERainTier rainTier = SkyController.Current?.Palette.RainTier ?? ERainTier.None;
        if (rainTier < ERainTier.Light)
        {
            return false;
        }
        float sky01 = _world?.WorldState?.GetStandingRainExposure01(GlobalPosition) ?? 0f;
        return sky01 >= (_world?.SimData?.mobWetRainSkyThreshold ?? 0.5f);
    }

    // Darkness creatures (slimes) burn in direct sunlight. Rather than a bespoke
    // damage path, sun exposure just feeds buildup into the shared sunburn status
    // (SimData.mobSunburnStatusEffect, the same fire DoT + flame FX a flaming
    // weapon applies) — the status controller then owns the ignite, the damage,
    // the once-per-second HUD rollup, and the burn-out. Buildup rate is the mob's
    // sunburnBuildupPerSecond scaled by Sim.SunBurnExposure (sun elevation ×
    // open-sky exposure — the SHARED "where the sun burns" the darkness-dwell and
    // spawn gates also read), so it only ignites in the open by day and partial
    // shade is slower; leaving the sun stops the fuel and the status decays out.
    private void TickSunburn(float dt)
    {
        float rate = mobData?.sunburnBuildupPerSecond ?? 0f;
        StatusEffectData sunburn = _world?.SimData?.mobSunburnStatusEffect;
        if (rate <= 0f || sunburn == null || !alive || _statusEffects == null)
        {
            return;
        }
        float burn = _world.SunBurnExposure(GlobalPosition);
        if (burn > 0f)
        {
            _statusEffects.AddBuildup(sunburn, rate * burn * dt);
        }
    }

    // Anti-cheese: while the player stands in a safety zone, every wounded
    // hostile regenerates toward full so the player can't dart in and out of a
    // zone to whittle a tough enemy down over multiple pop-ins. Applies to any
    // live, non-player-allied dangerous mob (not just ones aware of the player).
    // Scaled by CVars.timeScale so slow-mo doesn't accelerate the regen relative
    // to the sim clock, matching TickDirtyEffect's convention.
    private void TickSafeZoneHeal(float dt)
    {
        if (!alive || mobData == null || !mobData.dangerous)
        {
            return;
        }
        if (health >= maxHealth || Teams.AreAllied(ActorTeam, ETeam.Player))
        {
            return;
        }
        if (_world?.player?.IsSafe != true)
        {
            return;
        }
        float rate = _world.SimData?.safeZoneEnemyHealFractionPerSecond ?? 0f;
        if (rate <= 0f)
        {
            return;
        }
        health = Mathf.Min(maxHealth, health + rate * maxHealth * dt * CVars.timeScale.Value);
    }

    // ---- Dormancy ------------------------------------------------------------
    // A settled mob with nothing to react to hands its _PhysicsProcess and
    // _Process back to the engine and is ticked by Sim instead, at the
    // perception rate, with the time accumulated since its last tick. It is the
    // SAME tick, so nothing about what the mob does changes — only how often.
    // The engine callbacks themselves were most of what an idle mob cost.
    // Anything that needs frame rate on a settled mob must fail CanGoDormant,
    // or it will quietly run at 10 Hz. Hits and impulses Wake() at once; any
    // other change is caught by the next dormant tick (≤ 0.1 s).
    private bool _dormant;
    private bool _fullTickRan;
    private bool _turnedThisTick;
    private bool _visibilitySettled;
    // Owned by Sim's dormant list.
    public float DormantAccumulator;
    public int DormantIndex = -1;

    public bool IsDormant => _dormant;

    private bool CanGoDormant()
    {
        if (!CVars.debugMobDormant.Value || !_fullTickRan || !alive || !Freeze)
        {
            return false;
        }
        if (Mantling || burrowing || burrowed || _vanishing || _reappearing
            || _turnedThisTick || !_visibilitySettled)
        {
            return false;
        }
        if (_simState.KnockbackTime > 0f || _simState.MotionTime > 0f || _simState.HitstunTime > 0f)
        {
            return false;
        }
        if ((_runner != null && _runner.IsBusy) || IsEngaging
            || IsScriptMoving || IsScriptFollowing || _holdAt.HasValue)
        {
            return false;
        }
        // The brain is between decisions; an expired suspend means it wants to
        // act now.
        if (_simState.SuspendAITimeMs <= _world.GameTimeMs)
        {
            return false;
        }
        // Status timers would integrate fine at 10 Hz, but their loop fx and
        // DoT feedback are frame-rate presentation.
        if (_statusEffects != null && _statusEffects.StatusEffects.Count > 0)
        {
            return false;
        }
        PerceptionState[] targets = _simState.PerceptionTargets;
        for (int i = 0; i < targets.Length; i++)
        {
            if (targets[i].triggered)
            {
                return false;
            }
        }
        return true;
    }

    private void GoDormant()
    {
        _dormant = true;
        SetPhysicsProcess(false);
        SetProcess(false);
        _world.AddDormantMob(this);
    }

    public void Wake()
    {
        if (!_dormant)
        {
            return;
        }
        _dormant = false;
        SetPhysicsProcess(true);
        SetProcess(true);
        _world.RemoveDormantMob(this);
    }

    // Called by Sim for a dormant mob, `delta` being the time since its last tick.
    public void TickDormant(double delta)
    {
        TickPhysics(delta);
        TickVisuals(delta);
        if (!CanGoDormant())
        {
            Wake();
        }
    }

    // A water-bound mob is at home in water: the current never carries it. Idle,
    // it holds station; swimming, it holds its course and the current only
    // changes its progress (see the swim steering). Anything that can walk is
    // a visitor and drifts with the current.
    private bool HoldsStationInWater => !_simState.MobData.CanTraverseLand;

    // Mirrors Player.ApplyWaterPhysics but applies forces as impulses
    // because Mob is a RigidBody3D. Buoyancy + a vertical drag damp the
    // mob to the water surface; horizontal velocity is dragged toward the
    // local current, or toward rest for a mob that HoldsStationInWater.
    // The sink-speed clamp is a direct LinearVelocity write — that path only
    // triggers above the auto-freeze threshold so it doesn't fight the idle
    // freeze.
    private void ApplyWaterPhysics(float dt)
    {
        MobData md = _simState.MobData;
        Vector3 pos = GlobalPosition;
        Vector3 vel = LinearVelocity;
        Vector3 deltaVel = Vector3.Zero;

        // While hauling out onto a bank (TryWaterExit set the climb velocity
        // this tick) buoyancy yields the vertical axis — otherwise the
        // above-surface down-push and the vertical drag would cancel the climb
        // and the mob would bob against the bank forever. Horizontal current
        // drag still applies so the exit reads as moving through water.
        if (!_exitingWater)
        {
            // A symmetric spring toward swimDepth below the surface: below it
            // the mob is pushed up, above it pushed back down, so a deep swimmer
            // never breaches.
            float targetY = _waterSurfaceY - md.swimDepth;
            float depthBelowSurface = targetY - pos.Y;
            if (depthBelowSurface > 0f)
            {
                deltaVel.Y += Mathf.Min(depthBelowSurface, 1f) * md.buoyancyAcceleration * dt;
            }
            else
            {
                deltaVel.Y -= md.buoyancyAcceleration * 0.5f * dt;
            }

            deltaVel.Y -= vel.Y * md.waterDrag * dt;
        }

        // Swimming under power, the steering has already set the horizontal
        // velocity, current included.
        bool holdsStation = HoldsStationInWater;
        if (!(holdsStation && _groundSteering))
        {
            Vector3 drift = holdsStation ? Vector3.Zero : _world.WorldState.SampleWaterCurrent(pos);
            deltaVel.X += (drift.X - vel.X) * md.waterCurrentDrag * dt;
            deltaVel.Z += (drift.Z - vel.Z) * md.waterCurrentDrag * dt;
        }

        // The water's own push, like gravity, is not a disturbance: it goes
        // straight to the body rather than through ApplyImpulse, which would
        // mark the tick as pushed and keep a floating mob from ever settling.
        // The caller skips this while frozen, so there is nothing to unfreeze.
        if (deltaVel != Vector3.Zero)
        {
            ApplyCentralImpulse(deltaVel * Mass);
        }

        if (!_exitingWater && LinearVelocity.Y < -md.waterSinkSpeed)
        {
            Vector3 v = LinearVelocity;
            LinearVelocity = new Vector3(v.X, -md.waterSinkSpeed, v.Z);
        }
    }

    // Flight locomotion for canFly mobs while airborne (gravity is disabled by
    // the caller). Drives all three axes via a single impulse toward a desired
    // velocity: horizontal steering toward the path target, a vertical spring
    // onto the hover altitude, and a wind bias from the baked air-current field.
    private void ApplyFlightPhysics(float delta, in AIOutput aiOutput, float statusMoveMul, ref float? targetYaw)
    {
        MobData md = _simState.MobData;
        Vector3 pos = GlobalPosition;
        Vector3 currentVel = LinearVelocity;

        // Local baked air current at the bird, feeding the along-heading speed
        // modulation below.
        Vector3 wind = _world?.WorldState?.GetWindVelocityWorld(
            Mathf.FloorToInt(pos.X), Mathf.FloorToInt(pos.Y), Mathf.FloorToInt(pos.Z)) ?? Vector3.Zero;
        Vector3 windXZ = new Vector3(wind.X, 0f, wind.Z);

        // Horizontal steering toward the path target (XZ only).
        Vector3 desiredHoriz = Vector3.Zero;
        if (aiOutput.pathTarget.HasValue)
        {
            Vector3 toTarget = aiOutput.pathTarget.Value - pos;
            toTarget.Y = 0f;
            float dist = toTarget.Length();
            float arrivalDist = Mathf.Max(aiOutput.pathSuccessDistance, 0.1f);
            if (dist > 0.01f)
            {
                Vector3 dir = toTarget / dist;
                float speedScale = Mathf.Clamp(dist / (arrivalDist + 1f), 0f, 1f);
                // Wind acts on a flier ONLY along its own heading: the component
                // of the local current in the direction of travel (dir · windXZ,
                // m/s) scales cruise speed by windInfluence per m/s, clamped
                // symmetrically to ±windFlySpeedCap. A tailwind speeds the bird
                // up, a headwind slows it down, and at the default cap a
                // headwind floors it at 50% of flySpeed. Deliberately no lateral
                // term — blending the raw current into the desired velocity blew
                // fliers sideways off their heading, and since yaw follows the
                // steering direction the mob then visibly crabbed. A flier is
                // under power and holds its course; only its progress varies.
                float windAlong = dir.Dot(windXZ);
                float windSpeedFactor = Mathf.Clamp(
                    windAlong * md.windInfluence, -md.windFlySpeedCap, md.windFlySpeedCap);
                float effectiveFlySpeed = md.flySpeed * (1f + windSpeedFactor);
                desiredHoriz = dir * effectiveFlySpeed * aiOutput.speed * speedScale * statusMoveMul;
                if (!targetYaw.HasValue && dist > arrivalDist)
                {
                    targetYaw = Mathf.Atan2(dir.X, dir.Z);
                }
            }
        }

        // Vertical: spring toward the target altitude. An absolute target Y
        // (aiOutput.flyTargetY — aerial combat anchoring hover to the player's
        // own elevation) takes precedence and is merely clamped just above the
        // local surface and below any ceiling; otherwise we use the terrain-
        // relative look-ahead/ceiling-aware altitude (flyAltitude / hoverHeight).
        float targetY;
        if (aiOutput.flyTargetY.HasValue)
        {
            targetY = ClampAbsoluteFlightAltitude(pos, aiOutput.flyTargetY.Value);
        }
        else if (aiOutput.flyAltitude.HasValue)
        {
            targetY = ComputeFlightAltitude(pos, currentVel, aiOutput.flyAltitude.Value);
        }
        else if (md.FliesSolid && aiOutput.pathTarget.HasValue
            && _navigator != null && _navigator.CurrentState == MobNavigator.State.Goto)
        {
            // A solid flier following a Goto route tracks the route's surface Y
            // (the waypoint carries the surface of the cell it steers over) plus
            // hoverHeight, so the path's descent into a cave — and climb back out
            // — carries the flier's altitude with it, instead of the terrain
            // spring pinning it above the roof. Clamped into the local flyable
            // band like an absolute anchor. Plain Wander keeps the look-ahead
            // spring below so it still rises over hills ahead while patrolling.
            targetY = ClampAbsoluteFlightAltitude(pos, aiOutput.pathTarget.Value.Y + md.hoverHeight);
        }
        else
        {
            targetY = ComputeFlightAltitude(pos, currentVel, md.hoverHeight);
        }

        // Reactive unstick for a solid flier: straight-line hover steering has no
        // horizontal obstacle avoidance, so a flier whose heading points into a
        // cliff (or under an overhang lip) just pins against it. When pinned,
        // override the altitude target to climb over — or duck out from under a
        // ceiling — until it clears. Suppressed during an intentional descent so
        // it never fights a dive into a cave.
        if (md.FliesSolid)
        {
            targetY = ApplyFlightUnstick(pos, targetY, desiredHoriz, currentVel, delta, md);
        }
        float desiredVy = Mathf.Clamp((targetY - pos.Y) * md.hoverStiffness, -md.verticalSpeed, md.verticalSpeed);

        Vector3 desiredVel = new Vector3(desiredHoriz.X, desiredVy, desiredHoriz.Z);
        ApplyImpulse((desiredVel - currentVel) * Mass);
    }

    // How long a solid flier must be pinned before the escape kicks in — long
    // enough that a momentary graze doesn't jerk it upward, short enough that a
    // real snag reads as an immediate climb.
    private const float FlightStuckTriggerSeconds = 0.2f;
    // A branch altitude target this far below the flier means it's intentionally
    // descending (diving into a cave); the unstick stands down so it never fights
    // its own dive.
    private const float FlightDiveGuard = 2f;
    // Vertical gap to the ceiling above which "climb over" is viable; at or below
    // it the flier is wedged under an overhang and drops out instead.
    private const float FlightUnstickHeadroom = 2f;

    // Reactive obstacle escape for a FliesSolid flier. When the flier intends to
    // move horizontally but collision holds it near-stationary, it's pinned on
    // terrain the straight-line steering can't route around. Return an overridden
    // altitude target that climbs over the obstacle (headroom above) or ducks
    // down and back out (wedged under an overhang), escalating with time-stuck so
    // it always eventually clears. Returns the unchanged target when not pinned.
    private float ApplyFlightUnstick(Vector3 pos, float branchTargetY, Vector3 desiredHoriz, Vector3 vel, float delta, MobData md)
    {
        float intendHoriz = new Vector2(desiredHoriz.X, desiredHoriz.Z).Length();
        float actualHoriz = new Vector2(vel.X, vel.Z).Length();
        // Diving on purpose (branch target well below us) keeps the escape off so
        // it can't fight a cave entry, where scraping the rim would read as pinned.
        // Hysteretic: the guard only blocks STARTING an escape — once we're
        // already climbing a cliff, ignore it so cresting above the target's own
        // elevation (which momentarily looks like a dive) doesn't stall the climb.
        bool alreadyEscaping = _flightStuckSeconds >= FlightStuckTriggerSeconds;
        bool diving = !alreadyEscaping && branchTargetY < pos.Y - FlightDiveGuard;
        bool pinned = !diving && intendHoriz > 0.5f && actualHoriz < intendHoriz * 0.3f;
        if (!pinned)
        {
            // Decay faster than it accrues so a brief graze clears quickly.
            _flightStuckSeconds = Mathf.Max(0f, _flightStuckSeconds - delta * 3f);
            return branchTargetY;
        }
        _flightStuckSeconds += delta;
        if (_flightStuckSeconds < FlightStuckTriggerSeconds)
        {
            return branchTargetY;
        }

        WorldState ws = _world?.WorldState;
        int ceiling = ws != null
            ? CeilingYAbove(ws, Mathf.FloorToInt(pos.X), Mathf.FloorToInt(pos.Y) + 1, Mathf.FloorToInt(pos.Z))
            : int.MaxValue;
        // Escape distance grows the longer we stay stuck, so a tall cliff is
        // cleared instead of the flier plateauing partway up.
        float escape = md.hoverHeight + (_flightStuckSeconds - FlightStuckTriggerSeconds) * md.verticalSpeed;
        if (ceiling == int.MaxValue || ceiling - pos.Y > FlightUnstickHeadroom)
        {
            float cap = ceiling == int.MaxValue ? float.MaxValue : ceiling - 1f;
            return Mathf.Min(Mathf.Max(branchTargetY, pos.Y + escape), cap);
        }
        return Mathf.Min(branchTargetY, pos.Y - escape);
    }

    // Target flight altitude (world Y) for a bird at `pos` heading along `vel`:
    // the higher of the surface directly below and a look-ahead sample, plus
    // hoverHeight, capped just below any ceiling overhead and floored just
    // above the surface so the bird neither clips terrain nor dives into it.
    private float ComputeFlightAltitude(Vector3 pos, Vector3 vel, float hoverHeight)
    {
        WorldState ws = _world?.WorldState;
        if (ws == null)
        {
            return pos.Y;
        }
        int wx = Mathf.FloorToInt(pos.X);
        int wy = Mathf.FloorToInt(pos.Y);
        int wz = Mathf.FloorToInt(pos.Z);

        // Highest surface across our own column and several successive samples
        // along the flight heading. Two things keep the bird off cliff faces:
        // (1) multiple samples (not just one) so a cliff edge can't slip
        // between them, and (2) each column is scanned from well ABOVE the bird
        // downward, so terrain taller than the bird's current altitude is found
        // — scanning only downward from the bird missed rising cliffs entirely
        // and let it push into the wall.
        // Swimmers may land on (and hover over) water, so its surface counts as
        // ground; non-swimmers see through it to the bed below.
        bool waterIsSurface = _simState.MobData.CanSwim;
        int surfHere = SurfaceTopAt(ws, wx, wz, wy, waterIsSurface);
        int surfMax = surfHere;
        Vector2 heading = new Vector2(vel.X, vel.Z);
        if (heading.LengthSquared() > 0.04f)
        {
            heading = heading.Normalized();
            for (int i = 1; i <= FlightLookAheadSamples; i++)
            {
                float d = _simState.MobData.flightLookAhead * i / FlightLookAheadSamples;
                int ax = Mathf.FloorToInt(pos.X + heading.X * d);
                int az = Mathf.FloorToInt(pos.Z + heading.Y * d);
                surfMax = Mathf.Max(surfMax, SurfaceTopAt(ws, ax, az, wy, waterIsSurface));
            }
        }

        float target = surfMax + hoverHeight;
        int ceiling = CeilingYAbove(ws, wx, wy + 1, wz);
        if (ceiling != int.MaxValue)
        {
            target = Mathf.Min(target, ceiling - 1f);
        }
        return Mathf.Max(target, surfHere + 1f);
    }

    // Clamp a behavior-requested absolute world Y into the column's flyable
    // band: no lower than just above the local surface (so anchoring to a
    // ground-level target still leaves ~1 voxel of clearance — this is what
    // turns "hover at the player's height" into "...or at least 1m up") and no
    // higher than just below any ceiling. No terrain look-ahead here: an
    // aerial combatant circling a fixed target shouldn't have its anchored
    // height lifted by a nearby rise the way a cruising traveller does.
    private float ClampAbsoluteFlightAltitude(Vector3 pos, float requestedY)
    {
        WorldState ws = _world?.WorldState;
        if (ws == null)
        {
            return requestedY;
        }
        int wx = Mathf.FloorToInt(pos.X);
        int wy = Mathf.FloorToInt(pos.Y);
        int wz = Mathf.FloorToInt(pos.Z);
        bool waterIsSurface = _simState.MobData.CanSwim;
        // The floor under the flier, scanned down from its own voxel. Not
        // SurfaceTopAt, which starts well ABOVE it (to see a cliff ahead): in a
        // cave that finds the hill over the roof and lifts the flier through it.
        int surfHere = FloorTopBelow(ws, wx, wz, wy, waterIsSurface);
        float target = Mathf.Max(requestedY, surfHere + 1f);
        int ceiling = CeilingYAbove(ws, wx, wy + 1, wz);
        if (ceiling != int.MaxValue)
        {
            target = Mathf.Min(target, ceiling - 1f);
        }
        return target;
    }

    // Number of look-ahead columns sampled along the flight heading (in
    // addition to the bird's own column), spread evenly out to flightLookAhead.
    private const int FlightLookAheadSamples = 4;
    // How far above / below the bird a surface scan looks. Starting above the
    // bird is what lets a rising cliff (terrain taller than the bird) register
    // so the bird climbs over it instead of into it.
    private const int FlightSurfaceLookUp = 32;
    private const int FlightSurfaceLookDown = 64;

    // Highest landable voxel's top face in column (wx, wz), scanning from
    // FlightSurfaceLookUp above centerY downward. Solid is always landable;
    // Water counts only when includeWater (the flier can swim), so swimmers
    // hover over and land on the water surface while others see the bed below.
    // Returns the lower bound if the column has nothing landable (open chasm /
    // unloaded), which simply doesn't raise the altitude target.
    private static int SurfaceTopAt(WorldState ws, int wx, int wz, int centerY, bool includeWater)
    {
        int startY = centerY + FlightSurfaceLookUp;
        int minY = centerY - FlightSurfaceLookDown;
        for (int y = startY; y > minY; y--)
        {
            int v = ws.GetBlockWorld(wx, y, wz);
            if (Blocks.IsSolid(v) || (includeWater && Blocks.IsWater(v)))
            {
                return y + 1;
            }
        }
        return minY;
    }

    // Top face of the first landable voxel at or below fromY in column (wx, wz),
    // or the scan's lower bound if there is none.
    private static int FloorTopBelow(WorldState ws, int wx, int wz, int fromY, bool includeWater)
    {
        int minY = fromY - FlightSurfaceLookDown;
        for (int y = fromY; y > minY; y--)
        {
            int v = ws.GetBlockWorld(wx, y, wz);
            if (Blocks.IsSolid(v) || (includeWater && Blocks.IsWater(v)))
            {
                return y + 1;
            }
        }
        return minY;
    }

    // Scan upward from startY for the first solid voxel; return the Y of its
    // bottom face, or int.MaxValue if none within MaxScan (open sky).
    private static int CeilingYAbove(WorldState ws, int wx, int startY, int wz)
    {
        const int MaxScan = 16;
        for (int y = startY; y < startY + MaxScan; y++)
        {
            if (Blocks.IsSolid(ws.GetBlockWorld(wx, y, wz)))
            {
                return y;
            }
        }
        return int.MaxValue;
    }

    // Land a flying mob on `perch`: claim it, freeze the body so it rests there
    // without falling (perches sit on branches / ledges with no collider), and
    // snap onto the perch's landing point. The point is a static 3D marker, so a
    // single placement holds — facing is then driven by BehaviorPerch through
    // AIOutput.yaw.
    public void SettleOnPerch(Perch perch)
    {
        if (perch == null)
        {
            return;
        }
        _claimedPerch = perch;
        perch.TryClaim(this);
        _perched = true;
        LinearVelocity = Vector3.Zero;
        Freeze = true;
        GlobalPosition = perch.WorldPosition;
    }

    // Take off / abandon the current perch: stop tracking, unfreeze the body,
    // and release the claim. Safe to call when not perched. Called on flight
    // takeoff and on any teardown so the perch frees up for another bird.
    public void LeavePerch()
    {
        _perched = false;
        if (Freeze)
        {
            Freeze = false;
        }
        if (_claimedPerch != null)
        {
            _claimedPerch.Release(this);
            _claimedPerch = null;
        }
    }

    // Relocate the body to a new world position in one shot: zero the velocity
    // so the physics engine doesn't carry momentum across the jump, move the
    // node, and write the new position straight into the persistent sim state.
    // Used by the companion chunk-unload rescue (Sim.RescueCompanion) to move
    // a pet that would otherwise be destroyed with its evicting chunk. Mirrors
    // the perch-claim teleport pattern (LinearVelocity zero + GlobalPosition set).
    //
    // fadeIn drops _visibility to 0 so the body dithers back in over
    // VisibilityFadeTime (the same pixelated reveal a discovered mob plays) —
    // used by the companion catch-up rescue so a pet that lands on-screen
    // resolves in rather than popping.
    public void Teleport(Vector3 worldPos, bool fadeIn = false)
    {
        LinearVelocity = Vector3.Zero;
        GlobalPosition = worldPos;
        if (_simState != null)
        {
            _simState.WorldPosition = Position;
        }
        if (fadeIn)
        {
            _visibility = 0f;
        }
    }

    // Set by Sim.ResetSpawns before it queue-frees this mob for a full
    // spawn-state reset. The despawn's TreeExiting fires at end of frame — AFTER
    // the reset has already rewritten the sim state to the spawn transform — so
    // sync-back must be suppressed or it would clobber the reset with the mob's
    // live (drifted, wounded) position.
    private bool _syncSuppressed;

    public void SuppressSyncForReset()
    {
        _syncSuppressed = true;
    }

    // The encounter is over on both sides, so the mob may leave the world without
    // anyone seeing it go: the player has lost track of it, it has calmed down
    // (perception relaxed to nothing, no search, no pursuit stance), and it is at
    // least `minDistance` away. Shared by every "quietly remove a live mob" rule
    // (Sim.CleanupOffConditionMobs, Sim.SweepStrayMobs).
    public bool IsEncounterCold(Vector3 playerPosition, float minDistance)
    {
        if (playerPerceptionState != EPlayerPerceptionState.Hidden)
        {
            return false;
        }
        if (triggered || investigation != null || IsEngaging)
        {
            return false;
        }
        return (GlobalPosition - playerPosition).LengthSquared() >= minDistance * minDistance;
    }

    // Frees a stray (see Sim.SweepStrayMobs) as if it had walked home: its state
    // is left at its spawn post, not where it was last seen — that spot can lie
    // far outside the home chunk that will next materialize it, past the
    // collision sphere.
    public void DespawnHome()
    {
        if (_simState != null)
        {
            _simState.WorldPosition = _simState.SpawnPosition;
            _simState.RotationY = _simState.SpawnRotationY;
        }
        _syncSuppressed = true;
        QueueFree();
    }

    // Writes the node's current transform back into the persistent sim state so
    // that when this Mob is freed (chunk unload, save), the saved position is
    // current rather than the original spawn position.
    public void SyncToSimState()
    {
        if (_simState == null || _syncSuppressed)
        {
            return;
        }
        _simState.WorldPosition = Position;
        _simState.RotationY = Rotation.Y;
    }


    public override void _Process(double delta)
    {
        base._Process(delta);
        TickVisuals(delta);
    }

    private void TickVisuals(double delta)
    {
        using var _profProcess = Profiler.Sample("Mob.Process");
        _visibilitySettled = false;
        // While vanishing, the fairy orb's own fade owns its visuals; freeze
        // the discovery/HUD visibility updates so they don't fight it.
        if (_vanishing)
        {
            return;
        }
        if (_mesh == null)
        {
            return;
        }

        // Compute target state.
        bool discovered = _simState.DiscoveryState == EPlayerPerceptionState.Discovered && _simState.MemoryTimeMs > _world.GameTimeMs;
        if (CVars.revealMobs.Value)
        {
            discovered = true;
        }
        // The player's own companions and summons are never perception-gated —
        // they stay fully visible regardless of line of sight / memory. A
        // Friendly NPC is NOT: it is discovered and forgotten like any mob.
        bool knownToPlayer = IsKnownToPlayer;
        if (knownToPlayer)
        {
            discovered = true;
        }
        // A fully burrowed mob is underground — it should vanish, not linger as
        // a black memory silhouette. Force the fade-out (the descent while
        // `burrowing` stays visible so the dig-in still reads). The dirt mound
        // marks the spot in its place.
        if (burrowed)
        {
            discovered = false;
        }
        // A corpse the player has actually laid eyes on (CorpseDiscovered) is
        // pinned fully visible — full color, never the black memory silhouette
        // and never dithered out. A motionless body, once seen, is something
        // the player keeps seeing; perception toward it only ever rose (see
        // Mob.UpdatePerception, which early-outs once this latch is set). Mirror
        // the known-to-player treatment: force-visible and always "within visible
        // time" so no silhouette ramps up.
        bool corpseSeen = _simState.DiscoveryState == EPlayerPerceptionState.CorpseDiscovered;
        if (corpseSeen)
        {
            discovered = true;
        }
        // Three-state visibility, driven off discovery:
        //   fully visible  → dithered to full, no silhouette
        //   silhouetted    → still dithered to full, silhouette ramps up
        //                    (player remembers it's there but can't see details)
        //   unknown / memory expired → dither back to 0
        // Step values move toward targets at 1 / VisibilityFadeTime per
        // second so both the pop-in and the transition to/from silhouette
        // are smooth rather than instant.
        // Known-to-player mobs read as fully lit, never the "remembered" black
        // silhouette.
        bool withinVisibleTime = knownToPlayer || corpseSeen || _world.GameTimeMs < _simState.VisibleTimeMs;
        float targetVisibility = discovered ? 1f : 0f;
        // Silhouette target only moves while we WANT to be visible — when
        // fading out, freeze it so a silhouetted mob whose memory just
        // expired stipples OUT as silhouette rather than briefly flashing
        // back to lit colors through the dither as both values race to 0.
        float targetSilhouette = _silhouette;
        if (targetVisibility >= 1f)
        {
            targetSilhouette = withinVisibleTime ? 0f : 1f;
        }
        float step = (float)delta / VisibilityFadeTime;
        _visibility = Mathf.MoveToward(_visibility, targetVisibility, step);
        _silhouette = Mathf.MoveToward(_silhouette, targetSilhouette, step);
        _visibilitySettled = _visibility == targetVisibility && _silhouette == targetSilhouette;

        bool meshVisibleTarget = _visibility > 0f && CVars.debugMobVisible.Value;
        bool hudVisibleTarget = CVars.debugMobHud.Value;
        bool castsShadowTarget = _visibility > 0f && CVars.debugMobShadows.Value;

        // Push to Godot only when something actually changed. Each setter is
        // a managed→native marshal that pushes uniform updates / dirties the
        // transform, so skipping them on stable frames is the bulk of the
        // win. The cached "_last*Init" pairs force the first frame through
        // regardless of value so initial state is always applied.
        if (!_lastMeshVisibleInit || meshVisibleTarget != _lastMeshVisible)
        {
            _mesh.Visible = meshVisibleTarget;
            _lastMeshVisible = meshVisibleTarget;
            _lastMeshVisibleInit = true;
        }
        // Status-effect loop fx parent to the mob root (a sibling of _mesh, not
        // under it), so hiding the mesh doesn't hide them. Gate them on the body
        // actually being seen as a live mesh — drawn AND within the line-of-sight
        // window — so a culled or remembered-silhouette mob carries no live flame.
        _statusEffects?.SetLoopFxVisible(meshVisibleTarget && withinVisibleTime);
        // Animation cull + cost diagnostic. freezable = not rendered AND in a
        // stationary loop (no footstep events to miss). mob_anim 0 freezes EVERY
        // mob (measures the total animation-cost ceiling); debug_mob_anim_cull gates the
        // idle-only cull. The counters report how many mobs each frame are
        // actually frozen vs still animating, so the cull's reach is visible.
        // Freeze the skeleton (static pose → Godot skips the per-frame GPU
        // re-skin, the dominant visible-mob cost) for any mob the player can't
        // actually SEE right now. withinVisibleTime is the line-of-sight window
        // (VisibleTimeMs), refreshed only while the mob is in active visual
        // contact — so a discovered-but-occluded/offscreen mob, drawn as a static
        // memory silhouette, stops skinning. That's exactly the wasted work
        // Godot's frustum-only culling leaves in (it skins every in-frustum
        // visible mesh, occluded or not). debug_mob_pose_distance optionally also
        // freezes still-in-sight mobs past a radius.
        bool tooFarToPose = false;
        float poseDist = CVars.debugMobPoseDistance.Value;
        if (poseDist > 0f && _world?.player != null)
        {
            tooFarToPose = (GlobalPosition - _world.player.GlobalPosition).LengthSquared() > poseDist * poseDist;
        }
        // Animate only while the mob is actually being drawn as a live body:
        // within the line-of-sight visible window, or mid-silhouette-fade (the
        // fade reads as motion, so keep skinning while _silhouette ramps —
        // freezing mid-ramp is what made an occluded mob slide as a static
        // pose). Both the fully-remembered (silhouette ramped to black, pinned
        // in place below) AND the never-seen case (silhouette stuck at 0, not
        // within visible time — the bulk of mobs at spawn) then freeze; keying
        // the freeze on fullyRemembered alone let every undiscovered offscreen
        // mob keep skinning.
        bool fullyRemembered = _silhouette >= 1f;
        bool fading = _silhouette > 0f && _silhouette < 1f;
        bool animProcessTarget = !CVars.debugMobAnimCull.Value
            || (!tooFarToPose && (withinVisibleTime || fading));
        // Per-frame census → readable gauges (mob_count / mob_anim_active /
        // mob_anim_frozen). The first mob each process frame publishes the prior
        // frame's tally (one-frame lag) and resets.
        ulong processFrame = Engine.GetProcessFrames();
        if (processFrame != _animCensusFrame)
        {
            Profiler.SetGauge("mob_count", _animCensusActive + _animCensusFrozen);
            Profiler.SetGauge("mob_anim_active", _animCensusActive);
            Profiler.SetGauge("mob_anim_frozen", _animCensusFrozen);
            _animCensusActive = 0;
            _animCensusFrozen = 0;
            _animCensusFrame = processFrame;
        }
        if (animProcessTarget) { _animCensusActive++; } else { _animCensusFrozen++; }
        if (_modelAnimator != null && (!_lastAnimProcessInit || animProcessTarget != _lastAnimProcess))
        {
            _modelAnimator.SetPoseProcessing(animProcessTarget);
            _lastAnimProcess = animProcessTarget;
            _lastAnimProcessInit = true;
        }
        // Position pin, paired with the pose freeze above: a fully-black, still-
        // alive mob is a "last seen here" memory marker. Decouple the visual
        // wrapper (_visuals — model mesh + HudAnchor — or _mesh on species without
        // one) from the body (TopLevel) and hold the world pose it had when it
        // went black, so the live body simulates on invisibly without dragging the
        // frozen silhouette (or its HUD) with it. Releasing (LOS regained, or
        // death) re-parents it, snapping back onto the live body's true position.
        Node3D pinTarget = _visuals != null ? _visuals : _mesh;
        bool shouldPin = fullyRemembered && alive;
        if (shouldPin && !_meshPinned)
        {
            _meshPinnedLocal = pinTarget.Transform;
            Transform3D pinnedWorld = pinTarget.GlobalTransform;
            pinTarget.TopLevel = true;
            pinTarget.GlobalTransform = pinnedWorld;
            _meshPinned = true;
        }
        else if (!shouldPin && _meshPinned)
        {
            pinTarget.TopLevel = false;
            pinTarget.Transform = _meshPinnedLocal;
            _meshPinned = false;
        }
        if (hudAnchor != null && (!_lastHudVisibleInit || hudVisibleTarget != _lastHudVisible))
        {
            hudAnchor.Visible = hudVisibleTarget;
            _lastHudVisible = hudVisibleTarget;
            _lastHudVisibleInit = true;
        }
        // Push the discovery presentation onto the model's meshes (dither /
        // silhouette / X-ray fade / shadow). The push isn't free, so gate it on
        // change — during a fade _visibility/_silhouette move every frame, but a
        // settled mob pushes nothing. xray suppressed while burrowed so a buried
        // mob's through-cover silhouette doesn't show.
        if (_modelAnimator != null)
        {
            float modelXray = burrowed ? 0f : 1f;
            if (!_lastModelVisualsInit
                || _visibility != _lastModelVisibility
                || _silhouette != _lastModelSilhouette
                || modelXray != _lastModelXray
                || castsShadowTarget != _lastModelCastShadow)
            {
                _modelAnimator.SetDiscoveryVisuals(_visibility, _silhouette, modelXray, castsShadowTarget);
                _lastModelVisibility = _visibility;
                _lastModelSilhouette = _silhouette;
                _lastModelXray = modelXray;
                _lastModelCastShadow = castsShadowTarget;
                _lastModelVisualsInit = true;
            }
        }
        // Feed the elite crown the same discovery presentation as the body (it
        // gates internally, so this is cheap on settled frames; the crown carries
        // its own meshes). xray suppressed while burrowed, matching the body.
        _crown?.SetDiscoveryVisuals(_visibility, _silhouette, burrowed ? 0f : 1f);

        PressTrample();
    }

    // Parts the grass under the body — only while the player sees the LIVE body.
    // A hidden mob must not give itself away, and a remembered silhouette is
    // pinned where it was last seen while the body walks on elsewhere.
    private void PressTrample()
    {
        float seen = _visibility * (1f - _silhouette);
        if (seen <= 0f || _meshPinned || !alive || IsAirborne || burrowed || _swimming)
        {
            return;
        }
        TrampleField field = _world?.TrampleField;
        if (field == null)
        {
            return;
        }
        Vector3 velocity = LinearVelocity;
        if (velocity.Y <= -mobData.fallEnterSpeed)
        {
            return;
        }
        field.QueuePress(GlobalPosition, velocity, mobData.groundShadowRadius, seen);
    }

    override public void _PhysicsProcess(double delta)
    {
        base._PhysicsProcess(delta);
        TickPhysics(delta);
        if (CanGoDormant())
        {
            GoDormant();
        }
    }

    private void TickPhysics(double delta)
    {
        using var _profPhys = Profiler.Sample("Mob.PhysicsProcess");
        _fullTickRan = false;
        _turnedThisTick = false;

        // Escape vanish (fairy getaway): a scripted rise + fade + permanent
        // despawn. Runs ahead of all normal physics/AI and short-circuits the
        // rest of the tick while active.
        if (TickVanish((float)delta))
        {
            return;
        }
        // A scripted reappear (WorldScriptApi.Reappear) owns the body the same way,
        // and a hidden mob does nothing at all until one starts.
        TickScriptedVanish();
        if (TickReappear((float)delta) || IsHidden)
        {
            return;
        }

        // debug_mob_physics is a profiling bisection toggle — when off, freeze the
        // body and zero its layer/mask so Jolt's broadphase and contact
        // resolver see nothing. Tracks the CVar live so you can flip it
        // mid-session and watch _PhysicsProcess time change.
        // Edge-detect the bisection toggle. Acting on the CVar every tick
        // would clobber the per-mob auto-freeze that lives at the bottom of
        // this method — the auto-freeze sets Freeze=true on idle mobs, and
        // a per-tick "if CVar is on, unfreeze" block would undo it on the
        // very next tick. Only enforce the CVar's intent when it actually
        // changes; the auto-freeze owns the Freeze state outside transitions.
        bool physicsEnabled = CVars.debugMobPhysics.Value;
        if (physicsEnabled != _lastMobPhysicsCvar)
        {
            if (physicsEnabled)
            {
                Freeze = false;
                CollisionLayer = (uint)ECollisionLayer.Mob;
                CollisionMask = (uint)(ECollisionLayer.Blocking | ECollisionLayer.Player | ECollisionLayer.Mob);
            }
            else
            {
                Freeze = true;
                CollisionLayer = 0;
                CollisionMask = 0;
            }
            _lastMobPhysicsCvar = physicsEnabled;
        }
        if (!physicsEnabled)
        {
            return;
        }

        // debug_mob_ai is the finer half of the same bisection: skip the C# tick
        // below but leave the body live in Jolt, so the frame-time delta from
        // here attributes to C# and the remaining delta down to debug_mob_physics 0
        // attributes to Jolt. See the CVar comment for the arithmetic.
        if (!CVars.debugMobAi.Value)
        {
            return;
        }

        // Distance tick-LOD ("cold band"). A mob far from the player and not
        // engaging drops its rate-based upkeep to mobColdTickIntervalSeconds.
        // Every skipped tick's delta accumulates and is handed to those
        // subsystems when they do run (coldDt), so anything integrating a rate —
        // status timers, DoT, wetness, sunburn, safe-zone heal — reaches the
        // same totals; only the granularity coarsens. Animation, steering,
        // perception and the action runner stay hot: a mob past this distance
        // can still be on screen, and throttling those reads as stutter.
        float coldDt = (float)delta;
        bool runCold = true;
        if (CVars.debugMobColdTick.Value && !IsEngaging && _world?.player != null)
        {
            SimData coldSimData = _world.SimData;
            float coldDistance = coldSimData?.mobColdTickDistance ?? 30f;
            if (coldDistance > 0f
                && GlobalPosition.DistanceSquaredTo(_world.player.GlobalPosition) > coldDistance * coldDistance)
            {
                _simState.ColdTickAccumulator += (float)delta;
                float coldInterval = coldSimData?.mobColdTickIntervalSeconds ?? 0.133f;
                if (_simState.ColdTickAccumulator < coldInterval)
                {
                    runCold = false;
                }
                else
                {
                    coldDt = _simState.ColdTickAccumulator;
                    _simState.ColdTickAccumulator = 0f;
                }
            }
        }

        if (runCold)
        {
            using (Profiler.Sample("Mob.UpdateTerrainSpeed"))
            {
                UpdateTerrainSpeed(coldDt);
            }

            using (Profiler.Sample("Mob.UpdateWaterRipples"))
            {
                UpdateWaterRipples();
            }
            using (Profiler.Sample("Mob.UpdateFootsteps"))
            {
                UpdateFootsteps();
            }
        }

        // Keep the spatial hash up-to-date for the navigator's separation
        // query and any other neighbor-radius lookup. Update() short-
        // circuits when the mob hasn't crossed a cell boundary, so this is
        // effectively free for idle mobs.
        using (Profiler.Sample("Mob.SpatialHash"))
        {
            _world?.MobSpatialHash?.Update(this);
        }

        // Perception is throttled — accumulate delta and only run when the
        // interval is reached, so per-mob raycast cost stays low at density.
        // The accumulated delta is passed in so the perception integrator
        // ramps over the same total time regardless of tick rate.
        _simState.PerceptionTickAccumulator += (float)delta;
        if (_simState.PerceptionTickAccumulator >= MobSimState.PerceptionTickInterval)
        {
            UpdatePerception(_simState.PerceptionTickAccumulator);
            // Noticing a body nobody saw die rides the same throttle — it is a
            // sight like any other, and it must not run at 60Hz.
            ScanForCorpses();
            _simState.PerceptionTickAccumulator = 0f;
        }

        _simState.LightSampleAccumulator += (float)delta;
        if (_simState.LightSampleAccumulator >= MobSimState.LightSampleInterval)
        {
            SampleAmbientLight();
            _simState.LightSampleAccumulator = 0f;
        }

        // Eye dilation — mirrors Player.UpdateEyeDilation. Driven by the cached
        // AmbientLight (refreshed above), normalized by TargetLightMax like the
        // player's visibilityLight, smoothed asymmetrically (dilate slow,
        // constrict fast). Updated every frame off the cached light so the curve
        // stays smooth despite the 0.75s light-sample throttle.
        MobData dilData = _simState.MobData;
        if (dilData != null)
        {
            float mobLight01 = _world?.SimData?.NormalizeLight(_simState.AmbientLight) ?? 0f;
            float dilTarget = 1f - mobLight01;
            float dilTau = dilTarget > _simState.EyeDilation ? dilData.eyeDilationDilateSeconds : dilData.eyeDilationConstrictSeconds;
            float dilK = 1f - Mathf.Exp(-(float)delta / Mathf.Max(dilTau, 0.001f));
            _simState.EyeDilation = Mathf.Lerp(_simState.EyeDilation, dilTarget, dilK);
        }

        // Knockback timer + velocity force run on alive AND dead bodies — a
        // killing blow should still send the corpse flying for the authored
        // distance. TickHitstun also decrements HitstunTime, which is a no-op
        // for corpses (no anim to release) but harmless. TickMotion runs in
        // the same band so an in-flight dart ends cleanly when the mob dies.
        TickHitstun((float)delta);
        TickMotion((float)delta);
        // A ledge traversal owns the body's position outright while it runs, so
        // it is carried here — before the steering and physics blocks below,
        // which stand aside for it.
        TickMantle();

        // The status tick is its own block because a DoT can KILL here, and the
        // alive branch below must re-read `alive` afterwards — otherwise the
        // fresh corpse runs one more tick of it, and UpdateMobWet / TickSunburn
        // re-arm effects Die() just cleared onto a body that never ticks again.
        if (alive && runCold)
        {
            using (Profiler.Sample("Mob.StatusTick"))
            {
                TickArmor(coldDt);
                SyncArmorMeshes();
                _statusEffects.Tick(coldDt);
                // A +MaxHealth buff expiring (processed in the status tick above)
                // shrinks the live cap; clamp current health down so it can't sit
                // above max. Increases leave health alone — heals own the climb,
                // mirroring the armor clamp in TickArmor.
                if (health > maxHealth)
                {
                    health = maxHealth;
                }
                // Gated so the hud position + visibility gate are only resolved
                // on the ~1Hz flush tick, not every physics tick.
                ulong dotNowMs = _world?.GameTimeMs ?? 0;
                DotHudFlush dotFlush = default;
                if (_dotHud.WantsTick(dotNowMs))
                {
                    dotFlush = _dotHud.Tick(dotNowMs, hudPosition, ShowsHudFeedback());
                }
                if (dotFlush.damage)
                {
                    // Continuous damage authors no per-frame fx; its "ouch" rides
                    // on the once-per-second HUD rollup instead.
                    SpawnVoice(_voice?.hurt);
                }
            }
        }
        if (alive)
        {
            if (runCold)
            {
                using (Profiler.Sample("Mob.EnvironmentTick"))
                {
                    UpdateWaterState();
                    UpdateMobWet(coldDt);
                    TickSunburn(coldDt);
                    TickSafeZoneHeal(coldDt);
                }
                if (_simState.Nest != null)
                {
                    using (Profiler.Sample("Mob.TickNest"))
                    {
                        TickNest();
                    }
                }
            }
            _exitingWater = false;
            // Engine gravity is owned by ApplyWaterPhysics while swimming —
            // disable Godot's default gravity application on this body so
            // buoyancy + drag can settle to their own equilibrium without
            // gravity also acting. Capture the authored scale once so a
            // non-default scene value (e.g. heavier-than-normal species) is
            // preserved across swim entries.
            if (!_gravityScaleCaptured)
            {
                _gravityScaleAuthored = GravityScale;
                _gravityScaleCaptured = true;
            }
            if (_swimming && !_gravityScaleSwimActive)
            {
                GravityScale = 0f;
                _gravityScaleSwimActive = true;
            }
            else if (!_swimming && _gravityScaleSwimActive)
            {
                GravityScale = _gravityScaleAuthored;
                _gravityScaleSwimActive = false;
            }
            // Dizzy and per-hit hitstun both freeze intentional behavior — no
            // path target, no attack request, no torch / yell / burrow output.
            // Physics, status ticks, and the action runner still run so an
            // in-flight attack can wind down naturally and gravity / impulses
            // still act on the body. Incapacitating effects (dizzy today)
            // are the heavy-meter states; hitstun is the short flinch window
            // between hits.
            AIOutput aiOutput;
            if (incapacitated || _simState.HitstunTime > 0f)
            {
                aiOutput = default;
            }
            else
            {
                TickAI((float)delta, out aiOutput);
            }
            if (CVars.debugMobBehavior.Value)
            {
                locomotionDebug.aiRan = !(incapacitated || _simState.HitstunTime > 0f);
                locomotionDebug.suspended = aiOutput.suspended;
                locomotionDebug.aiSpeed = aiOutput.speed;
                locomotionDebug.pathTarget = aiOutput.pathTarget;
                locomotionDebug.pathSuccessDistance = aiOutput.pathSuccessDistance;
            }

            ReportPlayerCombat(in aiOutput);

            // Drive the action runner from AIOutput. BehaviorAttack populates
            // attackProfile when in range and off cooldown; the runner gates
            // on its own busy state and per-tier cooldowns.
            if (aiOutput.attackProfile != null && _runner != null && !_runner.IsBusy)
            {
                _runner.TryStart(aiOutput.attackProfile, aiOutput.attackContext);
            }
            if (aiOutput.oneShotAnim.HasValue)
            {
                PlayOneShot(aiOutput.oneShotAnim.Value);
            }
            if (aiOutput.vocalization.HasValue)
            {
                // targetPos is the investigation point a Yell broadcasts (the
                // threat the behavior is reacting to); ignored by other types.
                Vocalize(aiOutput.vocalization.Value, aiOutput.targetPos);
            }
            if (aiOutput.dash)
            {
                SpawnWorldEffect(_dashFx);
            }
            using (Profiler.Sample("Mob.ActionRunner"))
            {
                _runner?.Tick();
            }

            // Draw the mob's active movement target when the debug CVar is on.
            // Single-frame lifetime — this is called every physics tick so
            // the line stays visible without accumulating stale segments.
            // Visualizes aiOutput.pathTarget (the single contract every
            // behavior writes to move the mob) so any new behavior shows
            // up here for free without its own debug code.
            if (CVars.debugMobPath.Value)
            {
                DrawPathDebug(aiOutput.pathTarget);
            }

            using var _profPostTick = Profiler.Sample("Mob.PostTickMove");

            if (aiOutput.suspendTimeMs.HasValue)
            {
                _simState.SuspendAITimeMs = aiOutput.suspendTimeMs.Value;
            }

            // Distance LOD: throttle the AI tick rate on mobs that are far
            // from the player and not actively in combat. The triggered-
            // override in TickAI ensures a player walking into perception
            // range wakes the mob immediately, so this only stretches
            // intervals for genuinely idle / wandering distant mobs.
            // Only extends (never shortens) any pre-existing suspend.
            bool inCombat = !aiOutput.suspended && aiOutput.inCombat;
            if (!inCombat && _world?.player != null)
            {
                const float COLD_DISTANCE_SQ = 30f * 30f;
                const ulong COLD_AI_TICK_INTERVAL_MS = 250;
                float distSq = (float)GlobalPosition.DistanceSquaredTo(_world.player.GlobalPosition);
                if (distSq > COLD_DISTANCE_SQ)
                {
                    ulong nextTickMs = _world.GameTimeMs + COLD_AI_TICK_INTERVAL_MS;
                    if (nextTickMs > _simState.SuspendAITimeMs)
                    {
                        _simState.SuspendAITimeMs = nextTickMs;
                    }
                }
            }

            // An explicit aiOutput.yaw always wins so behaviors like BehaviorAttack
            // can keep facing the player while circling to a reposition point.
            // Otherwise, if we're walking toward a path target, face that direction.
            float? targetYaw = aiOutput.yaw;

            float statusMoveMul = ComposeStat(EStat.MoveSpeed) * Mathf.Clamp(ComposeStat(EStat.Slowed), 0f, 1f);
            // Anim retiming is gated to movement-loop anims only — see
            // UpdateAnimation, which writes effectSpeedMultiplier per-frame
            // based on the currently-picked loopAnim. Attack / hitstun / die
            // one-shots play at authored speed regardless of status.

            // Skip the path / yaw blocks below while dug in. SetBurrowed
            // (called on the edges from the burrow transition block) owns
            // the actual freeze + velocity zero + layer swap; this flag
            // just keeps us from rotating a frozen body or writing
            // LinearDamp on a pinned one every tick. aiOutput.burrow is
            // OR'd in so the gate already covers the initial-burrow tick
            // before the transition block runs further down and flips the
            // `burrowing` flag.
            bool inBurrow = aiOutput.burrow || burrowing || burrowed;

            // Decide LinearDamp target without writing yet — we want one
            // gated assignment at the end rather than three branches each
            // hitting the setter. A locks-movement action (windup, recovery
            // tail) skips the path impulse so the default damp settles the
            // body in place; the in-between dart drives velocity through
            // ApplyMotionPhysics regardless.
            float linearDampTarget = 8f;
            bool actionLocksMovement = _runner != null && _runner.LocksMovement;
            // Flying mobs run a dedicated 3-axis steering+hover+wind pass while
            // the behavior layer wants them airborne; ground locomotion below is
            // skipped for them. `airborneIntent` is the behavior's "stay aloft"
            // wish — true even through a locks-movement combat action, because an
            // aerial attacker mustn't fall out of the sky during a melee dart's
            // windup / recovery. `flying` is the narrower "run full hover
            // steering this tick", which yields the body to ApplyMotion during a
            // locked dart. Gravity and the collision mask key off the broader
            // intent (stay weightless and pass-through for the whole engagement);
            // only the steering pass below yields. For a non-combatant flier
            // (sparrow, which never attacks while airborne) the two are identical.
            _groundSteering = false;
            bool airborneIntent = _simState.MobData.CanFly && aiOutput.airborne && !inBurrow;
            bool flying = airborneIntent && !actionLocksMovement;
            _simState.Airborne = airborneIntent;
            // Fliers manage the movement body's collision mask across the
            // airborne edge. A pass-through flier (sparrow) drops the mask to
            // nothing while aloft — hover physics owns altitude, so colliding
            // only snags it on cliffs/props and blocks perch approaches. A solid
            // flier (drake, FliesSolid) instead keeps a Solid-only mask so it
            // slides along walls rather than clipping through them (Player/Mob
            // dropped so combat overlap doesn't shove it); its nav route carries
            // it into and out of caves. Restored to the full ground mask on
            // landing (mirrors the burrow layer swap). Gated on `alive` so
            // Die()/burrow keep ownership of the mask in their own states.
            if (_simState.MobData.CanFly && alive)
            {
                if (airborneIntent && !_flightCollisionDisabled)
                {
                    CollisionMask = (uint)(_simState.MobData.FliesSolid
                        ? ECollisionLayer.Blocking
                        : ECollisionLayer.WorldBounds);
                    _flightCollisionDisabled = true;
                }
                else if (!airborneIntent && _flightCollisionDisabled)
                {
                    CollisionMask = (uint)(ECollisionLayer.Blocking | ECollisionLayer.Player | ECollisionLayer.Mob);
                    _flightCollisionDisabled = false;
                }
            }
            if (flying)
            {
                // Flight owns its own drag (impulse toward desired velocity);
                // engine LinearDamp would fight it, so pin to zero.
                linearDampTarget = 0f;
                ApplyFlightPhysics((float)delta, in aiOutput, statusMoveMul, ref targetYaw);
            }
            // A water-bound mob can't walk: it locomotes only while in water
            // (wading or swimming). Out of water it has no ground drive, so a
            // fish flung onto a bank just flops where it landed.
            else if (!inBurrow && !actionLocksMovement && !Mantling && aiOutput.pathTarget.HasValue
                && (_simState.MobData.CanTraverseLand || _swimming || IsInWater()))
            {
                Vector3 toTarget = aiOutput.pathTarget.Value - GlobalPosition;
                toTarget.Y = 0f;
                float dist = toTarget.Length();
                float arrivalDist = Mathf.Max(aiOutput.pathSuccessDistance, 0.1f);
                if (dist > arrivalDist)
                {
                    float speedScale = Mathf.Clamp(dist / (arrivalDist + 1f), 0f, 1f);
                    linearDampTarget = 0f;
                    Vector3 dir = toTarget / dist;
                    // Probed once: it both exempts a riser from the slide (the
                    // body must keep pressing into a step to be carried onto it)
                    // and decides the lift below. Swimming has its own exit.
                    bool stepAhead = !_swimming && IsClimbableStepAhead(dir);
                    Vector3 moveDir = _swimming || stepAhead ? dir : SlideAlongContacts(dir);
                    _groundSteering = true;
                    float maxSpd = _swimming ? _simState.MobData.swimSpeed : _simState.MobData.maxSpeed;
                    Vector3 desiredVelocity = moveDir * maxSpd * aiOutput.speed * _terrainSpeed * speedScale * statusMoveMul;
                    if (_swimming && HoldsStationInWater)
                    {
                        // Only the current's component along the heading counts:
                        // a tailwater speeds the swimmer up, a headwater slows it
                        // to a standstill at worst, and nothing pushes it sideways
                        // off its course (the same rule as a flier in wind).
                        float along = dir.Dot(_world.WorldState.SampleWaterCurrent(GlobalPosition));
                        float ownSpeed = desiredVelocity.Length();
                        desiredVelocity += dir * Mathf.Max(along, -ownSpeed);
                    }
                    Vector3 currentVel = LinearVelocity;
                    Vector3 velocityChange = desiredVelocity - new Vector3(currentVel.X, 0f, currentVel.Z);
                    ApplyImpulse(new Vector3(velocityChange.X, 0f, velocityChange.Z) * Mass);

                    // The impulse above is horizontal only, so a voxel riser in
                    // the path would wedge the capsule against its face and stall
                    // the mob. Lift the body over climbable steps. Skipped during
                    // knockback / motion darts (those force velocity later this
                    // tick and must win — a step shouldn't redirect a lunge or
                    // knockback arc). While swimming the deep-water analogue
                    // TryWaterExit handles hauling out onto a bank instead; a
                    // buoyancy-pinned mob can't use the dry step-up.
                    if (_simState.KnockbackTime <= 0f && _simState.MotionTime <= 0f)
                    {
                        if (_swimming)
                        {
                            // A water-bound mob never hauls out onto a bank.
                            if (_simState.MobData.CanTraverseLand)
                            {
                                TryWaterExit(dir);
                            }
                        }
                        else if (!TryStartMantle(dir) && stepAhead)
                        {
                            // Not a ledge — an ordinary curb.
                            LiftOverStep();
                        }
                    }

                    if (!targetYaw.HasValue)
                    {
                        // Face where the body is going — along the obstacle
                        // while sliding, not into it.
                        Vector3 faceDir = moveDir.LengthSquared() > 0.0001f ? moveDir : dir;
                        targetYaw = Mathf.Atan2(faceDir.X, faceDir.Z);
                    }
                }
            }
            // While swimming, the explicit waterDrag in ApplyWaterPhysics
            // owns vertical damping and the current drag owns horizontal.
            // Letting the engine's LinearDamp run on top would muddy both
            // — pin it to zero so the physics block is the only damper.
            if (_swimming && !inBurrow)
            {
                linearDampTarget = 0f;
            }
            // Knockback forces velocity directly each tick (see ApplyKnockback
            // below) — leaving any LinearDamp engaged would compete with the
            // forced velocity and could make the body sub-step under-shoot.
            // Same applies to ApplyMotion's per-tick velocity force.
            if (_simState.KnockbackTime > 0f || _simState.MotionTime > 0f)
            {
                linearDampTarget = 0f;
            }
            // Falling wind drift — parallels PlayerData.windDragXZ. While a
            // non-flying mob is in genuine free fall with nothing else driving
            // it (no flight / swim / path steering / knockback this tick, so the
            // default LinearDamp is still in force), wind carries its horizontal
            // velocity toward (sampled wind × windDragXZ). Applying an
            // acceleration of (LinearDamp × drift) makes that drift the
            // equilibrium of the engine's exponential damp, so the fall
            // asymptotes to the drift target exactly like the player's airborne
            // drift — no extra smoothing knob needed.
            if (!inBurrow && !flying && linearDampTarget > 0f
                && _simState.MobData.windDragXZ > 0f
                && LinearVelocity.Y < -_simState.MobData.fallEnterSpeed)
            {
                Vector3 pos = GlobalPosition;
                Vector3 wind = _world?.WorldState?.GetWindVelocityWorld(
                    Mathf.FloorToInt(pos.X), Mathf.FloorToInt(pos.Y), Mathf.FloorToInt(pos.Z)) ?? Vector3.Zero;
                Vector3 windDrift = new Vector3(wind.X, 0f, wind.Z) * _simState.MobData.windDragXZ;
                if (windDrift.LengthSquared() > 0f)
                {
                    ApplyImpulse(linearDampTarget * windDrift * Mass * (float)delta);
                }
            }
            if (linearDampTarget != _lastLinearDamp)
            {
                LinearDamp = linearDampTarget;
                _lastLinearDamp = linearDampTarget;
            }

            // Engine gravity continues to act on a RigidBody every tick.
            // Buoyancy in ApplyWaterPhysics caps at `buoyancyAcceleration`
            // upward, so any nonzero gravity-scale leaves a net downward
            // force at the surface (depth=0, buoyancy=0) and the mob sinks
            // until the depth-scaled buoyancy balances g. The player skips
            // gravity entirely while swimming; do the same here by zeroing
            // GravityScale, then restoring 1 on exit. A motionFreezeGravity
            // dart also gets gravity disabled so the lunge hangs level.
            bool motionHang = _simState.MotionTime > 0f && _simState.MotionFreezeGravity;
            float gravityScaleTarget = (motionHang || airborneIntent || (_swimming && !inBurrow)) ? 0f : 1f;
            if (gravityScaleTarget != _lastGravityScale)
            {
                GravityScale = gravityScaleTarget;
                _lastGravityScale = gravityScaleTarget;
            }

            // A frozen swimmer has settled (see the auto-freeze below); its
            // buoyancy impulse would unfreeze it every tick. Anything that moves
            // it on purpose — steering, a hit — unfreezes it through ApplyImpulse.
            if (_swimming && !inBurrow && !Freeze)
            {
                ApplyWaterPhysics((float)delta);
            }

            // Freeze facing alongside the pose while the player can only
            // remember the mob (out of the VisibleTimeMs line-of-sight
            // window → drawn as a static memory silhouette). The pose freeze
            // in _Process stops the skeleton re-skinning; without this gate the
            // body would keep rotating to track the player under that frozen
            // pose, so the silhouette's facing would drift while its animation
            // sat still. Known-to-player mobs are exempt: they render fully lit
            // regardless of line of sight (UpdateVisibility's withinVisibleTime
            // ORs in knownToPlayer), so freezing their facing on the narrower
            // playerCanSee window would leave a companion visibly trotting one
            // way while still facing its old heading whenever it slips behind
            // the player. Mirror the rendering condition here so an always-shown
            // mob always turns to face its movement direction.
            bool facingShown = playerCanSee || IsKnownToPlayer;
            if (!inBurrow && targetYaw.HasValue && facingShown)
            {
                Vector3 currentRot = Rotation;
                float yawDelta = Mathf.Wrap(targetYaw.Value - currentRot.Y, -Mathf.Pi, Mathf.Pi);
                // A committed action (e.g. a melee swing with turnSpeedMultiplierActive = 0)
                // scales the turn step — 0 freezes facing so the mob can't track the
                // target mid-swing and commits to its heading at the swing's start.
                float turnMul = _runner != null ? _runner.TurnSpeedMultiplier : 1f;
                float maxStep = _simState.MobData.turnSpeed * (float)delta * turnMul;
                float step = Mathf.Clamp(yawDelta, -maxStep, maxStep);
                // Skip the Rotation write when step is exactly zero — the
                // mob is already at the target yaw and writing the same
                // value still fires Godot's transform-dirty path.
                if (step != 0f)
                {
                    Rotation = new Vector3(currentRot.X, currentRot.Y + step, currentRot.Z);
                    _turnedThisTick = true;
                }

                if (CVars.debugMobYaw.Value)
                {
                    GD.Print($"[yaw] {Name} target={targetYaw.Value:F3} cur={currentRot.Y:F3} delta={yawDelta:F3} step={step:F3} behavior={_curBehavior}");
                }
            }

            if (!inBurrow && facingShown && _mesh != null
                && mobData != null && mobData.alignPitchToGroundNormal > 0f)
            {
                UpdateGroundPitch((float)delta);
            }

            if (aiOutput.resetCorpseSighting)
            {
                _simState.CorpseSighting = default;
            }
            if (aiOutput.abandonInvestigation)
            {
                if (_simState.Investigation.HasValue)
                {
                    _simState.AbandonedInvestigationPoint = _simState.Investigation.Value.position;
                    _simState.AbandonedInvestigationUntilMs = _world.GameTimeMs
                        + (ulong)(mobData.investigateAbandonTime * 1000f);
                }
                _simState.Investigation = default;
            }
            else if (aiOutput.resetInvestigation)
            {
                _simState.Investigation = default;
            }
            else if (aiOutput.investigation.HasValue)
            {
                _simState.Investigation = aiOutput.investigation.Value;
            }
            // Two-phase burrow. When aiOutput.burrow first goes true we start
            // a Burrowing descent and arm burrowTime. Once the timer elapses
            // we flip to fully Burrowed. As soon as the behavior stops
            // requesting burrow we clear both flags and the mesh pops back up.
            // CanBurrowNow gates only the start edge (swimming / falling) — an
            // already in-progress burrow is pinned underground, so it can't be
            // in either state and stays uninterrupted.
            if (aiOutput.burrow && (burrowing || burrowed || CanBurrowNow))
            {
                if (!burrowing && !burrowed)
                {
                    burrowing = true;
                    burrowTimeMs = _world.GameTimeMs + (ulong)(_simState.MobData.burrowTime * 1000f);
                    SetBurrowed(true);
                    // The mob is diving underground — any arrows lodged in it
                    // can't follow it down, so they scatter at the surface
                    // (same outward arc as a mob's death drop) where it dug in.
                    EjectStuckArrows();
                }
                else if (burrowing && _world.GameTimeMs >= burrowTimeMs)
                {
                    burrowing = false;
                    burrowed = true;
                    // No SetBurrowed call — body stays pinned, layer stays
                    // Burrowed. burrowing → burrowed is internal to the
                    // "in burrow" state and doesn't touch the rigid body.
                }
            }
            else if (burrowing || burrowed)
            {
                burrowing = false;
                burrowed = false;
                SetBurrowed(false);
            }

            // Burrow-state effect transitions. The loop runs while actively
            // digging in (burrowing flag); the complete one-shot fires the
            // moment the descent finishes (burrowing→burrowed); the emerge
            // one-shot fires when leaving any burrow state — either the mob
            // popped back up from underground or its descent was interrupted
            // mid-dig.
            UpdateLoopEffect(ref _burrowLoop, _burrowLoopFx, burrowing);
            if (burrowed && !_prevBurrowed)
            {
                SpawnWorldEffect(_burrowCompleteFx);
            }
            if (!burrowing && !burrowed && (_prevBurrowing || _prevBurrowed))
            {
                SpawnWorldEffect(_burrowEmergeFx);
            }
            // Surface marker for a fully burrowed mob (the body itself fades
            // out of view while burrowed). Idempotent + self-healing: spawns
            // when burrowed, frees on emerge — and naturally restores the mound
            // for a mob loaded from save mid-burrow.
            UpdateBurrowMound(burrowed);
            _prevBurrowing = burrowing;
            _prevBurrowed = burrowed;
        }
        else
        {
            // AxisLockAngularY is cleared in Die() so a corpse can tumble
            // when pushed, but a residual slow Y spin keeps re-snapping the
            // model's camera-relative facing facets, making the visual
            // oscillate. Heavy angular damp settles the tumble fast, and the
            // snap-to-zero below kills the last sub-flicker residual the
            // contact resolver leaves behind.
            AngularDamp = 5f;
            // Knockback owns linear damping while active — the per-tick
            // velocity force in ApplyKnockback wants no decay so the corpse
            // covers exactly the authored distance over the window. Once the
            // timer expires the corpse settles into the normal low-damp coast.
            // ApplyMotion gets the same treatment for the same reason.
            LinearDamp = (_simState.KnockbackTime > 0f || _simState.MotionTime > 0f) ? 0f : 0.25f;
            const float SettledAngularSpeedSq = 0.04f;
            Vector3 angVel = AngularVelocity;
            if (angVel.LengthSquared() < SettledAngularSpeedSq && angVel != Vector3.Zero)
            {
                AngularVelocity = Vector3.Zero;
            }
        }

        // Knockback velocity force runs on alive AND dead bodies — see the
        // TickHitstun lift above. Placed outside the alive/dead branch so a
        // killing blow's knockback carries the corpse for the authored time.
        // ApplyMotionPhysics runs first so a knockback landing mid-dart wins
        // the same tick — getting hit while lunging redirects the body.
        ApplyMotionPhysics((float)delta);
        ApplyKnockback();

        // Auto-freeze on settle. Living mobs additionally gate on
        // SuspendAITimeMs (so we don't pin a mob that's waiting to make
        // its next AI decision); dead mobs only need to be at rest. A
        // corpse that died in motion (cliff fall, explosion knockback)
        // tumbles naturally, then this block pins it the tick its
        // velocity drops below threshold. Weapon hits unfreeze it again
        // by routing through ApplyImpulse → !_impulseApplied is false
        // that tick → re-pin happens once the body re-settles.
        // A mob only freezes when it's actually at rest ON the ground. A
        // zero-velocity body is otherwise pinned before gravity has integrated
        // (e.g. the tick it's spawned/placed, when LinearVelocity is still 0)
        // and strands it mid-air. So gate the freeze on being grounded, and
        // unfreeze any body that's lost its footing so gravity carries it down.
        // Water is not footing, with one exception: a living swimmer that
        // HoldsStationInWater is supported by the water itself, so once it is
        // at rest it settles like a mob on the ground. Everything else in
        // water drifts on the current and stays simulated. The feet sit at
        // the origin; probe just below them for solid ground (a small margin
        // absorbs the resting collision gap).
        WorldState freezeWs = _world.WorldState;
        Vector3 freezePos = GlobalPosition;
        bool inWater = _swimming || IsInWater();
        bool floating = alive && _swimming && HoldsStationInWater;
        // No world to sample (transient load states) → fall back to the old
        // location-agnostic behavior: allow the settle-freeze, never unfreeze.
        bool supported = freezeWs == null
            || floating
            || (!inWater && Blocks.IsSolid(freezeWs.GetBlockWorld(
                Mathf.FloorToInt(freezePos.X),
                Mathf.FloorToInt(freezePos.Y - GroundProbeDepth),
                Mathf.FloorToInt(freezePos.Z))));
        // A mantle pins the body deliberately and is mid-air by definition —
        // leave both the unfreeze and the settle-freeze to it for the duration.
        if (!supported && Freeze && !Mantling)
        {
            Freeze = false;
        }
        bool wantsFreeze = !Freeze
            && !Mantling
            && !_impulseApplied
            && supported
            && LinearVelocity.LengthSquared() < 0.01f
            && (!alive || _simState.SuspendAITimeMs > _world.GameTimeMs);
        if (wantsFreeze)
        {
            // A frozen body keeps reporting whatever velocity it froze with, and
            // the gate above admits up to 0.1 m/s — squarely inside the move/idle
            // anim hysteresis band, which then holds Run on a mob standing still.
            LinearVelocity = Vector3.Zero;
            AngularVelocity = Vector3.Zero;
            Freeze = true;
        }
        _impulseApplied = false;

        // After every other collision-mask assignment this tick (flight, burrow,
        // death all rewrite the mask wholesale), so the barrier bit is applied
        // to the mask the body actually ends the tick with.
        UpdateLedgeBarrierMask();

        // Last, so the navigator state it reports is the one that produced this
        // tick's movement.
        TickFallTrace();
        TickStuckTrace();

        using (Profiler.Sample("Mob.UpdateAnimation"))
        {
            UpdateAnimation();
        }
        _fullTickRan = true;
    }

    // Whether the mob had footing last tick, and the surface it was standing on.
    // Only meaningful while debug_mob_fall_trace is on.
    private bool _fallTraceHadFooting = true;
    private float _fallTraceLastFootingY;

    // Report the tick a mob leaves ground it would never have routed off.
    //
    // "Which behavior walked it there" cannot be answered after the fact: by the
    // time a falling mob is noticed, the navigator has repathed and the behavior
    // may have changed, and nothing about an airborne body records how it got
    // airborne. So the whole decision state is captured on the edge and printed
    // once. The three ways a mob reaches a drop deeper than its maxFallHeight
    // are all separated here — the route allowed it (allowFall), there was no
    // route and it steered straight at the goal (direct), or something moved the
    // body outside steering entirely (knockback / dart / a push).
    private void TickFallTrace()
    {
        if (!CVars.debugMobFallTrace.Value)
        {
            return;
        }
        MobData data = _simState.MobData;
        if (data == null || !alive)
        {
            return;
        }
        bool footing = TryFindFootingY(data.maxFallHeight, out float footingY);
        bool wasFooted = _fallTraceHadFooting;
        _fallTraceHadFooting = footing;
        if (footing)
        {
            _fallTraceLastFootingY = footingY;
            return;
        }
        // Only the losing edge is interesting; regaining footing is a landing.
        if (!wasFooted)
        {
            return;
        }

        // Judge the crossing SURFACE to SURFACE, through the shared rule — the
        // same call the router and the barriers make.
        //
        // Measuring from the body's raw position instead reported every legal
        // descent as a fall: a mob resting a centimetre proud of its floor, or
        // one part-way down a drop it is entitled to take, has no footing within
        // maxFallHeight of its POSITION while the surfaces are a legal step
        // apart. That noise buried the real signal completely.
        bool landed = TryFindFootingY(DeepFallProbe, out float below);
        TraversalProfile profile = Navigator?.Profile ?? new TraversalProfile(data);
        if (landed && TraversalRule.Classify(profile, _fallTraceLastFootingY, below) != EStepClass.Blocked)
        {
            return;
        }
        string depth = landed
            ? $"{_fallTraceLastFootingY - below:F1}m"
            : $">{DeepFallProbe:F0}m";
        MobNavigator nav = Navigator;
        // "steering" must mean STEERED, or the label lies about the one thing
        // this trace exists to attribute. A body with no nav goal is nobody's
        // doing — a mob dropped in mid-air by a debug spawn, or one already
        // falling — and reading that as "steering" sends you hunting a behavior
        // that never moved it.
        string owner = _simState.KnockbackTime > 0f ? "knockback"
            : _simState.MotionTime > 0f ? "dart"
            : Mantling ? "mantle"
            : _swimming ? "swim"
            : nav == null || nav.CurrentState == MobNavigator.State.Idle ? "unsteered"
            : "steering";
        Vector3 pos = GlobalPosition;
        GD.Print($"[mob_fall] {_simState.Species?.ResourcePath ?? "mob"} "
            + $"behavior={CurrentBehaviorName} owner={owner} drop={depth} "
            + $"(maxFall={data.maxFallHeight} maxStep={data.maxStepHeight}) "
            + $"at ({pos.X:F1},{pos.Y:F1},{pos.Z:F1})"
            + (nav == null
                ? " nav=none"
                : $" nav={nav.CurrentState} allowFall={nav.AllowFalling}"
                    + $" direct={nav.SteeringDirectToGoal} blocked={nav.IsBlocked}"
                    + $" arrived={nav.HasArrived} wp={nav.WaypointIndex}/{nav.Waypoints.Count}"
                    + $" steer=({nav.SteerTarget.X:F1},{nav.SteerTarget.Y:F1},{nav.SteerTarget.Z:F1})"
                    + $" goal=({nav.Goal.X:F1},{nav.Goal.Y:F1},{nav.Goal.Z:F1})"));
    }

    // debug_mob_stuck_trace / debug_mob_behavior: a mob whose navigator still has a
    // goal it hasn't reached while its body sits still. The navigator has no
    // stuck detection of its own (IsBlocked is only a planning failure), so
    // this is the one place a wedge is named — with what the body is touching
    // and how the nav grid sees the cells involved, captured while it is
    // still wedged, since both change the moment it frees itself.
    private const float StuckTraceSpeedSq = 0.0025f; // 0.05 m/s
    private const ulong StuckTraceReportMs = 1000;
    private const ulong StuckTraceContactRefreshMs = 1000;
    // Inflation of the body capsule for the contact query, so a body resting
    // against a collider (separated by the solver's margin) still reports it.
    private const float StuckContactProbeMargin = 0.1f;
    private const int StuckContactMaxResults = 8;
    private const int StuckContactMaxPoints = 16;

    private ulong _stuckStartMs;
    private ulong _stuckContactsAtMs;
    private bool _stuckReported;
    private Vector3 _stuckGoal;
    private StringName _stuckBehavior;
    private string _stuckContacts = "";

    // Seconds the current stuck episode has lasted once past the report
    // threshold, else 0. Only tracked while one of the two cvars is on.
    public float StuckSeconds()
    {
        ulong now = _world?.GameTimeMs ?? 0;
        if (_stuckStartMs == 0 || now - _stuckStartMs < StuckTraceReportMs)
        {
            return 0f;
        }
        return (now - _stuckStartMs) / 1000f;
    }
    public string StuckContactsSummary => _stuckContacts;

    private void TickStuckTrace()
    {
        bool trace = CVars.debugMobStuckTrace.Value;
        if (!trace && !CVars.debugMobBehavior.Value)
        {
            _stuckStartMs = 0;
            _stuckReported = false;
            return;
        }
        MobNavigator nav = _navigator;
        ulong now = _world?.GameTimeMs ?? 0;
        string notMovingReason = !alive ? "dead"
            : nav == null || nav.CurrentState == MobNavigator.State.Idle ? "nav idle"
            : nav.HasArrived ? "arrived"
            : Freeze ? "frozen"
            : Mantling ? "mantle"
            : _runner != null && _runner.LocksMovement ? "action"
            : _simState.KnockbackTime > 0f || _simState.MotionTime > 0f ? "knockback/dart"
            : null;
        Vector3 v = LinearVelocity;
        bool still = v.X * v.X + v.Z * v.Z < StuckTraceSpeedSq;
        if (notMovingReason == null && still)
        {
            if (_stuckStartMs == 0)
            {
                _stuckStartMs = now;
                _stuckGoal = nav.Goal;
                _stuckBehavior = CurrentBehaviorName;
                _stuckContacts = "";
                _stuckContactsAtMs = 0;
                return;
            }
            if (now - _stuckStartMs < StuckTraceReportMs)
            {
                return;
            }
            bool report = trace && !_stuckReported;
            if (report || now - _stuckContactsAtMs >= StuckTraceContactRefreshMs)
            {
                _stuckContacts = DescribeStuckContacts(nav, out string detail);
                _stuckContactsAtMs = now;
                if (report)
                {
                    _stuckReported = true;
                    PrintStuckReport(nav, now, detail);
                }
            }
            return;
        }

        if (_stuckStartMs != 0 && _stuckReported && trace)
        {
            string reason = notMovingReason ?? "moving";
            float goalMoved = nav != null ? (nav.Goal - _stuckGoal).Length() : 0f;
            Vector3 pos = GlobalPosition;
            GD.Print($"[mob_stuck] {StuckTraceName()} released after {(now - _stuckStartMs) / 1000f:F1}s "
                + $"at ({pos.X:F1},{pos.Y:F1},{pos.Z:F1}) by={reason} goalMoved={goalMoved:F1}m "
                + $"behavior={_stuckBehavior}->{CurrentBehaviorName}");
        }
        _stuckStartMs = 0;
        _stuckReported = false;
    }

    private string StuckTraceName()
    {
        string path = _simState.Species?.ResourcePath;
        string name = string.IsNullOrEmpty(path) ? "mob" : System.IO.Path.GetFileNameWithoutExtension(path);
        return $"{name}#{GetInstanceId() % 10000}";
    }

    private void PrintStuckReport(MobNavigator nav, ulong now, string contactDetail)
    {
        Vector3 pos = GlobalPosition;
        Vector3 steer = nav.SteerTarget;
        Vector3 toSteer = steer - pos;
        toSteer.Y = 0f;
        Vector3 toGoal = nav.Goal - pos;
        toGoal.Y = 0f;
        float bodyRadius = _collisionShape?.Shape is CapsuleShape3D cap ? cap.Radius : 0f;
        // One cell toward the steer point: the cell the body is trying to enter.
        Vector3 aheadPoint = toSteer.LengthSquared() > 0.0001f ? pos + toSteer.Normalized() : pos;
        GD.Print($"[mob_stuck] {StuckTraceName()} behavior={CurrentBehaviorName} "
            + $"stuck={(now - _stuckStartMs) / 1000f:F1}s at ({pos.X:F2},{pos.Y:F2},{pos.Z:F2}) "
            + $"nav={nav.CurrentState} plan={nav.LastPlan} wp={nav.WaypointIndex}/{nav.Waypoints.Count} "
            + $"direct={(nav.SteeringDirectToGoal ? 1 : 0)} blocked={(nav.IsBlocked ? 1 : 0)} "
            + $"steer=({steer.X:F1},{steer.Y:F1},{steer.Z:F1})/{toSteer.Length():F2}m "
            + $"goal=({nav.Goal.X:F1},{nav.Goal.Y:F1},{nav.Goal.Z:F1})/{toGoal.Length():F2}m "
            + $"bodyR={bodyRadius:F2} navR={nav.Profile.clearanceRadius:F2}"
            + $"\n  here:  {nav.DescribeCellForDebug(pos)}"
            + $"\n  ahead: {nav.DescribeCellForDebug(aheadPoint)}"
            + contactDetail);
    }

    // What the body capsule is touching right now. Returns a one-line summary
    // for the HUD; `detail` gets one log line per collider, with the gap from
    // the body's surface to the collider (negative = penetrating), how squarely
    // it sits in the steer direction (1 = dead ahead), and the nav verdict for
    // the cell the contact is in. Physics queries — only call from the physics
    // tick, and only while stuck.
    private string DescribeStuckContacts(MobNavigator nav, out string detail)
    {
        detail = "";
        if (_collisionShape?.Shape is not CapsuleShape3D cap)
        {
            return "no capsule";
        }
        PhysicsDirectSpaceState3D space = GetWorld3D()?.DirectSpaceState;
        if (space == null)
        {
            return "no space";
        }
        Rid probe = PhysicsServer3D.CapsuleShapeCreate();
        try
        {
            PhysicsServer3D.ShapeSetData(probe, new Godot.Collections.Dictionary
            {
                { "radius", cap.Radius + StuckContactProbeMargin },
                { "height", cap.Height + StuckContactProbeMargin * 2f },
            });
            Rid self = GetRid();
            var query = new PhysicsShapeQueryParameters3D
            {
                ShapeRid = probe,
                Transform = _collisionShape.GlobalTransform,
                CollisionMask = CollisionMask,
                CollideWithBodies = true,
                CollideWithAreas = false,
                Exclude = new Godot.Collections.Array<Rid> { self },
            };
            Godot.Collections.Array<Godot.Collections.Dictionary> hits = space.IntersectShape(query, StuckContactMaxResults);
            int hitCount = hits.Count;
            if (hitCount == 0)
            {
                detail = "\n  touching: nothing (within probe margin)";
                return "touching nothing";
            }

            // One result per touched SHAPE, so a trimesh body or a compound prop
            // repeats; collapse to one entry per body.
            var hitRids = new List<Rid>(hitCount);
            var colliders = new List<GodotObject>(hitCount);
            for (int h = 0; h < hitCount; h++)
            {
                Rid rid = hits[h]["rid"].AsRid();
                if (!hitRids.Contains(rid))
                {
                    hitRids.Add(rid);
                    colliders.Add(hits[h]["collider"].AsGodotObject());
                }
            }
            hitCount = hitRids.Count;

            Vector3 pos = GlobalPosition;
            Vector3 steerDir = nav.SteerTarget - pos;
            steerDir.Y = 0f;
            steerDir = steerDir.LengthSquared() > 0.0001f ? steerDir.Normalized() : Vector3.Zero;

            var summary = new System.Text.StringBuilder();
            var lines = new System.Text.StringBuilder();
            for (int h = 0; h < hitCount; h++)
            {
                // Isolate this collider so the contact points are its own.
                var exclude = new Godot.Collections.Array<Rid> { self };
                for (int o = 0; o < hitCount; o++)
                {
                    if (o != h)
                    {
                        exclude.Add(hitRids[o]);
                    }
                }
                query.Exclude = exclude;
                Godot.Collections.Array<Vector3> points = space.CollideShape(query, StuckContactMaxPoints);

                // Pairs: [query-shape point, collider point]. Nearest collider
                // point to the body axis, in XZ.
                float bestDist = float.MaxValue;
                Vector3 bestPoint = pos;
                int pointCount = points.Count;
                for (int p = 1; p < pointCount; p += 2)
                {
                    Vector3 cp = points[p];
                    float dx = cp.X - pos.X;
                    float dz = cp.Z - pos.Z;
                    float d = Mathf.Sqrt(dx * dx + dz * dz);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestPoint = cp;
                    }
                }

                string name = DescribeColliderForDebug(colliders[h]);
                if (bestDist == float.MaxValue)
                {
                    lines.Append($"\n  touching: {name} (no contact points)");
                    summary.Append(summary.Length > 0 ? ", " : "").Append(name);
                    continue;
                }
                Vector3 toContact = bestPoint - pos;
                toContact.Y = 0f;
                float ahead = toContact.LengthSquared() > 0.0001f ? toContact.Normalized().Dot(steerDir) : 0f;
                float gap = bestDist - cap.Radius;
                Vector3 contactCell = new(bestPoint.X, pos.Y, bestPoint.Z);
                // Height above the feet separates a riser (below maxStepHeight)
                // from a side wall or an overhang the body is too tall for.
                lines.Append($"\n  touching: {name} gap={gap:F2} ahead={ahead:F2} h={bestPoint.Y - pos.Y:F2} "
                    + $"contact=({bestPoint.X:F2},{bestPoint.Y:F2},{bestPoint.Z:F2}) {nav.DescribeCellForDebug(contactCell)}");
                summary.Append(summary.Length > 0 ? ", " : "").Append($"{name} gap{gap:F2} ahd{ahead:F1}");
            }
            detail = lines.ToString();
            return summary.ToString();
        }
        finally
        {
            PhysicsServer3D.FreeRid(probe);
        }
    }

    // "<scene>/<node>[layers]" — the scene file that owns the collider (a prop
    // .tscn, a mob .tscn, or the game scene for terrain) and the layers that
    // made it block this body.
    public static string DescribeColliderForDebug(GodotObject collider)
    {
        if (collider is not Node node)
        {
            return collider?.GetClass() ?? "null";
        }
        Node owner = node;
        while (owner != null && string.IsNullOrEmpty(owner.SceneFilePath))
        {
            owner = owner.GetParent();
        }
        string scene = owner != null ? System.IO.Path.GetFileNameWithoutExtension(owner.SceneFilePath) : "?";
        string layers = "";
        if (node is CollisionObject3D co)
        {
            var parts = new List<string>();
            foreach ((ECollisionLayer layer, string label) in StuckColliderLayerLabels)
            {
                if ((co.CollisionLayer & (uint)layer) != 0)
                {
                    parts.Add(label);
                }
            }
            layers = $"[{string.Join("|", parts)}]";
        }
        return $"{scene}/{node.Name}{layers}";
    }

    private static readonly (ECollisionLayer, string)[] StuckColliderLayerLabels =
    {
        (ECollisionLayer.Environment, "Env"),
        (ECollisionLayer.Porous, "Porous"),
        (ECollisionLayer.Mob, "Mob"),
        (ECollisionLayer.Player, "Player"),
        (ECollisionLayer.WorldBounds, "Bounds"),
        (ECollisionLayer.LedgeBarrier, "Ledge"),
        (ECollisionLayer.WaterWall, "WaterWall"),
    };

    // Whether the LedgeBarrier bit for this mob's class is currently in its mask.
    // Tracked so the common tick is a bool compare rather than a native property
    // read-modify-write.
    private bool _ledgeBarrierMaskOn;

    // Opt this body into the invisible walls standing at the top of every drop
    // deeper than it takes willingly — the same mechanism, and now the same
    // code path, that stops the player walking off a ledge.
    //
    // Barriers apply while the body is over ground it could walk on. Over a
    // real drop they would be walls in mid-air, catching a fall against the
    // cliff it just left, so the footing test releases them there; a mantle
    // crosses the very ledge they guard, so it masks out. A climber or flier
    // never masks in at all — their pathfinder lifts both caps, so a barrier
    // would only wall them out of terrain they can cross.
    //
    // Knockback stays guarded, as it does for the player: a shove is level
    // (Damage flattens its direction), so the wall stops the body at the lip
    // instead of pitching it off a cliff it would never walk off.
    //
    // Every state that clears the bit by rewriting the whole mask (flight,
    // burrow, death) is a state this wants it off in anyway, so the cached flag
    // cannot go stale in the direction that would leave a walking body unguarded.
    private void UpdateLedgeBarrierMask()
    {
        MobData data = _simState.MobData;
        if (data == null || data.CanClimb || data.CanFly)
        {
            return;
        }
        bool want = alive
            && !burrowing
            && !burrowed
            && !Mantling
            && !_swimming
            && TryFindFootingY(data.maxFallHeight, out _);
        if (want == _ledgeBarrierMaskOn)
        {
            return;
        }
        _ledgeBarrierMaskOn = want;
        uint bit = (uint)LedgeBarrierClasses.LayerFor(data.maxFallHeight);
        CollisionMask = want ? (CollisionMask | bit) : (CollisionMask & ~bit);
    }

    // How deep debug_mob_fall_trace looks for the bottom of a drop it is reporting.
    // Report-only; nothing decides anything on it.
    private const float DeepFallProbe = 64f;

    // How far below the feet a motion may start and still count as beginning on
    // the ground. More than the resting collision gap, since a body settling or
    // walking down a slope is legitimately a little off the floor on any tick.
    private const float MotionGroundStickStartDrop = 0.6f;

    // How far below the feet to look for the floor the body is resting on. Small
    // enough to be the resting collision gap, not a drop.
    private const float GroundProbeDepth = 0.1f;

    // Step-up probe geometry. The body capsule's bottom sits at the mob's
    // origin (GlobalPosition.Y), so probe heights are measured from the feet.
    private const float StepFootProbeHeight = 0.15f;   // ankle ray — above the floor the mob already stands on
    private const float StepLookahead = 0.25f;         // probe reach beyond the capsule radius
    private const float StepClearanceMargin = 0.2f;    // headroom above the step top that must be open
    private const float StepFallGate = -1.0f;          // don't climb while descending faster than this (m/s)
    private const float WaterExitProbeDepth = 0.3f;    // how far below the surface to sample the bank wall

    // Step-up assist for the RigidBody locomotion path (see the call site in
    // _PhysicsProcess). A grounded mob is shoved purely horizontally toward its
    // path target; this lets it clear an upward voxel riser the way the
    // CharacterBody3D player's explicit step-up does, without giving up the
    // RigidBody behaviours (crowd separation, knockback, corpse tumble, Freeze)
    // that a full conversion would lose. Two forward rays: a low one detecting
    // an obstacle directly ahead, and one at the step-top + margin confirming
    // the space above is clear — a step, not an unclimbable wall. When both
    // pass, drive the body upward at stepClimbSpeed; the rise self-terminates
    // once the foot probe clears the riser, dropping the mob onto the ledge.
    // Up-steps only — descending slopes are handled by gravity.
    // Returns true when it actually lifted the body, so a caller that would
    // otherwise pull it back down (StickMotionToGround) can stand aside.
    // Collide-and-slide for the ground drive. The drive sets horizontal
    // velocity straight at the steer point, so against an obstacle nearly all
    // of it pushes INTO the contact, and friction (both bodies default to 1.0)
    // then holds the body still at anything within ~45° of head-on: it pinned
    // on bushes and rocks instead of easing round them. Removing the into-
    // component before the drive leaves friction nothing to act on.
    //
    // Wall normals are captured in _IntegrateForces (during the physics step)
    // and consumed by the next tick's steering.
    private const int SlideMaxContacts = 8;
    // A contact whose normal is steeper than this (|normal.Y| below it) is a
    // wall to slide along; flatter is floor or ceiling. Walkable slopes never
    // reach the slide either way — the step probe claims them first.
    private const float SlideWallMaxNormalY = 0.3f;
    // Below this fraction of the drive left after projection the hit is
    // head-on: there is no side to prefer, so keep pushing as before.
    private const float SlideMinTangent = 0.05f;
    // Fraction of the drive kept pressing into the wall while sliding, so the
    // contact persists tick to tick instead of alternating slide / push.
    // Small enough that friction on it can't hold the tangential drive.
    private const float SlideHugFraction = 0.1f;

    private readonly Vector3[] _slideNormals = new Vector3[SlideMaxContacts];
    private int _slideNormalCount;
    // Written by the steering tick, read by the physics step that follows, so
    // idle and airborne bodies skip the contact walk entirely.
    private bool _groundSteering;

    public override void _IntegrateForces(PhysicsDirectBodyState3D state)
    {
        _slideNormalCount = 0;
        if (!_groundSteering)
        {
            return;
        }
        int count = state.GetContactCount();
        Vector3 center = state.Transform.Origin;
        for (int i = 0; i < count && _slideNormalCount < SlideMaxContacts; i++)
        {
            Vector3 n = state.GetContactLocalNormal(i);
            if (Mathf.Abs(n.Y) > SlideWallMaxNormalY)
            {
                continue;
            }
            Vector3 h = new(n.X, 0f, n.Z);
            if (h.LengthSquared() < 0.0001f)
            {
                continue;
            }
            h = h.Normalized();
            // Orient away from the obstacle; don't depend on the engine's
            // convention for which body the normal points out of.
            Vector3 p = state.GetContactLocalPosition(i);
            if (h.X * (center.X - p.X) + h.Z * (center.Z - p.Z) < 0f)
            {
                h = -h;
            }
            _slideNormals[_slideNormalCount++] = h;
        }
    }

    // `dir` (unit, horizontal) with the component into each captured wall
    // removed, renormalised to full speed so a sliding mob doesn't crawl.
    private Vector3 SlideAlongContacts(Vector3 dir)
    {
        int count = _slideNormalCount;
        if (count == 0 || !CVars.debugMobSlide.Value)
        {
            return dir;
        }
        // Two passes: projecting off one wall of a corner can push back into
        // the other.
        Vector3 v = dir;
        bool touched = false;
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < count; i++)
            {
                float into = v.Dot(_slideNormals[i]);
                if (into < 0f)
                {
                    v -= _slideNormals[i] * into;
                    touched = true;
                }
            }
        }
        if (!touched)
        {
            return dir;
        }
        float len = v.Length();
        if (len < SlideMinTangent)
        {
            return dir;
        }
        v /= len;
        for (int i = 0; i < count; i++)
        {
            if (dir.Dot(_slideNormals[i]) < 0f)
            {
                v -= _slideNormals[i] * SlideHugFraction;
            }
        }
        return v;
    }

    private bool TryStepUp(Vector3 dir)
    {
        return IsClimbableStepAhead(dir) && LiftOverStep();
    }

    // The geometry half of TryStepUp: is there a terrain riser at ankle height
    // along `dir` with open space above maxStepHeight? The riser must be
    // TERRAIN (Environment): a bush or rock is not a step — the pathfinder never
    // routes onto a prop — and reading a prop shorter than the head probe as
    // one lifted mobs up the side of it, pinned against it mid-air. The head
    // probe still checks every Solid, so a bush standing ON a step refuses it.
    private bool IsClimbableStepAhead(Vector3 dir)
    {
        MobData data = _simState.MobData;
        if (data == null || data.maxStepHeight <= 0 || data.stepClimbSpeed <= 0f)
        {
            return false;
        }
        float radius = _collisionShape?.Shape is CapsuleShape3D cap ? cap.Radius : 0.4f;
        float reach = radius + StepLookahead;
        Vector3 feet = GlobalPosition;

        Vector3 footFrom = feet + Vector3.Up * StepFootProbeHeight;
        if (!Raycast(footFrom, footFrom + dir * reach, ECollisionLayer.Environment))
        {
            return false;
        }

        // If this also hits, the obstacle is taller than one step — a wall,
        // not a curb.
        float clearHeight = data.maxStepHeight + StepClearanceMargin;
        Vector3 headFrom = feet + Vector3.Up * clearHeight;
        return !RaycastSolid(headFrom, headFrom + dir * reach);
    }

    // Set vertical velocity directly (like ApplyKnockback) so the rise
    // dominates gravity this tick. The horizontal impulse already applied
    // carries the body forward onto the ledge as it clears.
    private bool LiftOverStep()
    {
        // A ledge drop or knockback arc shouldn't be mistaken for walking into
        // a step — only assist when not significantly descending.
        Vector3 v = LinearVelocity;
        if (v.Y < StepFallGate)
        {
            return false;
        }
        LinearVelocity = new Vector3(v.X, _simState.MobData.stepClimbSpeed, v.Z);
        return true;
    }

    // Deep-water analogue of TryStepUp: hauls a swimming mob out onto a bank.
    // A buoyancy-pinned mob can't use TryStepUp — step-up is suppressed while
    // swimming and buoyancy fights any rise above the surface — so a mob whose
    // path runs out of the water would otherwise wedge against the bank forever.
    //
    // The crucial difference from TryStepUp is the reference frame: probes are
    // measured from the WATER SURFACE, not the mob's floating feet (which sit
    // swimDepth below it). That matches exactly how the pathfinder
    // priced the exit — WalkabilityGrid stores a water cell's surface at the top
    // water voxel and lets A* route onto any dry cell within maxStepHeight of
    // it — so every bank A* steered the mob toward clears here too, and the
    // climbable height stays consistent regardless of how deep the mob floats.
    // Sets _exitingWater so ApplyWaterPhysics yields the vertical axis this tick.
    private void TryWaterExit(Vector3 dir)
    {
        MobData data = _simState.MobData;
        if (data == null || data.maxStepHeight <= 0 || data.stepClimbSpeed <= 0f)
        {
            return;
        }
        // dir arrives horizontal (Y stripped) and normalized; bail if degenerate.
        if (dir.LengthSquared() < 0.0001f)
        {
            return;
        }

        float radius = _collisionShape?.Shape is CapsuleShape3D cap ? cap.Radius : 0.4f;
        float reach = radius + StepLookahead;
        Vector3 atSurface = new Vector3(GlobalPosition.X, _waterSurfaceY, GlobalPosition.Z);

        // Bank wall just under the surface directly ahead?
        Vector3 footFrom = atSurface - Vector3.Up * WaterExitProbeDepth;
        if (!RaycastSolid(footFrom, footFrom + dir * reach))
        {
            return;
        }

        // Is the space above the bank top (surface + maxStepHeight) clear? If
        // this also hits, the bank is taller than a step — a wall the pathfinder
        // wouldn't have routed an exit through — so refuse the lift.
        float clearHeight = data.maxStepHeight + StepClearanceMargin;
        Vector3 headFrom = atSurface + Vector3.Up * clearHeight;
        if (RaycastSolid(headFrom, headFrom + dir * reach))
        {
            return;
        }

        // Climbable bank: drive up at stepClimbSpeed (the horizontal swim
        // impulse already applied carries the body forward onto the ledge as it
        // crests) and flag the exit so buoyancy doesn't damp the rise.
        Vector3 v = LinearVelocity;
        LinearVelocity = new Vector3(v.X, data.stepClimbSpeed, v.Z);
        _exitingWater = true;
    }

    // Diagnostic probe (debug_companion): reports what's directly ahead in
    // `dir` using the same two rays TryStepUp uses. obstacleAhead = something at
    // ankle height blocks forward motion; wallAbove = the space at
    // maxStepHeight+margin is ALSO blocked, i.e. a wall the step-up refuses
    // rather than a curb it would climb. So a stalled follower's log can tell
    // "pathed into a wall" (both true → nav routed it badly) from "step too
    // tall / step-up declined" (obstacleAhead only). dir need not be normalized.
    public void ProbeForwardObstacle(Vector3 dir, out bool obstacleAhead, out bool wallAbove, out float maxStep)
    {
        obstacleAhead = false;
        wallAbove = false;
        maxStep = _simState?.MobData?.maxStepHeight ?? 0f;
        dir.Y = 0f;
        if (dir.LengthSquared() < 0.0001f)
        {
            return;
        }
        dir = dir.Normalized();
        float radius = _collisionShape?.Shape is CapsuleShape3D cap ? cap.Radius : 0.4f;
        float reach = radius + StepLookahead;
        Vector3 feet = GlobalPosition;
        Vector3 footFrom = feet + Vector3.Up * StepFootProbeHeight;
        obstacleAhead = RaycastSolid(footFrom, footFrom + dir * reach);
        Vector3 headFrom = feet + Vector3.Up * (maxStep + StepClearanceMargin);
        wallAbove = RaycastSolid(headFrom, headFrom + dir * reach);
    }

    // Single forward ray against terrain/props only (Solid). Mobs live on the
    // Mob layer, so this never self-hits or catches a neighbour — the step
    // probe climbs geometry, not crowds.
    private bool RaycastSolid(Vector3 from, Vector3 to)
    {
        return Raycast(from, to, ECollisionLayer.Solid);
    }

    private bool Raycast(Vector3 from, Vector3 to, ECollisionLayer mask)
    {
        using var query = PhysicsRayQueryParameters3D.Create(from, to, (uint)mask);
        return GetWorld3D().DirectSpaceState.IntersectRay(query).Count > 0;
    }

    public void ApplyImpulse(Vector3 impulse)
    {
        Wake();
        // Burrowed mobs are pinned — the per-tick Freeze + zero-velocity
        // block in _PhysicsProcess holds them put, and the inner
        // ApplyCentralImpulse below would also flip Freeze off as a side
        // effect, so reject impulses outright while dug in. The path
        // block above already gates on `burrowPin`; this guard catches
        // any external caller (e.g. Player.PushTouchedMobs).
        if (burrowing || burrowed)
        {
            return;
        }
        // ApplyCentralImpulse is a method, so caching its result
        // doesn't apply — but skipping it for an effectively-zero
        // impulse saves a Jolt call per stable mob per frame.
        if (impulse.X != 0f || impulse.Y != 0f || impulse.Z != 0f)
        {
            if (Freeze)
            {
                Freeze = false;
            }
            _impulseApplied = true;
            ApplyCentralImpulse(impulse);
        }
    }

    // Pure prediction — no state mutation. Folds crit/backstab once (mirroring
    // Hit()'s swap so the impact pick sees the same values, e.g. Lethal when
    // crit damage finishes a mob the base damage wouldn't) and mirrors Damage()'s
    // armor/health resolution to pick the EHitResult, returning both the result
    // and the trigger flags that actually folded in a single pass. Splitting this
    // from Damage keeps damage application as a one-way notification, the shape we
    // want for networked play (prediction on the client, authoritative apply on
    // the server); the attacker uses Triggers to layer per-tier crit/backstab
    // overlays on the base impact fx.
    public HitPrediction PredictHit(HitInfo hit)
    {
        if (!alive || burrowed)
        {
            return HitPrediction.None;
        }
        hit = ResolveTriggers(hit);
        ApplyResistance(ref hit);
        float incoming = hit.healthDamage;
        EHitResult result;
        if (incoming <= 0f)
        {
            result = EHitResult.None;
        }
        // An armor-penetrating hit skips armor entirely and lands on health.
        // Otherwise armor (when present) absorbs the whole hit.
        else if (armor > 0f && !hit.ArmorPenetrated)
        {
            result = EHitResult.Armor;
        }
        else
        {
            result = incoming >= health ? EHitResult.Lethal : EHitResult.Health;
        }
        return new HitPrediction(result, hit.triggers);
    }

    public void Hit(HitInfo hit)
    {
        Wake();
        if (!alive || burrowed)
        {
            return;
        }

        // Crit: a dizzy or untriggered (unaware) mob takes the attacker's
        // crit payload, not the regular one. Swap before everything so armor,
        // health, status, and the in-Damage wake-up all read the crit values
        // consistently. Backstab folds on top independently — a purely positional
        // gate (no awareness requirement), so OnCrit and OnBackstab fire together
        // on an unaware backstab and OnBackstab alone on an alerted one.
        hit = ResolveTriggers(hit);

        // External-interrupt damage during an in-flight attack — interrupt
        // before applying damage so abortEvents fire on coherent pre-damage
        // state. Gated by the action's profile.interruptOnDamage and the
        // tier's canInterrupt; non-interruptible swings keep going.
        _runner?.TryInterrupt();

        // Becoming aware of the attacker. Singleplayer assumes slot[0]
        // tracks the player, so only player-sourced hits write a perception
        // edge here — non-player damage (DamageZone, traps) leaves the
        // perception array alone until it grows multi-source support. Done
        // before Damage so the trigger is recorded even on a killing blow.
        if (hit.source is Player attacker)
        {
            ref PerceptionState slot = ref _simState.PerceptionTargets[0];
            slot.target = attacker;
            slot.perception = 1f;
            if (!slot.triggered)
            {
                slot.triggeredTimeMs = _world.GameTimeMs;
            }
            slot.triggered = true;
            slot.lastKnownPosition = attacker.GlobalPosition;
        }
        // Struck by a mob on the opposite side of the player divide (e.g. a
        // hostile hit by the player's companion) — latch immediate threat
        // awareness toward it so a threat-scanning mob retaliates without waiting
        // for perception to accumulate, mirroring the player-slot edge above.
        // Gated to mobs that actually scan (dangerous hostiles / companions) and
        // to a cross-side attacker, so the latch agrees with what
        // AccumulateThreatPerception tracks next tick. Aggro is credited in Damage.
        else if (hit.source is Mob mobAttacker
            && _simState.MobData != null
            && (_simState.MobData.dangerous || IsCompanion)
            && Teams.IsPlayerSide(mobAttacker.ActorTeam) != Teams.IsPlayerSide(ActorTeam))
        {
            ref PerceptionState slot = ref _simState.ThreatPerception;
            slot.target = mobAttacker;
            slot.perception = 1f;
            slot.triggered = true;
            slot.canSee = true;
            slot.lastKnownPosition = mobAttacker.GlobalPosition;
        }

        Damage(hit);

        // First-hit yell so nearby mobs converge to investigate. After
        // Damage so a killing or incapacitating blow doesn't yell — CC'd
        // mobs are silent for the same reason TickAI suppresses their
        // AIOutput. The Yell vocalization flips _simState.Yelled, mirroring the
        // AIOutput-driven path from BehaviorAttack / BehaviorFlee.
        if (alive && !incapacitated && !_simState.Yelled && hit.source is Node3D sourceNode)
        {
            Vocalize(EVocalization.Yell, sourceNode.GlobalPosition);
        }
    }

    // Broadcast a directed investigation from a Yell to every mob that can hear
    // it. "Can hear" reuses the decibels model — the yell is audible to a
    // receiver within decibels * its hearingRange (wind/fog adjusted) — so a
    // keen-eared mob is summoned from farther than a dull one. Allies walk over
    // to inspect; everyone else only glances (lookOnly). Whether an ally
    // actually investigates vs looks is still up to its brain (does it wire an
    // investigate behavior) — see HasActionableInvestigationCondition.
    private void BroadcastInvestigation(Vector3 point, float decibels)
    {
        if (decibels <= 0f || _world?.MobSpatialHash == null || mobData == null)
        {
            return;
        }
        using (Profiler.Sample("Mob.YellBroadcast"))
        {
            // Generous spatial bound (the precise per-receiver gate is below);
            // MaxListenerHearingRange caps how far any receiver's hearing reaches.
            _yellReceivers.Clear();
            _world.MobSpatialHash.QueryRadius(GlobalPosition, MaxListenerHearingRange, _yellReceivers, exclude: this);
            ETeam yellerTeam = BaseTeam;
            foreach (Mob mob in _yellReceivers)
            {
                MobData receiverData = mob.mobData;
                if (receiverData == null)
                {
                    continue;
                }
                float audibleDistance = decibels * receiverData.hearingRange
                    * PlayerPerception.HearingRangeMultiplier(_world, mob.GlobalPosition);
                if (audibleDistance <= 0f
                    || GlobalPosition.DistanceSquaredTo(mob.GlobalPosition) > audibleDistance * audibleDistance)
                {
                    continue;
                }
                bool lookOnly = mob.BaseTeam != yellerTeam;
                mob.Investigate(
                    point,
                    receiverData.investigateRange,
                    (ulong)(receiverData.investigateCancelTime * 1000f),
                    (ulong)(receiverData.investigatePauseTime * 1000f),
                    lookOnly);
            }
        }
    }

    // Crit decision — combines an unconditional "untriggered mob is always
    // crit" gate (sneak attack pre-aggro) with a probabilistic roll for
    // triggered mobs: the attack's own base chance (DamageData.critChance,
    // carried on the hit) composed with this mob's vulnerable score as
    // independent probabilities, 1 - (1 - critChance) * (1 - vulnerable) —
    // dizzy authors vulnerable=1, so a dizzied triggered mob always crits.
    // Reads HitInfo.critRoll so the attacker's PredictHit prediction and the
    // receiver's ResolveTriggers agree on the outcome of this swing.
    private bool IsCritEligible(HitInfo hit)
    {
        float chance = 1f - (1f - Mathf.Clamp(hit.critChance, 0f, 1f)) * (1f - vulnerable);
        if (chance >= 1f)
        {
            return true;
        }
        if (chance <= 0f)
        {
            return false;
        }
        return hit.critRoll < chance;
    }

    // Backstab geometry — the attacker is the player and attacked from within
    // PlayerData.backstabAngle of the mob's facing direction (mob facing away
    // from the player). Purely positional: awareness no longer matters, so a
    // backstab lands even on a triggered mob that's turned its back. XZ only;
    // vertical offset doesn't change the directional intent.
    private bool IsBackstab(HitInfo hit)
    {
        if (hit.source is not Player attacker) { return false; }
        if (mobData is { canBeBackstabbed: false }) { return false; }
        PlayerData pd = attacker.data;
        if (pd == null) { return false; }
        Vector3 mobForward = GlobalTransform.Basis.Z;
        mobForward.Y = 0f;
        Vector3 toMob = GlobalPosition - attacker.GlobalPosition;
        toMob.Y = 0f;
        if (mobForward.LengthSquared() < 0.0001f) { return false; }
        if (toMob.LengthSquared() < 0.0001f) { return false; }
        float cosAngle = mobForward.Normalized().Dot(toMob.Normalized());
        return cosAngle >= Mathf.Cos(pd.backstabAngle);
    }

    // Single crit/backstab test + fold — the one place these conditions are
    // evaluated per hit. Runs each check once and applies the standard bonus plus
    // any authored OnCrit / OnBackstab modifiers (HitInfo.ApplyCrit /
    // ApplyBackstab), which record the trigger flag only when a bonus applies.
    // Crit applies first, then backstab on top independently — a purely
    // positional gate (no awareness requirement), so they fire together on an unaware backstab and OnBackstab
    // alone on an alerted one. Shared by PredictHit (on a copy) and Hit (the
    // authoritative apply); the attacker reads the resulting flags to spawn
    // ItemAction.impactCritEffect / impactBackstabEffect on the base impact cue.
    // OnDizzy isn't handled here (it depends on the post-hit dizzy-buildup cross,
    // folded later in Damage's ApplyHitBuildups pass).
    private HitInfo ResolveTriggers(HitInfo hit)
    {
        SimData simData = _world.SimData;
        if (IsCritEligible(hit)) { hit.ApplyCrit(simData.critMultiplier); }
        if (IsBackstab(hit)) { hit.ApplyBackstab(simData.backstabMultiplier); }
        return hit;
    }

    public void Damage(HitInfo hit)
    {
        Wake();
        // A plot-protected individual shrugs off every hit, payload and
        // statuses included.
        if (IsInvulnerable)
        {
            return;
        }
        // Stamp the hit time for behaviors that react to being attacked
        // (BehaviorRetreat / HurtWhileTargetSafeCondition). Any hit reaching
        // here counts, including armor-only ones — a shot is a shot.
        LastDamagedMs = _world?.GameTimeMs ?? 0;
        // Where this hit came from, for Mob.Die's corpse broadcast — it has no
        // HitInfo of its own. Only a creature gives a direction worth looking
        // in; a trap / hazard / the world is a place, so the flag says which.
        if (hit.source is Node3D damageSource)
        {
            _simState.LastDamageSourcePosition = damageSource.GlobalPosition;
            _simState.LastDamageFromActor = damageSource is Player || damageSource is Mob;
            _simState.LastDamageSourceId = damageSource.GetInstanceId();
        }
        else
        {
            _simState.LastDamageFromActor = false;
            _simState.LastDamageSourceId = 0;
        }
        // Bestiary kill credit: any damaging hit sourced from the player
        // latches the flag, even when armor soaks the payload. Status-
        // effect ticks and trap damage don't pass through here, so they
        // can't grant credit on their own — but a player setting a mob
        // on fire and then walking away still earns credit because the
        // initial player hit already flipped the flag.
        if (hit.source is Player attackingPlayer)
        {
            _simState.DamagedByPlayer = true;
            // The player swinging at a mob counts as entering combat — releases a
            // guard companion to escalate from wary to attacking (Player.CombatEngaged).
            attackingPlayer.NotifyCombatEngaged();
        }
        // Receiver-side resistance fold. Modulates healthDamage / armorPenetration /
        // blunt / knockback in place so all downstream uses (hit.ArmorPenetrated,
        // armor chip mult, knockback impulse) see the resistance-scaled
        // values without needing per-site composition.
        ApplyResistance(ref hit);
        float incoming = hit.healthDamage;
        // Aggro: credit the attacker with (resisted) health damage * the hit's
        // aggroMultiplier so this mob's target selection favors whoever has hurt
        // it most. Uses the pre-armor figure — chipping armor is still aggression
        // — and is independent of awareness/perception (the two are separate
        // mechanics; see AggroTracker).
        if (hit.source is Node3D aggroSource && hit.aggroMultiplier > 0f && incoming > 0f)
        {
            AddAggro(aggroSource, incoming * hit.aggroMultiplier);
        }
        // Armor handling. Bypass-aware split: a portion of `incoming` skips
        // armor entirely (discrete `ArmorPenetrated` = full bypass; continuous
        // `armorBypassFraction` = partial), the rest is "absorbable" and
        // piles onto the armor chip scaled by `1 + hit.blunt`. Armor that
        // SURVIVES the chip soaks the whole absorbable slice — none through,
        // only the pre-resolved bypass lands. But the blow that BREAKS the
        // armor (chip >= remaining armor) shatters it and provides no
        // protection: the full hit (absorbable + bypass) lands on health. The
        // recharge window resets on any absorbable hit that touches armor,
        // including blows that land while armor is already depleted (a
        // sustained beating keeps the recover window from starting). A
        // pure-penetration hit (armorPenetration=1, etc.) never touches armor
        // and so doesn't extend the window.
        float bypassFraction = hit.ArmorPenetrated ? 1f : hit.armorBypassFraction;
        float bypassed = incoming * bypassFraction;
        float absorbable = incoming - bypassed;
        float armorAbsorbed = 0f;
        if (absorbable > 0f && armor > 0f)
        {
            float armorDamage = absorbable * (1f + hit.blunt);
            if (armorDamage < armor)
            {
                // Armor survives: soaks the whole absorbable slice.
                armorAbsorbed = armorDamage;
                armor -= armorDamage;
                RefreshArmorRecharge(true);
                incoming = bypassed;
            }
            else
            {
                // Breaking blow: armor shatters and stops nothing — the full
                // hit lands on health (incoming left at bypassed + absorbable).
                armor = 0f;
                RefreshArmorRecharge(false);
            }
        }
        else if (absorbable > 0f && maxArmor > 0f)
        {
            // Armor already depleted but the mob still has armor capacity: the
            // hit lands fully on health (incoming unchanged), yet we push the
            // recover window out so repeated blows don't let armor refill.
            RefreshArmorRecharge(false);
        }

        // Any hit wakes an incapacitated mob — dizzy today, future frozen /
        // knocked-down without touching this. Sampled here, woken after the
        // buildup pass below, so the waking blow can't re-stun.
        bool wasIncapacitated = incapacitated;

        // Buildup contributions — funnel into per-effect meters / immediate
        // applies and fold any crossed-threshold effect's applyTrigger (Dizzy
        // fires OnDizzy) back onto the hit before the hitstun/knockback reads
        // below so authored "extra knockback on the hit that landed dizzy"
        // overrides apply. Skipped on a lethal hit: a corpse shouldn't accrue
        // meters or catch fire/poison. Die() clears effects anyway, so this
        // mainly avoids the wasted apply-then-wipe — and keeps a killing blow
        // from firing an OnDizzy fold the dead mob can't use. Predicted from
        // `health - incoming` (post-armor), mirroring the health<=0 Die check
        // below, so survivors still get the full early fold.
        bool appliedBuildup = false;
        if (health - incoming > 0f)
        {
            appliedBuildup = _statusEffects.ApplyHitBuildups(ref hit, incoming);
            if (incoming > 0f || armorAbsorbed > 0f)
            {
                _statusEffects.ApplyOnDamaged(hit.tags);
            }
            // Discrete hits only, as on the player.
            if (!hit.dot)
            {
                _statusEffects.RetaliateOnHit(hit, this);
            }
        }
        else if (CVars.debugBuildup.Value && hit.buildups != null)
        {
            GD.Print($"[buildup] {Name}: lethal hit ({incoming:0.#} vs {health:0.#} hp), buildups skipped");
        }
        if (wasIncapacitated)
        {
            _statusEffects.ClearIncapacitating();
        }

        // Hitstun + knockback: stack on top of any buildup handling above so a
        // sub-threshold buildup hit still flinches and shoves. Direction comes
        // from the sender via HitInfo.KnockbackDirection — a zero direction means
        // no knockback regardless of distance.
        if (hit.hitstun > 0f)
        {
            _simState.HitstunTime = Mathf.Max(_simState.HitstunTime, hit.hitstun);
            PlayOneShot(EAnimation.Hitstun);
        }
        float knockbackDistance = hit.knockbackDistance;
        if (knockbackDistance > 0f && hit.knockbackTime > 0f && hit.KnockbackDirection != Vector3.Zero)
        {
            Vector3 dir = hit.KnockbackDirection;
            dir.Y = 0f;
            if (dir.LengthSquared() > 0.0001f)
            {
                // Constant-velocity knockback: distance / time gives the
                // m/s the body needs to hold during the KnockbackTime
                // window to travel exactly `distance` meters. _PhysicsProcess
                // forces this onto LinearVelocity each tick and suppresses
                // LinearDamp so the integral lands on `distance`; the
                // trailing-edge snap below kills residual velocity once the
                // window expires. Beats impulse + damp integration because
                // the result is exact and trivially predictable.
                float speed = knockbackDistance / hit.knockbackTime;
                _simState.KnockbackVelocity = dir.Normalized() * speed;
                _simState.KnockbackTime = Mathf.Max(_simState.KnockbackTime, hit.knockbackTime);
                if (Freeze)
                {
                    Freeze = false;
                }
            }
        }

        health -= incoming;
        bool lethal = health <= 0f;
        // Blood on every wounding hit, the killing one included. Suppressed for
        // continuous DoT hits so a damage zone doesn't spurt every physics frame.
        if (incoming > 0f && !hit.dot)
        {
            BloodSpill.Spill(_simState.MobData?.blood, _world, in hit, _hurtBox?.Center ?? GlobalPosition, lethal);
        }
        if (lethal)
        {
            Die();
        }
        else if (incoming > 0f && !hit.dot)
        {
            SpawnVoice(_voice?.hurt);
        }

        // Floating-number HUD feedback. Armor chip and armor-penetrated health damage
        // both show — total = whatever the bar actually moved (capped by what
        // armor / health had to give). DoT hits route into the per-second
        // accumulator; one-shot hits fire onDamage immediately. Mirrors the
        // path in Player.OnHurtBoxHit so player + mob HUD text behaves the
        // same regardless of which actor took the hit.
        float totalShown = armorAbsorbed + Mathf.Max(0f, incoming);
        if (hit.dot)
        {
            if (totalShown > 0f)
            {
                _dotHud.AddDamage(totalShown);
            }
        }
        else if (ShowsHudFeedback())
        {
            // Round to what the number would actually read — a hit resisted below
            // 0.5 shows no positive number on its own.
            if (Mathf.RoundToInt(totalShown) > 0)
            {
                GameClient.Current?.onDamage?.Invoke(hudPosition, totalShown, hit.HudDamageType());
            }
            else if (appliedBuildup)
            {
                // No damage, but a status buildup landed — show a "0" so the hit
                // still registers as connecting rather than vanishing.
                GameClient.Current?.onHudText?.Invoke(hudPosition, "0", EHudTextType.DamageLight);
            }
            else
            {
                // The hit moved nothing — no damage, no buildup: a whiff.
                GameClient.Current?.onHudText?.Invoke(hudPosition, Loc.Get(Loc.Keys.combat_miss), EHudTextType.Miss);
            }
        }
    }

    // Mirrors Player.AddStatusEffect: run apply-time payloads (heal, cleanse), then
    // keep the lingering state unless the effect is instantaneous. A mob can roll a
    // fairy boon via the random pick, so Restore heals + cleanses it.
    public StatusEffectState AddStatusEffect(StatusEffectData data, float potency = 1f)
    {
        if (data == null)
        {
            return null;
        }
        if (data.instantHealPercent > 0f)
        {
            health = Mathf.Min(maxHealth, health + maxHealth * data.instantHealPercent);
        }
        if (data.instantaneous)
        {
            // One-shot blessing: no lingering state, but still honor its
            // removesOnApply cleanse (Add, which normally runs it, is skipped).
            _statusEffects.ApplyRemovesOnApply(data);
            return null;
        }
        return _statusEffects.Add(data, potency: potency);
    }

    // Land a combat buildup contribution (with the mob's resistance fold) and
    // report whether it crossed — the receiver-side entry point chain lightning
    // uses to gate its next hop. See StatusEffectController.AddCombatBuildup.
    public bool ApplyCombatBuildup(StatusEffectData effect, float amount) => _statusEffects?.AddCombatBuildup(effect, amount) ?? false;

    public void RemoveStatusEffect(StatusEffectState state) => _statusEffects.Remove(state);

    public void RemoveStatusEffectsByTagMask(EHitTag mask) => _statusEffects.RemoveByTagMask(mask);

    public void RemoveStatusEffectsOfType(StatusEffectData data) => _statusEffects.RemoveAllOfType(data);

    // IActionActor — restore HP, clamped at maxHealth. Routes through the
    // status-health path so a vampiric mob heal shows its floating heal number
    // the same way a heal-over-time tick does. Heals skip armor (armorPenetration 1).
    public void Heal(float amount)
    {
        if (amount <= 0f || !alive)
        {
            return;
        }
        ApplyStatusHealthDelta(amount, 1f, EHitTag.None);
    }

    // Signed HP delta from a status-effect tick. ArmorPenetration in [0, 1] controls
    // the armor split on the damage branch — 1 (the status-effect default)
    // drops the chunk straight onto health; less than 1 routes the
    // absorbable slice through armor and chips the bar. Heals skip armor
    // entirely. Skips Damage()'s blood / hurt-VO oneshots — those would spam
    // every tick.
    private void ApplyStatusHealthDelta(float delta, float armorPenetration, EHitTag tags)
    {
        if (delta == 0f || !alive)
        {
            return;
        }
        float before = health;
        if (delta > 0f)
        {
            health = Mathf.Min(maxHealth, health + delta);
        }
        else
        {
            float damage = -delta;
            float p = Mathf.Clamp(armorPenetration, 0f, 1f);
            float bypassed = damage * p;
            float absorbable = damage - bypassed;
            // A DoT that bypasses armor (poison / heal, armorPenetration=1) has
            // absorbable==0 and never enters here, so it can't stall recovery.
            // One that chips armor (burn, armorPenetration<1) refreshes the
            // recharge window exactly like a direct hit.
            if (absorbable > 0f && armor > 0f)
            {
                armor = Mathf.Max(0f, armor - absorbable);
                RefreshArmorRecharge(armor > 0f);
            }
            else if (absorbable > 0f && maxArmor > 0f)
            {
                RefreshArmorRecharge(false);
            }
            if (!IsInvulnerable)
            {
                health = Mathf.Max(0f, health - bypassed);
                if (health <= 0f)
                {
                    Die();
                }
                else
                {
                    _statusEffects.ApplyOnDamaged(EHitTag.None);
                }
            }
        }
        // Status-effect ticks already fire at 1Hz from StatusEffectController,
        // so route directly through onDamage / onHeal — no DoT accumulation
        // needed. Use the realized HP change rather than `delta` so a heal
        // clamped at maxHealth (or a damage tick clamped at 0) only announces
        // what actually moved.
        float change = health - before;
        GameClient client = GameClient.Current;
        if (client != null && ShowsHudFeedback())
        {
            if (change > 0f)
            {
                client.onHeal?.Invoke(hudPosition, change, EHudTextType.HealLight);
            }
            else if (change < 0f)
            {
                client.onDamage?.Invoke(hudPosition, -change, EHudTextType.DamageLight);
            }
        }
    }

    // Status-effect MAX-health decay callback (see
    // StatusEffectData.maxHealthDrainPerSecond). Shrinks the persisted MaxHealth,
    // clamps current Health down to follow, and dies when the max is exhausted.
    // Deliberately routes nothing through onDamage / the DoT path, so a withering
    // summon drains away with no floating damage number — the shrinking health
    // bar is the only feedback. Die() self-guards on !alive against re-entry.
    private void DrainMaxHealth(float amount)
    {
        if (amount == 0f || !alive || IsInvulnerable)
        {
            return;
        }
        _simState.MaxHealth = Mathf.Max(0f, _simState.MaxHealth - amount);
        // Clamp against the live cap (base + active modifiers), not the raw base,
        // so a +MaxHealth buff keeps its headroom while the base withers. Death
        // still triggers when the drainable base is exhausted.
        float liveMax = maxHealth;
        if (_simState.Health > liveMax)
        {
            _simState.Health = liveMax;
        }
        if (_simState.MaxHealth <= 0f)
        {
            Die();
        }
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
            _simState.ArmorDepleted = false;
            _simState.ArmorRechargeStartMs = now + (ulong)(mobData.armorRechargeDelay * 1000f);
        }
        else
        {
            if (!_simState.ArmorDepleted)
            {
                _simState.ArmorDepleted = true;
                SpawnWorldEffect(_armorDepletedFx);
            }
            _simState.ArmorRechargeStartMs = now + (ulong)(mobData.armorRecoverTime * 1000f);
        }
        _simState.ArmorRecharging = false;
        SyncArmorMeshes();
    }

    // Shows MobData.armorMeshNames while the armor pool is above zero. Cached so
    // the per-tick call only crosses into the scene on a change; -1 forces the
    // first push at spawn.
    private int _armorMeshesShown = -1;

    private void SyncArmorMeshes()
    {
        string[] names = mobData?.armorMeshNames;
        if (_modelAnimator == null || names == null || names.Length == 0)
        {
            return;
        }
        int shown = armor > 0f ? 1 : 0;
        if (shown == _armorMeshesShown)
        {
            return;
        }
        _armorMeshesShown = shown;
        _modelAnimator.SetMeshesVisible(names, shown == 1);
    }

    private void TickArmor(float dt)
    {
        float max = maxArmor;
        // A shrinking cap (a +MaxArmor buff expiring) can leave current armor
        // above max; clamp down before the recharge early-out so it can't
        // strand there until the next hit. Increases leave armor alone — the
        // recharge below owns the climb to the new max, matching the player.
        if (armor > max)
        {
            armor = max;
        }
        if (max <= 0f || armor >= max)
        {
            return;
        }
        ulong now = _world?.GameTimeMs ?? 0;
        if (now < _simState.ArmorRechargeStartMs)
        {
            return;
        }
        if (!_simState.ArmorRecharging)
        {
            _simState.ArmorRecharging = true;
            SpawnWorldEffect(_simState.ArmorDepleted ? _armorRecoverStartFx : _armorRechargeStartFx);
        }
        MobData md = mobData;
        // Rate is derived from the (level-scaled) max so a full refill always
        // takes armorRechargeTime seconds — a leveled mob's larger pool recharges
        // in the same time, no explicit level factor needed. The flat delays
        // (armorRechargeDelay / armorRecoverTime) stay as timing feel.
        float rechargeTime = md?.armorRechargeTime ?? 0f;
        float speed = rechargeTime > 0f ? max / rechargeTime : 0f;
        armor = Mathf.Min(max, armor + speed * dt);
        if (armor >= max)
        {
            _simState.ArmorDepleted = false;
        }
    }

    // Counts the per-hit flinch + knockback windows down each physics tick.
    // The hitstun anim is a one-shot (latched via PlayOneShot in Damage), so
    // this method only owns the state-clear for that field — the animator
    // naturally falls out of the anim when it finishes or another PlayOneShot
    // replaces it. Knockback is two-phase: while KnockbackTime > 0 the body's
    // horizontal velocity is forced to KnockbackVelocity (see ApplyKnockback);
    // when the timer hits zero we snap horizontal velocity to zero so the body
    // doesn't coast past the authored distance.
    private void TickHitstun(float dt)
    {
        if (_simState.HitstunTime > 0f)
        {
            _simState.HitstunTime = Mathf.Max(0f, _simState.HitstunTime - dt);
        }
        if (_simState.KnockbackTime > 0f)
        {
            _simState.KnockbackTime = Mathf.Max(0f, _simState.KnockbackTime - dt);
            if (_simState.KnockbackTime <= 0f)
            {
                // Trailing edge — kill residual horizontal velocity so the
                // body stops cleanly at distance. Y is preserved so gravity
                // / buoyancy continue uninterrupted.
                LinearVelocity = new Vector3(0f, LinearVelocity.Y, 0f);
                _simState.KnockbackVelocity = Vector3.Zero;
            }
        }
    }

    // Forces horizontal velocity to the cached knockback vector each tick
    // during the window. Bypasses LinearDamp + path-driven impulses (the AI
    // gate above already returns aiOutput=default during hitstun, so there's
    // no pathTarget block running) so the body covers exactly `distance`
    // meters over `time` seconds.
    private void ApplyKnockback()
    {
        if (_simState.KnockbackTime <= 0f)
        {
            return;
        }
        if (Freeze)
        {
            Freeze = false;
        }
        _impulseApplied = true;
        Vector3 v = _simState.KnockbackVelocity;
        LinearVelocity = new Vector3(v.X, LinearVelocity.Y, v.Z);
    }

    // Mirrors TickHitstun for the ApplyMotion window. Counts MotionTime down
    // each tick; on the trailing edge snaps horizontal velocity to zero so a
    // dart ends crisp rather than coasting past the authored distance.
    private void TickMotion(float dt)
    {
        if (_simState.MotionTime <= 0f)
        {
            return;
        }
        _simState.MotionTime = Mathf.Max(0f, _simState.MotionTime - dt);
        if (_simState.MotionTime <= 0f)
        {
            LinearVelocity = new Vector3(0f, LinearVelocity.Y, 0f);
            _simState.MotionVelocity = Vector3.Zero;
            _simState.MotionFreezeGravity = false;
        }
    }

    // Mirrors ApplyKnockback for ApplyMotion. Forces horizontal velocity to
    // the cached motion vector each tick during the window so the dart
    // overrides any residual path impulse. Knockback wins ties because
    // ApplyKnockback runs after this in _PhysicsProcess and writes the same
    // velocity — getting hit mid-dart redirects the body.
    private void ApplyMotionPhysics(float dt)
    {
        if (_simState.MotionTime <= 0f)
        {
            return;
        }
        if (Freeze)
        {
            Freeze = false;
        }
        _impulseApplied = true;
        Vector3 v = _simState.MotionVelocity;
        float y = _simState.MotionFreezeGravity ? 0f : LinearVelocity.Y;
        LinearVelocity = new Vector3(v.X, y, v.Z);
        if (_simState.MotionGroundStick)
        {
            StickMotionToGround(dt);
        }
    }

    // Hold a grounded dart on the ground for its duration.
    //
    // Without this the dart is simply ballistic: the line above forces the
    // horizontal velocity and leaves Y to gravity, so a lunge that overruns a
    // lip becomes a fall — and the nav layer, which is where a mob's ledge rule
    // lives, never saw the move. The player has the same rule for free, from the
    // other direction: its dash runs on a body that steps back down onto the
    // floor every tick and is stopped outright by the ledge barriers it masks in
    // while grounded.
    //
    // The follow distance is the mob's own maxStepHeight — the drop it could
    // have WALKED down. Deeper than that is a ledge, and a dart is not a way to
    // cross one.
    private void StickMotionToGround(float dt)
    {
        MobData data = _simState.MobData;
        if (data == null || dt <= 0f || _swimming)
        {
            return;
        }
        Vector3 dir = _simState.MotionVelocity;
        dir.Y = 0f;
        // Mount a curb the dart runs into instead of wedging against its face.
        // The path-driven step-up is suppressed for the whole locks-movement
        // action, and a dart has no steering with which to go around.
        if (dir.LengthSquared() > 0.0001f && TryStepUp(dir.Normalized()))
        {
            return;
        }
        if (!TryFindFootingY(data.maxStepHeight, out float footingY))
        {
            // Over a drop deeper than a stride. Nothing to hug — and nothing to
            // stop here either: the ledge barrier the body masks in already
            // refuses to let a dart cross a ledge, so reaching this means the
            // body is legitimately airborne and gravity should have it.
            return;
        }
        float gap = GlobalPosition.Y - footingY;
        if (gap <= 0f)
        {
            return;
        }
        // Drive the body down onto the surface this tick, but never slower than
        // it is already falling.
        Vector3 v2 = LinearVelocity;
        LinearVelocity = new Vector3(v2.X, Mathf.Min(v2.Y, -gap / dt), v2.Z);
    }

    // Y the body should rest at, given solid ground within `maxDrop` metres
    // below its feet. A voxel scan rather than a raycast: the feet sit at the
    // body origin and every other footing question in this class is asked of the
    // world the same way (see the settle-freeze probe in _PhysicsProcess).
    // Returns false over a drop deeper than maxDrop, which is what marks a lip.
    private bool TryFindFootingY(float maxDrop, out float footingY)
    {
        return TryFindFootingYAt(GlobalPosition, maxDrop, out footingY);
    }

    // As above, for a column the body is not standing in. `from` supplies the
    // XZ to probe AND the height the drop is measured from, so the caller asks
    // "could I step there from where I am", not "is there ground there".
    private bool TryFindFootingYAt(Vector3 from, float maxDrop, out float footingY)
    {
        footingY = 0f;
        WorldState ws = _world?.WorldState;
        if (ws == null)
        {
            return false;
        }
        Vector3 pos = from;
        int wx = Mathf.FloorToInt(pos.X);
        int wz = Mathf.FloorToInt(pos.Z);
        // Scanning SOLID voxels, but the answer is a SURFACE — the top face of
        // the solid, one above it. So the deepest solid worth looking at is the
        // one whose face still sits within maxDrop of the feet; floor the bound
        // instead and a probe meant to ask "am I standing on it" reaches a whole
        // voxel further than it says.
        int top = Mathf.FloorToInt(pos.Y - GroundProbeDepth);
        int bottom = Mathf.CeilToInt(pos.Y - maxDrop - 1f);
        for (int wy = top; wy >= bottom; wy--)
        {
            if (Blocks.IsSolid(ws.GetBlockWorld(wx, wy, wz)))
            {
                footingY = wy + 1;
                return true;
            }
        }
        return false;
    }

    private void Die()
    {
        if (!alive)
        {
            return;
        }

        alive = false;
        NotifyNestOfDeath();
        EnterCorpseBody();
        // Fire the death event before the despawn / fx cascade below so
        // subscribers see a consistent snapshot (mob still in the world,
        // sim state intact). GameClient bridges this into bestiary kill
        // credit when DamagedByPlayer is set.
        GameClient.Current?.NotifyMobKilled(_simState.Species, _simState.DamagedByPlayer);
        // Sim-side kill signal for quest counters (World.onMobKilled) — kept
        // separate from the client bridge above so quests don't depend on GameClient.
        _world?.NotifyMobKilled(_simState.Species, _simState.DamagedByPlayer);
        // End combat immediately if this was the last perceived threat (vs the
        // run-away grace). Routed here with the live instance + time because
        // NotifyMobKilled only carries the species.
        GameClient.Current?.Combat?.OnMobDied(this, _world.GameTimeMs);
        // Drop the elite crown — the marker is for live elites; a corpse keeps
        // no halo.
        if (_crown != null)
        {
            _crown.QueueFree();
            _crown = null;
        }
        // Drop every active status effect so any looping fx (dizzy stars,
        // burning crackle, wet drip) stops the moment the mob dies — same
        // "only runs while alive" rationale as the torch cleanup above.
        // Tick is already alive-gated, but loop fx instances would otherwise
        // persist on the corpse until QueueFree.
        _statusEffects.Clear();
        // The anim loop (run/idle footsteps) is otherwise only re-picked once the
        // Die one-shot finishes — UpdateAnimations returns early while it plays.
        UpdateAnimLoop(null);
        SpawnWorldEffect(_deathFx);
        SpawnVoice(_voice?.death);
        EjectLoot();
        EjectStuckArrows();
        // Don't unfreeze on death — a mob that was idle-pinned when it
        // died stays pinned. A mob that died mid-motion / from a hit
        // already has Freeze=false; the new auto-freeze branch above
        // re-pins it once it settles.
        PlayOneShot(EAnimation.Die);

        // Register the body so mobs that come across it later can react to it,
        // then hand a sighting to everyone who watched it happen (they get the
        // look-toward-the-killer leg that finding a body later cannot give).
        _world?.RegisterCorpse(this);
        BroadcastCorpseSighting();
        // The corpse stays in the tree and its AI no longer ticks, so neither the
        // attack behavior nor TreeExiting would take it off its encircle ring.
        _world?.EncircleAllocator.Leave(this);

        // Corpse-less species (the fairy orb, a nest): loot has been ejected and
        // the death fx fired above; now fade the body out in place (intangible
        // from this tick) instead of leaving a resting corpse. Zero ascent so it
        // goes where it died instead of rising like the escape vanish.
        if (mobData != null && mobData.despawnOnDeath)
        {
            StartVanish(0f, mobData.deathDespawnSeconds, EVanishEnd.FreeNode);
        }
    }

    // The physical state of a dead body, shared by a death in play (Die) and a
    // body placed dead (Initialize), so the two are the same corpse.
    private void EnterCorpseBody()
    {
        // Move the rigid body onto Dead and the hurtbox onto DeadHurtBox
        // so projectile sweeps / aim raycasts / melee + hitscan attack
        // masks (all keyed off Mob / HurtBox) stop picking up the corpse.
        // The body keeps Environment in its mask so it still rests on
        // terrain and knockback impulses carry the corpse through the rest
        // of the hitstun window. Split into two layers (matching
        // Burrowed/BurrowedHurtBox) so corpse-targeting tools can pick the
        // hurtbox shape without also catching the movement-collision volume.
        CollisionLayer = (uint)ECollisionLayer.Dead;
        CollisionMask = (uint)ECollisionLayer.Blocking;
        if (_hurtBox != null)
        {
            _hurtBox.CollisionLayer = (uint)ECollisionLayer.DeadHurtBox;
        }
        // A corpse doesn't brandish its weapon, and a lit torch goes dark.
        _heldVisual?.ExtinguishWeaponTorch();
        _heldVisual?.SetWeaponConcealed(true);
        AxisLockAngularY = false;
        // The GravityScale write and the flight collision-mask restore both live
        // in the alive branch of _PhysicsProcess and never run for a corpse, so
        // a mob killed mid-flight would otherwise keep GravityScale=0 and slide
        // forever (or hang in the air).
        GravityScale = 1f;
        _lastGravityScale = 1f;
        _simState.Airborne = false;
        _flightCollisionDisabled = false;
    }

    // Recall the companion to the player's side: teleported in and healed to
    // full, regardless of where it wandered or fell. Used by both the sleep
    // time-skip and player respawn. A companion that DIED is not brought back —
    // it despawns for good rather than returning with the player, so death is
    // permanent.
    public void RecallToPlayer(Vector3 worldPos)
    {
        if (!alive)
        {
            Despawn();
            return;
        }
        Teleport(worldPos);
        health = maxHealth;
    }

    // Scripted death entry point (a conversation's KillSpeakerAction, console
    // verbs). Zeroes health and runs the same Die() sequence a fatal hit does —
    // loot ejection, death fx / VO, corpse physics, the persisted Alive flag —
    // so a scripted death reads identically and leaves a corpse that is no
    // longer interactable (CanInteract gates on `alive`). Silent no-op on an
    // already-dead mob.
    public void Kill()
    {
        if (!alive)
        {
            return;
        }
        health = 0f;
        Die();
    }

    // Eject an authored item list from this mob while it's still alive — a
    // conversation handing over a reward, a scripted stash drop. Its death drops are
    // untouched: this mob still drops them when it dies.
    public void EjectItems(Godot.Collections.Array<ItemCount> items)
    {
        _world?.EjectLoot(items, GlobalPosition + Vector3.Up);
    }

    // The body's meat and drops and the habitat's draws, rolled now, plus what
    // this individual carried and the elite trophy.
    private void EjectLoot()
    {
        if (_world == null)
        {
            return;
        }
        Vector3 origin = GlobalPosition + Vector3.Up;
        if (mobData?.meat != null)
        {
            _world.EjectLoot(new List<ItemState> { mobData.meat.CreateState() }, origin);
        }
        if (mobData?.drops is { Length: > 0 })
        {
            var rolled = new List<ItemState>();
            ItemCountRange.ResolveAll(mobData.drops, System.Random.Shared, rolled);
            _world.EjectLoot(rolled, origin);
        }
        // The states BECOME the ejected piles, so the body lets go of them.
        _world.EjectLoot(_simState?.Loot, origin);
        if (_simState != null)
        {
            _simState.Loot = null;
        }
        LootDraw[] draws = mobData?.lootDraws;
        LootDraw[] eliteDraws = IsElite ? mobData?.eliteLootDraws : null;
        if (draws is { Length: > 0 } || eliteDraws is { Length: > 0 })
        {
            HabitatData habitat = _world.WorldState?.HabitatAt(GlobalPosition);
            HabitatData fallback = _world.SimData?.defaultHabitat;
            var carried = new List<ItemState>();
            LootRoll.Resolve(draws, habitat, fallback, System.Random.Shared, carried);
            LootRoll.Resolve(eliteDraws, habitat, fallback, System.Random.Shared, carried);
            _world.EjectLoot(carried, origin);
        }
        // Elites drop the shared crown trophy on top of their other loot —
        // the same halo (SimData.EliteCrownScene) that marked them alive, now a
        // collectible. Authored once on SimData so it's species-agnostic, and
        // dropped even by an elite of a mob type with no authored loot.
        if (IsElite)
        {
            _world.EjectLoot(_world.SimData?.eliteLoot, 1, origin);
        }
    }

    // Spawn an ArrowStuck child at the world-space hit point. Caller has
    // already verified `alive` and that the round embeds.
    public void StickArrow(AmmoData data, Vector3 worldHitPos, Vector3 hitDirection)
    {
        ArrowStuck stuck = ArrowStuck.Create(this, data, worldHitPos, hitDirection);
        if (stuck != null)
        {
            _stuckArrows.Add(stuck);
        }
    }

    // Drop each stuck round as loose loot. Called from Die after EjectLoot so the
    // rounds scatter alongside the mob's authored loot.
    private void EjectStuckArrows()
    {
        if (_stuckArrows.Count == 0)
        {
            return;
        }
        // Iterate a snapshot — DropAsLoot frees each ArrowStuck.
        ArrowStuck[] snapshot = _stuckArrows.ToArray();
        _stuckArrows.Clear();
        for (int i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].DropAsLoot();
        }
    }

    // Dug up — out of a buried spot (BuriedSpot.Dig), or out of its own burrow by
    // a member's shovel (Sim.TryDig). Latches full awareness of
    // the digger onto the primary perception slot — same edge the hit handler
    // writes. For a burrowed mob this makes its Burrow behavior fail its
    // out-of-range gate and transition to attack/chase, which drops
    // aiOutput.burrow and lets the per-frame burrow block surface the mob and
    // fire the emerge fx (single, behavior-driven — clearing the flags here
    // would just be re-asserted by BehaviorBurrow next tick). For a mob freshly
    // spawned by a buried spot it simply makes it engage immediately. Relies on
    // every burrowing brain having an in-range exit from its Burrow node, which
    // it must (or the mob could never surface on its own).
    public void DigUp(Player digger)
    {
        if (!alive || digger == null)
        {
            return;
        }
        // Surface immediately — clear the burrow so the mesh pops above ground
        // and the body unfreezes, rather than waiting for the behavior tree to
        // transition out (which left a dug mob invisible underground). _prev*
        // are cleared so the per-frame burrow block doesn't re-fire the emerge.
        if (burrowing || burrowed)
        {
            burrowing = false;
            burrowed = false;
            SetBurrowed(false);
            SpawnWorldEffect(_burrowEmergeFx);
            _prevBurrowing = false;
            _prevBurrowed = false;
        }
        // A burrowed mob was perception-suppressed (Hidden), so it would dither
        // out even after surfacing — force discovery so the player sees what
        // they dug up right away.
        Discover();
        // Latch full awareness of the digger so the mob engages the moment the
        // stun wears off — same edge the hit handler writes.
        ref PerceptionState slot = ref _simState.PerceptionTargets[0];
        slot.target = digger;
        slot.perception = 1f;
        if (!slot.triggered)
        {
            slot.triggeredTimeMs = _world.GameTimeMs;
        }
        slot.triggered = true;
        slot.lastKnownPosition = digger.GlobalPosition;
        // Brief per-species stun on emergence (dizzy) so the player gets a beat
        // before the mob attacks. incapacitates=true zeroes the AI output, which
        // also keeps BehaviorBurrow from re-asserting the burrow while stunned.
        // Null (e.g. an authored boss) = no stun.
        StatusEffectData stun = _simState.MobData?.dugUpStun;
        if (stun != null)
        {
            AddStatusEffect(stun);
        }
    }

    // Make the player instantly aware of this mob: set the discovery state,
    // record it on the world knowledge sim, and refresh memory so the mesh
    // renders solid instead of dithering out. Shared by the damage/yell path
    // and DigUp. Idempotent.
    public void Discover()
    {
        _simState.PlayerPerception = 1;
        _simState.DiscoveryState = EPlayerPerceptionState.Discovered;
        _simState.SeenByPlayer = true;
        _world.WorldState?.SimState?.DiscoverSpecies(_simState.Species);
        _simState.MemoryTimeMs = _world.GameTimeMs + (ulong)(_simState.MobData.memoryStationaryTime * 1000);
    }

    // Called on the burrow edges (false→burrowing in the transition block,
    // burrowing/burrowed→false in the same block) and from Initialize so a
    // mob loaded in a saved burrow state ends up with the right rigid-body
    // + collision configuration without waiting a tick. The per-frame
    // `inBurrow` gate on path/yaw is independent — it skips work; this
    // sets up the underlying state.
    private void SetBurrowed(bool isBurrowed)
    {
        if (isBurrowed)
        {
            // Descent visual is the mesh drop in _Process, not physics
            // motion. Pin the body so behaviors / external impulses can't
            // shove it around (ApplyImpulse also early-returns while
            // burrowed for defense in depth).
            if (LinearVelocity != Vector3.Zero)
            {
                LinearVelocity = Vector3.Zero;
            }
            if (!Freeze)
            {
                Freeze = true;
            }
            // Player↔Mob is suppressed in both directions: Player.mask
            // doesn't include Burrowed, and the mob's own mask drops the
            // Player bit. Environment stays so the body still rests on
            // the ground.
            CollisionLayer = (uint)ECollisionLayer.Burrowed;
            CollisionMask = (uint)ECollisionLayer.Blocking;
            // Hurtbox moves to its own BurrowedHurtBox layer so attack
            // raycasts (which mask ECollisionLayer.HurtBox) no longer hit
            // it. Keeping it separate from the body's Burrowed movement
            // layer lets a future scan / dig tool target underground
            // creatures (mask BurrowedHurtBox) without also picking up the
            // movement-collision volume.
            if (_hurtBox != null)
            {
                _hurtBox.CollisionLayer = (uint)ECollisionLayer.BurrowedHurtBox;
            }
        }
        else
        {
            // Restore default mob collision. Freeze is left as-is — the
            // next impulse from a behavior unfreezes naturally via
            // ApplyImpulse, and the auto-freeze block at the bottom of
            // _PhysicsProcess keeps it pinned if the mob has no movement
            // intent. Explicitly unfreezing here would race with that.
            CollisionLayer = (uint)ECollisionLayer.Mob;
            CollisionMask = (uint)(ECollisionLayer.Blocking | ECollisionLayer.Player | ECollisionLayer.Mob);
            if (_hurtBox != null)
            {
                _hurtBox.CollisionLayer = (uint)ECollisionLayer.HurtBox;
            }
        }
    }

    // World-parented one-shot at the mob's feet — matches the footstep /
    // ripple convention so the puff stays put as the mob keeps moving.
    private void SpawnWorldEffect(PackedScene scene)
    {
        if (scene == null || _world == null)
        {
            return;
        }
        Fx.Create(scene, _world, GlobalPosition);
    }

    // Perform a behavior's vocalization intent (AIOutput.vocalization). The
    // single sound path for every mob noise: presentation + the sim-side hearing
    // signal. The behavior layer only names the type (and, for a Yell, the
    // investigatePoint it's reacting to); everything client-facing is wired in
    // the mob .tscn (_vocalizationEffects Fx, _voice clips), keeping behaviors
    // free of content.
    //
    // - Presentation: the per-type Fx (bark/growl/snarl/...), plus the dedicated
    //   voice shout for a Yell (it predates the Fx map, authored on VoiceData).
    // - Hearing: a noise carrying voiceDecibels raises the PLAYER's awareness of
    //   this mob (the player-side of movement noise). It primes the perception
    //   meter but never latches Detected/Discovered on its own — except a Yell,
    //   which forces Discover() (a mob that shouts to engage is unmissable) and
    //   broadcasts a directed investigation to nearby MOBS (the old yell, now
    //   one branch of this path). Other vocalizations don't alert other mobs.
    private void Vocalize(EVocalization vocalization, Vector3 investigatePoint)
    {
        if (_vocalizationEffects != null
            && _vocalizationEffects.TryGetValue(vocalization, out PackedScene scene) && scene != null)
        {
            SpawnWorldEffect(scene);
        }

        float decibels = mobData?.voiceDecibels ?? 0f;
        if (decibels > 0f)
        {
            _world?.CreateNoiseEvent(GlobalPosition, decibels, this, ENoiseAudience.Player);
        }

        if (vocalization == EVocalization.Yell)
        {
            SpawnVoice(_voice?.yell);
            Discover();
            BroadcastInvestigation(investigatePoint, decibels);
            if (_simState != null)
            {
                _simState.Yelled = true;
            }
        }
    }

    // Spawn a clip from this species' voice bank, applying its pitch shift.
    // No-ops on a null scene (a species without that vocalization) or before
    // the bank is wired.
    private void SpawnVoice(PackedScene scene)
    {
        if (scene == null || _world == null)
        {
            return;
        }
        Fx.Create(scene, _world, GlobalPosition, _voice?.pitchShift ?? 1f);
    }

    // Mirrors Player.UpdateLoopEffect — instantiate parented to the mob on
    // activation, Stop() and drop the reference on deactivation. The Stop()
    // path lets the trailing audio + particles wind down without snapping.
    private void UpdateLoopEffect(ref Fx instance, PackedScene scene, bool active)
    {
        if (active)
        {
            if (instance == null && scene != null)
            {
                instance = Fx.Create(scene, this, Vector3.Zero);
            }
        }
        else if (instance != null)
        {
            instance.Stop();
            instance = null;
        }
    }

    // Spawn / free the burrow dirt mound parented to the mob at its feet
    // (origin sits at ground contact). Tying it to the mob means it tracks the
    // pinned body and is freed automatically when the mob emerges, dies, or its
    // chunk unloads — no separate world entity to clean up.
    private void UpdateBurrowMound(bool active)
    {
        if (active)
        {
            if (_burrowMound == null && _burrowMoundScene != null)
            {
                _burrowMound = _burrowMoundScene.Instantiate<Node3D>();
                AddChild(_burrowMound);
            }
        }
        else if (_burrowMound != null)
        {
            _burrowMound.QueueFree();
            _burrowMound = null;
        }
    }

    private void UpdateTerrainSpeed(float dt)
    {
        _terrainSpeed = 1f;
        float modifier = mobData != null ? mobData.foliageSpeedModifier : 1f;
        foreach (Foliage foliage in _foliageCollisions)
        {
            // Scale the foliage slow by this mob's susceptibility: 1 = full
            // slow, 0 = unaffected (kunkuns, sparrows), intermediate = partial
            // (dogs at 0.5).
            float slowed = Mathf.Lerp(1f, foliage.speed, modifier);
            _terrainSpeed = Mathf.Min(_terrainSpeed, slowed);
        }

        // Fold in the ground block's own speed multiplier (mud slows, road
        // speeds up). Separate axis from the foliage floor above — multiplied,
        // not min'd — so a road through tall grass nets the two effects.
        BlockData ground = GroundTypeResolver.ResolveBlock(_world?.WorldState, GlobalPosition);
        if (ground != null)
        {
            _terrainSpeed *= ground.speedMultiplier;
        }

        _terrainSpeed *= SlopeSpeedFactor(dt);

        UpdateGroundNormal();
    }

    // Vertical window (voxels) around the mob's feet to search for the ground
    // surface when sampling the local slope for ground-pitch alignment.
    private const int GroundNormalScanUp = 2;
    private const int GroundNormalScanDown = 3;
    // Horizontal spacing (m) between the gradient samples — roughly the body
    // footprint, so the tilt reads the slope the mob actually spans rather than
    // a single voxel's stepped face.
    private const float GroundNormalSampleSpacing = 0.5f;

    // Refresh _groundNormal from a 4-neighbour voxel heightfield gradient.
    // Skipped (left at Vector3.Up) for mobs that don't tilt to the terrain, so
    // the extra column scans only run for the few species that need them.
    private void UpdateGroundNormal()
    {
        MobData md = mobData;
        if (md == null || md.alignPitchToGroundNormal <= 0f)
        {
            _groundNormal = Vector3.Up;
            return;
        }
        WorldState ws = _world?.WorldState;
        if (ws == null)
        {
            return;
        }
        Vector3 pos = GlobalPosition;
        const float spacing = GroundNormalSampleSpacing;
        if (TrySampleSurfaceY(ws, pos.X + spacing, pos.Z, pos.Y, out float hxp)
            && TrySampleSurfaceY(ws, pos.X - spacing, pos.Z, pos.Y, out float hxn)
            && TrySampleSurfaceY(ws, pos.X, pos.Z + spacing, pos.Y, out float hzp)
            && TrySampleSurfaceY(ws, pos.X, pos.Z - spacing, pos.Y, out float hzn))
        {
            // Heightfield gradient → surface normal: (-dh/dx, run, -dh/dz) with
            // the 2·spacing run folded in, then normalized.
            _groundNormal = new Vector3(hxn - hxp, 2f * spacing, hzn - hzp).Normalized();
        }
        // On a sampling miss (mob over a gap / chunk edge) keep the previous
        // normal so the tilt eases rather than snapping flat.
    }

    // First solid voxel's top face in a short vertical window around centerY at
    // the given world XZ. False when the column is empty within the window.
    private static bool TrySampleSurfaceY(WorldState ws, float x, float z, float centerY, out float surfaceY)
    {
        int wx = Mathf.FloorToInt(x);
        int wz = Mathf.FloorToInt(z);
        int top = Mathf.FloorToInt(centerY) + GroundNormalScanUp;
        int bottom = Mathf.FloorToInt(centerY) - GroundNormalScanDown;
        for (int y = top; y >= bottom; y--)
        {
            if (Blocks.IsSolid(ws.GetBlockWorld(wx, y, wz)))
            {
                surfaceY = y + 1f;
                return true;
            }
        }
        surfaceY = 0f;
        return false;
    }

    // Mesh pitch lerp speed (per second) toward the ground-aligned target, so
    // the tilt eases over bumps instead of snapping each tick.
    private const float GroundPitchLerpSpeed = 8f;

    // Visual-only: pitch the mesh to follow the ground slope under the mob. The
    // mesh's up vector is laid toward _groundNormal within the facing-vertical
    // plane (roll discarded) by alignPitchToGroundNormal — scaling the slope
    // angle by the factor is the slerp from world-up toward the ground normal.
    // The physics body (axis-locked) and the HUD anchor (a Visuals sibling) stay
    // upright; only _mesh rotates.
    private void UpdateGroundPitch(float delta)
    {
        float yaw = Rotation.Y;
        Vector3 fwd = new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw));
        float fullPitch = Mathf.Atan2(_groundNormal.Dot(fwd), _groundNormal.Dot(Vector3.Up));
        float target = fullPitch * mobData.alignPitchToGroundNormal;
        Vector3 r = _mesh.Rotation;
        r.X = Mathf.LerpAngle(r.X, target, Mathf.Min(1f, GroundPitchLerpSpeed * delta));
        _mesh.Rotation = r;
    }

    // Speed scale for heading up/down hills: >1 downhill, <1 uphill, 1 on the
    // flat. Identical model to the player's Player.SlopeSpeedFactor — the grade
    // is measured from the body's own smoothed vertical-over-horizontal
    // displacement (a RigidBody mob has no GetFloorNormal, and voxel floors read
    // flat anyway), normalized to mobData.maxSlopeAngleDegrees, eased, and folded
    // into _terrainSpeed so movement speed AND the walk/footstep retiming follow.
    private Vector3 _slopePrevPos;
    private bool _slopePrevPosInit;
    private float _slopeGrade; // smoothed dY/dHoriz; + uphill, - downhill

    // Below this per-tick horizontal step (m), don't refresh the grade. Tau is
    // the smoothing time constant (s) — long enough to ride out the per-step Y
    // bursts of stepped terrain, short enough to track a real slope within a stride.
    private const float SlopeMinHorizStep = 0.005f;
    private const float SlopeGradeTau = 0.25f;

    private float SlopeSpeedFactor(float dt)
    {
        if (mobData == null)
        {
            return 1f;
        }
        Vector3 pos = GlobalPosition;
        if (!_slopePrevPosInit)
        {
            _slopePrevPos = pos;
            _slopePrevPosInit = true;
            return 1f;
        }
        Vector3 d = pos - _slopePrevPos;
        _slopePrevPos = pos;
        float horiz = Mathf.Sqrt(d.X * d.X + d.Z * d.Z);

        // Grounded proxy: not flying, not swimming, not falling fast. Vertical
        // motion in those states isn't a slope, so don't read a grade from it.
        bool grounded = !_simState.Airborne && !_swimming
            && LinearVelocity.Y > -mobData.fallEnterSpeed;

        float k = dt > 0f ? 1f - Mathf.Exp(-dt / SlopeGradeTau) : 1f;
        if (grounded && horiz > SlopeMinHorizStep)
        {
            _slopeGrade = Mathf.Lerp(_slopeGrade, d.Y / horiz, k);
        }
        else if (!grounded)
        {
            _slopeGrade = Mathf.Lerp(_slopeGrade, 0f, k);
        }

        if (!grounded)
        {
            return 1f;
        }
        float maxGrade = Mathf.Tan(Mathf.DegToRad(mobData.maxSlopeAngleDegrees));
        if (maxGrade <= 0.0001f)
        {
            return 1f;
        }
        // s: + uphill, - downhill, magnitude is the fraction of the max slope.
        float s = Mathf.Clamp(_slopeGrade / maxGrade, -1f, 1f);
        // Ease the magnitude so shallow grades already read strongly and the curve
        // flattens toward the max slope (exponent < 1). Sign preserved separately.
        float eased = Mathf.Pow(Mathf.Abs(s), mobData.slopeSpeedEaseExponent);
        float cap = s >= 0f ? mobData.uphillSpeedPenalty : mobData.downhillSpeedBonus;
        float factor = 1f - Mathf.Sign(s) * eased * cap;
        if (CVars.debugSlopes.Value && horiz > SlopeMinHorizStep)
        {
            ulong now = _world?.GameTimeMs ?? 0;
            if (now - _slopeDebugLastMs >= 500)
            {
                _slopeDebugLastMs = now;
                GD.Print($"[slopeSpeed mob:{mobData.displayName}] grade={_slopeGrade:F3} s={s:F2} eased={eased:F2} ({(s >= 0f ? "uphill" : "downhill")}) factor={factor:F3}");
            }
        }
        return factor;
    }
    private ulong _slopeDebugLastMs;

    // Emit a dynamic water ripple while wading/swimming. Sample the voxel at
    // the mob's feet — if it's water, scan upward to find the surface Y and
    // hand off to WaterRippleEmitter, which gates emission by a per-stride
    // distance threshold (so a stationary mob emits nothing).
    private void UpdateWaterRipples()
    {
        WorldState ws = _world?.WorldState;
        if (ws == null)
        {
            return;
        }
        Vector3 pos = GlobalPosition;
        // Ripples betray a mob the moment the player has at least PARTIAL
        // perception of it (Detected or beyond) — not only once it's fully
        // drawn. A camouflaged underwater mob the player can't yet resolve
        // still disturbs the surface once noticed, and that surface tell is
        // what gives it away. Below Detected it stays a secret. Known-to-player
        // mobs and reveal-mobs always ripple.
        bool partiallyPerceived = IsKnownToPlayer
            || CVars.revealMobs.Value
            || _simState.DiscoveryState >= EPlayerPerceptionState.Detected;
        // A flier skimming low can dip its origin into the top water voxel;
        // nothing is touching the surface, so it leaves no wake.
        if (!partiallyPerceived || _simState.Airborne)
        {
            _rippleEmitter.Update(pos, false, 0f, 1f);
            return;
        }
        int fx = Mathf.FloorToInt(pos.X);
        int fy = Mathf.FloorToInt(pos.Y);
        int fz = Mathf.FloorToInt(pos.Z);
        bool inWater = Blocks.IsWater(ws.GetBlockWorld(fx, fy, fz));
        if (!inWater)
        {
            _rippleEmitter.Update(pos, false, 0f, 1f);
            return;
        }
        int scanY = fy;
        while (Blocks.IsWater(ws.GetBlockWorld(fx, scanY, fz)))
        {
            scanY++;
        }
        Vector3 ripplePos = new(pos.X, scanY, pos.Z);
        _rippleEmitter.Update(ripplePos, true, _waterRippleStrength, _waterRippleStride);
    }

    // Footsteps and footprints emit from the model's foot-contact method track
    // (see EmitFootstep) rather than from this method. What stays here is the
    // water-enter splash + the water/tall-grass movement loop gates, which key
    // off the voxel-at-feet sample and the navigator's intent.
    private void UpdateFootsteps()
    {
        WorldState ws = _world?.WorldState;
        if (ws == null)
        {
            return;
        }
        Vector3 pos = GlobalPosition;
        int fx = Mathf.FloorToInt(pos.X);
        int fy = Mathf.FloorToInt(pos.Y);
        int fz = Mathf.FloorToInt(pos.Z);
        // A flier is never wading, however low it skims (see UpdateWaterRipples).
        bool inWater = !_simState.Airborne && Blocks.IsWater(ws.GetBlockWorld(fx, fy, fz));
        Vector2 horizVel = new(LinearVelocity.X, LinearVelocity.Z);
        float horizSpeedSq = horizVel.LengthSquared();

        // One splash at the moment the mob first dips into water. The
        // navigator can drag a mob through a water voxel on a single frame,
        // so the alive guard prevents a corpse from splashing every tick if
        // it's later kicked into water.
        if (inWater && !_wasInWaterPrev && alive)
        {
            SpawnWorldEffect(_waterEnterSplashFx);
        }
        _wasInWaterPrev = inWater;

        // Movement-gated loops. Navigator intent counts as "moving" even
        // when LinearVelocity hasn't built up yet — same reason Player keys
        // off _inputMove. A mob that has arrived at its goal (e.g. holding
        // its encircle position) no longer counts as intent-moving even though
        // its state stays Goto until the behavior switches. Tall-grass and
        // water are mutually exclusive: if the mob's feet are wet, the
        // water loop wins.
        bool intentMoving = _navigator != null
            && _navigator.CurrentState != MobNavigator.State.Idle
            && !_navigator.HasArrived;
        bool moving = alive && (intentMoving || horizSpeedSq > _movingMinSpeedSq);
        bool waterLoopActive = moving && inWater;
        bool foliageLoopActive = moving && !inWater && _foliageCollisions.Count > 0;
        UpdateLoopEffect(ref _waterMovementLoop, _waterMovementLoopFx, waterLoopActive);
        UpdateLoopEffect(ref _foliageMovementLoop, _foliageMovementLoopFx, foliageLoopActive);
    }

    public void AddTerrainModifier(Foliage foliage)
    {
        _foliageCollisions.Add(foliage);
    }

    public void RemoveTerrainModifier(Foliage foliage)
    {
        _foliageCollisions.Remove(foliage);
    }

    // debug_mob_path. Lifted slightly off the surface so paths don't z-fight
    // with the ground mesh on flat terrain. Single-frame lifetime — relies on
    // this method being called every physics tick to stay on screen.
    private void DrawPathDebug(Vector3? pathTarget)
    {
        Vector3 lift = new(0f, 0.15f, 0f);
        Vector3 mobPos = GlobalPosition + lift;
        MobNavigator nav = _navigator;
        if (nav != null && nav.CurrentState != MobNavigator.State.Idle && !nav.HasArrived)
        {
            IReadOnlyList<Vector3> wps = nav.Waypoints;
            int count = wps.Count;
            for (int k = 0; k < count - 1; k++)
            {
                Color c = k < nav.WaypointIndex ? PathDebugPassedColor : PathDebugAheadColor;
                DebugDraw.Line(wps[k] + lift, wps[k + 1] + lift, c);
            }
            for (int k = nav.WaypointIndex; k < count; k++)
            {
                DebugDraw.Cross(wps[k] + lift, 0.2f, PathDebugAheadColor);
            }
            DebugDraw.Sphere(nav.Goal + lift, 0.3f, PathDebugGoalColor);
        }
        if (!pathTarget.HasValue)
        {
            return;
        }
        // The steer point is what the impulse actually chases — after
        // string-pulling and the separation nudge, so it can sit off the path.
        Color steerColor = nav != null && nav.SteeringDirectToGoal ? PathDebugDirectColor : PathDebugSteerColor;
        Vector3 target = pathTarget.Value + lift;
        DebugDraw.Line(mobPos, target, steerColor);
        DebugDraw.Sphere(target, 0.2f, steerColor);
    }

    private static readonly Color PathDebugAheadColor = new(0.2f, 0.9f, 0.2f);
    private static readonly Color PathDebugPassedColor = new(0.5f, 0.5f, 0.5f);
    private static readonly Color PathDebugSteerColor = new(1f, 0.85f, 0.1f);
    private static readonly Color PathDebugDirectColor = new(1f, 0.45f, 0f);
    private static readonly Color PathDebugGoalColor = new(1f, 0.25f, 0.25f);

}
