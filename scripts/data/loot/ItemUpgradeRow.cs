using Godot;

// One mod a habitat's drops may roll (HabitatData.itemUpgrades), weighted
// against the other candidates for the same item. The mod is a duration-0
// StatusEffectData (see scripts/data/items/CLAUDE.md).
// [Tool]: holds a StatusEffectData (the item closure) — see the [Tool]-parent
// rule in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class ItemUpgradeRow : Resource
{
    [Export] public StatusEffectData effect;
    [Export(PropertyHint.Range, "0,1000,1,or_greater")] public int weight = 10;
}
