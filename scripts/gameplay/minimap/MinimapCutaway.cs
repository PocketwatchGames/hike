using System.Collections.Generic;
using Godot;

// What the party has seen INSIDE the world: one layer per cut level, where level
// K is the world with everything from the K-th plateau up sliced off
// (GameCamera.ManualCutLevel). The shader uses a layer only for columns whose
// surface stands above the cut; everything lower is the surface map.
//
// A layer holds a cell only where the party SAW the space it shows. Hidden
// geometry is never written, so nothing drawn from here can give away a tunnel
// that has not been found.
//
// Charted as one byte per cell (ExplorationMask.Slices): the reveal in the upper
// seven bits, and WallBit when what was seen there is solid. The cell itself is
// re-derived from the voxels, so a save stores only the byte.
public class MinimapCutaway
{
    private const byte WallBit = 1;
    private const int BytesPerCell = 4; // RGBA8, the surface texture's layout

    public class Layer
    {
        // Height 0 = solid at the cut, which the shader fills with the poche.
        public byte[] Cells;
        public byte[] Exploration;
        public Image CellImage;
        public Image ExplorationImage;
        public ImageTexture CellTexture;
        public ImageTexture ExplorationTexture;
        public bool CellsDirty;
        public bool ExplorationDirty;
    }

    private readonly Dictionary<int, Layer> _layers = new();
    private readonly WorldState _world;
    private readonly MinimapTextures _surface;
    private readonly int _width;
    private readonly int _height;
    private readonly Vector2I _origin;
    private readonly int _heightBias;
    private readonly int _minY;

    public MinimapCutaway(WorldState world, MinimapTextures surface)
    {
        _world = world;
        _surface = surface;
        _width = surface.WidthPixels;
        _height = surface.HeightPixels;
        _origin = surface.WorldOriginXZ;
        _heightBias = MinimapData.HeightBias(world);
        _minY = world.Min.Y * ChunkState.SIZE;
    }

    // The voxel the cut passes through.
    private static int CutVoxelY(int level) => level * MinimapData.PlateauHeight - 1;

    // Highest surface height (top face Y) that still lies wholly below the cut.
    public static int CutSurfaceY(int level) => CutVoxelY(level);

    public Layer EnsureLayer(int level)
    {
        if (_layers.TryGetValue(level, out Layer layer))
        {
            return layer;
        }
        layer = new Layer
        {
            Cells = new byte[_width * _height * BytesPerCell],
            Exploration = new byte[_width * _height],
        };
        layer.CellImage = Image.CreateFromData(_width, _height, false, Image.Format.Rgba8, layer.Cells);
        layer.ExplorationImage = Image.CreateFromData(_width, _height, false, Image.Format.R8, layer.Exploration);
        layer.CellTexture = ImageTexture.CreateFromImage(layer.CellImage);
        layer.ExplorationTexture = ImageTexture.CreateFromImage(layer.ExplorationImage);
        _layers[level] = layer;
        return layer;
    }

    // Chart what can be seen from `footPos`, walls occluding at eye height. Open
    // ground below the cut goes to the surface chart. The rest is charted at
    // `level` and at its two neighbours wherever the viewer's own air space reaches
    // them, so a tall room doesn't blank out as the party climbs its stairs.
    public void Reveal(int level, Vector3 footPos, float radiusMeters, float innerFraction,
        ExplorationMask chart, float eyeHeight, in MinimapLos los)
    {
        if (chart == null)
        {
            return;
        }
        int px = Mathf.FloorToInt(footPos.X);
        int pz = Mathf.FloorToInt(footPos.Z);
        int footY = Mathf.FloorToInt(footPos.Y);
        int eyeY = Mathf.FloorToInt(footPos.Y + eyeHeight);
        // A crawl-height tunnel puts the eye inside its ceiling.
        while (eyeY > footY && !IsPassable(px, eyeY, pz))
        {
            eyeY--;
        }

        int size = _width * _height;
        byte[] outdoor = chart.EnsureOutdoor(size);
        int cutSurfaceY = CutSurfaceY(level);
        int r = Mathf.CeilToInt(radiusMeters);
        float outerSq = radiusMeters * radiusMeters;
        float inner = radiusMeters * Mathf.Clamp(innerFraction, 0f, 1f);
        bool reachesBelow = IsOpenBetween(px, pz, eyeY, CutVoxelY(level - 1));
        bool reachesAbove = IsOpenBetween(px, pz, eyeY, CutVoxelY(level + 1));

        for (int dz = -r; dz <= r; dz++)
        {
            for (int dx = -r; dx <= r; dx++)
            {
                int distSq = dx * dx + dz * dz;
                int x = px + dx - _origin.X;
                int z = pz + dz - _origin.Y;
                if (distSq > outerSq || x < 0 || z < 0 || x >= _width || z >= _height)
                {
                    continue;
                }
                int wx = px + dx;
                int wz = pz + dz;
                float fogDepth = 0f;
                if (los.Enabled && !ComputeVisibility(footPos.X, footPos.Z, eyeY, wx, wz, los, out fogDepth))
                {
                    continue;
                }
                float falloff = MinimapTextures.RevealFalloff(
                    MinimapTextures.FoggedDistance(Mathf.Sqrt(distSq), fogDepth, radiusMeters), inner, radiusMeters);
                byte target = (byte)Mathf.Clamp((int)(falloff * 255f), 0, 255);
                if (target == 0)
                {
                    continue;
                }
                int index = z * _width + x;
                if (_surface.GetHeightAtWorld(wx, wz) <= cutSurfaceY)
                {
                    _surface.RevealIndex(index, target, outdoor);
                    continue;
                }
                bool wall = !IsPassable(wx, eyeY, wz);
                RevealCell(level, index, wx, wz, eyeY, target, wall, chart);
                if (reachesBelow)
                {
                    RevealCell(level - 1, index, wx, wz, eyeY, target, wall, chart);
                }
                if (reachesAbove)
                {
                    RevealCell(level + 1, index, wx, wz, eyeY, target, wall, chart);
                }
            }
        }
    }

