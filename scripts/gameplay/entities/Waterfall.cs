using System.Collections.Generic;
using Godot;

// A cascade: the falling ribbon of water, the spray at either end of it, and the
// loop of noise it makes at the bottom. The drop is air, so there is no
// collision and no path blocking, and the player falls through it. The one
// thing to interact with is the plunge pool (WaterfallDrink, a child).
//
// Each tier is a scene rooted here (WaterfallTierData.scene, inheriting
// scenes/interactives/waterfalls/waterfall.tscn). Falls are FOUND, not placed,
// so the scene is picked by height at spawn and only the geometry is built in
// code: the sheet mesh, where the spray and the ambience sit, the drink box.
[GlobalClass]
public partial class Waterfall : Node3D, IWorldEntity, IClipAnchored
{
    [Export] private MeshInstance3D _sheet;
    // Optional: a tier with no ambience leaves it out.
    [Export] private AudioStreamPlayer3D _audio;
    // Optional: freed at spawn when WaterfallData authors no drink.
    [Export] private WaterfallDrink _drink;

    // The ribbon's surface, on shaders/waterfall.gdshader. Null draws no sheet.
    [Export] private Material _sheetMaterial;

    // The drawdown run, on shaders/waterfall_drawdown.gdshader. A second material
    // rather than a second look: it is the same shading code, and the two exist
    // only because they SORT in opposite directions around the pool — the sheet
    // writes depth and draws before it, this composites over it and writes none.
    // render_mode cannot vary per material, so it cannot be one shader.
    //
    // Their shader parameters are therefore the same tuning twice over and have
    // to be edited together. Null just costs the fall its drawdown.
    [Export] private Material _drawdownMaterial;

    // How much water the curtain is carrying, in metres of optical depth. The
    // sheet has no scene geometry behind it to measure against (unlike a pool,
    // which reads its depth off the depth buffer), so this authored thickness IS
    // what drives the Beer-Lambert extinction in the shader — raise it and the
    // fall goes from a translucent veil to a solid white-green wall.
    [Export(PropertyHint.Range, "0.05,4,0.05")] private float _sheetThickness = 0.5f;

    // Whitewater coverage over the sheet, 0..1. Turbulent big falls are mostly
    // foam; a trickle is mostly clear water.
    [Export(PropertyHint.Range, "0,1,0.01")] private float _foam = 0.5f;

    // Spray thrown off the LIP, where the water leaves the ground and starts to
    // break up. Instanced along the top edge of the sheet.
    [Export] private PackedScene _lipFx;

    // Mist and splash at the LANDING. Instanced along the bottom edge. This is
    // what hides the seam where the ribbon meets the pool, so it should read as
    // a plume rather than a thin puff.
    [Export] private PackedScene _baseFx;

    // Spacing of spray emitters along the lip and the landing line. A five-wide
    // sheet wants more than one plume, and a one-wide sheet wants exactly one;
    // spacing rather than a count is what makes both fall out of the same rule.
    [Export(PropertyHint.Range, "1,16,0.5")] private float _metersPerEmitter = 3f;

    // Hard cap on emitters per edge, so a freak 40-column sheet can't spawn
    // forty particle systems.
    [Export(PropertyHint.Range, "1,8,1")] private int _maxEmittersPerEdge = 4;

    // The cutaway is decided at the LANDING, not at the node's own origin up on
    // the lip. A cascade spans everything between the two, and the sheet already
    // cuts itself per fragment, so the only question left for the node is whether
    // any of the fall is under the ceiling at all — which is a question about its
    // base. Anchored at the lip instead, a fall whose top poked above the cut
    // vanished entirely, taking the part below the ceiling with it.
    public float ClipAnchorY => _clipAnchorY;

    private float _clipAnchorY;

