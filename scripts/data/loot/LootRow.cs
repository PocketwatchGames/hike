using Godot;

// One outcome of a LootTable pick: an item, how many, and its weight against
// the table's other rows and its nothingWeight. Rolled count is
// `count + rng.Next(0, countRange + 1)`.
// [Tool]: holds an ItemDescriptor (the item closure) — see the [Tool]-parent rule
// in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class LootRow : Resource
{
    [Export] public ItemDescriptor item;
    [Export(PropertyHint.Range, "1,99,1,or_greater")] public int count = 1;
    [Export(PropertyHint.Range, "0,99,1,or_greater")] public int countRange = 0;
    [Export(PropertyHint.Range, "0,1000,1,or_greater")] public int weight = 10;

    public int RollCount(System.Random rng)
    {
        return countRange <= 0 ? count : count + rng.Next(0, countRange + 1);
    }
}
