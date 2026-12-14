using System;
using Godot;

// What every entry that places a SPECIES shares: the species itself, the
// walkability gates a body needs, and the row-driven parts of a spawn (the
// population's starting behaviour, the row's carried loot). The per-individual
// fields differ by kind and live below: a fighting mob's on MobSpawnEntry, a
// named NPC's on its NpcData — so neither carries knobs the other's spawn
// ignores.
[GlobalClass]
public abstract partial class CreatureSpawnEntry : SpawnEntryData
{
    // The creature this entry spawns. See SpeciesData.
    [Export] public SpeciesData species;

    public override Texture2D PaletteIcon => species?.mob?.bestiaryPortrait;

    // Mobs require flat terrain to keep physics from knocking them off step
    // edges into the cliff face below. Water-bound mobs are exempt — they spawn
    // in the water column, where the dry-ground flatness test is meaningless
    // (and would reject every submerged cell).
    public override bool RequireFlatTerrain => species?.mob?.CanTraverseLand != false;

    // Cave pockets pre-validate only the spawn column itself, so a wall-
    // adjacent column passes — and a mob whose hitbox is wider than the
    // column's lateral half-voxel margin can wind up clipped into the
    // wall. Forcing all 4 lateral neighbors air gives mobs a corridor
    // they can settle into. Water-bound mobs are exempt — their lateral
    // neighbors are water, not air, so this check would always reject them.
    public override bool RequireLateralClearance => species?.mob?.CanTraverseLand != false;

    public override bool IsMobEntry => true;

    // Which species this one is, for the hover readout and the panel title.
    public override string VariantName()
        => species != null ? species.ResourcePath.GetFile().GetBaseName() : null;

    // Authoritative spawn gate: sample the navigation walkability column with
    // this mob's own traversal profile (body radius, step/headroom) and accept
    // only if it yields a walkable surface at the spawn height. Catches spots
    // the cheaper flat/lateral gates miss — a body too wide for the slot,
    // diagonal walls, insufficient headroom — so a mob never spawns somewhere
    // it then can't stand or navigate out of. world is null at worldgen, so
    // this is a pure voxel-grid test (no path-blocker awareness needed — no
    // entity nodes exist yet, and overlap is handled by MinSpacing).
    public override bool IsSpawnPositionWalkable(WorldState ws, Vector3 position)
    {
        MobData data = species?.mob;
        if (data == null)
        {
            // No profile to test against — defer to the other gates.
            return true;
        }
        var profile = new TraversalProfile(data);
        int wx = Mathf.FloorToInt(position.X);
        int wz = Mathf.FloorToInt(position.Z);
        int anchorY = Mathf.FloorToInt(position.Y);
        var cells = new WalkabilityCell[WalkabilityGrid.MaxColumnLayers];
        WalkabilityGrid.SampleColumn(ws, null, profile, wx, anchorY, wz, cells, 0);
        // Layers are packed from slot 0 (highest surface) until the first
        // non-walkable slot; accept if any standable layer sits at the spawn
        // height (±1 voxel of float slack).
        for (int layer = 0; layer < WalkabilityGrid.MaxColumnLayers; layer++)
        {
            WalkabilityCell c = cells[layer];
            if (!c.Walkable)
            {
                break;
            }
            if (Mathf.Abs(c.surfaceY - anchorY) <= 1)
            {
                return true;
            }
        }
        return false;
    }

    // The behaviour nodes of the brain THIS entry's species runs — the exact
    // set a valid initialBehavior can come from.
    public string[] BehaviorNodeNames()
    {
        Godot.Collections.Array<BehaviorNode> nodes = SpeciesData.BrainFor(species, species?.mob)?.behaviors;
        if (nodes == null)
        {
            return null;
        }
        var names = new System.Collections.Generic.List<string>();
        // Count hoisted: this is a Godot.Collections.Array, so .Count is a
        // native call per iteration.
        int count = nodes.Count;
        for (int i = 0; i < count; i++)
        {
            BehaviorNode node = nodes[i];
            if (node?.name != null && !node.name.IsEmpty)
            {
                names.Add(node.name.ToString());
            }
        }
        names.Sort();
        return names.ToArray();
    }

    protected static void ApplyLifeState(MobSimState state, bool respawnsOnRest, bool dead, bool invulnerable)
    {
        state.RespawnsOnRest = respawnsOnRest && !dead;
        state.Invulnerable = invulnerable;
        if (dead)
        {
            state.Alive = false;
            state.PlacedDead = true;
            state.Health = 0f;
        }
    }

    // Which behaviour a spawn of this entry starts in, or null for the brain's
    // own. `own` (the individual's) wins outright; otherwise the row's
    // population rule rolls its fraction. The fraction has nothing to be a
    // fraction of at an authored position, so there the row's behaviour is
    // taken as named.
    //
    // The draw happens only when a row names a behaviour and the position was
    // not authored, so a row without one shifts no roll behind it.
    protected static StringName InitialBehaviorFor(StringName own, Random rng, SpawnContext context)
    {
        if (own is not null && !own.IsEmpty)
        {
            return own;
        }
        StringName rowBehavior = context?.InitialBehavior;
        if (rowBehavior is null || rowBehavior.IsEmpty)
        {
            return null;
        }
        return context.AuthoredPosition || rng.NextDouble() < context.InitialBehaviorChance
            ? rowBehavior
            : null;
    }

    // Collect the individual's carried loot, then each of the row's items whose
    // chance rolls, into what it drops beside its body's drops. Like
    // InitialBehaviorFor, an authored position takes the row's as named. An item
    // draws only at a real fraction, so a list without carried loot shifts no
    // roll.
    protected static void AddCarriedLoot(MobSimState state, Godot.Collections.Array<ItemCount> own,
        Random rng, SpawnContext context)
    {
        Godot.Collections.Array<ItemCountRange> rowLoot = context?.CarriedLoot;
        bool rowHasLoot = rowLoot != null && rowLoot.Count > 0;
        bool ownCarries = own != null && own.Count > 0;
        if (!rowHasLoot && !ownCarries)
        {
            return;
        }
        var merged = new System.Collections.Generic.List<ItemState>();
        if (ownCarries)
        {
            foreach (ItemCount item in own)
            {
                if (item != null)
                {
                    ItemCountRange.AppendStates(item.descriptor, item.count, merged);
                }
            }
        }
        if (rowHasLoot)
        {
            foreach (ItemCountRange row in rowLoot)
            {
                if (row != null && (context.AuthoredPosition || row.RollPresent(rng)))
                {
                    ItemCountRange.AppendStates(row.item, row.RollCount(rng), merged);
                }
            }
        }
        if (merged.Count == 0)
        {
            return;
        }
        state.Loot = merged;
    }
}
