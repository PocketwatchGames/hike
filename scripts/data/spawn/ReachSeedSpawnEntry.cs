using System;
using Godot;

// Ground the player can reach that the bake's reach flood cannot find on its
// own (behind a rope, a lever-opened gate, a drop the flood does not model):
// the flood also starts here, so spawn spots around it are kept. Bake-only: the
// bake consumes it and drops it before the world is written, so it never
// reaches a running game. See SpawnReach.
[GlobalClass]
public partial class ReachSeedSpawnEntry : SpawnEntryData
{
    [Export] public PackedScene scene;

    public override PackedScene PaletteScene => scene;

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (scene == null)
        {
            return;
        }
        ws.AddEntity(new ReachSeedSimState(position, scene)
        {
            RotationY = FacingY(context),
        });
    }
}
