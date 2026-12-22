using System;
using System.Collections.Generic;
using Godot;

// One chunk's rolled wildlife for one rest epoch: every rolled row of every
// spot's set, at the row's own area rate scaled by the spot's painted density.
// A pure function of (RunSeed, epoch, chunk) and the world's baked spots, so a
// load reproduces the population the wake had and nothing about it is saved.
// See docs/wildlife-population.md.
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