    // How often the earshot check runs. The ambience is a single looping stream
    // per site and a site can sit at the far edge of the loaded radius, so it is
    // worth pausing rather than mixing at -inf; a fifth of a second is invisible
    // through the distance attenuation. Matches ChunkAmbienceSpawner.
    private const float EARSHOT_SWEEP_SEC = 0.2f;
    // Hysteresis past MaxDistance before pausing, so a player loitering exactly
    // at the attenuation edge doesn't thrash the stream.
    private const float EARSHOT_SLACK = 4f;

    private float _earshot;
    private double _sweepAccumSec;

    public void OnSpawned(Sim sim) { }

    public static Waterfall Create(Sim sim, WaterfallSimState data)
    {
        WaterfallData style = sim.SimData?.waterfalls;
        WaterfallTierData tier = style?.TierFor(data.FallHeight);
        // ShouldSpawn already refuses these, but CreateEntity is reachable from
        // paths that don't consult it (editor placement, respawn), and a fall
        // with no authored tier has nothing to be.
        if (tier?.scene == null) { return null; }
        var instance = tier.scene.Instantiate<Waterfall>();
        // Before AddChild, like every other entity — _Ready reads the transform.
        data.SeatTransform(instance);
        instance.Build(data, style);
        sim.AddChild(instance);
        return instance;
    }

    private void Build(WaterfallSimState data, WaterfallData style)
    {
        _clipAnchorY = data.BottomY;
        BuildSheet(data, style);
        SpawnEdgeFx(data, style, _lipFx, top: true);
        SpawnEdgeFx(data, style, _baseFx, top: false);
        PlaceAudio(data, style);
        PlaceDrink(data, style);
        // The only thing _Process does is the earshot sweep, so a silent fall
        // stays out of the process list entirely.
        SetProcess(_audio != null);
    }

    private void BuildSheet(WaterfallSimState data, WaterfallData style)
    {
        if (_sheet == null) { return; }
        WaterfallMesh sheet = _sheetMaterial != null ? WaterfallMeshBuilder.Build(data, style) : default;
        if (sheet.Mesh == null)
        {
            FreeChild(_sheet);
            _sheet = null;
            return;
        }
        _sheet.Mesh = sheet.Mesh;
        // Per SURFACE, not a MaterialOverride: the sheet and the drawdown run
        // the same shading but sort in opposite directions around the pool,
        // which is a render_mode difference and so a different material. Still
        // one MeshInstance3D, because the instance uniforms below are per
        // instance and both surfaces want the same ones.
        _sheet.SetSurfaceOverrideMaterial(sheet.SheetSurface, _sheetMaterial);
        if (sheet.DrawdownSurface >= 0)
        {
            _sheet.SetSurfaceOverrideMaterial(sheet.DrawdownSurface, _drawdownMaterial);
        }
        // Per-instance rather than per-tier materials, so every fall in the
        // world shares one material and still carries its own weight.
        _sheet.SetInstanceShaderParameter("sheet_thickness", _sheetThickness);
        _sheet.SetInstanceShaderParameter("sheet_foam", _foam);
        _sheet.SetInstanceShaderParameter("fall_top_y", data.TopY);
        _sheet.SetInstanceShaderParameter("fall_bottom_y", data.BottomY);
        _sheet.SetInstanceShaderParameter("drawdown_length", style.drawdownLength);
    }

    // Spray along one horizontal edge of the sheet. Emitters are spaced along the
    // edge rather than counted, so a one-column trickle gets a single puff and a
    // wide curtain mists along its whole width from the same authored rule.
    private void SpawnEdgeFx(WaterfallSimState data, WaterfallData style, PackedScene scene, bool top)
    {
        if (scene == null) { return; }
        List<Vector3> edge = EdgePositions(data, style, top);
        if (edge.Count == 0) { return; }

        int count = Mathf.Clamp(
            Mathf.RoundToInt(edge.Count / Mathf.Max(_metersPerEmitter, 1f)),
            1, Mathf.Max(_maxEmittersPerEdge, 1));
        for (int i = 0; i < count; i++)
        {
            // Centres of `count` equal slices of the edge, so the emitters sit
            // inside the sheet instead of one hanging off each end.
            int index = Mathf.Min((int)((i + 0.5f) / count * edge.Count), edge.Count - 1);
            Fx.Create(scene, this, edge[index] - data.WorldPosition);
        }
    }

