using Godot;

// One place a rolled creature or forage item may stand, baked per chunk
// (ChunkState.SpawnSpots) by SpawnSpotPass. A chunk's population is rolled from
// its own spots alone, so nothing here may point outside the chunk.
// See docs/wildlife-population.md.
public readonly struct SpawnSpot
{
    // Painted density of 100% — the row's authored rate. 255 is 300%.
    public const int DENSITY_UNIT = 85;
    public const int MAX_HEADROOM = 15;

    // Chunk-local cell, (x * SIZE + y) * SIZE + z: the air voxel a body stands
    // in, or the top water voxel a swimmer floats in.
    public readonly ushort Cell;
    public readonly ESpawnBand Band;
    public readonly bool UnderRock;
    // 1-based index into WorldState.SpawnSets.
    public readonly byte SetSlot;
    // Added to a species' base level, then clamped to WorldState.MobLevelCap.
    public readonly byte Level;
    public readonly byte Density;
    // Non-solid voxels from Cell upward, capped at MAX_HEADROOM.
    public readonly byte Headroom;

    public SpawnSpot(ushort cell, ESpawnBand band, bool underRock, byte setSlot, byte level, byte density, byte headroom)
    {
        Cell = cell;
        Band = band;
        UnderRock = underRock;
        SetSlot = setSlot;
        Level = level;
        Density = density;
        Headroom = headroom;
    }

    public float DensityScale => Density / (float)DENSITY_UNIT;

    public static ushort PackCell(int x, int y, int z)
    {
        return (ushort)((x * ChunkState.SIZE + y) * ChunkState.SIZE + z);
    }

    public Vector3I LocalCell()
    {
        int z = Cell % ChunkState.SIZE;
        int y = Cell / ChunkState.SIZE % ChunkState.SIZE;
        int x = Cell / (ChunkState.SIZE * ChunkState.SIZE);
        return new Vector3I(x, y, z);
    }

    public static byte EncodeDensity(float density)
    {
        return (byte)Mathf.Clamp(Mathf.RoundToInt(density * DENSITY_UNIT), 0, 255);
    }
}
