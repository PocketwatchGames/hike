using Godot;

// Per-target awareness state for things the player can notice (mobs, spike
// traps, secret passages, ...). Detected falls back to Hidden as the meter
// drains; Discovered is terminal inside the helper — callers that want to fade
// Discovered→Hidden (mobs do, after a memory window) reset state.state externally.
public struct PerceivedByPlayerState
{
    public float perception;
    public EPlayerPerceptionState state;
    // Seeded with a random fraction of TickInterval at construction so
    // staggered spawns don't all raycast on the same physics frame.
    public float tickAccumulator;
}

// Per-target inputs passed to PlayerPerception.Tick. The base reach is the
// player's own `pd.visionRange`; everything in here is per-target tuning
// of how that reach is shaped against this specific percept.
public struct PerceptionInputs
{
    // How conspicuous this target is — a free positive scalar on perception
    // CLARITY (not range). Higher clears the perception floor sooner, so the
    // target resolves faster and (via the floor) from farther; lower means the
    // player must get closer or stare longer. The mob caller folds its
    // transient visibility (movement / camouflage / airborne / perched) into
    // this. 1 = neutral.
    public float prominence;
    // Multiplier on the player's hard sightline cap (`pd.visionRange`). Almost
    // always 1; only a genuinely huge target that must register beyond normal
    // vision range passes >1. Doubles as the cheap outer perf gate — the helper
    // short-circuits beyond `pd.visionRange * rangeScale` (closeness is 0 there,
    // so nothing registers anyway). MUST be set by every caller (struct default
    // 0 would make the target invisible).
    public float rangeScale;
    // Per-target threshold for entering the Detected state from Hidden.
    // Set equal to discoveredThreshold to skip the Detected phase entirely
    // (chests pop straight from Hidden to Discovered with no suspicious
    // beat); set lower to give the target a long suspicious window
    // (traps, secret passages).
    public float detectedThreshold;
    // Per-target threshold for entering the Discovered state. Almost
    // always 1.0 (perception saturates there); lower values let
    // unmissable targets pop to Discovered before perception fully
    // fills.
    public float discoveredThreshold;
    // Height above the target's origin at which to sample world light.
    // Mobs sample at eye-level (~1m); a floor trap samples just above the
    // floor voxel so the value isn't zeroed by the block it sits in.
    public float lightSampleHeight;
    // Height above the target's origin used as the LOS raycast endpoint.
    // Mobs use eye-height (1.5m) so a doorway with a low lintel still
    // breaks LOS; floor targets use ~0 so a wall in front of the trap
    // blocks perception correctly.
    public float losRayHeight;
    // Skip the per-tick LOS raycast and treat the target as in sight whenever
    // the distance + light gates pass. Use for ground decals where the light
    // gate already encodes "behind a wall" (a wall blocks the light that
    // would reach the decal) and the per-target raycast cost dominates —
    // hundreds of footprints from multiple mobs would otherwise raycast every
    // perception tick.
    public bool skipLineOfSight;
    // When true, the LOS raycast ignores porous props (trees, foliage) and is
    // blocked only by solid terrain/walls. Set for flying / perched mobs so a
    // bird sitting in or flying through a canopy stays visible to the player
    // instead of being hidden by the very foliage it's on. Grounded targets
    // leave this false so a deer behind a tree is properly occluded.
    public bool seeThroughPorous;
    // Current sound output of the target in decibels. 0 = silent (no hearing
    // contribution). Mobs feed in their speed-mapped movement noise; static
    // discoverables leave this at 0.
    public float decibels;
}

public struct PerceptionTickResult
{
    // True when state.state changed this tick (Hidden→Detected, etc.).
    public bool stateChanged;
    // True when perception accumulated this tick (player has visual contact
    // through LOS, light, and distance gates). Mobs use this to refresh
    // their MemoryTimeMs / VisibleTimeMs windows.
    public bool activelyPerceived;
}

