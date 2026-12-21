using Godot;

// Repairs one piece of the player's worn or broken gear to full, free and at
// once, then goes inert until its cooldown's sunrise. Using it opens the
// MendScreen; only a repair spends the stone, so backing out leaves it ready.
//
// Ready = enabled (not switched off by Sim.SetEntityDisabled) AND off cooldown,
// both event-driven like Fountain.
[GlobalClass]
public partial class MendStone : Node3D, IInteractive, IWorldEntity, IDiscoverableHost, IShowsDisabled
{
    [Export] private Godot.Collections.Array<InteractiveAction> _actions = new();
    [Export] private Discoverable _discoverable;
    public Discoverable Discoverable => _discoverable;
    [Export] private Node3D _hudNode;
    [Export] private ReadyLook _readyLook;

    private MendStoneSimState _simState;
    private Sim _world;

    public Vector3 hudPosition => _hudNode != null ? _hudNode.GlobalPosition : GlobalPosition;

    public void OnSpawned(Sim sim) { }

    public override void _ExitTree()
    {
        if (_world != null)
        {
            _world.OnDeadlinesSwept -= SyncLook;
        }
    }

    private void SyncLook() => _readyLook?.SetReady(CanInteract());

    public void SyncDisabled() => SyncLook();

    public bool CanInteract()
    {
        return _simState == null
            || (!_simState.Disabled && _simState.IsRegrown(Sim.Current?.WorldClockDays ?? 0.0));
    }

    public bool CanActorInteract(Player player)
    {
        return CanInteract() && (_discoverable == null || _discoverable.IsDiscovered);
    }

    public Godot.Collections.Array<InteractiveAction> GetActions(Player player)
    {
        if (!CanActorInteract(player))
        {
            return null;
        }
        return _actions != null && _actions.Count > 0 ? _actions : null;
    }

    public void Complete(InteractiveAction action)
    {
        if (CanInteract())
        {
            GameClient.Current?.OpenMendScreen(Mend);
        }
    }

    // The player picked `gear` on the screen.
    private void Mend(GearState gear)
    {
        if (!CanInteract() || !gear.IsRepairable)
        {
            return;
        }
        gear.Repair();
        GameClient.Current?.Player?.Inventory?.NotifyChanged();
        if (_simState != null && _simState.CooldownDays > 0)
        {
            _simState.StartRegrow(Sim.Current?.WorldClockDays ?? 0.0, _simState.CooldownDays);
            SyncLook();
        }
        string name = _world?.WorldState?.SimState?.GetItemDisplayName(gear) ?? gear.data.displayName.ToString();
        GameClient.Current?.Announce(new Announcement
        {
            type = EAnnouncementType.Notice,
            title = Loc.Format(Loc.Keys.item_repaired, name),
            icon = gear.data.inventorySprite,
        });
    }

    public static MendStone Create(Sim sim, MendStoneSimState data)
    {
        var instance = data.Scene.Instantiate<MendStone>();
        data.SeatTransform(instance);
        instance._simState = data;
        instance._world = sim;
        sim.AddChild(instance);
        instance._readyLook?.Initialize(sim, data.WorldPosition, instance.CanInteract());
        sim.OnDeadlinesSwept += instance.SyncLook;
        return instance;
    }
}
