using Godot;
using System.Collections.Generic;

public class DoorSimState : EntitySimState, IVoxelStamper
{
    public bool Active = true;
    // Null once a key has opened it — unlocking is permanent.
    public LockData Lock;

    // Bottom cell of the doorway column this door makes opaque while closed.
    // Runtime-only and deliberately NOT serialized: it is derived from the seat
    // position against world voxels, and resolving it once (see
    // Door.ResolveOccluderBase) is what keeps the load-time stamp and the
    // runtime toggle writing the same cells. Null until first resolved, which
    // also marks a door the load-time stamp has never seen.
    public Vector3I? OccluderBase;

    public DoorSimState(Vector3 worldPosition, float rotationY, PackedScene scene)
        : base(worldPosition, scene)
    {
        RotationY = rotationY;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return Door.Create(sim, this);
    }

    // Navigation follows the voxel stamp below, which flips with the leaf; a
    // spawn-time blocker from the leaf collider would outlive its opening.
    public override void GetPathBlockerCells(Node3D entity, List<Vector3I> outCells) { }

    // The doorway column, following the leaf: Barrier while closed (opaque to
    // sunlight, block light and navigation) — ClearBarrier for a see-through door,
    // which blocks navigation only — and Opening while open. Active ==
    // closed, the same way Door.Create derives its own _open.
    //
    // Open writes Opening, not Air. Opening is empty in every sense that matters
    // here — passable, invisible, transparent to light — but the ceiling cutaway
    // reads it as wall, so the masonry above a doorway stays put instead of
    // appearing and disappearing as the door swings.
    //
    // This is NOT a substitute for authoring the aperture. A door owns a single
    // column (see Door.ResolveOccluderBase), so it could not carry a wider one
    // anyway, and it never carves: what the stamp buys is that a door can't
    // DESTROY the aperture by swinging open, which is what would happen if the
    // open state reverted to plain Air.
    public VoxelStamp ResolveStamp(WorldState world)
    {
        return VoxelStamp.Column(
            Door.ResolveOccluderBase(world, this),
            Mathf.Max(1, Door.GetOccluderHeight(Scene)),
            Active ? Door.GetClosedBlock(Scene) : Blocks.OpeningId,
            carves: false);
    }
}

// Player-operated (and optionally lever-linked) trapdoor. Persists whether the
// leaf is currently open and the link tag a Lever targets it by.
public class TrapdoorSimState : EntitySimState
{
    // True == leaf swung open. Persisted so a reloaded world snaps back to how
    // the player left it.
    public bool Open;

    // Shared key a Lever pulls this trapdoor by. Empty = player-operated only.
    // Distinct from EntitySimState.Tag, which is the subscene variant pool —
    // reusing that would make the trapdoor stop spawning unconditionally.
    public string LinkTag = "";

    public TrapdoorSimState(Vector3 worldPosition, float rotationY, PackedScene scene)
        : base(worldPosition, scene)
    {
        RotationY = rotationY;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return Trapdoor.Create(sim, this);
    }

    // The leaf is a floor you walk over, not an obstacle.
    public override void GetPathBlockerCells(Node3D entity, List<Vector3I> outCells) { }
}

// A coil of rope at the top of a drop. Persists only whether it has been thrown:
// WHERE the rope hangs is re-derived from the coil's seat and authored facing
// every time the entity materializes (LadderKit.Deploy), so a stored line can
// never disagree with the voxels it hangs against.
public class LadderKitSimState : EntitySimState
{
    // True once the ladder is built. One-way — see LadderKit.
    public bool Deployed;

    public LadderKitSimState(Vector3 worldPosition, float rotationY, PackedScene scene)
        : base(worldPosition, scene)
    {
        RotationY = rotationY;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return LadderKit.Create(sim, this);
    }
}

// A pull-lever that remote-triggers trapdoors sharing its target link tag.
public class LeverSimState : EntitySimState
{
    // LinkTag of the trapdoor(s) this lever throws. Empty = wired to nothing.
    public string TargetLinkTag = "";

    // Current handle position (persisted so a reloaded lever keeps its throw).
    public bool On;

