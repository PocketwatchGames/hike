using Godot;

// Paints which SpawnScatterData supplies a column's wildlife, and how much of
// its authored rate applies there.
//
// The same raster shape as the prop brush, on its own layer. Mobs and trees vary
// independently in a real world — the same pine stand
// runs from a safe valley into wolf country, and the wolves carry on out onto
// the bare ridge above the treeline — and one set per column means sharing a
// layer would make painting one erase the other.
//
// Difficulty is deliberately NOT here: it is its own scalar layer, so "which
// creatures" and "how dangerous" can be painted apart. Putting a level band on
// the set would need "wolves-easy" and "wolves-hard" as separate assets.
public class MobTool : IWorldMapTool
{
    // Set paints a set and its density; Density changes only the density of
    // whatever set a column already carries.
    public enum EMode
    {
        Set,
        Density,
    }

    private const float DENSITY_STEP = 0.1f;

    public string Name => "Mobs";
    public IWorldMapView View { get; }
    public float Radius { get; set; } = 16f;

    public int SetIndex = 0;
    // 0..WorldMapState.MaxMobDensity; 1 is the rows' authored rates.
    public float Density = 1f;
    public EMode Mode = EMode.Set;

    // An alt+click spends its press on the pick.
    private bool _picking;

    public MobTool()
    {
        View = new MobView(this);
    }

