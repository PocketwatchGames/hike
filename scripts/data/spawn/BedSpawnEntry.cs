using System;
using Godot;

// Places a bed or a tent: a camp's Sleep station, joined to a campsite like any
// other (WorldFinish.LinkCampsites). The heal rate lives on the Bed scene. A sleep
// fills thirst and water flasks when its campsite HasWater.
[GlobalClass]
public partial class BedSpawnEntry : SpawnEntryData
{
    [Export] public PackedScene scene;

    public override PackedScene PaletteScene => scene;

    // Keeps to itself even inside a campsite's radius.
    [Export] public bool standalone;

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (scene == null)
        {
            return;
        }
        ws.AddEntity(new BedSimState(position, scene)
        {
            RotationY = FacingY(context),
            Standalone = standalone,
        });
    }
}
