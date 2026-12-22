using System.Collections.Generic;
using Godot;

// Sim — spawn-condition gating and the matching presence lifecycle: whether
// a gated entity may materialize now (SpawnConditionsMet), spawning night-only
// entities at the sunset edge (RefreshTimeOfDayEntities), and despawning
// off-condition mobs once the encounter goes cold (CleanupOffConditionMobs).
// See Sim.cs for the file split.
public partial class Sim
{
    // Tracks the previous night state so Tick can detect the moment tod
    // crosses sunset and spawn SpawnAtNight entities on already-active
    // chunks. Without this, night-only goblins / chests stay missing on
    // chunks that loaded during the day until the player walks far enough
    // to evict and reload them. Only the sunset edge matters — sunrise
    // does not despawn anything; existing night mobs ride out daytime
    // until their chunk evicts.
    private bool _wasNight;
    // Time since the last off-condition mob cleanup sweep (see Tick /
    // CleanupOffConditionMobs). Throttles the per-mob walk to once per
    // SimData.SpawnCleanupIntervalSeconds.
    private float _spawnCleanupAccumulator;
    // Reused scratch list so the cleanup sweep doesn't allocate each interval.
    private readonly List<Mob> _cleanupScratch = new();
    // The rest epoch each chunk's wildlife was last rolled for. Runtime only: a
    // load starts empty, so every chunk rolls on its first load.
    private readonly Dictionary<Vector3I, int> _wildlifeEpoch = new();
    // The forage slot each placed forage entity stands for (WildlifeRoll.PlaceForage).
    private readonly Dictionary<EntitySimState, ForageSlot> _forageSlotOf = new();

    // Brings a chunk's runtime-placed entities up to date. Rolled wildlife
    // follows the rest epoch: the first load after a rest drops the last
    // epoch's (alive, dead or wandered off) and rolls fresh ones
    // (WildlifeRoll.Roll); later loads in the same epoch keep them, kills
    // included. Forage slots are re-placed on EVERY load, so one that has
    // regrown appears the next time its chunk comes in, never in view. Must
    // run before the chunk's states are queued for spawning.
    private void RollChunkWildlife(Vector3I coord)
    {
        SimState simState = _worldState.SimState;
        if (simState == null)
        {
            return;
        }
        _worldState.GetEntities(coord)?.RemoveAll(state => _forageSlotOf.Remove(state));
        int epoch = simState.RestEpoch;
        if (!_wildlifeEpoch.TryGetValue(coord, out int rolled) || rolled != epoch)
        {
            _wildlifeEpoch[coord] = epoch;
            _worldState.GetEntities(coord)?.RemoveAll(state => state.Rolled);
            // Nothing rolls on top of where the party wakes.
            float keepOut = _worldState.SimData?.spawnMinDistanceFromPlayer ?? 0f;
            WildlifeRoll.Roll(_worldState, coord, epoch, simState.Home, keepOut);
        }
        WildlifeRoll.PlaceForage(_worldState, coord, simState.ForageReadyAt, WorldClockDays, _forageSlotOf);
    }

    // Records that a forage entity was taken (picked, dug). For a forage slot
    // this sets when the slot is back — elsewhere in its chunk — and returns
    // true; false means `state` is placed forage that regrows in place.
    public bool TakeForageSlot(EntitySimState state)
    {
        if (!_forageSlotOf.TryGetValue(state, out ForageSlot slot) || _worldState.SimState == null)
        {
            return false;
        }
        _worldState.SimState.ForageReadyAt[slot.Key] = ForageRegrowAt(state.WorldPosition, slot.RegrowDays);
        return true;
    }

    // When forage taken now at `position` is back: `regrowDays` from now,
    // spread by SimData.forageRegrowSpread either way so a picked patch comes
    // back a piece at a time instead of all at one sunrise.
    public double ForageRegrowAt(Vector3 position, int regrowDays)
    {
        double now = WorldClockDays;
        const int MINUTES_PER_DAY = 1440;
        float u = TerrainMath.HashFloat01(Mathf.FloorToInt(position.X), Mathf.FloorToInt(position.Z),
            TerrainMath.DeriveSeed(_worldState.RunSeed, (int)(now * MINUTES_PER_DAY)));
        float spread = SimData?.forageRegrowSpread ?? 0f;
        return now + Mathf.Max(1, regrowDays) * (1.0 + spread * (2.0 * u - 1.0));
    }

