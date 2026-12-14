using System.Collections.Generic;
using Godot;

[GlobalClass]
public partial class PlayerStatsPanel : Control
{
	[Export] private Label _nameLabel;
	[Export] private Label _descriptionLabel;
	[Export] private Control _characterStatContainer;
	// The gear section, hidden while no equipped gear changes a stat.
	[Export] private Control _gearPanel;
	[Export] private Label _gearTitle;
	[Export] private Control _gearStatContainer;
	[Export] private PackedScene _statScene;
	[Export] private PackedScene _statusEffectInfoScene;
	// Trait-category effects; everything else goes in _statusEffectContainer.
	[Export] private Control _traitContainer;
	[Export] private Control _statusEffectContainer;
	[Export] private TextureRect _playerClassIcon;
	// Off where a PlayerVitalsHud beside the panel already shows armor.
	[Export] private bool _showArmor = true;

	Player _player;

	// Per-effect accounting reused each refresh so timer countdowns don't churn
	// the GC. Panels are keyed by (data, applied upgrade slot), NOT data alone: a
	// forge upgrade applied to two different weapon slots (the same Venomous .tres
	// on both Melee and Ranged) is two independent upgrades, not a stack, so each
	// gets its own row instead of one row with a ×2 count. Ordinary effects carry
	// slot None, so they still group by data and stack normally. Panels are
	// instantiated only when a new key appears and freed when its last instance
	// expires; the per-frame path just pushes the fresh count + progress.
	readonly Dictionary<(StatusEffectData data, EUpgradeSlot slot), int> _counts = new();
	// Smallest remaining-lifetime fraction [0,1] across instances of each key
	// (the one closest to expiring) — drives the panel's timer bar.
	readonly Dictionary<(StatusEffectData data, EUpgradeSlot slot), float> _minProgress = new();
	// Upgrade tier per key, captured during the scan so a newly-created panel can
	// show the level pips + level-scaling rows. Only meaningful for upgrade keys
	// (slot != None); the level is immutable per instance, so set-once at creation.
	readonly Dictionary<(StatusEffectData data, EUpgradeSlot slot), int> _levels = new();
	// Keys with an instance that ends at sunrise, for the duration row.
	readonly HashSet<(StatusEffectData data, EUpgradeSlot slot)> _endsAtDawn = new();
	readonly Dictionary<(StatusEffectData data, EUpgradeSlot slot), StatusEffectInfoPanel> _panels = new();
	readonly List<(StatusEffectData data, EUpgradeSlot slot)> _toRemove = new();
	// Keys in the order first seen while scanning the player's effects this frame,
	// then sorted into _displayOrder by display tier (see BuildDisplayOrder) so the
	// container's child order matches. Both reused to avoid per-frame allocs.
	readonly List<(StatusEffectData data, EUpgradeSlot slot)> _seenOrder = new();
	readonly List<(StatusEffectData data, EUpgradeSlot slot)> _displayOrder = new();

	// Live rows of each stat section, updated in place; _currentStats is the
	// per-refresh snapshot they are matched against by position.
	readonly List<StatPanel> _characterStats = new();
	readonly List<StatPanel> _gearStats = new();
	readonly List<(string name, string value)> _currentStats = new();

	public override void _Ready()
	{
		_gearTitle.Text = Loc.Get(Loc.Keys.stats_gear);
	}

	public void SetPlayer(Player player)
	{
		_player = player;
		if (player == null)
		{
			ClearStatusEffectPanels();
			RefreshStats();
			return;
		}
		// Name / class / icon are fixed for the run, so set them once here rather
		// than every per-frame Refresh.
		if (_nameLabel != null)
		{
			_nameLabel.Text = player.PlayerName;
		}
		PlayerState member = player.Member;
		if (_descriptionLabel != null)
		{
			_descriptionLabel.Text = member?.characterClass ?? string.Empty;
		}
		if (_playerClassIcon != null)
		{
			_playerClassIcon.Texture = member?.icon;
			_playerClassIcon.Visible = member?.icon != null;
		}
		Refresh();
	}

	public override void _Process(double delta)
	{
		if (!Visible || _player == null)
		{
			return;
		}
		Refresh();
	}

	void ClearStatusEffectPanels()
	{
		foreach (var kv in _panels)
		{
			kv.Value.QueueFree();
		}
		_panels.Clear();
	}

	void Refresh()
	{
		RefreshStats();
		RefreshStatusEffects();
	}

	void RefreshStats()
	{
		RefreshStatSection(StatList.PlayerCharacter(_player, _showArmor), _characterStatContainer, _characterStats);
		RefreshStatSection(StatList.PlayerGear(_player), _gearStatContainer, _gearStats);
		_gearPanel.Visible = _gearStats.Count > 0;
	}

	void RefreshStatSection(IEnumerable<(string name, string value)> stats, Control container, List<StatPanel> panels)
	{
		_currentStats.Clear();
		_currentStats.AddRange(stats);

		while (panels.Count > _currentStats.Count)
		{
			int last = panels.Count - 1;
			panels[last].QueueFree();
			panels.RemoveAt(last);
		}
		while (panels.Count < _currentStats.Count)
		{
			StatPanel panel = _statScene.Instantiate<StatPanel>();
			container.AddChild(panel);
			panels.Add(panel);
		}
		for (int i = 0; i < panels.Count; i++)
		{
			panels[i].SetText(_currentStats[i].name, _currentStats[i].value);
		}
	}

