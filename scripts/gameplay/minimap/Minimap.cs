using System.Collections.Generic;
using Godot;

// Coordinator for the minimap. Lives as a child of Sim, subscribes to
// chunk lifecycle events, drives data → texture updates and exploration
// reveal, and exposes the palette LUT textures + uniforms the HUD needs to
// render.
//
// One handler per signal:
//   ChunkManager.onChunkLoaded     → stamp that chunk's surface heightmap.
//   World.onChunkEntitiesLoaded    → stamp the props that block in that chunk.
[GlobalClass]
public partial class Minimap : Node3D
{
    public enum EMinimapMode
    {
        Outdoor,
        Indoor,
    }

    [ExportGroup("Style")]
    // Slice-view color for solid-rock columns. Painted at the reserved
    // The five categories the in-game maps draw. Everything on the map is one
    // of these — biome is deliberately NOT a colour (see EMinimapCategory).
    // Indexed by the enum, so the order here is the enum's order.
    [Export] public Color terrainColor = new Color(0.478f, 0.475f, 0.251f);
    [Export] public Color stoneColor = new Color(0.461f, 0.461f, 0.480f);
    [Export] public Color waterColor = new Color(0.250f, 0.353f, 0.480f);
    [Export] public Color roadColor = new Color(0.722f, 0.616f, 0.439f);
    [Export] public Color propColor = new Color(0.24f, 0.20f, 0.16f);
    // A prop must stand this far above the ground to block it, metres, and start no
    // higher than the headroom.
    [Export(PropertyHint.Range, "0,2,0.05")] public float blockerMinHeight = 0.4f;
    [Export(PropertyHint.Range, "0.5,4,0.1")] public float blockerHeadroom = 1.8f;
    // Adaptive zoom: the minimap view radius (how much world the widget shows)
    // follows the player's current reveal distance (ComputeVisibleRevealRadiusMeters
    // — max reveal dimmed by time-of-day sun brightness + night vision, and scaled
    // by vision stats) times this margin, so the view sits just inside what's
    // charted. ~0.85 ≈ the old fixed zoom in daylight; 1 = flush with the edge.
    [Export(PropertyHint.Range, "0.3,1,0.01")] public float viewRevealMargin = 0.85f;
    // Floor for the adaptive view radius (meters) — the most the map ever zooms
    // IN (it zooms out farther when conditions are clear). This is the actual
    // on-screen minimap radius floor: the Hud floors the post-viewRevealMargin
    // view radius against it (not the pre-margin reveal distance). Set to the
    // world distance from screen center to a horizontal screen edge at the
    // standard orthographic camera on a 16:9 display, so at max zoom the minimap
    // disk reaches about as far as the player can see on screen. Camera ortho
    // Size (vertical world extent) = 20 → horizontal = 20·16/9 = 35.6 m → half ≈ 17.8.
    [Export(PropertyHint.Range, "2,64,0.1")] public float minViewRadiusMeters = 17.8f;
    // Extra indoor zoom-in factor — the view radius is divided by this in indoor
    // mode so corridors read closer. Presentation only; doesn't affect reveal.
    [Export(PropertyHint.Range, "1,8,0.25")] public float indoorZoom = 2f;
    // Reveal radius (what the player perceives) = vision × this. Drives both
    // the outdoor surface mask and the indoor active-slice mask; independent of
    // zoom because how far you see doesn't depend on how the map is rendered.
    [Export(PropertyHint.Range, "0.5,10,0.1")] public float revealMultiplier = 1.5f;
    // Extra reveal-radius multiplier while the player is in the bird's-eye
    // overlook (tree climb OR birds_eye consumable — they do the same thing) —
    // scouting from above charts farther than ground level, but a modest area,
    // not a huge swath. Stacks on revealMultiplier. The indoor light gate still
    // applies, so a dark region aloft stays uncharted.
    [Export(PropertyHint.Range, "1,8,0.1")] public float birdsEyeRevealMultiplier = 1.5f;
    // Soft-edge inner-fraction for every reveal disk. Inside `radius * this`
    // the disk paints at full brightness; from there to the outer radius the
    // value falls linearly to 0. 1.0 = hard edge, ~0.5 = wide soft fade.
    [Export(PropertyHint.Range, "0.1,1,0.05")] public float revealInnerFraction = 0.7f;

    [ExportGroup("Line of Sight")]
    // Master toggle. Off = the old plain filled-disk reveal (no occlusion, no fog).
    [Export] public bool losEnabled = true;
    // Sightline eye height above the player's feet for OUTDOOR reveal. The main
    // generosity knob — the higher the eye, the taller a rise must be before it
    // casts a map shadow, so small 2 m hillocks never shadow the valley behind
    // them. Indoor wall occlusion ignores this and uses the real camera eye.
    [Export(PropertyHint.Range, "0,20,0.5")] public float losEyeHeightMeters = 5f;
    // Vertical soft-shadow band in meters: how far below a ridge's horizon a
    // column fades from charted to hidden. Wider = softer terrain-shadow edges, and the
    // map's reveal noise turns every partial value into scattered patches.
    [Export(PropertyHint.Range, "0.5,20,0.5")] public float losForgivenessMeters = 1f;
    // Base sample spacing along a sightline. Effective step grows with distance
    // so a ray never exceeds MinimapData.LosMaxStepsPerRay samples.
    [Export(PropertyHint.Range, "0.5,8,0.5")] public float losMarchStepMeters = 2f;
    // Meters of thickest (255) volumetric fog along a sightline that use up the whole
    // reveal radius: fog brings the reveal's soft edge in rather than dimming what
    // lies behind it. Painted fog volumes (swamp pools, etc.) between the
    // player and a distant area shorten how far the map charts through them; most
    // visible while scouting from the bird's-eye overlook. 0 = fog ignored.
    [Export(PropertyHint.Range, "0,64,1")] public float losFogFullBlockMeters = 16f;

