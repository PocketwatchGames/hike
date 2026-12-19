using Godot;
using Godot.Collections;

// [Tool]: in the item closure (ItemEvent → ItemData) — see
// the [Tool]-parent rule in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class MobData : Resource
{
    // Player-facing name shown in the Bestiary, announcement banners, and any
    // future "Goblin attacks!" UI. Matches the StringName pattern other
    // *Data resources use for human-readable identity (ItemData, RegionData).
    [Export] public StringName displayName;

    [ExportGroup("Team")]
    // Faction this mob belongs to. Drives targeting / aggro filters elsewhere
    // (a Friendly villager doesn't register as a threat, a Hostile creature
    // attacks the player, a Neutral animal only retaliates). Behaviors are
    // shared across teams — the brain decides what to do, the team decides
    // who counts as a target.
    [Export] public ETeam team = ETeam.Hostile;
    // The player always knows where this mob is: drawn fully visible at any
    // range and through cover, never perception-gated or remembered as a
    // silhouette. For the player's own summons. Being on the player's side is
    // NOT enough — a Friendly villager is discovered and forgotten like any
    // other mob. A tamed companion gets this regardless (Mob.IsKnownToPlayer).
    [Export] public bool alwaysKnownToPlayer = false;
    // NOTE: the second "threat perception" channel (a companion tracking enemies,
    // a hostile tracking the player's companions) is NOT authored per-mob — it's
    // derived. A `dangerous` mob automatically scans the player's side, and a
    // tamed companion scans the hostile/wild side; both off ActorTeam via the
    // player-side divide (Teams.IsPlayerSide). See MobAI.AccumulateThreatPerception
    // and ThreatScan.

    [ExportGroup("Perception")]
    // How this mob's AI sees the player — sight cone reach and shape, the
    // accumulation curve that turns "in sight" into the triggered/alert
    // state in MobAI.UpdatePerception's mob-to-player block.
    [Export] public float visionRange = 15f;
    // Total field-of-view angle (degrees). A HARD limit: beyond ±FOV/2 off the
    // mob's forward axis the player is peripherally invisible (clarity 0), no
    // matter how close/lit. Narrow for ambush hunters that must be faced
    // (goblin ~90), wide for skittish prey / many-eyed mobs (sparrow/spider near
    // 360). 180 = front hemisphere, which reproduces the old sqrt(dot) cone.
    [Export(PropertyHint.Range, "30,360,5")] public float visionFovDegrees = 180f;
    // Clarity curve INSIDE the FOV: the forward-dot is remapped 0 (cone edge) → 1
    // (dead ahead) and raised to this power. <1 (sqrt) keeps the player clearly
    // seen across most of the cone, fading only near the edge; >1 concentrates
    // clear vision toward dead-ahead.
    [Export] public float visionDotPower = 0.5f;
    [Export] public float visionRangePower = 0.5f;
    // Lookout bonus while perched (flying mobs): visionRange is scaled by this,
    // and the facing cone is dropped (vision goes omnidirectional) to model a
    // bird watching all around from an elevated vantage. 1 = no bonus. The
    // perched bird also ignores its own perch prop's collider for LOS so the
    // trunk it sits in doesn't blind it. Ignored by non-perching mobs.
    [Export] public float perchedVisionRangeMultiplier = 1.5f;
    [Export] public float perceptionIncreaseSpeed = 0.5f;
    // How fast a suspicion spike (see Mob.RaiseSuspicion) bleeds off, in
    // multiplier per second. Suspicion scales perceptionIncreaseSpeed while it
    // lasts, so at the default a mob rattled to 2x is back to normal ten seconds
    // later. 0 = a spike never fades.
    [Export] public float suspicionDecayPerSecond = 0.1f;
    [Export] public float perceptionRelaxationSpeed = 0.1f;
    // Shapes how the mob→player perception meter fills with the per-tick contact
    // strength: growth = delta·(1 + (perceptionAccel−1)·delta). 1 = linear; >1
    // makes strong contact (player close & centered in the cone) fill very fast
    // while faint contact stays slow — so a player crossing the mob's face is
    // caught near-instantly, yet a distant/edge contact builds visibly enough to
    // react to. Continuous, no snap.
    [Export(PropertyHint.Range, "1,12,0.5")] public float perceptionAccel = 4f;
    // Floor on the per-tick contact (shared across vision/hearing/smell): below it
    // perception decays and the vision raycast is skipped. The telegraph window is
    // the climb from here to alert, and stealth (slow/shadowed/camouflaged/off-cone)
    // pulls contact under it to go unseen. Don't set it so low that faint, distant
    // hearing/smell quietly accumulates the meter — keep per-sense reach (hearingRange
    // / smellRange) short instead.
    [Export] public float minPerceptionDelta = 0.05f;
    [Export] public float perceptionThresholdAlert = 1f;
    // Lower awareness tier (below perceptionThresholdAlert) at which the mob is
    // "wary" of a perceived target — aware enough to react cautiously (turn,
    // growl, bristle) but not yet fully triggered into combat. As perception
    // accumulates it crosses this first, then perceptionThresholdAlert. Read by
    // graded-response behaviors: the companion brain enters BehaviorWary here
    // and BehaviorDogAttack at perceptionThresholdAlert. Applies to both the
    // player perception slot and the threat-perception accumulation below.
    [Export(PropertyHint.Range, "0,1,0.01")] public float perceptionThresholdWary = 0.5f;
    // Contact strength (summed vision+hearing+smell perceptionDelta) above which
    // an already-triggered mob refreshes its fix on the player's true position
    // from ANY sense — so it turns to face a player it can only hear/smell.
    // Higher than minPerceptionDelta on purpose: faint contact is enough to
    // *sustain* the alert (it stays out of the decay branch) but not to *track*
    // facing, so a mob lingering at the edge of smell range stays agitated
    // without snapping to stare straight at the player. Direct line of sight
    // refreshes the fix regardless of this value (see UpdatePerception's canSee
    // block); this gate only governs the hearing/smell-only case.
    [Export] public float perceptionThresholdTrack = 0.15f;
    // Per-sense multipliers applied to the vision / hearing / smell perception
    // delta before they're summed and accumulated. Setting any of these to 0
    // turns off that sense for this mob (blind / deaf / anosmic) while
    // leaving the others intact.
    [Export] public float visionStrength = 1f;
    [Export] public float hearingStrength = 1f;
    [Export] public float smellStrength = 0f;
    // Hearing reach scalar. A sound of `decibels` is heard if
    // `decibels * hearingRange > distance` — i.e. the audible distance is
    // `decibels * hearingRange`. State transitions (triggered / discovered)
    // are gated on active visual contact, so a hearing-only spike raises
    // perception but won't cross the threshold without sight.
    [Export] public float hearingRange = 15f;
    [Export] public float hearingRangePower = 0.5f;
    // Hearing-reach multiplier toward the player applied ONLY while the player
    // is in water (wading or swimming). An aquatic predator shares the water
    // medium with its prey and picks up its splashing from much farther — set
    // >1 for "great hearing toward a player in the water". 1 = no bonus
    // (default); the audible distance is multiplied by this on top of
    // hearingRange and the wind/fog modifier.
    [Export] public float waterHearingMultiplier = 1f;
    // Eye dilation ("night eyes") — mirrors the player's (PlayerData). A 0..1
    // runtime state on MobSimState.EyeDilation, driven by the cached AmbientLight
    // where the mob stands and smoothed asymmetrically (dilate slow, constrict
    // fast). Relieves the darkness penalty on the mob seeing the player, so a mob
    // that's been sitting in the gloom spots a dimly-lit player a little better.
    // Defaults match PlayerData so mob and player dark-adapt identically.
    [Export(PropertyHint.Range, "0.1,15,0.1")] public float eyeDilationDilateSeconds = 3.0f;
    [Export(PropertyHint.Range, "0.05,5,0.05")] public float eyeDilationConstrictSeconds = 0.4f;
    // PARTIAL by design (0.35 = at full dilation darkness costs 65% of normal).
    // 0 = off (mob perception unaffected by dilation).
    [Export(PropertyHint.Range, "0,1,0.01")] public float eyeDilationVisionRelief = 0.35f;
    // Darkness-creature vision (gellies). How much this mob's sight of the player
    // is driven by the ABSENCE of block light at the player (Sim.PlayerBlockLight01,
    // shaped by darknessVisionBlindBlockLight / darknessVisionCurve) INSTEAD of the
    // normal "how lit is the player" term — an inversion: a normal mob sees a lit
    // player better, a darkness creature sees a player in the open night (moonlit
    // or dark) well and a fire/lantern-lit player barely at all. 0 = normal vision
    // (default, every existing mob); 1 = fully darkness-driven. Blended by this
    // weight, and it also softens the triggered lock-on so a player reaching
    // firelight can slip a hunting darkness creature (its perception then decays
    // via memory).
    [Export(PropertyHint.Range, "0,1,0.01")] public float darknessPerceptionWeight = 0f;
    // Floor under the darkness-driven sight term so a darkness creature that has
    // ALREADY closed on the player still barely perceives them even in full light
    // (rather than going instantly blind) — the player must break contact and
    // wait out its memory to fully lose it. Only matters when
    // darknessPerceptionWeight > 0.
    [Export(PropertyHint.Range, "0,1,0.01")] public float darknessSightFloor = 0.12f;
    // Block-light level [0,1] at the player at/above which a darkness creature is
    // fully blinded (down to darknessSightFloor). Below it, sight ramps back up as
    // the fire/lantern dims; moonlight (no block light) never blinds. Only used
    // when darknessPerceptionWeight > 0.
    [Export(PropertyHint.Range, "0.05,1,0.01")] public float darknessVisionBlindBlockLight = 0.4f;
    // Shapes how block light between 0 and darknessVisionBlindBlockLight erodes
    // sight. >1 keeps a darkness creature seeing well until the player is close to
    // real firelight then drops off fast; <1 dims it with even a little block
    // light. Only used when darknessPerceptionWeight > 0.
    [Export(PropertyHint.Range, "0.25,4,0.05")] public float darknessVisionCurve = 1.5f;
    // How fast DIRECT SUNLIGHT builds the sunburn status (SimData.mobSunburnStatusEffect)
    // on this mob, in buildup/second at full exposure — scaled down by sun
    // elevation (0 at night) and open-sky exposure (0 under a roof / canopy / in a
    // cave). Once buildup arms, the shared fire DoT does the rest (and re-fuels
    // while the mob stays in the sun). The hard counter that lets a player flee a
    // dark cave into daylight and watch pursuers ignite. 0.5 ≈ catches fire after
    // 2s of open noon sun. 0 = not sun-vulnerable (default, every normal mob).
    [Export(PropertyHint.Range, "0,4,0.05")] public float sunburnBuildupPerSecond = 0f;
    // Smell reach in meters. The mob walks the target's ScentEmitter.Crumbs
    // each perception tick; a crumb contributes when it's within smellRange
    // AND a physics raycast from the mob's nose to the crumb is unblocked.
    // Like hearing, smell can't trigger the alert state on its own — only
    // active visual contact crosses the perception threshold.
    [Export] public float smellRange = 8f;
    [Export] public float smellRangePower = 0.5f;
    // Whether THIS mob, when perceived by another threat-scanning mob, is
    // threatening enough to flip that mob's threat slot `triggered` from sight
    // alone. true (default) = a normal threat: a scanner on the opposite side
    // that fully perceives it engages on sight. false = this mob can still be
    // perceived (the scanner becomes aware, can go Wary, tracks it) but is never
    // auto-attacked from perception alone — the scanner fights it only after being
    // struck (Mob.Hit latches the threat slot directly, bypassing this gate). Set
    // false on a tamed companion so wandering hostiles notice the pet without
    // picking a fight unless provoked. Read off the *target* mob, so
    // "harmlessness" travels with the creature.
    [Export] public bool canTriggerMobs = true;
    // Aggro bleed-off rate (aggro points per second) for this mob's per-enemy
    // threat-priority meter (see AggroTracker / MobSimState.Aggro). Damage this
    // mob takes — or, for a companion, damage dealt to its master — adds aggro
    // toward the attacker (health damage * DamageData.aggroMultiplier); the mob
    // then targets whichever tracked enemy holds the most aggro. This value is
    // how fast that focus fades once an attacker stops dealing damage, letting
    // the mob fall back to picking its target by perception / proximity. Higher
    // = more fickle focus; 0 = aggro never decays (a grudge held until death).
    [Export] public float aggroReductionSpeed = 50f;

    [ExportGroup("Perceivability")]
    // How the player sees this mob — fed into PlayerPerception.Tick. Movement
    // gates the per-frame visibility (a still mob is harder to spot), which
    // is folded into prominence at the call site along with tall-grass
    // camouflage. The thresholds and prominence are the per-target tuning
    // the player-side helper consumes directly.
    // Floor on the movement-visibility factor: a perfectly still mob keeps this
    // fraction of its conspicuousness (0.75 = a mild penalty for holding still,
    // not a stealth mechanic). Motion ramps it to 1 by maxVisibilitySpeed.
    [Export] public float visibilityMovementMin = 0.75f;
    [Export] public float visibilityMovementPower = 2;
    [Export] public float maxVisibilitySpeed = 5f;
    // How conspicuous this mob is — a free scalar on the player's perception
    // CLARITY (not range). Higher = resolves faster / from farther as clarity
    // clears the perception floor sooner; lower = the player must get closer or
    // stare longer (a small / sneaky mob). Movement and camouflage fold into
    // this at the call site. Does NOT extend the hard sightline cap — use
    // visionRangeScale for that rare case.
    [Export] public float prominence = 1f;
    // Rare per-mob multiplier on the player's hard vision-range cap (visionRange).
    // Default 1 for ~everything; clarity already shapes practical range. Only a
    // genuinely huge target that must register BEYOND normal vision range sets
    // this >1 (a giant seen across the valley). Small mobs leave it at 1 — their
    // short practical range comes from low clarity, not a shrunken cap.
    [Export] public float visionRangeScale = 1f;
    // Extra prominence multipliers while airborne / perched (flying mobs only).
    // A bird in flight reads against open sky and catches the eye, so it's the
    // most conspicuous; a perched bird up on a branch is still easier to spot
    // than the same critter hidden at ground level. 1 = no bonus.
    [Export] public float flyingProminenceMultiplier = 2f;
    [Export] public float perchedProminenceMultiplier = 1.5f;
    // How much murky water hides this mob from the player while it is in
    // water. The local zone's water muddiness (ZoneData.WaterOpacity, 0 = glassy,
    // 1 = opaque) is scaled by this and folded into the mob's prominence the
    // same way tall-grass camouflage is — so a creature in an opaque swamp pool
    // is far harder to spot than the same creature in clear water. 0 = water
    // never camouflages (default); 1 = fully hidden in maximally muddy water.
    [Export(PropertyHint.Range, "0,1,0.01")] public float waterClarityCamouflage = 0f;
    // Per-mob thresholds for player-perceives-mob state transitions. Same
    // semantics as Discoverable: set detectedThreshold == discoveredThreshold
    // for a mob that should pop straight from Hidden to Discovered with no
    // suspicious phase (e.g. a boss that simply isn't sneakable).
    [Export(PropertyHint.Range, "0,1,0.01")] public float detectedThreshold = 0.1f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float discoveredThreshold = 1f;
    // How long a Discovered mob stays Discovered after the player loses
    // sight. Stationary mobs are remembered longer; mobs that have moved
    // out of their last-known position decay faster.
    [Export] public float memoryStationaryTime = 60f;
    [Export] public float memoryMovingTime = 3f;

    [ExportGroup("Personality")]
    // Loyalty threshold at which this mob becomes tamed and joins the player as
    // a companion/pet. Once a mob's per-instance MobSimState.Loyalty crosses
    // this value (mirrors LoyaltyGift.requiredLoyalty), Mob flips Tamed,
    // registers as the player's command target, and its effective team becomes
    // Friendly (see Mob.ActorTeam). 0 = NOT tameable — merchants/villagers leave
    // this at 0 so they accrue gift-loyalty without ever becoming pets. A
    // starter slice — naming and multiple companions build on this.
    [Export] public float tameLoyalty = 0f;
    // Native language spoken by this mob. Acts as the default
    // ConversationContext.speakerLanguage for any branch whose own
    // `language` field is null — the player's learned components against
    // this language decide what scrambles. MobSimState.Language overrides
    // this per-instance. Null = speaks the player's language unconditionally
    // (universal NPCs).
    [Export] public LanguageData language;
    // Per-species taste model. An ordered list of multiplier rules folded over
    // an item's base value (ItemData.value) to produce the subjective worth
    // this species places on it — see Mob.PerUnitValue / CalculatePersonalValue.
    // Empty = the species values everything at face value. A dog authors a
    // single whenMissing-Meat rule at multiplier 0 (anything that isn't meat is
    // worthless). Each entry is an ItemTagPreference; rules compose
    // multiplicatively in author order. Only what is true of every member of the
    // species belongs here — a person's tastes go on NpcData.itemPreferences.
    [Export] public Godot.Collections.Array<ItemTagPreference> itemPreferences = new();
    [Export] public bool dangerous = false;
    // This mob is afraid of a lit campfire (slimes). Interactive danger gates
    // that respect wards (see IMobWard / CampStation.WardsOff) ignore this mob, so a
    // player can light / camp at a fire it's scared of even while it's nearby —
    // lighting the fire then drives it off via the safety zone. Purely a danger-
    // gate exception; it does not by itself make the mob flee.
    [Export] public bool fearsCampfire = false;

    [ExportGroup("Combat")]
    // NOTE: a mob's weapon loadout is NOT a base-template trait — it lives on the
    // per-variant SpeciesData.weapons (so a claw goblin and a torch-bearer are
    // distinct species sharing this MobData). SpeciesData.CreateState stamps it
    // onto MobSimState.Weapons; Mob.Weapons reads it from there. See SpeciesData /
    // BehaviorAttack.
    [Export] public float maxHealth = 100f;
    [Export] public float maxArmor = 0f;
    // Added to maxArmor when the spawn is elite. Authored on the species rather
    // than on EliteData because the elite signatures are shared across species,
    // and not every elite body wears armor.
    [Export] public float eliteMaxArmor = 0f;
    // Uniform size multiplier when the spawn is elite. On the species for the
    // same reason as eliteMaxArmor: one shared signature (Stoneskin) shouldn't
    // dictate how big every species' elite is.
    [Export(PropertyHint.Range, "1,4,0.05")] public float eliteScale = 1.25f;
    [Export] public float armorRechargeDelay = 6f;
    // Seconds for the armor pool to refill from empty to full maxArmor. The
    // per-tick rate is derived as maxArmor / armorRechargeTime, so a mob whose
    // maxArmor is scaled up (e.g. by level) still refills in this same time
    // rather than proportionally slower. 0 = armor never recharges.
    [Export] public float armorRechargeTime = 10f;
    [Export] public float armorRecoverTime = 30f;
    // Inherent modifiers, composed with active StatusEffectData.modifiers.
    // StatModifiers set stats; TagModifiers scale hits by tag and buildup by
    // status family. Vulnerabilities author multiplier > 1 — kun-kun's is a
    // { Dizzy, 3 } TagModifier, so any buildup feeding a Dizzy effect lands
    // triple.
    [Export] public Godot.Collections.Array<Modifier> modifiers;
    // Managed read-mirror of `modifiers` for per-tick callers (ComposeStat /
    // ComposeTagMul run on every mob every physics tick). Indexing the Godot
    // array marshals a Variant per element; this doesn't. Built once on first
    // access and never invalidated — MobData is authored data, immutable after
    // load. In-editor inspector edits go to `modifiers`, which is what the
    // editor reads; only runtime gameplay reads this.
    private ModifierSet _modifiersFlat;
    public ModifierSet ModifiersFlat => _modifiersFlat ??= ModifierSet.From(modifiers);
    // Per-species Dizzy resistance — a base trait every mob tunes, like
    // maxHealth / maxArmor (which are likewise direct fields with EStat
    // counterparts for situational deltas). The Dizzy buildup meter fills to
    // 1.0 to land the effect; this is the buildup multiple required to get
    // there — 1 is stock, 2 means "needs twice the buildup" (resistant), 0.5
    // means "half the buildup" (easily dizzied). Folded into Mob.ComposeBuildupResistance
    // as an inverse contribution scalar, so it composes with any situational
    // { Dizzy, x } TagModifier (kun-kun's { Dizzy, 3 } vulnerability still
    // stacks on top). Leave at 1 for no per-species adjustment.
    [Export(PropertyHint.Range, "0.1,10,0.1,or_greater")] public float dizzyResistance = 1f;
    // Whether the player can land a positional backstab on this species. True for
    // ordinary mobs with a meaningful facing; set false for radially-symmetric
    // creatures (a slime blob has no "back"), so a hit from behind folds no
    // OnBackstab modifiers. Read by Mob.IsBackstab.
    [Export] public bool canBeBackstabbed = true;
    // Status effect applied to this mob the moment it spawns and never removed
    // by the spawn path — the home for an intrinsic, lifelong effect. A summoned
    // minion authors its self-expiry here: a StatusEffectData with
    // maxHealthDrainPerSecond and duration=0, so its MAX health withers ~1/sec
    // (no floating damage number) until it reaches 0 and the minion dies. Null
    // on ordinary mobs.
    [Export] public StatusEffectData spawnStatusEffect;

    [ExportGroup("Burrowing")]
    // Seconds from the moment a mob starts burrowing to when it's fully
    // underground and uninteractable. During this window the mesh is sinking
    // but the mob is still hittable.
    [Export] public float burrowTime = 1.5f;
    [Export] public float hideRange = 20f;
    // Status effect applied to this mob when the player digs it up (shovel) —
    // a brief stun so the player gets a beat before it attacks. Per-species so
    // a burrowing critter reads dizzy while a dug-up boss can be authored to
    // resist (shorter effect) or skip the stun entirely (leave null). The
    // effect's own duration is the stun length.
    [Export] public StatusEffectData dugUpStun;

    [ExportGroup("Audio")]
    // Time-of-day window (normalized [0,1]: 0 = sunrise, 0.25 = noon,
    // 0.5 = sunset, 0.75 = midnight, 1 = the next sunrise) during which this mob
    // plays its idle anim-audio loop (the _idleLoopFx chirp/hum). Outside the
    // window the idle loop is suppressed — a sparrow set to 0.0..0.45 chirps from
    // sunrise to late afternoon and falls silent the rest of the day. When
    // Start == End the window is the whole day (always active, the default).
    // Start > End wraps (a nocturnal mob at 0.5..1 = sunset to sunrise needs no
    // wrap). Only the idle loop is gated; the idle animation itself still plays.
    [Export(PropertyHint.Range, "0,1,0.001")] public float idleLoopStartTimeOfDay = 0f;
    [Export(PropertyHint.Range, "0,1,0.001")] public float idleLoopEndTimeOfDay = 0f;
    // Blended rainAmount (0..1) above which the idle anim-audio loop falls
    // silent — a skittish critter clams up once the weather turns from a
    // drizzle into real rain. 1 = never suppressed by rain (the default; the
    // loop plays in any weather). 0.2 ≈ "quiet in anything more than a
    // drizzle". Same rainAmount signal the spawn gate reads
    // (Sim.CurrentRainAmount).
    [Export(PropertyHint.Range, "0,1,0.01")] public float idleLoopMaxRain = 1f;
    // How this mob responds when it hears another mob's Yell vocalization (the
    // receiver-side of the alarm). Range is the Euclidean tolerance around the
    // investigated point at which the receiver considers itself "arrived and
    // inspecting"; cancelTime caps how long it pursues the rumour before giving
    // up; pauseTime is how long it lingers once it arrives. Authored
    // receiver-side so a skittish prey mob investigates cautiously while a guard
    // dog charges in.
    [Export] public float investigateRange = 8f;
    [Export] public float investigateCancelTime = 30f;
    [Export] public float investigatePauseTime = 3f;
    // Seconds an investigation may go without getting closer to its point
    // before the mob gives up — catches a point it cannot reach (the
    // pathfinder hands back a partial path, so the mob parks at the nearest
    // cell and never "arrives").
    [Export] public float investigateStallTime = 4f;
    // Seconds after giving up during which the mob's own senses won't restart
    // an investigation near the abandoned point. Without it a target it keeps
    // hearing re-issues the investigation on the very next perception tick.
    [Export] public float investigateAbandonTime = 60f;
    // Continuous movement noise this mob emits. Mapped from current speed:
    // 0 at rest, sneakDecibels at half maxSpeed, runDecibels at maxSpeed.
    // Listeners (player + other mobs) check `decibels * hearingRange >
    // distance` to hear, and add a hearing contribution to their perception
    // delta when they do.
    [Export] public float sneakDecibels = 0.25f;
    [Export] public float runDecibels = 0.5f;
    // Loudness of this mob's voice — every discrete vocalization (bark / growl /
    // snarl / yell) carries this many decibels, in the same currency as movement
    // noise (audible distance = voiceDecibels * listener.hearingRange, wind/fog
    // adjusted). The single per-species "how loud am I" knob, so behaviors stay
    // shareable without each authoring a volume: a bark raises the player's
    // awareness of this mob, and a Yell additionally reaches other mobs to summon
    // a directed investigation. 0 = vocalizations are silent to perception.
    [Export] public float voiceDecibels = 1f;

    [ExportGroup("AI")]
    // Optional per-species override for the brain's idleBehavior — the behavior the
    // mob starts in and returns to when the current one completes. Empty = use the
    // brain's own idleBehavior. Lets one shared brain (e.g. goblin_brain) resolve to
    // a different resting behavior per species (the lurker reuses goblin_brain but
    // rests in Wander). Never author a literal here that the brain lacks a node for.
    [Export] public StringName defaultBehavior;
    [Export] public BrainData brain;

    [ExportGroup("Bestiary")]
    // Whether this species shows up in the bestiary and fires a discovery
    // announcement the first time a player sees one. False for "common
    // knowledge" species the player wouldn't catalogue — villagers,
    // livestock, future named NPCs. Distinct from the per-instance
    // EPlayerPerceptionState.Discovered, which still progresses normally
    // on these mobs for AI / HUD purposes; this flag just controls the
    // species-level bestiary entry.
    [Export] public bool appearsInBestiary = true;
    // Portrait shown on the right-hand bestiary detail panel for this
    // species. Authored at higher resolution than the in-world sprite —
    // the bestiary's TextureRect controls final size. Null leaves the
    // portrait slot empty (hidden).
    [Export] public Texture2D bestiaryPortrait;

    [ExportGroup("Visuals")]
    // Per-EAnimation binding from logical slot to a concrete animation clip name
    // plus retiming policy. Empty slots resolve to default-StringName and the
    // animator silently skips them — author the dictionary in each mob .tres
    // to wire each slot to its concrete clip. See AnimationData.
    [Export] public Godot.Collections.Dictionary<EAnimation, AnimationData> animations = new();
    // Scale multiplier applied to the worldspace MobHUD once this species
    // has been discovered or triggered. Smaller creatures use values <1
    // so their callout doesn't dwarf them; bosses go >1. The pre-discovery
    // perception meter always renders at a fixed small scale regardless.
    [Export] public float hudScale = 1f;
    // Scene instantiated for this mob type. The shared base model; an
    // NpcSpawnEntry may override it per individual (e.g. male/female villagers)
    // via NpcSpawnEntry.Scene, stamped onto MobSimState.MobScene at spawn.
    [Export] public PackedScene mobScene;
    // Per-instance recolor applied at spawn so one mobScene/FBX can serve many
    // biome variants (e.g. swamp vs desert goblin) without a unique model each.
    // Null = use the authored textures as-is. See MobPalette / ModelAnimator.
    [Export] public MobPalette palette;
    // Mesh node names that take the shared per-level difficulty tint at spawn (a
    // spider's "Eyes_LP", a drake's "Eyes", a goblin's armor) — the species-side
    // half of the level tell: the color is global (GameClient.mobLevelColors,
    // keyed by Level) while WHICH meshes wear it is authored per species here.
    // Applied on top of `palette` (biome recolors the body, this flat-replaces
    // the accent), so it stays consistent across every biome variant without
    // duplicating an entry into each one. Always a flat replace so the tier color
    // reads exactly, regardless of the mesh's source texture. Empty = no level
    // tell for this species.
    [Export] public string[] levelColorMeshNames = System.Array.Empty<string>();
    // Mesh node names that make up the species' worn armor, shown only while the
    // mob's armor pool is above zero: a mob with no armor never shows them, and an
    // armored one sheds them when its armor breaks. They must ALSO be listed in the
    // scene's ModelAnimator.visibleMeshNames, or the allowlist frees them at load.
    [Export] public string[] armorMeshNames = System.Array.Empty<string>();
    // How strongly the mob's visual model pitches to follow the ground slope
    // under it. The model's up vector is slerped from world-up toward the local
    // ground normal by this fraction, taking only the tilt along the facing
    // direction (pitch, no roll) — so a dog trotting uphill noses up, downhill
    // noses down. 0 = always upright (the default, fine for most mobs); 1 =
    // fully laid onto the slope. Visual only: the physics body and HUD stay
    // upright. See Mob.UpdateGroundNormal / UpdateGroundPitch.
    [Export(PropertyHint.Range, "0,1,0.05")] public float alignPitchToGroundNormal = 0f;
    // Radius (world units) of the soft grounding-shadow blob projected straight
    // down under this mob through the GroundStainProjector (see GroundShadowScatter)
    // — the same flat shade the player casts, picked up by both terrain and grass.
    // Scale it to the body's footprint (a bird ~0.4, a goblin ~0.7, a boss larger).
    // 0 = no blob: the right choice for ethereal mobs (a fairy orb) and high
    // fliers, whose straight-down blob would otherwise sit at full size on the
    // ground far below them. Master darkness/material are shared on SimData.
    [Export(PropertyHint.Range, "0,4,0.05")] public float groundShadowRadius = 0.5f;

    [ExportGroup("Blood")]
    // What this creature bleeds when wounded — a trait of the body, so every
    // species variant shares it. Null = bloodless (a fairy, a construct).
    [Export] public BloodData blood;

    [ExportGroup("Loot & Death")]
    // The one piece of the body every death drops — meat for most, the fairy's
    // corpse. What one unit is cut into is its salvage. Null = nothing (a slime,
    // a pet, a person).
    [Export] public ItemData meat;
    //
    // What every body of this kind gives up besides its meat, wherever it dies
    // (the lantern oil a goblin carries). Each row rolls its own chance. What
    // varies by PLACE is lootDraws, not this.
    [Export] public ItemCountRange[] drops = System.Array.Empty<ItemCountRange>();
    //
    // What this creature carries, drawn from the tables of the habitat it dies
    // in (LootRoll). A trait of the creature rather than of any one variant —
    // goblins carry gear, a rat never does, a sparrow carries nothing. Empty =
    // carries nothing.
    [Export] public LootDraw[] lootDraws = System.Array.Empty<LootDraw>();
    // Drawn on top of lootDraws when the creature was spawned elite — where an
    // elite's better loot comes from, so it stays in character (an elite
    // goblin's gear, never an elite rat's).
    [Export] public LootDraw[] eliteLootDraws = System.Array.Empty<LootDraw>();
    // When true the mob leaves no corpse: once it dies (loot ejected, death
    // fx fired) it loses all collision, its scene's vanish visual (IVanishFade —
    // the fairy orb's fade, a nest's CrumbleFade) plays over deathDespawnSeconds,
    // and the node is freed. The sim state stays dead, so a rest revives it.
    [Export] public bool despawnOnDeath = false;
    [Export] public float deathDespawnSeconds = 0.5f;

    [ExportGroup("Navigation")]
    // Locomotion capabilities (swim / fly / climb / land / submerged),
    // consolidated into one flags field. The default — CanSwim | AvoidsDeepWater
    // | CanTraverseLand — is a plain ground walker that wades shallow water and
    // avoids deep. Code reads the derived per-flag accessors below, never
    // HasFlag directly, so the CanTraverseLand→AvoidsDeepWater interaction stays
    // in one place.
    [Export, CompactFlags] public EMovementFlags movement =
        EMovementFlags.CanSwim | EMovementFlags.AvoidsDeepWater | EMovementFlags.CanTraverseLand;

    public bool CanSwim => movement.HasFlag(EMovementFlags.CanSwim);
    public bool CanFly => movement.HasFlag(EMovementFlags.CanFly);
    // Flier that keeps solid collision while airborne (drake) rather than
    // passing through terrain (sparrow). Only meaningful together with CanFly.
    public bool FliesSolid => movement.HasFlag(EMovementFlags.FliesSolid);
    public bool CanClimb => movement.HasFlag(EMovementFlags.CanClimb);
    public bool CanTraverseLand => movement.HasFlag(EMovementFlags.CanTraverseLand);
    // Effective "treats deep water as a wall". A water-bound mob (no
    // CanTraverseLand) never avoids deep water regardless of the flag, so it
    // can't wall itself out of its own habitat.
    public bool AvoidsDeepWater => movement.HasFlag(EMovementFlags.AvoidsDeepWater) && CanTraverseLand;

    [ExportSubgroup("Traversal & Movement")]
    // Read by the navigation system to decide which voxels this mob can walk
    // through, climb, or swim in. A mob with default values is a plain ground
    // walker that steps over 1-voxel curbs and avoids water.

    // Vertical voxels of step-up the mob can enter without "climbing" — 1 lets
    // a mob walk up a single-voxel ledge, 0 means it stops at any rise. Higher
    // values are for goat/spider-like climbers. Used by the walkability grid
    // to decide which neighbour cells are reachable from the current cell.
    // Vertical voxels crossed SILENTLY by ordinary locomotion, up or down — a
    // stride over a curb. Above this and up to maxStepHeight the crossing is a
    // mantle: a deliberate traversal that owns the body and plays an animation.
    // 1 is right for almost anything on legs; raise it only for a creature whose
    // ordinary gait really does clear two voxels without it reading as a climb.
    [Export] public int strideHeight = 1;
    [Export] public int maxStepHeight = 1;
    // Vertical speed (m/s) the body is driven upward at when the step-up assist
    // clears a voxel riser directly ahead of its movement. The mob's locomotion
    // is a purely-horizontal impulse, so without this the capsule wedges against
    // an upward step and stalls; this lift lets gravity + forward motion carry
    // it onto the ledge. High enough that the rise beats gravity for the tick;
    // the lift self-terminates once the capsule rises above the step. 0 disables
    // step-up entirely (a mob that should stall at any rise). See Mob.TryStepUp.
    [Export] public float stepClimbSpeed = 4f;
    // Ledge traversals, authored as actions so a climb has an animation, a
    // sound and a readable duration rather than being a silent velocity shove.
    // The runner plays the timeline while Mob.Mantle carries the body along the
    // lip-to-landing arc; the action's durationSeconds IS the carry's duration,
    // so the clip and the movement can't drift apart.
    //
    // A one-voxel riser stays with the silent step-up lift (stepClimbSpeed) —
    // that reads as a stride, and animating it would have a mob climbing all
    // day on rough ground. These cover the taller ones, bounded by the mob's
    // own maxStepHeight going up and maxFallHeight coming down, so a mantle
    // only ever crosses ground the pathfinder already agreed it could cross.
    // Null = no traversal animation; the mob falls back to the lift (up) or
    // simply walks off (down), which is the pre-existing behavior.
    [Export] public InteractiveAction mantleUpAction;
    [Export] public InteractiveAction mantleDownAction;

    // Vertical voxels of drop the mob is willing to take when the pathfinder
    // is invoked with allowFalling=true (chase, follow). 0 = "never drop"
    // (skittish mobs that refuse to leave their ledge). Wander always passes
    // allowFalling=false regardless of this value, so even mobs with a high
    // maxFallHeight don't accidentally wander themselves off a cliff.
    [Export] public int maxFallHeight = 4;
    // True if the mob is heavy/large enough to set off body-driven traps
    // (pressure-plate spike traps, etc). False = it never springs one, but is
    // still caught by a trap another body springs while it stands in the
    // area. Small critters (dog, sparrow, kun-kun) set this false.
    [Export] public bool triggersTraps = true;
    // Mob's half-width for clearance checks. Used to validate that a path
    // cell has enough horizontal room and to size the separation kernel.
    [Export] public float clearanceRadius = 0.4f;
    // Vertical voxels of headroom the mob needs above a surface to stand on
    // it. The default 2 matches a roughly player-height creature. A short mob
    // (dog, rat, chicken) sets 1 so the pathfinder lets it duck into 1-voxel
    // slots — low cave mouths, gaps under overhangs — that a 2-tall mob can't
    // fit through; a future tall mob (moose, bear rearing) sets 3+. Read only
    // by the walkability grid's headroom check, so it gates which cells the
    // nav system treats as standable — it does NOT resize the physics capsule.
    // Keep it truthful to the body's actual height. The shared walkability
    // cache keys on it, so distinct heights don't share standability samples.
    [Export] public int verticalClearance = 2;
    [Export] public float maxSpeed = 4f;
    // How strongly foliage (bushes, tall grass) slows this mob. The foliage's
    // own speed multiplier is applied at full strength at 1, ignored entirely
    // at 0, and partially at intermediate values (e.g. dogs at 0.5 are only
    // half-slowed). Light/flying creatures (kunkuns, sparrows) push through
    // unhindered at 0.
    [Export(PropertyHint.Range, "0,1,0.01")] public float foliageSpeedModifier = 1f;
    // Slope-based locomotion bonus/penalty AT the steepest traversable slope
    // (maxSlopeAngleDegrees). Heading straight downhill speeds the mob up by up
    // to downhillSpeedBonus, straight uphill slows it by up to uphillSpeedPenalty;
    // gentler grades scale linearly toward 1 (flat ground). Derived from the
    // vertical delta toward the current path target and folded into the terrain
    // speed scalar, so footstep cadence retimes with it. Mirrors PlayerData.
    [Export(PropertyHint.Range, "0,1,0.01")] public float downhillSpeedBonus = 0.15f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float uphillSpeedPenalty = 0.25f;
    // Shapes how the bonus/penalty ramp from flat to the max slope. The grade
    // fraction (0 flat → 1 at max slope) is raised to this power before scaling
    // the cap. <1 eases OUT — shallow slopes already feel most of the effect and
    // it flattens toward the top; 1 = linear. Mirrors PlayerData.
    [Export(PropertyHint.Range, "0.2,1,0.05")] public float slopeSpeedEaseExponent = 0.5f;
    // Slope at which the bonus/penalty above reach full strength, in degrees of
    // incline. 45° = a 1:1 grade (climbing one voxel per voxel travelled), the
    // natural cap for blocky terrain at the default maxStepHeight.
    [Export(PropertyHint.Range, "1,89,1")] public float maxSlopeAngleDegrees = 45f;
    // Maximum yaw rate (radians/sec) the body can rotate per physics tick.
    // Drives the yaw lerp in Mob._PhysicsProcess — agile creatures snap to
    // their facing target, lumbering mobs commit to a heading.
    [Export] public float turnSpeed = 6f;
    // Sustained-fall thresholds for the fall loop animation. Vertical speed
    // below -fallEnterSpeed counts as "falling fast"; the fall anim only
    // engages after the body has been falling fast for fallGraceTime
    // seconds, so short hops over ledges or shoves from neighbours don't
    // flicker into it.
    [Export] public float fallEnterSpeed = 1f;
    [Export] public float fallGraceTime = 0.4f;
    // Wind pickup factor in [0, 1] while FALLING — parallels PlayerData.
    // windDragXZ. The drift target a falling mob is nudged toward each tick is
    // (sampled wind velocity) × windDragXZ, so a mob in 15 m/s wind drifts
    // toward 15 × windDragXZ m/s. Zero leaves falls perfectly vertical. A mob
    // under power is not falling: powered flight uses windInfluence instead.
    [Export(PropertyHint.Range, "0,1,0.005")] public float windDragXZ = 0.075f;

    [ExportSubgroup("Flight")]
    // For fliers: preferred altitude above the terrain surface in voxels.
    // Steering layer pulls the mob toward this height when no goal demands
    // otherwise. A behavior may override per-trip via AIOutput.flyAltitude
    // (future low/medium/high cruise tiers).
    [Export] public float hoverHeight = 4f;
    // Horizontal cruise speed while airborne, m/s. Replaces maxSpeed for the
    // flight steering cap — birds travel faster than they hop on the ground.
    [Export] public float flySpeed = 9f;
    // Max climb/descent rate while seeking the target altitude, m/s. Caps the
    // vertical hover correction so a bird eases onto its cruise height rather
    // than snapping to it.
    [Export] public float verticalSpeed = 5f;
    // Altitude spring stiffness (per second). Higher = the bird corrects to its
    // target height more aggressively; lower = lazier, more floaty bobbing.
    [Export] public float hoverStiffness = 3f;
    // Head/tailwind coefficient on cruise speed, per (m/s) of the local air
    // current ALONG the flight heading: a tailwind speeds the bird up, a
    // headwind slows it down. Wind never displaces a powered flier sideways —
    // it only modulates progress along the course the bird is already holding.
    // At the default a bird saturates windFlySpeedCap in ~6.7 m/s of headwind.
    [Export(PropertyHint.Range, "0,1,0.005")] public float windInfluence = 0.075f;
    // Symmetric clamp on windInfluence's fractional contribution, so at the
    // default 0.5 a bird tops out at +50% cruise with the wind and is floored
    // at 50% slower straight into it however hard it blows.
    [Export(PropertyHint.Range, "0,1,0.05")] public float windFlySpeedCap = 0.5f;
    // Voxels of terrain look-ahead along the flight direction: the target
    // altitude is lifted to clear the highest surface within this distance so
    // the bird rises over hills ahead instead of skimming into them.
    [Export] public float flightLookAhead = 6f;

    [ExportSubgroup("Water / Swim")]
    // Pathfinder cost multiplier for water cells. 1 = neutral. Higher values
    // mean the mob will detour around water if there's a dry path within
    // cost*distance — so 5 means "swim only if dry path is 5x longer".
    // Used for wading cells (water column shallower than swimDepthThreshold);
    // deeper columns price through swimCost instead.
    [Export] public float waterCost = 5f;
    // Pathfinder cost multiplier for swim cells — water columns at least
    // swimDepthThreshold voxels deep, where the mob has to swim rather than
    // wade. Higher than waterCost so a mob picks a wading detour over a
    // swim leg when both routes are otherwise equivalent.
    [Export] public float swimCost = 15f;
    // Per-mob swim physics. Defaults match PlayerData so a stock mob feels
    // the same in water as the player; override per-species to make a
    // bobbing leaf-fish very different from a heavy bear.

    // Minimum contiguous water-column depth (in voxels) under this mob's
    // feet that triggers swimming — buoyancy, current drag, and the
    // swimSpeed cap kick in once the column reaches this depth; otherwise
    // the mob wades on the seafloor with ground physics. 2 matches the
    // player (swims in 2+ deep water, wades through 1-voxel puddles); a
    // frog uses 1 (swims in any water), a moose uses 3+ (chest-deep before
    // it has to swim). Shared by Mob.UpdateWaterState and the pathfinder's
    // wade/swim cost split so both layers agree on what's a swim cell.
    [Export] public float swimDepthThreshold = 2f;
    [Export] public float swimSpeed = 3.5f;
    [Export] public float buoyancyAcceleration = 15f;
    [Export] public float waterDrag = 5f;
    [Export] public float waterSinkSpeed = 2f;
    // Metres below the water surface the mob's origin holds at while
    // swimming. About 1 floats a body at the surface; deeper lurks under it
    // (buoyancy pushes it back down if it breaches).
    [Export] public float swimDepth = 1f;
    // Rate (per second) at which the swimming mob's horizontal velocity is
    // dragged toward the local water current. High = the river carries
    // the mob; low = it mostly swims under its own power. A water-bound mob
    // (no CanTraverseLand) is never carried: idle, this is the rate it comes
    // to rest at instead.
    [Export] public float waterCurrentDrag = 2f;

    // Look up the animation clip name for an EAnimation slot. Returns
    // default StringName when the slot is unbound — callers route this
    // through the animator's Play / HasAnimation, both of which no-op
    // on unknown names, so an unbound slot is a silent skip rather than a
    // hard error.
    public StringName GetAnimationName(EAnimation anim)
    {
        return AnimationsFlat.TryGetValue(anim, out AnimationData d) && d != null ? d.name : default;
    }

    // Managed read-mirror of `animations` — see ModifiersFlat. Both lookups
    // below run every physics tick from Mob.UpdateAnimation, and a Godot
    // Dictionary lookup marshals the key in and the value back out.
    private System.Collections.Generic.Dictionary<EAnimation, AnimationData> _animationsFlat;
    private System.Collections.Generic.Dictionary<EAnimation, AnimationData> AnimationsFlat
    {
        get
        {
            if (_animationsFlat == null)
            {
                _animationsFlat = new System.Collections.Generic.Dictionary<EAnimation, AnimationData>();
                if (animations != null)
                {
                    foreach (var kv in animations)
                    {
                        _animationsFlat[kv.Key] = kv.Value;
                    }
                }
            }
            return _animationsFlat;
        }
    }

    // Returns whether the slot is authored to track statusAnimMul. Returns
    // false for unbound slots — playing nothing at status-retimed speed is
    // the same as playing nothing at authored speed.
    public bool IsAnimationSpeedAffected(EAnimation anim)
    {
        return AnimationsFlat.TryGetValue(anim, out AnimationData d) && d != null && d.affectedBySpeedMultiplier;
    }

    // Whether the idle anim-audio loop should be playing at the given
    // normalized time of day. Handles the wrap-around window (Start > End)
    // and treats Start == End as "always on".
    public bool IsIdleLoopActiveAt(double timeOfDay01)
    {
        if (Mathf.IsEqualApprox(idleLoopStartTimeOfDay, idleLoopEndTimeOfDay))
        {
            return true;
        }
        if (idleLoopStartTimeOfDay < idleLoopEndTimeOfDay)
        {
            return timeOfDay01 >= idleLoopStartTimeOfDay && timeOfDay01 < idleLoopEndTimeOfDay;
        }
        // Wrap-around window spanning midnight.
        return timeOfDay01 >= idleLoopStartTimeOfDay || timeOfDay01 < idleLoopEndTimeOfDay;
    }

    // Folds this species' base itemPreferences over an item's base value.
    // Returns baseValue unchanged when the list is empty (no opinions). A mob's
    // per-instance override list is folded separately on top (see Mob.PerUnitValue).
    public float ApplyItemPreferences(float baseValue, EItemType itemTags)
    {
        return ItemTagPreference.Fold(baseValue, itemTags, itemPreferences);
    }
}
