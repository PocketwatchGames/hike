using Godot;
using System;

// Modal wrapper that owns the Inventory / World Map / Bestiary / Spell
// tabs. While open it gates gameplay input (GameClient.InputSuppressed) and
// releases the mouse; GameClient hides the HUD while it is visible. TabLeft / TabRight cycle
// the active tab in enum order (with wrap-around); ui_cancel closes the
// whole thing and invokes the onClose callback passed in by the caller.
[GlobalClass]
public partial class AlmanacScreen : Control
{
	public enum EAlmanacTab
	{
		WorldMap,
		Inventory,
		Bestiary,
		Spell
	}
	[Export] InventoryScreen _inventoryScreen;
	[Export] WorldMapScreen _worldMapScreen;
	[Export] BestiaryScreen _bestiaryScreen;
	[Export] SpellScreen _spellScreen;
	[Export] ButtonHint _tabLeftButtonHint;
	[Export] ButtonHint _tabRightButtonHint;
	// Contextual action hints along the bottom, driven by the tab on display: the
	// inventory uses all five, the world map two. The other tabs show none.
	[Export] ButtonHint _buttonHintA;
	// The hold on A.
	[Export] ButtonHint _buttonHintBelt;
	[Export] ButtonHint _buttonHintX;
	[Export] ButtonHint _buttonHintUse;
	[Export] ButtonHint _buttonHintDrop;
	[Export] Control _inventoryTab;
	[Export] Control _worldMapTab;
	[Export] Control _bestiaryTab;
	[Export] Control _spellTab;

	GameClient _gameClient;
	Action _onClose;
	EAlmanacTab _curTab;

	public override void _Ready()
	{
		UpdateTab(_inventoryScreen, _inventoryTab, false);
		UpdateTab(_worldMapScreen, _worldMapTab, false);
		UpdateTab(_bestiaryScreen, _bestiaryTab, false);
		UpdateTab(_spellScreen, _spellTab, false);

		_inventoryScreen?.BindActionHints(_buttonHintA, _buttonHintBelt, _buttonHintX, _buttonHintUse, _buttonHintDrop);
		_worldMapScreen?.BindViewHints(_buttonHintA, _buttonHintX);
		_tabLeftButtonHint?.SetHint("TabLeft", string.Empty);
		_tabRightButtonHint?.SetHint("TabRight", string.Empty);

		Visible = false;
	}

	public void Open(EAlmanacTab tab, GameClient gameClient, SpeciesData focusSpecies = null, Action onClose = null,
		TreasureMapState focusTreasureMap = null)
	{
		_gameClient = gameClient;
		_onClose = onClose;
		// Idempotent — sub-screens just stash the reference. Cheaper than
		// tracking an initialized flag, and lets the screens be swapped at
		// runtime (e.g. a future inspector-driven debug GameClient).
		_inventoryScreen?.Initialize(gameClient);
		_worldMapScreen?.Initialize(gameClient);
		_bestiaryScreen?.Initialize(gameClient);
		_spellScreen?.Initialize(gameClient);
		// Per-open focus hint, consumed by the target sub-screen's next
		// Rebuild or open.
		_bestiaryScreen?.SetPendingFocus(focusSpecies);
		_worldMapScreen?.SetPendingFocus(focusTreasureMap);
		if (_gameClient != null)
		{
			_gameClient.InputSuppressed = true;
		}
		Input.MouseMode = Input.MouseModeEnum.Visible;
		Visible = true;
		ShowTab(tab);
	}

	public void Close()
	{
		if (!Visible)
		{
			return;
		}
		Visible = false;
		// Hide every sub-screen so the next Open() always re-triggers
		// VisibilityChanged on the chosen tab (which is what binds the
		// player into the inventory panel).
		UpdateTab(_inventoryScreen, _inventoryTab, false);
		UpdateTab(_worldMapScreen, _worldMapTab, false);
		UpdateTab(_bestiaryScreen, _bestiaryTab, false);
		UpdateTab(_spellScreen, _spellTab, false);
		if (_gameClient != null)
		{
			_gameClient.InputSuppressed = false;
		}
		Input.MouseMode = Input.MouseModeEnum.Captured;
		Action cb = _onClose;
		_onClose = null;
		cb?.Invoke();
	}

	public void ShowTab(EAlmanacTab tab)
	{
		_curTab = tab;
		// Hidden before the tabs switch: a tab puts its own hints up as it is shown.
		HideActionHints();
		UpdateTab(_inventoryScreen, _inventoryTab, tab == EAlmanacTab.Inventory);
		UpdateTab(_worldMapScreen, _worldMapTab, tab == EAlmanacTab.WorldMap);
		UpdateTab(_bestiaryScreen, _bestiaryTab, tab == EAlmanacTab.Bestiary);
		UpdateTab(_spellScreen, _spellTab, tab == EAlmanacTab.Spell);
		// Opening (or cycling to) the world map plays any armed chart-reveal sweep
		// (a bird's-eye scout, bulk charting). No-op when nothing is armed.
		if (tab == EAlmanacTab.WorldMap)
		{
			_gameClient?.Sim?.Minimap?.StartChartReveal();
		}
	}

	void HideActionHints()
	{
		if (_buttonHintA != null) { _buttonHintA.Visible = false; }
		if (_buttonHintBelt != null) { _buttonHintBelt.Visible = false; }
		if (_buttonHintX != null) { _buttonHintX.Visible = false; }
		if (_buttonHintUse != null) { _buttonHintUse.Visible = false; }
		if (_buttonHintDrop != null) { _buttonHintDrop.Visible = false; }
	}

	static void UpdateTab(Control screen, Control tab, bool active)
	{
		if (screen != null) { screen.Visible = active; }
		if (tab != null) { tab.Modulate = active ? Colors.White : new Color(0.5f, 0.5f, 0.5f); }
	}

	void CycleTab(int direction)
	{
		int count = Enum.GetValues<EAlmanacTab>().Length;
		int next = ((int)_curTab + direction + count) % count;
		ShowTab((EAlmanacTab)next);
	}

	public override void _UnhandledInput(InputEvent e)
	{
		if (!Visible)
		{
			return;
		}
		// The pad's Map button is d-pad up, which is menu navigation in here; only
		// the key toggles the almanac shut.
		bool mapKey = e is InputEventKey && e.IsActionPressed("Map");
		if (e.IsActionPressed("ui_cancel") || mapKey || e.IsActionPressed("Inventory"))
		{
			Close();
			GetViewport().SetInputAsHandled();
			return;
		}
		if (e.IsActionPressed("TabLeft"))
		{
			CycleTab(-1);
			GetViewport().SetInputAsHandled();
			return;
		}
		if (e.IsActionPressed("TabRight"))
		{
			CycleTab(1);
			GetViewport().SetInputAsHandled();
		}
	}
}