    [ExportGroup("Chart Reveal")]
    // Duration of the world-map sweep played when ground is charted in bulk (a
    // tree-climb scout, the reveal_map cheat). Newly charted cells grow in as an
    // animated noise threshold sweeps 0→1 over this many seconds.
    [Export(PropertyHint.Range, "0.25,5,0.05")] public float chartRevealSeconds = 1.5f;
    // Value-noise cell size in map pixels — larger = broader, softer reveal patches;
    // smaller = a finer, more granular dissolve.
    [Export(PropertyHint.Range, "2,64,1")] public float chartRevealNoiseCellPixels = 10f;
    // Soft-edge width of the sweeping threshold (in threshold units): cells fade in
    // across this band rather than snapping on as the threshold passes their noise value.
    [Export(PropertyHint.Range, "0.01,0.5,0.01")] public float chartRevealEdgeSoftness = 0.15f;

    private Sim _world;
    private MinimapTextures _textures;
    private MinimapCutaway _cutaway;
    private readonly Dictionary<PackedScene, PropFootprint.Shape[]> _blockerShapes = new();
    // What each entity's colliders cover, worked out once: what is stamped never moves.
    private readonly Dictionary<EntitySimState, BlockerFootprint[]> _blockerFootprints = new();

    private readonly record struct BlockerFootprint(Vector2I[] Columns, float Bottom, float Top);
    private Texture2D _tileLutTexture;
    // Reused buffers for chunk data generation — sized once at Initialize so
    // the per-chunk-load path allocates nothing.
    private MinimapData.SurfaceCell[] _surfaceCells;
    // Scratch for one prop's collision footprint; reused across every stamp.
    private readonly List<Vector2I> _footprintColumns = new();

    private double _revealAccumulator;
    private Vector3 _lastRevealPos;
    private bool _hasRevealedOnce;
    private EMinimapMode _lastRevealMode;
    private int _lastRevealCutLevel;

    // Chart-reveal sweep state. Baseline = the chart's outdoor buffer before a
    // bulk reveal; target = after it. _chartRevealCells lists the pixels that
    // gained reveal, each paired with a [0,1) noise threshold; the animation lerps
    // a sweeping threshold up so a cell fades from baseline to target as the sweep
    // passes its noise value. Wall-clock timed (presentational — a frozen sim
    // clock must not stretch it).
    private byte[] _chartRevealBaseline;
    private byte[] _chartRevealTarget;
    private byte[] _chartRevealWork;
    private int[] _chartRevealCells;
    private float[] _chartRevealNoise;
    private bool _chartRevealPrepared;
    private bool _chartRevealAnimating;
    private ulong _chartRevealStartMs;

    // Live map markers, self-registered via World.onMapMarker{Spawned,Removed}.
    // Scanned each reveal tick for reveal-driven discovery (see UpdateMarkerDiscovery).
    private readonly HashSet<MapMarker> _markers = new();

    private EMinimapMode _mode = EMinimapMode.Outdoor;
    private int _cutLevel;

    // Smoothed reference elevation, so a jump or a step glides.
    private float _smoothedReferenceY;
    private bool _referenceInitialized;
    private const float ReferenceLerpRate = 6f;

    // One way of cutting the map (see minimap.gdshader). The HUD ping-pongs two:
    // each frame the live ("B") snapshot reflects the current mode + cut level;
    // when either changes, the previous B becomes A and the transition fades from
    // 0 (showing A) → 1 (showing B) over ~0.3s.
    public struct StateSnapshot
    {
        // Null when uncut.
        public Texture2D CutTexture;
        public Texture2D CutExploration;
        // Highest surface below the cut, in the textures' biased height space.
        public float CutHeight;
    }
    // Above any surface a ushort can hold.
    private const float UncutHeight = 1000000f;
    private StateSnapshot _stateA;
    private StateSnapshot _stateB;
    // 0 = render A; 1 = render B. Lerped to 1 each frame; reset to 0 on
    // state change.
    private float _stateTransition = 1f;
    private bool _stateInitialized;
    private EMinimapMode _lastCapturedMode;
    private int _lastCapturedCutLevel;
    private const float StateLerpRate = 7f;

    // Reveal cadence. Reveal radius is vision × revealMultiplier; the view radius
    // (adaptive zoom) follows ComputeVisibleRevealRadiusMeters (Hud reads it).
    private const double RevealIntervalSeconds = 0.1;
    private const float RevealMoveThresholdSquared = 0.25f * 0.25f;
    // Fallback player vision range used when PlayerData isn't available
    // (typically only on the first frame before the player spawns).
    private const float DefaultVisionRange = 25f;

    public ImageTexture SurfaceTexture => _textures?.SurfaceTexture;
    public ImageTexture ExplorationTexture => _textures?.ExplorationTexture;
    // What the world map samples: the same chart, except that it shows the
    // chart-reveal sweep while one is armed.
    public ImageTexture WorldMapExplorationTexture => _textures?.WorldMapExplorationTexture;

