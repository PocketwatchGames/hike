using Godot;

// Pure helpers that turn a single ChunkState into the minimap's per-pixel
// data — no GPU, no allocations beyond the output buffers the caller supplies.
//
// One pass:
//   GenerateSurfaceRow  — overworld heightmap contribution at OutdoorMetersPerPixel
//                         (1m/pixel → 16x16 pixels per chunk).
//
// Caller is responsible for monotonic merging across chunks (the same column
// may be updated by multiple vertically-stacked chunk loads — only the highest
// surface should win) and for stamping prop-sourced foliage on top of the
// detail-scatter foliage this pass produces.
public static class MinimapData
{
    // 1 meter per outdoor minimap pixel → 16x16 pixels per chunk. Must divide
    // ChunkState.SIZE evenly so chunk boundaries stay pixel-aligned.
    //
    // Per-VOXEL, and it has to be: the map draws a line on any elevation step of
    // 1 m, and at 2 m/pixel that step does not exist in the data to draw on — a
    // cell took the MAX of its 2x2 block, so a one-metre rise vanished into its
    // neighbour. The cost is 4x the outdoor surface + exploration buffers, which
    // is ~1.2 MB on the shipped world and grows with world AREA; a
    // streaming-scale world wants these paged rather than global.
    public const int OutdoorMetersPerPixel = 1;
    public const int OutdoorPixelsPerChunk = ChunkState.SIZE / OutdoorMetersPerPixel;
    public const int OutdoorPixelsPerChunkSq = OutdoorPixelsPerChunk * OutdoorPixelsPerChunk;

    // Metres between cut levels. Matches GameCamera.PLATEAU_STEP, the building-floor
    // and cave-stratum cadence the camera cuts on.
    public const int PlateauHeight = 4;

    // Sentinel: no surface contribution from this chunk for this column.
    // Caller's monotonic merge treats Height = 0 as "skip" so a higher chunk's
    // contribution (even just 1) overrides it.
    public const ushort NoSurfaceHeight = 0;

    // Heights are stored BIASED by the world's lowest voxel Y, as
    // `worldY + 1 - heightBias`, so the stored value is always >= 1 and 0 stays
    // free as the no-surface sentinel.
    //
    // The bias exists because the world has negative chunk Y (WorldGen's
    // FitVerticalExtent sizes the vertical extent to the terrain and digs
    // undergroundDepthVoxels below it). Storing a raw negative worldY in a ushort
    // wraps it to ~65520, and since the caller's merge keeps the HIGHEST value,
    // one underground chunk then outranks every real surface in the world and
    // flattens the entire heightmap to a constant.
    //
    // Nothing in the shader needs to know: every term it computes is either a
    // difference between heights (contour is_step, fwidth) or a comparison
    // against reference_elevation, which Minimap biases identically. Callers that
    // want an absolute world Y go through MinimapTextures.GetHeightAtWorld, which
    // removes the bias.
    public static int HeightBias(WorldState world) => world.Min.Y * ChunkState.SIZE;

    // Cap on samples marched along a single line-of-sight ray. Keeps per-ray
    // cost O(1) regardless of reveal radius — the march step grows with
    // distance so a huge bird's-eye disk costs the same per cell as a small one.
    public const int LosMaxStepsPerRay = 24;

    public struct SurfaceCell
    {
        // World Y of the top face (= Y_topSolid + 1). 0 = no surface.
        public ushort Height;
        // Resolved tile layer id (0..BlockCatalog.MAX_ATLAS_LAYERS-1).
        // Indexed into the BlockSurfaceCatalog-driven tile LUT at render time
        // (see Minimap.BuildTileLutTexture).
        public byte TileId;
        // Detail-scatter foliage stamp. 0 = none. Caller resolves priority
        // against existing pixel state via MinimapFoliageColors.
        public byte FoliageId;
    }