    public string[] Options(WorldMapState ctx)
    {
        SpawnScatterData[] sets = ctx.ScatterSets;
        var names = new string[sets.Length];
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = sets[i]?.Label ?? $"Set {i}";
        }
        return names;
    }

    public Color[] OptionColors(WorldMapInk ink)
    {
        SpawnScatterData[] sets = ink.Map.ScatterSets;
        var colors = new Color[sets.Length];
        for (int i = 0; i < colors.Length; i++)
        {
            colors[i] = sets[i]?.mapColor ?? Colors.White;
        }
        return colors;
    }

    // No 1-9: scatter sets are a directory, so the first nine rows are an
    // arbitrary prefix that moves whenever one is added.
    public bool NumberKeys => false;

    public int OptionIndex
    {
        get => SetIndex;
        set => SetIndex = Mathf.Max(0, value);
    }

    public Color CursorColor(WorldMapInk ink)
    {
        SpawnScatterData[] sets = ink.Map.ScatterSets;
        return SetIndex >= 0 && SetIndex < sets.Length && sets[SetIndex] != null
            ? sets[SetIndex].mapColor
            : Colors.White;
    }

    public SpawnScatterData SelectedScatter(WorldMapState ctx)
    {
        SpawnScatterData[] sets = ctx.ScatterSets;
        return SetIndex >= 0 && SetIndex < sets.Length ? sets[SetIndex] : null;
    }

    public string HintText(WorldMapState ctx)
        => Mode == EMode.Set
            ? "X density mode  |  R/F density  |  Alt+click sample  |  Q/E paint the PASSAGES under the cut  |  RMB clears"
            : "X set mode  |  R/F target  |  LMB toward target, RMB lowers, the set kept  |  Alt+click sample";

    public string StatusText(WorldMapState ctx, WorldMapView view)
    {
        SpawnScatterData[] sets = ctx.ScatterSets;
        string label = SetIndex >= 0 && SetIndex < sets.Length ? sets[SetIndex]?.Label : null;
        if (string.IsNullOrEmpty(label))
        {
            return "No scatter sets authored";
        }
        string status = Mode == EMode.Density ? "Density of any set" : label;
        if (view.IsCutAway)
        {
            status += " (passages under the cut)";
        }
        return status + ReachText(view.Reach, view.ReachStale);
    }

    // The last bake's reach result in a line: how many spawn spots it dropped
    // (drawn red) and whether the map has changed since.
    private static string ReachText(SpawnReachReport reach, bool stale)
    {
        if (reach == null)
        {
            return " - reach: not baked yet";
        }
        int dropped = 0;
        foreach (SpawnReachReport.SetCount set in reach.Sets)
        {
            dropped += set.Dropped;
        }
        string text = dropped == 0 ? " - every spawn spot reachable" : $" - {dropped} spawn spots unreachable";
        return stale ? text + " (last bake; map changed since)" : text;
    }

    public string LevelText(WorldMapState ctx, WorldMapView view) => $"Density {Mathf.RoundToInt(Density * 100f)}%";

    public bool ToggleMode(WorldMapState ctx)
    {
        Mode = Mode == EMode.Set ? EMode.Density : EMode.Set;
        return true;
    }

    // Alt+click adopts the set and density on the floor the map shows.
    public void BeginStroke(WorldMapState ctx, WorldMapView view, Vector2I texel, EStrokeMods mods)
    {
        _picking = (mods & EStrokeMods.Pick) != 0;
        if (!_picking)
        {
            return;
        }
        int px = ctx.ClampX(texel.X);
        int pz = ctx.ClampZ(texel.Y);
        int floor = view.IsCutAway
            ? ctx.CutawayFloor(px, pz, view.CutawayY, out _)
            : ctx.SurfaceBelow(px, pz, int.MaxValue);
        int slot = ctx.MobSlotOnFloor(px, pz, floor, out float density);
        if (slot >= 0)
        {
            SetIndex = slot;
            Density = Mathf.Snapped(density, DENSITY_STEP);
        }
    }

    public void Paint(WorldMapState ctx, WorldMapView view, WorldMapBrush brush, Vector2I texel, bool erase)
    {
        if (_picking)
        {
            return;
        }
        bool cut = view.IsCutAway;
        int clip = view.CutawayY;
        if (Mode == EMode.Set && cut && !erase && SetIndex >= WorldMapState.MaxPassageSets)
        {
            GD.PrintErr($"Mobs: a passage can hold scatter slots 0..{WorldMapState.MaxPassageSets - 1}; "
                + $"slot {SetIndex} does not fit the tunnel mask");
            return;
        }
        brush.Stamp(texel, Radius, ctx.Data.ImageWidth, ctx.Data.ImageHeight, (px, pz, weight) =>
        {
            // Under a lowered cutaway the brush writes what the map shows there:
            // the passage over the exposed floor, the surface layer where that
            // floor is the open surface, and nothing in rock — a brush wider
            // than a tunnel must not paint the ground above it.
            WorldMapState.EMobFloor kind = WorldMapState.EMobFloor.Surface;
            int floor = 0;
            int top = 0;
            if (cut)
            {
                floor = ctx.CutawayFloor(px, pz, clip, out _);
                kind = ctx.MobFloorKind(px, pz, floor, out top);
            }
            if (kind == WorldMapState.EMobFloor.None)
            {
                return;
            }
            if (kind == WorldMapState.EMobFloor.Passage)
            {
                int had = ctx.PassageScatterSlotAt(px, pz, floor + 1);
                ctx.PassageScatterAt(px, pz, floor + 1, out float hadDensity);
                int slot;
                float d;
                if (Mode == EMode.Density)
                {
                    if (had < 0)
                    {
                        return;
                    }
                    slot = had;
                    d = Shift(hadDensity, weight, erase);
                }
                else
                {
                    slot = erase ? -1 : SetIndex;
                    // Same Max rule as the surface, within one set.
                    d = erase ? 0f : Density * weight;
                    if (!erase && had == SetIndex)
                    {
                        d = Mathf.Max(d, hadDensity);
                    }
                }
                for (int wy = floor + 1; wy <= top; wy++)
                {
                    ctx.SetPassageScatter(px, pz, wy, slot, d);
                }
                return;
            }
            int current = ctx.MobSlotAt(px, pz);
            if (Mode == EMode.Density)
            {
                if (current >= 0)
                {
                    ctx.SetMobCell(px, pz, current, Shift(ctx.MobDensityAt(px, pz), weight, erase));
                }
                return;
            }
            if (erase)
            {
                ctx.SetMobCell(px, pz, -1, 0f);
                return;
            }
            // Max, as the prop brush does: a set stroke only ever raises density,
            // or a rim thins what it passes over.
            ctx.SetMobCell(px, pz, SetIndex, Mathf.Max(ctx.MobDensityAt(px, pz), Density * weight));
        });
    }

    // Density mode's airbrush: toward the target (LMB) or toward none (RMB), by
    // the brush's weight, so a held stroke settles there and the rim feathers.
    private float Shift(float density, float weight, bool lower)
    {
        float target = lower ? 0f : Density;
        return density + (target - density) * weight;
    }

    // Floods the columns carrying the set under the press (or none). Set mode
    // writes the tool's set at its Density; density mode rewrites only the
    // density of the region's own set. Under the cutaway a passage and the
    // surface beside it are separate regions, as the danger fill keeps them.
    public WorldMapFill Fill(WorldMapState ctx, WorldMapView view, bool erase)
    {
        bool cut = view.IsCutAway;
        int clip = view.CutawayY;
        bool densityOnly = Mode == EMode.Density;
        if (!densityOnly && cut && !erase && SetIndex >= WorldMapState.MaxPassageSets)
        {
            GD.PrintErr($"Mobs: a passage can hold scatter slots 0..{WorldMapState.MaxPassageSets - 1}; "
                + $"slot {SetIndex} does not fit the tunnel mask");
            return null;
        }
        float fillDensity = erase ? 0f : Density;
        return new WorldMapFill
        {
            // Under the cut, rock and covered ground are a region of their own
            // that is never written, so a fill neither paints nor crosses them.
            KeyAt = (px, pz) =>
            {
                if (cut)
                {
                    int floor = ctx.CutawayFloor(px, pz, clip, out _);
                    switch (ctx.MobFloorKind(px, pz, floor, out _))
                    {
                        case WorldMapState.EMobFloor.Passage:
                            return (1L << 32) + ctx.PassageScatterSlotAt(px, pz, floor + 1) + 1;
                        case WorldMapState.EMobFloor.None:
                            return 2L << 32;
                    }
                }
                return ctx.MobSlotAt(px, pz) + 1;
            },
            Write = (px, pz) =>
            {
                WorldMapState.EMobFloor kind = WorldMapState.EMobFloor.Surface;
                int floor = 0;
                int top = 0;
                if (cut)
                {
                    floor = ctx.CutawayFloor(px, pz, clip, out _);
                    kind = ctx.MobFloorKind(px, pz, floor, out top);
                }
                if (kind == WorldMapState.EMobFloor.None)
                {
                    return;
                }
                if (kind == WorldMapState.EMobFloor.Passage)
                {
                    int had = ctx.PassageScatterSlotAt(px, pz, floor + 1);
                    if (densityOnly && had < 0)
                    {
                        return;
                    }
                    int slot = densityOnly ? had : erase ? -1 : SetIndex;
                    for (int wy = floor + 1; wy <= top; wy++)
                    {
                        ctx.SetPassageScatter(px, pz, wy, slot, fillDensity);
                    }
                    return;
                }
                int current = ctx.MobSlotAt(px, pz);
                if (densityOnly)
                {
                    if (current >= 0)
                    {
                        ctx.SetMobCell(px, pz, current, fillDensity);
                    }
                    return;
                }
                ctx.SetMobCell(px, pz, erase ? -1 : SetIndex, fillDensity);
            },
        };
    }

    public Rect2I? TouchRect(WorldMapState ctx, Vector2I texel, bool erase) => null;
    public Rect2I? LastPaintRect => null;
    public Rect2I? AdjustLevel(WorldMapState ctx, int dir)
    {
        Density = Mathf.Clamp(Mathf.Snapped(Density + dir * DENSITY_STEP, DENSITY_STEP), 0f, WorldMapState.MaxMobDensity);
        return null;
    }
}

