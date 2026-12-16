using Godot;

// A forge pit. The first use lights its fire, which never goes out. Lit, using
// it opens the CraftingScreen: queue learned recipes
// (SimData.recipes) and repairs, delivered to the party stash, and salvage into the
// player's inventory. The queue lives on the sim state and runs on the in-world clock
// while the station is out of reach; the node only shows it.
[GlobalClass]
public partial class CraftingStation : Node3D, IInteractive, IWorldEntity
{
    // Shown while unlit — Light.
    [Export] private Godot.Collections.Array<InteractiveAction> _unlitActions = new();
    // Shown while lit — Craft.
    [Export] private Godot.Collections.Array<InteractiveAction> _litActions = new();
    [Export] private StationFire _fire;
    [Export] private Node3D _hudNode;
    // Over the station while it works: the job in progress and how far along, or
    // that the stash is full. Hidden with the queue empty.
    [Export] private Label3D _statusLabel;

    private Sim _sim;
    private CraftingStationSimState _simState;
    // What the label shows now, so it is rebuilt only when that changes.
    private CraftJob _shownJob;
    private int _shownPercent = -1;
    private bool _shownBlocked;

    public Vector3 hudPosition => _hudNode != null ? _hudNode.GlobalPosition : GlobalPosition;
    public CraftingStationSimState SimState => _simState;
    private bool IsLit => _simState != null && _simState.Lit;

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
        Godot.Collections.Array<InteractiveAction> active = IsLit ? _litActions : _unlitActions;
        return active != null && active.Count > 0 ? active : null;
    }

    public void Complete(InteractiveAction action)
    {
        switch (action?.verb)
        {
            case EActionVerb.Light:
                Light();
                break;
            case EActionVerb.Craft:
                GameClient.Current?.OpenCraftingScreen(this);
                break;
        }
    }

    private void Light()
    {
        if (_simState == null || _simState.Lit)
        {
            return;
        }
        _simState.Lit = true;
        _fire?.Ignite();
    }

    public override void _Process(double delta)
    {
        if (_statusLabel == null)
        {
            return;
        }
        CraftQueue queue = _simState?.Queue;
        CraftJob head = queue != null && !queue.IsEmpty && _sim?.WorldState != null ? queue.Jobs[0] : null;
        bool blocked = head != null && queue.HeadBlocked;
        int percent = head != null ? Mathf.FloorToInt(queue.HeadProgress(_sim.WorldClockDays) * 100f) : -1;
        if (head == _shownJob && percent == _shownPercent && blocked == _shownBlocked)
        {
            return;
        }
        _shownJob = head;
        _shownPercent = percent;
        _shownBlocked = blocked;
        _statusLabel.Visible = head != null;
        if (head == null)
        {
            return;
        }
        if (blocked)
        {
            _statusLabel.Text = Loc.Get(Loc.Keys.craft_queue_blocked);
            return;
        }
        ItemState shown = head.Preview();
        string name = _sim.WorldState.SimState?.GetItemDisplayName(shown) ?? shown.data.displayName.ToString();
        _statusLabel.Text = Loc.Format(Loc.Keys.craft_queue_progress, name, percent);
    }

    public static CraftingStation Create(Sim sim, CraftingStationSimState data)
    {
        var instance = data.Scene.Instantiate<CraftingStation>();
        instance._sim = sim;
        instance._simState = data;
        data.SeatTransform(instance);
        sim.AddChild(instance);
        instance._fire?.Initialize(sim, data.WorldPosition, data.Lit);
        return instance;
    }
}