	// Group the player's effects by (data, applied slot), drop panels whose key is
	// no longer held, instantiate panels for newly-appeared keys, refresh the HUD
	// count + timer on the rest, and order each container by display tier
	// (traits, in their own container; then meal → upgrades → no-timer states → timed effects; see BuildDisplayOrder).
	void RefreshStatusEffects()
	{
		if (_traitContainer == null || _statusEffectContainer == null || _statusEffectInfoScene == null)
		{
			return;
		}

		_counts.Clear();
		_minProgress.Clear();
		_levels.Clear();
		_endsAtDawn.Clear();
		_seenOrder.Clear();
		ulong now = Sim.Current?.GameTimeMs ?? 0;
		IReadOnlyList<StatusEffectState> effects = _player.StatusEffects;
		for (int i = 0; i < effects.Count; i++)
		{
			StatusEffectState s = effects[i];
			if (s?.data == null)
			{
				continue;
			}
			var key = (s.data, s.appliedUpgradeSlot);
			if (!_counts.TryGetValue(key, out int prev))
			{
				_seenOrder.Add(key);
			}
			_counts[key] = prev + 1;
			if (s.appliedUpgradeSlot != EUpgradeSlot.None)
			{
				_levels[key] = s.level;
			}
			if (s.endsAtDawn)
			{
				_endsAtDawn.Add(key);
			}
			if (s.ShowsCountdownBar)
			{
				float progress = s.RemainingProgress(now);
				if (!_minProgress.TryGetValue(key, out float prevProgress) || progress < prevProgress)
				{
					_minProgress[key] = progress;
				}
			}
		}

		// Drop panels whose key is no longer in the player's list.
		_toRemove.Clear();
		foreach (var kv in _panels)
		{
			if (!_counts.ContainsKey(kv.Key))
			{
				kv.Value.QueueFree();
				_toRemove.Add(kv.Key);
			}
		}
		for (int i = 0; i < _toRemove.Count; i++)
		{
			_panels.Remove(_toRemove[i]);
		}

		BuildDisplayOrder();

		// Add / refresh panels for currently-held effects, in display order.
		int traitIndex = 0;
		int statusEffectIndex = 0;
		for (int i = 0; i < _displayOrder.Count; i++)
		{
			var key = _displayOrder[i];
			StatusEffectData data = key.data;
			int count = _counts[key];
			bool isTrait = (data.category & EEffectCategory.Trait) != 0;
			Control container = isTrait ? _traitContainer : _statusEffectContainer;
			int childIndex = isTrait ? traitIndex++ : statusEffectIndex++;
			bool hasTimer = _minProgress.TryGetValue(key, out float progress);
			// Continuous-state effects (currently wet) override the timer-
			// based progress with a player-side value.
			float? custom = _player.GetStatusEffectProgress(data);
			if (custom.HasValue)
			{
				progress = custom.Value;
				hasTimer = true;
			}
			if (!_panels.TryGetValue(key, out StatusEffectInfoPanel panel))
			{
				panel = _statusEffectInfoScene.Instantiate<StatusEffectInfoPanel>();
				container.AddChild(panel);
				_panels[key] = panel;
				_levels.TryGetValue(key, out int level);
				panel.SetStatusEffect(data, count, progress, hasTimer, 0f, level, key.slot, _endsAtDawn.Contains(key));
			}
			else
			{
				panel.RefreshHud(count, progress, hasTimer);
			}
			// Keep each container's child order aligned with _displayOrder. MoveChild
			// only when out of position, so the steady state (order unchanged) is free.
			if (panel.GetIndex() != childIndex)
			{
				container.MoveChild(panel, childIndex);
			}
		}
	}

	// Display tiers, top to bottom. A row's tier comes from the properties on its
	// effect (see SortKey) since a boon leaves no runtime marker on the effect it
	// grants: fairy boons are authored until-sunrise, so they ride the no-timer tier
	// alongside wet/persistent states rather than carving out their own band.
	const float TierTrait = 0f;    // Trait-category perks / afflictions (_traitContainer)
	const float TierMeal = 1f;     // the last cooked meal (Meal category)
	const float TierUpgrade = 2f;  // forge upgrades (appliedUpgradeSlot != None)
	const float TierNoTimer = 3f;  // no countdown bar (until-sunrise boons, wet, persistent)
	const float TierTimer = 4f;    // timed effects, sub-ordered by remaining time

	// Sort this frame's first-seen keys into display tiers. Within the timed tier,
	// rows are ordered by remaining lifetime so the soonest-to-expire sits highest.
	// Stable insertion keeps equal-key rows in first-seen order (no frame-to-frame
	// reshuffle) and stays alloc-free.
	void BuildDisplayOrder()
	{
		_displayOrder.Clear();
		for (int i = 0; i < _seenOrder.Count; i++)
		{
			var key = _seenOrder[i];
			float sortKey = SortKey(key);
			int j = 0;
			while (j < _displayOrder.Count && SortKey(_displayOrder[j]) <= sortKey)
			{
				j++;
			}
			_displayOrder.Insert(j, key);
		}
	}

	// Ascending sort value for a display row: its tier, plus (within the timed tier
	// only) the remaining-lifetime fraction so lower progress — closer to expiring —
	// sorts first. Tiers are integers and progress is [0,1], so a timed row never
	// crosses into another tier's band.
	float SortKey((StatusEffectData data, EUpgradeSlot slot) key)
	{
		StatusEffectData data = key.data;
		if ((data.category & EEffectCategory.Trait) != 0)
		{
			return TierTrait;
		}
		if ((data.category & EEffectCategory.Meal) != 0)
		{
			return TierMeal;
		}
		if (key.slot != EUpgradeSlot.None)
		{
			return TierUpgrade;
		}
		if (_minProgress.TryGetValue(key, out float progress))
		{
			return TierTimer + progress;
		}
		return TierNoTimer;
	}
}
