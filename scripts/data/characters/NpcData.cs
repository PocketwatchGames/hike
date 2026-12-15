using Godot;
using Godot.Collections;

// One named NPC — everything that makes THIS individual who they are: how they
// look and stand, what they say and in which tongue, what they trade and give,
// whether they can join the party, and whether they are placed alive.
//
// One file per individual, in the folder of the world they live in
// (`worlds/<world>/npcs/` — there is no shared NPC), edited in the Godot
// inspector. A placement or a spawn-list row names the file through
// NpcSpawnEntry.npc and nothing else, so the painter's panel for an NPC is its
// name and this one pick.
[GlobalClass]
public partial class NpcData : Resource
{
    // The look — rig, outfit, hair and skin as ONE authored choice (see
    // NpcAppearanceData). Null = the species' scene in its authored default.
    [Export] public NpcAppearanceData appearance;

    // A clip that replaces the species' shared Idle for this individual
    // ("idle_happy", "idle_old_man"). Must name a clip baked into the rig's
    // animation library. Empty = the species default idle.
    [Export] public StringName idleAnimation;

    // Branching conversation this NPC runs when talked to. Null = none.
    [Export] public ConversationData conversation;

    // Spoken language (scrambles dialogue until the player learns it). Null
    // leaves MobData.language.
    [Export] public LanguageData language;

    // Placed already dead: a body lying where it was put, with no death played
    // (no death drops, no kill credit). carriedLoot is what a member finds by
    // searching it (Mob.SearchBody).
    [Export] public bool dead;

    // Cannot be hurt, and nothing hostile targets it — a story character the
    // plot needs alive. A scripted kill (KillSpeakerAction) still works.
    [Export] public bool invulnerable;

    // Items carried on top of the body's drops — dropped on death, or found by
    // searching a body placed dead.
    [Export] public Array<ItemCount> carriedLoot = new();

    // Loyalty rewards handed back as the player gifts items.
    [Export] public Array<LoyaltyGift> loyaltyGifts = new();

    // Items this individual always takes when offered, one at a time, with or
    // without a loyalty gift to give back — a story hand-in (Father Beems's
    // relics). It then shows in their stock but can't be bought back. Author the
    // item with no value to have nobody else take it and the hand-in earn no
    // loyalty or trade credit. What a world script does on receiving one is its
    // OnItemsGiven hook.
    [Export] public Array<ItemData> wantedItems = new();

    // Merchant stock.
    [Export] public MobInventoryData[] inventory = System.Array.Empty<MobInventoryData>();

    // Taste rules layered ON TOP of the species' MobData.itemPreferences —
    // author only the delta (ItemTagPreference.Fold).
    [Export] public Array<ItemTagPreference> itemPreferences = new();

    // The PlayerState this individual becomes when recruited (a
    // RecruitToPartyAction in their conversation). Null = not recruitable.
    [Export] public PlayerState recruitTemplate;
}
