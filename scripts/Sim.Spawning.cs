using System;
using System.Collections.Generic;
using Godot;

// Sim — spawn factories for transient, non-streamed entities created on
// demand by gameplay (loot drops, recovered arrows, player-dropped items,
// footprint decals). Distinct from the chunk-driven streaming in
// Sim.EntityStreaming.cs. See Sim.cs for the file split.
public partial class Sim
{
    public Loot SpawnLoot(Vector3 position, Vector3 impulse, ItemData item)
    {
        if (item == null)
        {
            return null;
        }
        var simState = new LootSimState(position, item);
        return FinishSpawnLoot(simState, position, impulse);
    }

    // Spawn loot from a pre-built ItemState — carries its stack count and any
    // permanent mods already composed onto its `statusEffects` controller (mob
    // loot that drops a modded item; see Mob.EjectLoot). The state IS the carried
    // item, so pickup deposits it as-is rather than synthesizing a fresh one.
    public Loot SpawnLoot(Vector3 position, Vector3 impulse, ItemState item, bool announce = true)
    {
        if (item?.data == null)
        {
            return null;
        }
        var simState = new LootSimState(position, item.data) { Item = item, PlaySpawnEffects = announce };
        return FinishSpawnLoot(simState, position, impulse);
    }

    // Shared tail for the SpawnLoot overloads: instantiate the Loot scene, place
    // it in the world entity bookkeeping, and register it. A `landing` makes the
    // pile arc there instead of taking `impulse`. Returns null if no loot scene
    // is configured.
    private Loot FinishSpawnLoot(LootSimState simState, Vector3 position, Vector3 impulse, Vector3? landing = null)
    {
        PackedScene scene = GameClient.Current?.lootScene;
        if (scene == null)
        {
            return null;
        }
        ComposeFairyBoons(simState);
        simState.Dropped = true;
        _worldState.AddEntity(simState);
        Loot loot = Loot.Create(this, simState, scene, impulse, landing);

        Vector3I coord = WorldToChunkCoord(position);
        if (!_activeEntities.TryGetValue(coord, out List<Node3D> entities))
        {
            entities = new List<Node3D>();
            _activeEntities[coord] = entities;
        }
        RegisterEntity(loot, entities, simState);

        return loot;
    }

    // Spawn a ForageSpawner's presented pickup (a mushroom). Unlike the SpawnLoot
    // overloads this is TRANSIENT — the sim state is NOT added to WorldState, so
    // the spawner remains the single persistent record and re-creates the pickup
    // on each stream-in while ripe (a persisted copy would double up on reload).
    // The pickup still rides the chunk's active-entity list so it's freed on
    // eviction; its ForageLootSimState re-arms the spawner's regrow deadline when
    // collected. Returns null if no loot scene is configured.
    public Loot SpawnForageLoot(ItemState template, Vector3 position, ForageSpawnerSimState owner)
    {
        PackedScene scene = GameClient.Current?.lootScene;
        if (template?.data == null || scene == null)
        {
            return null;
        }
        var simState = new ForageLootSimState(position, template.data, owner)
        {
            Item = template.Duplicate(),
        };
        Loot loot = Loot.Create(this, simState, scene, Vector3.Zero);

        Vector3I coord = WorldToChunkCoord(position);
        if (!_activeEntities.TryGetValue(coord, out List<Node3D> entities))
        {
            entities = new List<Node3D>();
            _activeEntities[coord] = entities;
        }
        RegisterEntity(loot, entities, simState);
        return loot;
    }

