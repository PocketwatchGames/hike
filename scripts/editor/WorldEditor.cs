using Godot;
using System;
using System.Collections.Generic;
using System.IO;

// Which tool a click drives. Each owns a bottom-bar palette and a left-hand
// options panel, and exactly one is active at a time.
//   Voxel  — paint / erase terrain with the brush shapes.
//   Entity — stamp and select placed entities.
//   Roof   — drag a footprint and generate a sloped roof over it.
//   BombWall — pick which rock cells a bomb wall placement breaks open.
public enum EEditorTool
{
    Voxel,
    Entity,
    Roof,
    BombWall,
}

// What a click does while the Roofs tool is active.
//   Draw — drag a footprint and generate a new roof.
//   Edit — click a placed roof and push the panel's current settings onto it.
//          Roof shape is baked at placement (the mesh is regenerated from it),
//          so without this, retuning a pitch or a brokenness means deleting the
//          roof and redrawing it.
public enum EEditorRoofMode
{
    Draw,
    Edit,
}

// What a click does while the entity tool is active.
//   Place  — stamp the palette's selected brush onto the surface under the
//            cursor (Ctrl still erases what's under it).
//   Select — pick already-placed entities and transform them with the gizmo.
public enum EEditorEntityMode
{
    Place,
    Select,
}

// One entry in the editor's entity palette: a spawn entry to place, plus the
// member of its family this particular button places.
//
// A SpawnEntryData rather than a scene, because that is what BOTH authoring
// tools place and what the bake already knows how to resolve — the same entries
// the painter offers, spawned through the same TrySpawn. The editor used to
// carry its own enum of kinds and its own switch constructing sim states, which
// meant a torch the painter could place was one the editor could not, and three
// scenes wired twice with UIDs that had already drifted apart.
public readonly struct EntityBrush
{
    public readonly string Name;

    // The palette entry. Null for the player spawn, which is a coordinate and
    // not an entity — the first button, exactly as in the painter.
    public readonly SpawnEntryData Entry;

    // Which tab the button sits in: the section its palette root declared, or
    // the prop category for a prop variant.
    public readonly string Section;

    // What this button writes onto Entry's VariantProperty before placing —
    // which goblin, which prop, which link tag. Nil when the entry offers only
    // one thing, and the entry is then placed unforked.
    public readonly Variant Variant;
    public readonly bool HasVariant;

    public EntityBrush(string name, SpawnEntryData entry, string section)
    {
        Name = name;
        Entry = entry;
        Section = section;
        Variant = default;
        HasVariant = false;
    }

    public EntityBrush(string name, SpawnEntryData entry, string section, Variant variant)
    {
        Name = name;
        Entry = entry;
        Section = section;
        Variant = variant;
        HasVariant = true;
    }

    public bool IsPlayerSpawn => Entry == null;

    // The entry as this button places it: the shared palette resource when the
    // button is the whole entry, else a private fork carrying this button's
    // variant. Forked per placement rather than once per button because the
    // fork is what a placement will eventually own, and a button handing out one
    // shared copy would give every placement the same mutable object.
    public SpawnEntryData Resolve()
    {
        if (Entry == null || !HasVariant)
        {
            return Entry;
        }
        StringName property = Entry.VariantProperty;
        if (property == null)
        {
            return Entry;
        }
        SpawnEntryData fork = Entry.Fork();
        fork.Set(property, Variant);
        return fork;
    }
}

// What the voxel brush does to the cells it covers. Paint targets the empty
// cell the ray came from; Erase and Replace both target the cell that was hit.
// Ctrl and Alt momentarily force Erase / Replace over the selected operation.
public enum EEditorBrushOperation
{
    Paint,
    Erase,
    Replace,
}

// How the voxel brush turns a click into cells.
//   Voxel  — the single targeted cell.
//   Floor  — drag-fill an XZ rectangle, one cell thick, on the course UNDER the
//            anchor: the anchor is the air you will stand in, so a Floor drawn
//            on the drafting plane (or on the ground) is that storey's floor.
//   Wall   — drag-fill a vertical slab along whichever of X / Z the drag ran
//            further, standing on the anchor's Y.
//   Fill   — the footprint extruded to a full band's height from the anchor.
//   Room   — Floor plus a wall-height perimeter shell standing on it, hollow
//            inside.
//   Window — one cell a fixed height above the column's floor.
//   Door   — a short column starting at the column's floor.
// Window / Door are Y-relative to the floor rather than to the click so they
// land consistently when stamped (or erased) onto a wall face.
public enum EEditorBrushShape
{
    Voxel,
    Floor,
    Wall,
    Fill,
    Window,
    Door,
    Room,
}

// How the mesher is told to treat the painted cells' edges — the authoring face
// of SharpAxes, which is per-voxel state the brush has until now
// left to each material's default.
//   Auto    — the material's DefaultShape (blocky for Stone, Y-snapped for the
//             natural grounds). Also the only mode that PRESERVES the shape
//             already on a cell when a paint doesn't change its material.
//   Blocky  — SharpAxes.All: square edges on every axis, flat-shaded. Buildings.
//   Stepped — SharpAxes.Y: hard height steps, walls keep their organic curve.
//             What natural ground uses.
//   Smooth  — SharpAxes.None: the plain surface-nets average. Ramps and blends.
// X / Z alone are legal SharpAxes but have no authoring use, so they aren't
// offered — a shape that needs them can still arrive from worldgen.
public enum EEditorVoxelEdges
{
    Auto,
    Blocky,
    Stepped,
    Smooth,
}

// One entry in the editor's voxel palette — one button per block in the
// catalog, in catalog order. Air is absent: erasing writes it.
public readonly struct VoxelBrush
{
    public readonly string Name;
    public readonly int BlockId;
    // Resolves the button's tile icon.
    public readonly BlockData Block;

    public VoxelBrush(BlockData block)
    {
        Name = block.blockName.ToString();
        BlockId = block.blockId;
        Block = block;
    }
}

[GlobalClass]
public partial class WorldEditor : Node3D
{
    [Export] public GameCamera camera;
    [Export] public EditorHud editorHud;
    [Export] public EditorBrushPalette brushPalette;
    // Renders palette-button images for the brushes with no authored art.
    [Export] public EditorIconBaker iconBaker;
    // Filename prompt shown the first time a document is saved (the menu mints
    // a path for a new document, but nothing is on disk until it's named).
    [Export] public ConfirmationDialog saveDialog;
    [Export] public LineEdit saveNameEdit;
    // Where a newly named document is written, per kind. Scenes live under
    // res:// because worldgen's SubscenePlacement references them by res:// path.
    [Export] public string defaultSceneDir = SubsceneFile.DEFAULT_SCENE_DIR;
    // Blank-document extent, in chunks — also the floor on a scene workspace.
    [Export] public Vector3I emptyWorldMinChunk = new Vector3I(-4, -1, -4);
    [Export] public Vector3I emptyWorldMaxChunk = new Vector3I(3, 1, 3);
    // Chunks of empty space left around an opened scene so there's room to
    // keep building outward.
    [Export] public Vector3I sceneWorkspacePadChunks = new Vector3I(2, 1, 2);

    [ExportGroup("Render Rig")]
    // The editor renders through the same low-res-viewport + bloom/tonemap
    // upscale chain the game does, so what you paint is what you'll play.
    // The Sim, the camera and the lights all live INSIDE sceneViewport (it
    // owns its own World3D), which is why picking has to convert window
    // coordinates through viewportRig before touching the camera.
    [Export] public SubViewport sceneViewport;
    [Export] public ViewportRig viewportRig;
    // Inner-scene environment, so the lighting toggle can drop the black
    // distance fog for the flat authoring view.
    [Export] public WorldEnvironment sceneEnvironment;
    // Bound to the volumetric fog / sun-shaft quad, same as GameClient's.
    [Export] public ShaderMaterial fogMaterial;

    [ExportGroup("Lighting")]
    // Time-of-day the editor opens at, and what the HUD slider is seated on.
    // The sim clock never advances here (no Sim.Tick), so the world sits at
    // whatever the slider was last dragged to. Without this it would stay at
    // whatever the world was seeded with — sunrise, a grazing sun and a very dark scene. Just shy of noon (0.25) is
    // the neutral default: high sun, but still enough of an angle to read
    // voxel face orientation off the shading.
    [Export(PropertyHint.Range, "0,1,0.01")] public float editorTimeOfDay = 0.225f;
    // Flat-view readability: how far the eye-adaptation tone curve lifts
    // unlit interiors when Lighting is unchecked. 1 = no lift.
    [Export(PropertyHint.Range, "1,16,0.1")] public float flatViewDarkGain = 12f;
    // Keep this at 1. The game's night-eyes curve deliberately pushes BRIGHT
    // fragments past 1.0 so the filmic tonemap blows them out — the opposite of
    // what the flat authoring view wants. Above the knee every sunlit surface is
    // already near clipping, so any lift here whites out the whole scene.
    [Export(PropertyHint.Range, "1,8,0.05")] public float flatViewLightGain = 1f;
    [Export(PropertyHint.Range, "0.1,3,0.05")] public float flatViewKnee = 1.5f;

    [ExportGroup("Brush Shapes")]
    [Export(PropertyHint.Range, "1,16,1")] public int wallHeight = 4;
    [Export(PropertyHint.Range, "1,16,1")] public int fillHeight = 4;
    [Export(PropertyHint.Range, "1,8,1")] public int doorHeight = 2;
    // Cells between the column's floor and the bottom of a window.
    [Export(PropertyHint.Range, "0,8,1")] public int windowFloorOffset = 1;
    // How far down a column FindFloorY looks for ground before giving up.
    [Export(PropertyHint.Range, "1,128,1")] public int floorSearchDepth = 64;
    // Drafting elevation the editor opens at, before the cutaway has been moved.
    // From then on R/F drive it (see _buildY), so this is only the seed.
    [Export] public int emptyAirPaintY = 0;
    [Export] public Color regionPreviewColor = new Color(0.3f, 1f, 0.5f);
    // The cell a click would target, boxed under the cursor before committing.
    [Export] public Color brushPreviewColor = new Color(1f, 1f, 1f);

    [ExportGroup("Ground Plane")]
    // Translucent sheet on the drafting plane — the surface a click into empty
    // air paints onto. It is the only read on where the brush will build once
    // the cutaway has been walked below the terrain, so it tracks _buildY rather
    // than sitting at a fixed y=0. Recentred on the cursor each frame — the mesh
    // only has to cover the view, not the world.
    [Export] public MeshInstance3D groundPlane;

    [ExportGroup("Marker Overlay")]
    // How far around the cursor the invisible Opening / Barrier voxels are
    // outlined. Every cell in the box is read per frame, so this is a cost knob
    // as much as a reach one — keep it to a building's worth of voxels.
    [Export(PropertyHint.Range, "0,64,1")] public int markerOverlayRadiusXZ = 16;
    [Export(PropertyHint.Range, "0,64,1")] public int markerOverlayRadiusY = 12;
    [Export] public Color openingMarkerColor = new Color(0.3f, 0.9f, 1f);
    [Export] public Color barrierMarkerColor = new Color(1f, 0.55f, 0.15f);
    // What the shells fade to where a wall is in front of them. Desaturated and
    // near-transparent on purpose: it only has to say "a marker is back there"
    // without competing with the geometry being worked on. Alpha is absolute
    // here, not a multiplier — this replaces DebugDraw's default dimming.
    [Export] public Color markerOccludedColor = new Color(0.6f, 0.65f, 0.7f, 0.1f);

    [ExportGroup("Roofs")]
    // Pitch the Roofs tool opens on, and what the HUD slider is seated to. The
    // slider's own range/step are authored on it in the scene.
    [Export(PropertyHint.Range, "1,75,1")] public float defaultRoofSlopeDegrees = 35f;
    [Export] public ERoofSeamAxis defaultRoofSeamAxis = ERoofSeamAxis.AlongX;
    [Export] public ERoofForm defaultRoofForm = ERoofForm.Gable;
    // How derelict a newly dragged roof is. Per-roof, so a ruined hut can sit
    // beside an intact one of the same style.
    [Export(PropertyHint.Range, "0,1,0.01")] public float defaultRoofBroken = 0f;
    [Export] public Color roofPreviewColor = new Color(1f, 0.75f, 0.3f);

    [ExportGroup("Bomb Walls")]
    // How many cells a click takes, counting inward from the clicked face — the
    // thickness of rock a blast punches through. The HUD spinner retunes it.
    [Export(PropertyHint.Range, "1,16,1")] public int defaultBombWallDepth = 1;
    // The wall being edited, and every other wall in the scene, outlined per cell.
    [Export] public Color bombWallColor = new Color(1f, 0.85f, 0.2f);
    [Export] public Color otherBombWallColor = new Color(0.75f, 0.45f, 0.3f, 0.5f);
    // The cells a Ctrl+click would take back out of the wall.
    [Export] public Color bombWallEraseColor = new Color(1f, 0.35f, 0.3f);

    [ExportGroup("Entity Picking")]
    // Floor on an entity's click box per axis, so a flat prop (tall grass) or a
    // mesh-less marker still presents something to hit.
    [Export] public Vector3 minimumPickExtents = new Vector3(0.35f, 0.35f, 0.35f);
    [Export] public Color entityHoverColor = new Color(1f, 0.4f, 0.3f);

    [ExportGroup("Entity Selection")]
    // Translate / rotate handles for the current selection.
    [Export] public EditorGizmo gizmo;
    [Export] public Color selectionColor = new Color(1f, 0.85f, 0.2f);

    [ExportGroup("Entity Snapping")]
    // Grid entity positions land on while Snap to Grid is checked, in metres.
    [Export(PropertyHint.Range, "0.05,4,0.05")] public float entityGridSnap = 0.5f;
    // Increment entity facings land on while Snap Rotation is checked.
    [Export(PropertyHint.Range, "1,180,1")] public float entityRotationSnapDegrees = 45f;
    // How far the cursor must leave a just-placed entity before the still-held
    // button starts aiming it — closer in, the drag direction is noise.
    [Export(PropertyHint.Range, "0.05,4,0.05")] public float placeAimDeadzone = 0.4f;

    [ExportGroup("History")]
    // Undo steps kept. One step is one action — a whole drag, not each cell —
    // and only the cells that actually changed are stored, so this can be deep.
    [Export(PropertyHint.Range, "1,512,1")] public int undoDepth = 128;

    [ExportGroup("Camera")]
    // The editor runs its own framing rather than the game's debug_camera_preset:
    // perspective, close in, and free to pitch. The shipping orthographic angle
    // is locked to one pitch, which can't get inside a room and look around it.
    [Export(PropertyHint.Range, "10,120,1")] public float cameraFov = 55f;
    // How far back from the cursor the camera sits. The cursor is what WASD
    // moves and what the cutaway, entity streaming and the subscene commands all
    // resolve against, so it stays the anchor — free look just swings the camera
    // about the eye instead of about the cursor (see ApplyFreeLook).
    [Export(PropertyHint.Range, "1,100,0.5")] public float cameraDistance = 20f;
    // Pitch the editor opens on; free look retunes it from there.
    [Export(PropertyHint.Range, "-89,89,1")] public float cameraStartPitchDegrees = -40f;
    [Export(PropertyHint.Range, "1,200,1")] public float moveSpeed = 20f;
    // Hold-Shift multiplier while flying.
    [Export(PropertyHint.Range, "1,20,0.5")] public float flyBoostMultiplier = 4f;
    // Radians of look rotation per pixel of right-drag mouse motion.
    [Export(PropertyHint.Range, "0.0005,0.05,0.0005")] public float lookSensitivity = 0.005f;
    // Fly-speed multiplier applied per mouse-wheel notch while flying.
    [Export(PropertyHint.Range, "1.02,2,0.01")] public float flySpeedStep = 1.2f;
    // Cap on how far from the cursor the Q/E orbit pivot may sit, so a grazing
    // centre-ray hit far downhill doesn't turn a rotation into a wide sweep.
    [Export(PropertyHint.Range, "1,200,1")] public float orbitPivotMaxRadius = 40f;

    // Live editor instance, exposed for console-driven subscene commands
    // (subscene_corner / subscene_save / subscene_stamp). Mirrors the
    // Sim.Current pattern used by world_export and friends. Cleared in
    // _ExitTree so a CVar fired after the editor closes no-ops gracefully.
    public static WorldEditor Current;

    public Action onQuitToMenu;

    // Gimbal guard on the free-look pitch — straight up / straight down would
    // leave the yaw axis degenerate.
    private const float PITCH_LIMIT_DEGREES = 89f;
    private const float FLY_SPEED_SCALE_MIN = 0.1f;
    private const float FLY_SPEED_SCALE_MAX = 8f;
    private const float CLIP_START_OFFSET = 10f;
    private const float CLIP_VISUAL_BIAS = 0.05f;
    public const string SCENE_FILE_EXTENSION = "hikescene";

    // Index-aligned with the voxel palette buttons.
    private readonly List<VoxelBrush> _voxelBrushes = new List<VoxelBrush>();

    // Palette-index-aligned with the entity buttons, which are spread across the
    // palette tabs but share one index space (and one selection).
    private readonly List<EntityBrush> _entityBrushes = new List<EntityBrush>();

    // Index-aligned with the Roofs palette buttons.
    private readonly List<RoofStyleData> _roofStyles = new List<RoofStyleData>();

    // Index-aligned with the Weather dropdown's items.
    private readonly List<WeatherData> _weatherPresets = new List<WeatherData>();

    private Sim _world;
    private WorldState _worldState;
    private EditorHistory _history;
    private Vector3 _cursorPosition;
    // The cutaway height, meaningful only while _clipOff is false. Everything that
    // tests against the cut reads CutY instead, which is +inf while off — a
    // height parked at the ceiling goes stale the moment anything is built above
    // it, and PaintCells then silently refused every cell on the new storey.
    private float _clipY;
    private bool _clipOff = true;
    private float CutY => _clipOff ? float.PositiveInfinity : _clipY;
    // The drafting plane: what a click that hits no geometry resolves against,
    // and where the ground sheet draws. Always a plateau increment (see
    // SetClipY), so it reads the same for every brush shape. Held across a
    // clip-off toggle, so looking at the roof doesn't move where the brush
    // builds.
    private int _buildY;
    private int _voxelTypeIndex = 0;
    private int _entityTypeIndex = 0;
    private int _roofStyleIndex = 0;
    private EEditorTool _tool = EEditorTool.Voxel;
    private EEditorEntityMode _entityToolMode = EEditorEntityMode.Place;
    private ERoofSeamAxis _roofSeamAxis;
    private ERoofForm _roofForm;
    private EEditorRoofMode _roofMode = EEditorRoofMode.Draw;
    private float _roofSlopeDegrees;
    private float _roofBroken;
    private EEditorBrushOperation _operation = EEditorBrushOperation.Paint;
    private EEditorBrushShape _brushShape = EEditorBrushShape.Voxel;
    private EEditorVoxelEdges _voxelEdges = EEditorVoxelEdges.Auto;
    // Plateau snap, remembered per brush shape — turning it off to drop a floor
    // at an arbitrary height mustn't also unsnap the Room selected next. Every
    // slot starts on; the shapes that can't snap are gated by SupportsPlateauSnap
    // rather than by their stored value, so switching through one doesn't clear
    // the choice made for the shapes that can.
    private readonly bool[] _plateauSnapByShape = new bool[Enum.GetValues<EEditorBrushShape>().Length];
    // Entity snapping, shared by placement and the gizmo. Both start on: the
    // grid divides a voxel evenly, so furniture lines up with the walls around
    // it without anyone having to aim.
    private bool _snapToGrid = true;
    private bool _snapRotation = true;
    // The placement the still-held left button just made. Motion aims it until
    // the release commits, so dropping a prop and turning it is one gesture.
    private SceneEntityPlacement _placingEntity;
    // Authored state of the inner environment's built-in depth fog, captured
    // before the lighting toggle ever touches it — the flat view only ever
    // turns it OFF, so restoring means restoring what game.tscn ships with.
    private bool _authoredDepthFog;
    // Q/E orbit state. The camera frames the cursor, but the cursor is wherever
    // the fly cam left it and can sit well above the ground that fills the view — yawing
    // about its column swings that ground through an arc of (cursorY - groundY) /
    // tan(pitch). So the orbit runs about the geometry under the view centre
    // instead: the cursor is swung around that pivot in lockstep with the eased
    // yaw, which pins the pivot on screen for the whole rotation.
    private bool _orbiting;
    private Vector3 _orbitPivot;
    private Vector3 _orbitStartCursor;
    private float _orbitStartYaw;
    // Free-look pitch in degrees (negative = looking down), pushed into the
    // camera each frame. Yaw lives on the camera, which owns the Q/E tween.
    private float _cameraPitchDegrees;
    // Right-mouse fly cam: pointer captured, mouse looks, WASD/E/Q flies.
    private bool _flying;
    private float _flySpeedScale = 1f;

