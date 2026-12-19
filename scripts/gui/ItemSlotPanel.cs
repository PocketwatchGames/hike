using Godot;
using System;

[Tool]
[GlobalClass]
public partial class ItemSlotPanel : PanelContainer
{
	[Export] private TextureButton _button;
	[Export] private TextureRect _itemTexture;
	[Export] private TextureRect _slotBackground;
	[Export] private Label _stackLabel;
	[Export] private Control _stackContainer;
	// Translucent ghost overlay used by select-mode UIs (InventoryScreen /
	// MerchantScreen). Shows a preview of the item that would land here on
	// commit. Authored hidden in the scene; null safely no-ops in SetGhost.
	[Export] private TextureRect _ghostOverlay;
	[Export] private Control _statusContainer;
	// Gear condition overlays (GearState.Condition), the same art the HUD's
	// WeaponHud draws: warning while worn, broken once it is.
	[Export] private CanvasItem _durabilityWarning;
	[Export] private CanvasItem _durabilityBroken;
	// Shown on a backpack slot whose item an equip slot points at (SetEquipped).
	[Export] private CanvasItem _equippedHighlight;
	// The hotbar-number badge on a backpack slot whose item is on the belt
	// (SetBeltNumber).
	[Export] private Control _beltBadge;
	[Export] private Label _beltBadgeLabel;
	// Icon tint for an item the current screen can't act on (a non-material on
	// the cooking screen).
	[Export] private Color _unavailableTint = new Color(0.35f, 0.35f, 0.35f, 0.6f);
	// Icon alpha while the item is picked up by select mode.
	[Export(PropertyHint.Range, "0,1,0.05")] private float _dimmedAlpha = 0.3f;
	private bool _active;
	private bool _dimmed;
	private bool _unavailable;
	// Scene instantiated per armed effect on the item — typically
	// scenes/gui/status_effect_icon.tscn (or a sized-down variant for the
	// slot grid). Root must be a StatusEffectIcon; we drive it via
	// InitStatic so the persistent slot display skips the intro animation.
	[Export] private PackedScene _statusIconScene;

	// Per-instance empty-slot sprite (head silhouette, body silhouette, etc.).
	// Wrapped in a property setter so inspector edits apply to _slotBackground
	// immediately — combined with [Tool] above, each panel instance previews
	// its silhouette while you author the scene, without "Editable Children".
	// Null hides _slotBackground outright so the slot reads as a plain box.
	Texture2D _backgroundTexture;
	[Export]
	public Texture2D BackgroundTexture
	{
		get => _backgroundTexture;
		set
		{
			_backgroundTexture = value;
			ApplyBackground();
		}
	}

	public Action<ItemSlotPanel> onFocusEntered;
	public Action<ItemSlotPanel> onPressed;
	// Raw down/up signals on top of `onPressed` (which is Godot's release-
	// driven Pressed signal). InventoryPanel uses these to distinguish tap
	// vs. hold on the slot's primary action — ButtonDown starts a hold
	// timer, ButtonUp ends it.
	public Action<ItemSlotPanel> onButtonDown;
	public Action<ItemSlotPanel> onButtonUp;

	public ItemState Item { get; private set; }

	public override void _Ready()
	{
		// Setter may have fired before _slotBackground was wired (export
		// ordering during scene load); re-apply now that the rect is resolved.
		ApplyBackground();

		if (Engine.IsEditorHint())
		{
			return;
		}

		if (_button != null)
		{
			_button.FocusEntered += OnButtonFocusEntered;
			_button.Pressed += OnButtonPressed;
			_button.ButtonDown += OnButtonDown;
			_button.ButtonUp += OnButtonUp;
			// Mouse hover grabs focus so the focused-panel state (and the
			// Use / Drop hints that key off it) tracks the cursor the same
			// way D-pad navigation does on gamepad.
			_button.MouseEntered += OnButtonMouseEntered;
		}
	}

	public override void _ExitTree()
	{
		if (Engine.IsEditorHint())
		{
			return;
		}
		if (_button != null)
		{
			_button.FocusEntered -= OnButtonFocusEntered;
			_button.Pressed -= OnButtonPressed;
			_button.ButtonDown -= OnButtonDown;
			_button.ButtonUp -= OnButtonUp;
			_button.MouseEntered -= OnButtonMouseEntered;
		}
	}

	void ApplyBackground()
	{
		if (_slotBackground == null)
		{
			return;
		}
		if (_backgroundTexture != null)
		{
			_slotBackground.Texture = _backgroundTexture;
			_slotBackground.Visible = true;
		}
		else
		{
			_slotBackground.Visible = false;
		}
	}

	// `stackCountOverride` >= 0 replaces the count on the badge without touching
	// the item — for views that collapse several same-kind stacks into one slot
	// (the almanac's combined carried + party-stash materials). Pass -1 (the
	// default) to show the item's own count.
	public void SetItem(ItemState item, int stackCountOverride = -1)
	{
		Item = item;
		UpdateIcon();
		// Only toggle when there's actually a backing texture — a null
		// BackgroundTexture leaves _slotBackground hidden permanently
		// (ApplyBackground above) so we don't unhide an empty rect.
		if (_slotBackground != null && _backgroundTexture != null)
		{
			_slotBackground.Visible = item == null;
		}
		if (_stackLabel != null)
		{
			int count = stackCountOverride >= 0 ? stackCountOverride : (item?.stackCount ?? 0);
			bool showStack = item != null && item.data != null && item.data.IsStackable && count > 1;
			_stackContainer.Visible = showStack;
			if (showStack)
			{
				_stackLabel.Text = count.ToString();
			}
		}
		RebuildStatusIcons(item);
		UpdateDurability(item);
	}

