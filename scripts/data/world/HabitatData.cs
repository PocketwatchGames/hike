using Godot;

// What lives in and turns up in a place, as opposed to how the place LOOKS
// (ZoneData). Split from the zone so one zone's palette can sit under several
// habitats, and one habitat under several palettes.
//
// Recorded per chunk in the world (ChunkState.HabitatIndex into
// WorldState.Habitats) and read live by position (WorldState.HabitatAt), so
// retuning a habitat needs no rebake. A painted world paints it on its own
// per-chunk layer; a generated world takes each zone's ZoneGenData.habitat.
// A chunk with none uses SimData.defaultHabitat; with that unset too, it has
// no fairies, no night spawns and no habitat loot.
[GlobalClass]
public partial class HabitatData : Resource
{
    // Chance each of the day's fairy spawn windows actually produces a fairy
    // while the player stands here. 0 = fairies never appear. See FairySpawner.
    [Export(PropertyHint.Range, "0,1,0.01")] public float fairySpawnChance = 0f;

    // The after-dark threat while the player stands here (NightMobSpawner).
    // Null, or one with no mobs, = nothing spawns from night or darkness.
    [Export] public NightSpawnData nightSpawn;

    // What each LootTableKey holds here. A carrier (MobData, a Destructible, a
    // ChestSpawnEntry) names keys in its LootDraws and rolls the table this
    // habitat files under each one, at the moment it dies, breaks or spawns. A
    // key with no table here falls back to SimData.defaultHabitat's. Mobs and
    // breakables come back, so their tables should hold nothing one-off.
    [Export] public LootTable[] lootTables = System.Array.Empty<LootTable>();

    // The mods a piece of gear drawn here may roll, as many as its LootDraw
    // asks for (LootRoll.Upgrade). A mod is a candidate only for gear it fits:
    // its upgradeSlot names the kind of gear, and a weapon mod's
    // requiredDelivery must be met. Empty = SimData.defaultHabitat's pool.
    [Export] public ItemUpgradeRow[] itemUpgrades = System.Array.Empty<ItemUpgradeRow>();

    public LootTable FindTable(LootTableKey key)
    {
        if (key == null || lootTables == null)
        {
            return null;
        }
        foreach (LootTable table in lootTables)
        {
            if (table?.key == key)
            {
                return table;
            }
        }
        return null;
    }
}
