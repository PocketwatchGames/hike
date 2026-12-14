using Godot;

public struct AIOutput
{
    public Vector3? pathTarget;
    public float? yaw;
    public float speed;
    // When non-null, Mob's tick will TryStart this action through its
    // ActionRunner (subject to the runner's busy / cooldown checks).
    // attackContext supplies target / supportingItems / etc.; primaryItem is
    // the WeaponState for the firing weapon (Mob.GetWeapon), which carries the
    // damage profile and any weapon-mods (elite lightning).
    public ItemActionProfile attackProfile;
    public ActionContext attackContext;
    public Vector3 targetPos;
//    public Actor target;
    public float pathSuccessDistance;
    public bool inCombat;
    // What the mob's current behavior expresses this tick (see EBehaviorFlags).
    // Seeded from the running behavior's authored BaseFlags at the top of each
    // behavior run; a behavior may OR in extra bits (e.g. BehaviorAttack adds
    // Attacking mid-swing). Mob caches the composed value on
    // MobSimState.CurrentBehaviorFlags after the run for out-of-tick queries
    // (danger checks, despawn) and reads the Attacking bit for the CombatTracker.
    public EBehaviorFlags behaviorFlags;
    public bool burrow;
    // Flying mobs (MobData.CanFly) only: when true, the mob is airborne this
    // tick — physics disables gravity and runs ApplyFlightPhysics (hover +
    // wind + steering) instead of ground locomotion. Behaviors set this while
    // moving between points and clear it to land; a flying combatant
    // (BehaviorFlyAttack) holds it true for the whole engagement. flyAltitude
    // (when set) overrides MobData.hoverHeight as the target height above
    // terrain (low/medium/high cruise tiers just vary this value).
    public bool airborne;
    public float? flyAltitude;
    // Absolute target world-Y for a flier, overriding the terrain-relative
    // flyAltitude when set. Used by aerial combat to anchor hover height to the
    // target (e.g. the player's own elevation) rather than to the ground; the
    // physics layer still floors it just above the local surface and caps it
    // below any ceiling, so "player height or min 1m up" falls out for free.
    // flyAltitude is ignored on ticks where this is set.
    public float? flyTargetY;
    // True when TickAI early-returned because the mob is AI-suspended
    // (BehaviorIdle latches a 100ms suspend window once it's standing at
    // spawn so idle mobs can be physics-frozen). Downstream consumers of
    // AIOutput must treat all other fields as undefined and skip any
    // edge-style processing.
    public bool suspended;
    public InvestigateState? investigation;
    public bool resetInvestigation;
    // Clears the investigation like resetInvestigation, and also marks its
    // point abandoned so perception doesn't immediately re-issue it.
    public bool abandonInvestigation;
    // Set by BehaviorInspectCorpse when it is done with (or gives up on) the
    // body, so the default behavior's HasCorpseSighting edge cannot bounce it
    // straight back in. The body itself stays remembered.
    public bool resetCorpseSighting;
    public ulong? suspendTimeMs;
    // When set, Mob latches this as a one-shot animation through PlayOneShot
    // for the next tick. Looping animations are state-driven (alive/moving)
    // and chosen each tick by Mob.UpdateAnimation; behaviors only need to
    // emit one-shots (attack swing, yell, burrow stab) here. Nullable so
    // a behavior can leave it unset most ticks.
    public EAnimation? oneShotAnim;
    // A vocalization the behavior wants the body to perform this tick (growl,
    // snarl, bark, whimper). The behavior layer only names the intent; the Mob
    // scene maps it to an Fx scene / animation via _vocalizationEffects. Nullable
    // so a behavior leaves it unset on ticks with nothing to say.
    public EVocalization? vocalization;
    // One-shot: the mob started a dodge dash this tick. Mob spawns the authored
    // _dashFx at its feet. The dash motion itself is driven directly through
    // Mob.ApplyDodge (MotionVelocity), not this flag — this is purely the
    // presentational cue, kept off the behavior layer like vocalization.
    public bool dash;
}
public struct BehaviorOutput
{
    public BehaviorOutput(EBehaviorResult r, StringName newB = null)
    {
        result = r;
        newBehavior = newB;
    }
    public EBehaviorResult result;
    public StringName newBehavior;
}
public enum EBehaviorResult
{
    Running,
    RunNewBehavior,
    Complete,
}

