using System.Collections.Generic;
using Godot;

// Side-panel on the inventory screen that displays the highlighted item's
// name, icon, and description. Hidden outright when nothing is highlighted —
// the screen showing it (InventoryScreen, CampScreen, ...) sets it on each focus change.
[GlobalClass]
public partial class ItemInfoPanel : Container
{
	[Export] private Label _nameLabel;
	[Export] private Label _descriptionLabel;
	[Export] private TextureRect _icon;
	// Drawn over the icon while the piece is broken.
	[Export] private CanvasItem _brokenOverlay;
	// The name and durability text of a broken piece.
	[Export] private Color _brokenColor = new Color(0.85f, 0.1f, 0.1f, 1f);
	// Gear's remaining durability; hidden for anything that never wears.
	[Export] private ProgressBar _durabilityBar;
	[Export] private Label _durabilityLabel;
	// Gear's carried weight; hidden for anything weightless.
	[Export] private Control _weightImage;
	[Export] private Label _weightLabel;
	[Export] private PackedScene _actionPanel;
	[Export] private Control _actionPanelContainer;
	// Titled sub-panel (header + stat rows) for the weapon's Parry counter-strike,
	// the same widget the per-action Crit / Backstab contexts use.
	[Export] private PackedScene _contextPanelScene;
	[Export] private Control _statContainer;
	[Export] private PackedScene _statScene;
	[Export] private Control _statusContainer;
	[Export] private PackedScene _statusScene;
	// When false, action panels list only the attack names — the per-attack
	// stat rows (damage, range, cost) are suppressed. The party screen uses
	// this for a compact at-a-glance readout.
	[Export] private bool _showDetails = true;
	[Export] Control _reagentsRoot;
	[Export] Godot.Collections.Array<ItemSlotPanel> _reagentSlots;
	// The reagents row's title: "Required:", or "Repair cost:" for a repair.
	[Export] Label _reagentsLabel;
	// How long the requirement takes at the station, beside the reagents.
	[Export] Label _timeLabel;
	// What one unit breaks down into on Salvage; hidden when not supplied.
	[Export] Control _salvageRoot;
	[Export] Godot.Collections.Array<ItemSlotPanel> _salvageSlots;
	[Export] Label _salvageLabel;

	// forceIdentified overrides the world's identification gate so the item's
	// stats/description always show — the forge picker uses it so a freshly
	// minted piece reads in full before the player commits to it.
	//
	// reagents, when supplied, are the materials shown in the "Required Reagents"
	// row — a recipe's `inputs` for a preview, or what a repair costs. Left null,
	// the row hides. hours, when not negative, is the in-world time the station
	// takes, shown with them.
	//
	// repair titles the reagents row as a repair's cost rather than a requirement.
	// salvage, when supplied, is what one unit breaks down into. count, when
	// above 1, is appended to the name ("Beads x3"): how many one craft yields, or
	// how many are in a pile on the ground.
	public void SetItem(ItemState item, bool forceIdentified = false, IReadOnlyList<MaterialCount> reagents = null, double hours = -1.0,
		IReadOnlyList<MaterialCount> salvage = null, int count = 0, bool repair = false)
	{
		ItemData data = item?.data;
		if (data == null)
		{
			Visible = false;
			return;
		}
		SimState worldSim = Sim.Current?.WorldState?.SimState;
		bool identified = forceIdentified || worldSim == null || worldSim.IsItemIdentified(data);
		if (_nameLabel != null)
		{
			string name = worldSim != null
				? worldSim.GetItemDisplayName(item)
				: WeaponNameGenerator.Compose(data.displayName.ToString(), item);
			_nameLabel.Text = count > 1 ? Loc.Format(Loc.Keys.item_name_count, name, count) : name;
		}
		if (_descriptionLabel != null)
		{
			// Hide flavor text while the item is unidentified — revealing
			// the recipe of a "?" potion via the info panel would defeat
			// the reveal-on-use design.
			string flavor = data.description ?? string.Empty;
			_descriptionLabel.Text = identified ? flavor : string.Empty;
		}
		if (_icon != null)
		{
			_icon.Texture = data.inventorySprite;
		}
		UpdateBroken(item);
		UpdateDurability(item, identified);
		UpdateWeight(data);
		RebuildItemStats(item, identified);
		RebuildStatusEffects(item);
		RebuildActionPanels(item, identified);
		RebuildReagents(reagents, hours);
		if (_reagentsLabel != null)
		{
			_reagentsLabel.Text = Loc.Get(repair ? Loc.Keys.item_repair_cost : Loc.Keys.item_required);
		}
		if (_salvageLabel != null)
		{
			_salvageLabel.Text = Loc.Get(Loc.Keys.item_salvages_into);
		}
		if (_salvageRoot != null)
		{
			_salvageRoot.Visible = salvage != null && salvage.Count > 0;
		}
		FillSlots(_salvageSlots, salvage);
		if (_timeLabel != null)
		{
			_timeLabel.Visible = hours >= 0.0;
			_timeLabel.Text = hours >= 0.0 ? Loc.Format(Loc.Keys.craft_time, hours > 0.0 ? FormatHours(hours) : Loc.Get(Loc.Keys.time_instant)) : string.Empty;
		}
		Visible = true;
	}

