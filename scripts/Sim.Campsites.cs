using System;
using System.Collections.Generic;
using Godot;

// Campsites keep working wherever the party is — jobs finish and food spoils on the
// in-world clock — so they are run from the sim, on every deadline sweep, not by
// the nodes of their stations, which exist only while their chunks are resident.
public partial class Sim
{
    // Every campsite in the world, resident or not. Derived from the entity buckets
    // in Initialize; they are placed by the world, never at runtime.
    private readonly List<CampsiteSimState> _campsites = new();

    // A job finished, and what it made was handed over (CraftQueue.Settle).
    public event Action<CampsiteSimState, CraftJob> onCraftJobFinished;

    private readonly List<CraftJob> _finishedScratch = new();

    // Collect the campsites and hand each station its own.
    private void IndexCampsites()
    {
        _campsites.Clear();
        var byId = new Dictionary<int, CampsiteSimState>();
        var stations = new List<CampStationSimState>();
        foreach (EntitySimState state in _worldState.AllChunkEntities())
        {
            if (state is CampsiteSimState campsite)
            {
                campsite.Stations.Clear();
                _campsites.Add(campsite);
                byId[campsite.Id] = campsite;
            }
            else if (state is CampStationSimState station)
            {
                stations.Add(station);
            }
        }
        // The scene editor's stations were never linked: no finish pass ran.
        if (WorldEditor.Current != null)
        {
            return;
        }
        foreach (CampStationSimState station in stations)
        {
            if (byId.TryGetValue(station.CampsiteId, out CampsiteSimState campsite))
            {
                campsite.Join(station);
            }
            else
            {
                GD.PushError($"Sim: station at {station.WorldPosition} names campsite {station.CampsiteId}, which does not exist. It can't be used.");
            }
        }
    }

    private void SettleCampsites()
    {
        for (int i = 0; i < _campsites.Count; i++)
        {
            SettleCraftQueue(_campsites[i]);
            _campsites[i].Queue.PruneCompleted(_worldState.WorldClockDays);
            _campsites[i].Stash?.PruneExpired(_worldState.WorldClockDays);
        }
    }

    // Hand over what `campsite` has finished by now (CraftQueue.Settle), announcing
    // each job. The CraftQueuePanel calls this every frame for the queue it shows so
    // its progress bar never sits at full waiting for the next sweep.
    public void SettleCraftQueue(CampsiteSimState campsite)
    {
        if (campsite == null || campsite.Queue.IsEmpty || _worldState == null)
        {
            return;
        }
        _finishedScratch.Clear();
        campsite.Queue.Settle(_worldState.WorldClockDays, _finishedScratch);
        for (int i = 0; i < _finishedScratch.Count; i++)
        {
            CraftJob job = _finishedScratch[i];
            GameClient.Current?.Announce(new Announcement
            {
                type = EAnnouncementType.Notice,
                title = FinishedText(job),
                icon = job.IsRepair ? job.gear.data.inventorySprite : job.made.inventorySprite,
            });
            onCraftJobFinished?.Invoke(campsite, job);
        }
        _finishedScratch.Clear();
    }

    // "Crafted Caltrops (3)" / "Repaired Iron Sword".
    public string FinishedText(CraftJob job)
    {
        SimState simState = _worldState?.SimState;
        if (job.IsRepair)
        {
            string gearName = simState?.GetItemDisplayName(job.gear) ?? job.gear.data.displayName.ToString();
            return Loc.Format(Loc.Keys.item_repaired, gearName);
        }
        string name = simState?.GetItemDisplayName(job.Preview()) ?? job.made.displayName.ToString();
        return job.count > 1
            ? Loc.Format(Loc.Keys.station_crafted_count, name, job.count)
            : Loc.Format(Loc.Keys.station_crafted, name);
    }
}
