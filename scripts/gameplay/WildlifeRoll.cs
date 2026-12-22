using System;
using System.Collections.Generic;
using Godot;

// One forage slot: a forage row of the set on one chunk's spot, which is where
// it stands until it is first taken. Stable for one bake of a world, which is
// all a save is bound to.
public readonly record struct ForageSlotKey(Vector3I Chunk, int Spot, int Row);

// A forage slot's entity as placed: which slot, and how long it takes to come
// back once taken.
public readonly record struct ForageSlot(ForageSlotKey Key, int RegrowDays);

// One chunk's rolled wildlife for one rest epoch: every rolled row of every
// spot's set, at the row's own area rate scaled by the spot's painted density.
// A pure function of (RunSeed, epoch, chunk) and the world's baked spots, so a
// load reproduces the population the wake had and nothing about it is saved.
// The chunk's forage slots (PlaceForage) come off the same spots. See
// docs/wildlife-population.md.
//
// The entries spawn through their ordinary TrySpawn, on a context answered off
// the chunk's own spots: a group scatters its members only onto spots of the
// anchor's chunk, on the anchor's side of the waterline.
public sealed class WildlifeRoll
{
    public struct Stats
    {
        public int Spots;
        // Rows whose area roll hit.
        public int Hits;
        // Hits whose entry's own gates refused the spot (flatness, spacing,
        // the body not fitting).
        public int Refused;
        // Spots skipped for standing inside the keep-out around home.
        public int KeptOut;
    }

    private const int SEED_SALT = 0x57494C44;
    private const int FORAGE_SALT = 0x464F5247;
    // Spots a moved forage slot tries before it gives up until the next load.
    private const int MAX_FORAGE_TRIES = 8;
    // How far up or down a group member may land from its anchor's spot.
    private const int MAX_MEMBER_RISE = 4;

    private readonly WorldState _ws;
    private readonly SpawnSpot[] _spots;
    private readonly int _baseX;
    private readonly int _baseY;
    private readonly int _baseZ;
    private readonly SpawnContext _context;
    // Spot indices by chunk-local column, built the first time a group asks.
    private List<int>[] _byColumn;
    private bool _anchorSubmerged;
    private int _anchorY;
    private int _anchorLevel;

    private WildlifeRoll(WorldState ws, Vector3I coord, SpawnSpot[] spots)
    {
        _ws = ws;
        _spots = spots;
        _baseX = coord.X * ChunkState.SIZE;
        _baseY = coord.Y * ChunkState.SIZE;
        _baseZ = coord.Z * ChunkState.SIZE;
        int cap = ws.MobLevelCap;
        _context = new SpawnContext
        {
            SurfaceYAt = (wx, wz) => SpotYAt(wx, wz) - 1,
            IsValidColumn = (wx, wz) => FindSpot(wx, wz) >= 0,
            IsFlatColumn = IsFlatColumn,
            MobLevelOverride = (pos, baseLevel) => Mathf.Clamp(baseLevel + LevelAt(pos), 0, cap),
            ForgeLevelOverride = pos => Mathf.Clamp(LevelAt(pos), 0, cap),
        };
    }

    // Files the chunk's rolled entities into `ws` (tagged Rolled). Every entity
    // it files is also added to `sink` when one is given.
    public static Stats Roll(WorldState ws, Vector3I coord, int epoch, Vector3 keepOutCenter, float keepOutRadius,
        List<EntitySimState> sink = null)
    {
        Stats stats = default;
        SpawnSpot[] spots = ws.GetChunk(coord)?.SpawnSpots;
        SpawnListData[] sets = ws.SpawnSets;
        if (spots == null || sets == null || sets.Length == 0)
        {
            return stats;
        }
        var roll = new WildlifeRoll(ws, coord, spots);
        int seed = TerrainMath.DeriveSeed(TerrainMath.DeriveSeed(ws.RunSeed ^ SEED_SALT, epoch),
            TerrainMath.DeriveSeed(TerrainMath.DeriveSeed(coord.X, coord.Y), coord.Z));
        float keepOutSq = keepOutRadius * keepOutRadius;

        List<EntitySimState> outerRecording = ws.RecordingAdds;
        bool outerTagging = ws.TaggingRolled;
        ws.RecordingAdds = sink;
        ws.TaggingRolled = true;
        try
        {
            for (int i = 0; i < spots.Length; i++)
            {
                SpawnSpot spot = spots[i];
                if (spot.SetSlot == 0 || spot.SetSlot > sets.Length)
                {
                    continue;
                }
                SpawnListRow[] rows = sets[spot.SetSlot - 1]?.RowsFlat;
                if (rows == null)
                {
                    continue;
                }
                stats.Spots++;
                Vector3I local = spot.LocalCell();
                int wy = roll._baseY + local.Y;
                bool submerged = spot.Band == ESpawnBand.Submerged;
                // A swimmer anchors INSIDE the top water voxel so its feet
                // sample water on the first tick (as both bakes anchor it).
                var pos = new Vector3(roll._baseX + local.X + 0.5f, submerged ? wy + 0.5f : wy,
                    roll._baseZ + local.Z + 0.5f);
                if (keepOutSq > 0f && (pos - keepOutCenter).LengthSquared() < keepOutSq)
                {
                    stats.KeptOut++;
                    continue;
                }
                float density = spot.DensityScale;
                for (int r = 0; r < rows.Length; r++)
                {
                    SpawnListRow row = rows[r];
                    if (row?.entry == null || row.squareMetersPerSpawn <= 0f || !row.SpawnsIn(spot.Band)
                        || (!spot.UnderRock && row.entry.NeedsCeiling)
                        || !SpawnSpotPass.IsRolledEntry(row.entry))
                    {
                        continue;
                    }
                    // One square metre per spot: the same area chance both bakes roll.
                    if (TerrainMath.HashFloat01(i, r, seed) * row.squareMetersPerSpawn >= density)
                    {
                        continue;
                    }
                    stats.Hits++;
                    roll._anchorSubmerged = submerged;
                    roll._anchorY = wy;
                    roll._anchorLevel = spot.Level;
                    var rng = new Random(TerrainMath.DeriveSeed(seed, i * 256 + r));
                    if (!row.TrySpawn(ws, pos, rng, roll._context))
                    {
                        stats.Refused++;
                    }
                }
            }
        }
        finally
        {
            ws.RecordingAdds = outerRecording;
            ws.TaggingRolled = outerTagging;
        }
        return stats;
    }

