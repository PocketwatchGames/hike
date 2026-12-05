using System.Collections.Generic;
using Godot;

// Diegetic music: a piece played BY something in the world — a placed music
// source, the party at camp. Heard by how far the sound has to travel through
// air to the listener (AirPath, kept ready by an AirPathTracker),
// not by straight-line distance, so it
// carries over a low hill and out of a house's windows and doors but not down
// into a tunnel passing under that house.
//
// Volume: full within fullVolumeRadius of path, falling to nothing over
// falloffDistance. On top of that, a listener whose path is far longer than the
// straight line (path ÷ max(line, detourMinStraight) past maxDetourRatio) is cut
// off — the tunnel under the house is close in a straight line and a long way
// round, and that ratio is what says so.
//
// The stream plays through the scene's AudioStreamPlayer3D with Godot's own
// distance attenuation OFF; this node sets its volume, and places it along the
// direction the sound ARRIVES from, so music round a corner comes through the
// doorway.
//
// It has been playing all along: starting up mid-range resumes at the sim
// clock's position in the track rather than at its top.
[GlobalClass]
public partial class MusicEmitter : Node3D
{
    [Export] private AudioStreamPlayer3D _player;

    // What plays. A music source's placement sets it; the campfire authors it.
    [Export] public MusicTrackData track;

    // Whether the source is making sound at all. The campfire's party plays
    // only while camped; a placed source always.
    [Export] public bool sounding = true;

    [ExportGroup("Range")]
    [Export(PropertyHint.Range, "0,40,0.5")] public float fullVolumeRadius = 10f;
    [Export(PropertyHint.Range, "1,40,0.5")] public float falloffDistance = 20f;

    // Path ÷ straight line past which the listener is cut off, and the width of
    // the fade beyond it.
    [Export(PropertyHint.Range, "1,8,0.1")] public float maxDetourRatio = 2.5f;
    [Export(PropertyHint.Range, "0.1,4,0.1")] public float detourFadeWidth = 0.75f;
    // The straight line the ratio divides by never drops below this, so stepping
    // round a pillar a metre from the source doesn't read as a huge detour.
    [Export(PropertyHint.Range, "0,30,0.5")] public float detourMinStraight = 8f;

    [ExportGroup("Mix")]
    // Trim on top of the track's own volumeDb.
    [Export(PropertyHint.Range, "-40,6,0.5")] public float volumeDb = 0f;
    // Seconds for the gain to cover its whole range, so crossing a field cell or
    // a door opening never steps the volume.
    [Export(PropertyHint.Range, "0.05,4,0.05")] public float gainSmoothSeconds = 0.5f;
    // Where the listener's ears are, above the player's feet.
    [Export(PropertyHint.Range, "0,3,0.1")] public float listenerHeight = 1.2f;
    // Cells walked back down the field to find the arrival direction.
    [Export(PropertyHint.Range, "1,16,1")] public int arrivalTraceSteps = 6;
    // How far outside its reach the field is built ahead of the listener.
    [Export(PropertyHint.Range, "0,32,0.5")] public float prefetchMargin = 8f;

    private const float SOURCE_HEIGHT = 0.5f;
    private const float SILENT_GAIN = 0.001f;
    private const float DB_FLOOR = -80f;

    // Every emitter currently making sound, for the score to duck under.
    private static readonly HashSet<MusicEmitter> _audible = new();

    private AirPathTracker _tracker;
    private float _gain;
    private double _logAccum;

    // The loudest diegetic music the listener hears, 0..1.
    public static float LoudestGain()
    {
        float loudest = 0f;
        foreach (MusicEmitter e in _audible)
        {
            loudest = Mathf.Max(loudest, e._gain);
        }
        return loudest;
    }

    private float Reach => fullVolumeRadius + falloffDistance;

    public override void _Ready()
    {
        if (_player != null)
        {
            _player.AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.Disabled;
            _player.AttenuationFilterDb = 0f;
            _player.MaxDistance = 0f;
            _player.VolumeDb = DB_FLOOR;
        }
        _tracker = new AirPathTracker(Reach, prefetchMargin, AirPath.Medium.Sound);
        _tracker.Attach(Sim.Current);
    }

