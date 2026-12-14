using Godot;

// Modifiers held when a stroke starts. Named for what the LAYER tools do with
// them, since that is most of them; a tool with no layer to constrain reads the
// key it needs and says so in its hint (the entity tool AIMS with shift).
[System.Flags]
public enum EStrokeMods
{
    None = 0,
    // Alt: eyedropper. The press adopts what is under it as the tool's parameter
    // and paints nothing.
    Pick = 1,
    // Shift: paint only where the map EQUALS the column under the press — so a
    // stroke can work one terrace without touching the ones around it. The
    // entity tool has no such column and reads the key as "aim what I grabbed
    // instead of moving it".
    Constrain = 2,
    // Ctrl: paint where the map is at or ABOVE the column under the press. The
    // one that scales: lifting a continent means "everything from the shoreline
    // up", across ground of every height, which equality cannot express.
    ConstrainAbove = 4,
    // The stroke was started with the RIGHT button. Not a modifier key, but it
    // reaches BeginStroke the same way and the press has to be able to tell:
    // alt+LMB aims the tool and alt+RMB aims the cutaway.
    Secondary = 8,
    // B held: the press is a bucket fill (IWorldMapTool.Fill). The host runs it
    // and the press never becomes a stroke, so a tool never sees this flag.
    Fill = 16,
}

// One bucket fill, as a tool describes it. The HOST runs the flood, so every
// tool gets the same connectivity, the same undo bracket and the same repaint;
// a tool only says what counts as "the same region" and how to write one cell.
//
// The flood is gathered in full BEFORE anything is written: Write changes the
// very keys the flood compares, so writing as it spread would let a fill leak
// through what it had just painted (or stop at it).
public sealed class WorldMapFill
{
    // Columns per side of a fill cell. A per-CHUNK layer floods whole chunks,
    // since every column of one shares its value — flooding them column by
    // column is 256x the work for the same answer.
    public int CellSize = 1;

    // What the cell at column (px, pz) is, as far as this fill is concerned.
    // 4-connected cells with the seed's key are filled. Encode whatever the
    // view distinguishes there — a passage and the surface beside it at the
    // same level are different regions.
    public System.Func<int, int, long> KeyAt;

    // Write one cell, given its first column. Must stay inside that cell: the
    // undo snapshot is the flood's bounds and nothing outside it.
    public System.Action<int, int> Write;
}

// What a tool would write in one column, in world voxel Y. `Surface` is the
// level the stroke leaves, read like every height in the painter as the TOP of
// that voxel. A ranged tool also names the run of voxels its box covers, Lo..Hi
// inclusive.
public readonly struct PaintSpan
{
    public readonly int Surface;
    public readonly int Lo;
    public readonly int Hi;
    public readonly bool HasRange;

    public PaintSpan(int surface)
    {
        Surface = surface;
        Lo = surface;
        Hi = surface;
        HasRange = false;
    }

    public PaintSpan(int surface, int lo, int hi)
    {
        Surface = surface;
        Lo = lo;
        Hi = hi;
        HasRange = true;
    }
}

// A painting tool. Each tool owns its parameters (radius, op, active elevation,
// cross-section, index...) and its visualization (View). The active tool drives
// both what a stroke does and how the 2D map is coloured.
public interface IWorldMapTool
{
    string Name { get; }

    // The tool's visualization, used to colour the 2D map while this tool is
    // active. One view class per tool (IWorldMapView).
    IWorldMapView View { get; }

    // Brush size in texels — a per-tool variable.
    float Radius { get; set; }

    // Discrete choices for the tool's primary parameter — what the HUD offers as
    // a button group. Empty when the tool has none.
    string[] Options(WorldMapState ctx);

    // One section path per option ("Mobs/Goblin", "" for the top level), or null
    // for a flat list. A sectioned list is shown as collapsible groups with a
    // filter.
    string[] OptionSections(WorldMapState ctx) => null;

    // Swatch colour per option, or null for the theme default. Where the options
    // are things drawn on the map, this is what makes the toolbar the legend
    // instead of something to memorise.
    Color[] OptionColors(WorldMapInk ink);

    // Which of Options is selected.
    int OptionIndex { get; set; }

    // Do 1-9 pick this tool's options?
    //
    // Only where the list is a short menu the TOOL defines — brush ops, wind
    // modes, danger levels. A tool whose options come from a palette says no:
    // a palette is discovered from a directory and grows whenever someone drops
    // a file in it, so nine keys cover an arbitrary and shifting prefix of it
    // (the entity list is 45 long and sorted by filename). Labelling nine of
    // those rows with a digit advertises a shortcut system that mostly is not
    // there, and the row a digit lands on changes when an unrelated resource is
    // added. The row is still clickable.
    bool NumberKeys => true;

    // Colour of the brush ring. A tool that is about to write one specific value
    // shows it here, so the cursor answers "what am I about to paint" without a
    // trip to the HUD.
    Color CursorColor(WorldMapInk ink);

