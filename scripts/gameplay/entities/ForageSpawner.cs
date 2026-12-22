using Godot;

// Invisible anchor for a forageable resource (a mushroom, an herb clump):
// persistent when hand-placed, a forage slot when scattered (see
// WildlifeRoll.PlaceForage), which never re-presents in place. While ripe it presents a transient Loot pickup at its position; when
// that pickup is collected it goes inert until RegrowDays later (tracked on the
// inherited RegrowAtClock deadline of its sim state). Re-arming is event-driven
// off Sim.OnDeadlinesSwept — the same station pattern as Fountain/Forge.
//
// The spawner keeps Loot dumb: the mushroom is a plain transient Loot (with the
// full magnet / bob / pickup feel), and only the persistence + regrow timer live
// here on the anchor. The pickup is NOT stored in WorldState — the spawner is the
// single persistent record and re-creates the pickup on every stream-in while
// ripe.
[GlobalClass]
public partial class ForageSpawner : Node3D, IWorldEntity
{
    private ForageSpawnerSimState _simState;
    private Sim _world;
    // The pickup currently presented, if any. Null / freed once harvested or
    // streamed out; PresentIfRipe re-creates it.
    private Loot _liveMushroom;

    public void OnSpawned(Sim sim) { }

    public override void _ExitTree()
    {
        if (_world != null)
        {
            _world.OnDeadlinesSwept -= HandleDeadlinesSwept;
        }
    }

    // Re-present the pickup once the clock passes the regrow deadline.
    private void HandleDeadlinesSwept()
    {
        PresentIfRipe();
    }

    // Spawn the pickup if the patch is ripe and isn't already showing one. The
    // presented Loot is transient — not added to WorldState — so on harvest it
    // simply despawns and this spawner (the sole persistent record) re-presents
    // when its deadline next passes.
    private void PresentIfRipe()
    {
        if (_world == null || _simState == null || _simState.Item == null)
        {
            return;
        }
        if (IsInstanceValid(_liveMushroom))
        {
            return;
        }
        if (!_simState.IsRegrown(_world.WorldClockDays))
        {
            return;
        }
        _liveMushroom = _world.SpawnForageLoot(_simState.Item, _simState.WorldPosition, _simState);
    }

    public static ForageSpawner Create(Sim sim, ForageSpawnerSimState data)
    {
        var instance = data.Scene.Instantiate<ForageSpawner>();
        data.SeatTransform(instance);
        instance._simState = data;
        instance._world = sim;
        sim.AddChild(instance);
        instance.PresentIfRipe();
        sim.OnDeadlinesSwept += instance.HandleDeadlinesSwept;
        return instance;
    }
}