    public StateSnapshot StateA => _stateA;
    public StateSnapshot StateB => _stateB;
    public float StateTransition => _stateTransition;
    public Texture2D TileLutTexture => _tileLutTexture;
    public Vector2 ExtentMeters => _textures?.ExtentMeters ?? Vector2.Zero;
    public Vector2I WorldOriginXZ => _textures?.WorldOriginXZ ?? Vector2I.Zero;

    // Top-face world Y at world XZ from the full-world outdoor heightmap (0 = no
    // content: off-map, or a column whose chunk hasn't stamped yet). A whole-world
    // CPU buffer, so it answers for columns that aren't currently streamed — used
    // to roll a treasure map's dig spot onto real charted land.
    public int SurfaceHeightAt(int wx, int wz) => _textures?.GetHeightAtWorld(wx, wz) ?? 0;

    public EMinimapMode Mode => _mode;
    // Damped-lerped reference elevation: the player's eye height.
    public float ActiveReferenceElevationY => _smoothedReferenceY;

    // In BIASED height space, matching what the surface textures store — the
    // shader only ever compares this against sampled heights, so both sides must
    // use the same space. Anything handing a real world Y to the shader as a
    // reference elevation must bias it too (see WorldMapScreen's treasure map).
    private float ComputeReferenceElevationTarget()
    {
        float foot = _world?.player?.GlobalPosition.Y ?? 0f;
        return foot + GameCamera.EYE_HEIGHT - HeightBias;
    }

    // Offset between real world Y and the heights stored in the map textures.
    public int HeightBias => _world?.WorldState != null ? MinimapData.HeightBias(_world.WorldState) : 0;

    // The party's charted fog-of-war — the reveal target. Null before the roster
    // exists, in which case reveal no-ops.
    private ExplorationMask ChartExploration =>
        _world?.WorldState?.SimState?.Party?.Chart?.Exploration;

    // Reseed the display textures from the chart. Needed once the roster exists
    // (GameClient.Init); every later reveal keeps them in step as it writes.
    public void RebuildExplorationDisplay()
    {
        ExplorationMask chart = ChartExploration;
        _textures?.RebuildExploration(chart?.Outdoor);
        _cutaway?.Rebuild(chart);
    }

    // Chart-reveal sweep: newly charted ground grows in on the WORLD MAP instead
    // of popping, for anything that charts a large area at once. Walking reveal is
    // continuous and never sweeps. Any bulk charting source uses the same calls:
    //   1. BeginChartReveal() — snapshot the chart before writing to it.
    //   2. (write into the party's chart)
    //   3. PrepareChartReveal() — diff against the snapshot; if anything was
    //      charted, the world map holds the snapshot until step 4.
    //   4. StartChartReveal() — play it; fired when the almanac shows the world
    //      map (AlmanacScreen.ShowTab), so the sweep is seen whenever it is opened.
    //   5. FinalizeChartReveal() — snap to the full chart. Idempotent.
    // The minimap never sweeps; it always shows the chart.

    // True once a sweep is armed but not yet played/finalized.
    public bool ChartRevealArmed => _chartRevealPrepared;

    // Keeps the existing baseline while a sweep is armed but unseen, so several
    // bulk reveals before the next map opening grow in as one sweep.
    public void BeginChartReveal()
    {
        if (!_chartRevealPrepared)
        {
            _chartRevealBaseline = _textures?.CopyOutdoor();
        }
    }

    // Returns false (and arms nothing) when the chart gained nothing since
    // BeginChartReveal.
    public bool PrepareChartReveal()
    {
        byte[] baseline = _chartRevealBaseline;
        byte[] target = _textures?.CopyOutdoor();
        ClearChartReveal();
        if (baseline == null || target == null || baseline.Length != target.Length)
        {
            return false;
        }

        int changed = 0;
        for (int i = 0; i < target.Length; i++)
        {
            if (target[i] > baseline[i])
            {
                changed++;
            }
        }
        if (changed == 0)
        {
            return false;
        }

        _chartRevealBaseline = baseline;
        _chartRevealTarget = target;
        _chartRevealWork = (byte[])baseline.Clone();
        _chartRevealCells = new int[changed];
        _chartRevealNoise = new float[changed];
        int width = _textures.WidthPixels;
        int c = 0;
        for (int i = 0; i < target.Length; i++)
        {
            if (target[i] <= baseline[i])
            {
                continue;
            }
            _chartRevealCells[c] = i;
            _chartRevealNoise[c] = RevealNoise(i % width, i / width);
            c++;
        }

        _textures.SetSweepOutdoor(baseline);
        _chartRevealPrepared = true;
        return true;
    }

    public void StartChartReveal()
    {
        if (!_chartRevealPrepared)
        {
            return;
        }
        _chartRevealAnimating = true;
        _chartRevealStartMs = Time.GetTicksMsec();
    }

    public void FinalizeChartReveal()
    {
        ClearChartReveal();
    }

    // Alpha [0,1] for a world-map marker at worldXZ so its icon fades in with the
    // ground beneath it during a sweep. Gated on _chartRevealPrepared (not
    // _chartRevealAnimating) so icons over still-hidden ground stay hidden from
    // the moment the sweep is armed. 1 when nothing is armed.
    public float ChartRevealAlphaAt(Vector3 worldXZ)
    {
        if (!_chartRevealPrepared)
        {
            return 1f;
        }
        return _textures?.SampleWorldMapOutdoorAlpha(worldXZ) ?? 1f;
    }

