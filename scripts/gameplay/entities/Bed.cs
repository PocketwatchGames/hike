using Godot;

// Anything slept in — a bed, a tent; the only places the party sleeps. Using it
// opens the SleepScreen (until sunrise, until rested, or an hour), and any sleep
// makes this spot the party's home (SimState.Home). Whether a sleep is a rest is
// Sim.Sleep's call — it is one exactly when it reaches the sunrise.
[GlobalClass]
public partial class Bed : Node3D, IInteractive, IWorldEntity
{
    [Export] private Godot.Collections.Array<InteractiveAction> _actions = new();
    [Export] private Node3D _hudNode;
    // Fraction of max health restored per in-world hour slept, before sleep quality.
    [Export(PropertyHint.Range, "0,1,0.01")] private float _healFractionPerHour = 0.2f;

    private BedSimState _simState;

    public Vector3 hudPosition => _hudNode != null ? _hudNode.GlobalPosition : GlobalPosition;

    public void OnSpawned(Sim sim) { }

    public bool CanInteract()
    {
        return true;
    }

    public bool CanActorInteract(Player player)
    {
        return CanInteract();
    }

    public Godot.Collections.Array<InteractiveAction> GetActions(Player player)
    {
        return _actions != null && _actions.Count > 0 ? _actions : null;
    }

    public void Complete(InteractiveAction action)
    {
        GameClient.Current?.OpenSleepScreen(GlobalPosition,
            new SleepComfort(_healFractionPerHour, _simState?.Campsite?.HasWater == true));
    }

    public static Bed Create(Sim sim, BedSimState data)
    {
        var instance = data.Scene.Instantiate<Bed>();
        instance._simState = data;
        data.SeatTransform(instance);
        sim.AddChild(instance);
        return instance;
    }
}