    // Compose the fairy corpse's candidate boons onto its carried ItemState so
    // one can be applied (and chosen by the player) on use. Lives in the shared
    // spawn tail so every drop path gets it — a mob kill (ItemDescriptor loot,
    // which already created the state), the bare-ItemData overload, and player
    // drops — since the boons live on the per-instance state, not the shared
    // ConsumableData. Eager-creates the state for the lazy (ItemData) path so
    // pickup deposits the composed stack rather than synthesizing a fresh one.
    // Idempotent: skips loot that isn't the fairy corpse or already has boons.
    private void ComposeFairyBoons(LootSimState simState)
    {
        SimData simData = SimData;
        if (simData == null || simState.Data != simData.fairyLoot || simData.fairyBoons.Count == 0)
        {
            return;
        }
        simState.Item ??= simData.fairyLoot.CreateState();
        ItemState state = simState.Item;
        if (state.possibleBoons.Count > 0)
        {
            return;
        }
        // Roll the corpse's fixed offering now: a random subset of the pool sized
        // to SimData.fairyBoonChoiceCount, chosen once at spawn so reopening the
        // pick screen shows the same choices rather than a fresh roll each time.
        var pool = new List<BoonData>();
        foreach (BoonData boon in simData.fairyBoons)
        {
            if (boon != null)
            {
                pool.Add(boon);
            }
        }
        // Partial Fisher-Yates: swap a random remaining entry to the front on each
        // pass and take it, until we've drawn fairyBoonChoiceCount (or the pool is
        // exhausted).
        int keep = Math.Min(simData.fairyBoonChoiceCount, pool.Count);
        for (int i = 0; i < keep; i++)
        {
            int j = i + (int)(GD.Randi() % (uint)(pool.Count - i));
            (pool[i], pool[j]) = (pool[j], pool[i]);
            state.possibleBoons.Add(pool[i]);
        }
    }

    // --- Loot ejection ---------------------------------------------------------
    // Every "loot pops out of something" — a chest, a dug spot, a mob's death or
    // handover, a smashed pot, a picked bush, a bare dig, a landed round, a death
    // sack — goes through here. Each piece ARCS to a landing cell chosen up front
    // (Loot.BeginArc), never a physics launch: a launch bounces, and a bounce
    // takes loot over a cliff edge or through a gap the player can't follow.
    // Physics owns the pile only once it has landed.

    // Scratch for one ejection's landing search; main thread only.
    private readonly WalkabilityGrid _landingGrid = new();
    private readonly List<Vector3> _landingCells = new();
    private readonly List<Vector3> _landingBag = new();
    private Vector3 _landingOrigin;

    public void EjectLoot(IEnumerable<ItemCount> items, Vector3 origin)
    {
        if (items == null)
        {
            return;
        }
        BeginEjection(origin);
        foreach (ItemCount entry in items)
        {
            if (entry?.descriptor?.item != null)
            {
                EjectPieces(entry.descriptor.CreateState, entry.count, announce: true);
            }
        }
    }

    // Eject items that already exist (a chest's contents), handing each state
    // over rather than re-creating it, so its per-instance state comes along. A
    // small stack scatters as single pieces split off it. The caller gives the
    // states up: they are the loot now. `announce` false skips each pile's spawn
    // puff + chime, for a source that plays its own cue (searching a body).
    public void EjectLoot(IReadOnlyList<ItemState> items, Vector3 origin, bool announce = true)
    {
        if (items == null)
        {
            return;
        }
        BeginEjection(origin);
        int splitMax = SimData?.lootEjectSplitMaxCount ?? 0;
        for (int i = 0; i < items.Count; i++)
        {
            ItemState stack = items[i];
            int count = stack?.stackCount ?? 0;
            if (stack?.data == null || count <= 0)
            {
                continue;
            }
            if (count <= splitMax)
            {
                for (int k = 1; k < count; k++)
                {
                    EjectPiece(stack.SplitOff(1), announce);
                }
            }
            EjectPiece(stack, announce);
        }
    }

    public void EjectLoot(ItemDescriptor descriptor, int count, Vector3 origin)
    {
        if (descriptor?.item != null)
        {
            BeginEjection(origin);
            EjectPieces(descriptor.CreateState, count, announce: true);
        }
    }

    public void EjectLoot(ItemData item, int count, Vector3 origin, bool announce = true)
    {
        if (item != null)
        {
            BeginEjection(origin);
            EjectPieces(item.CreateState, count, announce);
        }
    }