    private void ClearChartReveal()
    {
        _chartRevealBaseline = null;
        _chartRevealTarget = null;
        _chartRevealWork = null;
        _chartRevealCells = null;
        _chartRevealNoise = null;
        _chartRevealPrepared = false;
        _chartRevealAnimating = false;
        _textures?.SetSweepOutdoor(null);
    }

    // Advance the sweep one frame (called from _PhysicsProcess). The threshold ramps
    // 0→1 over chartRevealSeconds; each changed cell lerps baseline→target as the
    // threshold crosses its noise value, across a chartRevealEdgeSoftness-wide band.
    private void UpdateChartReveal()
    {
        if (!_chartRevealAnimating)
        {
            return;
        }
        float elapsed = (Time.GetTicksMsec() - _chartRevealStartMs) / 1000f;
        float duration = Mathf.Max(chartRevealSeconds, 0.01f);
        float t = Mathf.Clamp(elapsed / duration, 0f, 1f);
        // Expand the sweep range slightly past [0,1] so the softness band fully
        // clears every cell (a cell at noise 1.0 still reaches full reveal at t=1).
        float soft = Mathf.Max(chartRevealEdgeSoftness, 0.0001f);
        float threshold = t * (1f + soft);

        for (int c = 0; c < _chartRevealCells.Length; c++)
        {
            int idx = _chartRevealCells[c];
            float reveal = Mathf.Clamp((threshold - _chartRevealNoise[c]) / soft, 0f, 1f);
            byte from = _chartRevealBaseline[idx];
            byte to = _chartRevealTarget[idx];
            _chartRevealWork[idx] = (byte)Mathf.RoundToInt(Mathf.Lerp(from, to, reveal));
        }
        _textures.SetSweepOutdoor(_chartRevealWork);

        if (t >= 1f)
        {
            FinalizeChartReveal();
        }
    }

    // Coherent value noise in [0,1) over map-pixel coords — bilinearly interpolated
    // hashed lattice so reveal patches are contiguous blobs rather than TV static.
    private float RevealNoise(int px, int py)
    {
        float cell = Mathf.Max(chartRevealNoiseCellPixels, 1f);
        float fx = px / cell;
        float fy = py / cell;
        int x0 = Mathf.FloorToInt(fx);
        int y0 = Mathf.FloorToInt(fy);
        float tx = Smooth(fx - x0);
        float ty = Smooth(fy - y0);
        float n00 = Hash01(x0, y0);
        float n10 = Hash01(x0 + 1, y0);
        float n01 = Hash01(x0, y0 + 1);
        float n11 = Hash01(x0 + 1, y0 + 1);
        return Mathf.Lerp(Mathf.Lerp(n00, n10, tx), Mathf.Lerp(n01, n11, tx), ty);
    }

    private static float Smooth(float t)
    {
        return t * t * (3f - 2f * t);
    }

    private static float Hash01(int x, int y)
    {
        uint h = (uint)(x * 73856093) ^ (uint)(y * 19349663);
        h ^= h >> 13;
        h *= 2654435761u;
        h ^= h >> 16;
        return (h & 0xFFFFFF) / (float)0x1000000;
    }

    public void Initialize(Sim sim)
    {
        _world = sim;

        _textures = new MinimapTextures(sim.WorldState);
        _cutaway = new MinimapCutaway(sim.WorldState, _textures);
        _surfaceCells = new MinimapData.SurfaceCell[MinimapData.OutdoorPixelsPerChunkSq];

        _tileLutTexture = BuildTileLutTexture();

        sim.ChunkManager.onChunkLoaded += OnChunkLoaded;
        sim.onChunkEntitiesLoaded += OnChunkEntitiesLoaded;
        sim.onMapMarkerSpawned += OnMapMarkerSpawned;
        sim.onMapMarkerRemoved += OnMapMarkerRemoved;
        sim.onVoxelsChanged += OnVoxelsChanged;

        // Catch up on chunks that loaded before we subscribed (typical when
        // Initialize runs after WorldGen has populated the world synchronously).
        foreach (var kv in sim.WorldState._chunks)
        {
            OnChunkLoaded(kv.Key);
        }
        RebuildBlockers();
    }

    public override void _ExitTree()
    {
        if (_world != null)
        {
            if (_world.ChunkManager != null)
            {
                _world.ChunkManager.onChunkLoaded -= OnChunkLoaded;
            }
            _world.onChunkEntitiesLoaded -= OnChunkEntitiesLoaded;
            _world.onMapMarkerSpawned -= OnMapMarkerSpawned;
            _world.onMapMarkerRemoved -= OnMapMarkerRemoved;
            _world.onVoxelsChanged -= OnVoxelsChanged;
        }
    }

    private void OnVoxelsChanged(List<Vector3I> changed) => _cutaway.RefreshColumns(changed, ChartExploration);
    private void OnMapMarkerSpawned(MapMarker marker) => _markers.Add(marker);
    private void OnMapMarkerRemoved(MapMarker marker) => _markers.Remove(marker);

