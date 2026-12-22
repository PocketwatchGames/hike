using System;
using System.Collections.Generic;
using System.IO;
using Godot;

// Global, world-scope simulation state that lives outside per-chunk voxel
// data. Things tracked per-save that don't naturally belong on a chunk or
// entity — the party roster, learned knowledge, quest flags.
//
// Owned by WorldState (worldState.SimState). When SaveGame graduates from
// its stub this is the object the save layer reads/writes for run-spanning
// player progression; the chunk delta layer covers per-chunk mutations.
//
// KNOWLEDGE IS TWO-TIER. Identified items, discovered recipes/species and
// learned languages no longer live in flat sets here — they live in two
// Knowledge stores: the permanent party pool (Party.Knowledge) and the active
// member's provisional field store (Party.Active.Knowledge), banked into the
// pool when the player camps (Party.BankActive). This class stays the single
// FACADE the rest of the game talks to: writes go to the active member's store
// (gated on the combined set), reads union party + active member, so every
// existing call site keeps working while knowledge gained in the field is
// provisional until banked. The map (fog, regions, markers) is the exception:
// it is one permanent Party.Chart, written directly.
public class SimState
{
    // The player's party roster — the characters they can switch between. Built
    // once at game start from WorldStartData.startingParty (GameClient.Init) and
    // persisted here alongside the other run-spanning state. Null until the
    // first build; GameClient guards on that so a future disk-load path that
    // bypasses worldgen doesn't rebuild or double-spawn the party. Also owns the
    // permanent party Knowledge pool that the facade methods below read/write.
    public Party Party;

    // Where the party last slept — where a load, a death and the Ruby Rosaries wake
    // them. The world's spawn until they first sleep. Saved in the header.
    public Vector3 Home;

    // Rests taken this run. Rolled wildlife is a function of it (Sim.RollChunkWildlife),
    // so a load reproduces the wake's population. Saved in the header.
    public int RestEpoch;

    // When each forage slot ever taken is back (a WorldClockDays value), kept
    // for the run so a picked-over chunk stays picked over. A slot never taken
    // has no entry. Saved in the header.
    public readonly Dictionary<ForageSlotKey, double> ForageReadyAt = new();

    // Every lit CampStation in the world, resident or not, so a campfire's map marker
    // reads lit while its chunk is unloaded. Derived from the entity buckets (IndexLitStations)
    // and added to as fires are lit; a fire never goes out.
    private readonly HashSet<Vector3I> _litStations = new();

    public void IndexLitStations(WorldState worldState)
    {
        _litStations.Clear();
        foreach (EntitySimState state in worldState.AllChunkEntities())
        {
            if (state is CampStationSimState { Lit: true })
            {
                RegisterLitStation(state.WorldPosition);
            }
        }
    }

    public void RegisterLitStation(Vector3 worldPos) => _litStations.Add(MapMarkerRecord.KeyFor(worldPos));

    // World position of the climbable tree the player is currently perched in, or
    // null when not climbing. Drives the active (red) tint on that tree's map
    // marker (IsMarkerActive). Runtime-only; set/cleared by Player.EnterClimbableTree
    // / OnBirdsEyeReturnComplete.
    public Vector3? ActiveClimbTreePosition;

    // Per-forge marker cache (reactivation deadline + level), keyed by quantized world
    // position, so the map can tint a forge marker ready/inert (see IsMarkerActive),
    // pick its slot icon, and stamp its level even while the forge's chunk is
    // unloaded. A forge registers itself here on stream-in and on use. Runtime
    // cache, not serialized: each forge's own state rides the chunk data and
    // re-registers on stream-in.
    public readonly Dictionary<Vector3I, ForgeMarkerInfo> ForgeMarkers = new();

    // Register a forge's reactivation deadline (a WorldClockDays value, 0 = ready),
    // level, and slot for map display.
    public void SetForgeReactivate(Vector3 worldPos, double reactivateAtClock, int level, EUpgradeSlot slot)
    {
        ForgeMarkers[MapMarkerRecord.KeyFor(worldPos)] = new ForgeMarkerInfo(reactivateAtClock, level, slot);
    }

    // Forge marker state for the map, if a forge is registered at this position.
    public bool TryGetForgeMarker(Vector3 worldPos, out ForgeMarkerInfo info)
    {
        return ForgeMarkers.TryGetValue(MapMarkerRecord.KeyFor(worldPos), out info);
    }

