using Godot;

// A reach seed (ReachSeedSpawnEntry): an extra start for the bake's reach
// flood. SpawnReach removes every one before the world is written.
public class ReachSeedSimState : EntitySimState
{
    // `scene` is the editor's pin visual, and the only reason a seed has a
    // scene at all.
    public ReachSeedSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
    }

    // Authoring-only, like a marker.
    public override bool ShouldSpawn(Sim sim) => WorldEditor.Current != null;

    public override Node3D CreateEntity(Sim sim)
    {
        // The chunk-streaming spawn queue calls CreateEntity directly, so the
        // gate has to be re-checked here or the pin materializes in a game.
        if (Scene == null || !ShouldSpawn(sim))
        {
            return null;
        }
        var instance = Scene.Instantiate<Node3D>();
        SeatTransform(instance);
        sim.AddChild(instance);
        return instance;
    }
}