public partial class Mob
{
//    private Vector3? _fleePosition;
    private StringName _curBehavior;
    private ulong _curBehaviorStartMs;
    private readonly System.Collections.Generic.Dictionary<StringName, BehaviorBase> _behaviors = new();

    // Current behavior node name — diagnostics only (e.g. debug_danger).
    // Empty until InitBehaviors runs.
    public StringName CurrentBehaviorName => _curBehavior;

    // Sim-clock time the current behavior node was entered, re-stamped on every
    // StartBehavior. Read by BehaviorElapsedCondition to time a node out.
    public ulong CurrentBehaviorStartMs => _curBehaviorStartMs;

    // Diagnostics only (debug_mob_behavior).
    public BehaviorBase CurrentBehavior =>
        _curBehavior != null && _behaviors.TryGetValue(_curBehavior, out BehaviorBase b) ? b : null;

    // Called from Mob.Initialize after _simState is set. Walks the mob's BrainData,
    // creates a runtime BehaviorBase per node the species' abilities allow, hands
    // each its transitions minus those into a pruned node, validates that every
    // other destination names a real node, and seeds the current behavior (see
    // defaultBehavior).
    private void InitBehaviors()
    {
        _behaviors.Clear();
        _curBehavior = default;

        BrainData brain = Brain;
        if (brain == null || brain.behaviors == null)
        {
            return;
        }

        EMobAbility abilities = _simState?.Species?.abilities ?? EMobAbility.None;
        var pruned = new System.Collections.Generic.HashSet<StringName>();
        var created = new System.Collections.Generic.List<(BehaviorNode node, BehaviorBase runtime)>();
        foreach (BehaviorNode node in brain.behaviors)
        {
            if (node == null || node.data == null)
            {
                GD.PushError($"Brain '{brain.ResourcePath}' contains a null node or node with null data");
                continue;
            }
            if (_behaviors.ContainsKey(node.name) || pruned.Contains(node.name))
            {
                GD.PushError($"Brain '{brain.ResourcePath}' has duplicate behavior name '{node.name}'");
                continue;
            }
            if ((node.requiredAbilities & ~abilities) != 0)
            {
                pruned.Add(node.name);
                continue;
            }
            BehaviorBase runtime = node.data.CreateRuntime();
            if (runtime == null)
            {
                continue;
            }
            _behaviors[node.name] = runtime;
            created.Add((node, runtime));
        }

        var kept = new System.Collections.Generic.List<BehaviorNodeTransition>();
        foreach ((BehaviorNode node, BehaviorBase runtime) in created)
        {
            kept.Clear();
            if (node.transitions != null)
            {
                foreach (BehaviorNodeTransition t in node.transitions)
                {
                    if (t == null)
                    {
                        continue;
                    }
                    if (t.destination != null && !_behaviors.ContainsKey(t.destination))
                    {
                        if (!pruned.Contains(t.destination))
                        {
                            GD.PushError($"Brain '{brain.ResourcePath}' node '{node.name}' has transition to unknown destination '{t.destination}'");
                        }
                        continue;
                    }
                    kept.Add(t);
                }
            }
            runtime.Init(node, kept.ToArray());
        }

        if (brain.idleBehavior != null && pruned.Contains(brain.idleBehavior))
        {
            GD.PushError($"Brain '{brain.ResourcePath}' idle behavior '{brain.idleBehavior}' requires abilities species '{_simState?.Species?.ResourcePath}' lacks");
        }

        ResolveReactsToCorpses();

        // Same resolution the completion path uses (InitialBehavior > species
        // defaultBehavior > brain idleBehavior), so a mob starts in exactly the
        // behavior it will return to. Fall back to brain.idleBehavior if the
        // resolved name isn't a real node.
        StringName initial = defaultBehavior;
        _curBehavior = (initial != null && _behaviors.ContainsKey(initial)) ? initial : brain.idleBehavior;
        _curBehaviorStartMs = _world?.GameTimeMs ?? 0;
        // Fire OnEnter for the starting behavior so its first tick sees the
        // same fresh-state guarantees that every later re-entry will. World
        // time isn't always meaningful at Initialize (the sim clock starts
        // ticking once GameClient runs), so 0 is fine — behaviors that need
        // a real timestamp can read me.Sim.GameTimeMs themselves.
        if (_curBehavior != null && _behaviors.TryGetValue(_curBehavior, out BehaviorBase startB) && startB != null)
        {
            startB.OnEnter(this, 0);
        }
    }

