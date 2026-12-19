using System.Collections.Generic;
using Godot;

// What the stations of one camp share: the job queue, and the stash when one of
// them is a stash. A camp offers exactly what its stations do. Every
// CampStation belongs to exactly one campsite (WorldFinish.LinkCampsites), a
// lone one to a campsite of its own, so a station never holds either itself.
// It is never a node in a game: a station's chunk may be loaded while this one's
// is not, so everything reaches it through CampStationSimState.Campsite.
public class CampsiteSimState : EntitySimState
{
    // What stations name it by. Unique in its world and never 0.
    public int Id;

    // Metres around it whose stations join it. 0 for a lone station's own.
    public float Radius;

    public CraftQueue Queue { get; } = new();

    // Slots the stash gets once a stash station joins.
    public int StashCapacity;
    // Null while no station of the camp is a stash.
    public ItemGrid Stash { get; private set; }

    // Derived from the stations' CampsiteId by Sim.IndexCampsites, never saved.
    public readonly List<CampStationSimState> Stations = new();

    // A well or a drinkable waterfall's pool lies within Radius, so a sleep at the
    // camp's beds fills thirst and water flasks. Set at bake (WorldFinish.LinkCampsites).
    public bool HasWater;

    // `scene` is the scene editor's pin, null for a lone station's own.
    public CampsiteSimState(Vector3 worldPosition, PackedScene scene, int stashCapacity)
        : base(worldPosition, scene)
    {
        StashCapacity = stashCapacity;
    }

    // For the serializer: the stash as saved.
    public void RestoreStash(ItemGrid stash) => Stash = stash;

    // Whether the camp has this tab now: a station of that service, ready to work.
    public bool Offers(ECampService service)
    {
        if (service == ECampService.None)
        {
            return false;
        }
        for (int i = 0; i < Stations.Count; i++)
        {
            if (Stations[i].Service == service && Stations[i].Ready)
            {
                return true;
            }
        }
        return false;
    }

    // The campsite whose radius covers `position`, nearest first; null if none does.
    public static CampsiteSimState NearestCovering(List<CampsiteSimState> campsites, Vector3 position)
    {
        CampsiteSimState best = null;
        float bestDistSq = float.MaxValue;
        foreach (CampsiteSimState campsite in campsites)
        {
            float distSq = campsite.WorldPosition.DistanceSquaredTo(position);
            if (distSq <= campsite.Radius * campsite.Radius && distSq < bestDistSq)
            {
                best = campsite;
                bestDistSq = distSq;
            }
        }
        return best;
    }

    // Whether the camp screen has any tab to open.
    public bool OffersAnything()
    {
        for (int i = 0; i < Stations.Count; i++)
        {
            if (Stations[i].Service.HasTab() && Stations[i].Ready)
            {
                return true;
            }
        }
        return false;
    }

    public void Join(CampStationSimState station)
    {
        station.Campsite = this;
        Stations.Add(station);
        if (station.Service == ECampService.Stash && Stash == null)
        {
            Stash = new ItemGrid(StashCapacity);
        }
    }

    // Authoring-only, like a marker's pin.
    public override bool ShouldSpawn(Sim sim) => WorldEditor.Current != null;

    public override Node3D CreateEntity(Sim sim)
    {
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
