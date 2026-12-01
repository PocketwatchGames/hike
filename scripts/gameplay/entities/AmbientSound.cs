using Godot;

// Plays an AmbientSoundSimState's looping Fx where it was placed. A continuous
// loop is suspended while the player is out of earshot, so a cave full of them
// at the edge of the loaded radius costs nothing to mix.
[GlobalClass]
public partial class AmbientSound : Node3D, IWorldEntity
{
    // Matches Waterfall / ChunkAmbienceSpawner: invisible through the distance
    // attenuation, and a hysteresis band so a listener at the edge can't thrash it.
    private const float EARSHOT_SWEEP_SEC = 0.2f;
    private const float EARSHOT_SLACK = 4f;

    private PackedScene _scene;
    private Fx _fx;
    private float _earshotSq;
    private double _sweepAccumSec;

    public void OnSpawned(Sim sim) { }

    public static AmbientSound Create(Sim sim, AmbientSoundSimState data)
    {
        if (data.Scene == null)
        {
            return null;
        }
        var instance = new AmbientSound();
        instance._scene = data.Scene;
        data.SeatTransform(instance);
        sim.AddChild(instance);
        return instance;
    }

    // Deferred: the entity is added while Sim is materializing a chunk, and an
    // Fx added from inside that AddChild is rejected (see scripts/utils/CLAUDE.md).
    public override void _Ready()
    {
        SetProcess(false);
        CallDeferred(MethodName.Activate);
    }

    private void Activate()
    {
        _fx = Fx.Create(_scene, this, Vector3.Zero);
        float range = _fx.AudibleRange();
        if (float.IsPositiveInfinity(range))
        {
            GD.PushError($"AmbientSound: '{_scene.ResourcePath}' has an audio player with no MaxDistance; it would be mixed from anywhere in the world");
            return;
        }
        // An Fx whose sound is played by a component of its own (DripCycle) has
        // no loop of its own to suspend.
        if (range <= 0f)
        {
            return;
        }
        float earshot = range + EARSHOT_SLACK;
        _earshotSq = earshot * earshot;
        _fx.SetSuspended(true);
        Sweep();
        SetProcess(true);
    }

    public override void _Process(double delta)
    {
        _sweepAccumSec += delta;
        if (_sweepAccumSec < EARSHOT_SWEEP_SEC)
        {
            return;
        }
        _sweepAccumSec = 0.0;
        Sweep();
    }

    private void Sweep()
    {
        Player player = Sim.Current?.player;
        if (player == null || !IsInstanceValid(_fx))
        {
            return;
        }
        bool inEarshot = GlobalPosition.DistanceSquaredTo(player.GlobalPosition) <= _earshotSq;
        _fx.SetSuspended(!inEarshot);
    }
}