public static class PlayerPerception
{
    public const float TickInterval = 0.1f;

    // Eye-height for the LOS raycast on the player's side. Matches the value
    // MobAI uses so player→mob and mob→player LOS behave identically.
    private const float PlayerEyeHeight = 1.5f;

    public static PerceptionTickResult Tick(
        Sim sim,
        Vector3 targetPos,
        in PerceptionInputs inputs,
        ref PerceivedByPlayerState state,
        float delta,
        out PerceptionDebug debug)
    {
        using var _prof = Profiler.Sample("PlayerPerception.Tick");

        var result = new PerceptionTickResult();
        debug = default;
        // Clear air until the in-range block measures the sightline, so an
        // out-of-range readout doesn't show as fully fogged.
        debug.fog = 1f;
        if (sim == null || sim.player == null)
        {
            return result;
        }
        // Note: we don't early-return when state is Discovered. Mobs need
        // result.activelyPerceived to keep refreshing every tick they're
        // in sight — that flag drives MobSimState.VisibleTimeMs, which
        // gates the silhouette/memory visual. Callers that don't need
        // post-Discovered ticks (Discoverable) short-circuit themselves
        // before calling this. State transitions below are write-once
        // monotonic, so re-running the math on a Discovered target is
        // harmless.
        Player player = sim.player;
        PlayerData pd = player.data;
        if (pd == null)
        {
            return result;
        }
        EPlayerPerceptionState prevState = state.state;
        Vector3 toTarget = targetPos - player.GlobalPosition;
        float distSq = toTarget.LengthSquared();
        float visionDelta = 0f;

        // Hard geometric sightline cap: the player's vision range, extended only
        // for the rare huge target via rangeScale. This is the ONLY thing the
        // target's size moves about range; everything else (light/fog/prominence)
        // shapes clarity, and the perception floor turns low clarity into a short
        // PRACTICAL range. The squared-distance compare is the cheap outer perf
        // gate — beyond the cap nothing registers, so we skip the light sample +
        // raycast.
        float maxRange = pd.visionRange * inputs.rangeScale;
        bool inRange = maxRange > 0f && distSq < maxRange * maxRange;

        // Player has no facing-based gating on perception (the camera frames
        // the player's view independent of body orientation), so facing is
        // always 1 for the debug breakdown.
        debug.facing = 1f;
        // Closeness ramps to 1 at the player, but its zero-crossing sits PAST the
        // cap (visionRangeCurveExtension), so at the edge of range closeness is
        // still (1 − 1/extension) rather than 0 — a target can cross instant the
        // moment it enters range in good light instead of fading in at the border.
        float closeness = inRange
            ? Mathf.Clamp(1f - Mathf.Sqrt(distSq) / (maxRange * pd.visionRangeCurveExtension), 0f, 1f)
            : 0f;
        debug.distance = closeness;

        if (inRange)
        {
            float lightFactor = ComposeLightFactor(sim, player, targetPos + new Vector3(0f, inputs.lightSampleHeight, 0f));
            debug.lighting = lightFactor;
            // Clarity: how clearly the target reads right now. Darkness, fog, and
            // rain each obscure independently and multiply; the result times the
            // target's conspicuousness (movement / camouflage folded in by the
            // caller) is the signal. Compounding is intentional — in poor
            // conditions it sinks the build RATE and shortens practical range via
            // the floor below, without crushing the hard range, so distant targets
            // still register and grow slowly (uncertainty) rather than vanishing.
            //
            // clarityPower shapes how SOON each condition bites as it ramps in,
            // applied to the condition's own strength (darkness / fog / rain
            // density) — NOT to the final multiplier. That leaves each authored
            // SimData reduction meaning exactly what it says at full strength
            // (FogVisionReduction = 0.5 → a 0.5 multiplier in full fog), instead of
            // the old product-power that squared 0.5 into an effective 0.75
            // reduction. >1 = murkier sooner (a little fog/dusk already bites);
            // 1 = linear. Full darkness still drives clarity to 0 (lightFactor 0 →
            // mLight 0), preserving the zero-light invariant.
            SimData simData = sim.SimData;
            float rain = sim.CurrentRainAmount();
            float bite = 1f / Mathf.Max(0.01f, pd.clarityPower);
            float mLight = 1f - Mathf.Pow(1f - lightFactor, bite);
            // Not shaped by clarityPower: FogClarity already follows the on-screen
            // curve, and bending it would put concealment out of step with the look.
            float mFog = FogClarity(sim, player.GlobalPosition, targetPos);
            debug.fog = mFog;
            float mRain = simData != null ? 1f - simData.rainVisionReduction * Mathf.Pow(rain, bite) : 1f;
            float clarity = Mathf.Max(0f, mLight * mFog * mRain) * inputs.prominence;
            // Signal = closeness curve × clarity. perceptionMinimum is the floor:
            // below it the target can't register even with a perfectly clear line,
            // so we skip the raycast entirely (the big perf win) and leave LOS
            // Unchecked — we never looked. The floor also gates perception build
            // and the conspicuousness/range emergent behavior.
            // EStat.Vision (the Perception attribute, buffs, gear) scales the signal
            // before the floor, so keen eyes fill faster AND resolve dim or distant
            // targets a dull pair never registers. It never moves the hard range.
            visionDelta = Mathf.Pow(closeness, pd.visionRangePower) * clarity * player.ComposeStat(EStat.Vision);
            if (visionDelta > pd.perceptionMinimum)
            {
                bool blocked = false;
                if (!inputs.skipLineOfSight)
                {
                    Vector3 rayStart = targetPos + new Vector3(0f, inputs.losRayHeight, 0f);
                    Vector3 rayEnd = player.GlobalPosition + new Vector3(0f, PlayerEyeHeight, 0f);
                    uint losMask = inputs.seeThroughPorous ? (uint)ECollisionLayer.Environment : (uint)ECollisionLayer.Solid;
                    using var query = PhysicsRayQueryParameters3D.Create(rayStart, rayEnd, losMask);
                    query.CollideWithAreas = false;
                    query.CollideWithBodies = true;
                    Godot.Collections.Dictionary rayResult = player.GetWorld3D().DirectSpaceState.IntersectRay(query);
                    blocked = rayResult.Count > 0;
                    if (blocked)
                    {
                        debug.losBlocker = rayResult["collider"].AsGodotObject();
                        debug.losHitPoint = rayResult["position"].AsVector3();
                        debug.losRayHeight = Mathf.Min(inputs.losRayHeight, PlayerEyeHeight);
                        debug.losLowerFeetY = Mathf.Min(targetPos.Y, player.GlobalPosition.Y);
                        debug.losFrom = rayStart;
                        debug.losTo = rayEnd;
                    }
                }
                if (blocked)
                {
                    visionDelta = 0f;
                    debug.los = EPerceptionLos.Blocked;
                }
                else
                {
                    debug.los = EPerceptionLos.Clear;
                }
            }
            else
            {
                // Below the floor — never looked. visionDelta stays the sub-floor
                // value; the accumulation block treats it as no contact. Leave
                // debug.los Unchecked (the default).
                visionDelta = 0f;
            }
        }

        // Hearing contribution. Audible distance = decibels * hearingRange;
        // inside that radius the delta ramps linearly from 0 at the edge to
        // 1 at the source. No LOS / light gate — sound rounds corners and
        // works in the dark, which is the whole point of pairing it with
        // vision.
        float hearingDelta = 0f;
        if (inputs.decibels > 0f && pd.hearingRange > 0f)
        {
            // Wind masks sound, fog carries it — sampled at the listener (player).
            float maxAudibleDistance = inputs.decibels * pd.hearingRange
                * HearingRangeMultiplier(sim, player.GlobalPosition);
            if (distSq < maxAudibleDistance * maxAudibleDistance)
            {
                // EStat.Hearing scales the signal, not the audible distance.
                hearingDelta = Mathf.Pow(1f - Mathf.Sqrt(distSq) / maxAudibleDistance, pd.hearingRangePower)
                    * player.ComposeStat(EStat.Hearing);
            }
        }

        debug.vision = visionDelta;
        debug.hearing = hearingDelta;
        // Player doesn't smell — leave debug.smell at 0.
        // debug.los was set in the in-range block above (Clear/Blocked when the
        // raycast ran, left Unchecked when below the floor or out of range).

        float visionContribution = visionDelta * pd.visionStrength;
        float hearingContribution = hearingDelta * pd.hearingStrength;
        // Combined sensory signal. It sets how FAST the meter fills, but the fill
        // time is fit to it (see the remap) — perceivability is never bent to hit
        // a target time.
        float perceivability = visionContribution + hearingContribution;

        // activelyPerceived drives mob memory refresh (VisibleTimeMs) — it must
        // mean "the mob is in active visual contact right now", not "I can also
        // hear footsteps from around the corner". Keep it tied to vision only.
        bool visuallyPerceived = visionContribution > 0f;
        if (visionContribution >= pd.perceptionInstant)
        {
            // Just below instant fills in minPerceptionFillSeconds; at/above it
            // there's nothing left to resolve, so it pops immediately.
            result.activelyPerceived = visuallyPerceived;
            state.perception = 1f;
        }
        else if (perceivability > pd.perceptionMinimum)
        {
            result.activelyPerceived = visuallyPerceived;
            // Map perceivability's position in (perceptionMinimum, perceptionInstant)
            // to a fill time: just above the floor → maxPerceptionFillSeconds (slowest
            // the meter ever moves), just under instant → minPerceptionFillSeconds.
            // Anything slower than the max is, by construction, below the floor and
            // falls to the decay branch — so the meter never crawls slower than max.
            float t = Mathf.Clamp(
                (perceivability - pd.perceptionMinimum) / Mathf.Max(0.0001f, pd.perceptionInstant - pd.perceptionMinimum),
                0f, 1f);
            float fillSeconds = Mathf.Lerp(pd.maxPerceptionFillSeconds, pd.minPerceptionFillSeconds, t);
            state.perception = Mathf.Min(1f, state.perception + delta / Mathf.Max(0.0001f, fillSeconds));
        }
        else
        {
            state.perception = Mathf.Max(0f, state.perception - pd.perceptionRelaxationSpeed * delta);
        }

        // State transitions require active visual contact. Hearing builds
        // the perception meter but can't latch the player into Detected /
        // Discovered on its own — they have to see the target this tick.
        if (visuallyPerceived)
        {
            if (state.perception >= inputs.discoveredThreshold)
            {
                state.state = EPlayerPerceptionState.Discovered;
            }
            else if (state.perception >= inputs.detectedThreshold && state.state == EPlayerPerceptionState.Hidden)
            {
                state.state = EPlayerPerceptionState.Detected;
            }
        }
        // Detected is a transient "noticed something" with no memory: once the
        // meter drains back under the threshold it is Hidden again, or the
        // callout HUD sits on screen forever with an empty fill.
        if (state.state == EPlayerPerceptionState.Detected && state.perception < inputs.detectedThreshold)
        {
            state.state = EPlayerPerceptionState.Hidden;
        }

        result.stateChanged = state.state != prevState;
        return result;
    }