    public override void _PhysicsProcess(double delta)
    {
        using var _prof = Profiler.Sample("Minimap.PhysicsProcess");

        if (_world == null || _textures == null)
        {
            return;
        }
        Player player = _world.player;
        if (player == null)
        {
            return;
        }

        Vector3 playerPos = player.GlobalPosition;
        UpdateMode(playerPos);
        UpdateReferenceElevationLerp(delta);
        UpdateStateTransition(delta);

        _revealAccumulator += delta;
        // Bird's-eye movement-locks the player, so the moved gate would fire
        // once on entry (with the ground-level radius already charted from
        // walking there) and then never again. Keep revealing while perched so
        // the wider birds-eye radius actually charts new ground — the max-merge
        // makes re-running on a stationary player essentially free.
        bool moved = !_hasRevealedOnce
            || (player.IsBirdsEye)
            // Each mode and level charts something else, so a cutaway opening
            // round a player who is standing still has to chart too.
            || _mode != _lastRevealMode
            || _cutLevel != _lastRevealCutLevel
            || (playerPos - _lastRevealPos).LengthSquared() >= RevealMoveThresholdSquared;
        if (_revealAccumulator >= RevealIntervalSeconds)
        {
            _revealAccumulator = 0.0;
            if (moved)
            {
                using (Profiler.Sample("Minimap.Reveal"))
                {
                    RevealOnce(playerPos);
                }
            }
            // Runs at the reveal cadence even when stationary, so a landmark that
            // streams in under already-charted fog is Sensed without waiting for
            // the player to move.
            using (Profiler.Sample("Minimap.MarkerDiscovery"))
            {
                UpdateMarkerDiscovery(playerPos);
            }
        }

        UpdateChartReveal();

        _textures.Flush();
        using (Profiler.Sample("Minimap.CutawayFlush"))
        {
            _cutaway.Flush();
        }
    }

    // One reveal pass at playerPos into the party's chart (+ the display buffer).
    // Shared by the per-tick reveal and the on-spawn RevealAtPlayerNow.
    private void RevealOnce(Vector3 playerPos)
    {
        float innerFraction = revealInnerFraction;
        // Reveal radius is independent of indoor zoom — it represents what the
        // player can perceive, which doesn't shrink just because we're rendering a
        // more zoomed-in indoor view.
        float revealRadius = ComputeRevealRadius();
        ExplorationMask chart = ChartExploration;
        WorldState ws = _world.WorldState;
        MinimapLos los = BuildLos();
        if (_mode == EMinimapMode.Outdoor)
        {
            byte[] chartOutdoor = chart?.EnsureOutdoor(_textures.ExplorationBufferSize);
            bool birdsEye = _world.player?.IsBirdsEye ?? false;
            if (!los.Enabled)
            {
                _textures.RevealCircle(playerPos, revealRadius, innerFraction, chartOutdoor);
            }
            else if (birdsEye)
            {
                // Scouting from above: no terrain occlusion, but distant fog volumes
                // still hide what's inside them.
                _textures.RevealCircleFogged(playerPos, revealRadius, innerFraction, ws, los.FogFullBlockMeters, chartOutdoor);
            }
            else
            {
                _textures.RevealViewshed(playerPos, revealRadius, innerFraction, los, ws, chartOutdoor);
            }
        }
        else
        {
            // Cut open: what can be seen from here at eye height, walls occluding.
            _cutaway.Reveal(_cutLevel, playerPos, revealRadius, innerFraction, chart, GameCamera.EYE_HEIGHT, los);
        }
        _lastRevealPos = playerPos;
        _lastRevealMode = _mode;
        _lastRevealCutLevel = _cutLevel;
        _hasRevealedOnce = true;
    }

    // Force a single reveal pass at the player's current position right now, outside
    // the per-tick cadence. Called once at spawn (GameClient.Init) so the immediate
    // surroundings are charted before the first reveal tick.
    public void RevealAtPlayerNow()
    {
        if (_world == null || _textures == null)
        {
            return;
        }
        Player player = _world.player;
        if (player == null)
        {
            return;
        }
        Vector3 playerPos = player.GlobalPosition;
        UpdateMode(playerPos);
        RevealOnce(playerPos);
        UpdateMarkerDiscovery(playerPos);
        _textures.Flush();
        _cutaway.Flush();
    }

    // Cheat (`reveal_map`): chart the whole world at once — the outdoor buffer plus
    // the inside of every cut level — name every region and sense every currently-
    // loaded map marker. Goes through the chart-reveal sweep like any other bulk
    // charting, so it grows in the next time the world map opens. Markers that
    // haven't streamed in yet aren't sensed; they discover on their usual path.
    public void RevealEverything()
    {
        if (_world == null || _textures == null)
        {
            return;
        }
        ExplorationMask chart = ChartExploration;
        if (chart == null)
        {
            return;
        }
        BeginChartReveal();
        System.Array.Fill(chart.EnsureOutdoor(_textures.ExplorationBufferSize), byte.MaxValue);
        _cutaway.ChartEverything(chart);
        WorldState ws = _world.WorldState;
        foreach (RegionData region in ws.RegionColumns.Keys)
        {
            _world.DiscoverRegion(region);
        }
        RebuildExplorationDisplay();
        PrepareChartReveal();
        Player player = _world.player;
        if (player != null)
        {
            UpdateMarkerDiscovery(player.GlobalPosition);
        }
        _textures.Flush();
        _cutaway.Flush();
    }

