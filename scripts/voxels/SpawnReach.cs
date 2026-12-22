using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;

// Keeps only the spawn spots the player can get to. Floods the world's
// standable cells from where the player can be (the world spawn and every
// bed) with the player's own movement, and drops every spot the flood never
// reached, so nothing is rolled into a sealed pocket or a gap between props.
// See docs/wildlife-population.md, section 2.
//
// Runs on the MAIN THREAD after every entity is placed, in both producers'
// epilogues: prop footprints come from PropColliderCache, which instantiates
// scenes.
//
// The player's movement, as the flood models it:
// - walking and mantling: TraversalRule on the player's profile;
// - dropping: any height, landing on the first footing below (falls do not
//   hurt);
// - climbing: straight up a wall whose faces toward the player are all
//   climbable, onto the footing at its top;
// - swimming: water surfaces are footing like any other.
// Doors and bomb walls count as open. Props count as walls, breakables
// included, with every footprint grown by the player's radius so a gap the
// body cannot fit through is closed.
public static class SpawnReach
{
    public struct Stats
    {
        public int Starts;
        public int Seeds;
        // Seeds with no footing for the player near them: they start nothing.
        public int SeedsUnplaced;
        // Seeds standing on ground the flood reached without them.
        public int SeedsRedundant;
        public int Standable;
        public int Reached;
        public int SpotsKept;
        public int SpotsDropped;
        public int BlockedCells;
        public long Ms;
    }

    private const byte STAND = 1;
    private const byte SEEN = 2;
    // Reached only through a reach seed's flood.
    private const byte SEEDED = 4;
    // How far a climb is followed up one wall before giving up on it.
    private const int MAX_CLIMB = 96;
    // Footing searched for around a start position, up and down.
    private const int START_SEARCH = 4;

    private static readonly int[] DX = { 1, -1, 0, 0 };
    private static readonly int[] DZ = { 0, 0, 1, -1 };
    // The face of the neighbouring wall voxel that looks back at the mover.
    private static readonly EVoxelFace[] FacingBack =
        { EVoxelFace.NegX, EVoxelFace.PosX, EVoxelFace.NegZ, EVoxelFace.PosZ };

    // The producers' entry point: filters, and reports what it dropped. Returns
    // the per-spot report for the painter, or null when nothing was checked.
    public static SpawnReachReport Run(WorldState ws, WorldFinishData finish)
    {
        PlayerData player = finish?.spawnReachBody;
        if (player == null)
        {
            GD.PushError("SpawnReach: WorldFinishData.spawnReachBody is not set; no spawn spot was checked for reach.");
            return null;
        }
        var report = new SpawnReachReport();
        Stats s = Filter(ws, player, report);
        GD.Print($"[finish] spawn reach: {s.Reached} of {s.Standable} standable cells reached from {s.Starts} starts "
            + $"and {s.Seeds - s.SeedsUnplaced - s.SeedsRedundant} of {s.Seeds} reach seeds; "
            + $"spots kept {s.SpotsKept}, dropped {s.SpotsDropped}; {s.BlockedCells} prop cells; {s.Ms}ms");
        foreach (SpawnReachReport.SetCount set in report.Sets)
        {
            if (set.Dropped > 0)
            {
                GD.Print($"[finish]   {set.Label}: dropped {set.Dropped} of {set.Total} spots");
            }
        }
        return report;
    }