    public LeverSimState(Vector3 worldPosition, float rotationY, PackedScene scene)
        : base(worldPosition, scene)
    {
        RotationY = rotationY;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return Lever.Create(sim, this);
    }
}

public class TorchSimState : EntitySimState
{
    public bool Active = true;

    public TorchSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return Torch.Create(sim, this);
    }
}

// What a CampStation is for, each a tab of the camp screen. Written into .tres and
// .hike: append only.
public enum ECampService : byte
{
    // Light, warmth and somewhere to camp.
    None = 0,
    // Every recipe that isn't cooked.
    Crafting = 1,
    Repair = 2,
    // Storage. Every camp has the tab; a station with this service opens on it.
    Stash = 3,
    // The cooked recipes (RecipeData.cooked).
    Cooking = 4,
    // A bed or tent. It has its own screen, not a camp-screen tab.
    Sleep = 5,
}

public static class CampServices
{
    // Whether the service's work goes through the camp's job queue.
    public static bool WorksQueue(this ECampService service)
        => service is ECampService.Crafting or ECampService.Repair or ECampService.Cooking;

    // Whether the service is a tab of the camp screen.
    public static bool HasTab(this ECampService service)
        => service is ECampService.Crafting or ECampService.Repair or ECampService.Cooking or ECampService.Stash;
}

// One object of a camp: a campfire, cookpot, crafting station, anvil, stash or bed.
// What the camp's stations share is on its Campsite, not here.
public class CampStationSimState : EntitySimState
{
    // The spawn entry's default danger-zone radius (meters) — see
    // EntitySimState.HazardRadius.
    public const float DefaultHazardRadius = 1.25f;

    public ECampService Service;

    // Works only once lit. One without a fire is always ready.
    public bool HasFire;
    // One-way: once lit it stays lit.
    public bool Lit;
    public bool Ready => !HasFire || Lit;

    // Keeps to itself even inside a campsite's radius.
    public bool Standalone;

    // The CampsiteSimState.Id it belongs to, set as the world is finished. 0 = not
    // linked yet.
    public int CampsiteId;
    // Resolved from CampsiteId by Sim.IndexCampsites. Null in the scene editor.
    public CampsiteSimState Campsite;

    public CampStationSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return CampStation.Create(sim, this);
    }
}

public class ChestSimState : EntitySimState
{
    public bool Active = true;
    // Required circumstances for this chest's node to be created (see
    // ESpawnConditions). Authored at worldgen for chests anchored to gated
    // encounters (e.g. Night for campfire encampments). Mirrors
    // MobSimState.SpawnConditions.
    public ESpawnConditions SpawnConditions;
    // What the chest holds: concrete items rolled by whatever placed it
    // (ChestSpawnEntry, WorldGen's distributed zone loot) — the scene itself
    // carries none, so one generic chest.tscn serves every variant. Each stack
    // ejects as one pile on open, and the chest is empty after. Live
    // ItemStates, so per-instance state (a weapon's ammo and mods)
    // rides the wire format with them.
    public readonly List<ItemState> Contents = new();
    // Springs when the chest opens; null = untrapped.
    public RiggedTrapData Trap;

    public ChestSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
    }

    public override bool ShouldSpawn(Sim sim)
    {
        if (!sim.SpawnConditionsMet(SpawnConditions))
        {
            return false;
        }
        return true;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        if (!ShouldSpawn(sim))
        {
            return null;
        }
        return Chest.Create(sim, this);
    }
}

public class BerryTreeSimState : RegrowSimState, IBreakableSimState
{
    public BreakState Break { get; } = new();

    // Number of berries the tree drops when picked. Per-instance so worldgen can
    // vary the payload between bushes; serialized so a stocked bush keeps its
    // count across save/load.
    public int BerryCount;

    // Inherited RegrowAtClock is the harvest deadline: bare (picked) until the
    // in-world clock reaches it, ripe again once reached. A half-harvested forest
    // stays half-harvested across save/load.
    public BerryTreeSimState(Vector3 worldPosition, PackedScene scene, int berryCount)
        : base(worldPosition, scene)
    {
        BerryCount = berryCount;
    }