    // Diagnostic (`debug_minimap_probe`): print what the shader's height-derived terms
    // see, at the world map's zoom. `screenWidthPixels` is the on-screen width the
    // world map panel occupies, used to convert per-texel rise into the fwidth the
    // contour anti-aliasing reads.
    public string FormatHeightStats(float screenWidthPixels)
    {
        if (_textures == null)
        {
            return "debug_minimap_probe: no active world.";
        }
        // WorldMapScreen's whole-world framing, less its panel margin.
        Vector2 extent = ExtentMeters;
        float viewRadius = (extent.X + extent.Y) * 0.5f * Mathf.Sqrt2 * 0.5f;
        float metersPerScreenPixel = viewRadius * 2f / Mathf.Max(screenWidthPixels, 1f);
        return _textures.FormatHeightStats(ActiveReferenceElevationY, metersPerScreenPixel);
    }

    // Mirror the camera's cutaway state — the minimap and the camera should
    // never disagree about whether we're "indoors". This means the player's
    // Map button (CameraDown → ToggleClipAlways) toggles both at once. The cut
    // level is the camera's manual one, so the map opens where its cut would.
    private void UpdateMode(Vector3 playerPos)
    {
        GameCamera cam = _world.Camera;
        bool indoor = cam != null && cam.IsIndoorMode;
        _mode = indoor ? EMinimapMode.Indoor : EMinimapMode.Outdoor;
        _cutLevel = GameCamera.ManualCutLevel(playerPos.Y);
    }

    private MinimapLos BuildLos()
    {
        return new MinimapLos(losEnabled, losEyeHeightMeters, losForgivenessMeters, losMarchStepMeters, losFogFullBlockMeters);
    }

    // Reveal-driven map-marker discovery, run each reveal tick. For every live
    // marker: mark it Sensed ("?" on the maps) once the outdoor fog has cleared
    // over its position, then — in Proximity mode — Identified once the player is
    // Perception / Interaction identify happen off-loop
    // (sibling Discoverable / host call). Gated on the chart's OUTDOOR mask
    // regardless of mode — markers are outdoor landmarks.
    private void UpdateMarkerDiscovery(Vector3 playerPos)
    {
        if (_markers.Count == 0)
        {
            return;
        }
        SimState sim = _world?.WorldState?.SimState;
        if (sim == null)
        {
            return;
        }
        byte[] outdoor = ChartExploration?.Outdoor;
        foreach (MapMarker marker in _markers)
        {
            Vector3 pos = marker.WorldPosition;
            EMapMarkerLevel known = sim.GetMarkerLevel(pos);
            if (known < EMapMarkerLevel.Sensed && _textures.IsRevealed(outdoor, pos))
            {
                sim.RecordMarker(pos, EMapMarkerLevel.Sensed, marker);
                known = EMapMarkerLevel.Sensed;
            }
            if (known == EMapMarkerLevel.Sensed
                && marker.IdentifyMode == EMapMarkerIdentifyMode.Proximity
                && marker.IdentifyRadius > 0f)
            {
                Vector3 flat = pos - playerPos;
                flat.Y = 0f;
                if (flat.LengthSquared() <= marker.IdentifyRadius * marker.IdentifyRadius)
                {
                    sim.RecordMarker(pos, EMapMarkerLevel.Identified, marker);
                }
            }
        }
    }

    // Captures the active textures + per-state uniforms into the live
    // (B) snapshot every frame. When mode or cut level changes, copies
    // the previous B → A and resets _stateTransition to 0 so the shader
    // fades from old to new over ~0.3s.
    private void UpdateStateTransition(double delta)
    {
        StateSnapshot live = CaptureState(_mode);
        bool changed = !_stateInitialized
            || _mode != _lastCapturedMode
            || (_mode == EMinimapMode.Indoor && _cutLevel != _lastCapturedCutLevel);
        if (changed)
        {
            // First-ever capture skips the fade — start fully on B.
            _stateA = _stateInitialized ? _stateB : live;
            _stateB = live;
            _stateTransition = _stateInitialized ? 0f : 1f;
            _stateInitialized = true;
            _lastCapturedMode = _mode;
            _lastCapturedCutLevel = _cutLevel;
        }
        else
        {
            _stateB = live;
            float t = 1f - Mathf.Exp(-StateLerpRate * (float)delta);
            _stateTransition = Mathf.Lerp(_stateTransition, 1f, t);
        }
    }

    // How `mode` cuts the map right now, whichever mode the game itself is in — the
    // world map switches between the two on its own.
    public StateSnapshot CaptureState(EMinimapMode mode)
    {
        if (mode == EMinimapMode.Outdoor || _cutaway == null)
        {
            return new StateSnapshot { CutHeight = UncutHeight };
        }
        MinimapCutaway.Layer layer = _cutaway.EnsureLayer(_cutLevel);
        return new StateSnapshot
        {
            CutTexture = layer.CellTexture,
            CutExploration = layer.ExplorationTexture,
            CutHeight = MinimapCutaway.CutSurfaceY(_cutLevel) - HeightBias,
        };
    }

    // Reveal radius = effective vision range × multiplier. Same value for outdoor
    // and indoor — the player perceives the same distance regardless of which mode
    // the minimap renders. EStat.Vision does not move it: Vision is a perception
    // RATE (PlayerPerception), and the sightline cap it shares with this is fixed.
    public float ComputeRevealRadius()
    {
        float multiplier = revealMultiplier;
        Player player = _world?.player;
        float visionRange = player?.data?.visionRange ?? DefaultVisionRange;
        if (player?.IsBirdsEye ?? false)
        {
            multiplier *= birdsEyeRevealMultiplier;
        }
        return visionRange * multiplier;
    }