    // Per knowledge source, keyed by quantized world position, so the map can
    // dim its marker once the party has learned everything it teaches
    // (IsMarkerActive) even while its chunk is unloaded. Registered on stream-in
    // (KnowledgeSource.OnSpawned). Runtime cache, not serialized: each source
    // re-registers on stream-in, and known-ness is derived live from the
    // (serialized) Knowledge stores.
    public readonly Dictionary<Vector3I, KnowledgeSourceSimState> KnowledgeSourceMarkers = new();

    public void SetKnowledgeSourceMarker(Vector3 worldPos, KnowledgeSourceSimState source)
    {
        if (source != null)
        {
            KnowledgeSourceMarkers[MapMarkerRecord.KeyFor(worldPos)] = source;
        }
    }

    // Central bank of named scripting variables — quest progress, world flags
    // (boss defeated), counters — read/written by ScriptVarCondition /
    // ScriptVarTransition / SetScriptVarAction to branch conversations and mob
    // behaviors. Seeded from SimData.ScriptVariables at world creation (the
    // WorldState constructor calls Initialize) and serialized by SaveGame.
    public readonly ScriptVariableBank ScriptVars = new();

    // The run's active quests (hunt counters, Return to Camp, language
    // learning). World-scope like ScriptVars — GameClient ticks it and feeds it
    // triggers, the HUD surfaces it, and SaveGame serializes it (v4). See QuestLog.
    public readonly QuestLog QuestLog = new();

    // Collected treasure maps — each a pre-rolled dig location + heading pointing
    // at a buried payload, shown as switchable tabs on the world-map screen and
    // removed when the treasure is dug up (BuriedSpot.Dig). Persisted by SaveGame (v5).
    public readonly List<TreasureMapState> TreasureMaps = new();

    // Fired when a treasure map is added or removed so the map screen rebuilds
    // its selector.
    public event Action onTreasureMapsChanged;

    public void AddTreasureMap(TreasureMapState map)
    {
        if (map == null)
        {
            return;
        }
        TreasureMaps.Add(map);
        onTreasureMapsChanged?.Invoke();
    }

    public bool RemoveTreasureMap(TreasureMapState map)
    {
        if (map == null || !TreasureMaps.Remove(map))
        {
            return false;
        }
        onTreasureMapsChanged?.Invoke();
        return true;
    }

    // Remove the treasure map (if any) that points at the buried object just
    // unearthed at worldPos — the map's self-destruction when its treasure is
    // dug up. Matched on the quantized position key, as maps and spots share the
    // same dig location.
    // True when a map for this dig site is already collected. Keyed the same
    // quantized way RemoveTreasureMapAt matches, so "do we have this one" and
    // "remove the one for this hole" can never disagree.
    public bool HasTreasureMapAt(Vector3 worldPos)
    {
        Vector3I key = MapMarkerRecord.KeyFor(worldPos);
        for (int i = 0; i < TreasureMaps.Count; i++)
        {
            if (MapMarkerRecord.KeyFor(TreasureMaps[i].DigLocation) == key)
            {
                return true;
            }
        }
        return false;
    }

    public bool RemoveTreasureMapAt(Vector3 worldPos)
    {
        Vector3I key = MapMarkerRecord.KeyFor(worldPos);
        for (int i = 0; i < TreasureMaps.Count; i++)
        {
            if (MapMarkerRecord.KeyFor(TreasureMaps[i].DigLocation) == key)
            {
                TreasureMaps.RemoveAt(i);
                onTreasureMapsChanged?.Invoke();
                return true;
            }
        }
        return false;
    }

    public void SerializeTreasureMaps(BinaryWriter w)
    {
        w.Write(TreasureMaps.Count);
        for (int i = 0; i < TreasureMaps.Count; i++)
        {
            TreasureMaps[i].Serialize(w);
        }
    }

