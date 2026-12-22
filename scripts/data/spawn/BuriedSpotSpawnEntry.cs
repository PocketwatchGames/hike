using System;
using Godot;

// Something buried in the ground: WHAT is buried (an item, or an entity such as
// a chest or an ambush) and what kind of spot it is (its style — the tell above
// ground, the mound it leaves).
//
// The contents are on the ENTRY, not the style, because they are what varies
// per spot: a hand-placed treasure forks this entry and picks its items in the
// painter's property panel, and a scatter list names a shared one (a carrot
// patch) once.
//
// A NAMED spot is a treasure. The name arrives on the SpawnContext (a named
// painter placement, a zone's treasureName) and is registered in
// WorldState.TreasureSpots, which the .hike header carries — that is what a
// treasure map points at.
//
// Remember-vs-forget is decided by WHERE a spot is placed, not by a flag: a
// hand-placed one stays dug, one on a scatter row is forage (IForageEntry) and
// is buried again elsewhere in its chunk `regrowDays` after it is dug.
[GlobalClass]
public partial class BuriedSpotSpawnEntry : SpawnEntryData, IForageEntry
{
    // Shared buried_spot.tscn (carries the BuriedSpot script + model anchor).
    [Export] public PackedScene scene;

    public override PackedScene PaletteScene => scene;

    // The items sprayed out of the hole when it is dug — the same rows a chest
    // holds, rolled at spawn into the sim state, so a spot that rolled "3
    // carrots" always yields 3.
    [Export] public ItemCountRange[] contents = [];

    // An ENTITY buried here — a chest, a mob that bursts out — spawned through
    // the normal spawn path at dig time, so its contents stay sealed until then.
    // May accompany `contents`: both fire.
    [Export] public SpawnEntryData payload;

    // How the spot reads and feels. Required — a spot with no style has no
    // mound and no dig feedback to give.
    [Export] public BuriedSpotStyleData style;

    // Restrict SCATTERED placement to flat patches (the column and its 8
    // neighbours share a height) so the hint and mound sit level and the dug-up
    // payload doesn't tumble down a slope. A hand-placed spot skips the gate.
    [Export] public bool requireFlat = true;

    public override bool RequireFlatTerrain => requireFlat;

    // In-world days from digging a SCATTERED spot until it is buried again
    // somewhere else in its chunk. A hand-placed spot stays dug.
    [Export(PropertyHint.Range, "1,60,1,or_greater")] public int regrowDays = 5;

    public int RegrowDays => regrowDays;

    private static readonly StringName[] Order =
    {
        PropertyName.contents, PropertyName.payload, PropertyName.style,
    };

    public override StringName[] PropertyOrder => Order;

    // `requireFlat` and `regrowDays` act only on a scattered spot (TrySpawn
    // skips the gate for an authored position, and a placed spot stays dug), so
    // on a placement they are controls that change nothing.
    public override bool ShowsProperty(StringName name)
    {
        return name != PropertyName.requireFlat && name != PropertyName.regrowDays && base.ShowsProperty(name);
    }

    // What is buried names the individual: "buried_spot: scroll_vyeshal_vocab2",
    // or "crown +2" for a spot holding three kinds of thing.
    public override string VariantName()
    {
        ItemData first = null;
        int kinds = 0;
        foreach (ItemCountRange row in contents ?? [])
        {
            if (row?.item?.item == null)
            {
                continue;
            }
            first ??= row.item.item;
            kinds++;
        }
        if (first != null && !string.IsNullOrEmpty(first.ResourcePath))
        {
            string name = first.ResourcePath.GetFile().GetBaseName();
            return kinds > 1 ? $"{name} +{kinds - 1}" : name;
        }
        return payload != null ? PaletteName(payload) : null;
    }

    public override string MissingPlacementValue()
    {
        return !HasContents() && payload == null ? "nothing is buried — add contents or a payload" : null;
    }

    private bool HasContents()
    {
        foreach (ItemCountRange row in contents ?? [])
        {
            if (row?.item?.item != null)
            {
                return true;
            }
        }
        return false;
    }

    // The items sprayed out of the hole when it is dug.
    protected virtual void AppendContents(System.Collections.Generic.List<ItemState> into, Random rng)
    {
        ItemCountRange.ResolveAll(contents, rng, into);
    }

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (scene == null || style == null)
        {
            return;
        }
        if (!CheckPlaceable(position, context, out bool bare))
        {
            return;
        }
        var state = new BuriedSpotSimState(position, scene, style)
        {
            Payload = payload,
            RotationY = FacingY(context),
        };
        if (!bare)
        {
            AppendContents(state.Contents, rng);
        }
        string name = context?.AuthoredName;
        if (!string.IsNullOrEmpty(name))
        {
            if (ws.TreasureSpots.ContainsKey(name))
            {
                // A map names ONE place, so a second spot under the same name
                // would be undiggable-by-map at best. The first claim wins.
                GD.PushError($"BuriedSpotSpawnEntry at {position}: treasure name '{name}' is already "
                    + $"buried at {ws.TreasureSpots[name]} — this spot is placed unnamed.");
            }
            else
            {
                state.TreasureName = name;
                ws.TreasureSpots[name] = position;
            }
        }
        ws.AddEntity(state);
    }
}
