using System;
using Godot;

// An entry that is FORAGE: on a scatter row it is a forage slot, placed at
// runtime and regrown elsewhere in its chunk `RegrowDays` after it is taken
// (WildlifeRoll.PlaceForage). See docs/wildlife-population.md.
public interface IForageEntry
{
    int RegrowDays { get; }
}

// A forageable resource node (a mushroom, an herb). Each placement becomes a
// ForageSpawner that presents `item` as a pickup and regrows it `regrowDays`
// after it's collected: in place when hand-placed (persistent), somewhere else
// in the chunk when scattered (a forage slot).
[GlobalClass]
public partial class ForageSpawnEntry : SpawnEntryData, IForageEntry
{
    // Shared, visually-empty spawner scene (ForageSpawner). One scene serves
    // every forageable — the presented item varies per entry, not per scene.
    [Export] public PackedScene scene;

    public override PackedScene PaletteScene => scene;

    // The item the spawner presents as a pickup, with any level and mods.
    [Export] public ItemDescriptor item;

    // In-world days from harvest until the pickup regrows. Measured in days, so a
    // patch cleared at dusk is back several sleeps later.
    [Export(PropertyHint.Range, "1,60,1,or_greater")] public int regrowDays = 3;

    public int RegrowDays => regrowDays;

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        ItemState template = item?.CreateState();
        if (scene == null || template == null)
        {
            return;
        }
        ws.AddEntity(new ForageSpawnerSimState(position, scene, template, regrowDays)
        {
            RotationY = FacingY(context),
        });
    }
}