    private void RevealCell(int level, int index, int wx, int wz, int eyeY, byte target, bool wall,
        ExplorationMask chart)
    {
        byte reveal = (byte)(target & ~WallBit);
        if (reveal == 0)
        {
            return;
        }
        byte[] buffer = chart.EnsureSlice(level, _width * _height);
        byte existing = buffer[index];
        bool charted = IsCharted(existing);
        bool existingWall = (existing & WallBit) != 0;
        // Seen at least this well already, and a floor is never demoted to a wall.
        if (charted && (existing & ~WallBit) >= reveal && (wall || !existingWall))
        {
            return;
        }
        if (!wall)
        {
            // Only the space the sightline ran through: another one at this level,
            // above or below it behind rock, has not been seen.
            if (!TryFindSpace(level, wx, wz, out int spaceTopY) || !IsOpenBetween(wx, wz, spaceTopY, eyeY))
            {
                return;
            }
        }
        bool nowWall = wall && (!charted || existingWall);
        byte next = (byte)(Mathf.Max(existing & ~WallBit, reveal) | (nowWall ? WallBit : 0));
        buffer[index] = next;
        Layer layer = EnsureLayer(level);
        if (!charted || nowWall != existingWall)
        {
            WriteCell(layer, level, index, wx, wz, nowWall);
        }
        layer.Exploration[index] = DisplayReveal(next);
        layer.ExplorationDirty = true;
    }

    private static bool IsCharted(byte value) => value > WallBit;

    // Back to a full 0..255, so a wholly seen cell samples as exactly 1.
    private static byte DisplayReveal(byte value) => IsCharted(value) ? (byte)(value | WallBit) : (byte)0;

    private bool IsPassable(int wx, int wy, int wz) => !Blocks.IsSolid(_world.GetBlockWorld(wx, wy, wz));

    private bool IsOpenBetween(int wx, int wz, int y0, int y1)
    {
        int top = Mathf.Max(y0, y1);
        for (int y = Mathf.Min(y0, y1); y <= top; y++)
        {
            if (!IsPassable(wx, y, wz))
            {
                return false;
            }
        }
        return true;
    }

    // The highest air space at `level` a body fits in: the one the cut opens, or —
    // where its ceiling hangs below the cut — the first within a plateau under it,
    // so a low tunnel still reads as a tunnel rather than as the rock above it.
    private bool TryFindSpace(int level, int wx, int wz, out int topY)
    {
        int cutY = CutVoxelY(level);
        for (int y = cutY; y > cutY - MinimapData.PlateauHeight; y--)
        {
            if (IsPassable(wx, y, wz) && IsPassable(wx, y - 1, wz))
            {
                topY = y;
                return true;
            }
        }
        topY = 0;
        return false;
    }

    private void WriteCell(Layer layer, int level, int index, int wx, int wz, bool wall)
    {
        ushort height = 0;
        byte tile = 0;
        if (!wall && TryFindSpace(level, wx, wz, out int y))
        {
            while (y >= _minY && Blocks.IsEmpty(_world.GetBlockWorld(wx, y, wz)))
            {
                y--;
            }
            if (y >= _minY)
            {
                height = (ushort)(y + 1 - _heightBias);
                tile = MinimapData.PackTile(_world.GetBlockWorld(wx, y, wz),
                    _world.GetOverlayIdWorld(wx, y, wz), _world.GetOverlayFacesWorld(wx, y, wz));
            }
        }
        int offset = index * BytesPerCell;
        layer.Cells[offset + 0] = (byte)(height & 0xFF);
        layer.Cells[offset + 1] = (byte)(height >> 8);
        layer.Cells[offset + 2] = tile;
        layer.Cells[offset + 3] = 0;
        layer.CellsDirty = true;
    }

