using Godot;

// One credited work, with what its licence asks to be shown. Proper nouns and
// licence names are not localized; the words joining them are.
[GlobalClass]
public partial class CreditEntryData : Resource
{
	// The work's title as its author gives it. Blank credits a person rather
	// than a work (a team member, a tester).
	[Export] public string work = "";
	[Export] public string author = "";
	// What a person did, for an entry with no work. Loc key; blank for none.
	[Export] public StringName roleKey = "";
	// As the licence names itself ("CC BY 3.0"). Blank when no licence applies.
	[Export] public string licenseName = "";
	[Export] public string licenseUrl = "";
	// Where the work was obtained.
	[Export] public string sourceUrl = "";
}
