using System.Collections.Generic;
using Godot;

// How far something carried by the air — sound, a fire's warmth — has to
// TRAVEL to reach each cell around its source: the shortest path through air,
// not the straight line. That one number is what separates the cases a
// straight-line test gets wrong — music over a low hill (path a little longer
// than the line), out of a house through its window or door (a short detour),
// in a tunnel under that house (a long one), and a campfire's heat on the far
// side of a wall (no path at all) — with nothing authored to say which is which.
//
// Two halves, split by thread. Gather snapshots what the medium may cross into
// a flat box on the main thread (it reads the chunk dictionaries and SunOpaque,
// which play can write); Flood is pure and runs on a worker.
//
// Distances are bytes in quarter-metre quanta, so a field is one byte a cell and
// reaches 63.5 m — far past any authored range. A cell the flood never reached
// reads UNREACHED.
public static class AirPath
{
    // What is travelling, which picks each block's pass cost (BlockData
    // .soundPassCost / .heatPassCost): a closed door muffles music but stops
    // a fire's warmth.
    public enum Medium
    {
        Sound,
        Heat,
    }

    public const int QUANTA_PER_METRE = 4;
    public const byte BLOCKED = 255;
    public const byte UNREACHED = 255;

    // Step costs between cell centres in quanta: a face (1 m), an edge (√2), a
    // corner (√3).
    private const int FACE_STEP = 4;
    private const int EDGE_STEP = 6;
    private const int CORNER_STEP = 7;

    // How far up from the source's own cell to look for air when the source sits
    // in something (a prop's base voxel, a floor top face rounded down).
    private const int SOURCE_SEARCH_UP = 3;

    // A solid block's cost in quanta (BLOCKED stops the medium); non-solid
    // blocks are free. Called once per block id and medium when Blocks binds.
    public static byte PassQuanta(bool solid, float passCostMetres)
    {
        if (!solid)
        {
            return 0;
        }
        if (passCostMetres < 0f)
        {
            return BLOCKED;
        }
        return (byte)Mathf.Clamp(Mathf.RoundToInt(passCostMetres * QUANTA_PER_METRE), 0, BLOCKED - 1);
    }

    // The box a field covers: `radius` cells either side of the origin, plus a
    // one-cell shell that Gather marks BLOCKED so the flood never needs a bounds
    // test.
    public sealed class Grid
    {
        public readonly Vector3I Origin;
        public readonly int Radius;
        public readonly int Size;
        public readonly byte[] Pass;
        public readonly int MaxQuanta;

        public Grid(Vector3I origin, int radius, int maxQuanta)
        {
            Origin = origin;
            Radius = radius;
            Size = 2 * radius + 3;
            Pass = new byte[Size * Size * Size];
            MaxQuanta = Mathf.Clamp(maxQuanta, 0, UNREACHED - 1);
        }

        // Local index of a world cell, or -1 outside the box (shell included).
        public int IndexOf(int wx, int wy, int wz)
        {
            int lx = wx - Origin.X + Radius + 1;
            int ly = wy - Origin.Y + Radius + 1;
            int lz = wz - Origin.Z + Radius + 1;
            if (lx < 0 || ly < 0 || lz < 0 || lx >= Size || ly >= Size || lz >= Size)
            {
                return -1;
            }
            return (lx * Size + ly) * Size + lz;
        }
    }

    // The flood's result: path distance from the source to every cell in the box.
    public sealed class Field
    {
        public readonly Vector3I Origin;
        public readonly int Radius;
        public readonly int Size;
        private readonly byte[] _dist;

        public Field(Grid grid, byte[] dist)
        {
            Origin = grid.Origin;
            Radius = grid.Radius;
            Size = grid.Size;
            _dist = dist;
        }

        private int IndexOf(int wx, int wy, int wz)
        {
            int lx = wx - Origin.X + Radius + 1;
            int ly = wy - Origin.Y + Radius + 1;
            int lz = wz - Origin.Z + Radius + 1;
            if (lx < 0 || ly < 0 || lz < 0 || lx >= Size || ly >= Size || lz >= Size)
            {
                return -1;
            }
            return (lx * Size + ly) * Size + lz;
        }

        // Quanta from the source to this cell, or UNREACHED.
        public int QuantaAt(Vector3I cell)
        {
            int i = IndexOf(cell.X, cell.Y, cell.Z);
            return i < 0 ? UNREACHED : _dist[i];
        }

        // Metres from the source to this cell, or +∞ when the medium cannot get
        // there within the field's range.
        public float MetresAt(Vector3I cell)
        {
            int q = QuantaAt(cell);
            return q == UNREACHED ? float.PositiveInfinity : (float)q / QUANTA_PER_METRE;
        }

