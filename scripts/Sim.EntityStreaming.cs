using System;
using System.Collections.Generic;
using Godot;

// Sim — chunk-driven entity streaming: the desired-chunk set, the spawn
// queue + per-frame drain budget, chunk load/unload reactions, and the shared
// per-cell path-blocker grid. See Sim.cs for the file split.
public partial class Sim
{
    // Spherical radius (in chunks) for spawning entities around the player. Must be
    // <= ChunkManager.NEARBY_RADIUS so chunk collision is guaranteed to exist when
    // an entity spawns. Kept symmetric in world space (not frustum-culled) so
    // rotating the camera never reveals un-spawned entities.
    private const int ENTITY_LOAD_RADIUS = 5;
    private const int ENTITY_LOAD_RADIUS_SQ = ENTITY_LOAD_RADIUS * ENTITY_LOAD_RADIUS;
    // Reduced radius used while settling (BeginSettle). The screen is opaque so
    // the player can't see past the inner sphere; the outer shell streams in
    // over the next few seconds after the fade via the normal per-frame drain.
    // Sphere counts: r=3 → ~110 chunks vs r=5 → ~520, so the wait drains ~5x
    // fewer entities before handing control back.
    private const int INITIAL_ENTITY_LOAD_RADIUS = 3;
    private const int INITIAL_ENTITY_LOAD_RADIUS_SQ = INITIAL_ENTITY_LOAD_RADIUS * INITIAL_ENTITY_LOAD_RADIUS;

    public IReadOnlyDictionary<Vector3I, List<Node3D>> ActiveEntities => _activeEntities;

    public Action<Mob> onMobSpawned;
    public Action<Mob> onMobRemoved;
    public Action<CampStation> onCampStationSpawned;
    public Action<Discoverable> onDiscoverableSpawned;
    public Action<Discoverable> onDiscoverableRemoved;
    // Map markers self-register here on spawn / deregister on removal (mirrors
    // the Discoverable events). The Minimap subscribes to keep the live marker
    // set it scans for reveal-driven discovery at its reveal cadence.
    public Action<MapMarker> onMapMarkerSpawned;
    public Action<MapMarker> onMapMarkerRemoved;
    // Live map markers (NPCs) drawn at their current
    // position, always visible. Entities register on spawn / unregister on
    // removal; the map overlays iterate this each redraw. Unlike MapMarker these
    // are NOT recorded into Knowledge — they track the live entity, not a
    // discovered landmark.
    private readonly List<LiveMapMarker> _liveMapMarkers = new();
    public IReadOnlyList<LiveMapMarker> LiveMapMarkers => _liveMapMarkers;

    public void RegisterLiveMapMarker(LiveMapMarker marker)
    {
        if (marker != null && !_liveMapMarkers.Contains(marker))
        {
            _liveMapMarkers.Add(marker);
        }
    }

    public void UnregisterLiveMapMarker(LiveMapMarker marker)
    {
        _liveMapMarkers.Remove(marker);
    }
    // Fires after LoadEntitiesForChunk has spawned the chunk's entity nodes.
    // Used by the minimap to stamp prop foliage once the trees / props are
    // actually in the scene (the chunk-mesh-loaded event fires earlier, when
    // entities don't exist yet).
    public Action<Vector3I> onChunkEntitiesLoaded;

    private readonly Dictionary<Vector3I, List<Node3D>> _activeEntities = new();
    private readonly HashSet<Vector3I> _desiredEntityChunks = new();

    // Per-frame budget for entity instantiation. The hitch detector caught
    // 26ms+ C# spikes from chunks containing 8 mobs (goblins) + their movinglight
    // torches all instantiating on the same frame, plus another ~40ms of
    // post-_Process gap from Jolt broadphase insertion and GpuParticles
    // first-render setup. Spreading at 8/frame, typical chunks (5-30 entities)
    // spawn in 1-4 frames — visually a brief pop-in of mobs/props, dramatically
    // better than a 130ms freeze.
    public const int DEFAULT_MAX_ENTITIES_PER_FRAME = 8;
    // Burst while settling behind an opaque screen (no visible frame cost), back
    // to the default when the settle ends.
    private int _maxEntitiesPerFrame = DEFAULT_MAX_ENTITIES_PER_FRAME;
    // While true, RebuildDesiredEntityChunks uses INITIAL_ENTITY_LOAD_RADIUS.
    // Starts true so SetPlayer's first sync only enqueues the inner sphere the
    // load's settle waits on; the settle's end clears it.
    private bool _useInitialEntityRadius = true;

    // Breadcrumb trail of recent player positions, sampled once per
    // SimData.CompanionRescueSampleSeconds (oldest at index 0). When a chunk
    // unloads with the live companion filed under it, RescueCompanion relocates
    // the pet onto the oldest still-loaded crumb instead of destroying it — the
    // oldest is furthest behind the player, so the pet re-appears off-screen.
    private readonly List<Vector3> _playerPositionHistory = new();
    private float _companionHistoryAccumulator;
    // Seconds the following companion has been beyond CompanionRescueMaxDistance.
    // Drives the distance backstop in TickCompanionLeash; reset whenever the pet
    // is back inside the gap or after a rescue.
    private float _companionFarSeconds;

    // Live nodes for persistent (non-chunked) entities — the player's
    // companion(s). Spawned once by SpawnPersistentEntities and never filed in
    // _activeEntities, so chunk eviction can't free them. Tracked here so
    // GetEntities<T> still surfaces them to perception / queries that walk all
    // mobs, and so a runtime-tamed mob can be moved in via PromoteMobToPersistent.
    private readonly List<Node3D> _persistentEntityNodes = new();

    // Live mobs whose home chunk unloaded while their encounter with the player
    // was still warm (a rat chasing the party out of range). Their sim state
    // stays filed in the home chunk; only the node outlives it, until
    // SweepStrayMobs sends it home or the home chunk reloads and takes it back
    // (DrainSpawnQueue).
    private readonly List<Mob> _strayMobs = new();

    private readonly struct PendingSpawn
    {
        public readonly Vector3I ChunkCoord;
        public readonly EntitySimState State;
        public PendingSpawn(Vector3I chunkCoord, EntitySimState state)
        {
            ChunkCoord = chunkCoord;
            State = state;
        }
    }

    private readonly Queue<PendingSpawn> _spawnQueue = new();
    // Per-chunk pending-entity count. Decremented as DrainSpawnQueue creates
    // each entity; on hitting zero we fire onChunkEntitiesLoaded so the
    // minimap (and any future consumer of "chunk's entities are fully in
    // the tree") sees the right edge. Cleaned up when chunks unload
    // mid-spawn — the corresponding queue entries get dropped at dequeue
    // by the _activeEntities-presence check.
    private readonly Dictionary<Vector3I, int> _spawningRemaining = new();

