using System.Collections.Generic;
using Godot;

// The drinkable plunge pool at the foot of a cascade. A child of Waterfall
// rather than the Waterfall itself because an interactive is ranged, light-gated
// and prompted from its own origin, and a Waterfall's origin is up on the lip —
// the chunk it files into. Built in code like the rest of the fall; the drink
// (actions, effects, reach) is WaterfallData's, the same for every fall.
//
// Unlimited and stateless: no cooldown, nothing saved.
[GlobalClass]
public partial class WaterfallDrink : Node3D, IInteractive
{
    private WaterfallData _style;
    private Vector3 _hudOffset;

    public Vector3 hudPosition => GlobalPosition + _hudOffset;

    // Null when the style authors no drink, which leaves the fall undrinkable.
    // `landing` is the landing line in the fall's local space; the node sits at
    // its centre and the box covers it, widened by drinkReach so
    // it reaches a player on the bank.
    public static WaterfallDrink Create(WaterfallData style, List<Vector3> landing)
    {
        if (style.drinkActions == null || style.drinkActions.Count == 0
            || style.drinkEffects == null || style.drinkEffects.Length == 0
            || landing.Count == 0)
        {
            return null;
        }

        Vector3 min = landing[0];
        Vector3 max = landing[0];
        foreach (Vector3 p in landing)
        {
            min = min.Min(p);
            max = max.Max(p);
        }
        Vector3 centre = (min + max) * 0.5f;

        var drink = new WaterfallDrink();
        drink.Name = "Drink";
        drink._style = style;
        drink._hudOffset = Vector3.Up * style.drinkPromptHeight;
        drink.Position = centre;

        var box = new InteractiveBox();
        box.Name = "InteractiveBox";
        box.CollisionLayer = (uint)ECollisionLayer.Interactive;
        box.CollisionMask = 0;
        box.Monitoring = false;
        drink.AddChild(box);
        box.SetInteractive(drink);

        var shapeNode = new CollisionShape3D();
        var shape = new BoxShape3D();
        float reach = Mathf.Max(style.drinkReach, 0f);
        float height = style.drinkBoxBelow + style.drinkBoxAbove;
        shape.Size = new Vector3(max.X - min.X + reach * 2f, height, max.Z - min.Z + reach * 2f);
        shapeNode.Shape = shape;
        shapeNode.Position = new Vector3(0f, (style.drinkBoxAbove - style.drinkBoxBelow) * 0.5f, 0f);
        box.AddChild(shapeNode);
        return drink;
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