        // The direction sound ARRIVES at `cell` from: walk `steps` cells back
        // down the field toward the source and point at where the walk ended. A
        // listener round a corner hears the music from the doorway, not through
        // the wall. False when the cell is unreached or already at the source.
        public bool TryArrivalDirection(Vector3I cell, int steps, out Vector3 direction)
        {
            direction = Vector3.Zero;
            int here = QuantaAt(cell);
            if (here == UNREACHED || here == 0)
            {
                return false;
            }
            Vector3I at = cell;
            for (int s = 0; s < steps && here > 0; s++)
            {
                Vector3I best = at;
                int bestQ = here;
                foreach (Step step in Steps)
                {
                    Vector3I n = at + step.Offset;
                    int q = QuantaAt(n);
                    if (q < bestQ)
                    {
                        bestQ = q;
                        best = n;
                    }
                }
                if (best == at)
                {
                    break;
                }
                at = best;
                here = bestQ;
            }
            Vector3I d = at - cell;
            if (d == Vector3I.Zero)
            {
                return false;
            }
            direction = new Vector3(d.X, d.Y, d.Z).Normalized();
            return true;
        }
    }

    private readonly struct Step
    {
        public readonly Vector3I Offset;
        public readonly int Cost;
        // The face- and edge-adjacent cells a diagonal move squeezes between.
        // All must be open, or sound would leak through the seam where two
        // blocks touch only along an edge.
        public readonly Vector3I[] Between;

        public Step(Vector3I offset, int cost, Vector3I[] between)
        {
            Offset = offset;
            Cost = cost;
            Between = between;
        }
    }

    private static readonly Step[] Steps = BuildSteps();

