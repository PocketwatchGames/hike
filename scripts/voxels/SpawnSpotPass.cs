using System.Collections.Generic;
using Godot;

// Bakes every chunk's SpawnSpots: each cell the reference body can stand in,
// with what the producer says lives there. Shared by both producers; the
// per-cell answer is the producer's (the painter reads its Mobs layer and
// passages, worldgen its zone lists), the standability test is not.
//
// Standability is WalkabilityGrid.SampleColumn with no Sim, which is its
// voxel half: props are not seen here. DropUnderProps removes the spots a prop
// stands on, once every entity is placed.
public static class SpawnSpotPass
{
    public struct Answer
    {
        public SpawnListData Set;
        public ESpawnBand Band;
        public bool UnderRock;
        // Added to a species' base level; the producer's own field, unclamped.
        public int Level;
        // 1 = the rows' authored rate.
        public float Density;
    }

    // `water` is true when the cell is the top voxel of a water body. Returns
    // false where nothing may spawn.
    public delegate bool AnswerAt(int wx, int wy, int wz, bool water, out Answer answer);

    public struct Stats
    {
        public int Spots;
        public int Chunks;
        public long Ms;
    }

    public static Stats Build(WorldState ws, in TraversalProfile body, AnswerAt answerAt)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var slots = new Dictionary<SpawnListData, int>();
        var sets = new List<SpawnListData>();
        var cells = new WalkabilityCell[WalkabilityGrid.MaxColumnLayers];
        var spots = new List<SpawnSpot>();
        var stats = new Stats();
        var rolledBands = new Dictionary<SpawnListData, ESpawnBand>();