    public override bool IsRoadObstacle => true;

    public override Node3D CreateEntity(Sim sim)
    {
        return BerryTree.Create(sim, this);
    }
}

public class TrapSimState : EntitySimState
{
    // Default hazard danger-zone radius (meters) — see EntitySimState.HazardRadius.
    // Larger than the fire traps: the spike field is a ~3x3m square.
    public const float DefaultHazardRadius = 2.5f;

    public bool Disarmed;

    public TrapSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return Trap.Create(sim, this);
    }

    // Traps are walked onto (the crumbling floor's leaf is a Solid floor);
    // mobs keep clear through HazardRadius instead.
    public override void GetPathBlockerCells(Node3D entity, List<Vector3I> outCells) { }
}

// Desert hazard plant. Fires a ring of hazard spines on touch/strike (see
// Cactus). A solid, path-blocking obstacle with a small danger disc so mobs
// don't wander into range while idling. No persistent per-instance state — the
// burst cooldown lives on the runtime node.
public class CactusSimState : EntitySimState
{
    // Danger-zone radius (meters) mobs avoid while wandering and never spawn
    // inside — sized to the spine reach. Single source for the spawn entry's
    // [Export] default and the .hike deserialization fallback.
    public const float DefaultHazardRadius = 2f;

    public CactusSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
    }

    public override bool IsRoadObstacle => true;

    public override Node3D CreateEntity(Sim sim)
    {
        return Cactus.Create(sim, this);
    }
}

public class SignpostSimState : EntitySimState
{
    // What this signpost says; the .tscn is shared.
    public InscriptionData Inscription;

    public SignpostSimState(Vector3 worldPosition, PackedScene scene, InscriptionData inscription)
        : base(worldPosition, scene)
    {
        Inscription = inscription;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return Signpost.Create(sim, this);
    }
}

public class KnowledgeSourceSimState : EntitySimState
{
    // What this source says, the tongue it is written in (which drives the
    // scramble on display) and the lesson of it a read teaches
    // (InscriptionData.percent). Null when it only teaches; the .tscn is shared.
    public InscriptionData Inscription;
    // Concepts taught beside the inscription's lesson; null when none.
    public Godot.Collections.Array<TeachableConcept> Teaches;

    public KnowledgeSourceSimState(Vector3 worldPosition, PackedScene scene, InscriptionData inscription,
        Godot.Collections.Array<TeachableConcept> teaches)
        : base(worldPosition, scene)
    {
        Inscription = inscription;
        Teaches = teaches;
    }

    // Grants everything a read teaches: the inscription's lesson, then each
    // concept on `Teaches`.
    public void Teach(Player player)
    {
        if (player == null)
        {
            return;
        }
        Inscription?.Teach(player);
        if (Teaches == null)
        {
            return;
        }
        int count = Teaches.Count;
        for (int i = 0; i < count; i++)
        {
            Teaches[i]?.Teach(player);
        }
    }

    // Whether a read would still teach `player` anything — what keeps a sibling
    // map marker bright (SimState.IsMarkerActive). A source that teaches
    // nothing reads as fully learned.
    public bool HasUnlearned(Player player)
    {
        if (Inscription != null && !Inscription.IsLearned(player))
        {
            return true;
        }
        if (Teaches == null)
        {
            return false;
        }
        foreach (TeachableConcept concept in Teaches)
        {
            if (concept != null && !concept.IsKnown(player))
            {
                return true;
            }
        }
        return false;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return KnowledgeSource.Create(sim, this);
    }
}

// A bed or tent: the camp's Sleep station. Using it opens the sleep screen, not
// the camp screen; a sleep here drinks when its campsite HasWater.
public class BedSimState : CampStationSimState
{
    public BedSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
        Service = ECampService.Sleep;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return Bed.Create(sim, this);
    }
}

// A tree the player can climb to perch in the canopy. Climbing hides the
// player from mobs and lifts the camera into bird's-eye (see Player.
// EnterClimbableTree). No persistent per-instance state — the tree is always
// climbable and the "am I up there" state lives on the Player, not the tree
// (so it survives the tree's chunk streaming out underneath the player).
public class ClimbableTreeSimState : EntitySimState
{
    public ClimbableTreeSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return ClimbableTree.Create(sim, this);
    }
}

