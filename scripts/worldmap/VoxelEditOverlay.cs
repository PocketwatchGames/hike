using Godot;

// Per-column summaries of a document's voxel layer: the highest and lowest
// edited voxel, the highest voxel holding water, and the runs of OPEN water
// (water in a voxel that is not solid) up the column.
//
// It exists purely so a query does not have to scan a column to bedrock to learn
// that nothing was ever carved into it — which is what every cutaway and surface
// query would otherwise do, per texel, per rebuild.
//
// The second cache with an invalidation protocol (see TerrainField): the mask is
// the truth and these extents are a summary of it, so anything that writes the
// mask owes this a Note, and anything that rewrites it wholesale — an undo
// restore, a resize — owes it an InvalidateAll.
public class VoxelEditOverlay
{
    private readonly WorldMapState Map;

    private int[,] _topEdit;
    private int[,] _botEdit;
    private int[,] _waterTop;

    // Each column's runs of open water as (bottom, top) pairs in world Y, lowest
    // first; index pz * ImageWidth + px, null until a query needs it. What
    // OpenWaterTopOver reads instead of stepping up the column a voxel at a
    // time — that walk ran for every cell of every display rebuild, and three
    // times per cell for the outlines, which made it most of what one cost.
    //
    // Solidity also depends on the terrain height, which this is never told
    // about (TerrainField has its own invalidation), so each column records the
    // height it was built against and is rebuilt when that has moved.
    private int[][] _wetRuns;
    private int[] _wetBuiltAt;
    private readonly System.Collections.Generic.List<int> _scratch = new();

    public VoxelEditOverlay(WorldMapState map)
    {
        Map = map;
    }

    // Highest edited voxel in the column, or below the world floor for none.
    public int Top(int px, int pz)
    {
        EnsureTopEdits();
        return _topEdit[px, pz];
    }

    // Lowest edited voxel in the column, or int.MaxValue for none.
    public int Bottom(int px, int pz)
    {
        EnsureTopEdits();
        return _botEdit[px, pz];
    }

    // Highest voxel holding water, open or buried, or below the world floor for
    // none. What WorldMapState.WaterSurface answers: the top of the column's water.
    public int WaterTop(int px, int pz)
    {
        EnsureTopEdits();
        return _waterTop[px, pz];
    }

    // The top of the open water standing on `floorY`: the last voxel of the run
    // directly above it, or floorY where none stands there. Columns are already
    // clamped to the map.
    public int OpenWaterTopOver(int px, int pz, int floorY)
    {
        int[] runs = WetRuns(px, pz);
        int y = floorY + 1;
        for (int i = 0; i < runs.Length; i += 2)
        {
            if (y < runs[i])
            {
                break;
            }
            if (y <= runs[i + 1])
            {
                return runs[i + 1];
            }
        }
        return floorY;
    }

    private int[] WetRuns(int px, int pz)
    {
        EnsureTopEdits();
        int i = pz * Map.Data.ImageWidth + px;
        int th = Map.TerrainHeight(px, pz);
        int[] runs = _wetRuns[i];
        if (runs != null && _wetBuiltAt[i] == th)
        {
            return runs;
        }
        runs = BuildWetRuns(px, pz, th);
        _wetRuns[i] = runs;
        _wetBuiltAt[i] = th;
        return runs;
    }

    // SolidAt's rule read straight off the mask, over only the part of the
    // column that can hold open water: nothing above its water top, and in a
    // column nobody has edited, nothing at or under its terrain.
    private int[] BuildWetRuns(int px, int pz, int th)
    {
        int minY = Map.Data.WorldMinY;
        int top = _waterTop[px, pz];
        bool edited = _topEdit[px, pz] >= minY;
        int from = edited ? minY : Mathf.Max(minY, th + 1);
        if (top < from)
        {
            return System.Array.Empty<int>();
        }
        _scratch.Clear();
        int start = int.MinValue;
        for (int wy = from; wy <= top; wy++)
        {
            uint cell = Map.Tunnels[px, wy - minY, pz];
            byte edit = WorldMapState.EditOf(cell);
            bool solid = edit == WorldMapState.EditAdd || (edit != WorldMapState.EditCarve && wy <= th);
            bool wet = !solid && WorldMapState.HasWaterBits(cell);
            if (wet && start == int.MinValue)
            {
                start = wy;
            }
            else if (!wet && start != int.MinValue)
            {
                _scratch.Add(start);
                _scratch.Add(wy - 1);
                start = int.MinValue;
            }
        }
        if (start != int.MinValue)
        {
            _scratch.Add(start);
            _scratch.Add(top);
        }
        return _scratch.Count == 0 ? System.Array.Empty<int>() : _scratch.ToArray();
    }