    // The reveal distance the player can currently chart, for the adaptive minimap
    // zoom: the max reveal radius (already vision-stat scaled) dimmed by the global
    // time-of-day sun brightness and by the local painted fog at the player. NOT
    // floored here — the Hud applies viewRevealMargin and then floors the resulting
    // view radius at minViewRadiusMeters, so the floor bounds the true on-screen
    // radius rather than this pre-margin reveal distance.
    public float ComputeVisibleRevealRadiusMeters()
    {
        float radius = ComputeRevealRadius() * DaylightFactor01();
        // Local painted fog shortens how far it charts: in fog this thick the
        // sightline is limited to losFogFullBlockMeters (matches the reveal
        // viewshed's fog model, fog01 · d / F = 1). Fog is the ONE local sample
        // left; it only flickers at a fog-volume edge (swamp pools), and the Hud
        // zoom damp-lerp eases that crossing — unlike a per-frame local LIGHT
        // sample (canopy-dappled) which is why brightness now comes from the sky.
        WorldState ws = _world?.WorldState;
        Player player = _world?.player;
        if (ws != null && player != null && losFogFullBlockMeters > 0f)
        {
            Vector3 pos = player.GlobalPosition;
            int fx = Mathf.FloorToInt(pos.X);
            int fy = Mathf.FloorToInt(pos.Y + GameCamera.EYE_HEIGHT);
            int fz = Mathf.FloorToInt(pos.Z);
            float fog01 = ws.GetFogWorld(fx, fy, fz) / 255f;
            if (fog01 > 0f)
            {
                radius = Mathf.Min(radius, losFogFullBlockMeters / fog01);
            }
        }
        return radius;
    }

    // Global time-of-day sun/moon brightness in [0,1] — SkyController's blended
    // primary intensity (day-side ↔ night-side by NightT) normalized by the day
    // base. Unlike a locally-sampled light it doesn't flicker as the player walks
    // under canopy, so the zoom stays stable. Night-vision gear lifts it toward
    // full brightness (same darkness relief the perception system applies to
    // sight — NightVision 1.85 = 85% relief), so scouting at night with the gear
    // keeps the map zoomed out.
    private float DaylightFactor01()
    {
        SkyController sky = SkyController.Current;
        if (sky == null)
        {
            return 1f;
        }
        float dayBase = _world?.SimData?.dayIntensityBase ?? 2f;
        float sun01 = Mathf.Clamp(sky.CurrentPrimaryIntensity / Mathf.Max(dayBase, 0.001f), 0f, 1f);
        Player player = _world?.player;
        if (player != null)
        {
            float nightVisionRelief = Mathf.Clamp(player.ComposeStat(EStat.NightVision) - 1f, 0f, 1f);
            sun01 = PlayerPerception.AmplifyLight(sun01, nightVisionRelief);
        }
        return sun01;
    }

    // Glide the reference elevation toward its target. First call snaps so
    // the very first frame doesn't lerp from 0; subsequent calls damp toward
    // the target. Outdoor target moves continuously with the player so the
    // lerp is invisible there; indoor target jumps at slice boundaries and
    // the lerp visibly glides between them, preventing pop in the per-pixel
    // above/below classification.
    private void UpdateReferenceElevationLerp(double delta)
    {
        float target = ComputeReferenceElevationTarget();
        if (!_referenceInitialized)
        {
            _smoothedReferenceY = target;
            _referenceInitialized = true;
            return;
        }
        float t = 1f - Mathf.Exp(-ReferenceLerpRate * (float)delta);
        _smoothedReferenceY = Mathf.Lerp(_smoothedReferenceY, target, t);
    }

    private void OnChunkLoaded(Vector3I coord)
    {
        using var _prof = Profiler.Sample("Minimap.ChunkSurface");
        ChunkState chunk = _world.WorldState.GetChunk(coord);
        if (chunk == null)
        {
            return;
        }
        MinimapData.GenerateSurfaceRow(chunk, _surfaceCells, HeightBias);
        _textures.ApplyChunkSurface(coord, _surfaceCells);
    }

    // Picks up anything added to the world since the last full pass.
    private void OnChunkEntitiesLoaded(Vector3I coord)
    {
        using var _prof = Profiler.Sample("Minimap.StampBlockers");
        StampBlockers(coord);
    }

    // Every prop in the world that stops a body, read off the entity DATA: most of a
    // region's props have no node while its map is open. Also drops what has been
    // broken or moved since, so the world map runs it as it opens.
    public void RebuildBlockers()
    {
        if (_world == null)
        {
            return;
        }
        _textures.ClearBlocked();
        foreach (Vector3I coord in _world.WorldState._entities.Keys)
        {
            StampBlockers(coord);
        }
    }

    private void StampBlockers(Vector3I coord)
    {
        if (!_world.WorldState._entities.TryGetValue(coord, out List<EntitySimState> entities))
        {
            return;
        }
        foreach (EntitySimState state in entities)
        {
            if (IsLastingBlocker(state))
            {
                StampBlocker(state);
            }
        }
    }