    // A small stack (SimData.lootEjectSplitMaxCount) scatters as single pickups,
    // each a fresh state from `createState` so every piece carries the
    // descriptor's mods. Lands on the cells BeginEjection found.
    private void EjectPieces(Func<ItemState> createState, int count, bool announce)
    {
        if (count <= 0)
        {
            return;
        }
        if (count <= (SimData?.lootEjectSplitMaxCount ?? 0))
        {
            for (int i = 0; i < count; i++)
            {
                EjectPiece(createState(), announce);
            }
        }
        else
        {
            ItemState stack = createState();
            stack.SetCount(count);
            EjectPiece(stack, announce);
        }
    }

    private void EjectPiece(ItemState item, bool announce)
    {
        if (item?.data == null)
        {
            return;
        }
        var simState = new LootSimState(_landingOrigin, item.data) { Item = item, PlaySpawnEffects = announce };
        LaunchEjected(simState);
    }

    // Arc to the next landing cell; with none at all (no player to measure
    // reach for, or a source with no ground under it), drop where it is.
    private Loot LaunchEjected(LootSimState simState)
    {
        if (TryNextLanding(out Vector3 landing))
        {
            return FinishSpawnLoot(simState, _landingOrigin, Vector3.Zero, landing);
        }
        return FinishSpawnLoot(simState, _landingOrigin, Vector3.Down);
    }

    // Find every cell the player could WALK to from `origin` within
    // lootLandingMaxPathMeters — the nav flood at stride height, no drops and no
    // mantles, so a cell over a cliff, across a gorge, behind a wall or up on a
    // ledge is never a candidate however close it is. Cells
    // nearer than lootLandingMinDistance are kept only when nothing farther is
    // reachable (a chest in a one-cell alcove).
    private void BeginEjection(Vector3 origin)
    {
        _landingOrigin = origin;
        _landingCells.Clear();
        _landingBag.Clear();
        SimData simData = SimData;
        if (_player == null || simData == null)
        {
            return;
        }
        int maxPath = Math.Max(1, simData.lootLandingMaxPathMeters);
        NavigationGoals.CollectReachableStandableCells(this, _player.TraversalProfileForQuery(), _landingGrid,
            origin, 0f, maxPath, maxPath, allowFalling: false, _landingCells, maxPath, allowMantle: false);

        float minSq = simData.lootLandingMinDistance * simData.lootLandingMinDistance;
        int far = 0;
        for (int i = 0; i < _landingCells.Count; i++)
        {
            Vector3 cell = _landingCells[i];
            float dx = cell.X - origin.X;
            float dz = cell.Z - origin.Z;
            if (dx * dx + dz * dz >= minSq)
            {
                _landingCells[far++] = cell;
            }
        }
        if (far > 0)
        {
            _landingCells.RemoveRange(far, _landingCells.Count - far);
        }
    }

    // A random landing cell, drawn without replacement so a pile spreads over
    // the cells before any doubles up; jittered inside its cell and dropped onto
    // the real ground, since the mesh is smoothed off the voxel grid.
    private bool TryNextLanding(out Vector3 landing)
    {
        landing = default;
        if (_landingCells.Count == 0)
        {
            return TryGroundBelow(_landingOrigin, WalkabilityGrid.SurfaceSearchRadius, out landing);
        }
        if (_landingBag.Count == 0)
        {
            _landingBag.AddRange(_landingCells);
        }
        int pick = Random.Shared.Next(_landingBag.Count);
        Vector3 cell = _landingBag[pick];
        _landingBag.RemoveAtSwap(pick);

        const float CellJitter = 0.35f;
        float jx = ((float)Random.Shared.NextDouble() * 2f - 1f) * CellJitter;
        float jz = ((float)Random.Shared.NextDouble() * 2f - 1f) * CellJitter;
        landing = new Vector3(cell.X + jx, cell.Y, cell.Z + jz);
        // Surface Y is the air voxel the feet stand in; the mesh sits within a
        // voxel of it either way.
        if (TryGroundBelow(landing + Vector3.Up, 2f, out Vector3 ground))
        {
            landing = ground;
        }
        return true;
    }