    private void TickAI(float deltaTime, out AIOutput output)
    {
        using var _profTickAI = Profiler.Sample("Mob.TickAI");
        output = new AIOutput();
        if (!alive)
        {
            output.suspended = true;
            return;
        }
        // A world script's move or follow overrides the brain outright.
        if (TickScripted(deltaTime, ref output))
        {
            _simState.CurrentBehaviorFlags = EBehaviorFlags.None;
            return;
        }

        ulong time = _world.GameTimeMs;

        // Scan perception BEFORE honoring SuspendAITimeMs — a perception
        // trigger has to wake the mob immediately so the distance-LOD
        // suspend extension in Mob.PhysicsProcess doesn't strand a mob
        // through a player approach.
        // Pick the engaged target slot. Among the perception slots (the player
        // in singleplayer), the triggered slot with the strongest awareness
        // wins — this is the "who is this mob aware of" decision. The separate
        // aggro mechanic (who has hurt it most) is applied downstream, in
        // BehaviorAttack.ResolveTarget, where the player slot is weighed against
        // the companion the mob is also tracking via ThreatPerception.
        PerceptionState targetPerception = default;
        PerceptionState[] targets = _simState.PerceptionTargets;
        bool triggered = false;
        float maxPerception = 0f;
        float bestTriggeredPerception = -1f;
        for (int idx = 0; idx < targets.Length; idx++)
        {
            ref PerceptionState s = ref targets[idx];
            triggered |= s.triggered;
            if (s.perception > maxPerception)
            {
                maxPerception = s.perception;
            }
            if (s.triggered && s.perception >= bestTriggeredPerception)
            {
                bestTriggeredPerception = s.perception;
                targetPerception = s;
            }
        }

        if (!triggered && _simState.SuspendAITimeMs > time)
        {
            output.suspended = true;
            // Suspended mobs are idle/neutral by definition (the suspend gate is
            // !triggered). Clear the cached stance so a mob can't hold a stale
            // Engaging while frozen, which would keep it counting as danger.
            _simState.CurrentBehaviorFlags = EBehaviorFlags.None;
            return;
        }

        if (!triggered)
        {
            _simState.Yelled = false;
        }
        if (targetPerception.pawnTarget != null)
        {
            investigation = null;
            // Aggro outranks curiosity: a body noticed before the fight is
            // dropped rather than queued for afterwards. It stays remembered,
            // so it draws no second reaction once the fight is over.
            CorpseSighting = null;
        }

        int maxAttempts = 5;
        for (int i = 0; i < maxAttempts; i++)
        {
            if (_curBehavior != null && _behaviors.TryGetValue(_curBehavior, out BehaviorBase b) && b != null)
            {
                // Seed the authored resting stance for whichever behavior actually
                // runs this pass (re-seeded per hop so a mid-tick transition picks
                // up the new behavior's flags); the behavior may OR in extra bits.
                output.behaviorFlags = b.BaseFlags;
                BehaviorOutput behaviorOutput;
                using (Profiler.Sample("Mob.BehaviorRun"))
                {
                    behaviorOutput = b.Run(this, time, ref targetPerception, ref output);
                }
                if (behaviorOutput.newBehavior != null)
                {
                    StartBehavior(ResolveTransitionDestination(behaviorOutput.newBehavior));
                    if (behaviorOutput.result == EBehaviorResult.RunNewBehavior)
                    {
                        continue;
                    }
                }
                else if (behaviorOutput.result == EBehaviorResult.Complete)
                {
                    StartBehavior(defaultBehavior);
                }
            }
            break;
        }

        // Navigator runs after the behavior so behaviors can set high-level
        // intent via Navigator.Goto/Wander and have the navigator translate
        // it into a pathTarget for the impulse layer. Ground movement must go
        // through the navigator — a pathTarget written directly is a straight
        // line with no pathfinding, and mobs pinned on the first tree in it.
        // Only airborne steering (3D, no ground grid) still writes one, and
        // it wins here. See MobNavigator.WriteSteering.
        if (_navigator != null && !output.pathTarget.HasValue)
        {
            using (Profiler.Sample("Mob.NavigatorWriteSteering"))
            {
                _navigator.WriteSteering(deltaTime, ref output);
            }
        }

        output.inCombat = maxPerception > 0 && mobData != null && mobData.dangerous;

        // Cache the composed stance (authored base + any bits the behavior added,
        // e.g. Attacking) for out-of-tick readers: the interactive danger gate,
        // despawn eligibility, and ReportPlayerCombat's CombatTracker feed.
        _simState.CurrentBehaviorFlags = output.behaviorFlags;
    }