    // Generate the overworld surface contribution from `chunk`. Each output
    // cell covers a OutdoorMetersPerPixel x OutdoorMetersPerPixel block of
    // voxels in plan; the cell takes the max-height column in the block (so
    // pillars / cliff edges read crisp) and the tile + foliage of that
    // winning column.
    //
    // `detailPalette` is the active world's detail palette (the deduplicated
    // set of DefaultDetail groups across all terrains, uploaded via
    // ChunkMesh.SetDetailGroups); null is allowed — foliage stays 0 in
    // that case.
    //
    // Pure-air and pure-water chunks contribute nothing (output zeroed) since
    // they don't define an air/ground or air/water boundary themselves.
    public static void GenerateSurfaceRow(
        ChunkState chunk,
        DetailGroupData[] detailPalette,
        SurfaceCell[] output,
        int heightBias)
    {
        if (output.Length < OutdoorPixelsPerChunkSq)
        {
            GD.PushError($"MinimapData.GenerateSurfaceRow: output too small ({output.Length} < {OutdoorPixelsPerChunkSq})");
            return;
        }

        for (int i = 0; i < OutdoorPixelsPerChunkSq; i++)
        {
            output[i] = default;
        }

        ChunkState.EChunkFill fill = chunk.GetFill(out int pureType);
        int chunkBaseY = chunk.ChunkCoord.Y * ChunkState.SIZE;

        if (fill == ChunkState.EChunkFill.Pure)
        {
            // Pure-air alone contributes nothing — it is sky, and the surface
            // is in some chunk below. Pure WATER does contribute its top face,
            // exactly as pure rock does: where a body is deep enough to fill a
            // chunk and the chunk above it is pure air, the two used to cancel
            // and the map came back with a hole over the water instead of a
            // surface. Anything real above still out-ranks it in the caller's
            // monotonic merge.
            if (pureType == Blocks.AirId)
            {
                return;
            }

            // Pure non-air (rock, terrain, a chunk-deep body of water): the top
            // face of this chunk is the surface contribution. A higher chunk
            // above will out-rank it via the caller's monotonic merge.
            int topWorldY = chunkBaseY + ChunkState.SIZE - 1;
            int height = topWorldY + 1 - heightBias;
            int pureTerrainId = chunk.GetTerrainId(0, ChunkState.SIZE - 1, 0);
            byte tileId = (byte)ResolveSurfaceTileId(pureType);
            var cell = new SurfaceCell
            {
                Height = (ushort)height,
                TileId = tileId,
                FoliageId = 0,
            };
            for (int i = 0; i < OutdoorPixelsPerChunkSq; i++)
            {
                output[i] = cell;
            }
            return;
        }

        // Mixed: per-column scan inside this chunk.
        for (int pz = 0; pz < OutdoorPixelsPerChunk; pz++)
        {
            for (int px = 0; px < OutdoorPixelsPerChunk; px++)
            {
                ushort bestHeight = 0;
                byte bestTile = 0;
                byte bestFoliage = 0;

                for (int dz = 0; dz < OutdoorMetersPerPixel; dz++)
                {
                    for (int dx = 0; dx < OutdoorMetersPerPixel; dx++)
                    {
                        int x = px * OutdoorMetersPerPixel + dx;
                        int z = pz * OutdoorMetersPerPixel + dz;

                        // Top-down scan: first non-air voxel is this column's surface.
                        for (int y = ChunkState.SIZE - 1; y >= 0; y--)
                        {
                            int v = chunk.Voxels[x, y, z];
                            if (v == Blocks.AirId)
                            {
                                continue;
                            }
                            int worldY = chunkBaseY + y;
                            ushort height = (ushort)(worldY + 1 - heightBias);
                            if (height > bestHeight)
                            {
                                int TerrainId = chunk.GetTerrainId(x, y, z);
                                bestHeight = height;
                                bestTile = (byte)ResolveSurfaceTileId(v);
                                bestFoliage = ResolveFoliageId(chunk, detailPalette, x, y, z);
                            }
                            break;
                        }
                    }
                }

                output[pz * OutdoorPixelsPerChunk + px] = new SurfaceCell
                {
                    Height = bestHeight,
                    TileId = bestTile,
                    FoliageId = bestFoliage,
                };
            }
        }
    }

    // What CATEGORY this voxel reads as. The in-game maps show five of them
    // (road / terrain / water / stone / prop) rather than a colour per material:
    // a player reading the map wants to know where the road, the water, the
    // buildings and the things they cannot walk through are, not which of five
    // soils is underfoot. Biome is carried by region labels and by the world.
    //
    // Two things this deliberately does NOT consult:
    //
    // - The voxel's OVERLAY. Overlays are surface detail — moss, climb growth,
    //   a water film — and letting one win made detail read as a different
    //   material: moss is stamped on ~16% of surface voxels and painted every
    //   one of them dark green instead of the ground it grows on. It cannot be
    //   fixed by giving the overlay a colour either, since one moss layer covers
    //   grass, forest soil AND cave limestone.
    // - BlockData.minimapColor. That is the world-map PAINTER's per-material
    //   view, which wants marsh and desert to differ. Different question.
    public static int ResolveSurfaceTileId(int type)
    {
        BlockData block = BlockCatalog.Active.GetById(type);
        return block != null ? (int)block.minimapCategory : (int)EMinimapCategory.Terrain;
    }

    // DetailGroup is 1-based — 0 means "no scatter painted on this voxel".
    // Returns 0 if the voxel has no scatter, the palette is missing, or the
    // resolved DetailGroupData has MinimapFoliageId = 0 (group opted out of
    // appearing on the minimap).
    private static byte ResolveFoliageId(ChunkState chunk, DetailGroupData[] palette, int x, int y, int z)
    {
        // Detail scatter (grass tufts, pebbles) is not one of the five
        // categories and is not collidable, so it no longer marks the map — it
        // was a third green tone over ordinary ground. The foliage channel now
        // carries ONLY the collidable-prop stamps the prop pass writes.
        return 0;
    }
}

// Immutable tuning bundle for map-reveal line-of-sight, built once per reveal
// tick from the Minimap node's [Export]s and threaded down into the reveal
// passes. Keeps the reveal methods from taking six loose float params.
public readonly struct MinimapLos
{
    // Master toggle. When false the reveal passes fall back to plain filled disks.
    public readonly bool Enabled;
    // Height of the sightline origin above the player's feet, in meters. This is
    // the main generosity knob: a higher eye looks down over small rises, so a
    // 2 m hillock never casts a map shadow — only terrain taller than roughly
    // this height above the player starts occluding.
    public readonly float EyeHeightMeters;
    // Vertical soft-shadow band, in meters. A target column is fully charted
    // once it reaches the occluder's horizon line and fades to hidden over this
    // many meters below it — wider = softer, more forgiving shadow edges.
    public readonly float ForgivenessMeters;
    // Base spacing between samples marched along a sightline. The effective step
    // grows with distance so no ray exceeds LosMaxStepsPerRay samples.
    public readonly float StepMeters;
    // Meters of maximum-density (255) volumetric fog along a sightline needed to
    // fully hide the far end. <= 0 disables fog's effect on reveal.
    public readonly float FogFullBlockMeters;

    public MinimapLos(bool enabled, float eyeHeightMeters, float forgivenessMeters, float stepMeters, float fogFullBlockMeters)
    {
        Enabled = enabled;
        EyeHeightMeters = eyeHeightMeters;
        ForgivenessMeters = Mathf.Max(forgivenessMeters, 0.01f);
        StepMeters = Mathf.Max(stepMeters, 0.5f);
        FogFullBlockMeters = fogFullBlockMeters;
    }
}