    // First Solid surface within `depth` straight down from `from`.
    private bool TryGroundBelow(Vector3 from, float depth, out Vector3 ground)
    {
        ground = from;
        PhysicsDirectSpaceState3D space = GetWorld3D()?.DirectSpaceState;
        if (space == null)
        {
            return false;
        }
        var query = PhysicsRayQueryParameters3D.Create(from, from + Vector3.Down * depth, (uint)ECollisionLayer.Solid);
        query.CollideWithAreas = false;
        Godot.Collections.Dictionary hit = space.IntersectRay(query);
        if (hit.Count == 0)
        {
            return false;
        }
        ground = (Vector3)hit["position"];
        return true;
    }

    // Where a fired round ends up once its shot resolves: broken (its break
    // chance, rolled here so the cue shows where it lands), embedded in the living
    // mob it struck (ammo that embeds), otherwise a loose pickup of it at the
    // impact point. `struckMob` is null for an environment hit or a miss.
    // `piece` is the very item when the round is one of a kind, so the pickup is
    // that item, wear and all; null lands a fresh unit of `round`.
    public void LandRecoverableRound(ItemData round, ItemState piece, Mob struckMob, Vector3 position, Vector3 direction)
    {
        float breakChance = round switch
        {
            AmmoData breakable => breakable.breakChance,
            WeaponData thrown => thrown.thrownBreakChance,
            _ => 1f,
        };
        if (breakChance >= 1f)
        {
            // Spent on firing (a ball, a bomb) — nothing broke, so no cue.
            return;
        }
        if (GD.Randf() < breakChance)
        {
            string name = WorldState?.SimState?.GetItemDisplayName(round) ?? round.displayName.ToString();
            GameClient.Current?.onHudText?.Invoke(position, Loc.Format(Loc.Keys.item_broken, name), EHudTextType.Info);
            return;
        }
        if (round is AmmoData ammo && ammo.embedsInTargets && struckMob != null && struckMob.alive)
        {
            struckMob.StickArrow(ammo, position, direction);
        }
        else
        {
            EjectFiredRound(round, position, piece);
        }
    }

    // A fired round popping loose — where it landed, or out of a mob that died
    // with it stuck in. Marked so the player collects it on contact.
    public Loot EjectFiredRound(ItemData round, Vector3 origin, ItemState piece = null)
    {
        if (round == null)
        {
            return null;
        }
        BeginEjection(origin);
        var simState = new LootSimState(origin, round) { FiredRound = true, Item = piece };
        return LaunchEjected(simState);
    }

    // Spawn a pickup carrying a specific ItemState (player-dropped item path).
    // requireInteract latches the dropped pile into "press Interact to pick
    // up" mode so the player doesn't immediately re-pick up what they just
    // threw. Loot.Create swaps in the item's worldSprite on spawn.
    public Loot DropItem(ItemState item, Vector3 position, Vector3 impulse, bool requireInteract = false)
    {
        if (item == null || item.data == null)
        {
            return null;
        }
        GameClient gc = GameClient.Current;
        PackedScene scene = gc?.lootScene;
        if (scene == null)
        {
            return null;
        }

        var simState = new LootSimState(position, item.data);
        simState.Item = item;
        simState.RequireInteract = requireInteract;
        simState.Dropped = true;
        _worldState.AddEntity(simState);
        Loot pickup = Loot.Create(this, simState, scene, impulse);

        Vector3I coord = WorldToChunkCoord(position);
        if (!_activeEntities.TryGetValue(coord, out List<Node3D> entities))
        {
            entities = new List<Node3D>();
            _activeEntities[coord] = entities;
        }
        RegisterEntity(pickup, entities, simState);

        return pickup;
    }