    // Per-cell refcount of pathfinding blockers contributed by spawned
    // entities (trees, chests, etc.). Refcounted so multiple entities sharing
    // a cell — or lifetime overlap during respawn — don't drop the block
    // prematurely. Queried by WalkabilityGrid.SampleColumn so mobs route
    // around props the voxel grid alone can't see.
    private readonly PathBlockerGrid _pathBlockers = new();

    // Per-cell refcount of damaging-prop danger zones (fire traps, campfires,
    // spike traps). Same refcounted-cell structure as _pathBlockers, but
    // queried separately: a hazard cell is still walkable (a mob chasing the
    // player can be lured across it) — only wander/normal pathing routes
    // around it (WalkabilityGrid tags the cell, LocalPathfinder gates on its
    // avoidHazards flag).
    private readonly PathBlockerGrid _hazardCells = new();

    // Reverse of EntitySimState.RuntimeNode: which persistent state a live node
    // was materialized from. Kept so a runtime component can permanently
    // destroy the entity it belongs to (see DestroyEntity) without every prop
    // script having to carry its own sim-state back-reference. Entries are
    // added wherever RuntimeNode is set and dropped on the same TreeExiting.
    private readonly Dictionary<Node3D, EntitySimState> _entityStates = new();

    private bool _editorMode;

    public void UpdateEntityLoading(Vector3 center)
    {
        Vector3I currentCoord = WorldToChunkCoord(center);
        if (currentCoord == _lastEntityChunkCoord)
        {
            return;
        }
        _lastEntityChunkCoord = currentCoord;

        RebuildDesiredEntityChunks(currentCoord);
        SyncEntitiesToDesired();
    }

    // The editor runs a player-less Sim, so neither of the two places that
    // normally prime entity streaming ever fires: SetPlayer (which seeds
    // _desiredEntityChunks) and the end of a settle (which leaves the initial
    // narrow radius). Prime both here.
    //
    // UpdateEntityLoading can't do it — Initialize already stored the spawn
    // chunk in _lastEntityChunkCoord, so the editor's first call sees an
    // unchanged coord and early-returns. _desiredEntityChunks then stays empty,
    // OnChunkLoaded rejects every chunk, and no entity ever spawns.
    public void EnableEditorMode(Vector3 center)
    {
        _editorMode = true;
        _useInitialEntityRadius = false;
        Vector3I coord = WorldToChunkCoord(center);
        _lastEntityChunkCoord = coord;
        RebuildDesiredEntityChunks(coord);
        SyncEntitiesToDesired();
    }

    private void RebuildDesiredEntityChunks(Vector3I center)
    {
        int radius = _useInitialEntityRadius ? INITIAL_ENTITY_LOAD_RADIUS : ENTITY_LOAD_RADIUS;
        int radiusSq = _useInitialEntityRadius ? INITIAL_ENTITY_LOAD_RADIUS_SQ : ENTITY_LOAD_RADIUS_SQ;
        _desiredEntityChunks.Clear();
        for (int x = -radius; x <= radius; x++)
        {
            for (int y = -radius; y <= radius; y++)
            {
                for (int z = -radius; z <= radius; z++)
                {
                    if (x * x + y * y + z * z > radiusSq)
                    {
                        continue;
                    }
                    _desiredEntityChunks.Add(center + new Vector3I(x, y, z));
                }
            }
        }
    }

    // True from BeginSettle until the inner entity sphere around the party has
    // fully spawned. Every black screen that hides a world change (the loading
    // screen, a wake's fade) holds opaque while this is set.
    public bool IsSettling { get; private set; }
    private ulong _settleStartMs;

    // Bring the world around the controlled member to a revealable state behind
    // an opaque screen: build the collision sphere there now, narrow entity
    // streaming to INITIAL_ENTITY_LOAD_RADIUS and drain it at `entitySpawnBurst`
    // per frame. _Process ends the settle once that drains, restoring the
    // in-game budget and widening to the full radius, whose outer shell then
    // streams in at the normal rate behind the fade-in. Call after the party has
    // been placed and anything that re-streams entities (ResetSpawns) has run.
    public void BeginSettle(int entitySpawnBurst)
    {
        if (_player == null)
        {
            return;
        }
        Vector3 pos = _player.GlobalPosition;
        _settleStartMs = Time.GetTicksMsec();
        _chunkManager.FillSphereNow(pos);
        IsSettling = true;
        _maxEntitiesPerFrame = entitySpawnBurst;
        _useInitialEntityRadius = true;
        Vector3I center = WorldToChunkCoord(pos);
        _lastEntityChunkCoord = center;
        RebuildDesiredEntityChunks(center);
        SyncEntitiesToDesired();
    }

    private void TickSettle()
    {
        if (!IsSettling || !AreEntitySpawnsDrained())
        {
            return;
        }
        IsSettling = false;
        GD.Print($"[Settle] World settled at {_player.GlobalPosition}: {Time.GetTicksMsec() - _settleStartMs}ms");
        _maxEntitiesPerFrame = DEFAULT_MAX_ENTITIES_PER_FRAME;
        _useInitialEntityRadius = false;
        RebuildDesiredEntityChunks(WorldToChunkCoord(_player.GlobalPosition));
        SyncEntitiesToDesired();
    }

    private void SyncEntitiesToDesired()
    {
        // Despawn entities in chunks that left range
        UnloadEntitiesOutsideSet(_desiredEntityChunks, _activeEntities);

        // Spawn entities in chunks that are in range and already have their mesh loaded.
        // Chunks whose mesh hasn't loaded yet will get picked up by OnChunkLoaded.
        foreach (Vector3I coord in _desiredEntityChunks)
        {
            if (_activeEntities.ContainsKey(coord))
            {
                continue;
            }
            if (!_chunkManager.IsChunkLoaded(coord))
            {
                continue;
            }
            LoadEntitiesForChunk(coord);
        }
    }

    private void OnChunkLoaded(Vector3I coord)
    {
        if (!_editorMode && _player == null)
        {
            return;
        }
        if (!_desiredEntityChunks.Contains(coord))
        {
            return;
        }
        if (_activeEntities.ContainsKey(coord))
        {
            return;
        }
        LoadEntitiesForChunk(coord);
    }

    private void OnChunkUnloaded(Vector3I coord)
    {
        UnloadChunk(coord, allowStrays: true);
    }

    // `allowStrays` is the streaming unload only: a rest or the scene editor
    // re-streams a chunk on purpose and wants every node gone.
    private void UnloadChunk(Vector3I coord, bool allowStrays)
    {
        // Drop any pending-spawn bookkeeping first so DrainSpawnQueue's
        // _activeEntities-presence check skips any of this chunk's still-in-
        // queue entities.
        _spawningRemaining.Remove(coord);
        if (!_activeEntities.TryGetValue(coord, out List<Node3D> entities))
        {
            return;
        }
        DespawnChunkEntities(coord, entities, allowStrays);
        _activeEntities.Remove(coord);
    }

