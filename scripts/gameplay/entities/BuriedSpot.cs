using Godot;

// Runtime node for a buried-item spot. Renders the optional surface hint (or
// dirt mound once dug) under a model anchor. Digging sprays the buried item out,
// spawns any buried entity through the normal spawn path (reused verbatim), fires
// the style's dig effect, and swaps the visual to the dirt mound.
//
// Deliberately NOT an IInteractive: there is no prompt, because a no-hint
// treasure spot must stay invisible. The belted shovel's Dig event finds spots
// by proximity (Sim.TryDig), with or without the map in hand.
[GlobalClass]
public partial class BuriedSpot : Node3D, IWorldEntity
{
    // Where the hint / dirt-mound visual is instanced. Authored on
    // buried_spot.tscn so the spot's transform owns any ground offset.
    [Export] private Node3D _modelAnchor;

    private BuriedSpotSimState _state;
    private Sim _world;
    private Node _visual;

    public BuriedSpotStyleData Style => _state?.Style;
    public bool Excavated => _state != null && _state.Excavated;

    public void OnSpawned(Sim sim) { }

    public static BuriedSpot Create(Sim sim, BuriedSpotSimState state)
    {
        var instance = state.Scene.Instantiate<BuriedSpot>();
        state.SeatTransform(instance);
        instance._state = state;
        instance._world = sim;
        sim.AddChild(instance);
        instance.UpdateVisual();
        return instance;
    }

    private void UpdateVisual()
    {
        if (_modelAnchor == null)
        {
            return;
        }
        if (_visual != null)
        {
            _visual.QueueFree();
            _visual = null;
        }
        PackedScene scene = _state.Excavated ? Style.dirtPileScene : Style.surfaceHintScene;
        if (scene != null)
        {
            _visual = scene.Instantiate();
            _modelAnchor.AddChild(_visual);
        }
    }

    // Excavate this spot. Returns false if already dug. `digger` is alerted /
    // emerged if the payload is (or reveals) a mob.
    public bool Dig(Player digger)
    {
        if (_state == null || _state.Excavated)
        {
            return false;
        }

        // Roll + spawn the payload at this spot, materialized into the live
        // scene immediately (the player is standing here). SpawnEntryImmediate
        // forwards `digger` so a dug-up mob emerges and aggros.
        if (_state.Payload != null)
        {
            _world.SpawnEntryImmediate(_state.Payload, GlobalPosition, digger);
        }

        // Pop the buried item out of the hole exactly like a chest ejects contents.
        // The states BECOME the ejected piles, so the spot lets go of them.
        _world.EjectLoot(_state.Contents, GlobalPosition + Vector3.Up);
        _state.Contents.Clear();

        if (Style.digEffect != null)
        {
            Fx.Create(Style.digEffect, GetParent(), GlobalPosition);
        }

        _state.Excavated = true;
        UpdateVisual();
        // A scattered spot is buried again elsewhere in its chunk; a placed one
        // stays dug.
        _world.TakeForageSlot(_state);

        // A treasure spot: drop its registry anchor and any map pointing here, so
        // the map self-destructs once its treasure is unearthed (dug with or
        // without a map in hand).
        if (!string.IsNullOrEmpty(_state.TreasureName))
        {
            _world.WorldState?.TreasureSpots.Remove(_state.TreasureName);
        }
        _world.WorldState?.SimState?.RemoveTreasureMapAt(GlobalPosition);
        return true;
    }
}
