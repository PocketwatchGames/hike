using System;
using System.Collections.Generic;
using Godot;

// In-game world-map painting program — the first step in the authoring chain.
// A pure 2D map editor: it paints a layered raster *document* (WorldMapData) and
// bakes it to a WorldState / .hike on save. It intentionally does NOT build a
// live voxel world — every tool's view colours the 2D map directly from the
// layer images, so painting stays cheap and the screen opens instantly. (A 3D
// fly-over preview used to live here; it was removed and can return later as an
// on-demand feature built only when the user asks for it.)
[GlobalClass]
public partial class WorldMapPainter : Node3D
{
    [Export] public WorldMapCanvas canvas;
    [Export] public WorldMapHud hud;
    [Export] public WorldMapData data;
    [Export] public WorldMapBrush brush;
    // How the map is inked. On the TOOL, not on the document: none of it reaches
    // the bake, and a world should not carry its editor's colour scheme.
    [Export] public WorldMapInkData ink;
    // Escape menu. Full-rect, so an open menu also stops the canvas painting
    // under it.
    [Export] public WorldMapPauseMenu pauseMenu;

    // Strokes kept on the undo stack. Each holds only the tiles that actually
    // changed, so the cost is the area painted rather than the map size.
    [Export(PropertyHint.Range, "1,256,1")] public int undoDepth = 64;

    // Brush-size limits and how big one wheel notch / bracket press is, as a
    // FRACTION of the current radius: a fixed 1-texel step is unusably slow at
    // radius 200 and far too coarse at 2.
    [Export(PropertyHint.Range, "0.5,16,0.5")] public float minBrushRadius = 0.5f;
    [Export(PropertyHint.Range, "16,512,1")] public float maxBrushRadius = 256f;
    [Export(PropertyHint.Range, "0.01,1,0.01")] public float brushStepFraction = 0.15f;

    // Pixels per metre the map is RASTERISED at — the detail in the buffer, not
    // the size on screen. Rendering rather than scaling is what lets a step
    // outline be a thin line on a voxel edge instead of a metre-wide block.
    [Export(PropertyHint.Range, "1,8,1")] public int rasterPixelsPerMeter = 3;

    // How far past the raster ctrl+wheel may magnify. These steps are FREE — the
    // same buffer drawn bigger with nearest filtering — so this is a taste bound
    // rather than a memory one.
    [Export(PropertyHint.Range, "1,8,1")] public int maxZoomFactor = 4;

    // Ctrl+wheel walks one ladder of SCREEN pixels per metre: 1..raster-1, then
    // the raster magnified 1..maxZoomFactor. So at raster 3 it is 1, 2, 3, 6, 9,
    // 12.
    //
    // The split is the whole point. Rasterising at the on-screen size made every
    // notch reallocate the buffer, repaint all ~295k cells into it, and re-upload
    // the result: 72 MB and ~240 ms of CPU at 8 px/m before the GPU saw any of
    // it. Above the raster nothing about the IMAGE changes when you zoom, only
    // how big it is drawn — so those steps now cost one QueueRedraw. Below it the
    // buffer shrinks, so the steps that do re-rasterise are the cheap ones.
    private int _zoomIndex;

    private int BelowRasterSteps => Mathf.Max(0, rasterPixelsPerMeter - 1);

    private int MaxZoomIndex => BelowRasterSteps + Mathf.Max(1, maxZoomFactor) - 1;

    private int ScreenPerMeter => _zoomIndex < BelowRasterSteps
        ? _zoomIndex + 1
        : rasterPixelsPerMeter * (_zoomIndex - BelowRasterSteps + 1);

    // What the buffer is rasterised at, and how much bigger it is drawn.
    private int pixelsPerMeter => Mathf.Min(ScreenPerMeter, rasterPixelsPerMeter);

    private int ZoomFactor => Mathf.Max(1, ScreenPerMeter / Mathf.Max(1, pixelsPerMeter));

    // Relief shading, OFF by default. Light from the NW at 45 degrees is the
    // cartographic convention, but hillshading fights the banded palette on two
    // counts: it multiplies every authored band colour by 0.6-1.1 so no band is
    // the colour it was authored as, and it puts a bright rim on one side of
    // every step and a dark rim on the other — which reads as a bevel around a
    // hard-edged flatten stroke that is, in the data, perfectly flat. The bands
    // and the step outlines already carry height. Raise this to get it back.
    [Export(PropertyHint.Range, "0,360,1")] public float reliefLightAzimuth = 315f;
    [Export(PropertyHint.Range, "1,89,1")] public float reliefLightAltitude = 45f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float reliefStrength = 0f;

    // Outline width as a fraction of a metre cell, so lines thicken with zoom
    // instead of staying a hairline that vanishes against 8px cells. Always at
    // least one pixel, never more than the cell.
    [Export(PropertyHint.Range, "0.05,1,0.01")] public float edgeWidthFraction = 0.34f;

    // Metres of headroom the cutaway keeps above the ground it is aimed at —
    // both when a tool asks for a plane on being picked up and when alt+RMB
    // aims one at a clicked floor. Enough to stand in, so the cut lands inside
    // the space you are about to make rather than in the rock over it.
    [Export(PropertyHint.Range, "1,16,1")] public int cutawayHeadroom = 3;

    // How long the finished-bake readout stays up before the panel hides.
    [Export(PropertyHint.Range, "0.5,10,0.5")] public float bakeResultHoldSeconds = 3f;

    private int EdgeWidth => Mathf.Clamp(Mathf.RoundToInt(pixelsPerMeter * edgeWidthFraction), 1, pixelsPerMeter);

    // Spill edges get their own, wider stroke off the document — see
    // WorldMapInkData.waterfallEdgeWidthFraction. At least 2px wherever the zoom
    // allows one, so a fall never comes out as the same hairline as a contour.
    private int WaterfallEdgeWidth => Mathf.Clamp(
        Mathf.RoundToInt(pixelsPerMeter * ink.waterfallEdgeWidthFraction),
        Mathf.Min(2, pixelsPerMeter), pixelsPerMeter);

    public static WorldMapPainter Current;

    // The document most recently opened, kept AFTER the painter closes so the
    // console extent commands have something to act on without being handed a
    // path. Current goes null on exit; this deliberately does not.
    public static WorldMapData LastDocument;
    public Action onQuitToMenu;

    private WorldMapState _ctx;
    // The renderer over _ctx, and the only thing here holding the palette.
    private WorldMapInk _ink;
    // The author's current cutaway plane and water toggle. Session state:
    // the document does not carry it and the bake never sees it.
    private WorldMapView _view;
    private MapHistory _history;
    private IWorldMapTool[] _tools;
    private int _toolIndex;

    // The bake runs in its own process (WorldMapBakeProcess); the painter only
    // reads its status file. Watching starts on a save, or on finding a bake
    // already running when the painter opens, and ends once a result is shown.
    private bool _watchingBake;
    private double _bakePollSeconds;
    private double _bakeHoldSeconds;
    private const double BakePollIntervalSeconds = 0.25d;

    private Image _display;
    private ImageTexture _displayTex;
    // RGBA8 scratch for the display image, written on the managed side and
    // handed over in one SetData call: a 3x buffer is ~660k pixels and
    // Image.SetPixel is a native call each.
    private byte[] _pixels;
    private bool _displayDirty;

    // What every column showed when it was last drawn, the level its outlines
    // measure from, and whether the spill rule sees it under water. Map-sized
    // and kept between rebuilds: a cutaway step diffs against them and repaints
    // only the tiles whose answer moved (ApplyCutaway).
    private ColumnSample[] _samples;
    private int[] _stand;
    // Per cell, whether water pours over its +X edge (bit 0) and its +Z edge
    // (bit 1). Independent of the cutaway, so a Q/E step never asks again.
    private byte[] _spills;
    private const byte SpillsPlusX = 1;
    private const byte SpillsPlusZ = 2;
    private int[] _variesFrom;
    private int[] _variesTo;
    private int[] _standWas;
    private bool[] _dirtyTiles;

    // The entity marks, the spawn and the trigger / bomb-wall boxes, drawn OVER
    // the map by the canvas rather than into its pixels (see WorldMapMarks).
    // Rebuilt in _Process when flagged, which costs the placement count rather
    // than a repaint, so hovering, selecting or turning one touches no pixel.
    private readonly WorldMapMarks _marks = new();
    private bool _marksDirty;

    private int DisplayWidth => data.ImageWidth * pixelsPerMeter;
    private int DisplayHeight => data.ImageHeight * pixelsPerMeter;

    private IWorldMapTool ActiveTool => _tools[_toolIndex];

    // Bindings that mean the same thing whichever tool is active.
    private const string GLOBAL_HINT =
        "R/F level  |  T/G brush height  |  Q/E or Alt+Wheel cutaway  |  Alt+RMB aim it  |  X mode  |  Hold B+Click fill  |  W water";

    // The document this painter is editing, for the console commands that act on
    // "whatever is open".
    public WorldMapData Document => data;

    public void Init()
    {
        Current = this;
        LastDocument = data;
        // Same treatment the world editor gets: the menu track is for the menu,
        // not for a work session that lasts as long as an authoring pass does.
        MusicManager.Instance?.SetEditor(true);

        _ctx = new WorldMapState(data);
        // OPENING the painter re-reads the prop lists and their collision too,
        // not just baking: an author who quits to the menu, widens a trunk in
        // the editor and comes back expects to see it, and the alternative is a
        // map drawn from a collider that no longer exists.
        _ctx.RefreshPropAssets();
        _view = new WorldMapView(data);
        _ink = new WorldMapInk(_ctx, ink, _view);
        _history = new MapHistory(_ctx, undoDepth);
        _history.onChanged = MarkReachStale;
        LoadReachReport();

        if (pauseMenu != null)
        {
            // The same three things Ctrl+S, Escape and the quit path already do
            // — the menu is a panel over them, not a second implementation.
            pauseMenu.onSave = SaveAndBake;
            pauseMenu.onResume = () => pauseMenu.SetOpen(false);
            pauseMenu.onQuit = () => onQuitToMenu?.Invoke();
        }

        _tools = new IWorldMapTool[]
        {
            new PresetTool(),
            new ElevationTool(),
            new WaterTool(),
            new TunnelTool(),
            new BlockTool(),
            new RegionTool(),
            new ZoneTool(),
            new WindTool(),
            new GroundTool(),
            new PaveTool(),
            new PropPaintTool(),
            new ClimbTool(),
            new SceneTool(),
            new MobLevelTool(),
            new MobTool(),
            new HabitatTool(),
            new EntityTool(),
            new TriggerTool(),
            new BombWallTool(),
        };
        _toolIndex = 0;

        // Opens at 1:1 — the raster drawn at its own size.
        _zoomIndex = BelowRasterSteps;
        AllocateDisplay();
        canvas.CursorRadiusTexels = ActiveTool.Radius;
        canvas.OnPaint = OnCanvasPaint;
        canvas.OnStrokeStart = OnCanvasStrokeStart;
        // The HUD too: a click can select a stamp, and a drag moves where it
        // seats, and neither passes through any other UpdateHud path.
        canvas.OnStrokeEnd = () =>
        {
            ActiveTool.EndStroke(_ctx, _view);
            _history.Commit();
            RefreshEntityHighlight();
            UpdateHud();
        };
        // Wheel UP shrinks the brush. The canvas reports the raw notch; the
        // mapping to brush size is policy and lives here, so [ and ] keep their
        // own (smaller / bigger) sense.
        canvas.OnAdjustRadius = notch => AdjustRadius(-notch);
        canvas.OnZoom = AdjustZoom;
        // alt+wheel is Q/E under the hand already on the mouse — the plane spans
        // the world's whole height, so scrubbing it is the common gesture and
        // walking there a keypress at a time is not.
        // Wheel DOWN lowers the plane — the same sense as scrolling down a page,
        // and the same inversion the brush notch already takes.
        canvas.OnAdjustCutaway = notch =>
        {
            ApplyCutaway(_view.CutawayY - notch);
            UpdateHud();
        };
        canvas.Marks = _marks;
        canvas.OnHover = ReportHover;
        canvas.Gauge = _gauge;

        var toolNames = new string[_tools.Length];
        for (int i = 0; i < _tools.Length; i++)
        {
            toolNames[i] = _tools[i].Name;
        }
        hud.BuildToolButtons(toolNames, SelectTool);
        if (hud.entityInspector != null)
        {
            // One property change is one undo step, bracketed here because the
            // history belongs to the painter and the widgets belong to the panel.
            hud.entityInspector.BeforeEdit = () => _history.Begin(ActiveTool.Name).TouchPlacements(_ctx);
            hud.entityInspector.AfterEdit = () =>
            {
                _history.Commit();
                // A trigger's size is one of its fields, so a panel edit can
                // move its outline — and where it was is no longer known.
                if (WorldMapState.TriggerOf(ActiveTool.SelectedEntity) != null)
                {
                    RebuildFull();
                }
                UpdateHud();
            };
            hud.entityInspector.World = data.World;
        }
        SelectTool(0);
    }

