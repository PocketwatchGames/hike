using Godot;

// Paints the per-chunk region. The option row selects the region to paint; erase
// clears to none (border terrain). The raster stores slot + 1. The view shows region colours, darkened in
// ocean.
public class RegionTool : IWorldMapTool
{
    public string Name => "Region";
    public IWorldMapView View { get; }
    public float Radius { get; set; } = 24f;

    public int RegionIndex = 0;

    public RegionTool()
    {
        View = new RegionView();
    }

    public string[] Options(WorldMapState ctx)
    {
        var names = new string[ctx.RegionCount];
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = ctx.RegionName(i);
        }
        return names;
    }

    // The same colour the view washes a chunk in, so the row you pick from and
    // the map you pick for cannot disagree.
    public Color[] OptionColors(WorldMapInk ink)
    {
        var colors = new Color[ink.Map.RegionCount];
        for (int i = 0; i < colors.Length; i++)
        {
            colors[i] = WorldMapInk.RegionColor(i);
        }
        return colors;
    }

    // No 1-9: regions are a directory, so the first nine rows are an arbitrary prefix that
    // moves whenever one is added.
    public bool NumberKeys => false;

    public int OptionIndex
    {
        get => RegionIndex;
        set => RegionIndex = Mathf.Max(0, value);
    }

    public string HintText(WorldMapState ctx) => "";

    public Color CursorColor(WorldMapInk ink) => WorldMapInk.RegionColor(RegionIndex);

    public string StatusText(WorldMapState ctx, WorldMapView view) => $"Region: {ctx.RegionName(RegionIndex)}";
    public string LevelText(WorldMapState ctx, WorldMapView view) => "";

    public void BeginStroke(WorldMapState ctx, WorldMapView view, Vector2I texel, EStrokeMods mods)
    {
        // No eyedropper or constraint yet; this tool reads nothing off the map.
    }

    public void Paint(WorldMapState ctx, WorldMapView view, WorldMapBrush brush, Vector2I texel, bool erase)
    {
        if (!erase && ctx.RegionCount == 0)
        {
            return;
        }
        byte value = (byte)(erase ? 0 : Mathf.Min(RegionIndex, ctx.RegionCount - 1) + 1);

        brush.Stamp(texel, Radius, ctx.Data.ImageWidth, ctx.Data.ImageHeight, (px, pz, weight) =>
        {
            Vector2I ct = ctx.Data.ColumnTexelToChunkTexel(px, pz);
            ctx.Region.SetPixel(ct.X, ct.Y, new Color(value / 255f, 0f, 0f, 1f));
        });
    }

    // Floods whole chunks of the region under the press; RMB fills with 0.
    public WorldMapFill Fill(WorldMapState ctx, WorldMapView view, bool erase)
    {
        if (!erase && ctx.RegionCount == 0)
        {
            return null;
        }
        var value = new Color((erase ? 0 : Mathf.Min(RegionIndex, ctx.RegionCount - 1) + 1) / 255f, 0f, 0f, 1f);
        return new WorldMapFill
        {
            CellSize = ChunkState.SIZE,
            KeyAt = (px, pz) => ctx.RegionIndexAt(ctx.Data.ColumnTexelToChunkTexel(px, pz)),
            Write = (px, pz) =>
            {
                Vector2I ct = ctx.Data.ColumnTexelToChunkTexel(px, pz);
                ctx.Region.SetPixel(ct.X, ct.Y, value);
            },
        };
    }

    public Rect2I? TouchRect(WorldMapState ctx, Vector2I texel, bool erase) => null;
    public Rect2I? LastPaintRect => null;
    public Rect2I? AdjustLevel(WorldMapState ctx, int dir)
    {
        return null;
    }
}

// Region colour per chunk, unpainted chunks grey; 50% darker where the column is open ocean.
public class RegionView : IWorldMapView
{
    public ESpawnPreview PreviewLayer => ESpawnPreview.None;

    // Colour is a region index, so every step is worth a line.
    public bool ShowsAllSteps => true;
    // Water is not composited over the region wash, but it IS shown — every
    // submerged column is darkened below. That counts: the outlines follow the
    // water surface (the seabed's shape is no more readable under a flat
    // darkened wash than under an opaque blue one) and spill edges are inked,
    // so a region map answers "where does this water pour" like every other map
    // that shows water.
    public bool DrawsWater => true;

    public Color ColorAt(WorldMapInk ink, int px, int pz, in ColumnSample s)
    {
        int idx = ink.Map.RegionIndexAt(ink.Map.Data.ColumnTexelToChunkTexel(px, pz));
        Color c = idx < 0 ? WorldMapInk.UnpaintedChunkColor : WorldMapInk.RegionColor(idx);
        if (ink.Map.Underwater(px, pz))
        {
            c = new Color(c.R * 0.5f, c.G * 0.5f, c.B * 0.5f);
        }
        return c;
    }
}