    // Feed the player-facing CombatTracker each tick. Only a dangerous hostile
    // the player currently perceives reports; the Attacking bit says it's in an
    // attack behavior right now. Dead mobs don't report (a fresh corpse you can
    // still see mustn't keep combat alive) — Mob.Die routes the kill through
    // CombatTracker.OnMobDied for the instant-end-on-kill rule.
    private void ReportPlayerCombat(in AIOutput output)
    {
        if (!alive || mobData == null || !mobData.dangerous) { return; }
        if (!playerCanSee) { return; }
        if (Teams.AreAllied(ActorTeam, ETeam.Player)) { return; }
        bool attacking = (output.behaviorFlags & EBehaviorFlags.Attacking) != 0;
        GameClient.Current?.Combat?.Report(this, attacking, _world.GameTimeMs);
    }

    // A transition into the brain's resting node means "go back to resting", so it
    // lands on THIS mob's resting behavior (defaultBehavior): a mob placed to rest
    // in Wander resumes wandering after a fight instead of standing at its post.
    // Scripted switches (ForceBehavior) are taken literally.
    private StringName ResolveTransitionDestination(StringName destination)
    {
        StringName rest = defaultBehavior;
        if (destination == Brain?.idleBehavior && rest != null && _behaviors.ContainsKey(rest))
        {
            return rest;
        }
        return destination;
    }

    // Scripted switch into a named node of this mob's brain (a conversation's
    // `behavior:` cell). From there the brain's own transitions take over.
    public void ForceBehavior(StringName behaviorName)
    {
        if (behaviorName == null || !_behaviors.ContainsKey(behaviorName))
        {
            GD.PushError($"Mob '{Name}': its brain has no behavior '{behaviorName}' to switch to.");
            return;
        }
        StartBehavior(behaviorName);
    }

    private void StartBehavior(StringName behaviorName)
    {
        if (behaviorName == _curBehavior)
        {
            return;
        }
        if (!_behaviors.TryGetValue(behaviorName, out BehaviorBase b) || b == null)
        {
            GD.PushError($"Mob attempted to start unknown behavior '{behaviorName}'");
            return;
        }
        _curBehavior = behaviorName;
        _curBehaviorStartMs = _world?.GameTimeMs ?? 0;
        // Movement intent belongs to the behavior that set it. Left running, a
        // chase goal outlives the chase: whenever the next behavior writes no
        // pathTarget of its own, WriteSteering fills one from the stale goal at
        // full speed (Idle standing at spawn got shoved back toward the player's
        // last-known position every time it arrived).
        _navigator?.Stop();
        b.OnEnter(this, _curBehaviorStartMs);
    }
}
