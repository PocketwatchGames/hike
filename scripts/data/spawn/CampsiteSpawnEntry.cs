using System;
using Godot;

// Makes one camp of the stations around it: those within `radius` share its stash
// and job queue, and opening any of them reaches the rest. A station no campsite
// covers is a camp of its own, so this is only placed where several belong together.
[GlobalClass]
public partial class CampsiteSpawnEntry : SpawnEntryData
{
    // The scene editor's pin; a running game never draws it.
    [Export] public PackedScene scene;

    public override PackedScene PaletteScene => scene;

    // Metres, straight-line. A station several campsites cover joins the nearest.
    [Export(PropertyHint.Range, "1,64,0.5,or_greater")] public float radius = 10f;

    // Slots in the camp's stash. 0 takes the game's usual size
    // (SimData.campStashCapacity).
    [Export(PropertyHint.Range, "0,256,1")] public int stashCapacity;

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        int slots = stashCapacity > 0 ? stashCapacity : ws.SimData?.campStashCapacity ?? 0;
        ws.AddEntity(new CampsiteSimState(position, scene, slots)
        {
            RotationY = FacingY(context),
            Radius = radius,
        });
    }
}