    // Frees every entity node in an unloading chunk. The persistent companion is
    // never filed in _activeEntities (it lives outside chunk streaming — see
    // SpawnPersistentEntities / PromoteMobToPersistent), so it normally
    // isn't here at all; the skip is belt-and-suspenders against a stray filing
    // so chunk eviction can never destroy the pet. Shared by both despawn paths:
    // the entity-radius shrink (UnloadEntitiesOutsideSet) and the chunk-mesh
    // unload (OnChunkUnloaded).
    //
    // A live mob that has been dragged out of its home chunk and is still in a
    // warm encounter becomes a stray instead of vanishing in front of the
    // player (see _strayMobs).
    private void DespawnChunkEntities(Vector3I coord, List<Node3D> nodes, bool allowStrays)
    {
        foreach (Node3D node in nodes)
        {
            if (node is Mob mob)
            {
                if (mob == _companion)
                {
                    continue;
                }
                if (allowStrays && ShouldStray(mob, coord))
                {
                    _strayMobs.Add(mob);
                    continue;
                }
            }
            node.QueueFree();
        }
    }

    private bool ShouldStray(Mob mob, Vector3I homeChunk)
    {
        if (_player == null || _editorMode || !mob.alive || mob.IsHidden || mob.IsQueuedForDeletion())
        {
            return false;
        }
        Vector3I standing = WorldToChunkCoord(mob.GlobalPosition);
        if (standing == homeChunk || !_desiredEntityChunks.Contains(standing))
        {
            return false;
        }
        float distance = _worldState.SimData?.spawnCleanupDistance ?? 50f;
        return !mob.IsEncounterCold(_player.GlobalPosition, distance);
    }

    // Frees every stray now, without sending it home — a rest resets the states
    // itself (ResetSpawns).
    private void FreeStrayMobs()
    {
        foreach (Mob mob in _strayMobs)
        {
            if (GodotObject.IsInstanceValid(mob))
            {
                mob.QueueFree();
            }
        }
        _strayMobs.Clear();
    }

    // Accumulates delta and records the player's position into the companion
    // breadcrumb trail once per CompanionRescueSampleSeconds. Driven from
    // Sim.Tick (so it freezes while paused). The trail is capped at
    // CompanionRescueHistoryCount, dropping the oldest crumb past the cap.
    // TickCompanionLeash relocates a stranded following pet onto the oldest crumb.
    public void TickCompanionRescueHistory(float delta)
    {
        if (_player == null)
        {
            return;
        }
        SimData simData = _worldState?.SimData;
        float interval = simData?.companionRescueSampleSeconds ?? 1f;
        _companionHistoryAccumulator += delta;
        if (_companionHistoryAccumulator < interval)
        {
            return;
        }
        _companionHistoryAccumulator = 0f;
        _playerPositionHistory.Add(_player.GlobalPosition);
        int cap = Mathf.Max(1, simData?.companionRescueHistoryCount ?? 16);
        while (_playerPositionHistory.Count > cap)
        {
            _playerPositionHistory.RemoveAt(0);
        }
    }

    // Per-frame leash that keeps the persistent companion inside the loaded
    // world. The pet is never destroyed (it's not chunk-owned), but if the player
    // outruns it the pet can end up in a chunk whose collision has unloaded (the
    // entity radius is smaller than the chunk-mesh radius, so this only happens
    // once it's beyond the mesh radius) and fall through the world. When the pet
    // is off any resident chunk, snap it onto the oldest off-screen breadcrumb so
    // it re-appears behind the player and resumes following. This applies whether
    // following or on "stay" — a stay pet only ends up here once the player has
    // abandoned it well past the loaded region, at which point catching up beats
    // falling out of the world (refining stay-abandonment is a separate design).
    public void TickCompanionLeash(float delta)
    {
        if (_companion == null || _player == null)
        {
            return;
        }
        Vector3I chunk = WorldToChunkCoord(_companion.GlobalPosition);
        bool resident = _activeEntities.ContainsKey(chunk) && _chunkManager.IsChunkLoaded(chunk);

        // Distance backstop: a FOLLOWING pet (a stay-commanded one is meant to
        // hang back, so it's excluded — it only gets the residency rescue
        // below) that's been beyond CompanionRescueMaxDistance for the grace
        // window gets snapped forward even while still resident. Catches a dog
        // that fell behind or wedged on geometry before it reaches the world
        // edge. Grace debounces a brief lag (rounding a corner, a short stall).
        bool farTriggered = false;
        if (!_companion.StayCommanded)
        {
            SimData simData = _worldState?.SimData;
            float maxDist = simData?.companionRescueMaxDistance ?? 30f;
            Vector3 gap = _companion.GlobalPosition - _player.GlobalPosition;
            gap.Y = 0f;
            if (gap.LengthSquared() > maxDist * maxDist)
            {
                _companionFarSeconds += delta;
                farTriggered = _companionFarSeconds >= (simData?.companionRescueMaxDistanceGraceSeconds ?? 1.5f);
            }
            else
            {
                _companionFarSeconds = 0f;
            }
        }
        else
        {
            _companionFarSeconds = 0f;
        }

        if (resident && !farTriggered)
        {
            return;
        }
        string reason = !resident ? "non-resident" : "too-far";
        if (TryFindCompanionRescuePosition(chunk, out Vector3 target))
        {
            _companionFarSeconds = 0f;
            if (CVars.debugCompanion.Value)
            {
                float dist = _companion.GlobalPosition.DistanceTo(_player.GlobalPosition);
                GD.Print($"[companion] leash RESCUE ({reason}): pet at chunk {chunk} (dist {dist:F1}m) -> teleport to {target} (crumbs={_playerPositionHistory.Count})");
            }
            _companion.Teleport(target, fadeIn: true);
        }
        else if (CVars.debugCompanion.Value)
        {
            float dist = _companion.GlobalPosition.DistanceTo(_player.GlobalPosition);
            GD.Print($"[companion] leash STRANDED ({reason}): pet at chunk {chunk} (dist {dist:F1}m) but NO valid rescue crumb found (crumbs={_playerPositionHistory.Count}) — pet stays put");
        }
    }