    // The entity under the cursor, the placement the tool has selected, and the
    // palette entry it would place next — all three change what the entity marks
    // look like, so each is remembered to know WHICH marks a change has to
    // repaint. Without that the highlight left behind on a mark somewhere else on
    // the map would survive until the next full rebuild.
    private EntityPlacement _hoverEntity;
    private EntityPlacement _markedSelection;
    // The same pair for the entities a stamped scene places.
    private SceneEntityTarget _hoverScene;
    private SceneEntityTarget _markedSceneSelection;
    private SpawnEntryData _markedEntry;
    // The scatter set the tool is picking out, for the same reason: its dots
    // draw full while every other set's recede, so changing it repaints the map.
    private SpawnScatterData _markedScatter;
    private PropListData _markedPropList;

    // What the MAP IS SHOWING at a column, not the raw height field. Under a
    // cutaway the two differ by a whole mountain, and a readout that reports the
    // hilltop while the map draws the passage beneath it makes every alt+click
    // look like it sampled the wrong thing — which is exactly how it read.
    // The column gauge follows the last hovered column, and is re-captured on
    // every HUD update so a level or cutaway change shows without moving the mouse.
    private readonly WorldMapColumnGauge _gauge = new();
    private Vector2I _hoverTexel;
    private bool _hasHoverTexel;

    private void CaptureGauge()
    {
        if (_hasHoverTexel)
        {
            _gauge.Capture(_ctx, _ink, _view, ActiveTool, _hoverTexel);
        }
    }

    private void ReportHover(Vector2I t)
    {
        _hoverTexel = t;
        _hasHoverTexel = true;
        CaptureGauge();
        SetHoverEntity(ActiveTool.EntityUnder(_ctx, _view, t), ActiveTool.SceneEntityUnder(_ctx, _view, t));
        int clip = ActiveTool.View.CutsAway ? _view.CutawayY : int.MaxValue;
        int shown = _ctx.PlacementFloor(t.X, t.Y, clip);
        // Solid rock at the plane has no floor to report; fall back to the ground
        // above it rather than leaving the readout blank.
        if (shown < data.WorldMinY)
        {
            shown = _ctx.TerrainHeight(t.X, t.Y);
        }
        hud.SetCoords(t, shown, (shown - _ctx.SeaLevel) / _ctx.StepVoxels,
            _ctx.WaterSurface(t.X, t.Y), _ctx.HasWater(t.X, t.Y));
    }

    // A mark grows under the cursor and the HUD names it: an entity is one metre
    // on a map that can be zoomed out to a pixel per metre, so which mark is
    // which — and whether the cursor is on one at all — is not otherwise
    // readable. Only the two marks involved are repainted, since this runs on
    // mouse motion.
    private void SetHoverEntity(EntityPlacement hover, SceneEntityTarget hoverScene)
    {
        if (ReferenceEquals(hover, _hoverEntity) && ReferenceEquals(hoverScene, _hoverScene))
        {
            return;
        }
        _hoverEntity = hover;
        _hoverScene = hoverScene;
        _marksDirty = true;
        hud.SetHovered(hover?.DisplayName() ?? hoverScene?.DisplayName() ?? "");
    }

    // The entity marks the map draws depend on the tool's selection as well as on
    // the document, and neither is spatial: selecting one entity unhighlights
    // whichever was selected before, wherever it is. Called wherever the tool's
    // state can have moved.
    private void RefreshEntityHighlight()
    {
        EntityPlacement selection = ActiveTool.SelectedEntity;
        SceneEntityTarget sceneSelection = ActiveTool.SelectedSceneEntity;
        if (!ReferenceEquals(selection, _markedSelection) || !ReferenceEquals(sceneSelection, _markedSceneSelection))
        {
            _markedSelection = selection;
            _markedSceneSelection = sceneSelection;
            _marksDirty = true;
            // The property panel is pushed from UpdateHud, and a CLICK reaches
            // neither — so without this the panel keeps showing the entry it was
            // last built for (the previous entity's fields, or nothing at all for
            // the first selection of a session) until a tool or option change
            // happens to refresh it. Here rather than per frame because a rebuild
            // destroys the widget being typed into.
            UpdateHud();
        }
        // Every placement of the selected entry is inked as a match — on the
        // overlay, so picking another entry repaints nothing.
        SpawnEntryData entry = ActiveTool.SelectedEntry(_ctx);
        if (!ReferenceEquals(entry, _markedEntry))
        {
            _markedEntry = entry;
            _marksDirty = true;
        }
        SpawnScatterData scatter = ActiveTool.SelectedScatter(_ctx);
        PropListData propList = ActiveTool.SelectedPropList(_ctx);
        if (!ReferenceEquals(scatter, _markedScatter) || !ReferenceEquals(propList, _markedPropList))
        {
            // Every column of a scatter set or a prop list is dotted at its own
            // weight in the map's pixels, so these are whole-map answers.
            // Deferred and coalesced like every other full rebuild, so a burst of
            // selection changes costs one repaint per frame.
            _markedScatter = scatter;
            _markedPropList = propList;
            RebuildFull();
        }
    }

    // The single way the active tool changes — the toolbar buttons
    // come through here, so the toolbar can never disagree with the map.
    private void SelectTool(int index)
    {
        if (index < 0 || index >= _tools.Length)
        {
            return;
        }
        _toolIndex = index;
        // The hover belongs to the tool that answered it; the rebuild below
        // repaints the mark it had grown.
        _hoverEntity = null;
        _hoverScene = null;
        hud.SetHovered("");
        // A tool that works under the ground brings the plane with it.
        int? wantCutaway = ActiveTool.CutawayFor(cutawayHeadroom);
        if (wantCutaway.HasValue)
        {
            SetCutaway(wantCutaway.Value);
        }
        canvas.CursorRadiusTexels = ActiveTool.Radius;
        hud.SetActiveTool(index);
        hud.BuildOptionButtons(ActiveTool.Options(_ctx), ActiveTool.OptionColors(_ink),
            ActiveTool.NumberKeys, SelectOption, ActiveTool.OptionSections(_ctx));
        hud.SetActiveOption(ActiveTool.OptionIndex);
        _markedSelection = ActiveTool.SelectedEntity;
        _markedSceneSelection = ActiveTool.SelectedSceneEntity;
        _markedEntry = ActiveTool.SelectedEntry(_ctx);
        _markedScatter = ActiveTool.SelectedScatter(_ctx);
        _markedPropList = ActiveTool.SelectedPropList(_ctx);
        RebuildFull();
        UpdateHud();
    }

    // The tool's primary parameter, chosen from the option row. Q/E reaches the
    // same state through Cycle, so both refresh the row afterwards.
    private void SelectOption(int index)
    {
        if (index < 0 || index >= ActiveTool.Options(_ctx).Length)
        {
            return;
        }
        ActiveTool.OptionIndex = index;
        hud.SetActiveOption(ActiveTool.OptionIndex);
        RefreshEntityHighlight();
        UpdateHud();
    }

    // Q/E, alt+wheel and alt+RMB. A view setting rather than a tool parameter,
    // so it lives on the view beside ShowWater: every cutting view cuts at the
    // same plane, and switching between them keeps the slice you were reading.
    //
    // Only the plane moved, so only what reads it is redrawn. Every column is
    // resolved afresh and compared with what it showed (ColumnSample), and the
    // tiles holding a difference are repainted: a step through a hillside costs
    // one contour's worth of tiles, plus any water the plane is cutting through
    // and any stamp it is slicing. The marks are redrawn whatever the view, since
    // which slice an entity is on is theirs to answer.
    private void ApplyCutaway(int y)
    {
        int was = _view.CutawayY;
        bool wasCut = _view.IsCutAway;
        SetCutaway(y);
        if (_view.CutawayY == was)
        {
            return;
        }
        _marksDirty = true;
        if (!ActiveTool.View.CutsAway || _fullRebuildPending)
        {
            return;
        }
        // Leaving or reaching the top switches the cutting views between their
        // from-above and cut colouring, which is every column at once.
        if (wasCut != _view.IsCutAway || _samples == null)
        {
            RebuildFull();
            return;
        }
        RepaintChangedColumns(was);
        PushDisplay();
    }

    private void SetCutaway(int y)
    {
        _view.CutawayY = Mathf.Clamp(y, data.WorldMinY, data.WorldMaxY);
    }