    // Current rain intensity from the live blended weather, or 0 when no
    // SkyController is up (editor / headless). Used by the spawn gate.
    public float CurrentRainAmount()
    {
        return SkyController.Current?.Weather?.rainAmount ?? 0f;
    }

    // Current ambient fog amount [0,1] from the live blended weather + time of
    // day (DerivedPalette.Fog), or 0 with no SkyController (editor / headless).
    // This is the SAME diurnal signal the renderer scales the volumetric
    // fog_map by, so perception's fog obscurant tracks the VISIBLE fog: ~0
    // across the warm midday plateau (fog burns off as the day warms), high at
    // cool dawn / night. The static per-voxel field (WorldState.GetFogWorld /
    // PlayerPerception.FogFraction) only says WHERE fog pools; multiplying it
    // by this says HOW MUCH is actually present right now. Deliberately the
    // pre-light-dimming Fog, not the render's FogDensity — night fog reads
    // thick on screen via contrast even though its density is dialed down by
    // fogPhaseScale, and perception should match what the player sees.
    public float CurrentFogAmount()
    {
        return SkyController.Current?.Palette.Fog ?? 0f;
    }

    // True iff every circumstance required by `conditions` currently holds, so
    // a gated mob/chest may materialize. None always passes. See ESpawnConditions.
    public bool SpawnConditionsMet(ESpawnConditions conditions)
    {
        if (conditions == ESpawnConditions.None)
        {
            return true;
        }
        bool night = WorldState.IsNight(_worldState.TimeOfDay01);
        if (conditions.HasFlag(ESpawnConditions.Day) && night)
        {
            return false;
        }
        if (conditions.HasFlag(ESpawnConditions.Night) && !night)
        {
            return false;
        }
        if (conditions.HasFlag(ESpawnConditions.Clear) && CurrentRainAmount() >= SimData.rainSpawnThreshold)
        {
            return false;
        }
        if (conditions.HasFlag(ESpawnConditions.NotHeavyRain) && CurrentRainAmount() >= SimData.heavyRainSpawnThreshold)
        {
            return false;
        }
        return true;
    }

    // Despawns loaded mobs whose ESpawnConditions no longer hold (a night
    // goblin caught past dawn, a clear-day sparrow once rain starts), but only
    // when the encounter is "cold": the mob is far from the player, the player
    // has lost track of it (DiscoveryState back to Hidden), and the mob isn't
    // aware of / hunting the player. This is a presence gate that complements
    // the spawn gate — a goblin caught out at dawn keeps hunting as long as it
    // can see the player or the player can see it, and only quietly vanishes
    // once everyone has disengaged and walked away. The MobSimState persists in
    // WorldState, so the mob respawns naturally when its conditions return and
    // its chunk is active (same path as RefreshTimeOfDayEntities). Despawn is
    // identical to a chunk eviction: QueueFree → TreeExiting syncs the node
    // back to its sim state. Called from Tick on an interval.
    private void CleanupOffConditionMobs()
    {
        if (_player == null)
        {
            return;
        }
        using var _prof = Profiler.Sample("Sim.CleanupOffConditionMobs");
        float distance = _worldState.SimData?.spawnCleanupDistance ?? 50f;
        Vector3 playerPos = _player.GlobalPosition;

        // Collect first, mutate after — RemoveEntity edits the lists that
        // GetEntities<Mob> walks.
        _cleanupScratch.Clear();
        foreach (Mob mob in GetEntities<Mob>())
        {
            // Unconditional spawns and corpses are never cleaned up on this
            // account; corpses have their own lifecycle (loot, chunk eviction).
            if (!mob.alive || mob.spawnConditions == ESpawnConditions.None)
            {
                continue;
            }
            // Conditions still hold — the mob legitimately belongs here.
            if (SpawnConditionsMet(mob.spawnConditions))
            {
                continue;
            }
            // A goblin mid-hunt doesn't blink out at dawn.
            if (!mob.IsEncounterCold(playerPos, distance))
            {
                continue;
            }
            _cleanupScratch.Add(mob);
        }

        for (int i = 0; i < _cleanupScratch.Count; i++)
        {
            Mob mob = _cleanupScratch[i];
            RemoveEntity(mob);
            mob.QueueFree();
        }
        _cleanupScratch.Clear();
    }