    public static Stats Filter(WorldState ws, PlayerData player, SpawnReachReport report = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var stats = new Stats();
        TraversalProfile body = TraversalProfile.ForPlayer(player);
        var grid = new ChunkGrid(ws);

        List<(Vector3I cell, int block)> opened = OpenPassages(ws);
        try
        {
            HashSet<Vector3I> blocked = CollectGrownFootprints(ws, body.clearanceRadius);
            stats.BlockedCells = blocked.Count;
            byte[][] flags = SampleStandable(ws, grid, body, blocked, out stats.Standable);

            var queue = new Queue<int>();
            foreach (Vector3 start in Starts(ws))
            {
                int cell = FindFooting(grid, flags, start);
                if (cell >= 0 && Mark(flags, cell, SEEN))
                {
                    queue.Enqueue(cell);
                    stats.Starts++;
                    stats.Reached++;
                }
            }
            Flood(ws, grid, flags, body, queue, SEEN, ref stats);

            // Seeds after the natural flood, one at a time, so a seed standing
            // on ground already reached is known to be redundant.
            List<ReachSeedSimState> seeds = Seeds(ws);
            foreach (ReachSeedSimState seed in seeds)
            {
                stats.Seeds++;
                int cell = FindFooting(grid, flags, seed.WorldPosition);
                if (cell < 0)
                {
                    stats.SeedsUnplaced++;
                    GD.PushError($"SpawnReach: the reach seed at {seed.WorldPosition} has no ground the player "
                        + "can stand on beside it, so it starts nothing. Move it onto open floor.");
                    continue;
                }
                if (!Mark(flags, cell, SEEN | SEEDED))
                {
                    stats.SeedsRedundant++;
                    GD.PushWarning($"SpawnReach: the reach seed at {seed.WorldPosition} stands on ground the "
                        + "player already reaches; it can be removed.");
                    continue;
                }
                queue.Enqueue(cell);
                stats.Reached++;
                Flood(ws, grid, flags, body, queue, SEEN | SEEDED, ref stats);
            }
            // Bake-only: nothing after the bake may see a seed.
            foreach (ReachSeedSimState seed in seeds)
            {
                ws.GetEntities(Sim.WorldToChunkCoord(seed.WorldPosition))?.Remove(seed);
            }

            DropUnreached(ws, grid, flags, report, ref stats);
        }
        finally
        {
            Restore(ws, opened);
        }
        stats.Ms = sw.ElapsedMilliseconds;
        return stats;
    }

    private static void Flood(WorldState ws, ChunkGrid grid, byte[][] flags, in TraversalProfile body,
        Queue<int> queue, byte mark, ref Stats stats)
    {
        while (queue.Count > 0)
        {
            int cell = queue.Dequeue();
            int wx = grid.WorldX(cell);
            int wy = grid.WorldY(cell);
            int wz = grid.WorldZ(cell);
            for (int d = 0; d < 4; d++)
            {
                stats.Reached += Visit(ws, grid, flags, body, queue, mark, wx, wy, wz, wx + DX[d], wz + DZ[d], FacingBack[d]);
            }
        }
    }

    private static List<ReachSeedSimState> Seeds(WorldState ws)
    {
        var seeds = new List<ReachSeedSimState>();
        foreach (EntitySimState state in ws.AllChunkEntities())
        {
            if (state is ReachSeedSimState seed)
            {
                seeds.Add(seed);
            }
        }
        return seeds;
    }

