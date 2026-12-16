using System;
using System.Collections.Generic;

// Crafting stations' queues run on the in-world clock wherever the party is, so
// they are settled from the sim — on every deadline sweep — not by the station's
// node, which exists only while its chunk is resident.
public partial class Sim
{
    // Every crafting station in the world, resident or not. Derived from the entity
    // buckets in Initialize; stations are placed by the world, never at runtime.
    private readonly List<CraftingStationSimState> _craftingStations = new();

    // A finished job was handed to the stash.
    public event Action<CraftingStationSimState, CraftJob> onCraftJobDelivered;

    private readonly List<CraftJob> _deliveredScratch = new();

    private void IndexCraftingStations()
    {
        _craftingStations.Clear();
        foreach (EntitySimState state in _worldState.AllChunkEntities())
        {
            if (state is CraftingStationSimState station)
            {
                _craftingStations.Add(station);
            }
        }
    }

    private void SettleCraftQueues()
    {
        for (int i = 0; i < _craftingStations.Count; i++)
        {
            SettleCraftQueue(_craftingStations[i]);
        }
    }

    // Deliver what `station` has finished by now into the party stash, announcing
    // each job. The crafting screen calls this every frame for its own station so
    // its progress bar never sits at full waiting for the next sweep.
    public void SettleCraftQueue(CraftingStationSimState station)
    {
        ItemGrid stash = _worldState?.SimState?.PartyStash;
        if (station == null || station.Queue.IsEmpty || stash == null)
        {
            return;
        }
        _deliveredScratch.Clear();
        station.Queue.Settle(_worldState.WorldClockDays, stash, _deliveredScratch);
        for (int i = 0; i < _deliveredScratch.Count; i++)
        {
            CraftJob job = _deliveredScratch[i];
            GameClient.Current?.Announce(new Announcement
            {
                type = EAnnouncementType.Notice,
                title = DeliveredText(job),
                icon = job.IsRepair ? job.gear.data.inventorySprite : job.made.inventorySprite,
            });
            onCraftJobDelivered?.Invoke(station, job);
        }
        _deliveredScratch.Clear();
    }

    // "Crafted Caltrops (3)" / "Repaired Iron Sword".
    public string DeliveredText(CraftJob job)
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