    public void DeserializeTreasureMaps(BinaryReader r)
    {
        TreasureMaps.Clear();
        int count = r.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            TreasureMaps.Add(TreasureMapState.Deserialize(r));
        }
        onTreasureMapsChanged?.Invoke();
    }

    // Fired the first time an item is identified. GameClient subscribes to
    // forward an announcement; UI surfaces that show item names refresh
    // through their existing onChanged paths and don't need this event.
    public event Action<ItemData> onItemIdentified;

    // Fired the first time a recipe is discovered, with the item it makes. Each tier is authored as its own output, so this
    // fires once per output the player newly earns.
    public event Action<ItemData> onRecipeDiscovered;

    // Fired the first time a species is discovered. GameClient subscribes to
    // forward an announcement; the bestiary refreshes through its own
    // VisibilityChanged path.
    public event Action<SpeciesData> onSpeciesDiscovered;

    // The two knowledge stores the facade reads/writes. Banked = permanent party
    // pool; Active = the currently-controlled member's provisional field store
    // (null when there's no roster yet, e.g. very early boot). Writes target
    // Active; reads union both.
    Knowledge Banked => Party?.Knowledge;
    Knowledge Active => Party?.Active?.Knowledge;

    // Fold the active member's provisional field knowledge into the permanent
    // party pool. Called when the player camps (GameClient.CommitCamp) — the
    // single "return to a campfire" commit — and once right after spawn so the
    // scenario's initial knowledge is party-permanent from the first frame.
    public EKnowledgeCategory BankActiveKnowledge() => Party?.BankActive() ?? EKnowledgeCategory.None;

    // The party's map (fog, regions, markers). Not two-tier: every write lands
    // here directly and is never lost.
    MapChart Chart => Party?.Chart;

    // ---- Items -------------------------------------------------------------

    bool IdentifiedInStores(ItemData data) =>
        (Banked?.IdentifiedItems.Contains(data) ?? false)
        || (Active?.IdentifiedItems.Contains(data) ?? false);

    public bool IsItemIdentified(ItemData data)
    {
        if (data == null)
        {
            return true;
        }
        if (string.IsNullOrEmpty(data.unidentifiedDisplayName.ToString()))
        {
            return true;
        }
        return IdentifiedInStores(data);
    }

    // Returns true on first identification; false if the item was already
    // identified (in either store) or has no placeholder name. Records into the
    // active member's store and raises onItemIdentified on first identification.
    public bool IdentifyItem(ItemData data)
    {
        if (data == null)
        {
            return false;
        }
        if (string.IsNullOrEmpty(data.unidentifiedDisplayName.ToString()))
        {
            return false;
        }
        if (IdentifiedInStores(data))
        {
            return false;
        }
        Knowledge store = Active;
        if (store == null)
        {
            return false;
        }
        store.IdentifiedItems.Add(data);
        onItemIdentified?.Invoke(data);
        return true;
    }

    // ---- Recipes -----------------------------------------------------------

    // A recipe is named by the item it makes.
    public bool IsRecipeDiscovered(ItemData recipe)
    {
        if (recipe == null)
        {
            return false;
        }
        return (Banked?.DiscoveredRecipes.Contains(recipe) ?? false)
            || (Active?.DiscoveredRecipes.Contains(recipe) ?? false);
    }

    // Records a discovery and fires onRecipeDiscovered. Returns true on first
    // discovery; subsequent calls for the same recipe are silent. Knowing how to
    // make an item is knowing what it is, so this also silently identifies an
    // item — no separate "Item Identified" banner.
    public bool DiscoverRecipe(ItemData recipe)
    {
        if (recipe == null)
        {
            return false;
        }
        Knowledge store = Active;
        if (store == null || IsRecipeDiscovered(recipe))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(recipe.unidentifiedDisplayName.ToString()) && !IdentifiedInStores(recipe))
        {
            store.IdentifiedItems.Add(recipe);
        }
        store.DiscoveredRecipes.Add(recipe);
        onRecipeDiscovered?.Invoke(recipe);
        return true;
    }

    // ---- Regions -----------------------------------------------------------

    public int DiscoveredRegionCount => Chart?.DiscoveredRegions.Count ?? 0;

    public bool IsRegionDiscovered(RegionData region)
    {
        if (region == null)
        {
            return false;
        }
        return Chart?.DiscoveredRegions.Contains(region) ?? false;
    }

    // Charts a named map region (region-entry, treasure-map scroll, NPC hint).
    // Returns true only when newly recorded. No announcement event — callers own
    // their own region banner.
    public bool DiscoverRegion(RegionData region)
    {
        if (region == null)
        {
            return false;
        }
        return Chart?.DiscoveredRegions.Add(region) ?? false;
    }

    // ---- Map markers -------------------------------------------------------

    public EMapMarkerLevel GetMarkerLevel(Vector3 worldPos)
    {
        MapChart chart = Chart;
        if (chart != null && chart.DiscoveredMarkers.TryGetValue(MapMarkerRecord.KeyFor(worldPos), out MapMarkerRecord record))
        {
            return record.Level;
        }
        return EMapMarkerLevel.Unknown;
    }

    public bool IsMarkerDiscovered(Vector3 worldPos) => GetMarkerLevel(worldPos) != EMapMarkerLevel.Unknown;

    // Single write path for the MapMarker node: records/raises the marker at
    // worldPos to at least `level`, carrying its display data (icon/name). Covers
    // both the reveal->Sensed step and the identify->Identified step. Returns true
    // when the tier actually increased.
    public bool RecordMarker(Vector3 worldPos, EMapMarkerLevel level, MapMarker marker)
    {
        MapChart chart = Chart;
        if (chart == null || marker == null || level == EMapMarkerLevel.Unknown)
        {
            return false;
        }
        Vector3I key = MapMarkerRecord.KeyFor(worldPos);
        if (!chart.DiscoveredMarkers.TryGetValue(key, out MapMarkerRecord record))
        {
            chart.DiscoveredMarkers[key] = new MapMarkerRecord(worldPos, level, marker.Icon,
                marker.DisplayName, marker.HasActiveState, marker.IconModulate, marker.ActiveModulate);
            return true;
        }
        if (record.Level >= level)
        {
            return false;
        }
        record.Level = level;
        record.Icon ??= marker.Icon;
        record.DisplayName ??= marker.DisplayName;
        // Keep the two-state visual config current (cheap; sourced from the node).
        record.HasActiveState = marker.HasActiveState;
        record.IconModulate = marker.IconModulate;
        record.ActiveModulate = marker.ActiveModulate;
        return true;
    }

    // Every charted marker, for both the minimap and the world map. Renderers
    // read the records, never mutate them.
    public IEnumerable<MapMarkerRecord> EnumerateMarkers()
    {
        MapChart chart = Chart;
        if (chart == null)
        {
            yield break;
        }
        foreach (MapMarkerRecord record in chart.DiscoveredMarkers.Values)
        {
            yield return record;
        }
    }

    // True if the marker at worldPos is currently in its ACTIVE state — read at
    // RENDER time (never stored on the record) so the map's tint tracks the real
    // world even while the host's chunk is unloaded. Both caches (the lit stations,
    // ForgeMarkers) are maintained across chunk unload / re-established on
    // stream-in, so a distant host still reads correctly.
    //   - Campfire (CampStation): active = lit.
    //   - Forge: active = usable (past its reactivation deadline; inert while on
    //     its cooldown).
    public bool IsMarkerActive(Vector3 worldPos)
    {
        Vector3I key = MapMarkerRecord.KeyFor(worldPos);
        // The climbable tree the player is currently perched in reads as active
        // (its marker draws in the active/red tint). Set in Player.EnterClimbableTree.
        if (ActiveClimbTreePosition.HasValue && MapMarkerRecord.KeyFor(ActiveClimbTreePosition.Value) == key)
        {
            return true;
        }
        if (_litStations.Contains(key))
        {
            return true;
        }
        if (ForgeMarkers.TryGetValue(key, out ForgeMarkerInfo forge))
        {
            return (Sim.Current?.WorldClockDays ?? 0.0) >= forge.ReactivateAtClock;
        }
        // Knowledge source: active (bright) while the party still has something to
        // learn from it; inactive (dim) once every concept it teaches is known in
        // either store. Derived live so learning the same concept elsewhere (a
        // scroll, another stone) dims this one even while its chunk is unloaded.
        if (KnowledgeSourceMarkers.TryGetValue(key, out KnowledgeSourceSimState source))
        {
            return source.HasUnlearned(Sim.Current?.player);
        }
        return false;
    }

    // ---- Character names ---------------------------------------------------

    public bool IsNameKnown(ConversationData character)
    {
        if (character == null)
        {
            return false;
        }
        return (Banked?.KnownNames.Contains(character) ?? false)
            || (Active?.KnownNames.Contains(character) ?? false);
    }

    // Returns true only on a new introduction.
    public bool LearnName(ConversationData character)
    {
        if (character == null || IsNameKnown(character))
        {
            return false;
        }
        Knowledge store = Active;
        if (store == null)
        {
            return false;
        }
        store.KnownNames.Add(character);
        return true;
    }

    // ---- Species / bestiary ------------------------------------------------

    public bool IsSpeciesDiscovered(SpeciesData species)
    {
        if (species == null)
        {
            return false;
        }
        return (Banked?.DiscoveredSpecies.Contains(species) ?? false)
            || (Active?.DiscoveredSpecies.Contains(species) ?? false);
    }

    // Records a species discovery and fires onSpeciesDiscovered. Returns true on
    // first discovery; subsequent calls for the same species are silent. Species
    // whose base MobData.appearsInBestiary is false (villagers, livestock) skip
    // the entry and the announcement — they're "common knowledge". A null species
    // is a silent no-op.
    public bool DiscoverSpecies(SpeciesData species)
    {
        if (species == null || species.mob == null || !species.mob.appearsInBestiary
            || IsSpeciesDiscovered(species))
        {
            return false;
        }
        Knowledge store = Active;
        if (store == null)
        {
            return false;
        }
        store.DiscoveredSpecies.Add(species);
        onSpeciesDiscovered?.Invoke(species);
        return true;
    }

    // All discovered species, one per species even when present in both stores
    // (party pool ∪ active member). Backs the bestiary screen.
    public IEnumerable<SpeciesData> EnumerateBestiary()
    {
        var seen = new HashSet<SpeciesData>();
        Knowledge banked = Banked;
        if (banked != null)
        {
            foreach (SpeciesData species in banked.DiscoveredSpecies)
            {
                if (seen.Add(species))
                {
                    yield return species;
                }
            }
        }
        Knowledge active = Active;
        if (active != null)
        {
            foreach (SpeciesData species in active.DiscoveredSpecies)
            {
                if (seen.Add(species))
                {
                    yield return species;
                }
            }
        }
    }

    // ---- Runes -------------------------------------------------------------

    public bool IsRuneKnown(SpeciesData species, int position)
    {
        if (species == null)
        {
            return false;
        }
        int bit = 1 << position;
        return ((Banked != null && Banked.KnownRunes.TryGetValue(species, out int banked) ? banked : 0) & bit) != 0
            || ((Active != null && Active.KnownRunes.TryGetValue(species, out int active) ? active : 0) & bit) != 0;
    }

    // Record `position` of `species`' sequence as known by the active member.
    // True when it was new.
    public bool LearnRune(SpeciesData species, int position)
    {
        Knowledge store = Active;
        if (species == null || store == null || position < 0
            || position >= species.RunesFlat.Length || IsRuneKnown(species, position))
        {
            return false;
        }
        store.KnownRunes.TryGetValue(species, out int mask);
        store.KnownRunes[species] = mask | (1 << position);
        return true;
    }

    // ---- Item display names ------------------------------------------------

    // Single read-side for item names — returns the placeholder while the
    // item is unidentified, the real displayName otherwise. All UI that
    // renders an item name should route through this so the inventory,
    // recipe list, and cook announcement stay in sync.
    public string GetItemDisplayName(ItemData data)
    {
        if (data == null)
        {
            return string.Empty;
        }
        if (!IsItemIdentified(data))
        {
            return data.unidentifiedDisplayName.ToString();
        }
        // Scrolls auto-derive their identified name from the concept they
        // teach ("Scroll of <region name>", etc) so authors don't have to
        // keep the displayName field in sync with the concept ref. The
        // unidentified path above still uses the static placeholder
        // (typically "Unknown Scroll") so the reveal moment shows the
        // specific thing the scroll teaches in one go.
        if (data is ScrollData scroll)
        {
            return scroll.GetEffectiveDisplayName();
        }
        return data.displayName.ToString();
    }

    // State-aware overload: composes the permanent weapon-mod affixes carried by
    // the live item onto the base name (e.g. "Fragile bomb of Lightning"). Routes
    // the noun through the ItemData overload above, so an unidentified item still
    // shows only its placeholder — affixes are withheld until it's identified
    // rather than leaking the reveal.
    public string GetItemDisplayName(ItemState item)
    {
        if (item == null)
        {
            return string.Empty;
        }
        string baseName = GetItemDisplayName(item.data);
        if (!IsItemIdentified(item.data))
        {
            return baseName;
        }
        return WeaponNameGenerator.Compose(baseName, item);
    }
}