    // 2D raymarch toward the cell at eye height: a solid voxel blocks, and the fog
    // crossed adds up as in the outdoor viewshed. Stops short of the target so a wall
    // doesn't hide its own face.
    private bool ComputeVisibility(float eyeX, float eyeZ, int eyeY, int wx, int wz, in MinimapLos los,
        out float fogDepth)
    {
        fogDepth = 0f;
        float dx = wx + 0.5f - eyeX;
        float dz = wz + 0.5f - eyeZ;
        float dist = Mathf.Sqrt(dx * dx + dz * dz);
        if (dist < 1.5f)
        {
            return true;
        }
        float step = Mathf.Max(los.StepMeters, dist / MinimapData.LosMaxStepsPerRay);
        float nx = dx / dist;
        float nz = dz / dist;
        bool fogOn = los.FogFullBlockMeters > 0f;
        for (float t = step; t < dist - 0.5f; t += step)
        {
            int sx = Mathf.FloorToInt(eyeX + nx * t);
            int sz = Mathf.FloorToInt(eyeZ + nz * t);
            // The last sample can land in the target column itself.
            if (sx == wx && sz == wz)
            {
                break;
            }
            if (!IsPassable(sx, eyeY, sz))
            {
                return false;
            }
            if (fogOn)
            {
                fogDepth += _world.GetFogWorld(sx, eyeY, sz) / 255f * step / los.FogFullBlockMeters;
            }
        }
        return true;
    }

    // Reseed every layer from the chart.
    public void Rebuild(ExplorationMask chart)
    {
        foreach (Layer layer in _layers.Values)
        {
            System.Array.Clear(layer.Exploration);
            layer.ExplorationDirty = true;
        }
        if (chart == null)
        {
            return;
        }
        foreach (KeyValuePair<int, byte[]> kv in chart.Slices)
        {
            if (kv.Value.Length != _width * _height)
            {
                continue;
            }
            Layer layer = EnsureLayer(kv.Key);
            for (int i = 0; i < kv.Value.Length; i++)
            {
                byte value = kv.Value[i];
                if (!IsCharted(value))
                {
                    continue;
                }
                layer.Exploration[i] = DisplayReveal(value);
                WriteCell(layer, kv.Key, i, _origin.X + i % _width, _origin.Y + i / _width, (value & WallBit) != 0);
            }
        }
    }

    // A runtime voxel write: re-derive the charted cells over it.
    public void RefreshColumns(List<Vector3I> changed, ExplorationMask chart)
    {
        if (chart == null)
        {
            return;
        }
        foreach (Vector3I voxel in changed)
        {
            int x = voxel.X - _origin.X;
            int z = voxel.Z - _origin.Y;
            if (x < 0 || z < 0 || x >= _width || z >= _height)
            {
                continue;
            }
            int index = z * _width + x;
            foreach (KeyValuePair<int, Layer> kv in _layers)
            {
                if (chart.Slices.TryGetValue(kv.Key, out byte[] buffer) && index < buffer.Length
                    && IsCharted(buffer[index]))
                {
                    WriteCell(kv.Value, kv.Key, index, voxel.X, voxel.Z, (buffer[index] & WallBit) != 0);
                }
            }
        }
    }

    // The `reveal_map` cheat: chart every level the world has an inside at.
    public void ChartEverything(ExplorationMask chart)
    {
        int highest = int.MinValue;
        for (int i = 0; i < _width * _height; i++)
        {
            highest = Mathf.Max(highest, _surface.GetHeightAtWorld(_origin.X + i % _width, _origin.Y + i / _width));
        }
        int first = Mathf.FloorToInt((float)_minY / MinimapData.PlateauHeight) + 1;
        for (int level = first; CutSurfaceY(level) < highest; level++)
        {
            byte[] buffer = chart.EnsureSlice(level, _width * _height);
            for (int i = 0; i < buffer.Length; i++)
            {
                int wx = _origin.X + i % _width;
                int wz = _origin.Y + i / _width;
                if (_surface.GetHeightAtWorld(wx, wz) > CutSurfaceY(level))
                {
                    buffer[i] = TryFindSpace(level, wx, wz, out _)
                        ? (byte)(byte.MaxValue & ~WallBit)
                        : byte.MaxValue;
                }
            }
        }
    }

    // Uploads whole textures (ImageTexture has no region update).
    public void Flush()
    {
        foreach (Layer layer in _layers.Values)
        {
            if (layer.CellsDirty)
            {
                layer.CellImage.SetData(_width, _height, false, Image.Format.Rgba8, layer.Cells);
                layer.CellTexture.Update(layer.CellImage);
                layer.CellsDirty = false;
            }
            if (layer.ExplorationDirty)
            {
                layer.ExplorationImage.SetData(_width, _height, false, Image.Format.R8, layer.Exploration);
                layer.ExplorationTexture.Update(layer.ExplorationImage);
                layer.ExplorationDirty = false;
            }
        }
    }
}
