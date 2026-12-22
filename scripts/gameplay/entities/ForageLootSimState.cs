using Godot;

// The transient pickup a ForageSpawner presents while ripe. It is NOT persisted
// in WorldState (the spawner is the single persistent record) — the spawner
// re-creates it on stream-in whenever it's ripe. Its only addition over plain
// Loot is a back-reference to the owning spawner: when the pickup is collected,
// OnRemovedFromWorld stamps the spawner's regrow deadline so the mushroom won't
// return until about RegrowDays later. Chunk eviction frees the node WITHOUT calling
// this hook, so streaming the world out never counts as a harvest.
public class ForageLootSimState : LootSimState
{
    private readonly ForageSpawnerSimState _owner;

    public ForageLootSimState(Vector3 worldPosition, ItemData data, ForageSpawnerSimState owner)
        : base(worldPosition, data)
    {
        _owner = owner;
    }

    public override bool BobsAtRest => false;

    public override void OnRemovedFromWorld()
    {
        Sim sim = Sim.Current;
        if (_owner == null || sim == null)
        {
            return;
        }
        // A forage slot comes back somewhere else in its chunk, so its spawner
        // never re-presents here; hand-placed forage regrows in place.
        _owner.RegrowAtClock = sim.TakeForageSlot(_owner)
            ? double.PositiveInfinity
            : sim.ForageRegrowAt(_owner.WorldPosition, _owner.RegrowDays);
    }
}