    private bool _dragActive = false;
    private EEditorBrushOperation _dragOperation = EEditorBrushOperation.Paint;
    private int _dragBaseY = 0;
    private readonly HashSet<Vector3I> _lastPaintedBlocks = new HashSet<Vector3I>();

    // What the mouse resolves to this frame, from the same pick a click runs —
    // _hoverHit is the cell the ray landed in, _hoverBase the cell the current
    // operation would write. Feeds both the HUD coordinate readout and the brush
    // preview, so neither can disagree with what clicking would actually do.
    private bool _hoverValid;
    private Vector3I _hoverHit;
    private Vector3I _hoverBase;
    private Vector3I _hoverAir;

    // Bodies every editor pick ray skips — see Raycast.
    private readonly Godot.Collections.Array<Rid> _boundaryExclude = new Godot.Collections.Array<Rid>();

    // Entity selection (Select mode) and the gizmo drag acting on it. The drag
    // records each entity's transform at press time and re-derives from it every
    // frame, so the result never accumulates drift and a drag that returns to
    // where it started really is a no-op.
    private readonly EditorEntitySelection _selection = new EditorEntitySelection();
    private EGizmoHandle _hotHandle = EGizmoHandle.None;
    private EGizmoHandle _gizmoDrag = EGizmoHandle.None;
    private Vector3 _gizmoDragPivot;
    private Vector3 _gizmoDragStartPlaneHit;
    private float _gizmoDragStartY;
    private float _gizmoDragStartAngle;
    private readonly List<SelectedTransform> _gizmoDragStart = new List<SelectedTransform>();

    // A selected entity's transform as it was when a gizmo drag began.
    // Placements first, then the preview states they spawned: the placement is
    // what the drag edits, and its states follow live so the drag is smooth —
    // the release then respawns them from the placement.
    private readonly struct SelectedTransform
    {
        public readonly SceneEntityPlacement Placement;
        public readonly EntitySimState State;
        public readonly Vector3 Position;
        public readonly float RotationY;

        public SelectedTransform(SceneEntityPlacement placement)
        {
            Placement = placement;
            State = null;
            Position = placement.position;
            RotationY = placement.rotationY;
        }

        public SelectedTransform(EntitySimState state)
        {
            Placement = null;
            State = state;
            Position = state.WorldPosition;
            RotationY = state.RotationY;
        }
    }

    // Drag-fill state for the region shapes (Floor / Wall). The anchor is the
    // press cell, _regionCurrent tracks the cursor, and the region is committed
    // on release — nothing is written until then, so the wireframe preview is
    // the only feedback mid-drag.
    private Vector3I? _regionAnchor;
    private Vector3I _regionCurrent;
    private EEditorBrushOperation _regionOperation;

    // The Roofs tool's footprint drag. Same anchor-on-press / resolve-against-
    // the-anchor's-plane / commit-on-release shape as a region fill, kept in its
    // own fields because the voxel drag is gated on the brush SHAPE and a roof
    // has none — entangling them would mean a shape check on every roof path.
    private Vector3I? _roofAnchor;
    private Vector3I _roofCurrent;

    // The roof placement the Roofs panel is retuning (Edit mode). Clicking a
    // roof latches it here and it stays latched, so the sliders and toggles
    // keep acting on it without another click.
    private SceneEntityPlacement _editingRoof;

    // The bomb-wall placement the Bomb Wall tool adds cells to. Null until a
    // click on bare rock starts one (or picks an existing wall); New Wall (N)
    // clears it so the next click starts another.
    private SceneEntityPlacement _currentBombWall;
    private int _bombWallDepth;
    // A held stroke: add or erase fixed at the press, the last cell dabbed so a
    // drag doesn't redo the same cell every motion event.
    private bool _bombWallStroke;
    private bool _bombWallErasing;
    private Vector3I _lastBombWallHit;

    // The scene's entities: the placements that are the document, and the
    // states they have spawned as the preview. Every entity tool edits
    // placements and then calls SyncEntities.
    private SceneEntityDocument _entities;

    // Optional two-corner bbox override for subscene save. Each is the floored
    // voxel coordinate of the editor cursor at the time the corner was marked.
    // Unset (the normal case) means the save auto-fits the bbox to the world's
    // voxels. Marking a third corner overwrites A and clears B.
    private Vector3I? _subsceneCornerA;
    private Vector3I? _subsceneCornerB;

    // The open scene: the path is empty until the first save names the file.
    // IncludeEnv is read off the file it was opened from, so a re-save keeps it.
    private string _documentPath = "";
    private bool _documentIncludeEnv;

    // documentPath is what Ctrl+S writes back to — a real file when the menu
    // opened one, or a not-yet-existing path it minted for a new scene.
    public void Init(WorldState worldState, string documentPath, bool includeEnv)
    {
        Current = this;
        MusicManager.Instance?.SetEditor(true);
        _documentPath = documentPath ?? "";
        _documentIncludeEnv = includeEnv;
        _worldState = worldState;
        // Created with the world (CreateSubsceneWorld / CreateEmptyWorld); this
        // covers a world that reached Init some other way.
        _entities ??= new SceneEntityDocument(worldState);
        _entities.Restored = () => SyncEntities(null);
        _cursorPosition = worldState.Spawn;
        // Open with nothing cut away, so the top of every roof is on screen and
        // R/F only ever has to travel DOWN to reach the storey being edited. The
        // drafting plane can't be derived from a parked cutaway (it would sit up
        // in the sky), so it starts at the authored ground line and becomes
        // clip-driven from the first R/F press.
        _clipOff = true;
        _buildY = SnapToPlateau(emptyAirPaintY);
        // Before the Sim is built — it latches day/night off the clock.
        ApplyTimeOfDay(editorTimeOfDay);

        _world = new Sim();
        // Into the scene viewport, not under us — it owns its own World3D and
        // everything the scene camera must see has to live in it.
        sceneViewport.AddChild(_world);

        _world.Initialize(worldState, _cursorPosition, camera, fogMaterial, () => _cursorPosition);

        _world.EnableEditorMode(_cursorPosition);
        _world.UpdateEntityLoading(_cursorPosition);
        // Built once: the boundary is created in Initialize above and lives as
        // long as the Sim does.
        foreach (Rid rid in _world.BoundaryRids)
        {
            _boundaryExclude.Add(rid);
        }

        _history = new EditorHistory(worldState, _world, undoDepth);

        camera.Init(sceneViewport);
        camera.ManualClipMode = true;
        ApplyEditorCameraSettings();
        camera.SetInitialPosition(_cursorPosition);
        PushCameraClip();

        // Enter in the name field confirms the dialog.
        if (saveDialog != null && saveNameEdit != null)
        {
            saveDialog.RegisterTextEnter(saveNameEdit);
        }

        if (editorHud.entityInspector != null)
        {
            // One property change is one undo step. The history is ours, the
            // widgets are the panel's; the panel edits the placement's fork in
            // place, and Sync respawns the preview because the fork's values
            // no longer match what was spawned.
            editorHud.entityInspector.BeforeEdit = () => _history.Begin("Edit Entity")?.TouchScenePlacements(_entities);
            editorHud.entityInspector.AfterEdit = () =>
            {
                SyncEntities(_history.Current);
                _history.Commit();
            };
        }

        UpdateDocumentHud();
        GD.Print($"[Editor] editing scene: {(string.IsNullOrEmpty(_documentPath) ? "(unsaved)" : _documentPath)}");
        BuildToolPalette();
        editorHud.onVoxelBrushSelected += index => { _voxelTypeIndex = index; UpdateHud(); };
        editorHud.onEntityBrushSelected += index => { _entityTypeIndex = index; UpdateHud(); };
        editorHud.onRoofBrushSelected += index => { _roofStyleIndex = index; UpdateHud(); };
        editorHud.onToolChanged += tool =>
        {
            _tool = tool;
            CancelGizmoDrag();
            _selection.Clear();
            _editingRoof = null;
            EndDrag();
            UpdateHud();
        };
        editorHud.onBombWallDepthChanged += depth => _bombWallDepth = depth;
        editorHud.onNewBombWall += StartNewBombWall;
        _bombWallDepth = defaultBombWallDepth;
        editorHud.SetBombWallDepth(_bombWallDepth);
        editorHud.onRoofSeamAxisChanged += axis => _roofSeamAxis = axis;
        editorHud.onRoofFormChanged += form => _roofForm = form;
        editorHud.onRoofSlopeChanged += degrees => _roofSlopeDegrees = degrees;
        editorHud.onRoofBrokenChanged += broken => _roofBroken = broken;
        // Every roof-panel change lands here once it has settled, and retunes
        // the latched roof in place. Registered after the setters above so it
        // reads the value they just stored.
        editorHud.onRoofSettingsCommitted += PushRoofSettings;
        // Leaving Edit mode drops the retune target, so a stray slider nudge
        // can't reach back and reshape a roof that's no longer being pointed at.
        editorHud.onRoofModeChanged += mode =>
        {
            _roofMode = mode;
            _editingRoof = null;
        };
        // Leaving Select mode (or the entity tool entirely) drops the selection
        // rather than leaving an invisible group armed for the next Delete.
        editorHud.onEntityToolModeChanged += mode =>
        {
            _entityToolMode = mode;
            CancelGizmoDrag();
            _selection.Clear();
            UpdateHud();
        };
        editorHud.onSnapToGridChanged += snap => _snapToGrid = snap;
        editorHud.onSnapRotationChanged += snap => _snapRotation = snap;
        editorHud.onOperationSelected += operation => _operation = operation;
        editorHud.onShapeSelected += shape =>
        {
            _brushShape = shape;
            PushPlateauSnap();
        };
        editorHud.onPlateauSnapChanged += snap => _plateauSnapByShape[(int)_brushShape] = snap;
        editorHud.onVoxelEdgesSelected += edges => _voxelEdges = edges;
        editorHud.onLightingChanged += ApplyLighting;
        editorHud.onTimeOfDayChanged += ApplyTimeOfDay;
        editorHud.onWeatherSelected += ApplyWeather;
        editorHud.onInteriorClassSelected += index => CVars.subsceneInteriorClass.Value = index;
        Array.Fill(_plateauSnapByShape, true);
        editorHud.SetEntitySnaps(_snapToGrid, _snapRotation);
        editorHud.SetShape(_brushShape);
        PushPlateauSnap();
        editorHud.SetTimeOfDay(editorTimeOfDay);
        _roofSeamAxis = defaultRoofSeamAxis;
        _roofForm = defaultRoofForm;
        _roofSlopeDegrees = defaultRoofSlopeDegrees;
        _roofBroken = defaultRoofBroken;
        editorHud.SetRoofSeamAxis(_roofSeamAxis);
        editorHud.SetRoofForm(_roofForm);
        editorHud.SetRoofSlope(_roofSlopeDegrees);
        editorHud.SetRoofBroken(_roofBroken);
        BuildWeatherPresets();
        // After _worldState is assigned above — the menu is the world's own
        // space-class palette, not an editor-side list.
        editorHud.BuildInteriorClassOptions(_worldState?.SimData?.interiorAmbiences);
        _authoredDepthFog = sceneEnvironment?.Environment?.FogEnabled ?? false;
        ApplyLighting(editorHud.LightingChecked);
        UpdateHud();
    }

    // The whole sky reads off WorldState each frame (SkyController re-derives
    // the sun arc, palette and weather from TimeOfDay01 in _Process), so
    // writing the clock is the entire implementation — the scene relights on
    // the next frame with no further plumbing.
    // The editor runs no clock, so it may set the time of day within the current
    // day directly — there are no deadlines or dawn listeners to keep consistent.
    private void ApplyTimeOfDay(float timeOfDay01)
    {
        _worldState.WorldClockDays = _worldState.DayNumber + Mathf.Clamp(timeOfDay01, 0f, 0.9999f);
    }

    // Fills the Weather dropdown from the palette and forces the first preset.
    // Nulls are dropped here rather than in the HUD so the menu's item indices
    // stay aligned with _weatherPresets.
    private void BuildWeatherPresets()
    {
        _weatherPresets.Clear();
        foreach (WeatherData preset in brushPalette?.weatherPresets ?? System.Array.Empty<WeatherData>())
        {
            if (preset != null)
            {
                _weatherPresets.Add(preset);
            }
        }
        editorHud.BuildWeatherOptions(_weatherPresets);
        ApplyWeather(0);
    }

    // Holds the sky at one authored forecast. With no presets the override
    // clears and the editor falls back to the zone's own simulated weather,
    // which is the pre-toggle behavior.
    private void ApplyWeather(int index)
    {
        if (SkyController.Current == null)
        {
            return;
        }
        SkyController.Current.WeatherOverride =
            index >= 0 && index < _weatherPresets.Count ? _weatherPresets[index] : null;
    }

    // Lighting on = the shipping look. Off = a flat authoring view: no haze,
    // no distance fog, and the eye-adaptation tone curve pinned open so caves
    // and interiors stay readable while painting. The sun keeps running (the
    // shading is what gives voxel faces their orientation), it's just no
    // longer allowed to hide anything.
    private void ApplyLighting(bool enabled)
    {
        _world?.SetFogVolumetricEnabled(enabled);
        if (sceneEnvironment?.Environment != null)
        {
            sceneEnvironment.Environment.FogEnabled = enabled && _authoredDepthFog;
        }
        // The game pushes these every frame from GameClient; nothing does in
        // the editor, so a one-shot write at toggle time is enough.
        RenderingServer.GlobalShaderParameterSet("eye_adaptation", enabled ? 0f : 1f);
        RenderingServer.GlobalShaderParameterSet("eye_adapt_dark_gain", flatViewDarkGain);
        RenderingServer.GlobalShaderParameterSet("eye_adapt_light_gain", flatViewLightGain);
        RenderingServer.GlobalShaderParameterSet("eye_adapt_knee", flatViewKnee);
    }

    private void BuildToolPalette()
    {
        var voxelIcons = new EditorBrushIcons(brushPalette?.tileAtlas);

        BuildVoxelBrushes();
        var voxels = new EditorBrushEntry[_voxelBrushes.Count];
        for (int i = 0; i < _voxelBrushes.Count; i++)
        {
            VoxelBrush brush = _voxelBrushes[i];
            voxels[i] = new EditorBrushEntry(brush.Name, voxelIcons.ForBlock(brush.Block));
        }
        BuildEntityBrushes();
        var entities = new EditorBrushEntry[_entityBrushes.Count];
        var bakeRequests = new List<IconBakeRequest>();
        for (int i = 0; i < _entityBrushes.Count; i++)
        {
            EntityBrush brush = _entityBrushes[i];
            Texture2D icon = AuthoredIconFor(brush);
            entities[i] = new EditorBrushEntry(brush.Name, icon, brush.Section);
            PackedScene bakeScene = icon == null ? BakeSceneFor(brush) : null;
            if (bakeScene != null)
            {
                bakeRequests.Add(new IconBakeRequest(i, bakeScene));
            }
        }

        editorHud.BuildToolButtons(voxels, entities, BuildRoofBrushes());
        iconBaker?.Bake(bakeRequests, _cursorPosition, editorHud.SetEntityIcon);
    }

    // One button per catalog block, in catalog order. Air is skipped — the
    // Erase operation writes it — and so is anything the catalog left
    // unauthored. Painting a block is now the whole story: no terrain indirection,
    // no separate auto/literal split, and every block in the catalog is
    // reachable rather than just the handful a VoxelType named.
    private void BuildVoxelBrushes()
    {
        _voxelBrushes.Clear();
        foreach (BlockData block in BlockCatalog.Active.blocks ?? System.Array.Empty<BlockData>())
        {
            if (block == null || block.blockId == Blocks.AirId)
            {
                continue;
            }
            _voxelBrushes.Add(new VoxelBrush(block));
        }
        if (_voxelBrushes.Count == 0)
        {
            GD.PushWarning("WorldEditor: the block catalog is empty; nothing to paint with.");
            return;
        }

        // Open on ordinary ground rather than whatever sorts first.
        int index = _voxelBrushes.FindIndex(b => b.BlockId == Blocks.GroundId);
        _voxelTypeIndex = index >= 0 ? index : 0;
    }

    // Roof styles are surfaces, not scenes, so there is nothing for the icon
    // baker to render — an entry with no authored icon falls back to its name
    // label, which is all a short palette needs.
    private EditorBrushEntry[] BuildRoofBrushes()
    {
        _roofStyles.Clear();
        foreach (RoofStyleData style in brushPalette?.roofLibrary?.styles ?? System.Array.Empty<RoofStyleData>())
        {
            if (style != null)
            {
                _roofStyles.Add(style);
            }
        }
        var entries = new EditorBrushEntry[_roofStyles.Count];
        for (int i = 0; i < _roofStyles.Count; i++)
        {
            RoofStyleData style = _roofStyles[i];
            string name = string.IsNullOrEmpty(style.displayName)
                ? style.ResourcePath.GetFile().GetBaseName()
                : style.displayName;
            entries[i] = new EditorBrushEntry(name, style.icon);
        }
        return entries;
    }

    // Art the brush's own data already carries. Nothing is authored per-brush
    // for the editor: these are the images the game shows for the same thing
    // elsewhere, so a palette button matches the inventory / bestiary entry.
    // Null means there's nothing authored and the icon has to be rendered.
    private static Texture2D AuthoredIconFor(EntityBrush brush)
        => brush.Entry?.PaletteIcon;

    // What the icon baker renders for a brush with no authored art — the same
    // scene the brush places, so the button shows the actual thing. Null for
    // anything with nothing to render (the player spawn moves a coordinate;
    // mob scenes want a MobSimState to drive them) and it keeps a name label.
    private static PackedScene BakeSceneFor(EntityBrush brush)
        => brush.Entry?.PaletteScene;

    // The palette is what is on disk, in the sections the palette table
    // declares — the same discovery the world-map painter runs, so a spawn
    // entry authored into one of those directories appears in both tools and in
    // neither is there a list to remember to append it to.
    //
    // The player spawn leads, as it does in the painter: there is exactly one of
    // it, so placing it MOVES it, and a tool whose whole job is to move one
    // point does not need a button in the toolbar.
    private void BuildEntityBrushes()
    {
        _entityBrushes.Clear();
        _entityBrushes.Add(new EntityBrush("Player Spawn", null, "Interactives"));

        AuthoringPaletteSource source = AuthoringPaletteSource.Find(AuthoringPaletteSource.Entities);
        if (source == null)
        {
            return;
        }
        foreach (string path in source.Discover())
        {
            if (ResourceLoader.Load<Resource>(path) is not SpawnEntryData entry)
            {
                GD.PushWarning($"WorldEditor: entity palette entry '{path}' did not load as a "
                    + "SpawnEntryData; skipped.");
                continue;
            }
            AddEntryBrushes(entry, EditorTabFor(source.SectionFor(path)));
        }
    }

    // One button per entry file — the same rows the painter lists. An entry
    // whose variant is a free-text tag (the link a lever throws, a marker's pool)
    // gets one button per tag already in use, which is a convenience of this
    // tool's toolbar and not part of the palette.
    private void AddEntryBrushes(SpawnEntryData entry, string section)
    {
        StringName property = entry.VariantProperty;
        string entryName = SpawnEntryData.PaletteName(entry);
        string[] names = property != null ? entry.NameCandidates(property) : null;
        if (names == null || names.Length == 0)
        {
            _entityBrushes.Add(new EntityBrush(entryName, entry, section));
            return;
        }
        foreach (string candidate in names)
        {
            if (!string.IsNullOrEmpty(candidate))
            {
                _entityBrushes.Add(new EntityBrush($"{entryName}: {candidate}", entry, section, candidate));
            }
        }
    }

    // The toolbar tab for a palette section ("Mobs/Goblin", "Props/Furniture"):
    // its top folder, except props, which are too many for one tab and keep their
    // category folder as the tab.
    private static string EditorTabFor(string section)
    {
        string[] parts = section.Split('/');
        return parts.Length > 1 && parts[0] == "Props" ? parts[1] : parts[0];
    }

