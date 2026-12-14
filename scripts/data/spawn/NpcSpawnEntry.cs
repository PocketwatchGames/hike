using System;
using Godot;

// A named NPC: one individual, described WHOLLY by its NpcData file — look,
// conversation, language, stock, gifts, whether it is placed dead. The entry
// holds only what the palette row decides (the species: villager or fairy) and
// which individual this is, so a placement's panel is its name and the `npc`
// pick, and the individual itself is edited in the Godot inspector.
//
// **An NPC always spawns chunk-streamed and untamed.** Becoming a companion is a
// RUNTIME transition and owns both halves of itself: Mob.Tame flips
// MobSimState.Tamed once loyalty crosses MobData.tameLoyalty, and
// Sim.PromoteMobToPersistent moves the mob out of its chunk bucket into the
// persistent store at that same moment.
[GlobalClass]
public partial class NpcSpawnEntry : CreatureSpawnEntry
{
    // Who this is. Picked per placement; a shared palette entry leaves it null
    // and refuses to place until one is picked.
    [Export] public NpcData npc;

    // No PaletteScene: the rig's root is a Mob, which cannot run without a
    // MobSimState, so there is nothing safe to render an icon from.
    public override Texture2D PaletteIcon => npc?.appearance?.portrait ?? base.PaletteIcon;

    // The individual names the variant: "npc: festering_man".
    public override string VariantName()
    {
        if (npc != null && !string.IsNullOrEmpty(npc.ResourcePath))
        {
            return npc.ResourcePath.GetFile().GetBaseName();
        }
        return base.VariantName();
    }

    // The placement's whole say is which individual it is; everything else is
    // the NpcData's (edited in the Godot inspector) or the palette row's.
    public override bool ShowsProperty(StringName name)
    {
        return name == PropertyName.npc;
    }

    public override string MissingPlacementValue()
    {
        return npc == null ? "no npc" : null;
    }

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (species == null || !CheckPlaceable(position, context, out bool bare))
        {
            return;
        }
        NpcData who = bare ? null : npc;
        // Lazy fallback, for MobSpawnEntry's reason. Which way a villager
        // standing in a doorway looks is the whole point of placing one by hand.
        float rotationY = context?.FacingY ?? (float)(rng.NextDouble() * Mathf.Pi * 2f);
        MobSimState state = species.CreateState(position, rotationY, sceneOverride: who?.appearance?.scene);
        if (state == null)
        {
            return;
        }
        state.SpawnConditions = context?.SpawnConditions ?? ESpawnConditions.None;
        // An individual: once dead, a rest does not bring them back.
        ApplyLifeState(state, respawnsOnRest: false, who?.dead ?? false, who?.invulnerable ?? false);
        StringName behavior = InitialBehaviorFor(null, rng, context);
        if (behavior != null)
        {
            state.InitialBehavior = behavior;
        }
        AddCarriedLoot(state, who?.carriedLoot, rng, context);
        if (who != null)
        {
            ApplyIndividual(state, who);
        }
        ws.AddEntity(state);
    }

    private static void ApplyIndividual(MobSimState state, NpcData who)
    {
        state.Appearance = who.appearance;
        if (who.idleAnimation is not null && !who.idleAnimation.IsEmpty)
        {
            state.IdleAnimation = who.idleAnimation;
        }
        if (who.language != null)
        {
            state.Language = who.language;
        }
        if (who.conversation != null)
        {
            state.Conversation = who.conversation;
        }
        foreach (LoyaltyGift gift in who.loyaltyGifts)
        {
            if (gift != null)
            {
                state.LoyaltyGifts.Add(gift.CreateState());
            }
        }
        foreach (MobInventoryData entry in who.inventory)
        {
            ItemState itemState = entry?.item?.CreateState();
            if (itemState == null)
            {
                continue;
            }
            itemState.SetCount(Mathf.Max(1, entry.count));
            state.Inventory.Add(new MobInventoryItem
            {
                item = itemState,
                loyaltyCost = entry.loyaltyCost,
                secret = entry.secret,
            });
        }
        foreach (ItemTagPreference pref in who.itemPreferences)
        {
            if (pref != null)
            {
                state.ItemPreferences.Add(pref);
            }
        }
        foreach (ItemData wanted in who.wantedItems)
        {
            if (wanted != null)
            {
                state.WantedItems.Add(wanted);
            }
        }
        state.RecruitTemplate = who.recruitTemplate;
    }
}
