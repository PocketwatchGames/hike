using Godot;

// Charts a named buried treasure onto the player's map. A treasure map item is a
// ScrollData carrying this concept; a knowledge stone or an NPC's TeachAction can
// grant the same chart. The link to the treasure is fixed when the world is
// built — the treasure is buried under a name (a zone's treasureName, or a named
// buried spot in the painter) and this concept's treasureName matches it — so a
// given map always points at the same treasure.
// [Tool]: in the item closure (ItemEvent → ItemData) — see
// the [Tool]-parent rule in the root CLAUDE.md.
[Tool]
[GlobalClass]
[AuthoringKind("Treasure map (by name)")]
public partial class TreasureMapTeachable : TeachableConcept
{
    // Name of the treasure to chart — a zone's ZoneGenData.treasureName, or the
    // name a buried spot was given in the painter.
    [Export] public string treasureName = "";

    // Player-facing name of the map ("Treasure Map", "Map of the Old City").
    // Authored here because a treasure spot is a worldgen string, not a named
    // Data resource to derive a name from.
    [Export] public string mapName = "";

    public enum ERotation
    {
        // A heading fixed by the treasure's position, so every map drawn of one
        // spot turns the same way.
        Derived,
        // The world map's heading — easy to read against it.
        North,
        // rotationDegrees off the world map's heading.
        Explicit,
    }

    private ERotation _rotationMode = ERotation.Derived;
    [Export] public ERotation rotationMode
    {
        get => _rotationMode;
        set
        {
            if (_rotationMode == value)
            {
                return;
            }
            _rotationMode = value;
            // Shows or hides rotationDegrees; deferred so the inspector isn't
            // rebuilt from inside its own callback.
            CallDeferred(MethodName.NotifyPropertyListChanged);
        }
    }

    // Clockwise from north-up. Only read when rotationMode is Explicit.
    [Export(PropertyHint.Range, "-180,180,1,degrees")] public float rotationDegrees = 0f;

    // Zoom: metres from the dig spot to the top edge of the map.
    [Export(PropertyHint.Range, "16,200,1,suffix:m")] public float viewRadiusMeters = 48f;

    // How far round the dig spot the map depicts. Everything past it reads as
    // uncharted, whatever the party has explored: the map is a drawing, not the chart.
    [Export(PropertyHint.Range, "4,200,1,suffix:m")] public float revealRadiusMeters = 36f;

    // The drawing's edge runs this many metres either side of revealRadiusMeters,
    // cut raggedly by the map's reveal noise like every map edge. 0 = a clean circle.
    [Export(PropertyHint.Range, "0,64,0.5,suffix:m")] public float revealNoiseMarginMeters = 8f;

    public override void _ValidateProperty(Godot.Collections.Dictionary property)
    {
        if (property["name"].AsStringName() == PropertyName.rotationDegrees && _rotationMode != ERotation.Explicit)
        {
            property["usage"] = (int)(property["usage"].As<PropertyUsageFlags>() & ~PropertyUsageFlags.Editor);
        }
    }

    // The map's heading for a treasure at `location`, as fed to the minimap
    // shader's map_rotation.
    public float ResolveRotation(Vector3 location)
    {
        switch (rotationMode)
        {
            case ERotation.North:
                return WorldMapScreen.NorthMapRotation;
            case ERotation.Explicit:
                return WorldMapScreen.NorthMapRotation + Mathf.DegToRad(rotationDegrees);
            default:
                return TreasureMapState.DeriveRotation(location);
        }
    }

    public override string GetDisplayName()
    {
        return mapName;
    }

    // A map is already an object — its scroll is titled by the map's own name.
    public override string ScrollTitle()
    {
        return mapName;
    }

    // The first map the player ever picks up opens the world map on itself, so
    // they learn where maps live. Pickup only: a stone or an NPC charting a map
    // mid-conversation must not throw the world map over it.
    public override void OnLearnedFromScroll(Player player)
    {
        WorldState ws = player?.Sim?.WorldState;
        StringName flag = ws?.SimData?.foundFirstMapVariable;
        if (flag is null || flag.IsEmpty || ws.SimState.ScriptVars.GetBool(flag))
        {
            return;
        }
        ws.SimState.ScriptVars.SetBool(flag, true);
        // RevealTreasureMap appends, so the new map is the last one.
        GameClient.Current?.OpenTreasureMap(ws.SimState.TreasureMaps[^1]);
    }

    public override bool Teach(Player player)
    {
        return player?.Sim?.WorldState?.RevealTreasureMap(this) ?? false;
    }

    public override bool IsKnown(Player player)
    {
        WorldState ws = player?.Sim?.WorldState;
        if (ws == null || string.IsNullOrEmpty(treasureName))
        {
            return false;
        }
        // Known only once the map is actually in hand. A dug-up treasure isn't
        // in the registry, so it reads as still-teachable rather than silently
        // dimming its source.
        return ws.TreasureSpots.TryGetValue(treasureName, out Vector3 location)
            && (ws.SimState?.HasTreasureMapAt(location) ?? false);
    }
}