    public override void _Process(double deltaTime)
    {
        // Ends the drag before the early-out below, so the pointer can't stay
        // captured behind a console or dialog that opened mid-flight. Polling the
        // button (rather than trusting the release event) means a release that
        // something else swallowed still lands.
        if (_flying && (ConsoleUI.IsOpen || IsSaveDialogOpen || !Input.IsMouseButtonPressed(MouseButton.Right)))
        {
            EndFly();
        }

        // Movement polls Input directly, which ignores focus — without this the
        // camera flies around while the save-name field is being typed into.
        if (ConsoleUI.IsOpen || IsSaveDialogOpen)
        {
            return;
        }

        float dt = (float)deltaTime;

        // Ahead of the orbit below, which needs this frame's final yaw to place
        // the cursor; UpdateCamera then skips its own tick.
        camera.TickRotation(dt);

        Vector3 move = IsTypingInPanel() ? Vector3.Zero : _flying ? FlyMove(dt) : PanMove(dt);

        if (_orbiting)
        {
            TickCameraOrbit(move);
            _orbiting = camera.IsRotating;
        }
        else
        {
            _cursorPosition += move;
        }

        camera.pitchDegrees = _cameraPitchDegrees;
        camera.UpdateCamera(deltaTime, _cursorPosition, 0f, tickRotation: false);
        PushCameraClip();
        if (groundPlane != null)
        {
            groundPlane.GlobalPosition = new Vector3(_cursorPosition.X, _buildY, _cursorPosition.Z);
        }
        // Pixel-snap and refresh the upscale uniforms before anything reads the
        // camera pose — SyncCapMaskCamera below and this frame's picking both
        // have to match the pose the scene actually renders at.
        viewportRig?.SnapAndUpscale();
        // The editor holds the cutaway permanently engaged (ManualClipMode), so
        // the cap plane draws every frame and the cap mask must be kept in sync
        // — unsynced, the mask stays at its white "draw the cap here" clear and
        // the fullscreen cap plane paints over the entire world. Mask size
        // matches the inner pre-upscale viewport for 1:1 SCREEN_UV alignment.
        camera.SyncCapMaskCamera(sceneViewport.Size);
        CullProps(camera.Clip);
        _world.UpdateEntityLoading(_cursorPosition);

        // Same `debug_nav_grid` overlay the game draws around the player, centred on
        // the edit cursor instead — the editor has no player, so Sim's own call
        // never fires here. Ahead of the fly / over-UI bails below so it keeps
        // drawing while the view is being moved: it reads the cursor, not the
        // pick ray, and has nothing to do with what the pointer is over.
        if (CVars.debugNavGrid.Value)
        {
            NavGridDebug.Draw(_world, _cursorPosition);
        }

        // Alongside it, and for the same reason: the Opening / Barrier markers
        // are invisible, so they must keep drawing while the view is moved.
        if (CVars.editorMarkerOverlay.Value)
        {
            EditorMarkerOverlay.Draw(_worldState, _cursorPosition, CutY,
                markerOverlayRadiusXZ, markerOverlayRadiusY,
                openingMarkerColor, barrierMarkerColor, markerOccludedColor);
        }

        editorHud.UpdateClip(_clipY, _clipOff, _buildY);
        bool overUi = editorHud.IsPointerOverUi();
        // Ahead of the fly-cam bail below: the selection's boxes are immediate-
        // mode, so they'd blink out for the length of every flight.
        TickSelection(overUi);
        TickBombWalls();

        // Nothing to pick against while flying: the pointer is captured, so its
        // position is frozen and every preview would just sit wherever it was
        // when the drag began.
        if (_flying)
        {
            _hoverValid = false;
            editorHud.UpdatePosition(null);
            editorHud.SetHeldOverride(null);
            return;
        }

        // Same over the HUD: the ray passes behind the panel, so every preview
        // would chase a cell the click can't reach anyway (the panels stop the
        // press). Drags already in flight keep drawing — the pointer is only
        // crossing the HUD on its way somewhere.
        if (overUi)
        {
            _hoverValid = false;
            editorHud.UpdatePosition(null);
            editorHud.SetHeldOverride(null);
            DrawRegionPreview();
            DrawRoofPreview();
            return;
        }

        // Ctrl / Alt momentarily override the selected operation; poll them so
        // the button row and the hover preview track the modifier even with no
        // click event in flight. Keycode vs physical matters (see
        // DrawEntityHoverBox), and both readings must feed the same override or
        // the preview lands a cell off what the click will actually target.
        bool ctrl = Input.IsKeyPressed(Key.Ctrl) || Input.IsPhysicalKeyPressed(Key.Ctrl);
        bool alt = Input.IsKeyPressed(Key.Alt) || Input.IsPhysicalKeyPressed(Key.Alt);
        UpdateHoverTarget(OperationFor(ctrl, alt));
        editorHud.UpdatePosition(_hoverValid ? _hoverHit : null);
        editorHud.SetHeldOverride(ModifierOverride(ctrl, alt));
        DrawBrushPreview();
        DrawRegionPreview();
        DrawRoofPreview();
        DrawEntityHoverBox();
        DrawBombWallHover(mouse: ToScenePos(GetViewport().GetMousePosition()), ctrl);
    }

    // Selection upkeep and its immediate-mode visuals. Runs after the entity
    // streaming pass above, so a selection that lost its entities to an undo or
    // a chunk eviction is pruned before anything draws or drags it.
    private void TickSelection(bool overUi)
    {
        // One placement at a time: the panel edits a single entry.
        editorHud.entityInspector?.Show(IsSelectMode && _selection.Count == 1 ? _selection.Placements[0] : null);
        if (!IsSelectMode)
        {
            _hotHandle = EGizmoHandle.None;
            editorHud.SetSelectionCount(0);
            return;
        }
        editorHud.SetSelectionCount(_selection.Count);

        foreach (SceneEntityPlacement placement in _selection.Placements)
        {
            foreach (EntitySimState state in _entities.StatesOf(placement))
            {
                Node3D node = state.RuntimeNode;
                if (node != null && IsInstanceValid(node))
                {
                    Aabb bounds = WorldBoundsOf(node);
                    DebugDraw.Box(bounds.Position, bounds.End, selectionColor);
                }
            }
        }

        if (_selection.IsEmpty || gizmo == null)
        {
            _hotHandle = EGizmoHandle.None;
            return;
        }
        Vector3 pivot = _gizmoDrag != EGizmoHandle.None ? _gizmoDragPivot : _selection.Pivot;
        // A drag holds its handle lit even when the cursor wanders off it — or
        // onto the HUD, which otherwise lights whatever handle sits behind it.
        if (_gizmoDrag == EGizmoHandle.None)
        {
            Vector2 mouse = ToScenePos(GetViewport().GetMousePosition());
            _hotHandle = overUi ? EGizmoHandle.None : gizmo.Pick(pivot, camera.ProjectRayOrigin(mouse), camera.ProjectRayNormal(mouse));
        }
        gizmo.Draw(pivot, _gizmoDrag != EGizmoHandle.None ? _gizmoDrag : _hotHandle);
    }

    private bool IsSelectMode => _tool == EEditorTool.Entity && _entityToolMode == EEditorEntityMode.Select;

    // Perspective and close in, with the pitch under free look. Applied after
    // camera.Init, which seats whatever the game's debug_camera_preset CVar says — the
    // editor's framing is its own concern and mustn't ride on that setting.
    private void ApplyEditorCameraSettings()
    {
        _cameraPitchDegrees = Mathf.Clamp(cameraStartPitchDegrees, -PITCH_LIMIT_DEGREES, PITCH_LIMIT_DEGREES);
        camera.ApplyAngleSettings(new CameraAngleSettings
        {
            Perspective = true,
            Fov = cameraFov,
            Distance = cameraDistance,
            PitchDegrees = _cameraPitchDegrees,
        });
        // SetInitialPosition places the camera off its own basis, so the pose has
        // to carry the new pitch before it runs.
        camera.GlobalRotation = new Vector3(Mathf.DegToRad(_cameraPitchDegrees), camera.Yaw, 0f);
    }

    // This frame's camera orientation, built from the editor's own angles rather
    // than read off the node — by the time movement runs, the node still holds
    // last frame's pose, pixel-snapped by the viewport rig.
    private Basis CameraBasis()
    {
        return Basis.FromEuler(new Vector3(Mathf.DegToRad(_cameraPitchDegrees), camera.Yaw, 0f));
    }

    // WASD panning on the XZ plane relative to camera yaw — the navigation with
    // no button held.
    private Vector3 PanMove(float dt)
    {
        Vector2 input = Input.GetVector("MoveLeft", "MoveRight", "MoveUp", "MoveDown");
        if (input.LengthSquared() <= 0f)
        {
            return Vector3.Zero;
        }
        float yaw = camera.Yaw;
        Vector3 back = new Vector3(Mathf.Sin(yaw), 0, Mathf.Cos(yaw));
        Vector3 right = new Vector3(back.Z, 0, -back.X);
        return (back * input.Y + right * input.X) * moveSpeed * _flySpeedScale * dt;
    }

    // Camera-relative flight while the right button is held: WASD along the view
    // axes (so forward follows the pitch), E/Q straight up/down, Shift to boost.
    // The camera is placed at cursor + back * distance every frame, so flying is
    // just translating the cursor.
    private Vector3 FlyMove(float dt)
    {
        Vector2 input = Input.GetVector("MoveLeft", "MoveRight", "MoveUp", "MoveDown");
        Basis basis = CameraBasis();
        // MoveUp is the negative half of the pair (W reads -1) and basis.Z points
        // back out of the screen; the two signs cancel to "W flies forward".
        Vector3 dir = basis.X * input.X + basis.Z * input.Y;
        if (Input.IsPhysicalKeyPressed(Key.E)) { dir += Vector3.Up; }
        if (Input.IsPhysicalKeyPressed(Key.Q)) { dir -= Vector3.Up; }
        if (dir.LengthSquared() <= 0f)
        {
            return Vector3.Zero;
        }
        float speed = moveSpeed * _flySpeedScale;
        if (Input.IsPhysicalKeyPressed(Key.Shift)) { speed *= flyBoostMultiplier; }
        return dir.Normalized() * speed * dt;
    }

    private void BeginFly()
    {
        if (_flying)
        {
            return;
        }
        _flying = true;
        // A left drag still held would never see its release once the pointer is
        // captured, leaving the edit open and the stroke re-painting on the way
        // out — so close it exactly as a release would.
        FinishStroke();
        // A Q/E orbit still easing would keep swinging the cursor about its
        // pivot and fight the look.
        _orbiting = false;
        Input.MouseMode = Input.MouseModeEnum.Captured;
    }

    private void EndFly()
    {
        if (!_flying)
        {
            return;
        }
        _flying = false;
        Input.MouseMode = Input.MouseModeEnum.Visible;
    }

    // Right-drag look. Turns the camera in place: the eye is held where it is and
    // the cursor — which the camera is actually placed off — is re-derived behind
    // the new orientation. Orbiting the cursor instead would swing the camera
    // through whatever is `distance` behind it, which in a corridor is the wall.
    private void ApplyFreeLook(Vector2 relative)
    {
        Vector3 eye = _cursorPosition + CameraBasis().Z * camera.distance;
        _cameraPitchDegrees = Mathf.Clamp(
            _cameraPitchDegrees - Mathf.RadToDeg(relative.Y * lookSensitivity),
            -PITCH_LIMIT_DEGREES,
            PITCH_LIMIT_DEGREES);
        camera.SetYaw(camera.Yaw - relative.X * lookSensitivity);
        _cursorPosition = eye - CameraBasis().Z * camera.distance;
    }

    // Latches what the camera is looking at so the cursor can be swung around it
    // while the yaw eases. Re-pressing mid-rotation just re-latches from the
    // current pose, so a double tap orbits about wherever the view is by then.
    private void BeginCameraOrbit()
    {
        _orbitPivot = ResolveOrbitPivot();
        _orbitStartCursor = _cursorPosition;
        _orbitStartYaw = camera.Yaw;
        _orbiting = true;
    }

    // The world point under the view centre. Falls back to the cursor itself —
    // a no-op pivot, i.e. plain yaw about the cursor column — when the centre ray
    // hits nothing (looking out over open air).
    private Vector3 ResolveOrbitPivot()
    {
        // Already scene-viewport pixels: the camera lives in that viewport, so its
        // centre needs no ToScenePos conversion.
        Godot.Collections.Dictionary hit = Raycast((Vector2)sceneViewport.Size * 0.5f);
        if (hit == null || hit.Count == 0)
        {
            return _cursorPosition;
        }
        Vector3 pivot = (Vector3)hit["position"];
        Vector3 offset = pivot - _cursorPosition;
        offset.Y = 0f;
        float radius = offset.Length();
        if (radius > orbitPivotMaxRadius)
        {
            pivot = _cursorPosition + offset * (orbitPivotMaxRadius / radius);
        }
        return pivot;
    }

    // Swings the cursor around the pivot by however far the eased yaw has turned
    // since the rotation began. The camera places itself at cursor + basis.Z *
    // distance, so turning the cursor through the same angle about the pivot holds
    // the pivot's screen position. Absolute rather than incremental so it can't
    // drift; WASD during a rotation carries the pivot along with it.
    private void TickCameraOrbit(Vector3 move)
    {
        _orbitStartCursor += move;
        _orbitPivot += move;
        float turned = Mathf.AngleDifference(_orbitStartYaw, camera.Yaw);
        _cursorPosition = _orbitPivot + (_orbitStartCursor - _orbitPivot).Rotated(Vector3.Up, turned);
    }

    // Window pixel → scene-viewport pixel. Mouse events arrive in window
    // coordinates but the scene camera lives in the low-res inner viewport, so
    // every position that reaches camera.ProjectRay* must come through here or
    // the ray lands `pixel_scale`× too far from the cursor.
    private Vector2 ToScenePos(Vector2 windowPos)
    {
        return viewportRig != null ? viewportRig.ScreenToInner(windowPos) : windowPos;
    }

    // Ctrl previews exactly what an erase click would remove, using the same
    // pick the click does — so if no box appears, the click would miss too.
    // Entity mode only: in voxel mode Ctrl erases voxels and boxing props would
    // just be noise.
    private void DrawEntityHoverBox()
    {
        bool debug = CVars.debugEditorPick.Value;
        // Keycode vs physical matters here: a remapped layout can report Ctrl on
        // only one of them, which would make the whole feature look dead.
        bool ctrl = Input.IsKeyPressed(Key.Ctrl) || Input.IsPhysicalKeyPressed(Key.Ctrl);
        Vector2 mouse = ToScenePos(GetViewport().GetMousePosition());

        if (debug)
        {
            // Unconditional reference box at the cursor's ground position. If this
            // is invisible too, the problem is DebugDraw in the editor, not the pick.
            Vector3 c = _cursorPosition;
            DebugDraw.Box(c - Vector3.One, c + Vector3.One, Colors.Yellow);
        }

        // Place mode boxes what Ctrl would erase; Select mode boxes what a plain
        // click would pick, so it needs no modifier. Suppressed mid-drag, where
        // the box would just chase the cursor over the entities being moved.
        bool hovering = IsSelectMode ? _gizmoDrag == EGizmoHandle.None && _hotHandle == EGizmoHandle.None : _tool == EEditorTool.Entity && ctrl;
        Node3D hovered = null;
        Aabb bounds = default;
        if (hovering)
        {
            hovered = PickEntityAt(mouse, out bounds);
            if (hovered != null)
            {
                DebugDraw.Box(bounds.Position, bounds.End, entityHoverColor);
            }
        }

        if (debug)
        {
            LogPickDebug(ctrl, mouse, hovered, bounds);
        }
    }

    // Printed only when the summary changes, so holding Ctrl doesn't flood the
    // console at frame rate.
    private string _lastPickDebug;

    private void LogPickDebug(bool ctrl, Vector2 mouse, Node3D hovered, Aabb bounds)
    {
        int chunks = 0;
        int total = 0;
        int visible = 0;
        int withBounds = 0;
        int hits = 0;
        Vector3 rayOrigin = camera.ProjectRayOrigin(mouse);
        Vector3 rayDir = camera.ProjectRayNormal(mouse);
        foreach (List<Node3D> entities in _world.ActiveEntities.Values)
        {
            chunks++;
            foreach (Node3D entity in entities)
            {
                total++;
                if (!IsInstanceValid(entity) || !entity.Visible)
                {
                    continue;
                }
                visible++;
                Aabb b = WorldBoundsOf(entity);
                if (b.Size.LengthSquared() > 0f)
                {
                    withBounds++;
                }
                if (RayHitsAabb(rayOrigin, rayDir, b, out _))
                {
                    hits++;
                }
            }
        }

        int segments = DebugDrawRenderer.Instance?.SegmentCount ?? -1;
        string summary = $"[EditorPick] tool={_tool} ctrl={ctrl} mouse={mouse} ray={rayDir} "
            + $"chunks={chunks} entities={total} visible={visible} withBounds={withBounds} rayHits={hits} "
            + $"picked={hovered?.Name.ToString() ?? "<none>"} bounds={bounds.Size} debugSegments={segments}";
        if (summary != _lastPickDebug)
        {
            _lastPickDebug = summary;
            GD.Print(summary);
        }
    }

    // Wireframe box over the pending Floor / Wall fill. Re-emitted every frame
    // (DebugDraw is immediate-mode) for as long as the drag is held.
    // Runs the click-time pick against the current mouse position, once a frame,
    // ahead of anything that reads the hover fields.
    private void UpdateHoverTarget(EEditorBrushOperation operation)
    {
        Vector2 mouse = ToScenePos(GetViewport().GetMousePosition());
        _hoverValid = ComputeVoxelTarget(mouse, Overwrites(operation), out _hoverHit, out _hoverBase, out _hoverAir);
    }

    // Boxes the cell a click would base the brush at. Voxel tool only, and
    // dropped once a region drag is in flight, where DrawRegionPreview shows the
    // real footprint.
    private void DrawBrushPreview()
    {
        if (_tool != EEditorTool.Voxel || !_hoverValid || _regionAnchor.HasValue)
        {
            return;
        }
        Vector3I cell = ResolveBrushCell();
        DebugDraw.Box(cell, cell + Vector3I.One, brushPreviewColor);
    }

    // Where the brush would base if you clicked right now. The target cell alone
    // isn't it: a region shape snaps its elevation onto the cutaway band grid at
    // press, and Window / Door take theirs from the column's floor rather than
    // from the click. Both derivations are repeated from the press path, so the
    // box lands where the shape does instead of one band or one storey off.
    private Vector3I ResolveBrushCell()
    {
        Vector3I cell = _hoverBase;
        if (IsRegionShape(_brushShape))
        {
            if (_plateauSnapByShape[(int)_brushShape] && SupportsPlateauSnap(_brushShape))
            {
                cell.Y = SnapToPlateau(cell.Y);
            }
            return cell;
        }
        switch (_brushShape)
        {
            case EEditorBrushShape.Window:
                return new Vector3I(_hoverHit.X, FindFloorY(_hoverAir) + windowFloorOffset, _hoverHit.Z);
            case EEditorBrushShape.Door:
                return new Vector3I(_hoverHit.X, FindFloorY(_hoverAir), _hoverHit.Z);
            default:
                return cell;
        }
    }

    private void DrawRegionPreview()
    {
        if (!_regionAnchor.HasValue)
        {
            return;
        }
        BuildRegionCells(_regionAnchor.Value, _regionCurrent, out Vector3I min, out Vector3I max);
        if (_brushShape == EEditorBrushShape.Room)
        {
            // Slab and walls get their own boxes: a Room's bounding volume would
            // promise a solid block, when what lands is a one-course floor with a
            // hollow shell standing on it.
            DebugDraw.Box(min, new Vector3I(max.X, min.Y, max.Z) + Vector3I.One, regionPreviewColor);
            DebugDraw.Box(new Vector3I(min.X, min.Y + 1, min.Z), max + Vector3I.One, regionPreviewColor);
            return;
        }
        DebugDraw.Box(min, max + Vector3I.One, regionPreviewColor);
    }

    // Below this a preview ridge segment has collapsed to a point and drawing it
    // would just stack a dot on the rafters already meeting there.
    private const float MIN_PREVIEW_RIDGE_LENGTH = 0.01f;