    private static Step[] BuildSteps()
    {
        var steps = new List<Step>(26);
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    int axes = Mathf.Abs(dx) + Mathf.Abs(dy) + Mathf.Abs(dz);
                    if (axes == 0)
                    {
                        continue;
                    }
                    // Every proper sub-offset of this move: the cells strictly
                    // between its start and end.
                    var between = new List<Vector3I>();
                    for (int bx = Mathf.Min(0, dx); bx <= Mathf.Max(0, dx); bx++)
                    {
                        for (int by = Mathf.Min(0, dy); by <= Mathf.Max(0, dy); by++)
                        {
                            for (int bz = Mathf.Min(0, dz); bz <= Mathf.Max(0, dz); bz++)
                            {
                                var b = new Vector3I(bx, by, bz);
                                if (b != Vector3I.Zero && b != new Vector3I(dx, dy, dz))
                                {
                                    between.Add(b);
                                }
                            }
                        }
                    }
                    int cost = axes == 1 ? FACE_STEP : axes == 2 ? EDGE_STEP : CORNER_STEP;
                    steps.Add(new Step(new Vector3I(dx, dy, dz), cost, between.ToArray()));
                }
            }
        }
        return steps.ToArray();
    }

    // MAIN THREAD. Snapshots what `medium` may cross around `origin`: each
    // block's pass cost, and BLOCKED under a non-voxel occluder — a roof is an
    // entity that marks SunOpaque, and without it music would pour straight
    // down through a cottage roof. A chunk that isn't resident reads as air, as
    // GetBlockWorld does.
    public static Grid Gather(WorldState ws, Vector3I origin, float rangeMetres, Medium medium)
    {
        int radius = Mathf.CeilToInt(rangeMetres) + 1;
        var grid = new Grid(origin, radius, Mathf.CeilToInt(rangeMetres * QUANTA_PER_METRE));
        byte[] pass = grid.Pass;
        int size = grid.Size;
        System.ReadOnlySpan<byte> passTable = Blocks.PassQuantaTable(medium);

        // World coords of local index 0, then walk chunk by chunk so each voxel
        // costs an array read rather than a dictionary lookup.
        int baseX = origin.X - radius - 1;
        int baseY = origin.Y - radius - 1;
        int baseZ = origin.Z - radius - 1;
        // Arithmetic shift floors negatives too.
        var cMin = new Vector3I(baseX >> ChunkGrid.SHIFT, baseY >> ChunkGrid.SHIFT, baseZ >> ChunkGrid.SHIFT);
        var cMax = new Vector3I((baseX + size - 1) >> ChunkGrid.SHIFT, (baseY + size - 1) >> ChunkGrid.SHIFT, (baseZ + size - 1) >> ChunkGrid.SHIFT);
        for (int cx = cMin.X; cx <= cMax.X; cx++)
        {
            for (int cy = cMin.Y; cy <= cMax.Y; cy++)
            {
                for (int cz = cMin.Z; cz <= cMax.Z; cz++)
                {
                    var coord = new Vector3I(cx, cy, cz);
                    ChunkState chunk = ws.GetChunk(coord);
                    if (chunk == null)
                    {
                        continue; // air: Pass is already zero
                    }
                    ws.SunOpaque.TryGetValue(coord, out bool[,,] opaque);
                    byte[,,] voxels = chunk.Voxels;
                    int ox = cx * ChunkState.SIZE;
                    int oy = cy * ChunkState.SIZE;
                    int oz = cz * ChunkState.SIZE;
                    int x0 = Mathf.Max(baseX, ox), x1 = Mathf.Min(baseX + size, ox + ChunkState.SIZE);
                    int y0 = Mathf.Max(baseY, oy), y1 = Mathf.Min(baseY + size, oy + ChunkState.SIZE);
                    int z0 = Mathf.Max(baseZ, oz), z1 = Mathf.Min(baseZ + size, oz + ChunkState.SIZE);
                    for (int wx = x0; wx < x1; wx++)
                    {
                        for (int wy = y0; wy < y1; wy++)
                        {
                            int row = ((wx - baseX) * size + (wy - baseY)) * size - baseZ;
                            for (int wz = z0; wz < z1; wz++)
                            {
                                int lx = wx - ox, ly = wy - oy, lz = wz - oz;
                                byte q = passTable[voxels[lx, ly, lz]];
                                if (opaque != null && opaque[lx, ly, lz])
                                {
                                    q = BLOCKED;
                                }
                                pass[row + wz] = q;
                            }
                        }
                    }
                }
            }
        }

        // The shell: six faces of the box.
        for (int a = 0; a < size; a++)
        {
            for (int b = 0; b < size; b++)
            {
                pass[(0 * size + a) * size + b] = BLOCKED;
                pass[((size - 1) * size + a) * size + b] = BLOCKED;
                pass[(a * size + 0) * size + b] = BLOCKED;
                pass[(a * size + size - 1) * size + b] = BLOCKED;
                pass[(a * size + b) * size + 0] = BLOCKED;
                pass[(a * size + b) * size + size - 1] = BLOCKED;
            }
        }
        return grid;
    }

    // PURE — safe on a worker. Dijkstra over the grid with a bucket queue (step
    // costs are small integers), stopping at the grid's range. Entering a cell
    // costs the step plus that cell's pass cost, so a closed door adds its
    // metres once.
    public static Field Flood(Grid grid)
    {
        int size = grid.Size;
        byte[] pass = grid.Pass;
        var dist = new byte[pass.Length];
        System.Array.Fill(dist, UNREACHED);

        int start = FindSourceCell(grid);
        if (start < 0)
        {
            return new Field(grid, dist);
        }

        // Flat index deltas for every step and its in-between cells.
        int n = Steps.Length;
        var stepDelta = new int[n];
        var stepCost = new int[n];
        var betweenDelta = new int[n][];
        for (int i = 0; i < n; i++)
        {
            stepDelta[i] = Delta(Steps[i].Offset, size);
            stepCost[i] = Steps[i].Cost;
            betweenDelta[i] = new int[Steps[i].Between.Length];
            for (int b = 0; b < Steps[i].Between.Length; b++)
            {
                betweenDelta[i][b] = Delta(Steps[i].Between[b], size);
            }
        }

        int maxQ = grid.MaxQuanta;
        var buckets = new List<int>[maxQ + 1];
        for (int i = 0; i <= maxQ; i++)
        {
            buckets[i] = new List<int>();
        }
        dist[start] = 0;
        buckets[0].Add(start);

        for (int c = 0; c <= maxQ; c++)
        {
            List<int> bucket = buckets[c];
            for (int k = 0; k < bucket.Count; k++)
            {
                int p = bucket[k];
                if (dist[p] != c)
                {
                    continue; // superseded by a cheaper path
                }
                for (int s = 0; s < n; s++)
                {
                    int q = p + stepDelta[s];
                    byte qPass = pass[q];
                    if (qPass == BLOCKED)
                    {
                        continue;
                    }
                    int next = c + stepCost[s] + qPass;
                    if (next > maxQ || next >= dist[q])
                    {
                        continue;
                    }
                    int[] between = betweenDelta[s];
                    bool squeezed = false;
                    for (int b = 0; b < between.Length; b++)
                    {
                        if (pass[p + between[b]] == BLOCKED)
                        {
                            squeezed = true;
                            break;
                        }
                    }
                    if (squeezed)
                    {
                        continue;
                    }
                    dist[q] = (byte)next;
                    buckets[next].Add(q);
                }
            }
            bucket.Clear();
        }
        return new Field(grid, dist);
    }

    // The source's own cell, or the first open one a few above it: a source
    // placed on a floor sits on the floor's top face, which rounds into the
    // floor voxel at worst. Failing that, an open neighbour — a wall-mounted
    // torch's origin can sit inside the wall it hangs on.
    private static int FindSourceCell(Grid grid)
    {
        for (int up = 0; up <= SOURCE_SEARCH_UP; up++)
        {
            int i = grid.IndexOf(grid.Origin.X, grid.Origin.Y + up, grid.Origin.Z);
            if (i >= 0 && grid.Pass[i] != BLOCKED)
            {
                return i;
            }
        }
        foreach (Step step in Steps)
        {
            Vector3I n = grid.Origin + step.Offset;
            int i = grid.IndexOf(n.X, n.Y, n.Z);
            if (i >= 0 && grid.Pass[i] != BLOCKED)
            {
                return i;
            }
        }
        return -1;
    }

    private static int Delta(Vector3I o, int size)
    {
        return (o.X * size + o.Y) * size + o.Z;
    }
}
