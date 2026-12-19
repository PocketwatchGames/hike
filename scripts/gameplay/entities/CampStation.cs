using Godot;

// One object of a camp: a campfire, a cookpot, a crafting station, an anvil, a
// stash. Using it opens the camp screen on its own tab (CampStationSimState.Service),
// from which every other station of its campsite is a bumper press away: the stash
// and job queue are the campsite's, not its own. Once lit it never goes out. Nobody
// sleeps here; that is a Bed's.
[GlobalClass]
public partial class CampStation : Node3D, IInteractive, IWorldEntity, IMobWard
{
    // Shown while unlit — Light.
    [Export] private Godot.Collections.Array<InteractiveAction> _unlitActions = new();
    // Shown once ready: Camp for a station that makes camp, else its own service's.
    [Export] private Godot.Collections.Array<InteractiveAction> _litActions = new();
    // Wired exactly where the spawn entry says `hasFire`.
    [Export] private StationFire _fire;
    // Using it settles the whole party around it (GameClient.EnterCampWithFade),
    // lighting it included, rather than only opening the screen.
    [Export] private bool _makesCamp;
    [Export] private Node3D _hudNode;

    private Sim _sim;
    private CampStationSimState _simState;

    public Vector3 hudPosition => _hudNode != null ? _hudNode.GlobalPosition : GlobalPosition;
    public CampStationSimState SimState => _simState;
    public Sim Sim => _sim;

    // Independent of lit state on purpose: the ward exists so the player can LIGHT
    // a fire while mobs that fear it stand around (the safety zone then drives
    // them off).
    public bool WardsOff(Mob mob) => _makesCamp && mob?.mobData?.fearsCampfire == true;

    public void OnSpawned(Sim sim) { }

    public bool CanInteract()
    {
        return CurrentActions()?.Count > 0;
    }

    public bool CanActorInteract(Player player)
    {
        return CanInteract();
    }

    public Godot.Collections.Array<InteractiveAction> GetActions(Player player)
    {
        return CanInteract() ? CurrentActions() : null;
    }

    private Godot.Collections.Array<InteractiveAction> CurrentActions()
    {
        if (_simState is not { Ready: true })
        {
            return _unlitActions;
        }
        // A campfire whose camp offers nothing is light and warmth, with no prompt.
        return _makesCamp && _simState.Campsite?.OffersAnything() != true ? null : _litActions;
    }

    public void Complete(InteractiveAction action)
    {
        switch (action?.verb)
        {
            case EActionVerb.Light:
                if (_makesCamp && GameClient.Current != null && _simState.Campsite?.OffersAnything() == true)
                {
                    GameClient.Current.EnterCampWithFade(this);
                }
                else
                {
                    Light();
                }
                break;
            case EActionVerb.Camp:
                GameClient.Current?.EnterCampWithFade(this);
                break;
            default:
                GameClient.Current?.OpenStationScreen(this);
                break;
        }
    }

    public void Light()
    {
        if (_simState == null || _simState.Lit)
        {
            return;
        }
        _simState.Lit = true;
        Sim.Current?.WorldState?.SimState?.RegisterLitStation(_simState.WorldPosition);
        _fire?.Ignite();
    }

    public static CampStation Create(Sim sim, CampStationSimState data)
    {
        var instance = data.Scene.Instantiate<CampStation>();
        instance._sim = sim;
        instance._simState = data;
        data.SeatTransform(instance);
        sim.AddChild(instance);
        instance._fire?.Initialize(sim, data.WorldPosition, data.Lit);
        sim.onCampStationSpawned?.Invoke(instance);
        return instance;
    }
}
