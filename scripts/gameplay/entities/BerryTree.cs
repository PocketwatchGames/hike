using System;
using Godot;

[GlobalClass]
public partial class BerryTree : Node3D, IInteractive, IWorldEntity, IBreakableEntity
{
    [Export] private Node3D _berries;
    // Struck-to-destroy is the component's job (hurtbox, effect, removal); the
    // bush only supplies what falls out of it, since the berry count is
    // per-instance sim state rather than something the scene can author.
    [Export] private Destructible _destructible;
    [Export] private Node3D _hudNode;
    [Export] private Godot.Collections.Array<InteractiveAction> _actions = new();
    // Item spawned for each berry. Tied to the tree species (apple tree →
    // apples, blackberry bush → blackberries) so it lives on the .tscn rather
    // than the per-instance sim state.
    [Export] private ItemData _berryItem;
    // In-world days a picked bush takes to bear fruit again. Species-tied, so it
    // lives on the scene alongside _berryItem.
    [Export(PropertyHint.Range, "1,60,1,or_greater")] private int _regrowDays = 3;
    // Played when a smash knocks fruit loose, after the Destructible's rustle,
    // in place of the generic loot-spawn chime.
    [Export] private PackedScene _smashPluckEffect;
    [Export(PropertyHint.Range, "0,1,0.01")] private float _smashPluckDelaySeconds = 0.15f;
    public Vector3 hudPosition => _hudNode.GlobalPosition;
    public Destructible Destructible => _destructible;

    private BerryTreeSimState _interactiveState;
    private Sim _world;

    // Bare until the in-world clock reaches the regrow deadline; ripe once reached.
    // A smashed bush is a stump: never ripe, and its fruit branch is gone.
    private bool IsRipe => !IsBroken && (_interactiveState == null
        || _interactiveState.IsRegrown(_world?.WorldClockDays ?? 0.0));

    private bool IsBroken => _interactiveState?.Break.Broken == true;

    public override void _Ready()
    {
        if (_destructible != null)
        {
            _destructible.Destroyed += OnDestroyed;
        }
    }

    public override void _ExitTree()
    {
        if (_world != null)
        {
            _world.OnDeadlinesSwept -= HandleDeadlinesSwept;
        }
    }

    // Re-show the fruit once the clock passes the regrow deadline.
    private void HandleDeadlinesSwept()
    {
        ApplyRipeState(IsRipe);
    }

    // Smashed rather than picked: whatever fruit is on the bush comes off as it
    // goes. A bare bush still breaks, it just yields nothing — the payload is
    // gated on ripeness, the destruction isn't.
    private void OnDestroyed()
    {
        if (IsRipe)
        {
            EjectBerries(announce: false);
            PlaySmashPluck();
        }
    }

    // Presentational, so a wall-clock timer. Parented to the Sim rather than
    // the bush so it survives the bush leaving the tree.
    private void PlaySmashPluck()
    {
        if (_smashPluckEffect == null || _world == null)
        {
            return;
        }
        Sim sim = _world;
        PackedScene effect = _smashPluckEffect;
        Vector3 local = sim.ToLocal(GlobalPosition + Vector3.Up);
        sim.GetTree().CreateTimer(_smashPluckDelaySeconds).Timeout += () =>
        {
            if (GodotObject.IsInstanceValid(sim))
            {
                Fx.Create(effect, sim, local);
            }
        };
    }

    public void OnSpawned(Sim sim) { }

    public bool CanInteract()
    {
        return IsRipe;
    }

    public bool CanActorInteract(Player player)
    {
        return CanInteract();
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
        Pick();
    }

    private void Pick()
    {
        if (!IsRipe || _interactiveState == null || _world == null)
        {
            return;
        }
        _interactiveState.RegrowAtClock = _world.ForageRegrowAt(_interactiveState.WorldPosition, _regrowDays);
        ApplyRipeState(false);
        // The pick action's rustle fx is the cue; a chime per berry would bury it.
        EjectBerries(announce: false);
    }

    // Pop this bush's fruit onto the ground. Shared by picking (which leaves the
    // bush standing to regrow) and by being smashed (which doesn't).
    private void EjectBerries(bool announce = true)
    {
        if (_interactiveState == null || _world == null)
        {
            return;
        }
        _world.EjectLoot(_berryItem, _interactiveState.BerryCount, GlobalPosition + Vector3.Up, announce);
    }

    // Show/hide the fruit. The hurtbox is NOT gated on ripeness — a picked bush
    // is still a bush you can cut down, it just has nothing left to drop.
    private void ApplyRipeState(bool ripe)
    {
        if (_berries != null && !IsBroken)
        {
            _berries.Visible = ripe;
        }
    }

    public static BerryTree Create(Sim sim, BerryTreeSimState data)
    {
        var instance = data.Scene.Instantiate<BerryTree>();
        data.SeatTransform(instance);
        instance._interactiveState = data;
        instance._world = sim;
        sim.AddChild(instance);

        instance.ApplyRipeState(instance.IsRipe);
        sim.OnDeadlinesSwept += instance.HandleDeadlinesSwept;

        return instance;
    }
}