    // Wireframe of the roof a release would generate — the eave rectangle
    // (overhang included), the ridge, and a rafter from each corner up to it. A
    // box wouldn't do: the form, the seam axis and the pitch are the whole point
    // of the drag, and none of them is visible in a bounding volume.
    private void DrawRoofPreview()
    {
        if (!_roofAnchor.HasValue)
        {
            return;
        }
        RoofStyleData style = CurrentRoofStyle;
        if (style == null)
        {
            return;
        }
        BuildRoofFootprint(_roofAnchor.Value, _roofCurrent, out Vector3 center, out float sizeX, out float sizeZ);
        // Straight off the mesh builder's own dimensions, so the wireframe can't
        // drift from what the release actually generates.
        var size = new RoofDimensions(style, sizeX, sizeZ, _roofSeamAxis, _roofSlopeDegrees, _roofForm);
        // How far the ridge reaches from the centre. A gable's runs the whole
        // length; a hip's is pulled in from every eave by the slope's own run,
        // which closes it to a point on a square footprint.
        float ridgeAcross = size.Form == ERoofForm.Hip ? size.HalfAcross - size.RidgeRun : 0f;
        float ridgeSeam = size.Form == ERoofForm.Hip ? size.HalfSeam - size.RidgeRun : size.HalfSeam;
        Vector3 peak = Vector3.Up * (size.Rise + size.Thickness);

        // Corner signs wound around the footprint, so consecutive entries share
        // an eave edge. Each corner rises to the ridge end on its own side.
        Vector2[] corners = { new Vector2(1f, 1f), new Vector2(1f, -1f), new Vector2(-1f, -1f), new Vector2(-1f, 1f) };
        for (int i = 0; i < corners.Length; i++)
        {
            Vector2 corner = corners[i];
            Vector2 next = corners[(i + 1) % corners.Length];
            Vector3 eave = center + size.Across * (corner.X * size.HalfAcross) + size.Seam * (corner.Y * size.HalfSeam);
            Vector3 eaveNext = center + size.Across * (next.X * size.HalfAcross) + size.Seam * (next.Y * size.HalfSeam);
            Vector3 ridge = center + size.Across * (corner.X * ridgeAcross) + size.Seam * (corner.Y * ridgeSeam) + peak;
            Vector3 ridgeNext = center + size.Across * (next.X * ridgeAcross) + size.Seam * (next.Y * ridgeSeam) + peak;
            DebugDraw.Line(eave, eaveNext, roofPreviewColor);
            DebugDraw.Line(eave, ridge, roofPreviewColor);
            // Skipped where the ridge has closed on this axis — both corners
            // land on the same point and the line is a dot.
            if (ridge.DistanceSquaredTo(ridgeNext) > MIN_PREVIEW_RIDGE_LENGTH * MIN_PREVIEW_RIDGE_LENGTH)
            {
                DebugDraw.Line(ridge, ridgeNext, roofPreviewColor);
            }
        }
    }

    private bool IsSaveDialogOpen => saveDialog != null && saveDialog.Visible;

    // Ctrl wins over Alt when both are down. Null means no modifier is held, so
    // the operation selected on the panel applies.
    private static EEditorBrushOperation? ModifierOverride(bool ctrl, bool alt)
    {
        if (ctrl)
        {
            return EEditorBrushOperation.Erase;
        }
        if (alt)
        {
            return EEditorBrushOperation.Replace;
        }
        return null;
    }

    private EEditorBrushOperation OperationFor(bool ctrl, bool alt)
    {
        return ModifierOverride(ctrl, alt) ?? _operation;
    }

    // Everything the fly cam consumes has to be caught ahead of the GUI: with the
    // pointer captured it sits frozen whereever it was when the drag started, and
    // a HUD panel under it would eat the motion long before _UnhandledInput.
    public override void _Input(InputEvent e)
    {
        if (!_flying)
        {
            return;
        }

        if (e is InputEventMouseMotion motion)
        {
            ApplyFreeLook(motion.Relative);
            GetViewport().SetInputAsHandled();
            return;
        }

        if (e is InputEventMouseButton button && button.Pressed)
        {
            // Wheel retunes the fly speed, the usual fly-cam convention. It also
            // scales panning, so the speed you settled on carries back out.
            if (button.ButtonIndex == MouseButton.WheelUp || button.ButtonIndex == MouseButton.WheelDown)
            {
                float step = button.ButtonIndex == MouseButton.WheelUp ? flySpeedStep : 1f / flySpeedStep;
                _flySpeedScale = Mathf.Clamp(_flySpeedScale * step, FLY_SPEED_SCALE_MIN, FLY_SPEED_SCALE_MAX);
                editorHud.ShowToast($"Fly speed {moveSpeed * _flySpeedScale:0.#} m/s", success: true);
                GetViewport().SetInputAsHandled();
            }
        }
        else if (e is InputEventMouseButton release && release.ButtonIndex == MouseButton.Right)
        {
            EndFly();
            GetViewport().SetInputAsHandled();
        }
    }

    public override void _UnhandledInput(InputEvent e)
    {
        if (ConsoleUI.IsOpen || IsSaveDialogOpen)
        {
            return;
        }

        // A press that reached here missed the HUD: whatever was being typed
        // into the panel is done, and lands ahead of what the press does.
        if (e is InputEventMouseButton { Pressed: true })
        {
            FlushInspectorEdit();
        }

        // Right-drag flies the camera. Started here rather than in _Input so a
        // press that lands on the HUD stays the HUD's.
        if (e is InputEventMouseButton flyButton && flyButton.ButtonIndex == MouseButton.Right && flyButton.Pressed)
        {
            BeginFly();
            GetViewport().SetInputAsHandled();
            return;
        }

        if (e.IsActionPressed("TogglePause"))
        {
            onQuitToMenu?.Invoke();
            GetViewport().SetInputAsHandled();
            return;
        }

        // Ahead of the action checks: Godot matches actions ignoring modifiers,
        // and CameraLeft is bound to Z — so Ctrl+Z would orbit the camera.
        // Undo / redo honour key repeat (holding walks the stack); saving on
        // repeat would just rewrite the file over and over.
        if (e is InputEventKey keyEvent && keyEvent.Pressed && keyEvent.CtrlPressed)
        {
            switch (keyEvent.Keycode)
            {
                case Key.S:
                    if (!keyEvent.Echo)
                    {
                        if (keyEvent.ShiftPressed)
                        {
                            SaveAs();
                        }
                        else
                        {
                            Save();
                        }
                    }
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Z:
                    StepHistory(redo: keyEvent.ShiftPressed);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.Y:
                    StepHistory(redo: true);
                    GetViewport().SetInputAsHandled();
                    return;
                case Key.D:
                    // Only meaningful with a selection to copy; otherwise it
                    // falls through so the key keeps whatever else it does.
                    if (IsSelectMode && !_selection.IsEmpty)
                    {
                        if (!keyEvent.Echo)
                        {
                            DuplicateSelection();
                        }
                        GetViewport().SetInputAsHandled();
                        return;
                    }
                    break;
            }
        }

        // Delete clears the entity selection. Not an input action: it's editor
        // chrome, and binding it would put a destructive key into the game's map.
        if (e is InputEventKey deleteKey && deleteKey.Pressed && !deleteKey.Echo
            && (deleteKey.Keycode == Key.Delete || deleteKey.Keycode == Key.Backspace)
            && IsSelectMode && !_selection.IsEmpty)
        {
            DeleteSelection();
            GetViewport().SetInputAsHandled();
            return;
        }

        // N lets go of the bomb wall being edited, so the next click on bare rock
        // starts another. Editor chrome, like Delete — not an input action.
        if (e is InputEventKey newWallKey && newWallKey.Pressed && !newWallKey.Echo && !newWallKey.CtrlPressed
            && newWallKey.Keycode == Key.N && _tool == EEditorTool.BombWall)
        {
            StartNewBombWall();
            GetViewport().SetInputAsHandled();
            return;
        }

        // Suppressed mid-flight: a 90° orbit swings the cursor about a pivot,
        // which fights the free look driving the same two values.
        if (e.IsActionPressed("CameraLeft") && !_flying)
        {
            BeginCameraOrbit();
            camera.RotateLeft();
            GetViewport().SetInputAsHandled();
            return;
        }

        if (e.IsActionPressed("CameraRight") && !_flying)
        {
            BeginCameraOrbit();
            camera.RotateRight();
            GetViewport().SetInputAsHandled();
            return;
        }

        // Clip only — the camera stays put. Moving the framing anchor with the
        // cutaway made every clip change a camera move, which is disorienting
        // when all you wanted was to see one storey lower. The cutaway also
        // carries the drafting plane (see StepClip), so this is how you get a
        // floor down to a chosen elevation, below y=0 included.
        //
        // Godot matches actions ignoring modifiers, so Shift+R/F arrives here as
        // a plain EditorUp/EditorDown and the modifier has to be read off the
        // event.
        if (e.IsActionPressed("EditorUp") || e.IsActionPressed("EditorDown"))
        {
            bool fine = e is InputEventWithModifiers modifiers && modifiers.ShiftPressed;
            StepClip(e.IsActionPressed("EditorUp"), fine);
            GetViewport().SetInputAsHandled();
            return;
        }

        // Left click: paint/erase/replace (with drag support in voxel mode).
        // Ignored while flying — the captured pointer isn't over anything.
        if (e is InputEventMouseButton mouseButton && mouseButton.ButtonIndex == MouseButton.Left && !_flying)
        {
            if (mouseButton.Pressed)
            {
                Vector2 scenePos = ToScenePos(mouseButton.Position);
                EEditorBrushOperation operation = OperationFor(mouseButton.CtrlPressed, mouseButton.AltPressed);
                if (IsSelectMode)
                {
                    // A press that lands on a gizmo handle starts a transform
                    // drag; anything else re-picks the selection.
                    if (!TryBeginGizmoDrag(scenePos))
                    {
                        HandleSelectClick(scenePos, mouseButton.ShiftPressed);
                    }
                }
                else if (_tool == EEditorTool.Entity)
                {
                    bool erase = operation == EEditorBrushOperation.Erase;
                    _placingEntity = HandleEntityClick(_history.Begin(erase ? "Delete Entity" : "Place Entity"), scenePos, erase);
                    // A placement stays open while the button is held so motion
                    // can aim what was just dropped; a delete (or a click that
                    // stamped nothing) has no drag to stay open for.
                    if (_placingEntity == null)
                    {
                        _history.Commit();
                    }
                }
                else if (_tool == EEditorTool.Roof)
                {
                    // Ctrl deletes the roof under the cursor instead of starting
                    // a footprint, matching the entity tool's erase modifier.
                    if (operation == EEditorBrushOperation.Erase)
                    {
                        HandleEntityClick(_history.Begin("Delete Roof"), scenePos, delete: true);
                        _history.Commit();
                    }
                    else if (_roofMode == EEditorRoofMode.Edit)
                    {
                        SelectRoofForEdit(scenePos);
                    }
                    else if (ComputeVoxelTarget(scenePos, overwriteHitBlock: false, out _, out Vector3I roofTarget, out _))
                    {
                        // A roof is a ceiling, so it snaps to the cutaway band
                        // grid unconditionally — an eave that straddles two bands
                        // reveals half a building at a time.
                        roofTarget.Y = SnapToPlateau(roofTarget.Y);
                        _dragActive = true;
                        _roofAnchor = roofTarget;
                        _roofCurrent = roofTarget;
                    }
                }
                else if (_tool == EEditorTool.BombWall)
                {
                    BeginBombWallStroke(scenePos, erase: operation == EEditorBrushOperation.Erase);
                }
                else if (ComputeVoxelTarget(scenePos, Overwrites(operation), out Vector3I hitBlock, out Vector3I baseTarget, out Vector3I airTarget))
                {
                    // One edit spans the whole stroke — opened here, committed
                    // on release, so a drag undoes as a single action.
                    EditorEdit edit = _history.Begin($"{operation} {_brushShape}");
                    _dragActive = true;
                    _dragOperation = operation;
                    if (IsRegionShape(_brushShape))
                    {
                        // A region's base is the elevation of the open space
                        // against the surface being pointed at — airTarget's —
                        // whatever the operation, so paint and erase agree on
                        // which band they mean and a stroke can be taken back
                        // with the same shape that laid it down. Replace still
                        // takes its XZ from the cell the ray HIT, which is what
                        // lets a room share an existing wall rather than stand a
                        // second one in front of it; taking Y from there too
                        // would cost a whole band on a top-face click (a
                        // band-aligned wall's top course, y=11, snaps down to 8)
                        // and leave the drag plane three cells below the surface
                        // the cursor is riding.
                        baseTarget.Y = airTarget.Y;
                        // Snap at press, not at fill time, so the drag plane and
                        // the preview box sit on the same elevation the region
                        // will actually be written at.
                        if (_plateauSnapByShape[(int)_brushShape] && SupportsPlateauSnap(_brushShape))
                        {
                            baseTarget.Y = SnapToPlateau(baseTarget.Y);
                        }
                        _regionAnchor = baseTarget;
                        _regionCurrent = baseTarget;
                        _regionOperation = operation;
                    }
                    else
                    {
                        _lastPaintedBlocks.Clear();
                        StampAt(edit, baseTarget, hitBlock, airTarget, operation);
                        _dragBaseY = baseTarget.Y;
                    }
                }
                GetViewport().SetInputAsHandled();
            }
            else
            {
                FinishStroke();
            }
        }

        if (e is InputEventMouseMotion gizmoMotion && _gizmoDrag != EGizmoHandle.None)
        {
            UpdateGizmoDrag(ToScenePos(gizmoMotion.Position));
            return;
        }

        if (e is InputEventMouseMotion placeMotion && _placingEntity != null)
        {
            UpdatePlaceAim(ToScenePos(placeMotion.Position));
            return;
        }

        if (e is InputEventMouseMotion wallMotion && _bombWallStroke)
        {
            ContinueBombWallStroke(ToScenePos(wallMotion.Position));
            return;
        }

        if (e is InputEventMouseMotion mouseMotion && _dragActive)
        {
            Vector2 scenePos = ToScenePos(mouseMotion.Position);
            // A region drag resolves against the flat plane through its anchor,
            // not against geometry — the press picks the elevation and the rest
            // of the drag stays on it, so sweeping across a hill or an existing
            // wall doesn't drag the far corner up onto whatever the ray hits.
            if (_regionAnchor.HasValue)
            {
                if (ResolvePlaneTarget(scenePos, _regionAnchor.Value.Y, out Vector3I planeTarget))
                {
                    _regionCurrent = planeTarget;
                }
                return;
            }

            // Same flat-plane resolve as a region fill: the press picks the eave
            // elevation and the rest of the drag stays on it.
            if (_roofAnchor.HasValue)
            {
                if (ResolvePlaneTarget(scenePos, _roofAnchor.Value.Y, out Vector3I roofTarget))
                {
                    _roofCurrent = roofTarget;
                }
                return;
            }

            if (ComputeVoxelTarget(scenePos, Overwrites(_dragOperation), out Vector3I hitBlock, out Vector3I baseTarget, out Vector3I airTarget))
            {
                // Skip if the ray hits a block we just painted (for place) or if the
                // base target is one we already modified.
                if (baseTarget.Y == _dragBaseY
                    && !_lastPaintedBlocks.Contains(baseTarget)
                    && !_lastPaintedBlocks.Contains(hitBlock))
                {
                    StampAt(_history.Current, baseTarget, hitBlock, airTarget, _dragOperation);
                }
            }
        }
    }

    // Closes out whatever the left button was holding: the gizmo drag, the
    // pending region / roof footprint, then the edit they wrote into. Called on
    // release, and on anything else that takes the pointer away mid-stroke (the
    // fly cam captures it, so the release event never lands).
    private void FinishStroke()
    {
        if (_gizmoDrag != EGizmoHandle.None)
        {
            CommitGizmoDrag();
        }
        if (_regionAnchor.HasValue)
        {
            FillRegion(_history.Current, _regionAnchor.Value, _regionCurrent, _regionOperation);
        }
        if (_roofAnchor.HasValue)
        {
            // Opened here rather than on press: unlike a voxel stroke nothing is
            // written until release, so an aborted drag would otherwise leave an
            // empty edit for the history to drop.
            PlaceRoof(_history.Begin("Place Roof"), _roofAnchor.Value, _roofCurrent);
        }
        if (_placingEntity != null)
        {
            // The aim turned the placement live; respawning it now is what
            // seats everything it owns (a door's occluder) at the final facing.
            SyncEntities(_history.Current);
        }
        EndDrag();
        _history.Commit();
    }

    // Ends a stroke without committing it — the drag state and the open edit are
    // separate lifetimes, and undo needs to clear the former while the history
    // deals with the latter.
    private void EndDrag()
    {
        _dragActive = false;
        _dragOperation = EEditorBrushOperation.Paint;
        _regionAnchor = null;
        _roofAnchor = null;
        _placingEntity = null;
        _bombWallStroke = false;
        _lastPaintedBlocks.Clear();
    }

    private void StepHistory(bool redo)
    {
        // A stroke still in flight would keep writing into an edit that the
        // history is about to close, so end it first. Same for a typed value.
        FlushInspectorEdit();
        EndDrag();
        CancelGizmoDrag();
        // Entity changes reach the preview through the document's Restored hook
        // (SyncEntities), which also re-covers the sun under any roof that came
        // or went.
        EditorEdit edit = redo ? _history.Redo() : _history.Undo();
        string action = redo ? "Redo" : "Undo";
        GD.Print(edit != null ? $"{action}: {edit.Name}" : $"Nothing to {action.ToLowerInvariant()}");
        // Undoing a placement drops a placement the selection may hold.
        _selection.Prune(_entities);
    }

    // Erase and Replace both act on the cell the ray hit; only Paint targets the
    // empty cell in front of it.
    private static bool Overwrites(EEditorBrushOperation operation)
    {
        return operation != EEditorBrushOperation.Paint;
    }

    // Intersects the mouse ray with the horizontal plane through the middle of
    // layer `planeY` and returns the cell it lands in. Geometry-independent, so
    // the result stays at one elevation no matter what the cursor sweeps over.
    // False when the ray runs parallel to the plane or points away from it.
    private bool ResolvePlaneTarget(Vector2 screenPos, int planeY, out Vector3I target)
    {
        target = default;
        Vector3 rayOrigin = camera.ProjectRayOrigin(screenPos);
        Vector3 rayDir = camera.ProjectRayNormal(screenPos);
        if (Mathf.IsZeroApprox(rayDir.Y))
        {
            return false;
        }
        // Mid-cell, so the plane sits inside the layer rather than on the seam
        // between it and its neighbour.
        const float CELL_MIDPOINT = 0.5f;
        float t = (planeY + CELL_MIDPOINT - rayOrigin.Y) / rayDir.Y;
        if (t < 0f)
        {
            return false;
        }
        Vector3 planeHit = rayOrigin + rayDir * t;
        target = new Vector3I(Mathf.FloorToInt(planeHit.X), planeY, Mathf.FloorToInt(planeHit.Z));
        return true;
    }

    // airTarget is the empty cell the ray came from — the placement cell,
    // regardless of `overwriteHitBlock`. Window / Door measure the column's
    // floor from it so erasing into a wall (where baseTarget IS the wall) still
    // finds ground rather than the wall voxel directly under the click.
    private bool ComputeVoxelTarget(Vector2 screenPos, bool overwriteHitBlock, out Vector3I hitBlock, out Vector3I baseTarget, out Vector3I airTarget)
    {
        hitBlock = default;
        baseTarget = default;
        airTarget = default;

        Vector3 hitPos;
        Vector3 hitNormal;

        // First check whether the ray starts inside a solid block at the clip
        // plane. Trimesh colliders are single-sided, so a ray originating inside
        // geometry would pass through without any hit. Detect this case by
        // sampling the voxel at the ray/clip-plane intersection and, if it's
        // solid, synthesize a hit on the top of that block. With the clip off
        // there is no plane, so nothing is cut open.
        if (!_clipOff)
        {
            Vector3 rayOrigin = camera.ProjectRayOrigin(screenPos);
            Vector3 rayDir = camera.ProjectRayNormal(screenPos);
            if (rayDir.Y < 0f)
            {
                float clipPlaneY = _clipY - CLIP_VISUAL_BIAS;
                float t = (clipPlaneY - rayOrigin.Y) / rayDir.Y;
                Vector3 planeHit = rayOrigin + rayDir * t;
                int vx = Mathf.FloorToInt(planeHit.X);
                int vz = Mathf.FloorToInt(planeHit.Z);
                int vy = Mathf.FloorToInt(_clipY) - 1;
                int voxel = _worldState.GetBlockWorld(vx, vy, vz);
                if (voxel != Blocks.AirId && !Blocks.IsWater(voxel))
                {
                    hitPos = new Vector3(planeHit.X, clipPlaneY, planeHit.Z);
                    hitNormal = Vector3.Up;
                    FinalizeTarget(hitPos, hitNormal, overwriteHitBlock, out hitBlock, out baseTarget, out airTarget);
                    return true;
                }
            }
        }

        var result = Raycast(screenPos);
        if (result.Count == 0)
        {
            // No geometry under the mouse — resolve against the drafting plane
            // instead, so a blank world, a click out over open air, or a click
            // into a hollow already dug below the terrain all land on the
            // elevation the cutaway is parked at (and the ground sheet draws).
            if (!ResolvePlaneTarget(screenPos, _buildY, out Vector3I planeTarget))
            {
                return false;
            }
            // The plane is the top face of a storey's floor course, so it
            // answers like a click on top of a block there: the open space is
            // the plane's course, the "hit" the floor course under it.
            hitBlock = planeTarget + Vector3I.Down;
            airTarget = planeTarget;
            baseTarget = overwriteHitBlock ? hitBlock : airTarget;
            return true;
        }

        hitPos = (Vector3)result["position"];
        hitNormal = (Vector3)result["normal"];

        FinalizeTarget(hitPos, hitNormal, overwriteHitBlock, out hitBlock, out baseTarget, out airTarget);
        return true;
    }