    // Picks the relocation target for a stranded/lost following companion.
    // First choice: the YOUNGEST (most recent) usable crumb that is currently
    // OFF-SCREEN — closest to the player we can put the dog without it popping
    // in within view, so a pet the player outran reappears just behind the
    // camera and trots back into frame on its own. Falls back to the OLDEST
    // usable crumb when none is off-screen (e.g. the player spun around so the
    // whole recent trail is in view), then to the player's own position. A
    // "usable" crumb sits in a chunk that's loaded, active, and desired — and
    // not the avoided chunk. The fade-in on Teleport covers the fallback cases
    // where the chosen point is unavoidably on-screen.
    private bool TryFindCompanionRescuePosition(Vector3I avoidChunk, out Vector3 position)
    {
        Vector3 playerPos = _player?.GlobalPosition ?? Vector3.Zero;

        // Newest -> oldest: first usable crumb that's off the screen.
        for (int i = _playerPositionHistory.Count - 1; i >= 0; i--)
        {
            Vector3 candidate = _playerPositionHistory[i];
            if (!IsCrumbUsable(candidate, avoidChunk) || !IsOffScreen16x9(candidate))
            {
                continue;
            }
            position = candidate;
            return true;
        }

        // Fallback: oldest usable crumb (furthest behind, most likely off-screen).
        for (int i = 0; i < _playerPositionHistory.Count; i++)
        {
            Vector3 candidate = _playerPositionHistory[i];
            if (!IsCrumbUsable(candidate, avoidChunk))
            {
                continue;
            }
            position = candidate;
            return true;
        }

        if (_player != null)
        {
            Vector3I chunk = WorldToChunkCoord(playerPos);
            if (chunk != avoidChunk && _activeEntities.ContainsKey(chunk))
            {
                position = playerPos;
                return true;
            }
        }
        position = default;
        return false;
    }

    // Whether the entities of the chunk holding `position` are streamed in, so one can
    // be added there at runtime.
    public bool AreEntitiesResidentAt(Vector3 position) => _activeEntities.ContainsKey(WorldToChunkCoord(position));

    // A crumb is usable as a rescue target when its chunk is loaded, active, and
    // currently desired — and isn't the chunk the pet is being rescued out of.
    private bool IsCrumbUsable(Vector3 candidate, Vector3I avoidChunk)
    {
        Vector3I chunk = WorldToChunkCoord(candidate);
        if (chunk == avoidChunk || !_desiredEntityChunks.Contains(chunk))
        {
            return false;
        }
        return _activeEntities.ContainsKey(chunk) && _chunkManager.IsChunkLoaded(chunk);
    }

    // Aspect ratio the on-screen test is fixed to, so the rescue's "off-screen"
    // choice plays identically on any window (ultrawide, 4:3, …) rather than
    // tracking the actual viewport.
    private const float RescueViewAspect = 16f / 9f;

    // True if a world point is outside a fixed 16:9 view of the main camera.
    // The camera keeps a constant vertical extent (Godot's default KeepHeight),
    // so we take that as the frame height and derive width = height * 16/9
    // instead of using the real viewport aspect — making the result resolution-
    // independent. Tested ~1m up (≈ the dog's body center) so a point at the
    // bottom edge of frame still reads on-screen. No camera (headless) → off.
    private static bool IsOffScreen16x9(Vector3 worldPos)
    {
        GameCamera cam = GameCamera.Current;
        if (cam == null)
        {
            return true;
        }
        // Camera-local space: camera looks down -Z, so a point in front of it
        // has depth = -local.Z > 0; local.X is right, local.Y is up.
        Vector3 local = cam.GlobalTransform.AffineInverse() * (worldPos + Vector3.Up);
        float depth = -local.Z;
        if (depth <= cam.Near || depth >= cam.Far)
        {
            return true;
        }
        float halfH = cam.Projection == Camera3D.ProjectionType.Orthogonal
            ? cam.Size * 0.5f
            : Mathf.Tan(Mathf.DegToRad(cam.Fov) * 0.5f) * depth;
        float halfW = halfH * RescueViewAspect;
        return Mathf.Abs(local.X) > halfW || Mathf.Abs(local.Y) > halfH;
    }

    // True once every entity-eligible chunk around the player has finished
    // streaming its entities out of _spawnQueue. A settle fills the whole mesh
    // sphere (NEARBY_RADIUS) synchronously first, so every chunk inside the
    // active entity radius already has its mesh and has been enqueued — this
    // cannot read true early for a chunk that simply hasn't loaded yet.
    private bool AreEntitySpawnsDrained()
    {
        return _spawnQueue.Count == 0 && _spawningRemaining.Count == 0;
    }

    // Drives the loading screen's entity-spawn phase progress bar. Sampled
    // once after SetPlayer (peak) and each frame during the drain (current);
    // (peak - current) / peak is the fraction complete.
    public int PendingEntitySpawnCount => _spawnQueue.Count;

    public void UnloadChunkEntities(Vector3I coord)
    {
        UnloadChunk(coord, allowStrays: false);
    }

    public void LoadChunkEntities(Vector3I coord)
    {
        if (!_chunkManager.IsChunkLoaded(coord))
        {
            return;
        }
        if (_activeEntities.ContainsKey(coord))
        {
            return;
        }
        LoadEntitiesForChunk(coord);
    }

    private void LoadEntitiesForChunk(Vector3I coord)
    {
        using var _prof = Profiler.Sample("Sim.LoadChunkEntities");
        // Register the chunk in _activeEntities immediately, even though
        // entities will trickle in over the next several frames via
        // DrainSpawnQueue. Keeps OnChunkLoaded / SyncEntitiesToDesired
        // idempotent — second call for the same coord sees the entry and
        // skips. Consumers that walk _activeEntities (GetEntities<T>,
        // RemoveEntity) see entities as they appear; only difference is
        // that onChunkEntitiesLoaded (minimap stamp) fires when the queue
        // finishes the chunk, not at enqueue time.
        var entities = new List<Node3D>();
        _activeEntities[coord] = entities;
        RollChunkWildlife(coord);
        List<EntitySimState> states = _worldState.GetEntities(coord);
        if (states == null || states.Count == 0)
        {
            long emptyStart = SpawnCostProfile.Stamp();
            onChunkEntitiesLoaded?.Invoke(coord);
            SpawnCostProfile.RecordOther("onChunkEntitiesLoaded(empty)", emptyStart);
            return;
        }
        _spawningRemaining[coord] = states.Count;
        foreach (EntitySimState state in states)
        {
            _spawnQueue.Enqueue(new PendingSpawn(coord, state));
        }
    }