    // How well `viewer` can make out what is at `pos` by light alone, 0..1: the
    // darkness term of Tick's clarity, also the interact gate (IInteractive.CanSee).
    // Carried lights (MovingLight) deposit into the block lightmap, so a lantern counts.
    public static float ComposeLightFactor(Sim sim, Player viewer, Vector3 pos)
    {
        // Night-vision gear and a dilated pupil each amplify the light there is
        // (NightVision 1.85 = 0.85 relief); they stack as two gains.
        float nightVisionRelief = Mathf.Clamp(viewer.ComposeStat(EStat.NightVision) - 1f, 0f, 1f);
        float dilationRelief = viewer.EyeDilation * (viewer.data?.eyeDilationVisionRelief ?? 0f);
        float gain = LightGain(nightVisionRelief) * LightGain(dilationRelief);
        return sim.SimData?.NormalizeLight(sim.GetPerceivedLight(pos), gain) ?? 0f;
    }

    // Low-light sensitivity as a GAIN on linear light: `relief` is the fraction
    // by which the light needed to see fully drops, so relief 0.5 is a 2x gain.
    // Zero light stays zero whatever the gain — seeing in total darkness is not
    // something sensitivity can give. Every darkness-relief term (dark
    // adaptation, night vision; player and mob) goes through this, and a
    // percept applies it via SimData.NormalizeLight, before the light curve.
    public static float LightGain(float relief)
    {
        return relief <= 0f ? 1f : 1f / Mathf.Max(MinLightGainDivisor, 1f - relief);
    }