    // Diff every column against what it last showed, at the plane's new level,
    // and repaint the 16x16 tiles holding a change. The samples are written here,
    // so the rebuilds below draw from them without resolving again.
    private void RepaintChangedColumns(int wasY)
    {
        IWorldMapView view = ActiveTool.View;
        int clipY = _view.CutawayY;
        bool waterVisible = _view.ShowWater && view.DrawsWater;
        int w = data.ImageWidth;
        int h = data.ImageHeight;
        const int Tile = ChunkState.SIZE;
        int tilesX = (w + Tile - 1) / Tile;
        int tilesZ = (h + Tile - 1) / Tile;
        if (_dirtyTiles == null || _dirtyTiles.Length != tilesX * tilesZ)
        {
            _dirtyTiles = new bool[tilesX * tilesZ];
        }
        Array.Clear(_dirtyTiles);
        int lo = Mathf.Min(wasY, clipY);
        int hi = Mathf.Max(wasY, clipY);
        int rockNow = StandOf(ColumnSample.Rock, clipY);
        bool showMinor = view.ShowsAllSteps;
        if (_standWas == null || _standWas.Length != _stand.Length)
        {
            _standWas = new int[_stand.Length];
        }
        Array.Copy(_stand, _standWas, _stand.Length);
        for (int pz = 0; pz < h; pz++)
        {
            int row = pz * w;
            int tileRow = pz / Tile * tilesX;
            for (int px = 0; px < w; px++)
            {
                int i = row + px;
                // Constant below `from` and from `to` up: a step wholly inside
                // either cannot change what the column shows.
                if (hi < _variesFrom[i] || lo >= _variesTo[i])
                {
                    if (_samples[i].IsRock)
                    {
                        _stand[i] = rockNow;
                    }
                    continue;
                }
                ColumnSample s = _ink.Sample(px, pz, clipY, waterVisible);
                _stand[i] = StandOf(s, clipY);
                bool alike = _ink.DrawsAlike(s, _samples[i]);
                _samples[i] = s;
                if (!alike)
                {
                    _dirtyTiles[tileRow + px / Tile] = true;
                }
            }
        }
        // A column can draw alike and still stand at a new height — rock stands
        // one above the plane, and water clipped by the plane drops with it — and
        // the step edges follow the stand. An edge's ink depends only on the
        // DIFFERENCE across it, so a sea dropping as one sheet moves none of its
        // own edges; only one whose difference changed is asked whether its ink
        // did.
        for (int pz = 0; pz < h; pz++)
        {
            int row = pz * w;
            for (int px = 0; px < w; px++)
            {
                int i = row + px;
                if (px + 1 < w)
                {
                    MarkMovedEdge(i, i + 1, showMinor, px, pz, px + 1, pz, tilesX);
                }
                if (pz + 1 < h)
                {
                    MarkMovedEdge(i, i + w, showMinor, px, pz, px, pz + 1, tilesX);
                }
            }
        }
        // A stamp is sliced at the plane, so one the step passed through redraws
        // its footprint. Above its top or below its base the plan is the same.
        foreach (SubscenePlacement stamp in _ctx.Placements.placements)
        {
            if (stamp == null || _ctx.SubsceneFor(stamp) == null)
            {
                continue;
            }
            int baseY = _ctx.StampBaseY(stamp);
            if (hi < baseY || lo >= baseY + _ctx.StampHeight(stamp) - 1)
            {
                continue;
            }
            Rect2I fp = _ctx.FootprintOf(stamp).Intersection(new Rect2I(0, 0, w, h));
            for (int tz = fp.Position.Y / Tile; tz <= (fp.End.Y - 1) / Tile && fp.Size.Y > 0; tz++)
            {
                for (int tx = fp.Position.X / Tile; tx <= (fp.End.X - 1) / Tile && fp.Size.X > 0; tx++)
                {
                    _dirtyTiles[tz * tilesX + tx] = true;
                }
            }
        }
        // One rebuild per horizontal run of dirty tiles.
        for (int tz = 0; tz < tilesZ; tz++)
        {
            int tx = 0;
            while (tx < tilesX)
            {
                if (!_dirtyTiles[tz * tilesX + tx])
                {
                    tx++;
                    continue;
                }
                int start = tx;
                while (tx < tilesX && _dirtyTiles[tz * tilesX + tx])
                {
                    tx++;
                }
                RebuildDisplay(new Rect2I(start * Tile, tz * Tile, (tx - start) * Tile, Tile), resolve: false);
            }
        }
    }

    // Redraw both sides of an edge whose difference moved if its ink did: the
    // line is drawn into the higher cell, so a flip of side is a change too.
    private void MarkMovedEdge(int a, int b, bool showMinor, int ax, int az, int bx, int bz, int tilesX)
    {
        int was = _standWas[a] - _standWas[b];
        int now = _stand[a] - _stand[b];
        if (was == now)
        {
            return;
        }
        if (EdgeClass(_standWas[a], _standWas[b], showMinor, ax, az, bx, bz)
            == EdgeClass(_stand[a], _stand[b], showMinor, ax, az, bx, bz))
        {
            return;
        }
        const int Tile = ChunkState.SIZE;
        _dirtyTiles[az / Tile * tilesX + ax / Tile] = true;
        _dirtyTiles[bz / Tile * tilesX + bx / Tile] = true;
    }

    // Which of EdgeInk's outcomes a step between two heights takes, and on
    // which side it is drawn, ignoring a spill (which does not depend on the
    // heights at all).
    private int EdgeClass(int h, int hn, bool showMinor, int px, int pz, int nx, int nz)
    {
        if (!EdgeInk(h - hn, showMinor, IsRoutedWall(h, hn, px, pz, nx, nz), false, out Color edge, out _))
        {
            return 0;
        }
        int kind = edge == ink.climbInk ? 4 : edge == ink.edgeInkSub2m ? 1 : edge == ink.edgeInk2m ? 2 : 3;
        return h > hn ? kind : -kind;
    }

    // Reported on EVERY tool, including the ten whose view does not cut. The
    // plane is shared state and Q/E moves it whatever is active, so a tool that
    // said nothing about it made the keys read as broken — and on a cutting tool
    // parked at the world top, the dozens of presses before the plane reaches
    // any ground read the same way.
    private string CutawayText()
    {
        if (!ActiveTool.View.CutsAway)
        {
            return $"Cutaway Y={_view.CutawayY} (this tool does not cut)";
        }
        return _view.IsCutAway ? $"Cutaway Y={_view.CutawayY}" : "Cutaway off (above the world)";
    }

    // T/G: the brush box's height, on the tools whose brush has one.
    private void AdjustBrushHeight(int dir)
    {
        ActiveTool.AdjustBrushHeight(_ctx, dir);
        UpdateHud();
    }

    // R/F, with shift reaching the tool's secondary level where it has one.
    // Bracketed like a stroke: for most tools this only moves a tool parameter
    // and the edit drops itself, but the scene, entity, trigger and bomb-wall
    // tools turn or raise what they have SELECTED, which is document state.
    //
    // Repaints only what the tool says it changed in the map's pixels — a
    // stamp's footprints, or nothing. Everything else R/F can move is on the
    // overlay, which is redrawn regardless.
    private void AdjustLevelKey(InputEvent e, int dir)
    {
        _history.Begin(ActiveTool.Name).TouchPlacements(_ctx);
        bool shifted = e is InputEventKey key && key.ShiftPressed;
        Rect2I? repaint = null;
        if (!shifted || !ActiveTool.AdjustSecondaryLevel(_ctx, dir, out repaint))
        {
            repaint = ActiveTool.AdjustLevel(_ctx, dir);
        }
        _history.Commit();
        if (repaint.HasValue)
        {
            RebuildDisplay(repaint.Value);
            PushDisplay();
        }
        _marksDirty = true;
        RefreshEntityHighlight();
        UpdateHud();
        GetViewport().SetInputAsHandled();
    }