	private void UpdateDurability(ItemState item)
	{
		float warningFraction = Sim.Current?.SimData.durabilityWarningFraction ?? 0f;
		GearState.ECondition condition = item is GearState gear
			? gear.Condition(warningFraction)
			: GearState.ECondition.Sound;
		if (_durabilityWarning != null)
		{
			_durabilityWarning.Visible = condition == GearState.ECondition.Worn;
		}
		if (_durabilityBroken != null)
		{
			_durabilityBroken.Visible = condition == GearState.ECondition.Broken;
		}
	}

	// Refresh `_statusContainer` to one StatusEffectIcon per *armed* effect
	// on `item`. Buildup-only meters (e.g. a not-yet-soaked piece of armor
	// charging up in light rain) are intentionally skipped here — the slot
	// view is "what's actively affecting this item right now" and pre-arm
	// progress bars belong on the detailed info panel, not the grid.
	private void RebuildStatusIcons(ItemState item)
	{
		if (_statusContainer == null || _statusIconScene == null)
		{
			return;
		}
		foreach (Node child in _statusContainer.GetChildren())
		{
			child.QueueFree();
		}
		if (item == null)
		{
			return;
		}
		var effects = item.statusEffects.StatusEffects;
		for (int i = 0; i < effects.Count; i++)
		{
			StatusEffectData data = effects[i]?.data;
			if (data?.icon == null)
			{
				continue;
			}
			StatusEffectIcon icon = _statusIconScene.Instantiate<StatusEffectIcon>();
			_statusContainer.AddChild(icon);
			icon.InitStatic(data);
		}
	}

	// Show a translucent ghost overlay of `item` on top of this slot. Used by
	// select-mode UIs to preview the item that would land here on commit. Null
	// hides the overlay. No-op when the scene lacks the overlay node.
	public void SetGhost(ItemState item)
	{
		if (_ghostOverlay == null)
		{
			return;
		}
		Texture2D tex = item?.data?.inventorySprite;
		_ghostOverlay.Texture = tex;
		_ghostOverlay.Visible = tex != null;
	}

	public void SetActive(bool active)
	{
		_active = active;
		UpdateIcon();
	}

	private void UpdateIcon()
	{
		if (_itemTexture != null)
		{
			_itemTexture.Texture = Item?.data?.SlotIcon(_active);
		}
	}

	public void SetEquipped(bool equipped)
	{
		if (_equippedHighlight != null)
		{
			_equippedHighlight.Visible = equipped;
		}
	}

	// Show the hotbar number the belt gives this slot's item; 0 hides the badge.
	public void SetBeltNumber(int number)
	{
		if (_beltBadge != null)
		{
			_beltBadge.Visible = number > 0;
		}
		if (_beltBadgeLabel != null && number > 0)
		{
			_beltBadgeLabel.Text = number.ToString();
		}
	}

	// Dim this slot's icon to signal "the item here has been picked up by
	// select mode". The slot keeps its real Item — the dim is purely visual.
	// Cleared by passing false (back to full opacity).
	public void SetDimmed(bool dimmed)
	{
		_dimmed = dimmed;
		ApplyIconModulate();
	}

	// Grey this slot's icon to signal "this screen can't use the item here". Purely
	// visual — the screen still owns refusing the item and hiding its info.
	public void SetUnavailable(bool unavailable)
	{
		_unavailable = unavailable;
		ApplyIconModulate();
	}

	private void ApplyIconModulate()
	{
		if (_itemTexture == null)
		{
			return;
		}
		Color m = _unavailable ? _unavailableTint : Colors.White;
		if (_dimmed)
		{
			m.A = Mathf.Min(m.A, _dimmedAlpha);
		}
		_itemTexture.Modulate = m;
	}

	// The control that takes focus for the slot, for an explicit focus neighbor.
	public Control FocusTarget => _button;

	public new void GrabFocus()
	{
		_button?.GrabFocus();
	}

	// True iff this slot's underlying button is the keyboard focus owner.
	// InventoryPanel / CookingPanel gate their input-action polling on this
	// so a stale `_focused` reference (last slot focused before focus moved
	// to a sibling panel) doesn't keep firing Drop / Remove ticks.
	public bool HasButtonFocus()
	{
		return _button != null && _button.HasFocus();
	}

	// Toggle whether the slot button accepts keyboard / gamepad focus. Set to
	// false while a sub-modal (e.g. DropCountPanel) is up so ui_left/right
	// from the analog stick can't traverse focus onto the slots.
	public void SetFocusable(bool focusable)
	{
		if (_button != null)
		{
			_button.FocusMode = focusable ? FocusModeEnum.All : FocusModeEnum.None;
		}
	}

	void OnButtonFocusEntered()
	{
		onFocusEntered?.Invoke(this);
	}

	void OnButtonPressed()
	{
		onPressed?.Invoke(this);
	}

	void OnButtonDown()
	{
		onButtonDown?.Invoke(this);
	}

	void OnButtonUp()
	{
		onButtonUp?.Invoke(this);
	}

	void OnButtonMouseEntered()
	{
		_button?.GrabFocus();
	}
}
