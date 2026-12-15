using Godot;

// Antica's scripted events: the intro fairy's tutorial, and Father Beems's
// relics.
//
// Each named box below is a painter trigger, and the lesson boxes repeat on
// every entry until something switches them off (WorldScriptApi.Disable). What
// switches each one off is said where it happens: this script, the bridge
// door's Unlock hook (`disable:` the climb and combat boxes and fairy_follow),
// or the festering man's greeting (`disable:this_way3_talk`).
//
//   New game          -> HUD hidden; her greeting; its last line vanishes
//                        her, and closing it brings the HUD back.
//   fairy_follow      -> appears at the `bear_body` waypoint, says `guts`.
//     (leaving it vanishes her again)
//   search bear_corpse-> she vanishes; fairy_follow goes off.
//   tut_climb         -> appears at the `waypoint_climb` waypoint, says `climb`.
//     (leaving it vanishes her again)
//   tut_melee         -> appears over `tut_goblin`, says `melee`.
//   tut_sneak         -> appears at the `sneak_waypoint`, says `sneak`.
//   tut_ranged        -> appears over `goblin_ranged`, says `ranged`.
//     (leaving any of those three vanishes her again)
//   tut_follow        -> appears over the `this_way1` waypoint, says `this_way`.
//   this_way2_start   -> lessons over (tut_follow goes off); appears over
//                        `this_way2`, says `this_way2`.
//   this_way3_start   -> appears over `this_way3`, says `smell`.
//   this_way3_talk    -> guiding over (the two this_way boxes go off); appears
//                        over `this_way4`, says `gross_man`.
//     (leaving any of those four vanishes her again)
//   tut_look          -> appears over `lantern_chest`, says `look`.
//   tut_spade         -> appears over `dead_friend`, says `tasty`.
//     (leaving either vanishes her again)
//   bridge_trigger    -> appears over the `bridge_fairy` waypoint and says
//                        `bridge` on arrival, whether or not the player is
//                        still in the box (it is crossed, not stood in).
//     (leaving it vanishes her again)
//   bridge2_trigger   -> the bridge talks. Each takes the player's controls at
//   bridge3..5_trigger   once, she reappears at its waypoint (`bridge2`..
//                        `bridge5`) and opens that branch as a conversation;
//                        when it closes, its box goes off. bridge3 also turns
//                        off bridge_trigger and bridge2_trigger.
//   weapon pickup     -> once bridge5_trigger has been crossed, the first
//                        weapon picked up with a charged attack: once the
//                        player is out of combat their controls go, she
//                        appears over them and opens `charged_attack`; when
//                        it closes she vanishes. Never again.
//   relic handed to   -> he takes it (NpcData.wantedItems), the trade closes
//   southfork_leader     and he says `reward_progress`; the one that completes
//                        the set says `reward` instead.
//   search dead_friend-> she vanishes for good, the boxes still live go off,
//                        and antica_dead_friend_found is set (what the
//                        festering man's conversation branches on).
//
// A lesson line is said only once she has arrived, and only if the player is
// still in the box by then. Every name constant is tagged with what it names,
// and worldmap_check (and every bake) holds it against the painted world.
[GlobalClass]
public partial class WorldScriptAntica : WorldScriptData
{
    [PlacementName] private const string IntroFairy = "intro_fairy";

    [ScriptVariableName] private const string GutsDone = "antica_guts_done";
    [ScriptVariableName] private const string DeadFriendFound = "antica_dead_friend_found";
    [ScriptVariableName] private const string ChargedAttackStage = "antica_charged_attack";

    // ChargedAttackStage's values.
    private const long ChargedNotYet = 0;
    private const long ChargedArmed = 1;
    private const long ChargedPending = 2;
    private const long ChargedDone = 3;