    // LightGain applied to an already-linear 0..1 value, for consumers outside
    // the perception curve (the minimap's reveal and zoom).
    public static float AmplifyLight(float linear01, float relief)
    {
        return Mathf.Clamp(linear01 * LightGain(relief), 0f, 1f);
    }

    // Caps the gain at full relief (1 - relief = 0) so a sliver of light still
    // saturates instead of dividing by zero.
    private const float MinLightGainDivisor = 0.01f;

    // Speed → continuous-noise decibel mapping shared by Player and Mob.
    // Piecewise linear: 0 at rest, sneakDecibels at sneakSpeed, runDecibels
    // at runSpeed (and capped at runDecibels above that). Stationary actors
    // emit 0 so a frozen mob is acoustically invisible.
    public static float ComputeMovementDecibels(float speed, float sneakSpeed, float runSpeed, float sneakDecibels, float runDecibels)
    {
        if (speed <= 0.001f)
        {
            return 0f;
        }
        if (speed >= runSpeed)
        {
            return runDecibels;
        }
        if (speed >= sneakSpeed)
        {
            float t = (speed - sneakSpeed) / Mathf.Max(0.001f, runSpeed - sneakSpeed);
            return Mathf.Lerp(sneakDecibels, runDecibels, t);
        }
        return sneakDecibels * (speed / Mathf.Max(0.001f, sneakSpeed));
    }

