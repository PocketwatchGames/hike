using System;
using Godot;

// Places a crafting station, unlit unless THIS placement says otherwise; an unlit
// one is lit by the player on first use.
[GlobalClass]
public partial class CraftingStationSpawnEntry : SpawnEntryData
{
    [Export] public PackedScene scene;
    // THIS placement starts with its fire lit. Set on a placement's own copy,
    // never on a shared entry.
    [Export] public bool lit;

    public override PackedScene PaletteScene => scene;

    public override bool RequireFlatTerrain => true;

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (scene == null)
        {
            return;
        }
        ws.AddEntity(new CraftingStationSimState(position, scene)
        {
            RotationY = FacingY(context),
            Lit = lit,
        });
    }
}
