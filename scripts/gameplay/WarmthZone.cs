using Godot;

// A heat source's reach: campfire, cookpot, torch, fire trap. It warms whoever
// the AIR can carry its heat to — measured as an air-path distance by an
// AirPath flood, so a wall keeps it on its own side and a doorway lets a
// weaker share round the corner.
//
// Two amounts, because they answer different questions:
//   • warmth lifts a player toward comfort and stops there — never past
//     PlayerData.comfortMargin below their hot threshold (Player
//     .TickBodyTemperature caps the SUM once). A cookpot can rescue someone in a
//     blizzard and still never make anyone Hot.
//   • heat is added on top of that cap, so it is what makes a player Hot.
// Each fades by its own radius, so a source can warm a wide circle and scorch
// only up close.
//
// The heat source toggles it with SetActive; the field is kept either way, so a
// fire trap that cycles doesn't rebuild one per burst.
[GlobalClass]
public partial class WarmthZone : Node3D
{
	// Feet to chest: where on a body the warmth is read.
	private const float BODY_SAMPLE_HEIGHT = 1f;
	// Straight-line slack on the reach test, for the cell rounding at both ends
	// of the path.
	private const float REACH_SLACK = 2f;

	[ExportGroup("Warmth")]
	// Degrees F toward comfort at full strength. Capped — see the class comment.
	[Export(PropertyHint.Range, "0,100,0.5")] public float warmth = 0f;
	// Air-path metres the warmth reaches.
	[Export(PropertyHint.Range, "0,16,0.25,or_greater")] public float warmthRadius = 5f;

	[ExportGroup("Heat")]
	// Degrees F added past the comfort cap at full strength: what can make a
	// player Hot.
	[Export(PropertyHint.Range, "0,100,0.5")] public float heat = 0f;
	// Air-path metres the heat reaches.
	[Export(PropertyHint.Range, "0,16,0.25,or_greater")] public float heatRadius = 1.5f;

	[ExportGroup("Falloff")]
	// Share of each radius, at its outer edge, over which strength eases
	// (smoothstep) from full to nothing. 0 = a hard edge.
	[Export(PropertyHint.Range, "0,1,0.05")] public float fadeFraction = 0.5f;

	[ExportGroup("")]
	// Seconds this source alone takes to dry a soaked player or garment, at full
	// strength of whichever of warmth and heat reaches further there. Added to
	// ordinary drying. 0 = dries nothing.
	[Export(PropertyHint.Range, "0,600,1,or_greater")] public float drySeconds = 10f;
	// Heat-shimmer strength (HeatField), stamped over the source's reach. Visual only.
	[Export(PropertyHint.Range, "0,1,0.01")] public float shimmer = 0f;
	// Straight-line metres past the reach at which the field is built, so it is
	// ready before the player walks into it.
	[Export(PropertyHint.Range, "0,16,0.5")] public float prefetchMargin = 4f;

	public static float DryRate(float drySeconds) => drySeconds > 0f ? 1f / drySeconds : 0f;

	private bool _active = true;
	private Sim _sim;
	private AirPathTracker _tracker;
	// Heat sources don't move; read on the first tick after entering the tree,
	// once the spawner's transform is final.
	private Vector3 _source;
	private bool _sourceKnown;

	public bool Active => _active;

	// Air-path metres past which this source reaches nothing.
	public float Reach => Mathf.Max(warmth > 0f ? warmthRadius : 0f, heat > 0f ? heatRadius : 0f);

	public override void _EnterTree()
	{
		_sim = Sim.Current;
		if (_sim == null || Reach <= 0f)
		{
			return;
		}
		_tracker ??= new AirPathTracker(Reach, prefetchMargin, AirPath.Medium.Heat);
		_tracker.Attach(_sim);
		_sourceKnown = false;
		_sim.RegisterWarmthZone(this);
	}

	public override void _ExitTree()
	{
		_sim?.UnregisterWarmthZone(this);
		_tracker?.Detach();
		_sim = null;
	}

	public void SetActive(bool active)
	{
		_active = active;
	}

	// Sim, every frame, for each registered zone. `listenerFeet` is the
	// controlled player's position.
	public void TickField(double delta, Vector3 listenerFeet)
	{
		if (!_sourceKnown)
		{
			_source = GlobalPosition;
			_sourceKnown = true;
		}
		_tracker.Tick(delta, _source, listenerFeet + Vector3.Up * BODY_SAMPLE_HEIGHT, wanted: true);
	}

	public bool TryGetSource(out Vector3 source)
	{
		source = _source;
		return _sourceKnown;
	}

	// What this source gives a body standing at `feet`. False when it is out,
	// out of reach, walled off, or its field isn't built yet.
	public bool ComposeAt(Vector3 feet, out float warmthF, out float heatF, out float dryRate)
	{
		warmthF = 0f;
		heatF = 0f;
		dryRate = 0f;
		if (!_active || !_sourceKnown || _tracker == null)
		{
			return false;
		}
		float reach = Reach + REACH_SLACK;
		if (_source.DistanceSquaredTo(feet) > reach * reach)
		{
			return false;
		}
		if (!TryPathMetres(feet, out float metres) || float.IsInfinity(metres))
		{
			return false;
		}
		float warmthShare = warmth > 0f ? Falloff(metres, warmthRadius) : 0f;
		float heatShare = heat > 0f ? Falloff(metres, heatRadius) : 0f;
		warmthF = warmth * warmthShare;
		heatF = heat * heatShare;
		dryRate = DryRate(drySeconds) * Mathf.Max(warmthShare, heatShare);
		return warmthShare > 0f || heatShare > 0f;
	}

	// Air-path metres from the source to a body at `feet`: +∞ walled off or out
	// of range, false when the field isn't built yet.
	public bool TryPathMetres(Vector3 feet, out float metres)
	{
		metres = float.PositiveInfinity;
		return _tracker != null && _tracker.TryPathMetres(feet + Vector3.Up * BODY_SAMPLE_HEIGHT, out metres);
	}

	// 1 within the plateau, easing to 0 at `radius`.
	private float Falloff(float metres, float radius)
	{
		if (metres >= radius)
		{
			return 0f;
		}
		float plateau = radius * (1f - fadeFraction);
		if (metres <= plateau)
		{
			return 1f;
		}
		return 1f - Mathf.SmoothStep(plateau, radius, metres);
	}
}
