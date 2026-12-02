using Godot;

// Everything the credits screen shows, in order. The one place an attribution
// a licence requires is recorded: adding an asset that needs one means adding
// an entry here.
[GlobalClass]
public partial class CreditsData : Resource
{
	[Export] public CreditSectionData[] sections = System.Array.Empty<CreditSectionData>();
}