    // The solid cell behind a surface hit — half a cell along -normal, so a
    // grazing hit lands in the block that was actually clicked rather than its
    // neighbour.
    private static Vector3I HitBlockOf(Vector3 hitPos, Vector3 hitNormal)
    {
        return new Vector3I(
            Mathf.FloorToInt(hitPos.X - hitNormal.X * 0.5f),
            Mathf.FloorToInt(hitPos.Y - hitNormal.Y * 0.5f),
            Mathf.FloorToInt(hitPos.Z - hitNormal.Z * 0.5f));
    }

    private static void FinalizeTarget(Vector3 hitPos, Vector3 hitNormal, bool overwriteHitBlock, out Vector3I hitBlock, out Vector3I baseTarget, out Vector3I airTarget)
    {
        hitBlock = HitBlockOf(hitPos, hitNormal);

        airTarget = new Vector3I(
            Mathf.FloorToInt(hitPos.X + hitNormal.X * 0.5f),
            Mathf.FloorToInt(hitPos.Y + hitNormal.Y * 0.5f),
            Mathf.FloorToInt(hitPos.Z + hitNormal.Z * 0.5f));

        baseTarget = overwriteHitBlock ? hitBlock : airTarget;
    }

    private static bool IsRegionShape(EEditorBrushShape shape)
    {
        return shape == EEditorBrushShape.Floor
            || shape == EEditorBrushShape.Wall
            || shape == EEditorBrushShape.Fill
            || shape == EEditorBrushShape.Room;
    }

    // Only the drag-fill shapes have a base elevation to snap; the stamp shapes
    // take their height from the column's floor, so the toggle is meaningless
    // for them and the panel greys it out.
    public static bool SupportsPlateauSnap(EEditorBrushShape shape)
    {
        return IsRegionShape(shape);
    }

    // Seats the toggle on the selected shape's remembered state. WorldEditor owns
    // that state, so the HUD never has to carry it across a shape change.
    private void PushPlateauSnap()
    {
        editorHud.SetPlateauSnap(_plateauSnapByShape[(int)_brushShape], SupportsPlateauSnap(_brushShape));
    }

    // The cutaway parked OFF cuts nothing, so the camera gets infinity rather
    // than a height derived from the world's content.
    private void PushCameraClip()
    {
        camera.SetClip(CutY - CLIP_VISUAL_BIAS, _cursorPosition, allowMaxClip: false);
    }

    // Rounds a base elevation down onto the camera's cutaway band grid, so a
    // wall or fill occupies exactly one band instead of straddling two.
    private static int SnapToPlateau(int y)
    {
        int step = Mathf.RoundToInt(GameCamera.PLATEAU_STEP);
        if (step <= 0)
        {
            return y;
        }
        return Mathf.FloorToInt(y / (float)step) * step;
    }

    // The band boundary above a voxel level — the lowest clip height that leaves
    // that voxel fully revealed, landing on the same grid the plateau-snapped
    // brushes build to.
    private static int PlateauAbove(int y)
    {
        int step = Mathf.RoundToInt(GameCamera.PLATEAU_STEP);
        if (step <= 0)
        {
            return y + 1;
        }
        return SnapToPlateau(y) + step;
    }

    // Lowest cutaway height that leaves the whole world visible — the top of the
    // R/F ladder, so stepping up lands here and turns the cutaway off. Roofs
    // count: they stand on the band their walls top out at, so a ceiling
    // measured from voxels alone parks one band BELOW the roofs and stepping up
    // never reaches them. CLIP_START_OFFSET is the fallback for a world with no
    // content at all (a new document).
    private int ClipCeiling()
    {
        int? highestY = _worldState?.GetHighestSolidVoxelY();
        int? highestRoofY = HighestRoofAnchorY();
        int? highest = highestY.HasValue && highestRoofY.HasValue
            ? Math.Max(highestY.Value, highestRoofY.Value)
            : highestY ?? highestRoofY;
        return highest.HasValue ? PlateauAbove(highest.Value) : Mathf.CeilToInt(_cursorPosition.Y + CLIP_START_OFFSET);
    }

    // Eave elevation of the highest roof, which is the height the cutaway tests
    // a roof at: a roof is never sliced, it is cut as a unit against its
    // placement anchor (see clip_dither_should_discard_anchored).
    private int? HighestRoofAnchorY()
    {
        if (_worldState == null)
        {
            return null;
        }
        int? highest = null;
        foreach (List<EntitySimState> bucket in _worldState._entities.Values)
        {
            foreach (EntitySimState state in bucket)
            {
                if (state is not RoofSimState roof)
                {
                    continue;
                }
                int y = Mathf.CeilToInt(roof.WorldPosition.Y);
                highest = highest.HasValue ? Math.Max(highest.Value, y) : y;
            }
        }
        return highest;
    }

    // R/F walk the cutaway. A bare press steps a whole storey band — the common
    // case, and the grid the plateau-snapped brushes build to; Shift steps a
    // single course, for terrain, which doesn't sit on the storey grid at all.
    // Stepping up past the top of the world turns the cutaway off rather than
    // climbing into empty sky, so roofs are always one keystroke away.
    private void StepClip(bool up, bool fine)
    {
        int step = fine ? 1 : Mathf.RoundToInt(GameCamera.PLATEAU_STEP);
        int ceiling = ClipCeiling();
        if (_clipOff)
        {
            // Re-engaging drops straight to the world's top band; walking back
            // down from the ceiling one step at a time would take dozens of
            // presses on a tall world.
            if (!up)
            {
                SetClipY(ceiling - step);
            }
            return;
        }
        float next = _clipY + (up ? step : -step);
        if (up && next >= ceiling)
        {
            SetClipOff();
            return;
        }
        SetClipY(next);
    }

    // The drafting plane follows the cutaway, but lands on the FLOOR of the band
    // the cut reveals, not on the course directly under it: with the cut at 4 you
    // are standing in the storey spanning 0..3, so the plane is y=0 — the top
    // face of that storey's floor course, y=-1, which is where a Floor drawn on
    // it is laid.
    // Keeping it on the band grid also keeps it shape-independent — a Voxel stamp
    // and a snapped Floor drop onto the same plane, which is the one the ground
    // sheet draws.
    //
    // A fine (Shift) step therefore only moves the drafting plane when it crosses
    // a band boundary. That's the intent: fine stepping is for seeing one course
    // more or less, not for drafting off the storey grid.
    private void SetClipY(float clipY)
    {
        _clipOff = false;
        _clipY = clipY;
        _buildY = SnapToPlateau(Mathf.FloorToInt(clipY) - 1);
    }

    // _buildY deliberately survives — turning the roof back on to look at it
    // shouldn't move where the next brush stroke lands.
    private void SetClipOff()
    {
        _clipOff = true;
    }

    // The stamp shapes (Voxel / Window / Door), applied at a single click or
    // along a free drag.
    //
    // Window / Door cut through the surface they're aimed at, so they use the
    // HIT cell's column for both Paint and Erase — unlike Voxel, they must not
    // follow baseTarget out to the air cell in front when painting, or filling
    // an opening back in would drop the block in mid-air beside the wall
    // instead of into the gap. Height still comes from airTarget's column: the
    // hit column is solid all the way down, so measuring the floor there would
    // just return the clicked cell.
    private void StampAt(EditorEdit edit, Vector3I baseTarget, Vector3I hitBlock, Vector3I airTarget, EEditorBrushOperation operation)
    {
        var cells = new List<Vector3I>();
        switch (_brushShape)
        {
            case EEditorBrushShape.Window:
            {
                int floorY = FindFloorY(airTarget) + windowFloorOffset;
                cells.Add(new Vector3I(hitBlock.X, floorY, hitBlock.Z));
                break;
            }
            case EEditorBrushShape.Door:
            {
                int floorY = FindFloorY(airTarget);
                for (int i = 0; i < doorHeight; i++)
                {
                    cells.Add(new Vector3I(hitBlock.X, floorY + i, hitBlock.Z));
                }
                break;
            }
            default:
                cells.Add(baseTarget);
                break;
        }
        PaintCells(edit, cells, operation);
        // Window / Door write at the column's floor, not at baseTarget, so the
        // drag's "already did this one" guard needs the target logged too.
        _lastPaintedBlocks.Add(baseTarget);
    }

    // Commits a Floor / Wall / Fill / Room drag.
    private void FillRegion(EditorEdit edit, Vector3I anchor, Vector3I current, EEditorBrushOperation operation)
    {
        BuildRegionCells(anchor, current, out Vector3I min, out Vector3I max);
        // Erasing a room means clearing the whole volume, so only a Room that's
        // building anything carves itself hollow.
        bool hollow = _brushShape == EEditorBrushShape.Room && operation != EEditorBrushOperation.Erase;
        var cells = new List<Vector3I>();
        var interiorCells = new List<Vector3I>();
        for (int x = min.X; x <= max.X; x++)
        {
            for (int y = min.Y; y <= max.Y; y++)
            {
                for (int z = min.Z; z <= max.Z; z++)
                {
                    // A Room is a shell: the bottom course is a solid floor slab,
                    // everything above it keeps only the perimeter walls.
                    bool interior = y > min.Y && x > min.X && x < max.X && z > min.Z && z < max.Z;
                    if (hollow && interior)
                    {
                        interiorCells.Add(new Vector3I(x, y, z));
                        continue;
                    }
                    cells.Add(new Vector3I(x, y, z));
                }
            }
        }
        PaintCells(edit, cells, operation);
        // The room's inside is cleared, not merely skipped, so dragging one into
        // a hillside (or over existing geometry) hollows out a space to stand in.
        if (hollow)
        {
            PaintCells(edit, interiorCells, EEditorBrushOperation.Erase);
        }
    }

    // Inclusive voxel bounds of a region drag. Both shapes sit at the anchor's
    // elevation — the drag never tilts them to follow terrain — so a wall built
    // across a slope stays a flat-topped plateau.
    private void BuildRegionCells(Vector3I anchor, Vector3I current, out Vector3I min, out Vector3I max)
    {
        if (_brushShape == EEditorBrushShape.Wall)
        {
            // The drag's longer horizontal axis picks the plane: run along X
            // (an XY slab) or along Z (a YZ slab), one cell thick either way.
            bool alongX = Math.Abs(current.X - anchor.X) >= Math.Abs(current.Z - anchor.Z);
            int lo = alongX ? Math.Min(anchor.X, current.X) : Math.Min(anchor.Z, current.Z);
            int hi = alongX ? Math.Max(anchor.X, current.X) : Math.Max(anchor.Z, current.Z);
            min = alongX ? new Vector3I(lo, anchor.Y, anchor.Z) : new Vector3I(anchor.X, anchor.Y, lo);
            max = alongX
                ? new Vector3I(hi, anchor.Y + wallHeight - 1, anchor.Z)
                : new Vector3I(anchor.X, anchor.Y + wallHeight - 1, hi);
            return;
        }

        // Floor, Fill and Room share one XZ footprint; only the extrusion differs.
        // The anchor is the first AIR course of a storey, and the storey's floor
        // is the course under it (SubscenePlacement.SeatOverFloor — the painter
        // and worldgen seat a scene's y=0 on the air over the ground). So a Floor
        // and a Room's slab are laid one course BELOW the anchor, the ceiling
        // course of the band underneath, and walls and fills start on the anchor.
        // Sitting the slab ON the anchor would leave the top course of the walls
        // in the next band up, where the cutaway lops it off.
        bool laysFloor = _brushShape == EEditorBrushShape.Room || _brushShape == EEditorBrushShape.Floor;
        int baseY = laysFloor ? anchor.Y - 1 : anchor.Y;
        int height = _brushShape switch
        {
            EEditorBrushShape.Fill => fillHeight,
            EEditorBrushShape.Room => wallHeight + 1,
            _ => 1,
        };
        min = new Vector3I(Math.Min(anchor.X, current.X), baseY, Math.Min(anchor.Z, current.Z));
        max = new Vector3I(Math.Max(anchor.X, current.X), baseY + height - 1, Math.Max(anchor.Z, current.Z));
    }

    // ----- Roofs -----------------------------------------------------------

    private RoofStyleData CurrentRoofStyle =>
        _roofStyleIndex >= 0 && _roofStyleIndex < _roofStyles.Count ? _roofStyles[_roofStyleIndex] : null;

    // Inclusive cell bounds of a roof drag, as a continuous footprint. A cell
    // covers [x, x+1), so a one-cell drag is a 1m roof and `center` lands on the
    // cell's middle rather than its corner. Y is the anchor's, i.e. the eave.
    private static void BuildRoofFootprint(Vector3I anchor, Vector3I current, out Vector3 center, out float sizeX, out float sizeZ)
    {
        int minX = Math.Min(anchor.X, current.X);
        int maxX = Math.Max(anchor.X, current.X);
        int minZ = Math.Min(anchor.Z, current.Z);
        int maxZ = Math.Max(anchor.Z, current.Z);
        sizeX = maxX - minX + 1;
        sizeZ = maxZ - minZ + 1;
        center = new Vector3(minX + sizeX * 0.5f, anchor.Y, minZ + sizeZ * 0.5f);
    }

    // Picks the roof under the cursor as the retune target and pushes the panel
    // onto it. It STAYS the target, so every later panel change re-pushes on its
    // own — retuning a pitch is a slider drag, not a click per value.
    private void SelectRoofForEdit(Vector2 screenPos)
    {
        Node3D picked = PickEntityAt(screenPos, out _);
        _editingRoof = null;
        if (picked == null || !TryFindEntityState(picked, out EntitySimState state, out _)
            || state is not RoofSimState)
        {
            return;
        }
        _editingRoof = _entities.OwnerOf(state);
        PushRoofSettings();
    }

    // Retunes the latched roof to the panel's seam / form / slope / brokenness.
    // Called for every roof-panel change and no-ops unless a roof is being
    // edited, so no handler has to know whether one is.
    //
    // The placement gets a NEW entry rather than having its old one written
    // into: undo restores the reference, and the preview respawns on the change.
    private void PushRoofSettings()
    {
        if (!EditingRoofIsLive() || _editingRoof.Entry is not RoofSpawnEntry roof)
        {
            return;
        }
        // Nothing to do when the panel already matches — a re-pressed toggle
        // would otherwise cost an undo slot and a respawn for no change.
        if (roof.seamAxis == _roofSeamAxis && roof.form == _roofForm
            && Mathf.IsEqualApprox(roof.slopeDegrees, _roofSlopeDegrees)
            && Mathf.IsEqualApprox(roof.broken, _roofBroken))
        {
            return;
        }
        EditorEdit edit = _history.Begin("Edit Roof");
        edit?.TouchScenePlacements(_entities);
        var retuned = (RoofSpawnEntry)roof.Fork();
        retuned.seamAxis = _roofSeamAxis;
        retuned.form = _roofForm;
        retuned.slopeDegrees = _roofSlopeDegrees;
        retuned.broken = _roofBroken;
        _editingRoof.custom = retuned;
        SyncEntities(edit);
        _history.Commit();
    }

    // Whether a roof is still under the panel's control. A delete or an undo can
    // take its placement out of the scene, so the target is dropped the moment
    // it is.
    private bool EditingRoofIsLive()
    {
        if (_editingRoof != null && !_entities.Contains(_editingRoof))
        {
            _editingRoof = null;
        }
        return _editingRoof != null;
    }

    // Commits a roof footprint drag as a placement, like every other entity.
    private void PlaceRoof(EditorEdit edit, Vector3I anchor, Vector3I current)
    {
        RoofStyleData style = CurrentRoofStyle;
        if (style == null)
        {
            GD.PushWarning("WorldEditor: no roof style selected (is the brush palette's roofLibrary wired?); nothing placed.");
            return;
        }
        BuildRoofFootprint(anchor, current, out Vector3 center, out float sizeX, out float sizeZ);
        // A roof is its own entry, authored whole here: no palette file offers
        // one, since its footprint and pitch are the whole of what it is.
        var entry = new RoofSpawnEntry
        {
            style = style,
            sizeX = sizeX,
            sizeZ = sizeZ,
            seamAxis = _roofSeamAxis,
            form = _roofForm,
            slopeDegrees = _roofSlopeDegrees,
            broken = _roofBroken,
        };
        edit?.TouchScenePlacements(_entities);
        _entities.Add(new SceneEntityPlacement { custom = entry, position = center, seed = (int)GD.Randi() });
        SyncEntities(edit);
    }

    // Rebuilds sun occlusion over the region a roof edit covers and relights it,
    // so a roof shades the volumetrics as soon as it is placed instead of only
    // after a reload. `region` must span the footprint BOTH before and after the
    // edit — a delete or a move leaves columns that still need re-propagating
    // even though nothing covers them now.
    //
    // Every pass here is regional. Doing this world-wide was affordable when
    // only roof placement paid for it, but undo runs it too, so a one-voxel
    // brush undo was costing a full relight plus a full enclosure flood — and
    // the world-wide re-derive silently overwrote authored enclosure everywhere.
    private void RefreshRoofSunOcclusion(VoxelBox region)
    {
        if (region.IsEmpty)
        {
            return;
        }
        // The stamp is add-only with no way to subtract one roof, so the region
        // is cleared and rebuilt; sunlight is then recomputed rather than
        // propagated incrementally, because the incremental path keys off VOXEL
        // changes and marking a column opaque changes no voxel.
        FoliageStamper.RestampRegion(_worldState, region);
        LightEngine.RelightRegion(_worldState, region);
        // Block light reads the same cover (LightEngine.IsOpenForLight), and a
        // roof edit changes no voxel, so nothing else would re-derive the
        // torches under it.
        LightEngine.RefloodSourcesIn(_worldState, region);
        // Roofs are cover, so placing or breaking one changes enclosure —
        // re-derive rather than leaving the ambience on the pre-edit bake.
        EnvTagGen.ComputeEnvTagGrid(_worldState, InteriornessGen.ComputeRegion(_worldState, region));
        // Re-mesh as well as relight: terrain multiplies the live sun by a
        // per-vertex openness term baked into the mesh, and openness reads
        // SunOpaque cover, which is what a roof is.
        _world.RemeshRegion(region);
        _world.FlushLighting();
    }

    // First empty cell above the ground in a column, searched downward from
    // `from`. Falls back to the starting cell when the column has no floor
    // within reach, so a brush over open air still writes somewhere sensible.
    private int FindFloorY(Vector3I from)
    {
        for (int dy = 0; dy <= floorSearchDepth; dy++)
        {
            int y = from.Y - dy;
            if (Blocks.IsSolid(_worldState.GetBlockWorld(from.X, y, from.Z)))
            {
                return y + 1;
            }
        }
        return from.Y;
    }

    // Auto's value is never read — PaintCells routes it to the overload that
    // resolves the material's own default instead.
    private static SharpAxes ShapeFor(EEditorVoxelEdges edges)
    {
        return edges switch
        {
            EEditorVoxelEdges.Blocky => SharpAxes.All,
            EEditorVoxelEdges.Stepped => SharpAxes.Y,
            EEditorVoxelEdges.Smooth => SharpAxes.None,
            _ => SharpAxes.None,
        };
    }

