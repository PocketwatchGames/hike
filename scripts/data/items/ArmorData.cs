using Godot;

// [Tool]: in the item closure (ItemEvent → ItemData) — see
// the [Tool]-parent rule in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class ArmorData : GearData
{
	[Export] public float maxArmor = 0f;
	[Export] public EInventorySlot armorSlot = EInventorySlot.Armor;
	// Slots this piece adds to the wearer's belt / backpack while worn (negative
	// takes them away). Taking it off repacks whatever sat in the lost slots into
	// free ones, and drops what doesn't fit at the wearer's feet.
	[Export] public int beltSlots = 0;
	[Export] public int backpackSlots = 0;

	protected override EItemCategory ComputeCategory() => armorSlot == EInventorySlot.Helmet ? EItemCategory.Helmet : EItemCategory.Armor;

	// Stat modifications granted while this piece is equipped. Composed with
	// the wearer's inherent modifiers and active status effects when the
	// actor queries any stat. Authoring examples:
	//   { ColdResist,   +10  } — leather lining (additive threshold shift)
	//   { Camouflage,   +5   } — wolf cloak (additive sense bonus)
	//   { Noise,         0.8 } — padded boots (multiplicative)
	//   { ArmorPenetration, 0.5 } — chainmail (halves armor-penetration-bypass chance)
	//   { Fire,          0.5 } — fire-warded plate (halves fire damage)
	[Export] public Godot.Collections.Array<Modifier> modifiers;
	// Managed read-mirror of `modifiers` — see MobData.ModifiersFlat. Folded
	// per equipped slot on every Player.ComposeStat call.
	private ModifierSet _modifiersFlat;
	public ModifierSet ModifiersFlat => _modifiersFlat ??= ModifierSet.From(modifiers);

	public override bool TakesWetness => true;
	public override float WetnessDryMultiplier() => modifiers != null ? StatModifierUtil.Fold(EStat.WetnessDryRate, ModifiersFlat, 1f) : 1f;
	public override float RainSoakMultiplier() => StatModifierUtil.Fold(EStat.RainSoak, ModifiersFlat, 1f);

	// The outfit shown on the player's 3D model while this piece is equipped. A
	// body piece draws its body meshes, a head piece its head meshes; null = no
	// visual change on equip (the slot falls back to the unarmored outfit /
	// styled hair).
	[Export] public OutfitData outfit;

	public override ItemState CreateState()
	{
		return new ArmorState(this);
	}
}
