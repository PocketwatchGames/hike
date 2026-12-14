using Godot;

// The word that links a loot carrier to a habitat's table: a goblin draws from
// "gear", and each habitat says what "gear" holds there. A file rather than a
// typed name, so a picker offers it and a typo cannot exist — its identity IS
// the file (resources/data/loot/keys/). Add a key by adding a file.
// [Tool]: reachable from MobData (the item closure) — see the [Tool]-parent rule
// in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class LootTableKey : Resource
{
    // What belongs in a table under this key, for whoever authors the next
    // habitat. Never read by the game.
    [Export(PropertyHint.MultilineText)] public string description = "";
}