    // Every footing one step from (wx, wy, wz) into column (nx, nz): a walk or
    // mantle onto a surface there, the drop to the first footing below, and the
    // top of a climbable wall. Returns how many were newly reached.
    private static int Visit(WorldState ws, ChunkGrid grid, byte[][] flags, in TraversalProfile body,
        Queue<int> queue, byte mark, int wx, int wy, int wz, int nx, int nz, EVoxelFace facingBack)
    {
        int reached = 0;
        int clearance = Mathf.Max(1, body.verticalClearance);

        // Up: a stride or a mantle, with the head clear in our own column the
        // whole way up.
        for (int ty = wy + 1; ty <= wy + body.maxStepHeight; ty++)
        {
            if (Solid(ws, wx, ty + clearance - 1, wz))
            {
                break;
            }
            if (IsFooting(grid, flags, nx, ty, nz))
            {
                reached += Enqueue(grid, flags, queue, mark, nx, ty, nz);
                break;
            }
        }

        // Level or down: walk off into the neighbour and fall to whatever
        // footing is below; the neighbour must be open at body height.
        bool open = true;
        for (int h = 0; h < clearance; h++)
        {
            if (Solid(ws, nx, wy + h, nz))
            {
                open = false;
                break;
            }
        }
        if (open)
        {
            for (int ty = wy; ty > wy - ChunkState.SIZE * 8; ty--)
            {
                if (IsFooting(grid, flags, nx, ty, nz))
                {
                    reached += Enqueue(grid, flags, queue, mark, nx, ty, nz);
                    break;
                }
                if (Solid(ws, nx, ty - 1, nz) || Blocks.IsWater(ws.GetBlockWorld(nx, ty, nz)) || !ws.IsInBounds(nx, ty - 1, nz))
                {
                    // Landed on something that is not footing for the body
                    // (too narrow, under a prop): nothing reached this way.
                    break;
                }
            }
        }
        else
        {
            // A wall: climb it if every face toward us is climbable up to its top.
            int top = wy;
            while (top < wy + MAX_CLIMB && Solid(ws, nx, top, nz)
                && ClimbProbe.IsClimbableFace(ws, nx, top, nz, facingBack)
                && !Solid(ws, wx, top + 1, wz))
            {
                top++;
            }
            if (top > wy && !Solid(ws, nx, top, nz) && IsFooting(grid, flags, nx, top, nz))
            {
                reached += Enqueue(grid, flags, queue, mark, nx, top, nz);
            }
        }
        return reached;
    }

    private static bool Solid(WorldState ws, int x, int y, int z)
    {
        return Blocks.IsSolid(ws.GetBlockWorld(x, y, z));
    }

    private static bool IsFooting(ChunkGrid grid, byte[][] flags, int x, int y, int z)
    {
        int cell = grid.Pack(x, y, z);
        if (cell < 0)
        {
            return false;
        }
        byte[] chunk = flags[ChunkGrid.ChunkOf(cell)];
        return chunk != null && (chunk[cell & ChunkGrid.LOCAL_MASK] & STAND) != 0;
    }

    private static int Enqueue(ChunkGrid grid, byte[][] flags, Queue<int> queue, byte mark, int x, int y, int z)
    {
        int cell = grid.Pack(x, y, z);
        if (Mark(flags, cell, mark))
        {
            queue.Enqueue(cell);
            return 1;
        }
        return 0;
    }

    // True when the cell is footing not yet seen; sets `mark` on it (SEEN, and
    // SEEDED under a seed's flood).
    private static bool Mark(byte[][] flags, int cell, byte mark)
    {
        byte[] chunk = flags[ChunkGrid.ChunkOf(cell)];
        int local = cell & ChunkGrid.LOCAL_MASK;
        if (chunk == null || (chunk[local] & STAND) == 0 || (chunk[local] & SEEN) != 0)
        {
            return false;
        }
        chunk[local] |= mark;
        return true;
    }

    // Where the player can be: the world spawn and every bed or tent.
    private static IEnumerable<Vector3> Starts(WorldState ws)
    {
        yield return ws.Spawn;
        foreach (EntitySimState state in ws.AllChunkEntities())
        {
            if (state is BedSimState)
            {
                yield return state.WorldPosition;
            }
        }
    }

    // The footing nearest `position` in its own column or the four beside it
    // (a bed's own footprint blocks the cell it stands on).
    private static int FindFooting(ChunkGrid grid, byte[][] flags, Vector3 position)
    {
        int x = Mathf.FloorToInt(position.X);
        int y = Mathf.FloorToInt(position.Y);
        int z = Mathf.FloorToInt(position.Z);
        for (int r = 0; r <= 1; r++)
        {
            for (int dy = 0; dy <= START_SEARCH; dy++)
            {
                for (int s = -1; s <= 1; s += 2)
                {
                    for (int d = -1; d < 4; d++)
                    {
                        if ((d < 0) != (r == 0))
                        {
                            continue;
                        }
                        int cx = d < 0 ? x : x + DX[d];
                        int cz = d < 0 ? z : z + DZ[d];
                        if (IsFooting(grid, flags, cx, y + dy * s, cz))
                        {
                            return grid.Pack(cx, y + dy * s, cz);
                        }
                    }
                }
            }
        }
        return -1;
    }