    // Spawn a mob of `species` at `position` right now and return the live Mob
    // node — the on-demand analog of the chunk-streaming drain path, used for
    // player summons (the summoner weapon). The sim state is registered in
    // WorldState so the mob is bookkept and persisted like any other; the node
    // is created synchronously via Mob.Create (which parents it + runs _Ready),
    // then registered into the chunk's active-entity list. Caller is expected
    // to be standing in a loaded chunk (a summon lands within aim range), so
    // the target chunk is resident. Returns null if the species has no scene.
    public Mob SpawnMob(SpeciesData species, Vector3 position)
    {
        MobSimState simState = species?.CreateState(position, 0f, levelScalePerLevel: SimData?.levelScalePerLevel ?? 1.5f);
        if (simState == null)
        {
            return null;
        }
        _worldState.AddEntity(simState);
        Mob mob = Mob.Create(this, simState);

        Vector3I coord = WorldToChunkCoord(position);
        if (!_activeEntities.TryGetValue(coord, out List<Node3D> entities))
        {
            entities = new List<Node3D>();
            _activeEntities[coord] = entities;
        }
        RegisterEntity(mob, entities, simState);

        return mob;
    }

    // Transient sibling of SpawnMob: creates a live mob node WITHOUT recording
    // its sim state in WorldState. For ambient spawners (the night gellies) that
    // want a population computed live around the player rather than persisted —
    // so these mobs vanish with their chunk on eviction and never accumulate or
    // re-materialize the way a worldgen-placed mob does. `conditions` is stamped
    // onto the sim state so the off-condition cleanup can fade them when their
    // window ends (Night mobs at dawn). `level` is the mob's difficulty tier
    // (~1.5x/level health/armor/damage), so an ambient spawner can scale toughness
    // (e.g. by time of night). Spawns only onto an already-resident entity chunk
    // (whose active-entity list frees the node on eviction); returns null if the
    // species has no scene or that chunk isn't loaded — callers pass a position
    // they've already confirmed has resident ground.
    public Mob SpawnMobTransient(SpeciesData species, Vector3 position, ESpawnConditions conditions, int level = 0)
    {
        MobSimState simState = species?.CreateState(position, 0f, level: Mathf.Max(0, level), levelScalePerLevel: SimData?.levelScalePerLevel ?? 1.5f);
        if (simState == null)
        {
            return null;
        }
        simState.SpawnConditions = conditions;

        Vector3I coord = WorldToChunkCoord(position);
        if (!_activeEntities.TryGetValue(coord, out List<Node3D> entities))
        {
            return null;
        }
        Mob mob = Mob.Create(this, simState);
        RegisterEntity(mob, entities, simState);
        return mob;
    }

    // A nest's brood (see NestData): a transient mob, filed in
    // the NEST's chunk list wherever it stands — so brood and nest stream as one,
    // and a brood that strays out of range is a stray like any mob. Returns null
    // when the nest's chunk is not resident.
    public Mob SpawnBrood(Mob nest, NestData data, Vector3 position, float rotationY)
    {
        MobSimState nestState = nest?.SimState;
        if (nestState?.Nest == null)
        {
            return null;
        }
        if (!_activeEntities.TryGetValue(WorldToChunkCoord(nestState.SpawnPosition), out List<Node3D> entities)
            || !entities.Contains(nest))
        {
            return null;
        }
        MobSimState simState = data?.brood?.CreateState(position, rotationY, level: nestState.Level,
            levelScalePerLevel: SimData?.levelScalePerLevel ?? 1.5f);
        if (simState == null)
        {
            return null;
        }
        // Home is where it was put, never the nest itself (the inside of a body,
        // which nothing can reach). Set before Create: the start behavior is read
        // as the mob initializes.
        simState.InitialBehavior = data.broodBehavior;
        simState.BroodOf = nestState;
        Mob mob = Mob.Create(this, simState);
        RegisterEntity(mob, entities, simState);
        nestState.Nest.Resident.Add(mob);
        return mob;
    }