    // Where she appears: waypoints and named entities.
    [PlacementName] private const string BearBody = "bear_body";
    [PlacementName] private const string BearCorpse = "bear_corpse";
    [PlacementName] private const string ClimbSpot = "waypoint_climb";
    [PlacementName] private const string TutGoblin = "tut_goblin";
    [PlacementName] private const string SneakSpot = "sneak_waypoint";
    [PlacementName] private const string RangedSpot = "goblin_ranged";
    [PlacementName] private const string ThisWay1 = "this_way1";
    [PlacementName] private const string ThisWay2 = "this_way2";
    [PlacementName] private const string ThisWay3 = "this_way3";
    [PlacementName] private const string ThisWay4 = "this_way4";
    [PlacementName] private const string LanternChest = "lantern_chest";
    [PlacementName] private const string DeadFriend = "dead_friend";
    [PlacementName] private const string BridgeSpot = "bridge_fairy";
    [PlacementName] private const string Bridge2Spot = "bridge2";
    [PlacementName] private const string Bridge3Spot = "bridge3";
    [PlacementName] private const string Bridge4Spot = "bridge4";
    [PlacementName] private const string Bridge5Spot = "bridge5";

    // Trigger boxes.
    [TriggerName] private const string BodyTrigger = "fairy_follow";
    [TriggerName] private const string ClimbTrigger = "tut_climb";
    [TriggerName] private const string MeleeTrigger = "tut_melee";
    [TriggerName] private const string SneakTrigger = "tut_sneak";
    [TriggerName] private const string RangedTrigger = "tut_ranged";
    [TriggerName] private const string FollowTrigger = "tut_follow";
    [TriggerName] private const string ThisWay2Trigger = "this_way2_start";
    [TriggerName] private const string ThisWay3Trigger = "this_way3_start";
    [TriggerName] private const string TalkTrigger = "this_way3_talk";
    [TriggerName] private const string LookTrigger = "tut_look";
    [TriggerName] private const string SpadeTrigger = "tut_spade";
    [TriggerName] private const string BridgeTrigger = "bridge_trigger";
    [TriggerName] private const string Bridge2Trigger = "bridge2_trigger";
    [TriggerName] private const string Bridge3Trigger = "bridge3_trigger";
    [TriggerName] private const string Bridge4Trigger = "bridge4_trigger";
    [TriggerName] private const string Bridge5Trigger = "bridge5_trigger";

    // Her conversation keys, said as standing lines.
    [ConversationKey(IntroFairy)] private const string SayGuts = "guts";
    [ConversationKey(IntroFairy)] private const string SayClimb = "climb";
    [ConversationKey(IntroFairy)] private const string SayMelee = "melee";
    [ConversationKey(IntroFairy)] private const string SaySneak = "sneak";
    [ConversationKey(IntroFairy)] private const string SayRanged = "ranged";
    [ConversationKey(IntroFairy)] private const string SayThisWay = "this_way";
    [ConversationKey(IntroFairy)] private const string SayThisWay2 = "this_way2";
    [ConversationKey(IntroFairy)] private const string SaySmell = "smell";
    [ConversationKey(IntroFairy)] private const string SayGrossMan = "gross_man";
    [ConversationKey(IntroFairy)] private const string SayLook = "look";
    [ConversationKey(IntroFairy)] private const string SayTasty = "tasty";
    [ConversationKey(IntroFairy)] private const string SayBridge = "bridge";
    [ConversationKey(IntroFairy)] private const string TalkBridge2 = "bridge2";
    [ConversationKey(IntroFairy)] private const string TalkBridge3 = "bridge3";
    [ConversationKey(IntroFairy)] private const string TalkBridge4 = "bridge4";
    [ConversationKey(IntroFairy)] private const string TalkBridge5 = "bridge5";
    [ConversationKey(IntroFairy)] private const string TalkChargedAttack = "charged_attack";

    [PlacementName] private const string SouthforkLeader = "southfork_leader";
    [ConversationKey(SouthforkLeader)] private const string TalkRelicProgress = "reward_progress";
    [ConversationKey(SouthforkLeader)] private const string TalkRelicReward = "reward";

    // Father Beems's relics — the whole set; also his NpcData.wantedItems.
    [Export] public ItemData[] southforkRelics = System.Array.Empty<ItemData>();