    private void DrainSpawnQueue()
    {
        using var _prof = Profiler.Sample("Sim.DrainSpawnQueue");
        int spawned = 0;
        int budget = _maxEntitiesPerFrame;
        while (spawned < budget && _spawnQueue.Count > 0)
        {
            PendingSpawn pending = _spawnQueue.Dequeue();
            // Chunk could have been unloaded between enqueue and now; drop
            // the entity silently. _activeEntities is the single source of
            // truth for "is this chunk still alive."
            if (!_activeEntities.TryGetValue(pending.ChunkCoord, out List<Node3D> entities))
            {
                _spawningRemaining.Remove(pending.ChunkCoord);
                continue;
            }
            long createStart = SpawnCostProfile.Stamp();
            // The home chunk came back while its stray was still out: take the
            // live node back rather than materializing a second one.
            Node3D entity = AdoptStray(pending.State, entities) ? null : pending.State.CreateEntity(this);
            long registerStart = SpawnCostProfile.Stamp();
            if (entity != null)
            {
                // Per-type spawn counter — surfaces under engine monitors so
                // a hitch dump shows e.g. "spawn.Mob 8" right at the boundary.
                Profiler.IncrementCounter("spawn." + entity.GetType().Name);
                RegisterEntity(entity, entities, pending.State);
            }
            long spawnEnd = SpawnCostProfile.Stamp();
            SpawnCostProfile.Record(entity == null ? "<null>" : entity.GetType().Name, createStart, registerStart, spawnEnd);
            spawned++;
            // Decrement chunk's pending count; fire onChunkEntitiesLoaded on
            // the last entity so the minimap stamp pass sees the full set.
            if (_spawningRemaining.TryGetValue(pending.ChunkCoord, out int remaining))
            {
                remaining--;
                if (remaining <= 0)
                {
                    _spawningRemaining.Remove(pending.ChunkCoord);
                    long loadedStart = SpawnCostProfile.Stamp();
                    onChunkEntitiesLoaded?.Invoke(pending.ChunkCoord);
                    SpawnCostProfile.RecordOther("onChunkEntitiesLoaded", loadedStart);
                }
                else
                {
                    _spawningRemaining[pending.ChunkCoord] = remaining;
                }
            }
        }
    }

    private bool AdoptStray(EntitySimState state, List<Node3D> homeEntities)
    {
        if (state.RuntimeNode is not Mob mob || !_strayMobs.Remove(mob))
        {
            return false;
        }
        if (!GodotObject.IsInstanceValid(mob) || mob.IsQueuedForDeletion())
        {
            return false;
        }
        homeEntities.Add(mob);
        return true;
    }

    private void RegisterEntity(Node3D entity, List<Node3D> entities, EntitySimState state = null)
    {
        // First: binding frees whichever of the intact / rubble branches the
        // state doesn't show, so OnSpawned and the path blockers below see the
        // entity in its final shape (a broken crystal never lights its lamp).
        if (entity is IBreakableEntity breakableEntity && state is IBreakableSimState breakable)
        {
            breakable.Break.ResolveDeadline(WorldClockDays);
            breakableEntity.Destructible?.Bind(breakable);
        }
        if (entity is IWorldEntity worldEntity)
        {
            worldEntity.OnSpawned(this);
        }
        if (state != null)
        {
            state.RuntimeNode = entity;
            _entityStates[entity] = state;
            if (entity is IDiscoverableHost discoverableHost)
            {
                discoverableHost.Discoverable?.Bind(state);
            }
            // Clear the back-reference whenever the node leaves the tree
            // (chunk eviction, day/night despawn, mob death). RefreshTimeOfDayEntities
            // uses RuntimeNode to detect which states currently have a live
            // node — without this, a freed but still-referenced node would
            // make the state look "already spawned" forever.
            entity.TreeExiting += () =>
            {
                _entityStates.Remove(entity);
                if (state.RuntimeNode == entity)
                {
                    state.RuntimeNode = null;
                }
            };
        }
        if (state != null)
        {
            // Refcounted: each blocker entity adds 1 to every cell it
            // occupies, and removes 1 on TreeExiting. Overlapping props (a
            // chest tucked next to a tree, two adjacent trees sharing a cell)
            // keep the cell blocked until the last owner leaves.
            List<Vector3I> blockerCells = new();
            state.GetPathBlockerCells(entity, blockerCells);
            if (blockerCells.Count > 0)
            {
                for (int i = 0; i < blockerCells.Count; i++)
                {
                    AddPathBlocker(blockerCells[i]);
                }
                // Capture so removal is automatic regardless of why the node
                // leaves the tree (chunk eviction, editor delete, scene
                // teardown). World outlives its child entities, so the
                // closure's implicit `this` is safe.
                entity.TreeExiting += () =>
                {
                    for (int i = 0; i < blockerCells.Count; i++)
                    {
                        RemovePathBlocker(blockerCells[i]);
                    }
                };
            }

            // Hazard danger zone — refcounted the same way as blocker cells,
            // but into the separate hazard grid (walkable, only wander/normal
            // pathing avoids it). Authored radius lives on the sim state.
            if (state.HazardRadius > 0f)
            {
                List<Vector3I> hazardCells = new();
                PathBlockerRasterizer.RasterizeDisc(state.WorldPosition, state.HazardRadius, hazardCells);
                if (hazardCells.Count > 0)
                {
                    for (int i = 0; i < hazardCells.Count; i++)
                    {
                        AddHazard(hazardCells[i]);
                    }
                    entity.TreeExiting += () =>
                    {
                        for (int i = 0; i < hazardCells.Count; i++)
                        {
                            RemoveHazard(hazardCells[i]);
                        }
                    };
                }
            }
        }
        entities.Add(entity);
    }

    // Single iteration primitive for "all loaded entities of type T". Call sites
    // should use this rather than walking _activeEntities directly, so a future
    // typed cache (e.g. List<Mob>) can be swapped in here without touching them.
    public IEnumerable<T> GetEntities<T>() where T : Node3D
    {
        foreach (List<Node3D> entities in _activeEntities.Values)
        {
            foreach (Node3D entity in entities)
            {
                if (entity is T t)
                {
                    yield return t;
                }
            }
        }
        // Persistent entities (the companion) aren't in _activeEntities but must
        // still surface to perception, threat scans, and any all-mobs query.
        foreach (Node3D entity in _persistentEntityNodes)
        {
            if (entity is T t)
            {
                yield return t;
            }
        }
        foreach (Mob mob in _strayMobs)
        {
            if (mob is T t && GodotObject.IsInstanceValid(mob))
            {
                yield return t;
            }
        }
    }

    // True when a dangerous hostile would make interacting at `anchor` unsafe:
    // within `radius` of it AND either in an engaged posture (coming for the
    // player, even behind cover — see Mob.IsEngaging) or both seen by the player
    // and with a clear line of sight to the spot. The LOS leg is symmetric about
    // the object — measured mob->anchor, so it doesn't matter which side of the
    // object the player stands. Drives NoDangerRequirement. `isWarded`
    // optionally excludes mobs the interactive repels (a lit campfire's feared
    // slimes) so those never block it. Cheap enough to call at action-press time.
    // Returns the first mob that makes the spot unsafe (null = safe); `engaging`
    // says which clause it tripped, for the rejection log.
    public Mob FindDanger(Vector3 anchor, float radius, out bool engaging, Func<Mob, bool> isWarded = null,
        Godot.Collections.Array<Rid> losExclude = null)
    {
        engaging = false;
        float radiusSq = radius * radius;
        foreach (Mob mob in GetEntities<Mob>())
        {
            if (!mob.IsDangerousHostile)
            {
                continue;
            }
            if (isWarded != null && isWarded(mob))
            {
                continue;
            }
            // A mob actively hunting the player is danger at ANY range — it will
            // close, dive, or shoot (a drake attacks from altitude/distance).
            if (mob.IsEngaging)
            {
                engaging = true;
                return mob;
            }
            // A merely-present hostile counts only when the player can see it, it's
            // near, AND it has a clear line to the spot — an unseen, unengaged mob
            // is no danger. Horizontal distance so a flier's altitude doesn't push
            // it out of range while it hovers right over the spot.
            if (!mob.playerCanSee)
            {
                continue;
            }
            Vector3 toMob = mob.GlobalPosition - anchor;
            toMob.Y = 0f;
            if (toMob.LengthSquared() <= radiusSq && HasLineOfSight(mob.GlobalPosition, anchor, losExclude))
            {
                return mob;
            }
        }
        return null;
    }