    // The two ends of the sheet as world positions: the lip the water leaves,
    // and where the jet meets the pool. The landing is offset out from the lip
    // by the same reach the sheet is swept with, so the plume sits under the
    // falling water rather than against the wall behind it.
    public static List<Vector3> EdgePositions(WaterfallSimState data, WaterfallData style, bool top)
    {
        var positions = new List<Vector3>();
        foreach (WaterfallLip lip in data.Lips)
        {
            var pour = new Vector3(lip.DirX, 0f, lip.DirZ);
            Vector3 edge = new Vector3(lip.X + 0.5f, data.TopY, lip.Z + 0.5f) - pour * 0.5f;
            positions.Add(top
                ? edge
                : new Vector3(edge.X, data.BottomY, edge.Z)
                    + pour * style.ReachFor(data.FallHeight + Mathf.Max(style.landingDepth, 0f)));
        }
        // Stable left-to-right order, so the spacing below picks a spread along
        // the edge rather than whatever order the lips were measured in.
        positions.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Z.CompareTo(b.Z));
        return positions;
    }

    private List<Vector3> LandingLocal(WaterfallSimState data, WaterfallData style)
    {
        List<Vector3> landing = EdgePositions(data, style, top: false);
        for (int i = 0; i < landing.Count; i++)
        {
            landing[i] -= data.WorldPosition;
        }
        return landing;
    }

    private void PlaceDrink(WaterfallSimState data, WaterfallData style)
    {
        if (_drink == null) { return; }
        if (!_drink.Fit(style, LandingLocal(data, style)))
        {
            FreeChild(_drink);
            _drink = null;
        }
    }

    // The plunge pool is where a waterfall is loud, so the one ambience source
    // sits at the middle of the landing line rather than at the entity origin up
    // on the lip.
    private void PlaceAudio(WaterfallSimState data, WaterfallData style)
    {
        if (_audio == null) { return; }
        List<Vector3> landing = LandingLocal(data, style);
        if (_audio.Stream == null || landing.Count == 0)
        {
            FreeChild(_audio);
            _audio = null;
            return;
        }
        Vector3 centre = Vector3.Zero;
        foreach (Vector3 p in landing) { centre += p; }
        _audio.Position = centre / landing.Count;
        _earshot = _audio.MaxDistance + EARSHOT_SLACK;
    }

    // Build runs before the instance is in the tree, so QueueFree has no tree to
    // queue on.
    private void FreeChild(Node child)
    {
        RemoveChild(child);
        child.Free();
    }

    // The entity is built before it is added to the world (its transform has to
    // be seated first), and a player cannot start playing until it is in the
    // tree — so the loop starts here rather than where it is created. Play then
    // pause, so the decoder is warm and the first audible frame when the player
    // walks into earshot doesn't pop.
    public override void _Ready()
    {
        if (_audio == null) { return; }
        _audio.Play();
        _audio.StreamPaused = true;
    }

    public override void _Process(double delta)
    {
        if (_audio == null) { return; }
        _sweepAccumSec += delta;
        if (_sweepAccumSec < EARSHOT_SWEEP_SEC) { return; }
        _sweepAccumSec = 0.0;

        Player player = Sim.Current?.player;
        if (player == null) { return; }
        bool inEarshot = _audio.GlobalPosition.DistanceSquaredTo(player.GlobalPosition) <= _earshot * _earshot;
        if (_audio.StreamPaused == inEarshot)
        {
            _audio.StreamPaused = !inEarshot;
        }
    }
}
