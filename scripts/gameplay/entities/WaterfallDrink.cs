using System.Collections.Generic;
using Godot;

// The drinkable plunge pool at the foot of a cascade. A child of Waterfall
// rather than the Waterfall itself because an interactive is ranged, light-gated
// and prompted from its own origin, and a Waterfall's origin is up on the lip —
// the chunk it files into. Authored in the waterfall scene; the box is fitted
// to the landing line at spawn. What drinking does (actions, effects) is
// WaterfallData's, the same for every fall.
//
// Unlimited and stateless: no cooldown, nothing saved.
[GlobalClass]
public partial class WaterfallDrink : Node3D, IInteractive
{
    // The InteractiveBox's shape. Its BoxShape3D must be resource_local_to_scene,
    // since every fall resizes its own.
    [Export] private CollisionShape3D _shape;

    // How far past the landing line, horizontally, the player can stand and still
    // drink — the bank is usually a few metres from where the jet lands.
    [Export(PropertyHint.Range, "0,8,0.25")] private float _reach = 3f;

    // The box's extent below and above the lower pool's surface, in metres.
    [Export(PropertyHint.Range, "0,8,0.25")] private float _boxBelow = 2f;
    [Export(PropertyHint.Range, "0,8,0.25")] private float _boxAbove = 2.5f;

    // Where the interact prompt floats, above the middle of the landing.
    [Export(PropertyHint.Range, "0,6,0.1")] private float _promptHeight = 1.5f;

    private WaterfallData _style;

    public Vector3 hudPosition => GlobalPosition + Vector3.Up * _promptHeight;

    // Centres the node on `landing` (the landing line in the fall's local space)
    // and sizes the box over it. False when the style authors no drink, which
    // leaves the fall undrinkable.
    public bool Fit(WaterfallData style, List<Vector3> landing)
    {
        if (style.drinkActions == null || style.drinkActions.Count == 0
            || style.drinkEffects == null || style.drinkEffects.Length == 0
            || landing.Count == 0 || _shape?.Shape is not BoxShape3D box)
        {
            return false;
        }
        _style = style;

        Vector3 min = landing[0];
        Vector3 max = landing[0];
        foreach (Vector3 p in landing)
        {
            min = min.Min(p);
            max = max.Max(p);
        }
        Position = (min + max) * 0.5f;

        float reach = Mathf.Max(_reach, 0f);
        box.Size = new Vector3(max.X - min.X + reach * 2f, _boxBelow + _boxAbove, max.Z - min.Z + reach * 2f);
        _shape.Position = new Vector3(0f, (_boxAbove - _boxBelow) * 0.5f, 0f);
        return true;
    }

    public bool CanInteract() => true;

    public bool CanActorInteract(Player player) => true;

    public Godot.Collections.Array<InteractiveAction> GetActions(Player player)
    {
        return _style.drinkActions;
    }

    public void Complete(InteractiveAction action)
    {
        Player player = GameClient.Current?.Player;
        if (player == null)
        {
            return;
        }
        var context = new ActionContext { verb = EActionVerb.Use, target = player, worldPosition = GlobalPosition };
        foreach (ItemEffect effect in _style.drinkEffects)
        {
            effect?.Apply(player, context);
        }
    }
}
