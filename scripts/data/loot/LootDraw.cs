using Godot;

// What a carrier takes from the habitat it is in: `picks` rolls of the table
// that habitat files under `table`, and how many upgrades each piece of gear
// those picks produce rolls from the habitat's itemUpgrades. The carrier says
// HOW MUCH and HOW GOOD; the habitat says WHAT. Authored on MobData (plain and
// elite), a Destructible, and a ChestSpawnEntry.
// [Tool]: reachable from MobData (the item closure) — see the [Tool]-parent rule
// in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class LootDraw : Resource
{
    [Export] public LootTableKey table;
    // Odds this draw happens at all, rolled once before its picks — how a rat
    // draws from the same gear table as a goblin, only rarely. The table's
    // nothingWeight is the habitat's say; this is the carrier's.
    [Export(PropertyHint.Range, "0,1,0.01")] public float chance = 1f;
    [Export(PropertyHint.Range, "0,10,1,or_greater")] public int picks = 1;
    [Export(PropertyHint.Range, "0,5,1,or_greater")] public int minUpgrades = 0;
    [Export(PropertyHint.Range, "0,5,1,or_greater")] public int maxUpgrades = 0;

    // 1 never draws, so a certain draw consumes no randomness.
    public bool RollHappens(System.Random rng)
    {
        return chance >= 1f || (chance > 0f && rng.NextDouble() < chance);
    }

    public int RollUpgrades(System.Random rng)
    {
        int lo = Mathf.Max(0, minUpgrades);
        int hi = Mathf.Max(lo, maxUpgrades);
        return lo == hi ? lo : rng.Next(lo, hi + 1);
    }
}