// Ground underneath, washed in each painted set's colour by its density — faint
// below the authored rate, strong and lightened above it. The set the tool has
// selected draws full and the others recede, so "where is this one" reads off
// one colour. The last bake's reach verdict is tinted over it.
//
// Cuts away like CutawayGroundView: with the plane lowered it draws the floors
// the cut exposes, washed with the scatter on that floor — a passage's own, or
// the surface's where the floor is the surface (WorldMapState.MobSlotOnFloor).
public class MobView : IWorldMapView
{
    private readonly MobTool _tool;

    public MobView(MobTool tool)
    {
        _tool = tool;
    }

    public bool ShowsAllSteps => true;
    public bool DrawsWater => true;
    public bool CutsAway => true;
    public ESpawnPreview PreviewLayer => ESpawnPreview.Props;

    public Color ColorAt(WorldMapInk ink, int px, int pz, in ColumnSample s)
    {
        Color c = ink.View.IsCutAway ? ink.BuiltColor(px, pz, s) : ink.GroundColor(px, pz, s);
        if (s.IsRock)
        {
            return c;
        }
        WorldMapState map = ink.Map;
        int slot = map.MobSlotOnFloor(px, pz, s.Floor, out float density);
        SpawnScatterData[] sets = map.ScatterSets;
        if (slot >= 0 && slot < sets.Length && sets[slot] != null && density > 0f)
        {
            WorldMapInkData data = ink.Data;
            float mix = density <= 1f
                ? data.mobDensityMix * density
                : Mathf.Lerp(data.mobDensityMix, data.mobDensityMaxMix,
                    (density - 1f) / (WorldMapState.MaxMobDensity - 1f));
            if (slot != _tool.SetIndex)
            {
                mix *= data.mobDensityDimFactor;
            }
            float lighten = Mathf.Max(0f, density - 1f) / (WorldMapState.MaxMobDensity - 1f) * data.mobDensityLighten;
            c = c.Lerp(sets[slot].mapColor.Lightened(lighten), mix);
        }
        SpawnReachReport reach = ink.View.Reach;
        if (reach == null
            || !reach.TryKindAt(px + map.Data.WorldMinX, pz + map.Data.WorldMinZ, s.Floor, out SpawnReachReport.EKind kind))
        {
            return c;
        }
        // The last bake's verdict on the spawn spots on this floor: dropped as
        // unreachable, or kept only by a reach seed.
        return c.Lerp(kind == SpawnReachReport.EKind.Dropped ? ink.Data.reachDroppedTint : ink.Data.reachSeededTint,
            ink.Data.reachTintStrength);
    }
}