    // Files the chunk's ready forage slots into `ws` (tagged Rolled) and
    // records which slot each entity is in `placed`. A slot is a forage row's
    // area roll on one spot, seeded by the run and never by the epoch, so a
    // chunk's supply is fixed. One never taken (no `readyAt` entry) stands on
    // its own spot; one taken and regrown (its `readyAt` passed) stands on a
    // spot picked off the slot and its ready time among the chunk's free spots
    // that row can use; one still regrowing is absent.
    public static void PlaceForage(WorldState ws, Vector3I coord, IReadOnlyDictionary<ForageSlotKey, double> readyAt,
        double nowClock, Dictionary<EntitySimState, ForageSlot> placed)
    {
        SpawnSpot[] spots = ws.GetChunk(coord)?.SpawnSpots;
        SpawnListData[] sets = ws.SpawnSets;
        if (spots == null || sets == null || sets.Length == 0)
        {
            return;
        }
        var roll = new WildlifeRoll(ws, coord, spots);
        int seed = TerrainMath.DeriveSeed(ws.RunSeed ^ FORAGE_SALT,
            TerrainMath.DeriveSeed(TerrainMath.DeriveSeed(coord.X, coord.Y), coord.Z));
        var held = new HashSet<int>();
        var moved = new List<(ForageSlotKey key, double ready)>();
        var sink = new List<EntitySimState>();

        List<EntitySimState> outerRecording = ws.RecordingAdds;
        bool outerTagging = ws.TaggingRolled;
        ws.RecordingAdds = sink;
        ws.TaggingRolled = true;
        try
        {
            for (int i = 0; i < spots.Length; i++)
            {
                SpawnListRow[] rows = RowsOf(spots[i], sets);
                if (rows == null)
                {
                    continue;
                }
                for (int r = 0; r < rows.Length; r++)
                {
                    if (!roll.ForageFits(rows[r], spots[i])
                        || TerrainMath.HashFloat01(i, r, seed) * rows[r].squareMetersPerSpawn >= spots[i].DensityScale)
                    {
                        continue;
                    }
                    var key = new ForageSlotKey(coord, i, r);
                    if (!readyAt.TryGetValue(key, out double ready))
                    {
                        held.Add(i);
                        roll.SpawnForage(rows[r], i, key, new Random(TerrainMath.DeriveSeed(seed, i * 256 + r)), sink, placed);
                    }
                    else if (nowClock >= ready)
                    {
                        moved.Add((key, ready));
                    }
                }
            }
            // After every unmoved slot has claimed its own spot.
            foreach ((ForageSlotKey key, double ready) in moved)
            {
                SpawnListRow row = RowsOf(spots[key.Spot], sets)[key.Row];
                int pick = TerrainMath.DeriveSeed(TerrainMath.DeriveSeed(seed, key.Spot * 256 + key.Row),
                    BitConverter.DoubleToInt64Bits(ready).GetHashCode());
                for (int attempt = 0; attempt < MAX_FORAGE_TRIES; attempt++)
                {
                    int j = roll.PickForageSpot(row, spots[key.Spot].SetSlot, held,
                        TerrainMath.HashFloat01(attempt, key.Row, pick));
                    if (j < 0)
                    {
                        break;
                    }
                    held.Add(j);
                    if (roll.SpawnForage(row, j, key, new Random(TerrainMath.DeriveSeed(pick, attempt)), sink, placed))
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            ws.RecordingAdds = outerRecording;
            ws.TaggingRolled = outerTagging;
        }
    }

    private static SpawnListRow[] RowsOf(SpawnSpot spot, SpawnListData[] sets)
    {
        return spot.SetSlot == 0 || spot.SetSlot > sets.Length ? null : sets[spot.SetSlot - 1]?.RowsFlat;
    }

    private bool ForageFits(SpawnListRow row, SpawnSpot spot)
    {
        return row?.entry is IForageEntry && row.squareMetersPerSpawn > 0f && row.SpawnsIn(spot.Band)
            && (spot.UnderRock || !row.entry.NeedsCeiling);
    }

    // A free spot of the slot's own set that its row can use, weighted by
    // painted density; `u` in [0,1) picks it. -1 when there is none.
    private int PickForageSpot(SpawnListRow row, byte setSlot, HashSet<int> held, float u)
    {
        float total = 0f;
        for (int j = 0; j < _spots.Length; j++)
        {
            if (_spots[j].SetSlot == setSlot && !held.Contains(j) && ForageFits(row, _spots[j]))
            {
                total += _spots[j].DensityScale;
            }
        }
        if (total <= 0f)
        {
            return -1;
        }
        float target = u * total;
        int last = -1;
        for (int j = 0; j < _spots.Length; j++)
        {
            if (_spots[j].SetSlot == setSlot && !held.Contains(j) && ForageFits(row, _spots[j]))
            {
                last = j;
                target -= _spots[j].DensityScale;
                if (target < 0f)
                {
                    return j;
                }
            }
        }
        return last;
    }

    private bool SpawnForage(SpawnListRow row, int spotIndex, ForageSlotKey key, Random rng,
        List<EntitySimState> sink, Dictionary<EntitySimState, ForageSlot> placed)
    {
        SpawnSpot spot = _spots[spotIndex];
        Vector3I local = spot.LocalCell();
        int wy = _baseY + local.Y;
        bool submerged = spot.Band == ESpawnBand.Submerged;
        var pos = new Vector3(_baseX + local.X + 0.5f, submerged ? wy + 0.5f : wy, _baseZ + local.Z + 0.5f);
        _anchorSubmerged = submerged;
        _anchorY = wy;
        _anchorLevel = spot.Level;
        sink.Clear();
        if (!row.TrySpawn(_ws, pos, rng, _context))
        {
            return false;
        }
        var slot = new ForageSlot(key, ((IForageEntry)row.entry).RegrowDays);
        foreach (EntitySimState state in sink)
        {
            placed[state] = slot;
        }
        return sink.Count > 0;
    }

    // The spot a group member may use in this column: on the anchor's side of
    // the waterline and nearest the anchor's height, within MAX_MEMBER_RISE.
    private int FindSpot(int wx, int wz)
    {
        int lx = wx - _baseX;
        int lz = wz - _baseZ;
        if (lx < 0 || lz < 0 || lx >= ChunkState.SIZE || lz >= ChunkState.SIZE)
        {
            return -1;
        }
        if (_byColumn == null)
        {
            _byColumn = new List<int>[ChunkState.SIZE * ChunkState.SIZE];
            for (int i = 0; i < _spots.Length; i++)
            {
                Vector3I c = _spots[i].LocalCell();
                int col = c.X * ChunkState.SIZE + c.Z;
                (_byColumn[col] ??= new List<int>()).Add(i);
            }
        }
        List<int> column = _byColumn[lx * ChunkState.SIZE + lz];
        if (column == null)
        {
            return -1;
        }
        int best = -1;
        int bestRise = MAX_MEMBER_RISE + 1;
        foreach (int i in column)
        {
            if ((_spots[i].Band == ESpawnBand.Submerged) != _anchorSubmerged)
            {
                continue;
            }
            int rise = Math.Abs(_baseY + _spots[i].LocalCell().Y - _anchorY);
            if (rise < bestRise)
            {
                best = i;
                bestRise = rise;
            }
        }
        return best;
    }

    private int SpotYAt(int wx, int wz)
    {
        int i = FindSpot(wx, wz);
        return i < 0 ? _anchorY : _baseY + _spots[i].LocalCell().Y;
    }

    private int LevelAt(Vector3 pos)
    {
        int i = FindSpot(Mathf.FloorToInt(pos.X), Mathf.FloorToInt(pos.Z));
        return i < 0 ? _anchorLevel : _spots[i].Level;
    }

    // Level footing on all four sides, so a body is not seated on a step edge
    // physics could knock it off.
    private bool IsFlatColumn(int wx, int wz)
    {
        int y = SpotYAt(wx, wz);
        return IsFooting(wx + 1, y, wz) && IsFooting(wx - 1, y, wz)
            && IsFooting(wx, y, wz + 1) && IsFooting(wx, y, wz - 1);
    }

    private bool IsFooting(int wx, int y, int wz)
    {
        return Blocks.IsSolid(_ws.GetBlockWorld(wx, y - 1, wz)) && !Blocks.IsSolid(_ws.GetBlockWorld(wx, y, wz));
    }
}