    // Writes one brush's worth of cells and rebuilds. Cells at or above the clip
    // plane are dropped rather than aborting the brush — a tall shape whose top
    // pokes through the cutaway still lays down the part you can see.
    private void PaintCells(EditorEdit edit, List<Vector3I> cells, EEditorBrushOperation operation)
    {
        int clipFloor = _clipOff ? int.MaxValue : Mathf.FloorToInt(_clipY);
        bool erasing = operation == EEditorBrushOperation.Erase;
        VoxelBrush brush = _voxelBrushes[_voxelTypeIndex];
        int type = erasing ? Blocks.AirId : brush.BlockId;
        // Air has no edges to shape, and Auto defers to the shape-less overload,
        // which keeps whatever a repainted cell already carried.
        bool explicitShape = !erasing && _voxelEdges != EEditorVoxelEdges.Auto;
        SharpAxes shape = ShapeFor(_voxelEdges);
        var changed = new List<Vector3I>();

        foreach (Vector3I target in cells)
        {
            if (target.Y >= clipFloor)
            {
                continue;
            }
            edit?.TouchVoxel(target);
            if (explicitShape)
            {
                _worldState.SetBlockWorld(target.X, target.Y, target.Z, type, shape);
            }
            else
            {
                _worldState.SetBlockWorld(target.X, target.Y, target.Z, type);
            }
            changed.Add(target);
            _lastPaintedBlocks.Add(target);
        }

        if (changed.Count > 0)
        {
            var refresh = new EditorRefresh();
            refresh.AddVoxels(changed);
            refresh.Apply(_world);
        }
    }

    // Returns the placement a place-click made so the caller can keep aiming it
    // while the button is held; null for a delete, a miss, or a brush that
    // writes no entity of its own.
    private SceneEntityPlacement HandleEntityClick(EditorEdit edit, Vector2 screenPos, bool delete)
    {
        // Deleting picks the entity under the cursor directly. Placing still
        // goes through the terrain raycast — it needs a surface, not an entity.
        if (delete)
        {
            Node3D picked = PickEntityAt(screenPos, out _);
            if (picked != null)
            {
                DeletePickedEntity(edit, picked);
            }
            return null;
        }

        var result = Raycast(screenPos);
        if (result.Count == 0)
        {
            return null;
        }

        // The hit is already on the terrain's visible surface (the collider is
        // the meshed surface, smoothing included), and entity scenes anchor at
        // their base — so the raw hit IS the anchor. Don't offset along the
        // normal the way the voxel path does; that lifts props off the ground.
        var hitPos = (Vector3)result["position"];
        Vector3 seat = TryApertureSeat(hitPos, (Vector3)result["normal"], out Vector3 apertureSeat)
            ? apertureSeat
            : SnapPosition(hitPos);
        return PlaceEntity(edit, seat);
    }

    // An aperture prop (a window frame) IS the hole, so it seats in the wall cell
    // it was clicked onto rather than on the face of it — both because that's
    // where a window belongs, and because the cell it carves is derived from
    // where it stands (PropSimState.ResolveStamp). Centred horizontally, sitting
    // on the cell's floor; grid snap is skipped because the cell IS the snap.
    private bool TryApertureSeat(Vector3 hitPos, Vector3 hitNormal, out Vector3 seat)
    {
        seat = default;
        if (_entityTypeIndex < 0 || _entityTypeIndex >= _entityBrushes.Count)
        {
            return false;
        }
        EntityBrush brush = _entityBrushes[_entityTypeIndex];
        PackedScene scene = (brush.Entry as PropSpawnEntry)?.scene;
        if (scene == null || PropInstance.GetApertureHeight(scene) <= 0)
        {
            return false;
        }
        const float CELL_MIDPOINT = 0.5f;
        Vector3I cell = HitBlockOf(hitPos, hitNormal);
        seat = new Vector3(cell.X + CELL_MIDPOINT, cell.Y, cell.Z + CELL_MIDPOINT);
        return true;
    }

    // ----- Entity snapping -------------------------------------------------

    // All three axes: on an interior floor the height snap is a no-op (floors
    // sit at whole metres) and out on terrain it keeps a row of props level
    // with each other rather than each riding its own bump.
    private Vector3 SnapPosition(Vector3 position)
    {
        return _snapToGrid && entityGridSnap > 0f
            ? position.Snapped(Vector3.One * entityGridSnap)
            : position;
    }

    // A drag delta snapped about where it started, so `origin` lands exactly on
    // the grid however far off it began.
    private float SnapDelta(float origin, float delta)
    {
        return _snapToGrid && entityGridSnap > 0f
            ? Mathf.Snapped(origin + delta, entityGridSnap) - origin
            : delta;
    }

    private float SnapRotation(float radians)
    {
        return _snapRotation && entityRotationSnapDegrees > 0f
            ? Mathf.Snapped(radians, Mathf.DegToRad(entityRotationSnapDegrees))
            : radians;
    }

    // Same idea as SnapDelta, referenced off the first selected entity's own
    // facing: a lone selection lands exactly on an increment, and a group turns
    // by one common angle so its internal arrangement survives.
    private float SnapRotationDelta(float rotation)
    {
        if (_gizmoDragStart.Count == 0)
        {
            return rotation;
        }
        float anchor = _gizmoDragStart[0].RotationY;
        return SnapRotation(anchor + rotation) - anchor;
    }

    // Motion while the placing button is still held turns the entity to face the
    // cursor. Under the deadzone the direction from the drop point is noise, so
    // the facing it was placed with stands.
    private void UpdatePlaceAim(Vector2 screenPos)
    {
        Vector3 rayOrigin = camera.ProjectRayOrigin(screenPos);
        Vector3 rayDir = camera.ProjectRayNormal(screenPos);
        Vector3 anchor = _placingEntity.position;
        if (!EditorGizmo.RayPlaneY(rayOrigin, rayDir, anchor.Y, out Vector3 planeHit))
        {
            return;
        }
        var offset = new Vector2(planeHit.X - anchor.X, planeHit.Z - anchor.Z);
        if (offset.Length() < placeAimDeadzone)
        {
            return;
        }
        // Atan2(x, z) is the project's yaw convention, so the entity's front
        // ends up pointing at the cursor.
        float yaw = SnapRotation(Mathf.Atan2(offset.X, offset.Y));
        float turn = yaw - _placingEntity.rotationY;
        _placingEntity.rotationY = yaw;
        // The preview follows live; the release respawns it from the placement.
        foreach (EntitySimState state in _entities.StatesOf(_placingEntity))
        {
            state.WorldPosition = anchor + (state.WorldPosition - anchor).Rotated(Vector3.Up, turn);
            state.RotationY += turn;
            Node3D node = state.RuntimeNode;
            if (node != null && IsInstanceValid(node))
            {
                state.SeatTransform(node);
            }
        }
    }

    // Nearest loaded entity whose visual bounds the cursor ray enters.
    //
    // Props carry no collider the physics raycast could find — trees and grass
    // are visual-only, so Raycast's Solid|Water mask passes straight through
    // them into the terrain behind, and deleting used to search around that
    // unrelated point. Rather than bolt an Area3D onto every prop scene (and
    // spend a physics layer on it), pick with a CPU ray/AABB test over the
    // loaded set: the entity count in view is small and this needs no authoring.
    private Node3D PickEntityAt(Vector2 screenPos, out Aabb pickedBounds)
    {
        Vector3 rayOrigin = camera.ProjectRayOrigin(screenPos);
        Vector3 rayDir = camera.ProjectRayNormal(screenPos);
        Node3D best = null;
        pickedBounds = default;
        float bestDistance = float.MaxValue;

        foreach (List<Node3D> entities in _world.ActiveEntities.Values)
        {
            foreach (Node3D entity in entities)
            {
                // CullProps hides everything above the clip plane; picking what
                // you can't see would delete things off-screen. Roofs are exempt
                // from that hide (they clip in-shader so their shadow survives),
                // so they need the elevation test applied directly or a cut-away
                // roof stays clickable.
                if (!IsInstanceValid(entity) || !entity.Visible
                    || entity.GlobalPosition.Y >= camera.Clip)
                {
                    continue;
                }
                Aabb bounds = WorldBoundsOf(entity);
                if (RayHitsAabb(rayOrigin, rayDir, bounds, out float distance) && distance < bestDistance)
                {
                    bestDistance = distance;
                    pickedBounds = bounds;
                    best = entity;
                }
            }
        }
        return best;
    }

    // Deletes the placement behind a picked node. Every spawned entity's state
    // carries a RuntimeNode back-reference, so match on that rather than
    // re-searching by position — proximity picks whatever happens to sit
    // nearest, which is the wrong one wherever entities overlap.
    private void DeletePickedEntity(EditorEdit edit, Node3D picked)
    {
        if (!TryFindEntityState(picked, out EntitySimState state, out _))
        {
            GD.PushWarning($"WorldEditor: picked entity '{picked.Name}' has no sim state filed near {Sim.WorldToChunkCoord(picked.GlobalPosition)}; nothing deleted.");
            return;
        }
        SceneEntityPlacement placement = _entities.OwnerOf(state);
        if (placement == null)
        {
            GD.PushWarning($"WorldEditor: picked entity '{picked.Name}' belongs to no placement; nothing deleted.");
            return;
        }
        edit?.TouchScenePlacements(_entities);
        _entities.Remove(placement);
        SyncEntities(edit);
    }

    // ----- Entity selection ------------------------------------------------

    // A plain click selects just what's under the cursor (and clears the group
    // when that's nothing); Shift adds it if it wasn't in the group and removes
    // it if it was. Shift on empty space leaves the group alone — dropping it
    // there would make a near-miss while building up a selection destructive.
    private void HandleSelectClick(Vector2 screenPos, bool shift)
    {
        Node3D picked = PickEntityAt(screenPos, out _);
        SceneEntityPlacement placement = picked != null && TryFindEntityState(picked, out EntitySimState state, out _)
            ? _entities.OwnerOf(state)
            : null;
        if (placement == null)
        {
            if (!shift)
            {
                _selection.Clear();
            }
            return;
        }
        if (shift)
        {
            _selection.Toggle(placement);
        }
        else
        {
            _selection.SetSingle(placement);
        }
    }

    // Ctrl+D. Copies the selection in place and hands the selection to the
    // copies, so the gizmo drag that usually follows moves the new entities and
    // leaves the originals where they were.
    private void DuplicateSelection()
    {
        if (_selection.IsEmpty)
        {
            return;
        }
        EditorEdit edit = _history.Begin(_selection.Count > 1 ? $"Duplicate {_selection.Count} Entities" : "Duplicate Entity");
        edit?.TouchScenePlacements(_entities);
        // Same entry and same roll; the copy gets an id of its own at the next
        // save.
        var copies = new List<SceneEntityPlacement>();
        foreach (SceneEntityPlacement placement in _selection.Placements)
        {
            SceneEntityPlacement copy = placement.CopyWithoutId();
            _entities.Add(copy);
            copies.Add(copy);
        }
        SyncEntities(edit);
        _selection.SetMany(copies);
        _history.Commit();
    }

    private void DeleteSelection()
    {
        EditorEdit edit = _history.Begin(_selection.Count > 1 ? $"Delete {_selection.Count} Entities" : "Delete Entity");
        edit?.TouchScenePlacements(_entities);
        foreach (SceneEntityPlacement placement in _selection.Placements)
        {
            _entities.Remove(placement);
        }
        SyncEntities(edit);
        _selection.Clear();
        _history.Commit();
    }

    // ----- Gizmo drag ------------------------------------------------------

    // True when the press landed on a handle and a transform drag is now open.
    private bool TryBeginGizmoDrag(Vector2 screenPos)
    {
        if (_selection.IsEmpty || gizmo == null)
        {
            return false;
        }
        Vector3 pivot = _selection.Pivot;
        Vector3 rayOrigin = camera.ProjectRayOrigin(screenPos);
        Vector3 rayDir = camera.ProjectRayNormal(screenPos);
        EGizmoHandle handle = gizmo.Pick(pivot, rayOrigin, rayDir);
        if (handle == EGizmoHandle.None)
        {
            return false;
        }

        _gizmoDrag = handle;
        _gizmoDragPivot = pivot;
        _gizmoDragStart.Clear();
        // One edit for the whole drag, opened here and committed on release.
        EditorEdit edit = _history.Begin(handle == EGizmoHandle.Rotate ? "Rotate Entities" : "Move Entities");
        edit?.TouchScenePlacements(_entities);
        foreach (SceneEntityPlacement placement in _selection.Placements)
        {
            _gizmoDragStart.Add(new SelectedTransform(placement));
        }
        foreach (SceneEntityPlacement placement in _selection.Placements)
        {
            foreach (EntitySimState state in _entities.StatesOf(placement))
            {
                _gizmoDragStart.Add(new SelectedTransform(state));
            }
        }

        EditorGizmo.RayPlaneY(rayOrigin, rayDir, pivot.Y, out _gizmoDragStartPlaneHit);
        gizmo.TryVerticalY(pivot, rayOrigin, rayDir, out _gizmoDragStartY);
        gizmo.TryRotateAngle(pivot, rayOrigin, rayDir, out _gizmoDragStartAngle);
        return true;
    }

    // Re-derives every selected transform from the one captured at press time,
    // so the drag can't accumulate rounding drift and returning the cursor to
    // where it started restores the original transforms exactly.
    private void UpdateGizmoDrag(Vector2 screenPos)
    {
        Vector3 rayOrigin = camera.ProjectRayOrigin(screenPos);
        Vector3 rayDir = camera.ProjectRayNormal(screenPos);
        Vector3 translation = Vector3.Zero;
        float rotation = 0f;

        switch (_gizmoDrag)
        {
            case EGizmoHandle.Ground:
                if (!EditorGizmo.RayPlaneY(rayOrigin, rayDir, _gizmoDragPivot.Y, out Vector3 planeHit))
                {
                    return;
                }
                translation = planeHit - _gizmoDragStartPlaneHit;
                // Snapped about the pivot — a lone entity (whose pivot is its
                // own position) lands on the grid, and a group moves by one
                // common delta so its internal arrangement survives.
                translation = new Vector3(
                    SnapDelta(_gizmoDragPivot.X, translation.X),
                    0f,
                    SnapDelta(_gizmoDragPivot.Z, translation.Z));
                break;
            case EGizmoHandle.Vertical:
                if (!gizmo.TryVerticalY(_gizmoDragPivot, rayOrigin, rayDir, out float y))
                {
                    return;
                }
                translation = new Vector3(0f, SnapDelta(_gizmoDragPivot.Y, y - _gizmoDragStartY), 0f);
                break;
            case EGizmoHandle.Rotate:
                if (!gizmo.TryRotateAngle(_gizmoDragPivot, rayOrigin, rayDir, out float angle))
                {
                    return;
                }
                rotation = SnapRotationDelta(Mathf.AngleDifference(_gizmoDragStartAngle, angle));
                break;
            default:
                return;
        }

        foreach (SelectedTransform start in _gizmoDragStart)
        {
            // Rotation orbits each entity about the pivot as well as turning it,
            // so a table and its chairs swing round together rather than each
            // spinning where it stands. For a single entity the orbit is a no-op.
            Vector3 position = start.Position;
            if (rotation != 0f)
            {
                position = _gizmoDragPivot + (position - _gizmoDragPivot).Rotated(Vector3.Up, rotation);
            }
            if (start.Placement != null)
            {
                start.Placement.position = position + translation;
                start.Placement.rotationY = start.RotationY + rotation;
                continue;
            }
            start.State.WorldPosition = position + translation;
            start.State.RotationY = start.RotationY + rotation;
            // Move the live node directly rather than respawning every frame —
            // the release respawns the moved placements once.
            Node3D node = start.State.RuntimeNode;
            if (node != null && IsInstanceValid(node))
            {
                start.State.SeatTransform(node);
            }
        }
    }

    // Respawns the moved placements from where they now stand, which is also
    // what re-files a state that crossed a chunk boundary.
    private void CommitGizmoDrag()
    {
        _gizmoDrag = EGizmoHandle.None;
        _gizmoDragStart.Clear();
        SyncEntities(_history.Current);
    }

    // Abandons a drag without committing it — used when the mode changes out
    // from under it. The transforms already written stay; the open edit is the
    // history's business.
    private void CancelGizmoDrag()
    {
        _gizmoDrag = EGizmoHandle.None;
        _gizmoDragStart.Clear();
        _hotHandle = EGizmoHandle.None;
    }