public class FireTrapSimState : EntitySimState
{
    // Default hazard danger-zone radius (meters) — see EntitySimState.HazardRadius.
    public const float DefaultHazardRadius = 1f;

    // Random per-instance offset (seconds) added to the trap's first Idle
    // window so neighbouring traps don't fire in lockstep. Rolled once at
    // creation and persisted through save/load — preserving the rhythm
    // matters for replayability of authored swamp encounters.
    public float PhaseOffsetSeconds;

    public FireTrapSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return FireTrap.Create(sim, this);
    }
}

// Smithing forge (weapon/armor granting station). Distinct from a campfire
// cooking station — no lit state, no cook jobs. Inherited RegrowAtClock is the
// cooldown deadline (stamped on use).
public class ForgeSimState : RegrowSimState
{
    // Power tier stamped onto every item the forge mints (see ItemState.level).
    public int Level;

    // Times the forge has been used. Seeds the offered upgrade (ForgeOffer.Resolve)
    // so the offer changes only when the forge is used — the floating preview is
    // always what the player will actually receive.
    public int Uses;

    // Concrete upgrade slot this forge grants into — resolved at bake time from the
    // spawn entry (authored, or position-derived). Fixed for the forge's lifetime;
    // decides which upgrades it offers and which model / marker icon it shows.
    public EUpgradeSlot Slot;

    public ForgeSimState(Vector3 worldPosition, PackedScene scene, int level, EUpgradeSlot slot)
        : base(worldPosition, scene)
    {
        Level = level;
        Slot = slot;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return Forge.Create(sim, this);
    }
}

// Anything the player drinks from (see Fountain). The drink's effects, cooldown
// and enabling flag are the placement's; RegrowAtClock is the only runtime state.
public class FountainSimState : RegrowSimState
{
    public ItemEffect[] Effects;
    // In-world days before it can be drunk from again. 0 = usable any number of times.
    public int CooldownDays;

    public FountainSimState(Vector3 worldPosition, PackedScene scene, ItemEffect[] effects, int cooldownDays)
        : base(worldPosition, scene)
    {
        Effects = effects ?? System.Array.Empty<ItemEffect>();
        CooldownDays = cooldownDays;
    }

    // A well: drinking here takes away thirst. What makes a campsite's beds watered.
    public bool Quenches() => RestoreNeedsEffect.QuenchesThirst(Effects);

    public override Node3D CreateEntity(Sim sim)
    {
        return Fountain.Create(sim, this);
    }
}

// A stone that repairs one piece of gear per cooldown (see MendStone).
public class MendStoneSimState : RegrowSimState
{
    // Sunrises before it can be used again. 0 = usable any number of times.
    public int CooldownDays;

    public MendStoneSimState(Vector3 worldPosition, PackedScene scene, int cooldownDays)
        : base(worldPosition, scene)
    {
        CooldownDays = cooldownDays;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return MendStone.Create(sim, this);
    }
}

// Forageable resource node (mushroom patch, herb clump). A fixed, persistent
// anchor that presents a pickup while ripe and re-grows it after RegrowDays. The
// node owns nothing the player picks up directly — it spawns a transient Loot
// (the mushroom) and re-arms via the inherited RegrowAtClock when that Loot is
// collected, so Loot itself stays a dumb ephemeral pickup. Item + RegrowDays are
// carried here (from ForageSpawnEntry) so one spawner scene serves every
// forageable variant.
public class ForageSpawnerSimState : RegrowSimState
{
    // What every presented pickup is a copy of (e.g. a mushroom). Never handed
    // out itself — each regrow presents ItemState.Duplicate of it.
    public ItemState Item;

    // In-world days from harvest until the pickup regrows.
    public int RegrowDays;

    public ForageSpawnerSimState(Vector3 worldPosition, PackedScene scene, ItemState item, int regrowDays)
        : base(worldPosition, scene)
    {
        Item = item;
        RegrowDays = regrowDays;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return ForageSpawner.Create(sim, this);
    }
}
