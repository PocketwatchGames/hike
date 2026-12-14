using Godot;

// What makes a species a nest: a stationary mob that keeps a brood of another
// species alive around it. The brood is a COUNT on the nest (NestState), not a
// set of saved mobs — the rats on screen are bodies for that count, transient
// and filed with the nest's chunk, so they stream with it.
//
// [Tool]: reachable from SpeciesData.nest, which is in the item closure — see
// the [Tool]-parent rule in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class NestData : Resource
{
    // The species the nest spawns. Its level is the nest's own.
    [Export] public SpeciesData brood;

    [Export(PropertyHint.Range, "1,20,1,or_greater")] public int maxBrood = 5;

    // Sim seconds between spawns while the brood is short. Keeps running while
    // the nest is unloaded, so a cleared nest is partly refilled when the party
    // returns.
    [Export(PropertyHint.Range, "1,600,1,or_greater")] public float spawnIntervalSeconds = 45f;

    // Sim seconds between bodies coming out of the nest, when brood are
    // counted but have no body (newly spawned, back from a stray, or found no
    // prespawn spot).
    [Export(PropertyHint.Range, "0,30,0.25")] public float emergeIntervalSeconds = 2f;

    // A body that comes out of the nest is placed this far from it at most
    // (and prespawnMinRadius at least) - its spawn point is its home, so it
    // must never be inside the nest.
    [Export(PropertyHint.Range, "1,20,0.5")] public float emergeMaxRadius = 4.5f;

    // The brood's resting behaviour, and where it returns after a fight. Home
    // is the spot the body was placed at.
    [Export] public StringName broodBehavior = "Wander";

    // Share of maxBrood a nest starts with, and is reset to by a rest.
    [Export(PropertyHint.Range, "0,1,0.05")] public float prespawnFraction = 0.5f;

    // Ring (metres from the nest) a brood without bodies is placed in when the
    // nest loads, instead of all coming out of the nest at once.
    [Export(PropertyHint.Range, "0,30,0.5")] public float prespawnMinRadius = 3f;
    [Export(PropertyHint.Range, "1,40,0.5")] public float prespawnMaxRadius = 9f;

    // A prespawn spot this close to the player is refused; a body with nowhere
    // to go waits and comes out beside the nest on a later tick instead.
    [Export(PropertyHint.Range, "0,40,0.5")] public float prespawnMinPlayerDistance = 10f;

    public int PrespawnCount()
    {
        // Half up, not to even: half of 5 is 3.
        int count = (int)System.Math.Round(prespawnFraction * maxBrood, System.MidpointRounding.AwayFromZero);
        return Mathf.Clamp(count, 0, maxBrood);
    }
}