    // Frees the strays (see DespawnChunkEntities) whose encounter has gone cold,
    // sending each home. A stray also goes the moment it stands outside the
    // entity radius — there is no collision guarantee there — and a dead one once
    // it is out of cleanup range, since no home chunk will ever evict its body.
    private void SweepStrayMobs()
    {
        if (_strayMobs.Count == 0)
        {
            return;
        }
        float distance = _worldState.SimData?.spawnCleanupDistance ?? 50f;
        Vector3? playerPos = _player?.GlobalPosition;
        for (int i = _strayMobs.Count - 1; i >= 0; i--)
        {
            Mob mob = _strayMobs[i];
            if (!GodotObject.IsInstanceValid(mob) || mob.IsQueuedForDeletion())
            {
                _strayMobs.RemoveAt(i);
                continue;
            }
            bool release;
            if (playerPos == null || !_desiredEntityChunks.Contains(WorldToChunkCoord(mob.GlobalPosition)))
            {
                release = true;
            }
            else if (!mob.alive)
            {
                release = (mob.GlobalPosition - playerPos.Value).LengthSquared() >= distance * distance;
            }
            else
            {
                release = mob.IsEncounterCold(playerPos.Value, distance);
            }
            if (release)
            {
                _strayMobs.RemoveAt(i);
                mob.DespawnHome();
            }
        }
    }

    // Walks active chunks and spawns any night-only entities whose chunk is
    // active when night begins. The reverse direction — despawning entities
    // whose conditions lapsed — is handled separately by CleanupOffConditionMobs,
    // which removes a SpawnAtNight mob only once the player is far and unaware;
    // a goblin caught out at dawn keeps hunting until then. Non-night entities
    // override ShouldSpawn => true unconditionally and are unaffected. Called
    // from Tick on day↔night transitions.
    // Apply a day<->night transition: latch the new state, refresh time-gated
    // entities, and fire OnNightfall on the rising (dusk) edge so quests and
    // other systems can react without polling. Shared by the process poll and
    // the Doze skip.
    private void ApplyNightEdge(bool isNight)
    {
        _wasNight = isNight;
        RefreshTimeOfDayEntities();
        if (isNight)
        {
            OnNightfall?.Invoke();
        }
    }

    private void RefreshTimeOfDayEntities()
    {
        // Don't let a gated mob materialize right on top of the player when
        // night falls — these chunks are already active, so without a distance
        // gate a goblin can appear a couple meters away the instant tod crosses
        // sunset. A skipped mob keeps its sim state and spawns later via the
        // normal chunk-load path (which streams in far away) once the player
        // moves off, or at the next nightfall. 0 disables the gate.
        float minDistance = _worldState.SimData?.spawnMinDistanceFromPlayer ?? 0f;
        float minDistanceSq = minDistance * minDistance;
        bool gateOnDistance = _player != null && minDistanceSq > 0f;
        Vector3 playerPos = _player?.GlobalPosition ?? Vector3.Zero;

        foreach (var pair in _activeEntities)
        {
            List<EntitySimState> states = _worldState.GetEntities(pair.Key);
            if (states == null)
            {
                continue;
            }
            List<Node3D> nodes = pair.Value;
            foreach (EntitySimState state in states)
            {
                if (state.RuntimeNode != null)
                {
                    continue;
                }
                if (!state.ShouldSpawn(this))
                {
                    continue;
                }
                if (gateOnDistance && (state.WorldPosition - playerPos).LengthSquared() < minDistanceSq)
                {
                    continue;
                }
                Node3D entity = state.CreateEntity(this);
                if (entity != null)
                {
                    RegisterEntity(entity, nodes, state);
                }
            }
        }
    }