    // Standable cells for the player's body, minus any a prop footprint covers
    // at the body's height. Columns are independent, so chunks sample in
    // parallel; nothing here touches a node.
    private static byte[][] SampleStandable(WorldState ws, ChunkGrid grid, TraversalProfile body,
        HashSet<Vector3I> blocked, out int standable)
    {
        var flags = new byte[grid.Count][];
        var coords = new List<Vector3I>(ws._chunks.Keys);
        int total = 0;
        int clearance = Mathf.Max(1, body.verticalClearance);
        Parallel.For(0, coords.Count,
            () => new WalkabilityCell[WalkabilityGrid.MaxColumnLayers],
            (i, _, cells) =>
            {
                Vector3I coord = coords[i];
                ChunkState chunk = ws.GetChunk(coord);
                int ci = grid.ChunkIndex(coord.X, coord.Y, coord.Z);
                int baseX = coord.X * ChunkState.SIZE;
                int baseY = coord.Y * ChunkState.SIZE;
                int baseZ = coord.Z * ChunkState.SIZE;
                int topY = baseY + ChunkState.SIZE - 1;
                byte[] mine = null;
                int count = 0;
                for (int lx = 0; lx < ChunkState.SIZE; lx++)
                {
                    for (int lz = 0; lz < ChunkState.SIZE; lz++)
                    {
                        int wx = baseX + lx;
                        int wz = baseZ + lz;
                        if (!SpawnSpotPass.MayHaveSurface(ws, chunk, lx, lz, wx, baseY, wz))
                        {
                            continue;
                        }
                        WalkabilityGrid.SampleColumnUnprofiled(ws, null, body, wx,
                            topY - WalkabilityGrid.SurfaceSearchRadius, wz, cells, 0);
                        for (int layer = 0; layer < WalkabilityGrid.MaxColumnLayers; layer++)
                        {
                            WalkabilityCell cell = cells[layer];
                            if (!cell.Walkable)
                            {
                                break;
                            }
                            int wy = cell.surfaceY;
                            if (wy < baseY || wy > topY || IsBlocked(blocked, wx, wy, wz, clearance))
                            {
                                continue;
                            }
                            // The window's top row can open mid-body (as in SpawnSpotPass).
                            if (cell.IsWater && Blocks.IsWater(ws.GetBlockWorld(wx, wy + 1, wz)))
                            {
                                continue;
                            }
                            mine ??= new byte[1 << ChunkGrid.VOXEL_BITS];
                            mine[(lx << 8) | ((wy - baseY) << 4) | lz] = STAND;
                            count++;
                        }
                    }
                }
                flags[ci] = mine;
                System.Threading.Interlocked.Add(ref total, count);
                return cells;
            },
            _ => { });
        standable = total;
        return flags;
    }

    private static bool IsBlocked(HashSet<Vector3I> blocked, int x, int y, int z, int clearance)
    {
        for (int h = 0; h < clearance; h++)
        {
            if (blocked.Contains(new Vector3I(x, y + h, z)))
            {
                return true;
            }
        }
        return false;
    }