    // Clear-line test for the danger gate against solid geometry (terrain, walls,
    // props). `exclude` drops colliders that must not count as blockers — chiefly
    // the interactive being checked, which is itself a body: a ray to its origin
    // would otherwise hit its OWN collider and read as blocked. Reaching the object
    // (its collider excluded, so no hit) is a clear line — "hitting the object
    // itself means I can see the object" — while a real wall in between still
    // blocks. Endpoints lifted off the surface so the ray doesn't graze the floor
    // voxel under either party.
    private const float DangerLosRayHeight = 1f;
    private bool HasLineOfSight(Vector3 from, Vector3 to, Godot.Collections.Array<Rid> exclude = null)
    {
        World3D world = GetWorld3D();
        if (world == null)
        {
            return true;
        }
        Vector3 a = from + Vector3.Up * DangerLosRayHeight;
        Vector3 b = to + Vector3.Up * DangerLosRayHeight;
        using var query = PhysicsRayQueryParameters3D.Create(a, b, (uint)ECollisionLayer.Solid);
        query.CollideWithAreas = false;
        query.CollideWithBodies = true;
        if (exclude != null)
        {
            query.Exclude = exclude;
        }
        Godot.Collections.Dictionary hit = world.DirectSpaceState.IntersectRay(query);
        return hit.Count == 0;
    }

    private float _dangerDebugAccumulator;
    private const float DangerDebugIntervalSeconds = 0.5f;
    // Radius (m) the debug scan considers "near" the player when deciding which
    // mobs to report. Diagnostics only — the real gate uses each requirement's
    // authored radius around its interactive.
    private const float DangerDebugRadius = 40f;

    // debug_danger: every half-second, dump each dangerous hostile within the
    // debug radius of the player with the exact factors the danger scan reads —
    // distance, behavior, composed flags, IsEngaging, and clear-line-to-player —
    // so a stuck "Danger Nearby" can be pinned to a specific mob and the clause
    // (engaging vs in-sight) holding it.
    private void DebugDangerScan(double delta)
    {
        if (!CVars.debugDanger.Value)
        {
            return;
        }
        _dangerDebugAccumulator += (float)delta;
        if (_dangerDebugAccumulator < DangerDebugIntervalSeconds)
        {
            return;
        }
        _dangerDebugAccumulator = 0f;

        Player p = _player;
        if (p == null)
        {
            return;
        }
        Vector3 anchor = p.GlobalPosition;
        int count = 0;
        foreach (Mob mob in GetEntities<Mob>())
        {
            if (!mob.IsDangerousHostile)
            {
                continue;
            }
            float dist = mob.GlobalPosition.DistanceTo(anchor);
            if (dist > DangerDebugRadius)
            {
                continue;
            }
            bool engaging = mob.IsEngaging;
            bool los = HasLineOfSight(mob.GlobalPosition, anchor);
            count++;
            GD.Print($"[danger] {mob.mobData?.displayName} dist={dist:F1} behavior={mob.CurrentBehaviorName} " +
                $"flags={mob.CurrentBehaviorFlags} engaging={engaging} losToPlayer={los} playerSeesMob={mob.playerCanSee}");
        }
        if (count == 0)
        {
            GD.Print($"[danger] no dangerous hostiles within {DangerDebugRadius:F0}m");
        }
    }

    // Emit a discrete noise impulse at `position`, attributed to `source` — the
    // actor that made the noise. Distinct from the continuous movement-noise
    // hearing each mob samples per perception tick: this is the one-shot "loud
    // event" channel for weapon impacts, breaking objects, barks, and the like.
    // `decibels` scales each listener's audible radius exactly as movement
    // decibels do (audible distance = decibels * hearingRange, wind/fog
    // adjusted); the bump falls off with distance via the listener's authored
    // hearing curve. `audience` selects who reacts: Mobs raise their perception
    // of the source (alert enemies), Player raises its awareness of the source
    // mob (a barking dog draws the eye without tipping off enemies). A null
    // `source` is a no-op — no actor to attribute the noise to.
    public void CreateNoiseEvent(Vector3 position, float decibels, Node3D source = null,
        ENoiseAudience audience = ENoiseAudience.Mobs)
    {
        // The player's Noise stat scales every sound it makes, not just footsteps
        // (Player.CurrentDecibels) — so muffled or invisible also means quiet here.
        if (source is Player noisyPlayer)
        {
            decibels *= noisyPlayer.ComposeStat(EStat.Noise);
        }
        if (decibels <= 0f || source == null)
        {
            return;
        }
        if ((audience & ENoiseAudience.Mobs) != 0)
        {
            foreach (Mob mob in GetEntities<Mob>())
            {
                mob.HearNoise(position, decibels, source);
            }
        }
        // Player branch: raise the player's awareness of the SOURCE mob itself —
        // the player-side mirror of Mob.HearNoise. Like all hearing it primes the
        // perception meter but never latches Detected/Discovered on its own (that
        // needs line of sight — see PlayerPerception.Tick).
        if ((audience & ENoiseAudience.Player) != 0 && source is Mob sourceMob && player != null)
        {
            PlayerData pd = player.data;
            if (pd != null && pd.hearingRange > 0f && sourceMob.SimState != null)
            {
                float maxAudibleDistance = decibels * pd.hearingRange
                    * PlayerPerception.HearingRangeMultiplier(this, player.GlobalPosition);
                float distSq = (player.GlobalPosition - position).LengthSquared();
                if (maxAudibleDistance > 0f && distSq < maxAudibleDistance * maxAudibleDistance)
                {
                    float falloff = Mathf.Pow(1f - Mathf.Sqrt(distSq) / maxAudibleDistance, pd.hearingRangePower);
                    sourceMob.SimState.PlayerPerception = Mathf.Clamp(
                        sourceMob.SimState.PlayerPerception + falloff * pd.hearingStrength, 0f, 1f);
                }
            }
        }
    }

