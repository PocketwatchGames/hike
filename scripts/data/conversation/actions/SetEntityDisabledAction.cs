using Godot;

// Switches every entity with a placement name off, or back on — the sheet's and
// a placement hook's `disable:<name>` / `enable:<name>`. The same verb as
// WorldScriptApi.Disable: a disabled trigger fires nothing, a disabled
// interactive cannot be used. The name is checked by worldmap_check against
// the world's placements; at run time an unknown one is an error when it fires.
[GlobalClass]
public partial class SetEntityDisabledAction : ConversationAction
{
    [Export] public StringName entity;
    [Export] public bool disabled = true;

    public override void Execute(ConversationContext ctx)
    {
        Sim sim = ctx.sim ?? Sim.Current;
        string name = entity?.ToString();
        if (sim == null || string.IsNullOrEmpty(name))
        {
            GD.PushError("SetEntityDisabledAction: no entity named, or no running sim.");
            return;
        }
        if (sim.SetEntityDisabled(name, disabled) == 0)
        {
            GD.PushError($"SetEntityDisabledAction: nothing is named '{name}' to {(disabled ? "disable" : "enable")}.");
        }
    }
}
