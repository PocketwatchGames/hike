using Godot;

// Antica's scripted events: the intro fairy's tutorial.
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

    // How long the party lies there before the fairy speaks.
    [Export(PropertyHint.Range, "0,10,0.1")] public float introConversationDelaySeconds = 1.5f;
    // How long she lingers after the player steps out of a box before she
    // vanishes. Stepping back in, or into another box, cancels it.
    [Export(PropertyHint.Range, "0,5,0.1")] public float leaveGraceSeconds = 1f;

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
