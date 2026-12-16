using Godot;
using Godot.Collections;

// A world's authored SCRIPTED content — the quests, and later the scripted
// events / cutscenes / scenario wiring specific to this world. Referenced from
// WorldGenData (per-world) and threaded onto WorldState.ScriptData at load, so
// the sim quest driver (Sim.Quests) reads it at runtime.
//
// Deliberately separate from SimData: SimData holds generic physics + content
// expected to be consistent across most sessions, whereas this varies per
// authored world/scenario. Null on a world with no scripted content.
//
// A world whose script needs LOGIC subclasses this (one [GlobalClass] per
// world, e.g. TestWorldScript) and its .tres names the subclass, so which code
// runs is still chosen by data. Sim calls the hooks below; a script never
// subscribes to anything itself, so nothing outlives a run.
//
// A script holds NO state of its own — it is a shared resource, and nothing on
// it is saved. Whatever it must remember ("the gate has been opened") lives in a
// script variable, which saves with the game. Everything it may touch goes
// through WorldScriptApi, never Sim directly.
[GlobalClass]
public partial class WorldScriptData : Resource
{
    // A New Game's play begins: the party is in the world and the intro story,
    // if any, has been read. Never on a load, so it runs once per run.
    public virtual void OnNewGame(WorldScriptApi api) { }

    // A saved game's play begins: the party has woken at home and the world
    // is streaming in around them. Never on a New Game. Runtime-only script
    // state (a standing line, a move in progress) is gone; put back what the
    // saved script variables say should be showing. A mob near the party may
    // not be resident yet — wrap a call that needs one in api.After.
    public virtual void OnLoaded(WorldScriptApi api) { }

    // The in-world clock crossed a sunrise — in play, a nap, or a sleep.
    public virtual void OnDawn(WorldScriptApi api) { }

    // The party rested: a camp sleep, pray-home, or the death wake. Fires after
    // that sleep's own OnDawn.
    public virtual void OnRest(WorldScriptApi api) { }

    // The in-world clock passed an hour — once, however many a sleep skipped. For
    // something due a while after another: keep the WorldScriptApi.WorldMinutes it
    // is due at in a script variable and compare here.
    public virtual void OnHour(WorldScriptApi api) { }

    // The day->night edge.
    public virtual void OnNightfall(WorldScriptApi api) { }

    // A script variable changed value — from a conversation, a quest, or this
    // script. Not fired when a save restores the bank.
    public virtual void OnVariableChanged(WorldScriptApi api, StringName id) { }

    public virtual void OnMobKilled(WorldScriptApi api, SpeciesData species, bool damagedByPlayer) { }

    // A NAMED trigger (a painter trigger box) became occupied / empty by the
    // actors it admits. `trigger` is the placement's name; an unnamed trigger
    // never reaches the script.
    public virtual void OnTriggerEntered(WorldScriptApi api, string trigger, TriggerActor who) { }

    public virtual void OnTriggerExited(WorldScriptApi api, string trigger, TriggerActor who) { }

    // The player finished an interaction (opened, searched, talked to...) with
    // an entity an author NAMED in the painter. `name` is that placement name.
    public virtual void OnInteracted(WorldScriptApi api, string name) { }

    // A NAMED mob accepted items from the player in the trade / gift screen
    // (each kind once). The screen is still open; WorldScriptApi.OpenConversation
    // closes it.
    public virtual void OnItemsGiven(WorldScriptApi api, string mob, System.Collections.Generic.IReadOnlyList<ItemData> items) { }

    // What the controlled player carries may have changed, however it did — a
    // pickup, a trade, a craft, control passing to another member. At most once a
    // tick, and also for changes that move nothing (a hotbar selection): ask
    // WorldScriptApi.IsCarrying what is held now.
    public virtual void OnInventoryChanged(WorldScriptApi api) { }

    // The player became free (WorldScriptApi.IsPlayerFree): a fight, a
    // conversation or a screen that had them is over. The moment to retry
    // something that had to wait.
    public virtual void OnPlayerFree(WorldScriptApi api) { }

    // The player's combat ended (CombatTracker) — won, or got away.
    public virtual void OnCombatEnded(WorldScriptApi api) { }

    // A Bool script variable that holds every region banner until it is true —
    // an intro that must finish before the world names itself. Regions are
    // still discovered meanwhile; only the announcement waits. Unset = never held.
    [Export] public StringName regionBannersAfterVariable;

    // Quest added at nightfall (Sim.OnNightfall) and cleared by the party
    // resting — "Return to Camp". A ReturnToCampQuestData. Null disables it.
    [Export] public QuestData returnToCampQuest;

    // Quests seeded into the log at the start of a fresh game (e.g. the Kunkun
    // hunt, the Vyeshal language quest). A save-load repopulates the log from
    // disk instead. Each is a QuestData subclass.
    [Export] public Array<QuestData> startingQuests = new();
}
