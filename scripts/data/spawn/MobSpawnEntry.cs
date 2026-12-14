using System;
using Godot;

[GlobalClass]
public partial class MobSpawnEntry : CreatureSpawnEntry
{
    // The elite signature this spawn wears, or null for an ordinary mob. It
    // lives HERE rather than on the species because being elite is a property of
    // one spawn, not of a creature: an elite goblin is the same bestiary row,
    // discovery and kill-quest target as a plain one, and pairing the field with
    // `species` spares the species x loadout x elite crossproduct a file each.
    // See EliteData.
    [Export] public EliteData elite;

    // Difficulty tier floor for THIS placement — a FLOOR, not a final answer.
    // The painted difficulty layer adds on top via SpawnContext.MobLevel, so
    // this raises a mob above its area rather than pinning it. 0 = base.
    [Export(PropertyHint.Range, "0,4,1")] public int level = 0;

    // The behaviour THIS individual starts in instead of its brain's idle (e.g.
    // "Wander"), always. Set on a placement's own copy; a shared entry leaves it
    // empty, because how many of a creature wander is a population rule and
    // belongs to the row that places them (SpawnRow.initialBehavior). Empty
    // defers to that row, then to the brain.
    [Export] public StringName initialBehavior;

    // Items THIS individual carries on top of its body's drops, always — a
    // hand-placed goblin holding the key. Set on a placement's own copy; a shared
    // entry leaves it empty, because which of a creature carry something is a
    // population rule and belongs to the row (SpawnRow.carriedLoot). Adds to the
    // row's rather than replacing it.
    [Export] public Godot.Collections.Array<ItemCount> carriedLoot = new();

    // Whether a rest brings this creature back after it dies. On for a
    // population (the goblins of a camp); off for a one-off boss who stays dead.
    // A named NPC is never a population (NpcSpawnEntry).
    [Export] public bool respawnsOnRest = true;

    // THIS individual is placed already dead: a body lying where it was put,
    // with no death played (no death drops, no kill credit). Its carriedLoot is
    // what a member finds by searching it (Mob.SearchBody). It stays dead through
    // a rest whatever respawnsOnRest says. Set on a placement's own copy, never on
    // a shared entry.
    [Export] public bool dead;

    // THIS individual cannot be hurt, and nothing hostile picks it as a target.
    // Health, armor and status damage are all untouched; a scripted kill
    // (KillSpeakerAction) still works. Set on a placement's own copy.
    [Export] public bool invulnerable;

    public override string[] NameCandidates(StringName property)
    {
        return property == PropertyName.initialBehavior
            ? BehaviorNodeNames()
            : base.NameCandidates(property);
    }

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (species == null)
        {
            return;
        }
        // Written out rather than through SpawnEntryData.FacingY because the
        // fallback must stay LAZY: a crowd nobody aimed wants a random yaw each,
        // and a call would burn a draw on the aimed ones too and shift every roll
        // behind it.
        float rotationY = context?.FacingY ?? (float)(rng.NextDouble() * Mathf.Pi * 2f);
        // Layer the per-area worldgen level field (and underground bonus) onto this
        // placement's authored floor, then hand the final tier to CreateState so the
        // mob's vitals are scaled to it at construction (before this state is baked
        // into the .hike). The constructor forces non-dangerous mobs to 0, so
        // computing a tier here for prey is harmless.
        int spawnLevel = context != null
            ? context.MobLevel(position, level)
            : Math.Max(0, level);
        MobSimState state = species.CreateState(position, rotationY, elite,
            level: spawnLevel, levelScalePerLevel: ws.SimData?.levelScalePerLevel ?? 1.5f);
        if (state == null)
        {
            return;
        }
        state.SpawnConditions = context?.SpawnConditions ?? ESpawnConditions.None;
        ApplyLifeState(state, respawnsOnRest, dead, invulnerable);
        StringName behavior = InitialBehaviorFor(initialBehavior, rng, context);
        if (behavior != null)
        {
            state.InitialBehavior = behavior;
        }
        AddCarriedLoot(state, carriedLoot, rng, context);
        ws.AddEntity(state);
    }
}