    // The sim state behind a picked node, and the chunk bucket holding it. Every
    // spawned entity's state carries a RuntimeNode back-reference, so match on
    // that rather than re-searching by position — proximity picks whatever state
    // happens to sit nearest, which is the wrong one wherever entities overlap
    // and finds nothing at all if a node sits even slightly off its authored
    // position. The 3x3x3 sweep covers a state filed in a neighbouring bucket.
    private bool TryFindEntityState(Node3D picked, out EntitySimState found, out Vector3I bucket)
    {
        found = null;
        bucket = default;
        if (picked == null)
        {
            return false;
        }
        Vector3I centerChunk = Sim.WorldToChunkCoord(picked.GlobalPosition);
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    Vector3I coord = centerChunk + new Vector3I(dx, dy, dz);
                    List<EntitySimState> states = _worldState.GetEntities(coord);
                    if (states == null)
                    {
                        continue;
                    }
                    foreach (EntitySimState state in states)
                    {
                        if (state.RuntimeNode == picked)
                        {
                            found = state;
                            bucket = coord;
                            return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    // World-space bounds of an entity's visuals, expanded to at least
    // minimumPickExtents so a flat or mesh-less entity is still clickable.
    private Aabb WorldBoundsOf(Node3D entity)
    {
        Aabb bounds = VisualBounds.Of(entity) ?? new Aabb(entity.GlobalPosition, Vector3.Zero);
        Vector3 grow = new Vector3(
            Mathf.Max(0f, minimumPickExtents.X - bounds.Size.X * 0.5f),
            Mathf.Max(0f, minimumPickExtents.Y - bounds.Size.Y * 0.5f),
            Mathf.Max(0f, minimumPickExtents.Z - bounds.Size.Z * 0.5f));
        return new Aabb(bounds.Position - grow, bounds.Size + grow * 2f);
    }

    // Slab test. `distance` is where the ray enters the box, so callers can take
    // the nearest of several overlapping hits.
    private static bool RayHitsAabb(Vector3 rayOrigin, Vector3 rayDir, Aabb box, out float distance)
    {
        distance = 0f;
        Vector3 min = box.Position;
        Vector3 max = box.End;
        float tMin = 0f;
        float tMax = float.MaxValue;
        const float PARALLEL_EPSILON = 1e-6f;

        for (int axis = 0; axis < 3; axis++)
        {
            float direction = rayDir[axis];
            float origin = rayOrigin[axis];
            if (Mathf.Abs(direction) < PARALLEL_EPSILON)
            {
                // Parallel to this slab: a miss unless the ray already lies in it.
                if (origin < min[axis] || origin > max[axis])
                {
                    return false;
                }
                continue;
            }
            float inverse = 1f / direction;
            float near = (min[axis] - origin) * inverse;
            float far = (max[axis] - origin) * inverse;
            if (near > far)
            {
                (near, far) = (far, near);
            }
            tMin = Mathf.Max(tMin, near);
            tMax = Mathf.Min(tMax, far);
            if (tMin > tMax)
            {
                return false;
            }
        }
        distance = tMin;
        return true;
    }

    // The placement that was made, or null when the brush wrote no entity of its
    // own (the player spawn, an unconfigured palette slot, a refused spot).
    //
    // Placed through the SAME call the painter's bake and every worldgen pass
    // make, so a chest placed here and one rolled by a spawn list differ in
    // position and nothing else. Rolled on a fresh seed the placement keeps:
    // every stamp of the scene rolls the same way, so what the author sees here
    // is what a stamp places.
    private SceneEntityPlacement PlaceEntity(EditorEdit edit, Vector3 position)
    {
        if (_entityTypeIndex < 0 || _entityTypeIndex >= _entityBrushes.Count)
        {
            return null;
        }
        EntityBrush brush = _entityBrushes[_entityTypeIndex];

        if (brush.IsPlayerSpawn)
        {
            edit?.TouchSpawn();
            _worldState.Spawn = position;
            GD.Print($"Player spawn set to {position}");
            return null;
        }

        SpawnEntryData entry = brush.Resolve();
        if (entry == null)
        {
            return null;
        }
        // The brush's variant is a fork; the palette entry stays the source, so
        // the placement still tracks that file.
        var placement = new SceneEntityPlacement
        {
            source = brush.Entry,
            custom = ReferenceEquals(entry, brush.Entry) ? null : entry,
            position = position,
            seed = (int)GD.Randi(),
        };
        edit?.TouchScenePlacements(_entities);
        _entities.Add(placement);
        SyncEntities(edit);
        if (_entities.StatesOf(placement).Count == 0)
        {
            // Refused (the document warned); a placement that places nothing
            // would only be an invisible entry in the saved scene.
            _entities.Remove(placement);
            SyncEntities(edit);
            return null;
        }
        return placement;
    }

    // Brings the preview in line with the placements after an edit to them:
    // frees the nodes of what was despawned, stamps the voxels the new states
    // own, respawns their chunks, and re-covers the sun under any roof that
    // came or went. `edit` takes the entity-owned voxels into the undo step;
    // null during an undo, which restores those voxels itself.
    private void SyncEntities(EditorEdit edit)
    {
        SceneEntityDocument.Changes changes = _entities.Sync(EditorSpawnContext());
        VoxelBox roofRegion = VoxelBox.Empty;
        foreach (EntitySimState state in changes.Removed)
        {
            if (state is RoofSimState roof)
            {
                roofRegion = roofRegion.Union(RoofSunStamper.FootprintBox(roof));
            }
            // The state is already out of its bucket, so the chunk reload below
            // would not find this node to free.
            Node3D node = state.RuntimeNode;
            if (node != null && IsInstanceValid(node))
            {
                _world.RemoveEntity(node);
                node.QueueFree();
            }
        }
        UndressRemovedBombWalls(edit, changes.Removed);
        foreach (EntitySimState state in changes.Added)
        {
            StampEntityVoxels(edit, state);
            if (state is RoofSimState roof)
            {
                roofRegion = roofRegion.Union(RoofSunStamper.FootprintBox(roof));
            }
        }
        // Through the streaming path rather than instantiating here: only it
        // files a node in Sim.ActiveEntities and sets the state's RuntimeNode,
        // which picking, culling and eviction all read.
        var refresh = new EditorRefresh();
        foreach (Vector3I chunk in changes.Chunks)
        {
            refresh.AddEntityChunk(chunk);
        }
        refresh.Apply(_world);
        RefreshRoofSunOcclusion(roofRegion);
    }

    // A despawned bomb wall leaves its crack on the rock — the stamp only ever
    // ADDS dressing — and the scene saves voxels, so a wall deleted, moved,
    // retuned or undone would otherwise ship a fake crack on rock that never
    // breaks. Clears it from every old cell no current wall still covers (the
    // respawned walls re-stamp theirs straight after), touching first so undo
    // puts it back. Only where the crack is still what the cell wears; an
    // overlay the stamp replaced when it dressed the cell is not restored.
    private void UndressRemovedBombWalls(EditorEdit edit, List<EntitySimState> removed)
    {
        HashSet<Vector3I> covered = null;
        var undressed = new List<Vector3I>();
        foreach (EntitySimState state in removed)
        {
            if (state is not BombWallSimState wall || wall.CrackSurface == null)
            {
                continue;
            }
            int crack = wall.CrackSurface.atlasBaseIndex;
            if (crack == ChunkState.OVERLAY_NONE)
            {
                continue;
            }
            if (covered == null)
            {
                covered = new HashSet<Vector3I>();
                foreach (SceneEntityPlacement placement in _entities.Placements)
                {
                    covered.UnionWith(BombWallCellsOf(placement));
                }
            }
            foreach (Vector3I cell in wall.Cells)
            {
                if (covered.Contains(cell) || !_worldState.IsInBounds(cell.X, cell.Y, cell.Z)
                    || _worldState.GetOverlayIdWorld(cell.X, cell.Y, cell.Z) != crack)
                {
                    continue;
                }
                edit?.TouchVoxel(cell);
                _worldState.SetOverlayIdWorld(cell.X, cell.Y, cell.Z, ChunkState.OVERLAY_NONE);
                _worldState.SetOverlayFacesWorld(cell.X, cell.Y, cell.Z, (int)EVoxelFace.None);
                undressed.Add(cell);
            }
        }
        if (undressed.Count > 0)
        {
            var refresh = new EditorRefresh();
            refresh.AddVoxels(undressed);
            refresh.Apply(_world);
        }
    }

    // ----- Bomb walls ------------------------------------------------------
    //
    // A bomb wall is a placement whose fork holds the cells that give way
    // (BombWallSpawnEntry.cells, in the placement's frame). The tool edits that
    // list and syncs, so the preview respawns and re-dresses its rock exactly as
    // any retune does; nothing here writes a state.

    // The palette's bomb-wall entry — what a new wall's placement sources: the
    // entity palette's selected brush when it is one, else the first found.
    private BombWallSpawnEntry BombWallPaletteEntry()
    {
        if (_entityTypeIndex >= 0 && _entityTypeIndex < _entityBrushes.Count
            && _entityBrushes[_entityTypeIndex].Entry is BombWallSpawnEntry selected
            && !_entityBrushes[_entityTypeIndex].HasVariant)
        {
            return selected;
        }
        foreach (EntityBrush brush in _entityBrushes)
        {
            if (brush.Entry is BombWallSpawnEntry entry && !brush.HasVariant)
            {
                return entry;
            }
        }
        return null;
    }

    private static Vector3I[] BombWallCellsOf(SceneEntityPlacement placement)
    {
        return placement?.Entry is BombWallSpawnEntry entry
            ? entry.WorldCells(placement.position, placement.rotationY)
            : Array.Empty<Vector3I>();
    }

    // The wall whose cells include `cell`, or null.
    private SceneEntityPlacement BombWallAt(Vector3I cell)
    {
        foreach (SceneEntityPlacement placement in _entities.Placements)
        {
            if (placement.Entry is BombWallSpawnEntry && Array.IndexOf(BombWallCellsOf(placement), cell) >= 0)
            {
                return placement;
            }
        }
        return null;
    }

    private void StartNewBombWall()
    {
        _currentBombWall = null;
        editorHud.ShowToast("Next click on rock starts a new bomb wall", success: true);
    }

    // The solid cell under the cursor and the direction into the rock from the
    // face that was hit. False over air, water or the drafting plane.
    private bool TryPickBombWallCell(Vector2 screenPos, out Vector3I cell, out Vector3I inward)
    {
        inward = Vector3I.Down;
        if (!ComputeVoxelTarget(screenPos, overwriteHitBlock: true, out cell, out _, out Vector3I airTarget))
        {
            return false;
        }
        if (!Blocks.IsSolid(_worldState.GetBlockWorld(cell.X, cell.Y, cell.Z)))
        {
            return false;
        }
        Vector3I step = cell - airTarget;
        if (Mathf.Abs(step.X) + Mathf.Abs(step.Y) + Mathf.Abs(step.Z) == 1)
        {
            inward = step;
        }
        return true;
    }

    // What one dab at `hit` covers: the cell and up to Depth-1 behind it. Adding
    // stops at the first cell that isn't rock — a wall can't be made of air —
    // and erasing takes the same run back out.
    private List<Vector3I> BombWallDabCells(Vector3I hit, Vector3I inward, bool erase)
    {
        var cells = new List<Vector3I>();
        int depth = Mathf.Max(1, _bombWallDepth);
        for (int i = 0; i < depth; i++)
        {
            Vector3I cell = hit + inward * i;
            if (!erase && !Blocks.IsSolid(_worldState.GetBlockWorld(cell.X, cell.Y, cell.Z)))
            {
                break;
            }
            cells.Add(cell);
        }
        return cells;
    }

    // A press: a cell of another wall makes that wall current (and edits
    // nothing); anything else opens the stroke's one undo step and dabs.
    private void BeginBombWallStroke(Vector2 screenPos, bool erase)
    {
        if (!TryPickBombWallCell(screenPos, out Vector3I hit, out Vector3I inward))
        {
            return;
        }
        SceneEntityPlacement owner = BombWallAt(hit);
        if (owner != null && owner != _currentBombWall)
        {
            _currentBombWall = owner;
            editorHud.ShowToast($"Editing bomb wall ({BombWallCellsOf(owner).Length} cells)", success: true);
            return;
        }
        if (erase && _currentBombWall == null)
        {
            return;
        }
        _bombWallStroke = true;
        _bombWallErasing = erase;
        _lastBombWallHit = hit;
        EditBombWall(_history.Begin(erase ? "Erase Bomb Wall Cells" : "Paint Bomb Wall"),
            BombWallDabCells(hit, inward, erase), erase);
    }

    private void ContinueBombWallStroke(Vector2 screenPos)
    {
        if (!TryPickBombWallCell(screenPos, out Vector3I hit, out Vector3I inward) || hit == _lastBombWallHit)
        {
            return;
        }
        _lastBombWallHit = hit;
        EditBombWall(_history.Current, BombWallDabCells(hit, inward, _bombWallErasing), _bombWallErasing);
    }

    // Adds `cells` to the current wall (starting one when there is none), or
    // takes them out of it. Cells another wall already owns are left to it.
    private void EditBombWall(EditorEdit edit, List<Vector3I> cells, bool erase)
    {
        SceneEntityPlacement wall = _currentBombWall;
        var ordered = new List<Vector3I>(BombWallCellsOf(wall));
        var members = new HashSet<Vector3I>(ordered);
        bool changed = false;
        foreach (Vector3I cell in cells)
        {
            if (erase)
            {
                if (members.Remove(cell))
                {
                    ordered.Remove(cell);
                    changed = true;
                }
            }
            else if (!members.Contains(cell))
            {
                SceneEntityPlacement owner = BombWallAt(cell);
                if (owner == null || owner == wall)
                {
                    members.Add(cell);
                    ordered.Add(cell);
                    changed = true;
                }
            }
        }
        if (!changed)
        {
            return;
        }

        edit?.TouchScenePlacements(_entities);
        if (wall == null)
        {
            BombWallSpawnEntry paletteEntry = BombWallPaletteEntry();
            if (paletteEntry == null)
            {
                editorHud.ShowToast("No bomb wall entry in the entity palette", success: false);
                return;
            }
            // Anchored on the first cell, so its offsets start at zero.
            wall = new SceneEntityPlacement
            {
                source = paletteEntry,
                position = (Vector3)ordered[0] + new Vector3(0.5f, 0.5f, 0.5f),
                seed = (int)GD.Randi(),
            };
            _entities.Add(wall);
            _currentBombWall = wall;
        }

        // Copy-on-write: the cells are this placement's, never the palette file's.
        if (wall.EditableEntry() is not BombWallSpawnEntry fork || ReferenceEquals(fork, wall.source))
        {
            GD.PushError($"Scene editor: could not fork {wall.Label()} to edit its cells.");
            return;
        }
        // A NEW array every edit: the undo snapshot and the preview's spawn record
        // hold the old one by reference, and Fork is shallow, so mutating in place
        // would rewrite both (and the palette file's) behind their backs.
        var offsets = new Godot.Collections.Array<Vector3I>();
        foreach (Vector3I cell in ordered)
        {
            offsets.Add(BombWallSpawnEntry.LocalOffset(wall.position, wall.rotationY, cell));
        }
        fork.cells = offsets;

        // A wall with no cells places nothing — it would only be an invisible
        // entry in the saved scene.
        if (offsets.Count == 0)
        {
            _entities.Remove(wall);
            _currentBombWall = null;
        }
        SyncEntities(edit);
    }

    // Drops a current wall an undo took away, outlines every wall's cells (the
    // current one brighter) and keeps the panel's readout in step.
    private void TickBombWalls()
    {
        if (_currentBombWall != null && (!_entities.Contains(_currentBombWall) || _currentBombWall.Entry is not BombWallSpawnEntry))
        {
            _currentBombWall = null;
        }
        if (_tool != EEditorTool.BombWall)
        {
            return;
        }
        editorHud.SetBombWallStatus(_currentBombWall != null ? BombWallCellsOf(_currentBombWall).Length : null);
        foreach (SceneEntityPlacement placement in _entities.Placements)
        {
            if (placement.Entry is not BombWallSpawnEntry)
            {
                continue;
            }
            Color color = placement == _currentBombWall ? bombWallColor : otherBombWallColor;
            foreach (Vector3I cell in BombWallCellsOf(placement))
            {
                DrawCellBox(cell, BOMB_WALL_OUTLINE_INSET, color);
            }
        }
    }

    // Boxes what a click would add (or, with Ctrl, take out).
    private void DrawBombWallHover(Vector2 mouse, bool ctrl)
    {
        if (_tool != EEditorTool.BombWall || _bombWallStroke || !TryPickBombWallCell(mouse, out Vector3I hit, out Vector3I inward))
        {
            return;
        }
        SceneEntityPlacement owner = BombWallAt(hit);
        if (owner != null && owner != _currentBombWall)
        {
            // A click here only picks that wall.
            DrawCellBox(hit, BOMB_WALL_HOVER_INSET, bombWallColor);
            return;
        }
        Color color = ctrl ? bombWallEraseColor : brushPreviewColor;
        foreach (Vector3I cell in BombWallDabCells(hit, inward, ctrl))
        {
            DrawCellBox(cell, BOMB_WALL_HOVER_INSET, color);
        }
    }

    // Negative grows the box: the wall outline sits just outside the rock so it
    // isn't buried in the faces, the hover box just inside it so both read.
    private const float BOMB_WALL_OUTLINE_INSET = -0.02f;
    private const float BOMB_WALL_HOVER_INSET = 0.06f;

    private static void DrawCellBox(Vector3I cell, float inset, Color color)
    {
        var pad = new Vector3(inset, inset, inset);
        DebugDraw.Box((Vector3)cell + pad, (Vector3)(cell + Vector3I.One) - pad, color);
    }

    // What an editor placement resolves against: the world under the cursor and
    // nothing else. No difficulty layer is installed, which is the defined
    // "nobody is answering" case — a mob keeps its authored base level and a
    // forge sits at tier 0. That is honest here: an authored scene has no zone
    // until something stamps it into a world, and it is the DESTINATION's
    // context that should decide, not this one.
    //
    // ONE context for every spawn of a placement, the scene's opening spawn
    // included: a second one built at load lacked PlacesIncomplete, so a bare
    // book that placed fine vanished when the scene was reopened.
    private SpawnContext EditorSpawnContext()
    {
        return _editorSpawnContext ??= new SpawnContext
        {
            SurfaceYAt = SurfaceYAtWorld,
            // A scene may hold a book or a signpost bare: each stamp picks what
            // it says in the painter. The bake still refuses one left unpicked.
            PlacesIncomplete = true,
        };
    }

    private SpawnContext _editorSpawnContext;

    // Top of the solid column at (wx, wz), scanned off the live voxels — the
    // editor has no height field, and after an author has been carving for an
    // hour the voxels are the only thing that still knows where the ground is.
    // Only composite entries ask (a group scattering its members); a leaf spawns
    // at the position it is handed.
    private int SurfaceYAtWorld(int wx, int wz)
    {
        for (int y = _worldState.Max.Y; y >= _worldState.Min.Y; y--)
        {
            if (Blocks.IsSolid(_worldState.GetBlockWorld(wx, y, wz)))
            {
                return y;
            }
        }
        return _worldState.Min.Y;
    }

    // Voxels an entity owns (a window frame's aperture, a door's occluder) are
    // reconciled at world load by EntityVoxelStamper, which is far too late for
    // the author who just placed one — so the editor applies the same stamp on
    // the spot. Touching the cells first is what puts them in the current undo
    // step, and the refresh is what makes a carved aperture actually appear:
    // unlike the load pass, this one runs after the chunk has a mesh.
    private void StampEntityVoxels(EditorEdit edit, EntitySimState state)
    {
        if (state is not IVoxelStamper stamper)
        {
            return;
        }
        VoxelStamp stamp = stamper.ResolveStamp(_worldState);
        if (!stamp.Any)
        {
            return;
        }
        var cells = new List<Vector3I>();
        EntityVoxelStamper.Cells(stamp, cells);
        foreach (Vector3I cell in cells)
        {
            edit?.TouchVoxel(cell);
        }

        var changed = new List<Vector3I>();
        EntityVoxelStamper.Apply(_worldState, stamp, changed);
        if (changed.Count > 0)
        {
            var refresh = new EditorRefresh();
            refresh.AddVoxels(changed);
            refresh.Apply(_world);
        }
    }

    private Godot.Collections.Dictionary Raycast(Vector2 screenPos)
    {
        Vector3 rayOrigin = camera.ProjectRayOrigin(screenPos);
        Vector3 rayDir = camera.ProjectRayNormal(screenPos);

        // Start the ray just below the clip plane so we don't hit collision
        // geometry above the clip that was culled visually.
        if (rayDir.Y < 0f)
        {
            const float CLIP_RAY_EXTRA = 0.01f;
            float targetY = CutY - CLIP_VISUAL_BIAS - CLIP_RAY_EXTRA;
            if (rayOrigin.Y > targetY)
            {
                float t = (targetY - rayOrigin.Y) / rayDir.Y;
                rayOrigin += rayDir * t;
            }
        }

        Vector3 rayEnd = rayOrigin + rayDir * 200f;

        // The Sim's world, not ours — the chunk colliders live inside
        // sceneViewport's World3D and this node is outside it.
        var spaceState = _world.GetWorld3D().DirectSpaceState;
        using var query = PhysicsRayQueryParameters3D.Create(rayOrigin, rayEnd);
        query.CollisionMask = (uint)(ECollisionLayer.Solid | ECollisionLayer.Water);
        // The world boundary is invisible, sits outside the world, and is on
        // Environment like real terrain — so a click out over open air lands on
        // the floor under the bottom chunk (y = -16 in a scene workspace)
        // instead of falling through to the empty-air plane.
        query.Exclude = _boundaryExclude;
        return spaceState.IntersectRay(query);
    }

    private void UpdateHud()
    {
        editorHud.SetVoxelBrush(_voxelTypeIndex);
        editorHud.SetEntityBrush(_entityTypeIndex);
        editorHud.SetRoofBrush(_roofStyleIndex);
    }

    private void CullProps(float cameraClip)
    {
        foreach (List<Node3D> entities in _world.ActiveEntities.Values)
        {
            foreach (Node3D entity in entities)
            {
                // See GameClient.CullProps: a roof clips itself in-shader and
                // owns passes that have to survive the cutaway.
                if (entity is Roof)
                {
                    continue;
                }
                entity.Visible = entity.GlobalPosition.Y < cameraClip;
            }
        }
    }

    // Ctrl+S. The first save asks for a name; afterwards the file exists and
    // every save overwrites it silently. What gets written is decided by the
    // document kind, fixed when the editor opened — never at save time.
    private void Save()
    {
        FlushInspectorEdit();
        if (!string.IsNullOrEmpty(_documentPath) && File.Exists(ProjectSettings.GlobalizePath(_documentPath)))
        {
            SaveDocument(_documentPath);
            return;
        }
        PromptForSaveName(_documentPath);
    }

    // Ctrl+Shift+S. Always re-prompts; the kind (and so the extension and
    // default directory) still comes from the open document.
    private void SaveAs()
    {
        FlushInspectorEdit();
        PromptForSaveName(_documentPath);
    }

    private void PromptForSaveName(string suggestedPath)
    {
        if (saveDialog == null || saveNameEdit == null)
        {
            // No dialog wired (headless / stripped scene) — keep the old
            // behavior rather than silently dropping the save.
            SaveDocument(suggestedPath);
            return;
        }
        string suggestedName = string.IsNullOrEmpty(suggestedPath) ? "" : suggestedPath.GetFile();
        saveNameEdit.Text = suggestedName;
        saveDialog.PopupCentered();
        // AcceptDialog focuses its OK button while popping up, so claiming focus
        // inline here would be overwritten — defer to the end of the frame.
        Callable.From(FocusSaveNameEdit).CallDeferred();
    }

    private void FocusSaveNameEdit()
    {
        if (saveNameEdit == null || !saveDialog.Visible)
        {
            return;
        }
        saveNameEdit.GrabFocus();
        // Select the stem only, so typing replaces the name but keeps ".hike".
        string name = saveNameEdit.Text;
        int dot = name.LastIndexOf('.');
        saveNameEdit.CaretColumn = name.Length;
        saveNameEdit.Select(0, dot > 0 ? dot : name.Length);
    }

    // ConfirmationDialog "Save" (also fired by Enter via RegisterTextEnter).
    public void OnSaveNameConfirmed()
    {
        string name = saveNameEdit?.Text.Trim() ?? "";
        if (string.IsNullOrEmpty(name))
        {
            GD.PrintErr("Save cancelled: no file name entered.");
            return;
        }
        // Take the file part only so a stray path can't escape the save dir.
        name = name.GetFile();
        if (name.GetExtension() != SCENE_FILE_EXTENSION)
        {
            name = $"{name}.{SCENE_FILE_EXTENSION}";
        }
        // Save-As into the document's own folder; a first save lands in the
        // default one for its kind.
        string dir = string.IsNullOrEmpty(_documentPath) ? "" : _documentPath.GetBaseDir();
        if (string.IsNullOrEmpty(dir))
        {
            dir = defaultSceneDir;
        }
        // PathJoin, not manual concat: trimming slashes off a bare "user://"
        // leaves "user:", which globalizes to a bogus relative path.
        SaveDocument(dir.PathJoin(name));
    }

    // Writes the open document and re-points the editor at the path it landed
    // on, so the next Ctrl+S overwrites silently.
    private void SaveDocument(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            GD.PrintErr("Save failed: no document path.");
            editorHud?.ShowToast("Save failed: no document path.", success: false);
            return;
        }
        string warning;
        try
        {
            warning = WriteSubscene(path, _documentIncludeEnv);
        }
        catch (Exception e)
        {
            GD.PrintErr($"Save failed: {e.Message}");
            editorHud?.ShowToast($"Save failed: {e.Message}", success: false);
            return;
        }

        _documentPath = path;
        UpdateDocumentHud();
        ShowSavedToast(path, warning);
    }

    private void UpdateDocumentHud()
    {
        bool saved = !string.IsNullOrEmpty(_documentPath)
            && File.Exists(ProjectSettings.GlobalizePath(_documentPath));
        editorHud?.SetDocument("Scene", _documentPath, saved);
        if (editorHud?.entityInspector != null)
        {
            // A scene under worlds/<name>/ is that world's and is offered its
            // files; one in world_authoring/ is reused by every world, so it is
            // offered only the unscoped ones — a world's own text goes on the
            // stamp, in the painter.
            editorHud.entityInspector.World = WorldScope.Of(_documentPath);
        }
    }

    // A row still being typed into commits on losing focus — which a click in
    // the world, a save or an undo never gives it, so each asks first.
    private void FlushInspectorEdit()
    {
        editorHud?.entityInspector?.FlushPendingEdit();
    }

    // Typing into the panel must not also fly the camera: movement polls Input,
    // which ignores focus.
    private bool IsTypingInPanel()
    {
        Control focused = GetViewport().GuiGetFocusOwner();
        return focused is LineEdit || focused is TextEdit;
    }

    public override void _ExitTree()
    {
        // Closing mid-drag would otherwise leave the menu with a captured pointer.
        EndFly();
        if (Current == this)
        {
            Current = null;
            MusicManager.Instance?.SetEditor(false);
        }
    }

    // Mark the editor cursor's current voxel as the next subscene corner.
    // Toggle order: empty → A; A → B; A+B → reset and start over with A.
    public void MarkSubsceneCorner()
    {
        var voxel = new Vector3I(
            Mathf.FloorToInt(_cursorPosition.X),
            Mathf.FloorToInt(_cursorPosition.Y),
            Mathf.FloorToInt(_cursorPosition.Z));
        if (_subsceneCornerA == null)
        {
            _subsceneCornerA = voxel;
            GD.Print($"subscene_corner: A = {voxel}");
        }
        else if (_subsceneCornerB == null)
        {
            _subsceneCornerB = voxel;
            Vector3I min = ComponentMin(_subsceneCornerA.Value, voxel);
            Vector3I max = ComponentMax(_subsceneCornerA.Value, voxel);
            Vector3I size = max - min + new Vector3I(1, 1, 1);
            GD.Print($"subscene_corner: B = {voxel}; bbox min={min} max={max} size={size}");
        }
        else
        {
            _subsceneCornerA = voxel;
            _subsceneCornerB = null;
            GD.Print($"subscene_corner: reset, A = {voxel}");
        }
    }

    public void ClearSubsceneCorners()
    {
        _subsceneCornerA = null;
        _subsceneCornerB = null;
        GD.Print("subscene_corner: cleared");
    }

    // Inclusive voxel bounds a subscene save covers. Two marked corners win;
    // otherwise the box auto-fits every non-air voxel in the world, which is
    // the normal path — an editor world starts blank, so whatever you built
    // IS the subscene.
    private bool ResolveSaveBounds(out Vector3I min, out Vector3I max)
    {
        if (_subsceneCornerA != null && _subsceneCornerB != null)
        {
            min = ComponentMin(_subsceneCornerA.Value, _subsceneCornerB.Value);
            max = ComponentMax(_subsceneCornerA.Value, _subsceneCornerB.Value);
            return true;
        }

        if (!SubsceneBuilder.TryGetContentBounds(_worldState, out min, out max))
        {
            return false;
        }
        return true;
    }

    // Console entry point (subscene_save / subscene_save_env): the open scene to
    // another path, choosing whether env overrides go with it. Ctrl+S goes
    // through SaveDocument instead.
    public void SaveSubscene(string path, bool includeEnv)
    {
        string warning;
        try
        {
            warning = WriteSubscene(path, includeEnv);
        }
        catch (Exception e)
        {
            GD.PrintErr($"subscene_save failed: {e.Message}");
            editorHud?.ShowToast($"Save failed: {e.Message}", success: false);
            return;
        }
        ShowSavedToast(path, warning);
    }

    // Throws on failure so callers can report it their own way. The bbox comes
    // from ResolveSaveBounds — normally auto-fit to every non-air voxel, which
    // is why a scene document is authored in a world that starts blank.
    //
    // Returns a warning, or null: the painter entries this save has cut loose
    // (see PainterEditsOn).
    private string WriteSubscene(string path, bool includeEnv)
    {
        bool explicitBox = _subsceneCornerA != null && _subsceneCornerB != null;
        if (!ResolveSaveBounds(out Vector3I min, out Vector3I max))
        {
            throw new InvalidOperationException("nothing to save — the world has no voxels.");
        }
        int interiorClass = CVars.subsceneInteriorClass.Value;
        SubsceneState sub = SubsceneBuilder.Build(_worldState, min, max, includeEnv, interiorClassOverride: interiorClass);
        // The placements, re-based into the scene's own space. Copies, so the
        // editor keeps its world-space ones; an id handed out here goes on the
        // original, so the next save writes the same one. Two marked corners
        // carve out a piece, and take only the entities standing in it.
        foreach (SceneEntityPlacement placement in _entities.Placements)
        {
            if (explicitBox && !Inside(placement.position, min, max))
            {
                continue;
            }
            if (placement.id <= 0)
            {
                placement.id = _entities.NextId++;
            }
            sub.Entities.Add(new SceneEntity(placement.CopyAt(placement.position - (Vector3)min)));
        }
        sub.NextEntityId = _entities.NextId;

        // Read before the write replaces it: which entities the file had.
        var removed = SavedEntityIds(path);
        foreach (SceneEntity entity in sub.Entities)
        {
            removed.Remove(entity.Id);
        }
        string warning = removed.Count > 0 ? PainterEditsOn(path, removed) : null;

        SubsceneFile.Write(path, sub);
        string interiorNote = interiorClass >= 0 ? $", interiorClass={interiorClass}" : "";
        GD.Print($"subscene_save: wrote {path} (bbox min={min} max={max} size={sub.Size}, env={(includeEnv ? "yes" : "no")}, entities={sub.Entities.Count}{interiorNote})");
        return warning;
    }

    private void ShowSavedToast(string path, string warning)
    {
        if (warning == null)
        {
            editorHud?.ShowToast($"Saved {path.GetFile()}", success: true);
            return;
        }
        GD.PushWarning(warning);
        editorHud?.ShowToast($"Saved {path.GetFile()}, but: {warning}", success: false);
    }

    // The entity ids the scene file at `path` holds on disk, or none for a
    // scene not yet saved.
    private static HashSet<int> SavedEntityIds(string path)
    {
        var ids = new HashSet<int>();
        string entitiesPath = SubsceneEntities.PathFor(path);
        if (!ResourceLoader.Exists(entitiesPath))
        {
            return ids;
        }
        var saved = ResourceLoader.Load<SubsceneEntities>(entitiesPath, null, ResourceLoader.CacheMode.Ignore);
        foreach (SceneEntityPlacement p in saved?.placements ?? Array.Empty<SceneEntityPlacement>())
        {
            if (p != null && p.id > 0)
            {
                ids.Add(p.id);
            }
        }
        return ids;
    }

    // Painter edits made to entities this save removes. A painter stamp edits
    // a scene's entity by its id (SubsceneEntityOverride), and ids are never
    // reused, so deleting the entity — even to place a "new" door where the old
    // one stood — leaves that edit pointing at nothing, and the stamp bakes
    // without it. Undo restores the same entity with the same id, so undoing
    // the delete and saving again puts the edit back in force; this says so
    // while that is still easy.
    //
    // Painter documents are found by their placements file under the resources
    // tree, which is where every one lives; the text is checked for the scene's
    // path before anything is loaded.
    private static string PainterEditsOn(string scenePath, HashSet<int> removed)
    {
        var placementFiles = new List<string>();
        CollectNamed(RESOURCE_ROOT, WorldMapData.PLACEMENTS_FILE, placementFiles);
        var hits = new List<string>();
        foreach (string file in placementFiles)
        {
            if (!Godot.FileAccess.GetFileAsString(file).Contains(scenePath))
            {
                continue;
            }
            var doc = ResourceLoader.Load<WorldMapPlacements>(file, null, ResourceLoader.CacheMode.Ignore);
            foreach (SubscenePlacement stamp in doc?.placements ?? Array.Empty<SubscenePlacement>())
            {
                if (stamp?.path != scenePath)
                {
                    continue;
                }
                foreach (SubsceneEntityOverride o in stamp.entityOverrides ?? Array.Empty<SubsceneEntityOverride>())
                {
                    if (o?.custom != null && removed.Contains(o.entityId))
                    {
                        hits.Add($"entity #{o.entityId} in {file.GetBaseDir().GetBaseDir().GetFile()} (stamp at {stamp.anchorXZ})");
                    }
                }
            }
        }
        if (hits.Count == 0)
        {
            return null;
        }
        return $"{hits.Count} painter edit(s) were on entities this save deleted, and no longer apply: "
            + string.Join("; ", hits) + ". To keep them, undo the delete and save again.";
    }

    private const string RESOURCE_ROOT = "res://resources";

    private static void CollectNamed(string dir, string fileName, List<string> into)
    {
        using DirAccess da = DirAccess.Open(dir);
        if (da == null)
        {
            return;
        }
        da.ListDirBegin();
        for (string entry = da.GetNext(); entry != ""; entry = da.GetNext())
        {
            if (entry.StartsWith("."))
            {
                continue;
            }
            string full = dir.PathJoin(entry);
            if (da.CurrentIsDir())
            {
                CollectNamed(full, fileName, into);
            }
            else if (entry == fileName)
            {
                into.Add(full);
            }
        }
        da.ListDirEnd();
    }

    private static bool Inside(Vector3 p, Vector3I min, Vector3I max)
    {
        return p.X >= min.X && p.X < max.X + 1
            && p.Y >= min.Y && p.Y < max.Y + 1
            && p.Z >= min.Z && p.Z < max.Z + 1;
    }

    // Stamp a subscene file at the editor cursor and rebuild meshes /
    // entity loading for affected chunks so the result is visible
    // immediately. Runtime stamping — runs StampAll, which writes both
    // voxels and (if authored) env overrides since the default bakes
    // ran at world creation and won't clobber anything now.
    public void StampSubscene(string path)
    {
        SubsceneState sub;
        try
        {
            sub = SubsceneFile.Read(path);
        }
        catch (Exception e)
        {
            GD.PrintErr($"subscene_stamp: read failed: {e.Message}");
            return;
        }

        Vector3 anchor = _cursorPosition;
        Vector3I worldOriginI = SubsceneStamper.ComputeWorldOrigin(sub, anchor);
        Vector3I size = sub.Size;

        // Build the changed list so the refresh knows which voxels to recompute
        // around. Cheaper than enumerating every voxel: list the cells we will
        // write (presence mask).
        var changed = new List<Vector3I>(size.X * size.Y * size.Z);
        for (int dx = 0; dx < size.X; dx++)
        {
            for (int dy = 0; dy < size.Y; dy++)
            {
                for (int dz = 0; dz < size.Z; dz++)
                {
                    if (sub.PresenceMask[dx, dy, dz])
                    {
                        changed.Add(new Vector3I(worldOriginI.X + dx, worldOriginI.Y + dy, worldOriginI.Z + dz));
                    }
                }
            }
        }

        // The stamper writes straight into WorldState, so the edit is told what
        // it is about to overwrite up front — voxel cells (which carry their
        // chunks' env overrides with them) and the placements it adds to.
        EditorEdit edit = _history?.Begin($"Stamp {Path.GetFileName(path)}");
        edit?.TouchVoxels(changed);
        edit?.TouchScenePlacements(_entities);

        SubsceneStamper.StampVoxels(_worldState, sub, anchor);
        // Its entities become this scene's own placements — copies, given ids of
        // this scene's at the next save.
        Vector3 offset = SubsceneStamper.WorldOffset(sub, anchor);
        foreach (SceneEntity entity in sub.Entities)
        {
            SceneEntityPlacement copy = entity.Placement.CopyWithoutId();
            copy.position = entity.Position + offset;
            copy.rotationY = entity.RotationY;
            _entities.Add(copy);
        }
        SubsceneStamper.StampEnvOverrides(_worldState, sub, anchor);

        var refresh = new EditorRefresh();
        refresh.AddVoxels(changed);
        refresh.Apply(_world);
        SyncEntities(edit);
        _history?.Commit();

        GD.Print($"subscene_stamp: stamped {Path.GetFileName(path)} at {anchor} (voxels={changed.Count}, entities={sub.Entities.Count})");
    }

    private static Vector3I ComponentMin(Vector3I a, Vector3I b)
    {
        return new Vector3I(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
    }

    private static Vector3I ComponentMax(Vector3I a, Vector3I b)
    {
        return new Vector3I(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
    }

    // Chunks allocated, not one voxel written. Subscene authoring saves the
    // bbox of whatever voxels exist, so anything baked in here would end up in
    // every subscene; the brush falls back to the drafting plane when there's no
    // geometry to click on (see ComputeVoxelTarget).
    public WorldState CreateEmptyWorld(WorldGenData genData)
    {
        WorldState ws = CreateEmptyWorld(genData, emptyWorldMinChunk, emptyWorldMaxChunk);
        _entities = new SceneEntityDocument(ws);
        return ws;
    }

    // Open a .hikescene as the editor's document: a blank world big enough to
    // hold the scene with room to keep building around it, the scene stamped
    // at the origin. includeEnv reports whether the file carried env overrides
    // so a re-save preserves them.
    public WorldState CreateSubsceneWorld(WorldGenData genData, string path, out bool includeEnv)
    {
        SubsceneState sub = SubsceneFile.Read(path);
        includeEnv = sub.EnvTag != null;

        // Where the scene lands when stamped at the origin: local cell
        // floor(Anchor) sits at (0,0,0), so the bbox starts at -Anchor. Because
        // the anchor's Y is the y=0 plane, this reopens the scene at the exact
        // elevation it was authored at — a basement comes back below y=0 rather
        // than being lifted to rest on it.
        var worldMin = SubsceneStamper.ComputeWorldOrigin(sub, Vector3.Zero);
        Vector3I worldMax = worldMin + sub.Size - Vector3I.One;
        Vector3I minChunk = ComponentMin(ChunkOf(worldMin) - sceneWorkspacePadChunks, emptyWorldMinChunk);
        Vector3I maxChunk = ComponentMax(ChunkOf(worldMax) + sceneWorkspacePadChunks, emptyWorldMaxChunk);

        int entityCount = sub.Entities.Count;
        WorldState ws = CreateEmptyWorld(genData, minChunk, maxChunk);
        // Safe here in a way it isn't during WorldGen.Generate: the default
        // env bakes never ran on this stub, so authored overrides can't be
        // clobbered by one. The scene's placements become the document, moved
        // into this world's space, and spawn as its preview; the save moves
        // them back.
        SubsceneStamper.StampVoxels(ws, sub, Vector3.Zero);
        // Before Init, which assigns the same world: the spawn context below
        // reads it to find the ground.
        _worldState = ws;
        _entities = new SceneEntityDocument(ws) { NextId = sub.NextEntityId };
        Vector3 offset = SubsceneStamper.WorldOffset(sub, Vector3.Zero);
        foreach (SceneEntity entity in sub.Entities)
        {
            entity.Placement.position = entity.Position + offset;
            _entities.Add(entity.Placement);
        }
        _entities.Sync(EditorSpawnContext());
        SubsceneStamper.StampEnvOverrides(ws, sub, Vector3.Zero);
        // Rasterize the non-voxel sun occluders the scene just brought in —
        // foliage canopies and roofs — BEFORE relighting. Without this an opened
        // scene's roofs neither darken the room beneath them nor hold any dust,
        // so a broken roof shows holes but drops no light shaft through them.
        // Main does the same pair when it loads a world; the editor's open path
        // was only doing the second half.
        FoliageStamper.Stamp(ws);
        // Ledge crust too, for the same reason: it is baked by the producer, and
        // a stub world has no producer — without this a subscene being authored
        // shows none of the mantle hints the game will show once it is stamped
        // into a real world.
        ClimbLedgeStamper.Stamp(ws);
        // The stub's bake ran on an empty world; redo it now there's geometry.
        LightEngine.Relight(ws);
        // The editor is the only place these are heard while authoring, and
        // nothing else runs them outside WorldGen.Generate — without this the
        // whole world classifies outdoor and the audio you hear while editing
        // is the raycast enclosure probe alone.
        InteriornessGen.Compute(ws);
        EnvTagGen.ComputeEnvTagGrid(ws);
        ws.Spawn = new Vector3(
            worldMin.X + sub.Size.X * 0.5f,
            worldMax.Y + 1,
            worldMin.Z + sub.Size.Z * 0.5f);
        GD.Print($"[Editor] opened scene {path.GetFile()} (size={sub.Size}, entities={entityCount}, env={(includeEnv ? "yes" : "no")}, workspace chunks {minChunk}..{maxChunk})");
        return ws;
    }

    private static Vector3I ChunkOf(Vector3I voxel)
    {
        return new Vector3I(
            (int)Math.Floor((double)voxel.X / ChunkState.SIZE),
            (int)Math.Floor((double)voxel.Y / ChunkState.SIZE),
            (int)Math.Floor((double)voxel.Z / ChunkState.SIZE));
    }

    private static WorldState CreateEmptyWorld(WorldGenData genData, Vector3I min, Vector3I max)
    {
        // Its own palette, like any other world. A scratch world used to inherit
        // whatever the process happened to have bound, which worked only because
        // Main had bound the same genData moments earlier.
        var ws = new WorldState(min, max, genData.simData,
            TerrainPalette.Build(genData.terrainPalette));

        // Mirror WorldGen's zone setup so the sky preview has something
        // to blend in the editor. ZoneIndex stays 0 across all chunks
        // here (the editor's empty stub is a single uniform area); the
        // full editor will paint indices when authoring.
        ws.Zones = new ZoneState[genData.ZoneGens.Length];
        for (int i = 0; i < genData.ZoneGens.Length; i++)
        {
            ws.Zones[i] = new ZoneState
            {
                Data = genData.ZoneGens[i]?.zone,
                WindDirection = new Vector3(0.7f, 0f, 0.7f),
                Elevation = 0f,
            };
        }

        // Initialize all chunks
        for (int cx = min.X; cx <= max.X; cx++)
        {
            for (int cy = min.Y; cy <= max.Y; cy++)
            {
                for (int cz = min.Z; cz <= max.Z; cz++)
                {
                    var coord = new Vector3I(cx, cy, cz);
                    ws._chunks[coord] = new ChunkState(coord);
                }
            }
        }

        ws.Spawn = Vector3.Zero;
        // Author under a high sun. The default 0.0 is sunrise, which lights the
        // stub world too dimly to judge what you're building.
        ws.WorldClockDays = WorldState.NoonTimeOfDay01;

        // Same pairing as the scene path: occluders first, then light.
        FoliageStamper.Stamp(ws);
        ClimbLedgeStamper.Stamp(ws);
        // Compute initial sunlight so the world isn't pitch black
        LightEngine.Relight(ws);
        // The editor is the only place these are heard while authoring, and
        // nothing else runs them outside WorldGen.Generate — without this the
        // whole world classifies outdoor and the audio you hear while editing
        // is the raycast enclosure probe alone.
        InteriornessGen.Compute(ws);
        EnvTagGen.ComputeEnvTagGrid(ws);

        return ws;
    }
}
