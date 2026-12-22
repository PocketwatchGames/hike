using System;
using Godot;

// A stone that repairs one piece of gear of the player's choice (see MendStone).
[GlobalClass]
public partial class MendStoneSpawnEntry : SpawnEntryData
{
    [Export] public PackedScene scene;

    public override PackedScene PaletteScene => scene;

    // Sunrises until it can be used again (1 = the next dawn); 0 = any number of times.
    [Export(PropertyHint.Range, "0,7,1,or_greater")] public int cooldownDays = 1;
    // Radius (meters) around the stone where painted detail sprites are erased.
    [Export] public float detailSuppressionRadius = 2f;

    public override bool RequireFlatTerrain => true;

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (scene == null)
        {
            return;
        }
        ws.AddEntity(new MendStoneSimState(position, scene, cooldownDays)
        {
            RotationY = FacingY(context),
        });
        ws.ClearDetailVoxelsWithin(position, detailSuppressionRadius);
    }
}