	// In-world hours as "2h 30m", "45m" or "3h", rounded to the minute.
	public static string FormatHours(double hours)
	{
		int minutes = (int)System.Math.Round(hours * 60.0);
		int h = minutes / 60;
		int m = minutes % 60;
		if (h == 0)
		{
			return Loc.Format(Loc.Keys.time_minutes, m);
		}
		return m == 0 ? Loc.Format(Loc.Keys.time_hours, h) : Loc.Format(Loc.Keys.time_hours_minutes, h, m);
	}

	// Fill the "Required Reagents" slots. The whole row (_reagentsRoot) hides
	// when there are no reagents or hours to show.
	private void RebuildReagents(IReadOnlyList<MaterialCount> reagents, double hours)
	{
		if (_reagentsRoot != null)
		{
			_reagentsRoot.Visible = (reagents != null && reagents.Count > 0) || hours >= 0.0;
		}
		FillSlots(_reagentSlots, reagents);
	}

	// One authored ItemSlotPanel per entry at its count; extra slots are cleared.
	private static void FillSlots(Godot.Collections.Array<ItemSlotPanel> slots, IReadOnlyList<MaterialCount> rows)
	{
		if (slots == null)
		{
			return;
		}
		int slotCount = slots.Count;
		if (rows != null && rows.Count > slotCount)
		{
			GD.PushWarning($"ItemInfoPanel: {rows.Count} materials but only {slotCount} slots; the rest are not shown.");
		}
		for (int i = 0; i < slotCount; i++)
		{
			ItemSlotPanel slot = slots[i];
			if (slot == null)
			{
				continue;
			}
			ItemState state = null;
			if (rows != null && i < rows.Count)
			{
				MaterialCount row = rows[i];
				if (row?.item != null && row.count > 0)
				{
					state = row.item.CreateState();
					state.SetCount(row.count);
				}
			}
			slot.SetItem(state);
		}
	}

	// One StatusEffectInfoPanel per armed effect on the item. Reuses the
	// same panel PlayerStatsPanel uses for the player's status readout —
	// icon + name + bars (via embedded StatusEffectHud) + per-stat rows.
	// Buildup-only meters are skipped here, matching the slot view's policy:
	// this section shows what's *actually* affecting the item, not pre-arm
	// progress still climbing toward its threshold. Hidden / no-op if the
	// container or scene field isn't wired in the authoring .tscn.
	private void RebuildStatusEffects(ItemState item)
	{
		if (_statusContainer == null)
		{
			return;
		}
		foreach (Node child in _statusContainer.GetChildren())
		{
			if (child is StatusEffectInfoPanel existing)
			{
				existing.QueueFree();
			}
		}
		if (item == null || _statusScene == null)
		{
			return;
		}
		var effects = item.statusEffects.StatusEffects;
		for (int i = 0; i < effects.Count; i++)
		{
			StatusEffectState state = effects[i];
			StatusEffectData data = state?.data;
			if (data == null)
			{
				continue;
			}
			StatusEffectInfoPanel panel = _statusScene.Instantiate<StatusEffectInfoPanel>();
			_statusContainer.AddChild(panel);
			// ContinuousArm effects (wet) — the meter IS the progress; bar
			// fills 0..1 with the intensity. ThresholdCross effects on items
			// (future timed enchants) — feed the remaining-time fraction.
			float progress;
			bool hasTimer;
			float buildup;
			if (data.buildupBehavior == EBuildupBehavior.ContinuousArm)
			{
				progress = Mathf.Clamp(item.statusEffects.GetBuildup(data), 0f, 1f);
				hasTimer = true;
				buildup = 0f;
			}
			else if (state.ShowsCountdownBar)
			{
				ulong now = Sim.Current?.GameTimeMs ?? 0;
						progress = state.RemainingProgress(now);
				hasTimer = true;
				buildup = 0f;
			}
			else
			{
				progress = 0f;
				hasTimer = false;
				buildup = 0f;
			}
			panel.SetStatusEffect(data, 1, progress, hasTimer, buildup);
		}
	}

	private void UpdateBroken(ItemState item)
	{
		bool broken = item is GearState { IsBroken: true };
		if (_brokenOverlay != null)
		{
			_brokenOverlay.Visible = broken;
		}
		TintBroken(_nameLabel, broken);
		TintBroken(_durabilityLabel, broken);
	}

	private void TintBroken(Label label, bool broken)
	{
		if (label == null)
		{
			return;
		}
		if (broken)
		{
			label.AddThemeColorOverride("font_color", _brokenColor);
		}
		else
		{
			label.RemoveThemeColorOverride("font_color");
		}
	}

