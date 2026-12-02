using Godot;

// Per-voxel non-leaky VERTICAL sky-reach in an RG8 texture, exposed via
// `sky_exposure_map`: R = ChunkState.SkyExposure, for light; G = the same as rain
// sees it (GetRainExposure: zero under a roof, holed or not). The rain and snow
// shaders sample G to clip falling drops at the true overhead-cover line (roof / overhang / cave ceiling
// / dense canopy) instead of the horizontally-leaking BFS sun mask. Stored
// 0..LightEngine.MAX_LIGHT, encoded to 0..255. See WindowedVolumeMap for the
// shared toroidal windowing.
public class SkyExposureMap : WindowedVolumeMap
{
    public SkyExposureMap(WorldState world, Vector3I centerChunk, int windowDiameterChunks)
        : base(world, centerChunk, windowDiameterChunks, ChunkState.SIZE, 2, Image.Format.Rg8)
    {
        InitialEncodeAndUpload(world);
    }

    protected override void EncodeChunkPixels(ChunkState chunk, byte[] dst)
    {
        const int cells = ChunkState.SIZE;
        for (int lz = 0; lz < cells; lz++)
        {
            for (int ly = 0; ly < cells; ly++)
            {
                int rowOffset = (lz * cells + ly) * cells;
                for (int lx = 0; lx < cells; lx++)
                {
                    int o = (rowOffset + lx) * 2;
                    dst[o] = (byte)(chunk.GetSkyExposure(lx, ly, lz) * 255 / LightEngine.MAX_LIGHT);
                    dst[o + 1] = (byte)(chunk.GetRainExposure(lx, ly, lz) * 255 / LightEngine.MAX_LIGHT);
                }
            }
        }
    }
}