    // Full reset of the world's mobs to their authored spawn state, without
    // touching the voxel/chunk streaming — the world snaps back to a pristine set
    // of encounters. Gated on the party RESTING: driven only from RestToSunrise
    // (a Sim.Sleep that reaches sunrise). A natural dawn, a nap that stops short
    // of it and a pure teleport all leave spawns untouched. Mobs return to
    // their spawn posts at full health, unaware, and any the player had killed revive.
    //
    // The reset is WORLD-WIDE, not just the loaded chunks: a mob that chased the
    // player clear across the map and died at the far side has a persisted state
    // that has drifted far from its post, and it must return home too — so we walk
    // every persisted mob, not only the resident ones. Live nodes exist only in
    // loaded chunks, so only those are despawned + re-streamed to pick up the reset;
    // unloaded states are reset in place and spawn pristine whenever they reload.
    //
    // The persistent companion is exempt (it's not chunk-owned and is recalled to
    // the player separately), as are runtime-tamed mobs (taming is progression, not
    // an encounter to reset). Transient night-spawn gellies aren't recorded in
    // WorldState, so they simply vanish with the reload and don't return.
    //
    // Ordering matters: sync-back is suppressed on the live nodes first, then the
    // persisted states are reset, then the nodes are queue-freed and re-streamed.
    // The despawn's end-of-frame TreeExiting would otherwise clobber the reset
    // transform with each mob's live position (see Mob.SuppressSyncForReset). The
    // re-streamed nodes trickle in over the next few frames via DrainSpawnQueue —
    // every caller holds a black overlay across the swap, so the pop-in is hidden.
    public void ResetSpawns()
    {
        if (_worldState == null)
        {
            return;
        }
        // Every chunk's rolled wildlife is now stale; each re-rolls as it loads
        // (RollChunkWildlife), the resident ones in step 4.
        if (_worldState.SimState != null)
        {
            _worldState.SimState.RestEpoch++;
        }

        // 1. Suppress sync-back on every resettable live (loaded) mob so the queued
        //    despawn below can't overwrite the spawn-state reset with a live transform.
        foreach (Mob mob in GetEntities<Mob>())
        {
            if (mob == _companion || mob.SimState == null || mob.SimState.Tamed)
            {
                continue;
            }
            mob.SuppressSyncForReset();
        }

        // 2. Despawn the loaded nodes (queue-freed; transient night mobs are gone
        //    for good since they have no persisted state to re-stream from).
        //    Snapshot the coords — UnloadChunkEntities mutates _activeEntities.
        List<Vector3I> coords = new(_activeEntities.Keys);
        foreach (Vector3I coord in coords)
        {
            UnloadChunkEntities(coord);
        }
        FreeStrayMobs();

        // 3. Reset EVERY persisted mob (loaded and unloaded) to its spawn state, and
        //    collect the loot to purge (loaded nodes were freed in step 2; dropping
        //    the state stops them re-streaming): runtime-dropped loot (mob kills,
        //    dig yields, player drops, landed rounds). Authored ground loot (Dropped
        //    == false) and forage pickups (transient, spawner-owned, not in
        //    WorldState) re-stream normally. Collect-then-remove because
        //    RemoveEntity mutates the buckets AllChunkEntities walks.
        List<EntitySimState> lootToPurge = new();
        foreach (EntitySimState state in _worldState.AllChunkEntities())
        {
            if (state.Rolled)
            {
                continue;
            }
            if (state is MobSimState mobState && !mobState.Tamed)
            {
                // An individual who died stays dead; a living one still resets.
                if (mobState.Alive || mobState.RespawnsOnRest)
                {
                    mobState.ResetToSpawn();
                }
            }
            // A sack set down is kept with what's in it, like a death sack.
            else if (state is LootSimState loot && loot.Dropped && loot.Item is not SackState)
            {
                lootToPurge.Add(state);
            }
            else if (state is IBreakableSimState breakable)
            {
                breakable.Break.OnRest();
            }
        }
        foreach (EntitySimState loot in lootToPurge)
        {
            _worldState.RemoveEntity(loot);
        }

        // 4. Re-stream the loaded chunks — fresh nodes spawn at the reset spawn posts.
        foreach (Vector3I coord in coords)
        {
            LoadChunkEntities(coord);
        }
    }
}