	// Uses left of the max, rounded up so a piece reads 0 only once it is broken.
	private void UpdateDurability(ItemState item, bool identified)
	{
		if (_durabilityBar == null)
		{
			return;
		}
		if (!identified || item is not GearState gear || !gear.Wears)
		{
			_durabilityBar.Visible = false;
			return;
		}
		float max = gear.data.maxDurability;
		_durabilityBar.MinValue = 0;
		_durabilityBar.MaxValue = 1;
		_durabilityBar.Value = Mathf.Clamp(gear.durability / max, 0f, 1f);
		if (_durabilityLabel != null)
		{
			_durabilityLabel.Text = gear.IsBroken
				? Loc.Format(Loc.Keys.item_durability_broken, max)
				: $"{GameClient.Current.statNames[EStatName.Durability]} {Mathf.CeilToInt(gear.durability)} / {max}";
		}
		_durabilityBar.Visible = true;
	}

	private void UpdateWeight(ItemData data)
	{
		if (_weightImage == null)
		{
			return;
		}
		float weight = (data as GearData)?.weight ?? 0f;
		_weightImage.Visible = weight != 0f;
		if (_weightLabel != null)
		{
			_weightLabel.Text = StatFormat.Number(weight);
		}
	}

	// Item-level stats live above the per-action panels. StatList picks
	// the appropriate generator per item type; each generator suppresses
	// neutral-value rows so a plain item reads as just its name + icon.
	private void RebuildItemStats(ItemState item, bool identified)
	{
		ClearStats();
		if (!identified)
		{
			return;
		}
		AddStats(StatList.Food(item.data));
		AddStats(StatList.Spoilage(item));
		AddStats(StatList.Contents(item));
		AddStats(StatList.Ammo(item.data));
		AddStats(StatList.BreakChance(item.data));
		switch (item)
		{
			case ShieldState shield:
				AddStats(StatList.ShieldStats(shield.data));
				break;
			case ArmorState armor:
				AddStats(StatList.ArmorStats(armor));
				break;
			case LanternState:
				if (item.data is IUsableItem usable)
				{
					AddStats(StatList.ConsumableStats(usable.ActionProfile));
				}
				break;
		}
	}

	private void ClearStats()
	{
		if (_statContainer == null)
		{
			return;
		}
		foreach (Node child in _statContainer.GetChildren())
		{
			if (child is StatPanel)
			{
				child.QueueFree();
			}
		}
	}

	private void AddStats(IEnumerable<(string name, string value)> entries)
	{
		if (_statContainer == null || _statScene == null)
		{
			return;
		}
		foreach (var (name, value) in entries)
		{
			StatPanel stat = _statScene.Instantiate<StatPanel>();
			_statContainer.AddChild(stat);
			stat.SetText(name, value);
		}
	}

	// One ItemActionPanel per charged action. Cleared and rebuilt each
	// time the highlighted item changes; hidden entirely when the item
	// is unidentified (same reveal-on-use rule as the description text).
	private void RebuildActionPanels(ItemState item, bool identified)
	{
		if (_actionPanelContainer == null)
		{
			return;
		}
		foreach (Node child in _actionPanelContainer.GetChildren())
		{
			if (child is ItemActionPanel || child is ItemActionContextPanel)
			{
				child.QueueFree();
			}
		}
		if (!identified || _actionPanel == null)
		{
			return;
		}
		if (item is ShieldState shield)
		{
			BuildBlockCounterContext(shield.data);
			BuildParryContext(shield.data);
			return;
		}
		if (item is not WeaponState weapon)
		{
			return;
		}
		WeaponData data = weapon.data;
		ItemActionProfile profile = data?.actionProfile;
		if (profile?.chargedActions == null)
		{
			return;
		}
		for (int i = 0; i < profile.chargedActions.Count; i++)
		{
			ItemAction action = profile.chargedActions[i];
			if (action == null)
			{
				continue;
			}
			ItemActionPanel panel = _actionPanel.Instantiate<ItemActionPanel>();
			_actionPanelContainer.AddChild(panel);
			panel.SetAction(action, data, i, _showDetails);
		}
	}

	// The shield's Parry counter-strike, shown as its own titled context panel
	// (like the per-action Crit / Backstab contexts) rather than a flat stat row —
	// its riders (armor pen, knockback, Dizzy) only apply on a successful parry.
	// No-op when the shield can't parry or the context widget isn't wired.
	private void BuildParryContext(ShieldData shield)
	{
		DamageData counter = StatList.ParryCounter(shield);
		if (counter == null)
		{
			return;
		}
		ItemActionContextPanel.Populate(_contextPanelScene, _actionPanelContainer,
			GameClient.Current.statNames[EStatName.Parry], StatList.BaseDamage(counter));
	}

	// The shield's Thorns (damage dealt back on every block), as its own context
	// panel beside Parry.
	private void BuildBlockCounterContext(ShieldData shield)
	{
		DamageData counter = StatList.BlockCounter(shield);
		if (counter == null)
		{
			return;
		}
		ItemActionContextPanel.Populate(_contextPanelScene, _actionPanelContainer,
			GameClient.Current.statNames[EStatName.Thorns], StatList.BaseDamage(counter));
	}

}