    // Spawns the live nodes for all persistent (non-chunked) entity states once,
    // outside the chunk-streaming queue. Called from SetPlayer after the initial
    // chunk-mesh sphere is ready (so the companion's spawn chunk has collision)
    // and before the loading fade, so the pet is present on reveal rather than
    // popping in. Idempotent: skips a state whose node is already live.
    public void SpawnPersistentEntities()
    {
        if (_worldState == null)
        {
            return;
        }
        foreach (EntitySimState state in _worldState.PersistentEntities)
        {
            if (state.RuntimeNode != null)
            {
                continue;
            }
            Node3D entity = state.CreateEntity(this);
            if (entity != null)
            {
                RegisterPersistentEntity(entity, state);
            }
        }
    }

    // RegisterEntity's analog for a persistent (non-chunked) entity: runs the
    // OnSpawned hook and the RuntimeNode back-reference bookkeeping, but files the
    // node in _persistentEntityNodes instead of a per-chunk _activeEntities list,
    // so chunk eviction never frees it. Persistent entities are mobs (the
    // companion), which contribute no path blockers, so that refcount path is
    // intentionally omitted.
    private void RegisterPersistentEntity(Node3D entity, EntitySimState state)
    {
        if (entity is IWorldEntity worldEntity)
        {
            worldEntity.OnSpawned(this);
        }
        if (state != null)
        {
            state.RuntimeNode = entity;
            _entityStates[entity] = state;
        }
        // Drop our tracking (and the RuntimeNode back-ref) whenever the node
        // leaves the tree — companion death, or world teardown — so GetEntities
        // never walks a freed object and a dead pet's state stops looking spawned.
        entity.TreeExiting += () =>
        {
            _persistentEntityNodes.Remove(entity);
            _entityStates.Remove(entity);
            if (state != null && state.RuntimeNode == entity)
            {
                state.RuntimeNode = null;
            }
        };
        _persistentEntityNodes.Add(entity);
    }

    // Runtime-taming migration: lift an already-live, chunk-streamed mob out of
    // chunk ownership and into the persistent store, so the chunk it spawned in
    // can evict without destroying the now-companion. Moves both the live node
    // (out of _activeEntities into _persistentEntityNodes) and its sim state
    // (WorldState.PromoteToPersistent). The node itself stays in the tree.
    public void PromoteMobToPersistent(Mob companion)
    {
        if (companion == null)
        {
            return;
        }
        RemoveEntity(companion);
        if (!_persistentEntityNodes.Contains(companion))
        {
            _persistentEntityNodes.Add(companion);
            // This node was spawned via the chunk path (RegisterEntity), which
            // added a RuntimeNode-clear TreeExiting but not a persistent-list
            // cleanup — attach one now so a later death doesn't leave a freed
            // reference for GetEntities to walk.
            companion.TreeExiting += () => _persistentEntityNodes.Remove(companion);
        }
        _worldState?.PromoteToPersistent(companion.SimState);
    }

    public void RemoveEntity(Node3D entity)
    {
        foreach (List<Node3D> entities in _activeEntities.Values)
        {
            if (entities.Remove(entity))
            {
                return;
            }
        }
        if (entity is Mob mob)
        {
            _strayMobs.Remove(mob);
        }
    }

    // Permanently destroy a spawned entity: drop the live node AND its
    // persistent sim state, so a chunk reload doesn't bring it back. The
    // generic counterpart to Mob.Despawn, for anything that dies without a
    // script of its own holding the state (see Destructible).
    //
    // `node` may be any descendant of the entity — a component sits below the
    // root — so this walks up to the node the entity bookkeeping actually
    // knows. Path-blocker and hazard cells, wind sources and the RuntimeNode
    // back-reference all release through the node's own TreeExiting, so
    // whatever the entity was blocking opens up for pathing as it frees.
    // Push every live node's lagging state into its EntitySimState (see
    // ISyncsSimState) — before a save reads WorldState.
    public void FlushLiveEntities()
    {
        foreach (Node3D node in _entityStates.Keys)
        {
            if (node is ISyncsSimState syncs && GodotObject.IsInstanceValid(node))
            {
                syncs.SyncToSimState();
            }
        }
    }

    public void DestroyEntity(Node3D node)
    {
        Node3D root = FindEntityRoot(node);
        if (root == null)
        {
            return;
        }
        RemoveEntity(root);
        _persistentEntityNodes.Remove(root);
        if (_entityStates.TryGetValue(root, out EntitySimState state))
        {
            _worldState?.RemoveEntity(state);
        }
        root.QueueFree();
    }

    // Re-materialize a live entity from its sim state after the state changed
    // under it: the old node goes, a fresh one takes its slot in the same chunk
    // list. How a Destructible turns to rubble — so what the player sees the
    // moment something breaks is exactly what a reload builds.
    public void RespawnEntity(Node3D node)
    {
        Node3D root = FindEntityRoot(node);
        if (root == null || !_entityStates.TryGetValue(root, out EntitySimState state))
        {
            return;
        }
        List<Node3D> owner = null;
        foreach (List<Node3D> entities in _activeEntities.Values)
        {
            if (entities.Remove(root))
            {
                owner = entities;
                break;
            }
        }
        root.QueueFree();
        if (owner == null)
        {
            return;
        }
        Node3D fresh = state.CreateEntity(this);
        if (fresh != null)
        {
            RegisterEntity(fresh, owner, state);
        }
    }

    // Switch every entity named `name` off (or back on), resident or not, and
    // tell a live node whose look depends on it. A disabled trigger fires
    // nothing; a disabled interactive cannot be used (IInteractive.CanUse).
    // The flag is the entity's own state, so it saves through the chunk content
    // diff like anything else. Returns how many entities have the name.
    public int SetEntityDisabled(string name, bool disabled)
    {
        int count = 0;
        foreach (EntitySimState state in _worldState.FindNamed(name))
        {
            count++;
            if (state.Disabled == disabled)
            {
                continue;
            }
            state.Disabled = disabled;
            (state.RuntimeNode as IShowsDisabled)?.SyncDisabled();
        }
        return count;
    }

    // Open or close a door in the SIM, resident or not: a door out of streaming
    // range has no node, and a world script opening the town gate while the
    // party sleeps across the map must still find it open. The doorway voxels
    // follow, then relight — lighting only, since a Barrier has no geometry
    // (Density.TypeDensity skips it) — and a live node swings to match.
    public void SetDoorOpen(DoorSimState door, bool open)
    {
        if (door == null || door.Active != open)
        {
            return;
        }
        door.Active = !open;
        var changed = new List<Vector3I>();
        EntityVoxelStamper.Apply(_worldState, door.ResolveStamp(_worldState), changed);
        if (changed.Count > 0)
        {
            OnVoxelsChanged(changed);
        }
        (door.RuntimeNode as Door)?.SyncFromState(animate: true);
        RaiseEntityEvent(door, open ? EEntityEvent.Open : EEntityEvent.Close);
    }

