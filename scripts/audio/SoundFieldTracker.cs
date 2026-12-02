using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;

// Keeps one sound source's SoundPropagation field ready for the moment the
// listener can hear it, and holds none the rest of the time.
//
// The field is built once the listener is within `range + prefetchMargin` in a
// straight line, so it is already there when they cross into earshot — a drip
// that lands in the frames between crossing the range and the flood finishing
// would otherwise be decided with no field. The path is never shorter than the
// line, so nothing past `range` is audible and the margin is pure lead time.
// It is dropped a little past that again, and rebuilt when a voxel write lands
// inside it (a door, a bomb wall).
//
// The owner ticks it from its own _Process and asks TryPathMetres when it needs
// an answer; Attach / Detach bracket the voxel-change subscription.
public sealed class SoundFieldTracker
{
    // How often the reach is re-checked. At the player's 7 m/s this is under
    // 2 m of travel, well inside any sensible margin.
    private const double SWEEP_SEC = 0.25;
    // Hysteresis past the build distance before a field is dropped.
    private const float HOLD_SLACK = 4f;

    private readonly float _range;
    private readonly float _prefetchMargin;

    private Sim _sim;
    private SoundPropagation.Field _field;
    private Task<SoundPropagation.Field> _pending;
    private Vector3 _builtAt;
    private bool _dirty;
    private double _sweep = SWEEP_SEC;

    // `range` bounds the path, in metres: past it the source is silent.
    public SoundFieldTracker(float range, float prefetchMargin)
    {
        _range = range;
        _prefetchMargin = prefetchMargin;
    }

    public void Attach(Sim sim)
    {
        Detach();
        _sim = sim;
        if (_sim != null)
        {
            _sim.onVoxelsChanged += OnVoxelsChanged;
        }
    }

    public void Detach()
    {
        if (_sim != null)
        {
            _sim.onVoxelsChanged -= OnVoxelsChanged;
            _sim = null;
        }
        Drop();
    }

    // `source` and `listener` are the points sound leaves and arrives at (ears,
    // not feet). `wanted` false drops the field — a source that isn't sounding
    // needs none.
    public void Tick(double delta, Vector3 source, Vector3 listener, bool wanted)
    {
        PollPending();
        _sweep += delta;
        if (_sweep < SWEEP_SEC)
        {
            return;
        }
        _sweep = 0.0;

        WorldState ws = _sim?.WorldState;
        if (!wanted || ws == null)
        {
            Drop();
            return;
        }
        bool holding = _field != null || _pending != null;
        float keep = _range + _prefetchMargin + (holding ? HOLD_SLACK : 0f);
        if (source.DistanceTo(listener) > keep)
        {
            Drop();
            return;
        }
        if (_pending == null && (_field == null || _dirty))
        {
            Build(ws, source);
        }
    }

    // False when there is no field yet — the caller should treat that as
    // silence, never as clear air. Otherwise the air-path metres to the
    // listener, +∞ when sound cannot reach them within range.
    public bool TryPathMetres(Vector3 listener, out float metres)
    {
        metres = float.PositiveInfinity;
        if (_field == null)
        {
            return false;
        }
        Vector3I cell = CellOf(listener);
        // The cell under the ears too, so a listener whose head pokes into a
        // low ceiling still reads the room they stand in.
        metres = Mathf.Min(_field.MetresAt(cell), _field.MetresAt(cell + Vector3I.Down));
        return true;
    }

    public bool TryArrivalDirection(Vector3 listener, int steps, out Vector3 direction)
    {
        direction = Vector3.Zero;
        return _field != null && _field.TryArrivalDirection(CellOf(listener), steps, out direction);
    }

    private void PollPending()
    {
        if (_pending == null || !_pending.IsCompleted)
        {
            return;
        }
        if (_pending.IsCompletedSuccessfully)
        {
            _field = _pending.Result;
        }
        else
        {
            GD.PushError($"SoundFieldTracker: flood failed: {_pending.Exception?.GetBaseException().Message}");
        }
        _pending = null;
    }

    // Gather reads the live world, so it stays on the main thread; only the
    // flood goes to a worker.
    private void Build(WorldState ws, Vector3 source)
    {
        _dirty = false;
        _builtAt = source;
        SoundPropagation.Grid grid = SoundPropagation.Gather(ws, CellOf(source), _range);
        _pending = Task.Run(() => SoundPropagation.Flood(grid));
    }

    private void Drop()
    {
        _field = null;
        // An in-flight flood finishes on its own and is never read.
        _pending = null;
        _dirty = false;
    }

    private void OnVoxelsChanged(List<Vector3I> cells)
    {
        if (_field == null && _pending == null)
        {
            return;
        }
        float reach = _range + 1f;
        foreach (Vector3I c in cells)
        {
            if (Mathf.Abs(c.X - _builtAt.X) <= reach && Mathf.Abs(c.Y - _builtAt.Y) <= reach
                && Mathf.Abs(c.Z - _builtAt.Z) <= reach)
            {
                _dirty = true;
                return;
            }
        }
    }

    private static Vector3I CellOf(Vector3 p)
    {
        return new Vector3I(Mathf.FloorToInt(p.X), Mathf.FloorToInt(p.Y), Mathf.FloorToInt(p.Z));
    }
}