        // Sorted so the set table, and so every SetSlot, is the same on every bake.
        var coords = new List<Vector3I>(ws._chunks.Keys);
        coords.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.Z.CompareTo(b.Z));

        foreach (Vector3I coord in coords)
        {
            ChunkState chunk = ws._chunks[coord];
            spots.Clear();
            int baseX = coord.X * ChunkState.SIZE;
            int baseY = coord.Y * ChunkState.SIZE;
            int baseZ = coord.Z * ChunkState.SIZE;
            int topY = baseY + ChunkState.SIZE - 1;
            // SampleColumn scans anchor +/- SurfaceSearchRadius top-down; anchoring
            // its window's top on the chunk's top row keeps a surface above the
            // chunk from taking one of its MaxColumnLayers slots.
            int anchorY = topY - WalkabilityGrid.SurfaceSearchRadius;
            for (int lx = 0; lx < ChunkState.SIZE; lx++)
            {
                for (int lz = 0; lz < ChunkState.SIZE; lz++)
                {
                    int wx = baseX + lx;
                    int wz = baseZ + lz;
                    if (!MayHaveSurface(ws, chunk, lx, lz, wx, baseY, wz))
                    {
                        continue;
                    }
                    WalkabilityGrid.SampleColumnUnprofiled(ws, null, body, wx, anchorY, wz, cells, 0);
                    for (int layer = 0; layer < WalkabilityGrid.MaxColumnLayers; layer++)
                    {
                        WalkabilityCell cell = cells[layer];
                        if (!cell.Walkable)
                        {
                            break;
                        }
                        int wy = cell.surfaceY;
                        if (wy < baseY || wy > topY)
                        {
                            continue;
                        }
                        // The window's top row can open mid-body; only a real
                        // surface is one.
                        if (cell.IsWater && Blocks.IsWater(ws.GetBlockWorld(wx, wy + 1, wz)))
                        {
                            continue;
                        }
                        if (!answerAt(wx, wy, wz, cell.IsWater, out Answer answer) || answer.Set == null
                            || !HasRuntimeRowsIn(answer.Set, answer.Band, rolledBands))
                        {
                            continue;
                        }
                        // A painted fade can leave a density too faint to store;
                        // such a spot could never roll anything.
                        byte density = SpawnSpot.EncodeDensity(answer.Density);
                        if (density == 0)
                        {
                            continue;
                        }
                        if (!slots.TryGetValue(answer.Set, out int slot))
                        {
                            sets.Add(answer.Set);
                            slot = sets.Count;
                            slots[answer.Set] = slot;
                        }
                        spots.Add(new SpawnSpot(
                            SpawnSpot.PackCell(lx, wy - baseY, lz),
                            answer.Band,
                            answer.UnderRock,
                            (byte)slot,
                            (byte)Mathf.Clamp(answer.Level, 0, 255),
                            density,
                            (byte)Headroom(ws, wx, wy, wz)));
                    }
                }
            }
            chunk.SetSpawnSpots(spots);
            if (spots.Count > 0)
            {
                stats.Chunks++;
                stats.Spots += spots.Count;
            }
        }

        if (sets.Count > byte.MaxValue)
        {
            GD.PushError($"SpawnSpotPass: {sets.Count} spawn sets; a spot's SetSlot holds {byte.MaxValue}.");
        }
        ws.SpawnSets = sets.ToArray();
        stats.Ms = sw.ElapsedMilliseconds;
        return stats;
    }

    // An entry the sim rolls afresh at every rest instead of the bake placing
    // it: a mob, or a group made of nothing but rolled entries. A group holding
    // anything else (a camp's chest, a campfire) stays baked whole, because a
    // rolled thing is never saved and comes back every rest. A named NPC is an
    // individual and is never rolled.
    public static bool IsRolledEntry(SpawnEntryData entry)
    {
        switch (entry)
        {
            case MobSpawnEntry:
                return true;
            case SpawnGroupData group:
                return BakedMemberOf(group) == null && group.rows != null && group.rows.Count > 0;
            default:
                return false;
        }
    }

    // The first member that keeps a group baked, or null when every member
    // rolls (spawn_check names it).
    public static SpawnEntryData BakedMemberOf(SpawnGroupData group)
    {
        if (group.rows == null)
        {
            return null;
        }
        foreach (SpawnGroupRow row in group.rows)
        {
            if (row?.entry != null && !IsRolledEntry(row.entry))
            {
                return row.entry;
            }
        }
        return null;
    }

    // An entry a scatter row places as a forage slot: fixed in number per
    // chunk, moved only by being taken (WildlifeRoll.PlaceForage).
    public static bool IsForageSlotEntry(SpawnEntryData entry)
    {
        return entry is IForageEntry;
    }

    // An entry placed at runtime from the chunk's spots, never by a bake:
    // rolled each rest, or a forage slot.
    public static bool IsRuntimePlacedEntry(SpawnEntryData entry)
    {
        return IsForageSlotEntry(entry) || IsRolledEntry(entry);
    }

    // Only a spot some runtime-placed row can use is worth storing.
    private static bool HasRuntimeRowsIn(SpawnListData set, ESpawnBand band, Dictionary<SpawnListData, ESpawnBand> cache)
    {
        if (!cache.TryGetValue(set, out ESpawnBand bands))
        {
            bands = ESpawnBand.None;
            if (set.rows != null)
            {
                foreach (SpawnListRow row in set.rows)
                {
                    if (row?.entry != null && IsRuntimePlacedEntry(row.entry))
                    {
                        bands |= row.bands;
                    }
                }
            }
            cache[set] = bands;
        }
        return (bands & band) != 0;
    }

    // Cheap pre-check on the chunk's own voxels: a standable cell needs a
    // non-solid voxel over a solid or water one. Most chunks of a world are
    // all rock or all sky, and SampleColumn's window scan is what the pass costs.
    private static bool MayHaveSurface(WorldState ws, ChunkState chunk, int lx, int lz, int wx, int baseY, int wz)
    {
        byte[,,] voxels = chunk.Voxels;
        for (int ly = ChunkState.SIZE - 1; ly >= 0; ly--)
        {
            byte here = voxels[lx, ly, lz];
            if (Blocks.IsSolid(here))
            {
                continue;
            }
            int below = ly > 0 ? voxels[lx, ly - 1, lz] : ws.GetBlockWorld(wx, baseY - 1, wz);
            if (Blocks.IsSolid(below) || Blocks.IsWater(here))
            {
                return true;
            }
        }
        return false;
    }

    private static int Headroom(WorldState ws, int wx, int wy, int wz)
    {
        int h = 0;
        while (h < SpawnSpot.MAX_HEADROOM && !Blocks.IsSolid(ws.GetBlockWorld(wx, wy + h, wz)))
        {
            h++;
        }
        return h;
    }

    // Drops every spot a solid prop stands on: each collider's footprint, grown
    // by the body's radius so no body spawns overlapping one, over the body's
    // height. Doors, trapdoors and bomb walls are passages and do not count.
    // MAIN THREAD, after every entity is placed: PropColliderCache instantiates
    // scenes. Whether a spot is somewhere the player can get to is authoring,
    // not something this checks.
    public static void DropUnderProps(WorldState ws, WorldFinishData finish)
    {
        if (finish?.spawnBody == null)
        {
            GD.PushError("SpawnSpotPass: WorldFinishData.spawnBody is not set; spots under props were not dropped.");
            return;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TraversalProfile body = TraversalProfile.ForPlayer(finish.spawnBody);
        HashSet<Vector3I> blocked = PropFootprints(ws, body.clearanceRadius);
        int clearance = Mathf.Max(1, body.verticalClearance);
        int total = 0;
        int dropped = 0;
        var kept = new List<SpawnSpot>();
        foreach (KeyValuePair<Vector3I, ChunkState> entry in ws._chunks)
        {
            SpawnSpot[] spots = entry.Value.SpawnSpots;
            if (spots == null || spots.Length == 0)
            {
                continue;
            }
            Vector3I origin = entry.Key * ChunkState.SIZE;
            kept.Clear();
            foreach (SpawnSpot spot in spots)
            {
                if (!UnderProp(blocked, origin + spot.LocalCell(), clearance))
                {
                    kept.Add(spot);
                }
            }
            total += spots.Length;
            if (kept.Count != spots.Length)
            {
                dropped += spots.Length - kept.Count;
                entry.Value.SetSpawnSpots(kept);
            }
        }
        GD.Print($"[finish] spawn spots under props: dropped {dropped} of {total}; "
            + $"{blocked.Count} prop cells; {sw.ElapsedMilliseconds}ms");
    }

    private static bool UnderProp(HashSet<Vector3I> blocked, Vector3I cell, int clearance)
    {
        for (int h = 0; h < clearance; h++)
        {
            if (blocked.Contains(cell + new Vector3I(0, h, 0)))
            {
                return true;
            }
        }
        return false;
    }

    private static HashSet<Vector3I> PropFootprints(WorldState ws, float grow)
    {
        var blocked = new HashSet<Vector3I>();
        var cells = new List<Vector3I>();
        foreach (EntitySimState state in ws.AllChunkEntities())
        {
            if (state is DoorSimState or TrapdoorSimState or BombWallSimState)
            {
                continue;
            }
            PropCollider[] colliders = PropColliderCache.GetColliders(state.Scene);
            if (colliders.Length == 0)
            {
                continue;
            }
            var placement = new Transform3D(
                Basis.FromEuler(new Vector3(0f, state.RotationY, 0f)).Scaled(Vector3.One * state.Scale),
                state.WorldPosition);
            int floorY = EntitySimState.StandingRow(ws, state.WorldPosition);
            for (int c = 0; c < colliders.Length; c++)
            {
                cells.Clear();
                PathBlockerRasterizer.RasterizeShape(colliders[c].Shape,
                    placement * colliders[c].Local, floorY, cells, grow);
                blocked.UnionWith(cells);
            }
        }
        return blocked;
    }
}