    public override void _UnhandledInput(InputEvent e)
    {
        if (ConsoleUI.IsOpen)
        {
            return;
        }

        if (e.IsActionPressed("TogglePause"))
        {
            TogglePauseMenu();
            GetViewport().SetInputAsHandled();
            return;
        }
        // Everything below edits the document, and none of it should happen
        // behind an open menu. Ctrl+S is the exception: it is the one binding
        // that means the same thing whatever is on screen.
        if (pauseMenu != null && pauseMenu.Visible)
        {
            if (e is InputEventKey save && save.Pressed && !save.Echo
                && save.Keycode == Key.S && save.CtrlPressed)
            {
                SaveAndBake();
                GetViewport().SetInputAsHandled();
            }
            return;
        }
        // T/G: brush box height (tunnel ceiling, block thickness).
        if (e.IsActionPressed("EditorBrushTaller"))   // T
        {
            AdjustBrushHeight(1);
            GetViewport().SetInputAsHandled();
            return;
        }
        if (e.IsActionPressed("EditorBrushShorter"))  // G
        {
            AdjustBrushHeight(-1);
            GetViewport().SetInputAsHandled();
            return;
        }
        // Q/E: the cutaway. NOT bracketed as an edit: a cutaway is what the map is
        // showing, not anything the document holds, so there is nothing to undo.
        if (e.IsActionPressed("EditorClipUp"))    // E
        {
            ApplyCutaway(_view.CutawayY + 1);
            UpdateHud();
            GetViewport().SetInputAsHandled();
            return;
        }
        if (e.IsActionPressed("EditorClipDown"))  // Q
        {
            ApplyCutaway(_view.CutawayY - 1);
            UpdateHud();
            GetViewport().SetInputAsHandled();
            return;
        }
        if (e.IsActionPressed("EditorUp"))  // R — active elevation / carve level up
        {
            AdjustLevelKey(e, 1);
            return;
        }
        if (e.IsActionPressed("EditorDown"))  // F — active elevation / carve level down
        {
            AdjustLevelKey(e, -1);
            return;
        }

        if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            // 1..9 pick the active tool's option — the thing you change often
            // mid-stroke. Switching tool is the toolbar. Tools whose
            // options are a discovered palette decline the keys entirely rather
            // than binding nine of an open-ended list; the option row labels
            // digits only where they work, so the affordance follows the tool.
            if (ActiveTool.NumberKeys && k.Keycode >= Key.Key1 && k.Keycode <= Key.Key9)
            {
                int index = (int)(k.Keycode - Key.Key1);
                if (index < ActiveTool.Options(_ctx).Length)
                {
                    SelectOption(index);
                    GetViewport().SetInputAsHandled();
                    return;
                }
            }
            if (k.Keycode == Key.S && k.CtrlPressed)
            {
                SaveAndBake();
                GetViewport().SetInputAsHandled();
                return;
            }
            if (k.Keycode == Key.Z && k.CtrlPressed)
            {
                // Ctrl+Shift+Z redoes as well as Ctrl+Y — both conventions are
                // in the wild and neither costs anything to answer.
                if (k.ShiftPressed) { Redo(); } else { Undo(); }
                GetViewport().SetInputAsHandled();
                return;
            }
            if (k.Keycode == Key.Y && k.CtrlPressed)
            {
                Redo();
                GetViewport().SetInputAsHandled();
                return;
            }
            switch (k.Keycode)
            {
                case Key.W:
                    _view.ShowWater = !_view.ShowWater;
                    RebuildFull();
                    UpdateHud();
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.X:
                {
                    // Bracketed: the scene tool's mode is the SELECTED stamp's
                    // seating, which is document state. Elsewhere it moves a tool
                    // parameter and the edit drops itself.
                    _history.Begin(ActiveTool.Name).TouchPlacements(_ctx);
                    bool handled = ActiveTool.ToggleMode(_ctx);
                    _history.Commit();
                    if (handled)
                    {
                        // A stamp's mode says what it follows LATER; nothing
                        // drawn moves on the press.
                        _marksDirty = true;
                        UpdateHud();
                        GetViewport().SetInputAsHandled();
                        return;
                    }
                    break;
                }
                case Key.Bracketleft:
                    AdjustRadius(-1);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Bracketright:
                    AdjustRadius(1);
                    GetViewport().SetInputAsHandled();
                    return;
            }
        }
    }

    // Escape. Without a menu wired there is nothing to open and Escape keeps its
    // old meaning, so the painter is never a screen you cannot leave.
    private void TogglePauseMenu()
    {
        if (pauseMenu == null)
        {
            onQuitToMenu?.Invoke();
            return;
        }
        // A row still being typed into has to reach the entry before the menu
        // covers it — the Save button is one click away.
        hud.entityInspector?.FlushPendingEdit();
        pauseMenu.SetOpen(!pauseMenu.Visible);
    }

    // Write the document, then hand the bake to a separate process that reads
    // what was just written. A save while a bake is running kills it and starts
    // again from the newer document; the process outlives the painter.
    private void SaveAndBake()
    {
        // Ctrl+S while a property row still holds focus: the value has to reach
        // the entry before the document is written, or the save records the text
        // that was there before it was typed.
        hud.entityInspector?.FlushPendingEdit();
        _ctx.Save();

        // Re-read the prop lists and their scenes so the preview matches what
        // the bake (which loads them fresh) will fill from: the two have to
        // agree, and they would not if the bake measured a trunk the dots were
        // still drawn for.
        _ctx.RefreshPropAssets();
        RebuildFull();
        PushDisplay();

        if (!WorldMapBakeProcess.Restart(data))
        {
            hud.SetStatus("Saved layers (bake could not start - see console)");
            return;
        }
        hud.SetStatus("Saved layers");
        // Behind the document until this bake lands and replaces it.
        MarkReachStale();
        _watchingBake = true;
        _bakeHoldSeconds = 0d;
        _bakePollSeconds = 0d;
        hud.SetBakeProgress(true, 0f, "Baking: Starting (0%)");
    }

    // Bake readout, polled off the bake process's status file.
    private void TickBakeProgress(double delta)
    {
        if (_bakeHoldSeconds > 0d)
        {
            _bakeHoldSeconds -= delta;
            if (_bakeHoldSeconds <= 0d)
            {
                hud.SetBakeProgress(false, 0f, "");
            }
            return;
        }
        _bakePollSeconds -= delta;
        if (_bakePollSeconds > 0d)
        {
            return;
        }
        _bakePollSeconds = BakePollIntervalSeconds;

        string hike = data.OutputWorldPath;
        if (string.IsNullOrEmpty(hike))
        {
            return;
        }
        WorldMapBakeProcess.Status? read = WorldMapBakeProcess.Read(hike);
        if (read == null)
        {
            return;
        }
        WorldMapBakeProcess.Status s = read.Value;
        if (s.State == WorldMapBakeProcess.EState.Running)
        {
            // Also how a bake started before the painter was reopened is picked up.
            _watchingBake = true;
            hud.SetBakeProgress(true, s.Ratio, $"Baking: {s.Phase} ({s.Ratio * 100f:0}%)");
            return;
        }
        if (!_watchingBake)
        {
            return;
        }
        _watchingBake = false;
        if (s.State == WorldMapBakeProcess.EState.Succeeded)
        {
            LoadReachReport();
            if (ActiveTool.View is MobView)
            {
                RebuildFull();
            }
            UpdateHud();
        }
        hud.SetBakeProgress(true, 1f, s.State == WorldMapBakeProcess.EState.Succeeded
            ? $"Baked .hike in {s.ElapsedMs / 1000f:0.0}s"
            : $"Bake failed - see {System.IO.Path.GetFileName(WorldMapBakeProcess.LogPath(hike))}");
        _bakeHoldSeconds = bakeResultHoldSeconds;
    }

    // The last bake's spawn reach report, and whether the document has moved on
    // since it. Hashing the document reads its files, so this runs on open and
    // when a bake lands, never per frame.
    private void LoadReachReport()
    {
        string hike = data.OutputWorldPath;
        _view.Reach = string.IsNullOrEmpty(hike) ? null : SpawnReachReport.Read(SpawnReachReport.PathFor(hike));
        _view.ReachStale = _view.Reach != null
            && _view.Reach.DocumentHash != WorldMapData.HashDocument(data.ResourcePath);
    }

    private void MarkReachStale()
    {
        if (_view?.Reach != null && !_view.ReachStale)
        {
            _view.ReachStale = true;
            UpdateHud();
        }
    }

    // (Re)build the display image at the current scale. Called on open and on
    // every zoom, since the buffer, the image and the texture are all sized by
    // pixelsPerMeter.
    private void AllocateDisplay()
    {
        _display = Image.CreateEmpty(DisplayWidth, DisplayHeight, false, Image.Format.Rgba8);
        _pixels = new byte[DisplayWidth * DisplayHeight * 4];
        RebuildDisplay(new Rect2I(0, 0, data.ImageWidth, data.ImageHeight));
        _display.SetData(DisplayWidth, DisplayHeight, false, Image.Format.Rgba8, _pixels);
        _displayTex = ImageTexture.CreateFromImage(_display);
        canvas.PixelsPerTexel = pixelsPerMeter;
        canvas.Zoom = ZoomFactor;
        canvas.SetDisplay(_displayTex, DisplayWidth, DisplayHeight);
    }

    // Ctrl+wheel. The canvas anchors the pan on the metre under the cursor once
    // this returns, so it has to see the new scale before it does.
    private void AdjustZoom(int dir)
    {
        int next = Mathf.Clamp(_zoomIndex + dir, 0, MaxZoomIndex);
        if (next == _zoomIndex)
        {
            return;
        }
        int wasRaster = pixelsPerMeter;
        _zoomIndex = next;
        // Only a change of RASTER touches the buffer. Magnifying is a draw-time
        // property, so those notches reallocate nothing and repaint nothing.
        if (pixelsPerMeter != wasRaster)
        {
            AllocateDisplay();
        }
        canvas.Zoom = ZoomFactor;
        canvas.Refresh();
        UpdateHud();
    }

    // Brush size by one step, shared by the mouse wheel and the [ ] keys.
    private void AdjustRadius(int dir)
    {
        float r = ActiveTool.Radius;
        float step = Mathf.Max(1f, r * brushStepFraction);
        ActiveTool.Radius = Mathf.Clamp(r + dir * step, minBrushRadius, maxBrushRadius);
        canvas.CursorRadiusTexels = ActiveTool.Radius;
        canvas.Refresh();   // the ring resizes now, without waiting for a mouse move
        UpdateHud();
    }

    // Rewrite the open document wholesale (resize, re-canvas, rotate) and pick
    // the result back up.
    //
    // These operations read the layer FILES and rewrite them, so the live
    // images have to be saved first or a session's painting would be silently
    // replaced by whatever was last on disk. Afterwards everything sized by the
    // map is rebuilt: the state, the display buffer, and the history — whose
    // snapshots are tiles of the OLD layout and would restore garbage.
    public void ApplyDocumentRewrite(System.Func<WorldMapData, bool> action)
    {
        _ctx.Save();
        if (!action(data))
        {
            return;
        }
        _ctx = new WorldMapState(data);
        _view = new WorldMapView(data);
        _ink = new WorldMapInk(_ctx, ink, _view);
        _history = new MapHistory(_ctx, undoDepth);
        _history.onChanged = MarkReachStale;
        LoadReachReport();
        AllocateDisplay();
        RebuildFull();
        PushDisplay();
        UpdateHud();
    }

    private void Undo()
    {
        MapEdit edit = _history.Undo();
        if (edit == null)
        {
            return;
        }
        _ctx.InvalidateAllHeights();
        RebuildFull();
        PushDisplay();
        UpdateHud();
        GD.Print($"WorldMapPainter: undo {edit.Name}");
    }

    private void Redo()
    {
        MapEdit edit = _history.Redo();
        if (edit == null)
        {
            return;
        }
        _ctx.InvalidateAllHeights();
        RebuildFull();
        PushDisplay();
        UpdateHud();
        GD.Print($"WorldMapPainter: redo {edit.Name}");
    }

    private bool OnCanvasStrokeStart(Vector2I texel, EStrokeMods mods)
    {
        // Clicking the map means you are done typing — but the canvas takes no
        // focus, so the property panel would never hear about it and the typed
        // value would sit uncommitted until the row was destroyed. Ahead of the
        // stroke's own edit, so a text change is its own undo step. The option
        // filter gives the keys back for the same reason.
        hud.entityInspector?.FlushPendingEdit();
        hud.ReleaseOptionFilter();
        // B held: the whole press is a fill, and ends here like the cutaway aim
        // below — a drag after it must not turn into a brush stroke.
        if ((mods & EStrokeMods.Fill) != 0)
        {
            FloodFill(texel, (mods & EStrokeMods.Secondary) != 0);
            return false;
        }
        // alt+RMB aims the CUTAWAY at the floor under it, with headroom to stand
        // in — the one gesture that moves the plane without hunting for Q/E.
        // Only where a cutaway is on screen: elsewhere it would silently consume
        // a press whose effect nothing can show, so alt+RMB keeps its ordinary
        // tool-pick meaning there.
        if ((mods & (EStrokeMods.Pick | EStrokeMods.Secondary))
            == (EStrokeMods.Pick | EStrokeMods.Secondary)
            && ActiveTool.View.CutsAway)
        {
            int floor = _ctx.PlacementFloor(texel.X, texel.Y, _view.CutawayY);
            if (floor >= data.WorldMinY)
            {
                ApplyCutaway(floor + cutawayHeadroom);
                UpdateHud();
            }
            // The whole press is spent on the plane and never reaches the tool:
            // held open, a drag before release became an RMB erase stroke and
            // deleted whatever was under the click.
            return false;
        }
        // Opened on every press, including ones that paint nothing (an
        // alt+click pick, a click on empty ground): an edit that captured no
        // change is dropped at commit rather than costing an undo slot.
        //
        // The placement list is touched up front because a stamp's edit is not
        // spatial — the tool may add, delete or turn an entry, and the region
        // the brush covers says nothing about which.
        _history.Begin(ActiveTool.Name).TouchPlacements(_ctx);
        ActiveTool.BeginStroke(_ctx, _view, texel, mods);
        if ((mods & EStrokeMods.Pick) != 0)
        {
            UpdateHud();   // the picked value is the tool's parameter now
        }
        return true;
    }

    // Bucket fill from a column: the 4-connected cells whose key matches the
    // seed's, written by the active tool as one undo step. A tool with no fill
    // (or an op without one) makes the press do nothing rather than fall back to
    // a brush stamp the author did not ask for.
    private void FloodFill(Vector2I texel, bool erase)
    {
        WorldMapFill fill = ActiveTool.Fill(_ctx, _view, erase);
        if (fill == null)
        {
            GD.Print($"WorldMapPainter: {ActiveTool.Name} has no fill"
                + (erase ? " for RMB" : "") + " at its current settings");
            return;
        }
        int cell = Mathf.Max(1, fill.CellSize);
        int w = (data.ImageWidth + cell - 1) / cell;
        int h = (data.ImageHeight + cell - 1) / cell;
        int seedX = Mathf.Clamp(texel.X / cell, 0, w - 1);
        int seedZ = Mathf.Clamp(texel.Y / cell, 0, h - 1);
        long seedKey = fill.KeyAt(seedX * cell, seedZ * cell);

        // Gather first, write after — see WorldMapFill.
        var visited = new bool[w * h];
        var region = new List<int>();
        var open = new Stack<int>();
        int seed = seedZ * w + seedX;
        visited[seed] = true;
        open.Push(seed);
        int minX = seedX, minZ = seedZ, maxX = seedX, maxZ = seedZ;
        while (open.Count > 0)
        {
            int i = open.Pop();
            region.Add(i);
            int cx = i % w;
            int cz = i / w;
            minX = Mathf.Min(minX, cx);
            maxX = Mathf.Max(maxX, cx);
            minZ = Mathf.Min(minZ, cz);
            maxZ = Mathf.Max(maxZ, cz);
            for (int d = 0; d < 4; d++)
            {
                int nx = cx + (d == 0 ? 1 : d == 1 ? -1 : 0);
                int nz = cz + (d == 2 ? 1 : d == 3 ? -1 : 0);
                if (nx < 0 || nz < 0 || nx >= w || nz >= h)
                {
                    continue;
                }
                int n = nz * w + nx;
                if (visited[n])
                {
                    continue;
                }
                visited[n] = true;
                if (fill.KeyAt(nx * cell, nz * cell) == seedKey)
                {
                    open.Push(n);
                }
            }
        }

        Rect2I bounds = new Rect2I(minX * cell, minZ * cell,
            (maxX - minX + 1) * cell, (maxZ - minZ + 1) * cell)
            .Intersection(new Rect2I(0, 0, data.ImageWidth, data.ImageHeight));
        _history.Begin($"{ActiveTool.Name} fill").TouchRect(_ctx, bounds);
        foreach (int i in region)
        {
            fill.Write(i % w * cell, i / w * cell);
        }
        _history.Commit();
        _ctx.InvalidateHeights(bounds);
        RebuildDisplay(ExpandToChunks(bounds));
        PushDisplay();
        UpdateHud();
        GD.Print($"WorldMapPainter: {ActiveTool.Name} fill, {region.Count} "
            + (cell > 1 ? "chunks" : "columns"));
    }

    private void OnCanvasPaint(Vector2I texel, bool erase)
    {
        // BEFORE the write, which is the only time the old values are readable.
        // The brush rect rather than the tool's own dirty rect: that one is only
        // known after Paint has run, and a stamp's dirty rect covers a footprint
        // it did not raster-write anyway.
        _history.Begin(ActiveTool.Name).TouchRect(_ctx,
            ActiveTool.TouchRect(_ctx, texel, erase) ?? BrushRect(texel, ActiveTool.Radius));
        ActiveTool.Paint(_ctx, _view, brush, texel, erase);
        // Elevation or roughness may have moved, and weathering is derived from
        // both over a neighbourhood, so the cached height field has to go.
        _ctx.InvalidateHeights(BrushRect(texel, ActiveTool.Radius));
        // Entity marks are on the overlay, so a placement that moved leaves
        // nothing behind in the pixels; the rect is only what the tool wrote.
        RebuildDisplay(ExpandToChunks(ActiveTool.LastPaintRect ?? BrushRect(texel, ActiveTool.Radius)));
        // A click that grabs an entity un-highlights whatever was selected
        // before, and that one can be anywhere on the map — the rect under the
        // cursor says nothing about where.
        RefreshEntityHighlight();
        // What the cursor is over may be what this stroke just placed or just
        // deleted, and neither moves the mouse.
        SetHoverEntity(ActiveTool.EntityUnder(_ctx, _view, texel), ActiveTool.SceneEntityUnder(_ctx, _view, texel));
        PushDisplay();
    }

    // Deferred to _Process, so several calls in one frame cost ONE rebuild. Key
    // repeat is why: Q/E scrubs the cutaway and every press rebuilt the whole
    // map synchronously, so holding the key queued rebuilds faster than they
    // could run and the painter stopped answering the keyboard.
    private void RebuildFull()
    {
        _fullRebuildPending = true;
        PushDisplay();
    }

    private bool _fullRebuildPending;

    // Colour every metre cell in the rect, then outline the voxel edges inside
    // it. Two passes, because an edge is drawn into one of the two cells that
    // share it and a single interleaved pass would paint base colour over a line
    // already laid down.
    //
    // Two different inflations, and the difference matters. Edges are drawn one
    // metre out from the stroke, because relief reads its neighbours and a cell
    // just outside the stroke owns the edge it shares with one inside it. Base
    // colour is filled one metre wider STILL, because an edge inks the higher of
    // the two cells it divides, which can be a cell beyond the edge range: fill
    // it and that pixel is fresh before the ink lands, skip it and every repaint
    // blends more ink onto the last, so the outline creeps darker as you paint
    // over the same ground. (Rebuilding one rect repeatedly over unchanged data
    // must be idempotent; it was not.)
    //
    // `resolve` false means the caller has already written the samples over the
    // range this reads (ApplyCutaway resolves every column to diff them).
    private void RebuildDisplay(Rect2I rect, bool resolve = true)
    {
        IWorldMapView view = ActiveTool.View;
        Vector3 light = LightVector();
        float flat = Mathf.Max(light.Y, 0.001f);   // shade of level ground

        int x0 = Mathf.Max(0, rect.Position.X - 1);
        int z0 = Mathf.Max(0, rect.Position.Y - 1);
        int x1 = Mathf.Min(data.ImageWidth, rect.Position.X + rect.Size.X + 1);
        int z1 = Mathf.Min(data.ImageHeight, rect.Position.Y + rect.Size.Y + 1);
        if (x0 >= x1 || z0 >= z1)
        {
            return;
        }

        // ONE range for all three passes, and ink clipped to it. The invariant
        // that matters: every cell whose pixels are repainted must have all its
        // overlays redrawn, and nothing may ink a cell that was not repainted.
        // Ranges that differed per pass broke it in both directions — a wider
        // fill erased outlines and dots in the ring it repainted but did not
        // redraw (they flickered as you painted), and a wider ink pass blended
        // over pixels that were never refreshed (they darkened stroke by
        // stroke). Anything clipped away belongs to a cell this rebuild did not
        // touch, so its existing pixels are already correct.
        int ppm = pixelsPerMeter;
        _clipX0 = x0 * ppm;
        _clipZ0 = z0 * ppm;
        _clipX1 = x1 * ppm;
        _clipZ1 = z1 * ppm;

        bool cut = view.CutsAway && _view.IsCutAway;
        int clipY = cut ? _view.CutawayY : int.MaxValue;
        // Is water VISIBLE on this map right now? One question, three answers
        // that have to agree: whether the colour shows it, what the outlines
        // follow — the water surface where water is drawn, so the sea reads as
        // one flat sheet with a line only at its shore instead of contouring a
        // seabed nothing can see through the opaque water above it — and whether
        // spill edges are inked at all, since a teal line on a map with no water
        // on it marks something that is not on screen.
        bool waterVisible = _view.ShowWater && view.DrawsWater;
        if (resolve)
        {
            ResolveSamples(x0, z0, x1, z1, clipY, waterVisible);
        }

        // Stamps draw on EVERY view, not only the scene tool's. A building is a
        // fact about the ground you need while painting the things that sit
        // beside it — the same argument climbing routes and spill edges are
        // inked everywhere — and a footprint you cannot see is one you scatter
        // props into. Resolved ONCE per rebuild: the hit test walks the
        // placement list, and asking per texel would make drawing the map cost
        // more the more buildings the document holds.
        WorldMapState.StampPlan stamps =
            _ctx.PlanStamps(new Rect2I(x0, z0, x1 - x0, z1 - z0), clipY);
        // Only the scene tool answers with a selection, so the highlight shows
        // while stamps are being edited and the plan stays plain elsewhere.
        SubscenePlacement selectedStamp = ActiveTool.SelectedPlacement;
        bool anyStamps = stamps.Stamps.Length > 0;

        // OFF by default, and the guard is the point: C# evaluates arguments
        // eagerly, so `Lerp(1, ReliefShade(...), 0)` still paid for the hillshade
        // — four Image.GetPixel calls per cell, 120 ms of a 620 ms rebuild — to
        // multiply it by zero.
        bool relief = reliefStrength > 0f;

        int w = data.ImageWidth;
        for (int pz = z0; pz < z1; pz++)
        {
            for (int px = x0; px < x1; px++)
            {
                ColumnSample s = _samples[pz * w + px];
                Color c = view.ColorAt(_ink, px, pz, s);
                if (anyStamps)
                {
                    c = _ink.StampColorAt(stamps, px, pz, c, selectedStamp);
                }
                if (relief)
                {
                    // Shading water would put the seabed's shape straight back
                    // into a colour whose whole job is to say you cannot see the
                    // ground.
                    float mul = _ink.IsSubmerged(px, pz)
                        ? 1f
                        : Mathf.Lerp(1f, _ink.ReliefShade(px, pz, light) / flat, reliefStrength);
                    c = new Color(
                        Mathf.Clamp(c.R * mul, 0f, 1f),
                        Mathf.Clamp(c.G * mul, 0f, 1f),
                        Mathf.Clamp(c.B * mul, 0f, 1f));
                }
                FillCell(px, pz, c, s.Buried);
            }
        }

        // Sub-2m lines only where colour is not already saying the height.
        bool showMinor = view.ShowsAllSteps;
        // Starts one cell BEFORE the repainted range: a cell's -X and -Z edges
        // are owned by its left and upper neighbours, so iterating only the
        // repainted cells leaves the first row and column of the rebuild without
        // the lines their neighbours draw. Ink is still clipped to the repainted
        // range, so reaching back cannot touch anything that was not refreshed.
        for (int pz = Mathf.Max(0, z0 - 1); pz < z1; pz++)
        {
            for (int px = Mathf.Max(0, x0 - 1); px < x1; px++)
            {
                DrawStepEdges(px, pz, showMinor);
            }
        }

        // Third pass: one dot per column that will really spawn. Runs the same
        // resolution the bake runs, so this is the result rather than an
        // impression of it.
        // Over the FILL range, not the edge range: the fill runs one cell wider,
        // so dotting only the narrower range left a one-cell ring whose base
        // colour was repainted and whose dots were never put back. Every stroke
        // erased that ring, and the next stroke over it restored them — which
        // reads as the dots flickering while you paint.
        //
        // Props are NOT gated on zoom, and mobs are. A prop layer places one per
        // painted column, so its dots ARE the painted region — a smear of them
        // is the answer, and hiding it zoomed out hides the barrier you came to
        // look at. A mob dot is one roll off a rate, where a smear says nothing
        // and needs a couple of pixels per metre to read at all.
        bool showsProps = view.PreviewLayer.HasFlag(ESpawnPreview.Props);
        if (showsProps)
        {
            DrawPropDots(x0, z0, x1, z1, cut, _markedPropList);
        }
        else
        {
            // A view about something else still shows where the barriers are,
            // receded so its own colour stays the answer.
            DrawPropDots(x0, z0, x1, z1, cut, null, ink.propDotDimAlpha);
        }
        if (view.PreviewLayer.HasFlag(ESpawnPreview.Mobs) && ppm >= 2)
        {
            // Cut away, the dots are the scatter of whatever floor the cut
            // exposes, passages included — the floor the sample already holds.
            System.Func<int, int, int> previewAt = cut
                ? (px, pz) => _ctx.PreviewMobOnFloor(px, pz, _samples[pz * w + px].Floor)
                : _ctx.PreviewMobAt;
            DrawSpawnDots(x0, z0, x1, z1, _ctx.ScatterSets, previewAt, _markedScatter);
        }
        // Entities, the spawn and the trigger / bomb-wall boxes are NOT drawn
        // here: they are the overlay's (BuildMarks), so they never cost a repaint.
        _marksDirty = true;
    }

    // ---- The overlay: what is drawn OVER the map ------------------------------

    // Every mark, from the placement lists. Costs the number of placements, not
    // the number of cells, which is why hovering, selecting or turning an entity
    // no longer repaints a pixel of the map.
    private void BuildMarks()
    {
        _marks.Clear();
        IWorldMapView view = ActiveTool.View;
        int clipY = view.CutsAway && _view.IsCutAway ? _view.CutawayY : int.MaxValue;
        // One raster pixel, in metres: the width a line has always been drawn at.
        float pixel = 1f / pixelsPerMeter;

        // On a map that shows props, the hand-placed entities and the player
        // spawn in full. A chest or a well is a fact about the ground you need
        // while placing the things that stand beside it — the same argument
        // stamps and spill edges are drawn everywhere — and in scene placement
        // particularly, a house dropped on top of one is the mistake this
        // prevents. Elsewhere, a faint dot each.
        if (view.PreviewLayer.HasFlag(ESpawnPreview.Props))
        {
            AddEntityMarks(clipY, pixel);
        }
        else
        {
            AddEntityGhosts(clipY);
        }

        // Trigger boxes and bomb walls on EVERY view, as outlines: where an
        // event fires, and which rock gives way, are facts about the ground
        // worth seeing while painting anything near them.
        AddBoxMarks(_ctx.Placements.triggers, ActiveTool is TriggerTool, ink.triggerInk, ink.triggerSelectedInk,
            _ => true, p => _ctx.TriggerTexelRect(p), p => _ctx.IsTriggerShown(p, clipY), pixel);
        AddBoxMarks(_ctx.Placements.entities, ActiveTool is BombWallTool || ActiveTool is EntityTool,
            ink.bombWallInk, ink.bombWallSelectedInk,
            p => WorldMapState.BombWallOf(p) != null, p => _ctx.BombWallTexelRect(p),
            p => _ctx.IsBombWallShown(p, clipY), pixel);
    }

    // Each box as a one-pixel outline: faint everywhere, full strength under the
    // tools that edit it, the selection washed and its corners marked so the
    // resize handles can be found.
    private void AddBoxMarks(EntityPlacement[] list, bool active, Color baseInk, Color selectedInk,
        System.Func<EntityPlacement, bool> isBox, System.Func<EntityPlacement, Rect2I> rectOf,
        System.Func<EntityPlacement, bool> isShown, float pixel)
    {
        EntityPlacement selected = active ? ActiveTool.SelectedEntity : null;
        foreach (EntityPlacement placement in list)
        {
            if (placement == null || !isBox(placement) || !isShown(placement))
            {
                continue;
            }
            Rect2I r = rectOf(placement);
            bool isSelected = placement == selected;
            bool isHover = active && placement == _hoverEntity;
            Color line = isSelected || isHover ? selectedInk : baseInk;
            if (active && !isSelected && !isHover)
            {
                line.A = 1f;
            }
            var box = new Rect2(r.Position, r.Size);
            if (isSelected && ink.triggerFillAlpha > 0f)
            {
                Color wash = selectedInk;
                wash.A = ink.triggerFillAlpha;
                _marks.AddFill(box.Grow(-pixel), wash);
            }
            _marks.AddFrame(box, line, pixel);
            if (isSelected)
            {
                // The corner cells are the handles a drag resizes from.
                _marks.AddFill(new Rect2(r.Position.X, r.Position.Y, 1, 1), line);
                _marks.AddFill(new Rect2(r.End.X - 1, r.Position.Y, 1, 1), line);
                _marks.AddFill(new Rect2(r.Position.X, r.End.Y - 1, 1, 1), line);
                _marks.AddFill(new Rect2(r.End.X - 1, r.End.Y - 1, 1, 1), line);
            }
        }
    }

    // The entities on a view that does not show props: a faint dot each, no
    // highlight and no facing line — where things stand, not what they are.
    private void AddEntityGhosts(int clipY)
    {
        int ppm = pixelsPerMeter;
        float size = Mathf.Clamp(Mathf.RoundToInt(ppm * ink.propDotFraction), 1, ppm) / (float)ppm;
        float off = (1f - size) * 0.5f;
        foreach (EntityPlacement placement in _ctx.Placements.entities)
        {
            // A bomb wall is drawn as its box on every view.
            if (placement == null || WorldMapState.BombWallOf(placement) != null
                || !_ctx.IsEntityShown(placement, clipY))
            {
                continue;
            }
            Vector2I at = _ctx.TexelXZ(placement.anchorXZ);
            _marks.AddFill(new Rect2(at.X + off, at.Y + off, size, size), ink.entityGhostInk);
        }
    }

    // Only the marks on the slice the map shows (IsEntityShown): nothing above
    // the cut, nothing under the floor that is visible. Every one is a cell, so
    // a building's storeys would otherwise draw on top of one another.
    //
    // Everything the tool is picking out grows — the hover, the selection, and
    // every match — so the palette's answer reads at a glance instead of as a
    // colour difference between one-metre dots.
    private void AddEntityMarks(int clipY, float pixel)
    {
        // Only the entity tool answers with a selection or an entry, so the marks
        // stay plain while another tool is active.
        EntityPlacement selected = ActiveTool.SelectedEntity;
        SpawnEntryData match = ActiveTool.SelectedEntry(_ctx);
        int grow = Mathf.Max(0, ink.entityMarkHighlightRadius);
        AddSceneEntityMarks(grow, clipY, pixel);
        // Lines in a second pass, so a neighbour's grown mark drawn later in the
        // list cannot paint over one.
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (EntityPlacement placement in _ctx.Placements.entities)
            {
                if (placement == null || WorldMapState.BombWallOf(placement) != null
                    || !_ctx.IsEntityShown(placement, clipY))
                {
                    continue;
                }
                bool isSelected = placement == selected;
                bool isMatch = !isSelected && placement.IsFrom(match);
                int r = isSelected || isMatch || placement == _hoverEntity ? grow : 0;
                Vector2I at = _ctx.TexelXZ(placement.anchorXZ);
                Color mark = isSelected ? ink.entitySelectedInk
                    : isMatch ? ink.entityMatchInk
                    : ink.entityInk;
                if (pass == 0)
                {
                    _marks.AddFill(new Rect2(at.X - r, at.Y - r, 2 * r + 1, 2 * r + 1), mark);
                }
                else
                {
                    AddFacingLine(EntityPlacement.Direction(placement.facing), at, r, mark, pixel);
                    // Which stations a campsite gathers is its radius.
                    if (placement.Entry is CampsiteSpawnEntry campsite)
                    {
                        _marks.AddRing(new Vector2(at.X + 0.5f, at.Y + 0.5f), campsite.radius, mark, pixel);
                    }
                }
            }
        }
        if (_ctx.Placements.hasSpawn && _ctx.IsSpawnShown(clipY))
        {
            Vector2I at = _ctx.TexelXZ(_ctx.Placements.spawnXZ);
            _marks.AddFill(new Rect2(at.X, at.Y, 1, 1), ink.spawnInk);
        }
    }

    // The entities the stamped scenes place, in their own ink: they move with
    // their stamp and the tool will not drag or delete them, so they must not
    // read as hand placements. One edited for its stamp takes the edited ink.
    private void AddSceneEntityMarks(int grow, int clipY, float pixel)
    {
        SceneEntityTarget selected = ActiveTool.SelectedSceneEntity;
        _sceneLines.Clear();
        foreach (SubscenePlacement stamp in _ctx.Placements.placements)
        {
            SubsceneState sub = _ctx.SubsceneFor(stamp);
            if (sub == null)
            {
                continue;
            }
            int seatY = _ctx.SeatY(stamp);
            foreach (SceneEntity entity in sub.Entities)
            {
                if (!_ctx.IsSceneEntityShown(stamp, sub, entity, seatY, clipY))
                {
                    continue;
                }
                Vector2I at = _ctx.SceneEntityTexel(stamp, sub, entity);
                bool isSelected = selected != null && selected.Stamp == stamp && selected.Id == entity.Id;
                bool isHover = _hoverScene != null && _hoverScene.Stamp == stamp && _hoverScene.Id == entity.Id;
                int r = isSelected || isHover ? grow : 0;
                Color mark = isSelected ? ink.entitySelectedInk
                    : stamp.OverrideFor(entity.Id)?.custom != null ? ink.sceneEntityEditedInk
                    : ink.sceneEntityInk;
                _marks.AddFill(new Rect2(at.X - r, at.Y - r, 2 * r + 1, 2 * r + 1), mark);
                _sceneLines.Add((new Vector2(Mathf.Sin(entity.RotationY), Mathf.Cos(entity.RotationY)), at, r, mark));
            }
        }
        // Lines after every mark, so a neighbour's grown mark drawn later in the
        // list cannot paint over one.
        foreach ((Vector2 dir, Vector2I at, int r, Color mark) in _sceneLines)
        {
            AddFacingLine(dir, at, r, mark, pixel);
        }
    }

    private readonly List<(Vector2 dir, Vector2I at, int r, Color mark)> _sceneLines = new();

    // Which way an entity is aimed, as a one-pixel line out of its mark. A facing
    // is a direction, and the diagonal half of the eight it can hold would come
    // out as a staircase of metre blocks, so it is a line rather than cells. Only
    // for an entry that reads a facing, so a line on the map always means
    // something the bake will honour.
    //
    // The line starts where it leaves the mark's (possibly grown) square, so its
    // full length always shows OUTSIDE the mark — from the centre, a highlighted
    // mark swallowed nearly all of it in its own colour. Opaque, so where two
    // overlap neither shows through the other.
    private void AddFacingLine(Vector2 dir, Vector2I at, int grownBy, Color mark, float pixel)
    {
        if (ink.entityFacingLength <= 0f)
        {
            return;
        }
        var centre = new Vector2(at.X + 0.5f, at.Y + 0.5f);
        float axis = Mathf.Max(Mathf.Abs(dir.X), Mathf.Abs(dir.Y));
        float first = (grownBy + 0.5f) / axis;
        _marks.AddLine(centre + dir * first, centre + dir * (first + ink.entityFacingLength),
            new Color(mark.R, mark.G, mark.B, 1f), pixel);
    }

    // Resolve what every cell in a rebuild's range shows. Reaches one cell
    // further out on EVERY side than the fill: the outline pass starts a cell
    // back, because a cell's -X and -Z edges are owned by its left and upper
    // neighbours, and it also asks its +X and +Z neighbours for their height.
    // Leave either margin out and the outline reads a cell this pass never
    // wrote, which inks the rebuilt rect's own border wrong — a partial-rebuild
    // artefact that only shows where two rebuilds meet.
    private void ResolveSamples(int x0, int z0, int x1, int z1, int clipY, bool waterVisible)
    {
        int w = data.ImageWidth;
        int n = w * data.ImageHeight;
        if (_samples == null || _samples.Length != n)
        {
            _samples = new ColumnSample[n];
            _stand = new int[n];
            _spills = new byte[n];
            _variesFrom = new int[n];
            _variesTo = new int[n];
        }
        int ex1 = Mathf.Min(data.ImageWidth, x1 + 1);
        int ez1 = Mathf.Min(data.ImageHeight, z1 + 1);
        for (int pz = Mathf.Max(0, z0 - 1); pz < ez1; pz++)
        {
            for (int px = Mathf.Max(0, x0 - 1); px < ex1; px++)
            {
                int i = pz * w + px;
                ColumnSample s = _ink.Sample(px, pz, clipY, waterVisible);
                _samples[i] = s;
                _stand[i] = StandOf(s, clipY);
                _spills[i] = waterVisible ? SpillBits(px, pz, clipY) : (byte)0;
                ResolveVaries(px, pz, i, waterVisible);
            }
        }
    }

    // The plane heights over which a column's sample can change, so a Q/E step
    // that passes nowhere near them skips the column: constant below `from` and
    // from `to` up. An unedited column is rock under its terrain top and its own
    // floor at or above it, with the water on that floor clipped by the plane
    // until the plane clears the water's top. An edited one is the plain height
    // field under its lowest edit, so still rock below that and the terrain, and
    // over its highest edit, its terrain and all its water nothing is left for
    // the plane to cut.
    private void ResolveVaries(int px, int pz, int i, bool waterVisible)
    {
        int top = _ctx.Edits.Top(px, pz);
        if (top >= data.WorldMinY)
        {
            int terrain = _ctx.TerrainHeight(px, pz);
            _variesFrom[i] = Mathf.Min(_ctx.Edits.Bottom(px, pz), terrain);
            // One over the highest solid: a plane level with a solid voxel
            // already sees the floor under it through rock.
            int to = Mathf.Max(top, terrain);
            _variesTo[i] = (waterVisible ? Mathf.Max(to, _ctx.Edits.WaterTop(px, pz)) : to) + 1;
            return;
        }
        int th = _ctx.TerrainHeight(px, pz);
        _variesFrom[i] = th;
        _variesTo[i] = waterVisible ? Mathf.Max(th, _ctx.WaterTopOver(px, pz, th)) : th;
    }

    // The surface a BODY meets at a cell, which is what the outlines follow:
    // the floor drawn, or WorldMapState.WaterStandDrop below the top of any
    // water drawn on it. The buckets are a traversal legend, so they have to be
    // measured from the level a body is held at; see WorldMapState.StandSurface.
    // Rock with no floor under it reads as ONE flat level above everything
    // drawn, so only its edge inks and never a contour inside it.
    private int StandOf(in ColumnSample s, int clipY)
    {
        if (s.IsRock)
        {
            return clipY == int.MaxValue ? data.WorldMaxY + 1 : clipY + 1;
        }
        return s.Water > s.Floor ? s.Water - WorldMapState.WaterStandDrop : s.Floor;
    }

    private Vector3 LightVector()
    {
        float az = Mathf.DegToRad(reliefLightAzimuth);
        float alt = Mathf.DegToRad(reliefLightAltitude);
        return new Vector3(
            Mathf.Cos(alt) * Mathf.Sin(az),
            Mathf.Sin(alt),
            Mathf.Cos(alt) * Mathf.Cos(az)).Normalized();
    }

    // The line goes on the HIGHER side of the boundary, so it reads as the rim
    // of the plateau rather than a fence between two cells.
    private void DrawStepEdges(int px, int pz, bool showMinor)
    {
        int mapW = data.ImageWidth;
        int h = _stand[pz * mapW + px];
        byte spills = _spills[pz * mapW + px];
        if (px + 1 < mapW)
        {
            int hn = _stand[pz * mapW + px + 1];
            if (EdgeInk(h - hn, showMinor, IsRoutedWall(h, hn, px, pz, px + 1, pz),
                (spills & SpillsPlusX) != 0, out Color ink, out int w))
            {
                // Thickness grows INTO the higher cell, so a wider line never
                // spills across the boundary onto the lower plateau.
                int col = h > hn ? (px + 1) * pixelsPerMeter - w : (px + 1) * pixelsPerMeter;
                for (int d = 0; d < w; d++)
                {
                    for (int i = 0; i < pixelsPerMeter; i++)
                    {
                        BlendPixel(col + d, pz * pixelsPerMeter + i, ink);
                    }
                }
            }
        }
        if (pz + 1 < data.ImageHeight)
        {
            int hn = _stand[(pz + 1) * mapW + px];
            if (EdgeInk(h - hn, showMinor, IsRoutedWall(h, hn, px, pz, px, pz + 1),
                (spills & SpillsPlusZ) != 0, out Color ink, out int w))
            {
                int row = h > hn ? (pz + 1) * pixelsPerMeter - w : (pz + 1) * pixelsPerMeter;
                for (int d = 0; d < w; d++)
                {
                    for (int i = 0; i < pixelsPerMeter; i++)
                    {
                        BlendPixel(px * pixelsPerMeter + i, row + d, ink);
                    }
                }
            }
        }
    }

    // Which authored ink an edge gets, by the size of its step: under 2m, exactly
    // 2m, and more than 2m. Colours (and their alphas) live on WorldMapInkData
    // with the rest of the map palette. The minor bucket is skipped entirely on
    // views whose colour already encodes elevation.
    private bool EdgeInk(int delta, bool showMinor, bool climbRoute, bool spills,
        out Color edge, out int width)
    {
        width = EdgeWidth;
        // A spill is drawn whatever its height, in its own bright teal and at
        // its own wider stroke. It is checked BEFORE the height buckets because
        // a one-metre lip is still a waterfall, and the minor bucket the drop
        // would otherwise fall into is not even drawn on the elevation map.
        if (spills)
        {
            edge = ink.waterfallInk;
            width = WaterfallEdgeWidth;
            return true;
        }
        int d = Mathf.Abs(delta);
        if (d <= 0 || (d < 2 && !showMinor))
        {
            edge = default;
            return false;
        }
        // A routed wall takes the climb ink instead of its height ink. The same
        // line, recoloured — the outline pass has already found every wall and
        // knows how tall it is, so a separate overlay would only find them again.
        if (climbRoute)
        {
            edge = ink.climbInk;
            return true;
        }
        edge = d < 2 ? ink.edgeInkSub2m : d == 2 ? ink.edgeInk2m : ink.edgeInkOver2m;
        return true;
    }

    // Does water pour over this edge — one side wet, the other bare ground below
    // the wet side's surface?
    //
    // Inked on EVERY map that shows water, not just the water tool's: a spill is
    // a fact about the terrain you need while painting the things that sit
    // beside it, the same argument climbing routes are drawn everywhere. The
    // gate is water VISIBILITY rather than the active tool, so the one place it
    // stays quiet is a map where water is not on screen to be poured.
    //
    // Either side may be the pool, so the ordered rule is asked both ways. It is
    // the SAME rule the bake files waterfall entities from, so every edge inked
    // here is a cascade in the baked world.
    //
    // Resolved per cell with the samples, and SpillsOver's own first clause is
    // whether its side is wet, so the edges of dry land cost two lookups each.
    //
    // SpillsOver is a question about the SURFACE, so under a cut a spill is
    // inked only where the whole of it is on screen: the lip at or below the
    // plane and both sides showing their open surface. Otherwise a surface
    // waterfall draws over whatever the cut exposes beneath it.
    private byte SpillBits(int px, int pz, int clipY)
    {
        byte bits = 0;
        if (px + 1 < data.ImageWidth
            && (SpillShown(px, pz, px + 1, pz, clipY) || SpillShown(px + 1, pz, px, pz, clipY)))
        {
            bits |= SpillsPlusX;
        }
        if (pz + 1 < data.ImageHeight
            && (SpillShown(px, pz, px, pz + 1, clipY) || SpillShown(px, pz + 1, px, pz, clipY)))
        {
            bits |= SpillsPlusZ;
        }
        return bits;
    }

    private bool SpillShown(int ax, int az, int bx, int bz, int clipY)
    {
        if (!_ctx.SpillsOver(ax, az, bx, bz))
        {
            return false;
        }
        if (clipY == int.MaxValue)
        {
            return true;
        }
        return _ctx.WaterSurface(ax, az) <= clipY
            && ShowsOpenSurface(ax, az, clipY) && ShowsOpenSurface(bx, bz, clipY);
    }

    // The cut exposes this column's own top, open to the sky — not a passage
    // under it, nor a floor seen through rock.
    private bool ShowsOpenSurface(int px, int pz, int clipY)
    {
        int floor = _ctx.CutawayFloor(px, pz, clipY, out bool buried);
        return !buried && floor == _ctx.SurfaceBelow(px, pz, int.MaxValue);
    }

    // Does this edge carry a climbing route? Asked on EVERY view — a route is a
    // fact about the terrain, not a mode you switch into, and it has to stay
    // visible while you paint the things that route past it.
    //
    // Height first, coverage second: this now runs for every edge of every cell
    // on every rebuild, and the height is already in hand while the flag costs an
    // image read. Almost every edge is flat or a single step and never reaches it.
    private bool IsRoutedWall(int h, int hn, int px, int pz, int nx, int nz)
    {
        if (Mathf.Abs(h - hn) < data.climbRouteMinWallVoxels)
        {
            return false;
        }
        // The HIGHER column owns the wall, and is the one the bake walks the
        // exposed faces of.
        return h >= hn ? _ctx.ClimbRouteAt(px, pz) : _ctx.ClimbRouteAt(nx, nz);
    }

    // One dot per column that will really spawn, WHITE whatever set it came from
    // — and the set the tool has selected draws opaque while the others recede
    // to ink.mobDotDimAlpha. Painting mobs is painting one set, and "where is
    // this one" cannot be read off nine colours at the same weight; one colour
    // at two weights answers it directly, and the sets keep their own swatches
    // in the palette row where telling them apart is what is being asked.
    //
    // `picked` is the set being picked out, or null for a view that shows mob
    // dots under a tool with no set of its own — there nothing is being asked
    // about, so everything draws full.
    private void DrawSpawnDots(int x0, int z0, int x1, int z1, SpawnScatterData[] sets,
        System.Func<int, int, int> previewAt, SpawnScatterData picked)
    {
        for (int px = x0; px < x1; px++)
        {
            for (int pz = z0; pz < z1; pz++)
            {
                int setIndex = previewAt(px, pz);
                if (setIndex < 0 || setIndex >= sets.Length)
                {
                    continue;
                }
                bool full = picked == null || ReferenceEquals(sets[setIndex], picked);
                DrawSpawnDot(px, pz,
                    new Color(1f, 1f, 1f, full ? 1f : ink.mobDotDimAlpha),
                    ink.mobDotFraction);
            }
        }
    }

    // The prop layer, drawn as WHAT WAS PAINTED: a dot on every column of its
    // raster, in the painted LIST's own colour. Deliberately NOT the resolved
    // fill.
    //
    // The fill is a product of the bake — which props, where, and which interior
    // it left as clearings — and drawing it live made a stroke come back patchy
    // and made the map answer a question the author did not ask while painting.
    // What they are authoring is the REGION; how many trees that turns into is
    // for export to work out, and for worldmap_check to count.
    //
    // It is also what makes the dots a pure function of one raster: no terrain,
    // no placements, no collision measurement, and no per-chunk fill built just
    // to draw a frame.
    //
    // The dot is a little smaller than the metre cell it sits in, so the ground
    // shows between the marks and a painted region stays a region drawn OVER the
    // map rather than a hole punched in it.
    //
    // In the LIST's own colour — the same swatch its palette button carries,
    // authored black for a barrier and mid-grey for one that can be broken
    // through. Colour is the ONLY thing that varies: the alpha and the size are
    // global (propDotAlpha / propDotFraction), because how hard a dot covers the
    // ground under it is a property of the map rather than of any one list.
    //
    // `picked` is the list being picked out, or null for a view that shows prop
    // dots under a tool with no list of its own — there nothing is being asked,
    // so every region draws full. The others recede on ALPHA rather than losing
    // their colour, so "which list is this" and "what does it do to movement"
    // are both still legible while one of them is being answered.
    // `alpha`, when given, overrides both weights — a view about something else
    // draws every region at one receded weight.
    //
    // `cut`: a painted region furnishes the column's SURFACE, so under a lowered
    // plane it is dotted only where the floor the sample shows IS that surface,
    // seen open — never over a passage below it, nor through rock. Read off the
    // sample, so a Q/E step that moves it repaints the dot with it.
    private void DrawPropDots(int x0, int z0, int x1, int z1, bool cut, PropListData picked, float? alpha = null)
    {
        PropListData[] lists = _ctx.PropLists;
        int w = data.ImageWidth;
        for (int px = x0; px < x1; px++)
        {
            for (int pz = z0; pz < z1; pz++)
            {
                int idx = _ctx.PaintedPropIndexAt(px, pz);
                if (idx < 0 || idx >= lists.Length)
                {
                    continue;
                }
                if (cut)
                {
                    ColumnSample s = _samples[pz * w + px];
                    if (s.IsRock || s.Buried || s.Floor != _ctx.SurfaceBelow(px, pz, int.MaxValue))
                    {
                        continue;
                    }
                }
                Color c = lists[idx]?.mapColor ?? Colors.White;
                bool full = picked == null || ReferenceEquals(lists[idx], picked);
                DrawSpawnDot(px, pz,
                    new Color(c.R, c.G, c.B, alpha ?? (full ? ink.propDotAlpha : ink.propDotDimAlpha)),
                    ink.propDotFraction);
            }
        }
    }

    // A centred square inside the metre cell, at the colour's own alpha — a dot
    // is read against the ground wash it sits on, and how strongly it covers
    // that is half of what tells a scatter dot from a painted region.
    private void DrawSpawnDot(int px, int pz, Color c, float fraction)
    {
        int size = Mathf.Clamp(Mathf.RoundToInt(pixelsPerMeter * fraction), 1, pixelsPerMeter);
        int off = (pixelsPerMeter - size) / 2;
        for (int dz = 0; dz < size; dz++)
        {
            for (int dx = 0; dx < size; dx++)
            {
                BlendPixel(px * pixelsPerMeter + off + dx, pz * pixelsPerMeter + off + dz, c);
            }
        }
    }

    // `dither` checkerboards the cell against the rock colour, which is how a
    // floor seen THROUGH rock is drawn: the band underneath keeps the exact
    // colour it was authored as — a tint would put it in a shade some other
    // height already owns — while the texture says you are looking at it through
    // something. Keyed on ABSOLUTE display pixels, not on the cell, so the
    // pattern runs continuously across a whole buried passage instead of
    // restarting every metre.
    private void FillCell(int px, int pz, Color c, bool dither = false)
    {
        // Written as whole RGBA8 words: this runs for every cell of every
        // rebuild, and byte-at-a-time it cost a third of a full repaint.
        int ppm = pixelsPerMeter;
        Span<uint> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(_pixels);
        uint fill = PackRgba(c);
        int x0 = px * ppm;
        int y0 = pz * ppm;
        if (!dither)
        {
            for (int dz = 0; dz < ppm; dz++)
            {
                words.Slice((y0 + dz) * DisplayWidth + x0, ppm).Fill(fill);
            }
            return;
        }
        uint rock = PackRgba(ink.cutawayRockColor);
        for (int dz = 0; dz < ppm; dz++)
        {
            int y = y0 + dz;
            int row = y * DisplayWidth;
            for (int dx = 0; dx < ppm; dx++)
            {
                int x = x0 + dx;
                words[row + x] = ((x + y) & 1) == 0 ? rock : fill;
            }
        }
    }

    // The buffer's byte order (R, G, B, A) as one little-endian word, opaque.
    private static uint PackRgba(Color c)
    {
        return (byte)(c.R * 255f)
            | ((uint)(byte)(c.G * 255f) << 8)
            | ((uint)(byte)(c.B * 255f) << 16)
            | 0xFF000000u;
    }

    // Pixel bounds of the rebuild in progress; ink outside them belongs to a
    // cell this pass did not repaint and must be left alone.
    private int _clipX0, _clipZ0, _clipX1, _clipZ1;

    private void BlendPixel(int x, int y, Color ink)
    {
        if (x < _clipX0 || x >= _clipX1 || y < _clipZ0 || y >= _clipZ1
            || x < 0 || x >= DisplayWidth || y < 0 || y >= DisplayHeight)
        {
            return;
        }
        int i = (y * DisplayWidth + x) * 4;
        float a = ink.A;
        _pixels[i] = (byte)Mathf.Lerp(_pixels[i], ink.R * 255f, a);
        _pixels[i + 1] = (byte)Mathf.Lerp(_pixels[i + 1], ink.G * 255f, a);
        _pixels[i + 2] = (byte)Mathf.Lerp(_pixels[i + 2], ink.B * 255f, a);
    }

    // Only flags; the upload happens once in _Process. A drag delivers several
    // motion events per frame and the buffer is 9x the map's area now, so
    // uploading per event would push the same megabytes several times a frame
    // for one visible result.
    private void PushDisplay()
    {
        _displayDirty = true;
    }

    public override void _Process(double delta)
    {
        TickBakeProgress(delta);
        if (_marksDirty)
        {
            _marksDirty = false;
            BuildMarks();
            canvas.Refresh();
        }
        if (!_displayDirty)
        {
            return;
        }
        _displayDirty = false;
        if (_fullRebuildPending)
        {
            _fullRebuildPending = false;
            RebuildDisplay(new Rect2I(0, 0, data.ImageWidth, data.ImageHeight));
        }
        if (_marksDirty)
        {
            _marksDirty = false;
            BuildMarks();
        }
        _display.SetData(DisplayWidth, DisplayHeight, false, Image.Format.Rgba8, _pixels);
        _displayTex.Update(_display);
        canvas.Refresh();
    }

    private Rect2I BrushRect(Vector2I center, float radius)
    {
        int r = Mathf.CeilToInt(radius);
        int x0 = Mathf.Max(0, center.X - r);
        int z0 = Mathf.Max(0, center.Y - r);
        int x1 = Mathf.Min(data.ImageWidth - 1, center.X + r);
        int z1 = Mathf.Min(data.ImageHeight - 1, center.Y + r);
        return new Rect2I(x0, z0, Mathf.Max(0, x1 - x0 + 1), Mathf.Max(0, z1 - z0 + 1));
    }

    // Round a texel rect out to chunk boundaries so chunk-resolution layers
    // (region / zone) recolour whole chunks, not just the columns under the disk.
    private Rect2I ExpandToChunks(Rect2I r)
    {
        int s = ChunkState.SIZE;
        int x0 = Mathf.Max(0, (r.Position.X / s) * s);
        int z0 = Mathf.Max(0, (r.Position.Y / s) * s);
        int x1 = Mathf.Min(data.ImageWidth, Mathf.CeilToInt((r.Position.X + r.Size.X) / (float)s) * s);
        int z1 = Mathf.Min(data.ImageHeight, Mathf.CeilToInt((r.Position.Y + r.Size.Y) / (float)s) * s);
        return new Rect2I(x0, z0, x1 - x0, z1 - z0);
    }

    private void UpdateHud()
    {
        // Every path that can change what the brush would write already comes
        // through here — tool, option, target level, eyedropper — so the ring
        // tracks it without its own set of hooks.
        canvas.CursorColor = ActiveTool.CursorColor(_ink);
        CaptureGauge();
        canvas.Refresh();

        hud.SetTool(ActiveTool.Name);
        string status = ActiveTool.StatusText(_ctx, _view);
        string level = ActiveTool.LevelText(_ctx, _view);
        string line = string.IsNullOrEmpty(level) ? status : $"{status}  |  {level}";
        hud.SetStatus($"{line}  |  {CutawayText()}");
        hud.SetRadius(ActiveTool.Radius, ScreenPerMeter);

        // One panel, two things a tool can have selected: a hand-placed
        // entity, whose properties it EDITS, or a scatter set, whose contents it
        // lists read-only. A placement wins where a tool somehow answers both,
        // since that is the one that can be typed into.
        EntityInspector inspector = hud.entityInspector;
        if (inspector != null)
        {
            IEntryEditTarget selected = (IEntryEditTarget)ActiveTool.SelectedEntity ?? ActiveTool.SelectedSceneEntity;
            if (selected != null)
            {
                inspector.Show(selected);
            }
            else
            {
                inspector.ShowScatter(ActiveTool.SelectedScatter(_ctx));
            }
        }

        // Global bindings first, then whatever the active tool answers to.
        string toolHint = ActiveTool.HintText(_ctx);
        hud.SetHint(string.IsNullOrEmpty(toolHint) ? GLOBAL_HINT : $"{GLOBAL_HINT}\n{toolHint}");
    }

    public override void _ExitTree()
    {
        // _ExitTree rather than the quit-to-menu callback, so every way out of
        // the painter restores the menu track exactly once.
        MusicManager.Instance?.SetEditor(false);
        if (Current == this)
        {
            Current = null;
        }
    }
}