    // How long the party lies there before the fairy speaks.
    [Export(PropertyHint.Range, "0,10,0.1")] public float introConversationDelaySeconds = 1.5f;
    // How long she lingers after the player steps out of a box before she
    // vanishes. Stepping back in, or into another box, cancels it.
    [Export(PropertyHint.Range, "0,5,0.1")] public float leaveGraceSeconds = 1f;
    // How long after the player is out of combat (or picks the weapon up, if
    // they never were in it) before she appears for the charged-attack lesson.
    [Export(PropertyHint.Range, "0,10,0.1")] public float chargedAttackDelaySeconds = 1.5f;

    // The party wakes to the fairy talking to them, with no HUD until she is done.
    public override void OnNewGame(WorldScriptApi api)
    {
        api.HideHud();
        api.After(introConversationDelaySeconds, a =>
        {
            if (!a.StartConversation(IntroFairy, b => b.ShowHud()))
            {
                a.ShowHud();
            }
        });
    }

    public override void OnTriggerEntered(WorldScriptApi api, string trigger, TriggerActor who)
    {
        switch (trigger)
        {
            case BodyTrigger:
                AppearAndSay(api, BearBody, trigger, SayGuts);
                break;
            case ClimbTrigger:
                AppearAndSay(api, ClimbSpot, trigger, SayClimb);
                break;
            case MeleeTrigger:
                AppearAndSay(api, TutGoblin, trigger, SayMelee);
                break;
            case SneakTrigger:
                AppearAndSay(api, SneakSpot, trigger, SaySneak);
                break;
            case RangedTrigger:
                AppearAndSay(api, RangedSpot, trigger, SayRanged);
                break;
            case FollowTrigger:
                AppearAndSay(api, ThisWay1, trigger, SayThisWay);
                break;
            case ThisWay2Trigger:
                api.Disable(FollowTrigger);
                AppearAndSay(api, ThisWay2, trigger, SayThisWay2);
                break;
            case ThisWay3Trigger:
                AppearAndSay(api, ThisWay3, trigger, SaySmell);
                break;
            case TalkTrigger:
                api.Disable(ThisWay2Trigger, ThisWay3Trigger);
                AppearAndSay(api, ThisWay4, trigger, SayGrossMan);
                break;
            case LookTrigger:
                AppearAndSay(api, LanternChest, trigger, SayLook);
                break;
            case SpadeTrigger:
                AppearAndSay(api, DeadFriend, trigger, SayTasty);
                break;
            case BridgeTrigger:
                api.Reappear(IntroFairy, BridgeSpot, a => a.Say(IntroFairy, SayBridge));
                break;
            case Bridge2Trigger:
                AppearAndTalk(api, Bridge2Spot, trigger, TalkBridge2);
                break;
            case Bridge3Trigger:
                api.Disable(BridgeTrigger, Bridge2Trigger);
                AppearAndTalk(api, Bridge3Spot, trigger, TalkBridge3);
                break;
            case Bridge4Trigger:
                AppearAndTalk(api, Bridge4Spot, trigger, TalkBridge4);
                break;
            case Bridge5Trigger:
                if (api.GetInt(ChargedAttackStage) == ChargedNotYet)
                {
                    api.SetInt(ChargedAttackStage, ChargedArmed);
                }
                AppearAndTalk(api, Bridge5Spot, trigger, TalkBridge5);
                break;
        }
    }

    // Leaving any box sends her away (after leaveGraceSeconds) until the next.
    public override void OnTriggerExited(WorldScriptApi api, string trigger, TriggerActor who)
    {
        switch (trigger)
        {
            case BodyTrigger:
            case ClimbTrigger:
            case MeleeTrigger:
            case SneakTrigger:
            case RangedTrigger:
            case FollowTrigger:
            case ThisWay2Trigger:
            case ThisWay3Trigger:
            case TalkTrigger:
            case LookTrigger:
            case SpadeTrigger:
            case BridgeTrigger:
                api.VanishAfter(IntroFairy, leaveGraceSeconds);
                break;
        }
    }

