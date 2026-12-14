using Godot;

// A habitat's answer to one LootTableKey: a weighted list, rolled once per pick
// a carrier's LootDraw asks for. nothingWeight is the share of picks that come
// up empty — it is what sets how often a carrier drawing here drops anything.
// [Tool]: holds LootRows (the item closure) — see the [Tool]-parent rule in the
// root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class LootTable : Resource
{
    [Export] public LootTableKey key;
    [Export(PropertyHint.Range, "0,1000,1,or_greater")] public int nothingWeight = 0;
    [Export] public LootRow[] rows = System.Array.Empty<LootRow>();

    // One weighted pick; null when it lands on nothing.
    public LootRow Pick(System.Random rng)
    {
        int nothing = Mathf.Max(0, nothingWeight);
        int total = nothing;
        if (rows != null)
        {
            foreach (LootRow row in rows)
            {
                total += row != null ? Mathf.Max(0, row.weight) : 0;
            }
        }
        if (total <= 0)
        {
            return null;
        }
        int roll = rng.Next(total);
        if (roll < nothing)
        {
            return null;
        }
        roll -= nothing;
        foreach (LootRow row in rows)
        {
            int w = row != null ? Mathf.Max(0, row.weight) : 0;
            if (roll < w)
            {
                return row;
            }
            roll -= w;
        }
        return null;
    }
}