    // ===== Environmental sense modifiers =====
    // Wind, fog, and rain shape every sense the same way regardless of who is
    // perceiving, so both perception paths (this Tick for player→mob, and
    // MobAI.UpdatePerception for mob→player) route through these helpers.
    // Each returns a multiplier on a sense's range (~1 in calm, clear air).

    // Normalized wind strength [0,1] at a world position: SampleWindSpeed
    // (which already zeroes out underground / under cover) over the authored
    // PerceptionWindReference, clamped. Public so MobAI can sample it once
    // for the per-crumb smell directionality instead of per crumb.
    public static float WindFraction(Sim sim, Vector3 pos)
    {
        SimData simData = sim?.SimData;
        if (simData == null)
        {
            return 0f;
        }
        float windSpeed = sim.SampleWindSpeed(pos);
        if (windSpeed <= 0f)
        {
            return 0f;
        }
        return Mathf.Clamp(windSpeed / Mathf.Max(0.001f, simData.perceptionWindReference), 0f, 1f);
    }

    // Normalized fog density [0,1] at a world position. Single-voxel sample
    // (same as AmbienceController) — fog is regionally smooth, so trilinear
    // filtering would buy nothing here.
    private static float FogFraction(Sim sim, Vector3 pos)
    {
        WorldState ws = sim?.WorldState;
        if (ws == null)
        {
            return 0f;
        }
        return ws.GetFogWorld(Mathf.FloorToInt(pos.X), Mathf.FloorToInt(pos.Y), Mathf.FloorToInt(pos.Z)) / 255f;
    }

