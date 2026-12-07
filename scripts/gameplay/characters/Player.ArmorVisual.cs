using System.Collections.Generic;
using Godot;

// Drives the player's outfit visuals on the shared polysplit rig. Each equipped
// ArmorData carries its outfit inline; this resolves those to the live gender's
// mesh sets, composites them with the always-on base (head + face) and
// the defaults for uncovered slots — PlayerData.unarmoredOutfit for the body,
// the styled hair for the head — then hands the union to the model animator,
// which toggles visibility on the one shared skeleton — no reload, no skin
// rebind — and pushes each worn outfit's palette onto its meshes. Recomputed on
// every armor slot change and once at spawn.
//
// Composites onto whichever rig it is handed — the live model, or the
// appearance screen's preview. The rig-specific part names (head
// shell, hair menu) are NOT hardcoded here — they live on each gender's
// ModelAnimator (baseMeshNames / hairStyleMeshNames), authored per package
// scene, because the
// Female rig prefixes its parts F_ and the Male rig M_. Head-slot coverage is
// wired (an outfit's head meshes replace the hair fallback) but no current
// outfit authors head meshes.
public partial class Player : CharacterBody3D
{
	// Recompose the live model from the hosted member's look and the equipped
	// armor. No-op before the model animator exists. Runs at spawn, on every
	// armor slot change, and when the look is edited (RefreshModel).
	private void UpdateArmorVisual()
	{
		DressModel(_animator, Member);
	}

	// Dress `animator` — a rig of the body type `look` names — in `look`'s skin
	// tone, hair style and hair colour, wearing this player's equipped armor. Per
	// slot: the equipped armor's outfit, else styled hair (head) / the unarmored
	// outfit (body). The one compositor for the live model and the appearance
	// screen's preview, so the two cannot disagree. The `recolor` instance
	// uniforms persist across visibility changes, so hair keeps its colour under
	// a helmet. Skin goes first because hair shares its surface material.
	public void DressModel(ModelAnimator animator, PlayerState look)
	{
		if (animator == null || data == null)
		{
			return;
		}
		string hair = animator.GetHairStyleMesh(look?.hairStyle ?? 0);
		string[] hairMeshes = hair != null ? new[] { hair } : System.Array.Empty<string>();
		animator.SetSkinRecolor(data.GetSkinTone(look?.skinTone ?? 0));
		animator.SetMeshRecolor(hairMeshes, data.GetHairColor(look?.hairColor ?? 0));

		List<string> visible = new(animator.baseMeshNames);
		AppendSlotMeshes(animator, EInventorySlot.Helmet, null, hairMeshes, visible);
		AppendSlotMeshes(animator, EInventorySlot.Armor, data.unarmoredOutfit, System.Array.Empty<string>(), visible);
		animator.SetVisibleMeshes(visible.ToArray());
	}

	// Append the meshes `slot` shows, colouring them with their outfit's palette:
	// the equipped armor's outfit, else `fallbackOutfit`, else the bare
	// `fallbackMeshes` (an outfit with no meshes for this slot and gender counts
	// as absent).
	private void AppendSlotMeshes(ModelAnimator animator, EInventorySlot slot, OutfitData fallbackOutfit, string[] fallbackMeshes, List<string> dst)
	{
		OutfitData worn = _inventory?.GetEquipped(slot) is ArmorState { data: ArmorData armorData }
			? armorData.outfit
			: null;
		if (AppendOutfit(animator, worn, slot, dst) || AppendOutfit(animator, fallbackOutfit, slot, dst))
		{
			return;
		}
		dst.AddRange(fallbackMeshes);
	}

	private static bool AppendOutfit(ModelAnimator animator, OutfitData outfit, EInventorySlot slot, List<string> dst)
	{
		if (outfit == null || SlotMeshes(outfit, slot, animator.gender) is not { Length: > 0 } meshes)
		{
			return false;
		}
		dst.AddRange(meshes);
		animator.SetMeshOutfitColors(meshes, outfit.primaryColor, outfit.secondaryColor, outfit.tertiaryColor);
		return true;
	}

	// The outfit mesh set an equip slot draws from: head pieces show the head
	// meshes, body pieces the body meshes.
	private static string[] SlotMeshes(OutfitData outfit, EInventorySlot slot, EGender gender)
	{
		return slot == EInventorySlot.Helmet ? outfit.GetHeadMeshNames(gender) : outfit.GetBodyMeshNames(gender);
	}
}
