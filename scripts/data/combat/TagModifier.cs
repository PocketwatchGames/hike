using Godot;

// A modifier that scales anything arriving with one EHitTag — always
// multiplicative: hits of that tag, and buildup feeding a status of that family
// (Fire 0.5 halves fire hits and burning buildup). See EHitTag.
[Tool]
[GlobalClass]
public partial class TagModifier : Modifier
{
	private EHitTag _tag;
	[Export] public EHitTag tag
	{
		get => _tag;
		set
		{
			if (_tag == value) { return; }
			_tag = value;
			EmitChanged();
		}
	}
}