    // Smash a bomb wall open for good, resident or not (a world script may break
    // one the party is nowhere near). The cells clear to Air, then everything
    // derived from the rock that a world build would redo: light, the mantleable
    // lips the hole may have made, walkability, and the meshes and collision of
    // its chunks and their neighbours.
    public void BreakBombWall(BombWallSimState wall)
    {
        if (wall == null || wall.Broken)
        {
            return;
        }
        wall.Broken = true;
        var changed = new List<Vector3I>();
        EntityVoxelStamper.Apply(_worldState, wall.ResolveStamp(_worldState), changed);
        if (changed.Count > 0)
        {
            OnVoxelsChanged(changed);
            ClimbLedgeStamper.RestampRegion(_worldState, wall.Bounds());
            RemeshVoxels(changed);
        }
        // CreateEntity yields nothing for a broken wall, so this retires the node
        // and leaves the state filed — it is what re-clears the cells on load.
        // A node streaming never registered (spawn_bomb_wall's) is just freed.
        if (wall.RuntimeNode != null && IsInstanceValid(wall.RuntimeNode))
        {
            RespawnEntity(wall.RuntimeNode);
            wall.RuntimeNode.QueueFree();
        }
        RaiseEntityEvent(wall, EEntityEvent.Break);
    }

    // Runs `state`'s placement hooks for `on`, resident or not. The context's
    // player is the controlled one whoever caused it — a world script has no
    // actor — and there is no speaker (EntityHookCommands refuses commands
    // that need one).
    public void RaiseEntityEvent(EntitySimState state, EEntityEvent on)
    {
        if (state?.Hooks == null)
        {
            return;
        }
        state.Hooks.Raise(on, new ConversationContext
        {
            sim = this,
            player = _player,
        });
    }

    // Is this interactive switched off (SetEntityDisabled)? False for a node
    // not materialized from a sim state (an editor preview, a scene added
    // outside streaming), which has no flag to read.
    public bool IsEntityDisabled(Node3D node)
    {
        Node3D root = FindEntityRoot(node);
        return root != null && _entityStates.TryGetValue(root, out EntitySimState state) && state.Disabled;
    }

    // The placement name of the entity `node` belongs to, or null.
    public string EntityName(Node3D node)
    {
        Node3D root = FindEntityRoot(node);
        return root != null && _entityStates.TryGetValue(root, out EntitySimState state) ? state.Name : null;
    }

    // Nearest ancestor (starting at `node` itself) that was registered as a
    // spawned entity. Null when the node isn't part of one — an editor preview,
    // or a scene added outside the streaming path.
    private Node3D FindEntityRoot(Node3D node)
    {
        for (Node current = node; current != null; current = current.GetParent())
        {
            if (current is Node3D candidate && _entityStates.ContainsKey(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private void UnloadEntitiesOutsideSet(HashSet<Vector3I> desired, Dictionary<Vector3I, List<Node3D>> loaded)
    {
        var toRemove = new List<Vector3I>();
        foreach (Vector3I coord in loaded.Keys)
        {
            if (!desired.Contains(coord))
            {
                toRemove.Add(coord);
            }
        }
        foreach (Vector3I coord in toRemove)
        {
            DespawnChunkEntities(coord, loaded[coord], allowStrays: true);
            loaded.Remove(coord);
            // Pending-spawn bookkeeping shares the chunk-coord key; drop
            // it so DrainSpawnQueue ignores any queue entries still
            // pointing at this chunk.
            _spawningRemaining.Remove(coord);
        }
    }

    // Path-blocker grid forwards — refcounted per-cell, keyed by world voxel.
    // Navigation (WalkabilityGrid, NavigationGoals) queries IsPathBlocked;
    // RegisterEntity adds/removes as blocker entities spawn and leave the tree.
    public void AddPathBlocker(Vector3I cell)
    {
        if (_pathBlockers.Add(cell))
        {
            SharedWalkabilityCache.InvalidateColumn(cell.X, cell.Z);
        }
    }

    public void RemovePathBlocker(Vector3I cell)
    {
        if (_pathBlockers.Remove(cell))
        {
            SharedWalkabilityCache.InvalidateColumn(cell.X, cell.Z);
        }
    }

    public bool IsPathBlocked(int wx, int wy, int wz)
    {
        return _pathBlockers.IsBlocked(wx, wy, wz);
    }

    // Hazard grid forwards — refcounted per-cell, keyed by world voxel. Same
    // shape as the path-blocker forwards above, but a hazard cell stays
    // walkable; WalkabilityGrid.SampleColumn tags it CellFlags.Hazard and only
    // wander/normal pathfinding routes around it (attack pathing walks in).
    public void AddHazard(Vector3I cell)
    {
        if (_hazardCells.Add(cell))
        {
            SharedWalkabilityCache.InvalidateColumn(cell.X, cell.Z);
        }
    }

    public void RemoveHazard(Vector3I cell)
    {
        if (_hazardCells.Remove(cell))
        {
            SharedWalkabilityCache.InvalidateColumn(cell.X, cell.Z);
        }
    }

    public bool IsHazard(int wx, int wy, int wz)
    {
        return _hazardCells.IsBlocked(wx, wy, wz);
    }

    // Active safety-zone footprints as flat XZ discs (Y-independent, so one disc
    // covers undulating village ground without a per-voxel band). Registered by
    // SafetyZone nodes on activate, removed on deactivate / exit. WalkabilityGrid
    // tags cells inside them CellFlags.SafeZone; only a hostile mob's pathfinder
    // routes around them (MobNavigator.AvoidsSafeZones) so villagers, companions,
    // and the player's allies move through freely. Kept as a small list — a world
    // has only a handful of zones, so the per-cell scan during grid sampling is
    // cheap. Keyed by owner so a toggled/streamed zone removes exactly its disc.
    private readonly List<(Node owner, float x, float z, float radiusSq)> _safeZones = new();

    public void RegisterSafeZone(Node owner, Vector3 center, float radius)
    {
        if (owner == null || radius <= 0f)
        {
            return;
        }
        UnregisterSafeZone(owner);
        _safeZones.Add((owner, center.X, center.Z, radius * radius));
        SharedWalkabilityCache.InvalidateDisc(center.X, center.Z, radius);
    }

    public void UnregisterSafeZone(Node owner)
    {
        for (int i = _safeZones.Count - 1; i >= 0; i--)
        {
            if (_safeZones[i].owner == owner)
            {
                (_, float x, float z, float radiusSq) = _safeZones[i];
                _safeZones.RemoveAt(i);
                SharedWalkabilityCache.InvalidateDisc(x, z, Mathf.Sqrt(radiusSq));
            }
        }
    }

    public bool IsInSafeZone(float wx, float wz)
    {
        for (int i = 0; i < _safeZones.Count; i++)
        {
            (_, float x, float z, float radiusSq) = _safeZones[i];
            float dx = wx - x;
            float dz = wz - z;
            if (dx * dx + dz * dz <= radiusSq)
            {
                return true;
            }
        }
        return false;
    }
}