    // Searching the bear's body ends its lesson: she vanishes and its box goes
    // off. Searching the friend's body ends the tutorial: she goes for good and
    // every box still live goes off.
    public override void OnInteracted(WorldScriptApi api, string name)
    {
        if (name == BearCorpse && !api.GetBool(GutsDone))
        {
            api.SetBool(GutsDone, true);
            api.Disable(BodyTrigger);
            api.Vanish(IntroFairy);
        }
        else if (name == DeadFriend && !api.GetBool(DeadFriendFound))
        {
            api.SetBool(DeadFriendFound, true);
            api.Disable(TalkTrigger, LookTrigger, SpadeTrigger);
            api.Vanish(IntroFairy);
        }
    }

    // Past the bridge, the first weapon picked up with a charged attack queues
    // her lesson on it; it plays once the player is out of combat.
    public override void OnItemPickedUp(WorldScriptApi api, ItemData item)
    {
        if (api.GetInt(ChargedAttackStage) != ChargedArmed
            || item is not WeaponData weapon
            || weapon.actionProfile == null
            || !weapon.actionProfile.HasChargedTier())
        {
            return;
        }
        api.SetInt(ChargedAttackStage, ChargedPending);
        TeachChargedAttackWhenCalm(api);
    }

    public override void OnCombatEnded(WorldScriptApi api)
    {
        TeachChargedAttackWhenCalm(api);
    }

    // A lesson still pending when the game was saved (picked up mid-fight, then
    // a death wake) is given once play resumes.
    public override void OnLoaded(WorldScriptApi api)
    {
        TeachChargedAttackWhenCalm(api);
    }

    // If the lesson is pending and the player is not fighting, she appears over
    // them after a beat and opens it — checked again then, since a fight may
    // have started meanwhile (its end comes back here).
    private void TeachChargedAttackWhenCalm(WorldScriptApi api)
    {
        if (api.GetInt(ChargedAttackStage) != ChargedPending || api.IsInCombat())
        {
            return;
        }
        api.After(chargedAttackDelaySeconds, a =>
        {
            if (a.GetInt(ChargedAttackStage) != ChargedPending || a.IsInCombat())
            {
                return;
            }
            if (a.StartConversationAtPlayer(IntroFairy, TalkChargedAttack, b => b.Vanish(IntroFairy)))
            {
                a.SetInt(ChargedAttackStage, ChargedDone);
            }
        });
    }

    // Handing over a relic closes the trade and opens his reply. Only a hand-over
    // that holds a relic answers, so `reward` plays once, on the last one.
    public override void OnItemsGiven(WorldScriptApi api, string mob, System.Collections.Generic.IReadOnlyList<ItemData> items)
    {
        if (mob != SouthforkLeader || !System.Linq.Enumerable.Any(items, item => System.Array.IndexOf(southforkRelics, item) >= 0))
        {
            return;
        }
        bool all = true;
        foreach (ItemData relic in southforkRelics)
        {
            all &= api.HasReceived(SouthforkLeader, relic);
        }
        api.OpenConversation(SouthforkLeader, all ? TalkRelicReward : TalkRelicProgress);
    }

    // A conversation the player is stopped for: controls go at once, she
    // reappears at `at` and opens `key`, and the box goes off once it is done.
    private static void AppearAndTalk(WorldScriptApi api, string at, string trigger, string key)
    {
        api.StartConversationAt(IntroFairy, at, key, a => a.Disable(trigger));
    }

    // She vanishes (if she is showing) and reappears at `at`, staying there; she
    // speaks `line` (if any) only once she has arrived and the player is still
    // in the box.
    private static void AppearAndSay(WorldScriptApi api, string at, string trigger, string line)
    {
        api.Reappear(IntroFairy, at, a =>
        {
            if (line != null && a.IsTriggerOccupied(trigger))
            {
                a.Say(IntroFairy, line);
            }
        });
    }
}