    // What moves, or opens to let you by, is not part of the land.
    private static bool IsLastingBlocker(EntitySimState state)
    {
        if (state is IBreakableSimState { Break.Broken: true })
        {
            return false;
        }
        return state is not (MobSimState or LootSimState or BoatSimState or DoorSimState or TrapdoorSimState);
    }

    // Each collider marks the columns it covers, where it is in the way of a body
    // standing on the mapped surface: not one buried under it (a cave's props), not
    // one overhead, not one low enough to step over.
    private void StampBlocker(EntitySimState state)
    {
        foreach (BlockerFootprint footprint in GetBlockerFootprints(state))
        {
            foreach (Vector2I column in footprint.Columns)
            {
                if (_textures.TryGetStandHeight(column, out int standY)
                    && footprint.Top > standY + blockerMinHeight
                    && footprint.Bottom < standY + blockerHeadroom)
                {
                    _textures.StampBlocked(column);
                }
            }
        }
    }

    private BlockerFootprint[] GetBlockerFootprints(EntitySimState state)
    {
        if (_blockerFootprints.TryGetValue(state, out BlockerFootprint[] cached))
        {
            return cached;
        }
        var pose = new Transform3D(
            new Basis(Vector3.Up, state.RotationY).Scaled(Vector3.One * state.Scale), state.WorldPosition);
        PropFootprint.Shape[] shapes = GetBlockerShapes(state.Scene);
        var footprints = new BlockerFootprint[shapes.Length];
        for (int i = 0; i < shapes.Length; i++)
        {
            shapes[i].Rasterize(pose, _footprintColumns);
            shapes[i].RasterizeThin(pose, _footprintColumns);
            Aabb bounds = shapes[i].BoundsAt(pose);
            footprints[i] = new BlockerFootprint(_footprintColumns.ToArray(), bounds.Position.Y, bounds.End.Y);
        }
        _blockerFootprints[state] = footprints;
        return footprints;
    }

    private PropFootprint.Shape[] GetBlockerShapes(PackedScene scene)
    {
        if (scene == null)
        {
            return System.Array.Empty<PropFootprint.Shape>();
        }
        if (_blockerShapes.TryGetValue(scene, out PropFootprint.Shape[] cached))
        {
            return cached;
        }
        var shapes = new List<PropFootprint.Shape>();
        foreach (PropCollider collider in PropColliderCache.GetColliders(scene))
        {
            PropFootprint.Shape shape = collider.Steppable ? null : PropFootprint.FromCollider(collider);
            if (shape != null)
            {
                shapes.Add(shape);
            }
        }
        PropFootprint.Shape[] result = shapes.ToArray();
        _blockerShapes[scene] = result;
        return result;
    }

    // Lowest and highest land, in the textures' biased space, over a region's chunk
    // columns (null = the whole world).
    public Vector2 ComputeLandHeightRange(HashSet<Vector2I> chunkColumns)
        => _textures?.ComputeLandHeightRange(chunkColumns) ?? Vector2.Zero;

    // 64×1 LUT — 1px tall is enough; the shader samples with NEAREST on the
    // X axis to pick by tile id. Built once at Initialize; the catalog is
    // authored, not mutated at runtime.
    //
    // Cells store a resolved atlas LAYER, so the LUT is per layer — but the
    // colour is a per-BLOCK property. Each block paints its colour into every
    // layer it wears, so a block's side tile is coloured for wall cells too.
    // WallSlotIndex paints the authored wall color; unauthored slots stay
    // magenta as a sanity-check.
    // The category -> colour table, split out from the texture build so
    // `block_check` can dump it. Five entries and nothing else: the map used to
    // resolve a colour per ATLAS LAYER off each block, which meant blocks
    // sharing a texture fought over one slot (all six water types collapsed to
    // whichever the catalog listed last) and every shared layer needed its own
    // authored fallback or it went grey. None of that exists now — a block
    // names a category, a category names a colour.
    public Color[] BuildCategoryLutTable()
    {
        var table = new Color[BlockCatalog.MAX_ATLAS_LAYERS];
        for (int i = 0; i < table.Length; i++)
        {
            // Anything outside the enum is a bug, and magenta says so.
            table[i] = new Color(1f, 0f, 1f);
        }
        table[(int)EMinimapCategory.Terrain] = terrainColor;
        table[(int)EMinimapCategory.Stone] = stoneColor;
        table[(int)EMinimapCategory.Water] = waterColor;
        table[(int)EMinimapCategory.Road] = roadColor;
        table[(int)EMinimapCategory.Prop] = propColor;
        return table;
    }

    private Texture2D BuildTileLutTexture()
    {
        const int W = BlockCatalog.MAX_ATLAS_LAYERS;
        Color[] table = BuildCategoryLutTable();
        byte[] pixels = new byte[W * 4];
        for (int i = 0; i < W; i++)
        {
            Color c = table[i];
            pixels[i * 4 + 0] = (byte)Mathf.Clamp((int)(c.R * 255f), 0, 255);
            pixels[i * 4 + 1] = (byte)Mathf.Clamp((int)(c.G * 255f), 0, 255);
            pixels[i * 4 + 2] = (byte)Mathf.Clamp((int)(c.B * 255f), 0, 255);
            pixels[i * 4 + 3] = (byte)Mathf.Clamp((int)(c.A * 255f), 0, 255);
        }
        Image img = Image.CreateFromData(W, 1, false, Image.Format.Rgba8, pixels);
        return ImageTexture.CreateFromImage(img);
    }

}