    // Fraction of a target that VISIBLY shows through the fog between two points
    // — the volumetric shader's own extinction, exp(-density × distance), with
    // density = the fog field × SimData.fogDensityK × the weather's fog signal.
    // A visual measure; gameplay reads it through FogClarity.
    //
    // The field is averaged at the two ends rather than marched: fog is
    // regionally smooth, a target standing in a bank reads as obscured from
    // clear air, and the value is symmetric whichever way it's perceived.
    // Uses the fog signal BEFORE night dimming (CurrentFogAmount): night fog
    // reads thick by contrast even though its rendered density is turned down.
    public static float FogTransmittance(Sim sim, Vector3 a, Vector3 b)
    {
        SimData simData = sim?.SimData;
        if (simData == null)
        {
            return 1f;
        }
        float weatherFog = sim.CurrentFogAmount();
        if (weatherFog <= 0f)
        {
            return 1f;
        }
        float field = 0.5f * (FogFraction(sim, a) + FogFraction(sim, b));
        float density = field * simData.fogDensityK * weatherFog;
        return Mathf.Exp(-density * a.DistanceTo(b));
    }

    // How clearly fog lets a target be perceived: its VISIBLE obscuration
    // (1 - transmittance) scaled by SimData.fogMaxConcealment. Follows the look
    // in shape — where the fog is, when, how far through it — while its strength
    // is tuned on its own, so the fog can look thick without hiding too much.
    public static float FogClarity(Sim sim, Vector3 a, Vector3 b)
    {
        SimData simData = sim?.SimData;
        if (simData == null)
        {
            return 1f;
        }
        return 1f - simData.fogMaxConcealment * (1f - FogTransmittance(sim, a, b));
    }

    // Clarity multiplier along the sightline between `perceiverPos` and
    // `targetPos`: fog and rain haze. (player→mob composes the same terms inline,
    // rain shaped by clarityPower.)
    public static float SightlineClarity(Sim sim, Vector3 perceiverPos, Vector3 targetPos)
    {
        SimData simData = sim?.SimData;
        if (simData == null)
        {
            return 1f;
        }
        float rain = sim.CurrentRainAmount();
        return FogClarity(sim, perceiverPos, targetPos)
            * Mathf.Max(0f, 1f - simData.rainVisionReduction * rain);
    }

    // Hearing-range multiplier at the listener: wind masks sound (turbulent
    // air scatters it) while still, damp fog carries it farther.
    public static float HearingRangeMultiplier(Sim sim, Vector3 listenerPos)
    {
        SimData simData = sim?.SimData;
        if (simData == null)
        {
            return 1f;
        }
        float wind = WindFraction(sim, listenerPos);
        float fog = FogFraction(sim, listenerPos);
        return Mathf.Max(0f, (1f - simData.hearingWindSuppression * wind) * (1f + simData.fogHearingBoost * fog));
    }

    // Non-directional smell-range multiplier at the nose: humid fog holds
    // scent (widens reach) while high wind scatters it (shrinks reach). The
    // downwind/upwind directional term is per-source and applied by MobAI.
    public static float SmellRangeMultiplier(Sim sim, Vector3 nosePos)
    {
        SimData simData = sim?.SimData;
        if (simData == null)
        {
            return 1f;
        }
        float wind = WindFraction(sim, nosePos);
        float fog = FogFraction(sim, nosePos);
        return Mathf.Max(0f, (1f - simData.smellWindDisruption * wind) * (1f + simData.fogSmellBoost * fog));
    }

    // Force-promote a target to Discovered. Used when a trap triggers — the
    // player necessarily learns about it the moment the spikes pop out, even
    // if they hadn't accumulated enough perception to hit the threshold.
    public static void ForceDiscover(ref PerceivedByPlayerState state)
    {
        state.perception = 1f;
        state.state = EPlayerPerceptionState.Discovered;
    }
}