    // HUD: the modifiers this tool answers to, spelled out. A modifier nobody
    // can see is a modifier nobody uses.
    string HintText(WorldMapState ctx);

    // HUD: the tool's primary parameter (op / index / carve height).
    string StatusText(WorldMapState ctx, WorldMapView view);

    // HUD: the tool's active elevation / cross-section, or "" if it has none.
    string LevelText(WorldMapState ctx, WorldMapView view);

    // Mouse pressed, before the stroke paints anything, with the modifiers that
    // were held. A tool READS the map here: both modifiers are about the column
    // under the press, and both are decided once so the rest of the drag is
    // predictable.
    void BeginStroke(WorldMapState ctx, WorldMapView view, Vector2I texel, EStrokeMods mods);

    // The stroke ended (button released, or the press was dropped). Called before
    // the host commits the edit, so a change made here is part of the stroke.
    void EndStroke(WorldMapState ctx, WorldMapView view)
    {
    }

    // Apply one stamp at the given column texel. A tool writes its LAYER IMAGE
    // and nothing else — there is no live voxel world to update, and the bake
    // reads the images back at the end.
    void Paint(WorldMapState ctx, WorldMapView view, WorldMapBrush brush, Vector2I texel, bool erase);

    // Columns this tool is ABOUT to change, when they are not the brush disk the
    // host would otherwise assume. Consulted BEFORE Paint, so the undo snapshot
    // covers them: a tool that writes outside this is a tool whose edit cannot be
    // undone. Null means "the brush".
    Rect2I? TouchRect(WorldMapState ctx, Vector2I texel, bool erase);

    // Columns the last Paint changed, when they are NOT the brush disk the host
    // would otherwise assume — a stamp moves its whole footprint, which can sit
    // well outside the cursor. Null means "the brush", which is every tool that
    // paints a layer under its own ring.
    Rect2I? LastPaintRect { get; }

    // The bucket fill for a press at the current settings (B+click; RMB is the
    // erase fill), or null where the tool — or its current op — has none.
    // Paints at FULL weight: a fill has no falloff to ease by.
    WorldMapFill Fill(WorldMapState ctx, WorldMapView view, bool erase) => null;

    // Where a stroke at this column would write, for the column gauge; null for
    // a tool (or op) with no height of its own to aim at. Takes the column
    // because some answers depend on it (a wall stands on that column's ground).
    PaintSpan? PaintSpanAt(WorldMapState ctx, int px, int pz) => null;

    // T/G: the brush box's height, for a tool whose brush has one (tunnel,
    // block). Options are picked from the option row or 1-9, never stepped by key.
    void AdjustBrushHeight(WorldMapState ctx, int dir)
    {
    }

    // R/F: move the active elevation / cross-section (tunnel slice, water
    // level), or turn or raise what the tool has selected. Returns the columns
    // whose MAP colour that changed, or null where none did — a tool parameter,
    // or anything drawn over the map rather than into it (entity facings, box
    // heights), which the host refreshes regardless. A full repaint per press
    // was what made R/F slow, so name the smallest rect that is true.
    Rect2I? AdjustLevel(WorldMapState ctx, int dir);

    // Shift+R/F, for a tool whose R/F is spoken for (the scene tool turns with
    // R/F and raises with shift). Returns whether it handled the key; false falls
    // back to AdjustLevel, so shift costs nothing for the tools without one.
    // `repaint` as AdjustLevel's return.
    bool AdjustSecondaryLevel(WorldMapState ctx, int dir, out Rect2I? repaint)
    {
        repaint = null;
        return false;
    }

    // Where this tool wants the cutaway when it becomes active, or null to leave
    // it where it is. A tool that works under the ground wants the plane just
    // over the height it is about to paint at — otherwise picking it up means
    // finding the plane first, which on a fresh session is parked in the sky.
    int? CutawayFor(int headroom) => null;

    // A second MODE for tools that have one, bound to X. Returns whether it
    // handled the key, so the binding costs nothing for the tools that don't —
    // a default implementation rather than a stub on all sixteen.
    bool ToggleMode(WorldMapState ctx) => false;

    // The stamp this tool has selected, or null. Stamps are composited onto
    // EVERY view, so the painter needs to know which one to highlight without
    // caring which tool is active; only the scene tool answers with anything.
    SubscenePlacement SelectedPlacement => null;

    // The hand-placed ENTITY this tool has selected, or null. Drives the
    // property panel, which edits the selection's spawn entry — only the entity
    // tool answers with anything.
    EntityPlacement SelectedEntity => null;

    // The palette entry this tool would place next, or null. Placements of that
    // entry are picked out on the map, so "where are the chests" is answered by
    // choosing the chest in the palette rather than by clicking every mark.
    SpawnEntryData SelectedEntry(WorldMapState ctx) => null;

    // The prop list this tool would paint next, or null. Painted regions of
    // that list draw full while the rest recede, which is how "where did I put
    // this one" is answered on a map carrying a directory of them; only the
    // blocking tool answers with anything.
    PropListData SelectedPropList(WorldMapState ctx) => null;

