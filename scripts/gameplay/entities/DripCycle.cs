using Godot;

// One drip, over and over: the drop is released, and when it lands the splash
// bursts and the sound plays; then a random wait. Lives inside a looping Fx
// scene; the node's origin is the floor the drop lands on.
//
// GPU particles cannot report when a particle lands, so the landing is timed
// from the drop's height and its process material's gravity, and the drop's
// lifetime is set to that fall so it vanishes on impact.
//
// The particle systems and the sound are children of THIS node, not of the Fx,
// so the Fx doesn't start them all at once; each is a one-shot restarted here.
[GlobalClass]
public partial class DripCycle : Node3D
{
    // One-shot, emitting off, placed at the release height above the floor.
    [Export] private GpuParticles3D _drop;
    // One-shot, emitting off, at the floor.
    [Export] private GpuParticles3D _splash;
    [Export] private AudioStreamPlayer3D _sound;

    // How far below the rock the drop is released when the ceiling is lower
    // than the drop's authored height.
    [Export(PropertyHint.Range, "0,1,0.05")] private float _ceilingInset = 0.2f;

    // Seconds between one drop landing and the next being released.
    [Export(PropertyHint.Range, "0,60,0.1")] private float _gapMin = 1.5f;
    [Export(PropertyHint.Range, "0,60,0.1")] private float _gapMax = 6f;

    // Rock between the landing and the listener: within this many metres of
    // the same height the drip is heard muffled (a wall, a bend in the
    // passage); farther above or below it is a different level and is silent.
    [Export(PropertyHint.Range, "0,20,0.5")] private float _muffleVerticalReach = 3f;
    // The muffled sound: quieter than the authored player, and through a
    // low-passed bus. Not the player's own attenuation filter — that scales
    // with distance and does next to nothing to a drip a few metres away.
    [Export(PropertyHint.Range, "-40,0,0.5")] private float _muffledVolumeDb = -12f;
    [Export] private StringName _muffledBus = "World3DMuffled";

    // Where the line to the listener is drawn from and to — off the floor, and
    // about head height — so neither end starts inside the voxel it stands on.
    private static readonly Vector3 LandingEar = new Vector3(0f, 0.5f, 0f);
    private static readonly Vector3 ListenerEar = new Vector3(0f, 1.5f, 0f);

    private float _clearVolumeDb;
    private StringName _clearBus;
    private double _fallSeconds;
    private double _timer;
    private bool _falling;

    public override void _Ready()
    {
        float gravity = _drop?.ProcessMaterial is ParticleProcessMaterial pm ? -pm.Gravity.Y : 0f;
        if (gravity <= 0f || _splash == null || _sound == null)
        {
            GD.PushError($"DripCycle '{Owner?.SceneFilePath}': needs a drop with downward gravity, a splash and a sound");
            SetProcess(false);
            return;
        }
        float height = ClampToCeiling(_drop.Position.Y);
        _drop.Position = new Vector3(_drop.Position.X, height, _drop.Position.Z);
        _fallSeconds = Mathf.Sqrt(2f * height / gravity);
        _drop.Lifetime = _fallSeconds;
        _clearVolumeDb = _sound.VolumeDb;
        _clearBus = _sound.Bus;
        // A wait first, so drips that stream in together don't land in unison.
        _timer = RollGap();
    }

    public override void _Process(double delta)
    {
        _timer -= delta;
        if (_timer > 0.0)
        {
            return;
        }
        if (_falling)
        {
            _splash.Restart();
            PlayHeard();
            _falling = false;
            _timer = RollGap();
            return;
        }
        _drop.Restart();
        _falling = true;
        _timer = _fallSeconds;
    }

    // Decided once per landing: a drip is a single short sound, so nothing is
    // gained by re-checking while it plays.
    private void PlayHeard()
    {
        Player player = Sim.Current?.player;
        WorldState ws = Sim.Current?.WorldState;
        bool muffled = false;
        if (player != null && ws != null)
        {
            Vector3 landing = GlobalPosition;
            Vector3 listener = player.GlobalPosition;
            if (landing.DistanceTo(listener) > _sound.MaxDistance)
            {
                return;
            }
            if (SoundOcclusion.IsBlocked(ws, landing + LandingEar, listener + ListenerEar))
            {
                if (Mathf.Abs(listener.Y - landing.Y) > _muffleVerticalReach)
                {
                    return;
                }
                muffled = true;
            }
        }
        _sound.VolumeDb = muffled ? _clearVolumeDb + _muffledVolumeDb : _clearVolumeDb;
        _sound.Bus = muffled ? _muffledBus : _clearBus;
        _sound.Play();
    }

    private double RollGap() => GD.RandRange(_gapMin, Mathf.Max(_gapMin, _gapMax));

    // The first solid voxel above the floor is the ceiling; the drop is never
    // released inside it.
    private float ClampToCeiling(float height)
    {
        WorldState ws = Sim.Current?.WorldState;
        if (ws == null)
        {
            return height;
        }
        Vector3 floor = GlobalPosition;
        int wx = Mathf.FloorToInt(floor.X);
        int wz = Mathf.FloorToInt(floor.Z);
        int floorTop = Mathf.FloorToInt(floor.Y);
        int reach = Mathf.CeilToInt(height + _ceilingInset);
        for (int y = floorTop; y <= floorTop + reach; y++)
        {
            if (Blocks.IsSolid(ws.GetBlockWorld(wx, y, wz)))
            {
                return Mathf.Max(0.1f, Mathf.Min(height, y - floor.Y - _ceilingInset));
            }
        }
        return height;
    }
}