    // Every cell a solid prop collider stands in, with each shape grown by the
    // player's radius. Doors, trapdoors and bomb walls are passages, not walls.
    private static HashSet<Vector3I> CollectGrownFootprints(WorldState ws, float grow)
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
                for (int k = 0; k < cells.Count; k++)
                {
                    blocked.Add(cells[k]);
                }
            }
        }
        return blocked;
    }

    // Doors and bomb walls are solid voxels the player can get through, so the
    // flood reads them as air. Restored in Filter's finally.
    private static List<(Vector3I cell, int block)> OpenPassages(WorldState ws)
    {
        var opened = new List<(Vector3I, int)>();
        foreach (EntitySimState state in ws.AllChunkEntities())
        {
            if (state is not (DoorSimState or BombWallSimState) || state is not IVoxelStamper stamper)
            {
                continue;
            }
            VoxelStamp stamp = stamper.ResolveStamp(ws);
            if (!stamp.Any)
            {
                continue;
            }
            foreach (Vector3I cell in stamp.Cells)
            {
                int block = ws.GetBlockWorld(cell.X, cell.Y, cell.Z);
                if (Blocks.IsSolid(block) && SetBlock(ws, cell, Blocks.AirId))
                {
                    opened.Add((cell, block));
                }
            }
        }
        return opened;
    }

    private static void Restore(WorldState ws, List<(Vector3I cell, int block)> opened)
    {
        for (int i = opened.Count - 1; i >= 0; i--)
        {
            SetBlock(ws, opened[i].cell, opened[i].block);
        }
    }

    // A raw voxel write: no relight, no remesh, no dirty marking. Only for the
    // flood's temporary opening of passages.
    private static bool SetBlock(WorldState ws, Vector3I cell, int block)
    {
        ChunkState chunk = ws.GetChunk(WorldState.WorldToChunkCoord(cell.X, cell.Y, cell.Z));
        if (chunk == null)
        {
            return false;
        }
        chunk.Voxels[cell.X & ChunkGrid.MASK, cell.Y & ChunkGrid.MASK, cell.Z & ChunkGrid.MASK] = (byte)block;
        return true;
    }

    private static void DropUnreached(WorldState ws, ChunkGrid grid, byte[][] flags, SpawnReachReport report,
        ref Stats stats)
    {
        var kept = new List<SpawnSpot>();
        var totals = new int[ws.SpawnSets.Length + 1];
        var dropped = new int[ws.SpawnSets.Length + 1];
        foreach (KeyValuePair<Vector3I, ChunkState> entry in ws._chunks)
        {
            SpawnSpot[] spots = entry.Value.SpawnSpots;
            if (spots == null)
            {
                continue;
            }
            byte[] chunk = flags[grid.ChunkIndex(entry.Key.X, entry.Key.Y, entry.Key.Z)];
            Vector3I origin = entry.Key * ChunkState.SIZE;
            kept.Clear();
            foreach (SpawnSpot spot in spots)
            {
                byte f = chunk != null ? chunk[spot.Cell] : (byte)0;
                int slot = Mathf.Clamp(spot.SetSlot, 0, totals.Length - 1);
                totals[slot]++;
                if ((f & SEEN) != 0)
                {
                    kept.Add(spot);
                    if ((f & SEEDED) != 0)
                    {
                        report?.Spots.Add((origin + spot.LocalCell(), SpawnReachReport.EKind.Seeded));
                    }
                    continue;
                }
                dropped[slot]++;
                report?.Spots.Add((origin + spot.LocalCell(), SpawnReachReport.EKind.Dropped));
            }
            stats.SpotsKept += kept.Count;
            stats.SpotsDropped += spots.Length - kept.Count;
            entry.Value.SetSpawnSpots(kept);
        }
        if (report == null)
        {
            return;
        }
        // SetSlot is 1-based into SpawnSets.
        for (int i = 1; i < totals.Length; i++)
        {
            SpawnListData set = ws.SpawnSets[i - 1];
            report.Sets.Add(new SpawnReachReport.SetCount
            {
                Label = (set as SpawnScatterData)?.Label ?? set?.ResourcePath.GetFile().GetBaseName() ?? $"set {i}",
                Total = totals[i],
                Dropped = dropped[i],
            });
        }
    }
}
