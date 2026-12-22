using Godot;

// Anything the player drinks from: a healing or mana fountain, a well, a
// cauldron. What a drink DOES is the placement's list of ItemEffects (see
// FountainSpawnEntry); this node owns only when it can be used and what "ready"
// looks like.
//
// Ready = enabled (not switched off by Sim.SetEntityDisabled) AND off cooldown
// (a RegrowAtClock deadline, so it survives streaming and save/load). The scene's
// ReadyLook draws it; a fountain that never runs dry needs none. Both halves are
// event-driven: the sim's deadline sweep and SyncDisabled, never a per-frame poll.
[GlobalClass]
public partial class Fountain : Node3D, IInteractive, IWorldEntity, IDiscoverableHost, IShowsDisabled
{
    [Export] private Godot.Collections.Array<InteractiveAction> _actions = new();
    [Export] private Discoverable _discoverable;
    public Discoverable Discoverable => _discoverable;
    [Export] private Node3D _hudNode;
    // Optional.
    [Export] private ReadyLook _readyLook;

    private FountainSimState _simState;
    private Sim _world;

    public Vector3 hudPosition => _hudNode != null ? _hudNode.GlobalPosition : GlobalPosition;

    public void OnSpawned(Sim sim) { }

    public override void _ExitTree()
    {
        if (_world == null)
        {
            return;
        }
        _world.OnDeadlinesSwept -= HandleDeadlinesSwept;
    }

    // IInteractive.CanUse checks it too; read here as well because it decides
    // the ready LOOK, not just the use.
    private bool IsEnabled()
    {
        return _simState == null || !_simState.Disabled;
    }

    private bool IsOffCooldown()
    {
        return _simState == null || _simState.IsRegrown(Sim.Current?.WorldClockDays ?? 0.0);
    }

    private void HandleDeadlinesSwept()
    {
        _readyLook?.SetReady(CanInteract());
    }

    public void SyncDisabled()
    {
        _readyLook?.SetReady(CanInteract());
    }

    public bool CanInteract()
    {
        return IsEnabled() && IsOffCooldown();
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
        if (!CanInteract())
        {
            return;
        }
        Player player = GameClient.Current?.Player;
        if (player == null)
        {
            return;
        }
        var context = new ActionContext { verb = EActionVerb.Use, target = player, worldPosition = GlobalPosition };
        foreach (ItemEffect effect in _simState.Effects)
        {
            effect?.Apply(player, context);
        }
        if (_simState.CooldownDays > 0)
        {
            _simState.StartRegrow(Sim.Current?.WorldClockDays ?? 0.0, _simState.CooldownDays);
            _readyLook?.SetReady(false);
        }
    }

    public static Fountain Create(Sim sim, FountainSimState data)
    {
        var instance = data.Scene.Instantiate<Fountain>();
        data.SeatTransform(instance);
        instance._simState = data;
        instance._world = sim;
        sim.AddChild(instance);
        instance._readyLook?.Initialize(sim, data.WorldPosition, instance.CanInteract());
        sim.OnDeadlinesSwept += instance.HandleDeadlinesSwept;
        return instance;
    }
}