    // The scatter set this tool has selected, or null. Drives the same panel
    // the entity selection does — a set is the other thing a tool can have
    // "selected" that has contents worth reading — and only the mob tool
    // answers with anything.
    SpawnScatterData SelectedScatter(WorldMapState ctx) => null;

    // The hand-placed entity under this column, or null. The tool owns the hit
    // test — an entity is a point, so it is a proximity check with the tool's own
    // grab radius — which is what lets the painter grow and name whatever the
    // cursor is over without knowing how one is grabbed. Takes the view because
    // only an entity on the slice the map shows can be under the cursor.
    EntityPlacement EntityUnder(WorldMapState ctx, WorldMapView view, Vector2I texel) => null;

    // The entity of a STAMPED SCENE this tool has selected, or null — the same
    // panel edits it, forking its entry for that stamp alone. Only the entity
    // tool answers with anything.
    SceneEntityTarget SelectedSceneEntity => null;

    // The stamped scene's entity under this column, or null, by the same rule
    // EntityUnder follows. A hand placement in the same cell wins.
    SceneEntityTarget SceneEntityUnder(WorldMapState ctx, WorldMapView view, Vector2I texel) => null;
}

// Which spawn layers a view previews as dots. A SET, not a choice: every view
// drawing ground shows the props, because props are what the ground is
// furnished with and nothing else on that map answers "is this spot already
// occupied". Mob dots stay with the layers that paint mobs — they are about
// encounters, not about terrain.
[System.Flags]
public enum ESpawnPreview
{
    None = 0,
    Props = 1,
    Mobs = 2,
}

// What the map shows at one column: the floor drawn, whether it was found
// THROUGH rock, and the top of the water standing on it. Resolved once per
// column by the painter (WorldMapInk.Sample) and handed to the view.
//
// The cutaway plane reaches a view's colour ONLY through this, and that is a
// contract rather than a convenience: a Q/E step repaints just the columns whose
// sample moved, so a view that read the plane any other way would leave stale
// cells behind. Everything a view derives from the floor (its band, its built
// block, its kit, the passage over it) is fine — the floor is in the sample.
public readonly struct ColumnSample
{
    // Rock at the cut with nothing hollow anywhere under it: no floor to draw.
    public static readonly ColumnSample Rock = new ColumnSample(int.MinValue, true, int.MinValue);

    // The floor drawn: the top of the column seen from above, or under a cut the
    // highest floor beneath the plane.
    public readonly int Floor;

    // The floor was found through rock. The painter dithers it, and no water is
    // drawn over it.
    public readonly bool Buried;

    // The top of the water standing on Floor, clipped to the plane: Floor itself
    // where none stands, where the view does not draw water, or under rock.
    public readonly int Water;

    public ColumnSample(int floor, bool buried, int water)
    {
        Floor = floor;
        Buried = buried;
        Water = water;
    }

    public bool IsRock => Floor == int.MinValue;

    public int Depth => Water - Floor;

    public bool Equals(in ColumnSample o) => Floor == o.Floor && Buried == o.Buried && Water == o.Water;
}

// A tool's visualization: the colour of column texel (px, pz) for the 2D map.
public interface IWorldMapView
{
    // Takes the INK, not the map: a view's only job is colour, and the ink is
    // the only thing that holds a palette. Reach the document through `ink.Map`.
    // `s` is what the map shows at the column; read the floor, the water and the
    // cut from it, never from the view state (see ColumnSample).
    Color ColorAt(WorldMapInk ink, int px, int pz, in ColumnSample s);

    // Draw outlines for sub-2m steps? Where the colour IS height (the elevation
    // bands), those lines say nothing the bands have not already said and add
    // noise to every gentle slope. Where the colour is a ground type or an
    // index, the outlines are the ONLY height information on screen and all of
    // them are wanted.
    bool ShowsAllSteps { get; }

    // Does this view composite standing water? If so its outlines follow the
    // water SURFACE, so the sea reads as one flat sheet outlined at its shore
    // rather than as a contour map of a seabed hidden under opaque water. Split
    // from ShowsAllSteps because a view can want every step AND blue water —
    // the two were only ever coincidentally the same set of views.
    bool DrawsWater { get; }

    // Which spawn layers this view draws dots for. Views whose colour answers an
    // unrelated question (elevation, water, tunnels, region, zone, danger) draw
    // none at full weight — the painter still lays blocking regions and entities
    // over them as faint dots, so where things stand is never hidden.
    ESpawnPreview PreviewLayer { get; }

    // Does this view cut the world away above WorldMapView.CutawayY? A column
    // solid at that level is rock the view has cut into and draws as such, and
    // every colour and outline below follows whatever is exposed under the cut.
    // False — every view but the voxel-edit one — means "the world seen from
    // above", and the painter passes int.MaxValue as the clip for those.
    bool CutsAway => false;
}
