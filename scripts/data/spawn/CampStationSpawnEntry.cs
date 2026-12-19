using System;
using Godot;

// Places one object of a camp: a campfire, a cookpot, a crafting station, an anvil,
// a stash. The shared file says what it is for; whether it starts burning and
// whether it keeps to itself are the placement's. Which camp it belongs to comes from
// the CampsiteSpawnEntry around it (WorldFinish.LinkCampsites).
//
// To author a campfire surrounded by an encampment (mobs, chests scattered
// around the fire), wrap this entry inside a SpawnGroupData entry alongside
// the scatter mobs/chests.
[GlobalClass]
public partial class CampStationSpawnEntry : SpawnEntryData
{
    [Export] public PackedScene scene;

    public override PackedScene PaletteScene => scene;

    // What this KIND of station is for: the tab it opens.
    [Export] public ECampService service;

    // Whether this KIND of station works over a fire. One without always works, so
    // `lit` is not offered.
    [Export] public bool hasFire = true;

    // Starts burning. Otherwise the player lights it. Once lit it never goes out.
    [Export] public bool lit;

    // A camp of its own, with its own stash and queue, even inside a campsite's
    // radius.
    [Export] public bool standalone;

    // Radius (meters) cleared of worldgen-painted detail sprites (small grasses,
    // pebbles) so they don't grow through the station's logs and stones.
    [Export] public float detailSuppressionRadius = 2f;

    // Danger-zone radius mobs avoid while wandering and never spawn inside.
    // Small enough that an encampment's scattered mobs still ring the fire.
    // Attack pathing ignores it so the player can lure mobs in.
    [Export] public float hazardRadius = CampStationSimState.DefaultHazardRadius;
    public override float HazardSpawnRadius => hazardRadius;

    // A fire sits awkwardly on cliff edges and ramp adjacencies (its fuel and
    // stones intersect the step face).
    public override bool RequireFlatTerrain => hasFire;

    public override bool ShowsProperty(StringName name)
    {
        if (name == PropertyName.service || name == PropertyName.hasFire
            || (name == PropertyName.lit && !hasFire))
        {
            return false;
        }
        return base.ShowsProperty(name);
    }

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (scene == null)
        {
            return;
        }
        ws.AddEntity(new CampStationSimState(position, scene)
        {
            RotationY = FacingY(context),
            HazardRadius = hazardRadius,
            Service = service,
            HasFire = hasFire,
            Lit = lit && hasFire,
            Standalone = standalone,
        });
        ws.ClearDetailVoxelsWithin(position, detailSuppressionRadius);
    }
}