    // True when entities may be placed at `position` now: its chunk is inside the
    // entity radius, which guarantees its collision exists.
    public bool IsInEntityRange(Vector3 position)
    {
        return _desiredEntityChunks.Contains(WorldToChunkCoord(position));
    }

    // Roll a single SpawnEntryData payload at `position` and materialize its
    // entity (or entities) into the live scene right now, rather than waiting
    // for a chunk reload as the worldgen drain path does. Used by BuriedSpot
    // when the player digs up its payload (chest / loot / mob). If a dug-up
    // entity is a mob, it is emerged + alerted toward `digger`.
    //
    // Materialization diffs the new tail of the spot-chunk's entity list, so
    // single-entity payloads (the buried-item cases) appear immediately; a
    // payload that scatters into neighbouring chunks would only fill those on
    // the normal streaming pass, which buried items never do.
    public void SpawnEntryImmediate(SpawnEntryData entry, Vector3 position, Player digger)
    {
        if (entry == null)
        {
            return;
        }
        Vector3I coord = WorldToChunkCoord(position);
        int before = _worldState.GetEntities(coord)?.Count ?? 0;

        // entry.Spawn appends the new EntitySimState(s) via WorldState.AddEntity.
        entry.Spawn(_worldState, position, new Random(), null);

        List<EntitySimState> states = _worldState.GetEntities(coord);
        if (states == null)
        {
            return;
        }
        if (!_activeEntities.TryGetValue(coord, out List<Node3D> entities))
        {
            entities = new List<Node3D>();
            _activeEntities[coord] = entities;
        }
        for (int i = before; i < states.Count; i++)
        {
            EntitySimState state = states[i];
            Node3D node = state.CreateEntity(this);
            if (node == null)
            {
                continue;
            }
            RegisterEntity(node, entities, state);
            if (node is Mob mob && digger != null)
            {
                mob.DigUp(digger);
            }
        }
    }

    // Dig at `position`: excavate the nearest unexcavated buried spot within
    // `radius`, else force the nearest burrowed mob up. False when the hole is
    // empty. Scans only resident entities — the chunk being dug is loaded.
    public bool TryDig(Vector3 position, float radius, Player digger)
    {
        float r2 = radius * radius;
        BuriedSpot bestSpot = null;
        float bestSpotDist = r2;
        foreach (BuriedSpot spot in GetEntities<BuriedSpot>())
        {
            if (spot.Excavated)
            {
                continue;
            }
            float d = spot.GlobalPosition.DistanceSquaredTo(position);
            if (d <= bestSpotDist)
            {
                bestSpotDist = d;
                bestSpot = spot;
            }
        }
        if (bestSpot != null && bestSpot.Dig(digger))
        {
            return true;
        }

        Mob bestMob = null;
        float bestMobDist = r2;
        foreach (Mob mob in GetEntities<Mob>())
        {
            if (!mob.alive || (!mob.burrowed && !mob.burrowing))
            {
                continue;
            }
            float d = mob.GlobalPosition.DistanceSquaredTo(position);
            if (d <= bestMobDist)
            {
                bestMobDist = d;
                bestMob = mob;
            }
        }
        if (bestMob != null)
        {
            bestMob.DigUp(digger);
            return true;
        }
        return false;
    }

    // Lay down a transient ground mark (footprint, blood stain) at `position`.
    // Delegated to GroundMarkScatter, which batches every mark of the same
    // texture into one MultiMesh (no per-mark Node) and owns the hold-then-fade
    // lifetime plus the mob-print discovery gate. `gated` requests the
    // perception-gated behavior for mob-laid prints; `yaw` turns the mark's
    // local +Z (a print's toe) to face that way.
    public void SpawnGroundMark(Texture2D texture, Vector2 size, Color tint, Vector3 position, float yaw, float holdSeconds, float fadeSeconds, bool gated)
    {
        _groundMarkScatter?.Spawn(texture, size, tint, position, yaw, holdSeconds, fadeSeconds, gated);
    }
}