    // Fold one just-written water flag into the summary.
    public void NoteWater(int px, int pz, int wy, bool hasWater)
    {
        EnsureTopEdits();
        _wetRuns[pz * Map.Data.ImageWidth + px] = null;
        if (hasWater)
        {
            _waterTop[px, pz] = Mathf.Max(_waterTop[px, pz], wy);
            return;
        }
        if (_waterTop[px, pz] != wy)
        {
            return;
        }
        int top = Map.Data.WorldMinY - 1;
        for (int y = wy - Map.Data.WorldMinY - 1; y >= 0; y--)
        {
            if (WorldMapState.HasWaterBits(Map.Tunnels[px, y, pz]))
            {
                top = Map.Data.WorldMinY + y;
                break;
            }
        }
        _waterTop[px, pz] = top;
    }

    // Fold one just-written edit into the extents.
    public void Note(int px, int pz, int wy, byte edit)
    {
        EnsureTopEdits();
        _wetRuns[pz * Map.Data.ImageWidth + px] = null;
        if (edit != WorldMapState.EditNone)
        {
            _topEdit[px, pz] = Mathf.Max(_topEdit[px, pz], wy);
            _botEdit[px, pz] = Mathf.Min(_botEdit[px, pz], wy);
            return;
        }
        if (_topEdit[px, pz] != wy && _botEdit[px, pz] != wy)
        {
            return;
        }
        // Only a column that just lost its highest or lowest edit rescans, and
        // only its own height.
        int top = Map.Data.WorldMinY - 1;
        int bot = int.MaxValue;
        for (int y = 0; y < Map.Data.VoxelHeight; y++)
        {
            if (WorldMapState.EditOf(Map.Tunnels[px, y, pz]) != WorldMapState.EditNone)
            {
                top = Map.Data.WorldMinY + y;
                bot = Mathf.Min(bot, top);
            }
        }
        _topEdit[px, pz] = top;
        _botEdit[px, pz] = bot;
    }

    // Anything that rewrites the mask wholesale drops the summary instead of
    // maintaining it.
    public void InvalidateAll()
    {
        _topEdit = null;
    }

    private void EnsureTopEdits()
    {
        if (_topEdit != null)
        {
            return;
        }
        _topEdit = new int[Map.Data.ImageWidth, Map.Data.ImageHeight];
        _botEdit = new int[Map.Data.ImageWidth, Map.Data.ImageHeight];
        _waterTop = new int[Map.Data.ImageWidth, Map.Data.ImageHeight];
        _wetRuns = new int[Map.Data.ImageWidth * Map.Data.ImageHeight][];
        _wetBuiltAt = new int[Map.Data.ImageWidth * Map.Data.ImageHeight];
        int floor = Map.Data.WorldMinY - 1;
        for (int px = 0; px < Map.Data.ImageWidth; px++)
        {
            for (int pz = 0; pz < Map.Data.ImageHeight; pz++)
            {
                _topEdit[px, pz] = floor;
                _botEdit[px, pz] = int.MaxValue;
                _waterTop[px, pz] = floor;
            }
        }
        // In the mask's own memory order (ly is its middle index), scanning UP so
        // the last write per column is its highest edit. The obvious loop —
        // per column, downward until something is found — walks the array
        // against its stride and touches every one of its ~7M bytes as a cache
        // miss.
        for (int px = 0; px < Map.Data.ImageWidth; px++)
        {
            for (int ly = 0; ly < Map.Data.VoxelHeight; ly++)
            {
                for (int pz = 0; pz < Map.Data.ImageHeight; pz++)
                {
                    uint cell = Map.Tunnels[px, ly, pz];
                    if (cell == 0)
                    {
                        continue;
                    }
                    if (WorldMapState.EditOf(cell) != WorldMapState.EditNone)
                    {
                        _topEdit[px, pz] = Map.Data.WorldMinY + ly;
                        _botEdit[px, pz] = Mathf.Min(_botEdit[px, pz], Map.Data.WorldMinY + ly);
                    }
                    if (WorldMapState.HasWaterBits(cell))
                    {
                        _waterTop[px, pz] = Map.Data.WorldMinY + ly;
                    }
                }
            }
        }
    }
}
