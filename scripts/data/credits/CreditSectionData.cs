using Godot;

// One heading of the credits screen ("Music") and the works under it.
[GlobalClass]
public partial class CreditSectionData : Resource
{
	// Loc key of the heading.
	[Export] public StringName headingKey = "";
	[Export] public CreditEntryData[] entries = System.Array.Empty<CreditEntryData>();
}