    public override void _ExitTree()
    {
        _tracker?.Detach();
        _audible.Remove(this);
    }

    public void SetSounding(bool value)
    {
        sounding = value;
    }

    public override void _Process(double delta)
    {
        Sim sim = Sim.Current;
        Player listener = sim?.player;
        if (_player == null || track?.stream == null || listener == null || sim.WorldState == null)
        {
            Silence(delta);
            return;
        }

        Vector3 ears = listener.GlobalPosition + Vector3.Up * listenerHeight;
        Vector3 source = SourcePoint();
        _tracker.Tick(delta, source, ears, sounding);
        float straight = source.DistanceTo(ears);

        float target = 0f;
        Vector3 arrival = (source - ears).Normalized();
        if (sounding && _tracker.TryPathMetres(ears, out float path))
        {
            target = GainFor(path, straight);
            if (_tracker.TryArrivalDirection(ears, arrivalTraceSteps, out Vector3 dir))
            {
                arrival = dir;
            }
            if (!float.IsPositiveInfinity(path))
            {
                arrival *= Mathf.Max(path, 1f);
            }
        }
        StepGain(target, delta);
        _player.GlobalPosition = ears + arrival;
        Apply();
        LogReading(delta, ears, straight, target);
    }

    private void LogReading(double delta, Vector3 ears, float straight, float target)
    {
        if (!sounding || !CVars.debugMusicEmitters.Value)
        {
            return;
        }
        _logAccum += delta;
        if (_logAccum < 1.0)
        {
            return;
        }
        _logAccum = 0.0;
        string pathText = "pending";
        if (_tracker.TryPathMetres(ears, out float path))
        {
            pathText = float.IsPositiveInfinity(path)
                ? "unreached"
                : $"{path:0.0}m ratio={path / Mathf.Max(straight, detourMinStraight):0.00}";
        }
        GD.Print($"[MusicEmitter] {track?.displayName} at {GlobalPosition.Round()}: path={pathText} straight={straight:0.0}m target={target:0.00} gain={_gain:0.00}");
    }

    private float GainFor(float path, float straight)
    {
        if (float.IsPositiveInfinity(path))
        {
            return 0f;
        }
        float t = Mathf.Clamp((path - fullVolumeRadius) / Mathf.Max(falloffDistance, 0.01f), 0f, 1f);
        float distanceGain = 1f - Mathf.SmoothStep(0f, 1f, t);
        float ratio = path / Mathf.Max(straight, detourMinStraight);
        float detourGain = 1f - Mathf.Clamp((ratio - maxDetourRatio) / detourFadeWidth, 0f, 1f);
        return distanceGain * detourGain;
    }

    // Where the sound leaves from: off the floor the node sits on, so the flood
    // doesn't start inside the floor voxel.
    private Vector3 SourcePoint()
    {
        return GlobalPosition + Vector3.Up * SOURCE_HEIGHT;
    }

    private void Silence(double delta)
    {
        StepGain(0f, delta);
        Apply();
    }

    private void StepGain(float target, double delta)
    {
        _gain = Mathf.MoveToward(_gain, target, (float)delta / gainSmoothSeconds);
    }

    private void Apply()
    {
        if (_player == null)
        {
            return;
        }
        if (_gain <= SILENT_GAIN)
        {
            _audible.Remove(this);
            if (_player.Playing)
            {
                _player.Stop();
            }
            _player.VolumeDb = DB_FLOOR;
            return;
        }
        _audible.Add(this);
        _player.VolumeDb = Mathf.LinearToDb(_gain) + (track?.volumeDb ?? 0f) + volumeDb;
        // Also restarts a non-looping stream when it ends: the piece goes round.
        if (!_player.Playing)
        {
            if (_player.Stream != track.stream)
            {
                _player.Stream = track.stream;
            }
            _player.Play(ClockPosition());
        }
    }

    // Where in the track the source is now, had it played since the run began.
    private float ClockPosition()
    {
        double length = track.stream.GetLength();
        Sim sim = Sim.Current;
        if (length <= 0.0 || sim == null)
        {
            return 0f;
        }
        return (float)(sim.GameTimeMs / 1000.0 % length);
    }
}
