using Godot;
using System;

// One campsite's screen: a tab per service its stations offer, and its stash, over
// its one job queue. Opened from a campfire (Open), or from any other station
// (OpenStation) on that station's tab, which skips everything that makes camp: the
// party gathering, the SitIdle pose that hides the player from mobs and the camp
// camera. It owns the input gate (GameClient.InputSuppressed) and releases the
// mouse. The world keeps running under it, and taking damage closes it.
//
// TabLeft / TabRight cycle the tabs, with wrap-around; ui_cancel leaves. Cooking
// and Crafting are the same panel over different recipes.
//
// The inventory stays up under every tab, and the info panel, count picker, button
// hints and queue are shared too. The tab panels have none of their own: this
// screen hands them over (BindShared), paints the inventory and refreshes the open
// tab when anything changes; the open tab listens to the inventory's callbacks and
// says what the buttons do.
[GlobalClass]
public partial class CampScreen : Control
{
	// In tab order.
	enum ECampTab
	{
		Repair,
		Crafting,
		Cooking,
		Stash,
	}

	static readonly int TabCount = Enum.GetValues<ECampTab>().Length;

	[Export] StashPanel _stashPanel;
	[Export] CraftingPanel _craftingPanel;
	[Export] CraftingPanel _cookingPanel;
	[Export] RepairPanel _repairPanel;
	// Shown under every tab, where repairing, crafting or cooking is offered.
	[Export] CraftQueuePanel _queuePanel;
	// Shared by the tabs.
	[Export] InventoryPanel _inventoryPanel;
	[Export] ItemInfoPanel _itemInfoPanel;
	[Export] ItemCountPanel _countPanel;
	// Named for the Menu* actions; the primary one is ui_select.
	[Export] ButtonHint _hintPrimary;
	[Export] ButtonHint _hintSecondary;
	[Export] ButtonHint _hintTertiary;
	[Export] ButtonHint _hintQuaternary;
	[Export] ButtonHint _hintQuinary;
	[Export] Control _stashTab;
	[Export] Control _craftingTab;
	[Export] Control _cookingTab;
	[Export] Control _repairTab;
	// Hidden with a single tab on offer.
	[Export] ButtonHint _tabLeftButtonHint;
	[Export] ButtonHint _tabRightButtonHint;
	[Export] Color _inactiveTabModulate = new Color(0.5f, 0.5f, 0.5f);

	GameClient _gameClient;
	Player _player;
	CampsiteSimState _campsite;
	// The campfire, null when opened from any other station.
	CampStationSimState _campfire;
	Inventory _watchedInventory;
	ItemGrid _stash;
	ECampTab _tab;
	bool _open;

	public override void _Ready()
	{
		Visible = false;
		_tabLeftButtonHint?.SetHint("TabLeft", string.Empty);
		_tabRightButtonHint?.SetHint("TabRight", string.Empty);
		_itemInfoPanel?.SetItem(null);
		_repairPanel?.BindShared(_inventoryPanel, _itemInfoPanel, _countPanel, _hintPrimary, _hintSecondary);
		_craftingPanel?.BindShared(_inventoryPanel, _itemInfoPanel, _hintPrimary);
		_cookingPanel?.BindShared(_inventoryPanel, _itemInfoPanel, _hintPrimary);
		_stashPanel?.BindShared(_inventoryPanel, _itemInfoPanel, _countPanel, _hintPrimary, _hintQuaternary, _hintQuinary);
	}

	// Make camp at a lit campfire. Arriving is banked up front by
	// GameClient.EnterCampWithFade, before this opens.
	public void Open(Player player, CampStation campfire)
	{
		if (_open)
		{
			return;
		}
		Vector3 position = campfire.GlobalPosition;
		_campfire = campfire.SimState;
		player?.EnterCamp();
		GameClient gameClient = GameClient.Current;
		gameClient?.GatherPartyAt(position);
		// Lower-pitch zoomed-in framing focused on the campfire (with a transition
		// blur).
		gameClient?.camera?.SetCampMode(true, position);
		Show(player, campfire.SimState, FirstTab(campfire.SimState.Campsite));
	}

	// Work at any other station, starting on its own tab.
	public void OpenStation(Player player, CampStation station)
	{
		if (!_open)
		{
			Show(player, station.SimState, TabOf(station.SimState.Service));
		}
	}

	void Show(Player player, CampStationSimState station, ECampTab start)
	{
		_player = player;
		_campsite = station.Campsite;
		_gameClient = GameClient.Current;
		if (_gameClient != null)
		{
			_gameClient.InputSuppressed = true;
			// A DoT can kill the player while camping (camping gates on danger, not
			// on damaging status) — tear down if it does.
			_gameClient.onPlayerDied += OnPlayerDied;
		}
		Input.MouseMode = Input.MouseModeEnum.Visible;
		_player?.ClearInteractive();
		if (_player != null) { _player.onDamaged += OnPlayerDamaged; }
		_open = true;
		Visible = true;
		_watchedInventory = _player?.Inventory;
		if (_watchedInventory != null) { _watchedInventory.onChanged += Refresh; }
		// Spoilage and a removed job's refund change the stash out from under us.
		// Null at a camp with no stash.
		_stash = _campsite.Stash;
		if (_stash != null) { _stash.onChanged += Refresh; }
		bool worksQueue = WorksQueue();
		if (_queuePanel != null)
		{
			_queuePanel.Visible = worksQueue;
			if (worksQueue) { _queuePanel.Bind(_player, _campsite, station.WorldPosition); }
			_queuePanel.onChanged += Refresh;
		}
		ShowTabBar();
		OpenTab(start);
		_queuePanel?.CollectWaiting();
	}

	public void Close()
	{
		if (!_open)
		{
			return;
		}
		GameClient gameClient = _gameClient;
		TearDown();
		if (gameClient != null)
		{
			gameClient.InputSuppressed = false;
		}
		Input.MouseMode = Input.MouseModeEnum.Captured;
	}

	// Back to play so the player can react. The almanac may be layered over this
	// screen; closing it hands back here first (ReturnFromAlmanac).
	void OnPlayerDamaged()
	{
		if (!Visible)
		{
			_gameClient?.almanacScreen?.Close();
		}
		Close();
	}

	// A DoT killed the player while camping. The death / respawn flow now owns input
	// and the HUD — drop camp state and the UI without touching the input gate.
	void OnPlayerDied(Player player)
	{
		if (_open)
		{
			TearDown();
		}
	}

	void TearDown()
	{
		if (_player != null) { _player.onDamaged -= OnPlayerDamaged; }
		if (_watchedInventory != null) { _watchedInventory.onChanged -= Refresh; }
		if (_stash != null) { _stash.onChanged -= Refresh; }
		if (_queuePanel != null) { _queuePanel.onChanged -= Refresh; }
		CloseTab(_tab);
		_queuePanel?.Unbind();
		_open = false;
		Visible = false;
		if (_campfire != null)
		{
			_player?.ExitCamp();
			_gameClient?.camera?.SetCampMode(false);
		}
		if (_gameClient != null)
		{
			_gameClient.onPlayerDied -= OnPlayerDied;
		}
		_watchedInventory = null;
		_stash = null;
		_player = null;
		_campsite = null;
		_campfire = null;
	}

	// Repaint the shared inventory and whatever the open tab shows.
	void Refresh()
	{
		switch (_tab)
		{
			case ECampTab.Repair:
				_inventoryPanel?.Paint(_watchedInventory, _stash);
				_repairPanel?.Refresh();
				break;
			case ECampTab.Crafting:
				_inventoryPanel?.Paint(_watchedInventory, _stash);
				_craftingPanel?.Refresh();
				break;
			case ECampTab.Cooking:
				_inventoryPanel?.Paint(_watchedInventory, _stash);
				_cookingPanel?.Refresh();
				break;
			case ECampTab.Stash:
				// The stash is beside the inventory here, so it isn't a tab of it too.
				_inventoryPanel?.Paint(_watchedInventory);
				_stashPanel?.Refresh();
				break;
		}
	}

	// ---- Tabs ---------------------------------------------------------------------

	static ECampService ServiceOf(ECampTab tab) => tab switch
	{
		ECampTab.Crafting => ECampService.Crafting,
		ECampTab.Cooking => ECampService.Cooking,
		ECampTab.Repair => ECampService.Repair,
		_ => ECampService.Stash,
	};

	Control LabelOf(ECampTab tab) => tab switch
	{
		ECampTab.Crafting => _craftingTab,
		ECampTab.Cooking => _cookingTab,
		ECampTab.Repair => _repairTab,
		_ => _stashTab,
	};

	static ECampTab TabOf(ECampService service) => service switch
	{
		ECampService.Crafting => ECampTab.Crafting,
		ECampService.Cooking => ECampTab.Cooking,
		ECampService.Repair => ECampTab.Repair,
		_ => ECampTab.Stash,
	};

	bool Offers(ECampTab tab) => _campsite != null && _campsite.Offers(ServiceOf(tab));

	// Whether any tab here queues work.
	bool WorksQueue()
	{
		for (int i = 0; i < TabCount; i++)
		{
			if (ServiceOf((ECampTab)i).WorksQueue() && Offers((ECampTab)i))
			{
				return true;
			}
		}
		return false;
	}

	static ECampTab FirstTab(CampsiteSimState campsite)
	{
		for (int i = 0; i < TabCount; i++)
		{
			if (campsite.Offers(ServiceOf((ECampTab)i)))
			{
				return (ECampTab)i;
			}
		}
		return default;
	}

	void ShowTabBar()
	{
		int offered = 0;
		for (int i = 0; i < TabCount; i++)
		{
			bool offers = Offers((ECampTab)i);
			Control label = LabelOf((ECampTab)i);
			if (label != null) { label.Visible = offers; }
			if (offers) { offered++; }
		}
		if (_tabLeftButtonHint != null) { _tabLeftButtonHint.Visible = offered > 1; }
		if (_tabRightButtonHint != null) { _tabRightButtonHint.Visible = offered > 1; }
	}

	// Step to the next tab on offer in `direction`.
	void CycleTab(int direction)
	{
		for (int step = 1; step < TabCount; step++)
		{
			var next = (ECampTab)(((int)_tab + direction * step + TabCount) % TabCount);
			if (Offers(next))
			{
				CloseTab(_tab);
				OpenTab(next);
				return;
			}
		}
	}

	void OpenTab(ECampTab tab)
	{
		_tab = tab;
		// Each tab shows the ones it has a use for.
		HideHint(_hintPrimary);
		HideHint(_hintSecondary);
		HideHint(_hintTertiary);
		HideHint(_hintQuaternary);
		HideHint(_hintQuinary);
		for (int i = 0; i < TabCount; i++)
		{
			Control label = LabelOf((ECampTab)i);
			if (label != null) { label.Modulate = (ECampTab)i == tab ? Colors.White : _inactiveTabModulate; }
		}
		switch (tab)
		{
			case ECampTab.Stash:
				_stashPanel?.Open(_player, _stash);
				break;
			case ECampTab.Crafting:
				_craftingPanel?.Open(_player, _queuePanel, _stash);
				break;
			case ECampTab.Cooking:
				_cookingPanel?.Open(_player, _queuePanel, _stash);
				break;
			case ECampTab.Repair:
				_repairPanel?.Open(_player, _queuePanel, _stash);
				break;
		}
		Refresh();
	}

	static void HideHint(ButtonHint hint)
	{
		if (hint != null) { hint.Visible = false; }
	}

	void CloseTab(ECampTab tab)
	{
		switch (tab)
		{
			case ECampTab.Stash:
				_stashPanel?.Close();
				break;
			case ECampTab.Crafting:
				_craftingPanel?.Close();
				break;
			case ECampTab.Cooking:
				_cookingPanel?.Close();
				break;
			case ECampTab.Repair:
				_repairPanel?.Close();
				break;
		}
		// The dimming was that tab's.
		_inventoryPanel?.DimUnless(_ => true);
	}

	// ---- Almanac ------------------------------------------------------------------

	// Open the almanac over the camp screen, keeping the player camped. The almanac
	// owns input gating while up; hide the camp UI (but stay _open) so our input
	// handlers step aside. Closing it invokes ReturnFromAlmanac.
	void OpenAlmanac()
	{
		if (_gameClient?.almanacScreen == null || _gameClient.almanacScreen.Visible)
		{
			return;
		}
		// Closed, not just hidden: ReturnFromAlmanac opens the tab afresh, and a
		// sub-screen left open would keep hearing input under the almanac.
		CloseTab(_tab);
		Visible = false;
		_gameClient.almanacScreen.Open(AlmanacScreen.EAlmanacTab.WorldMap, _gameClient, onClose: ReturnFromAlmanac);
	}

	// Almanac closed (via its own ui_cancel/Map) — it released the input gate on
	// the way out, so re-establish the camp gate, re-show the
	// camp UI, and re-bind the active tab to restore focus.
	void ReturnFromAlmanac()
	{
		if (!_open)
		{
			return;
		}
		if (_gameClient != null)
		{
			_gameClient.InputSuppressed = true;
		}
		Input.MouseMode = Input.MouseModeEnum.Visible;
		Visible = true;
		OpenTab(_tab);
	}

	// ---- Input --------------------------------------------------------------------

	// The Map action (back/Tab) opens the almanac. Handled in _Input rather than
	// _UnhandledInput because its Tab keybind is also Godot's ui_focus_next: the GUI
	// focus system consumes Tab during the GUI phase, before unhandled input runs, so
	// it would move control focus instead of reaching us. _Input runs ahead of that.
	// Only fires while the camp screen is the foreground modal (Visible is false
	// while the almanac is layered over it).
	public override void _Input(InputEvent e)
	{
		if (!_open || !Visible)
		{
			return;
		}
		if (e.IsActionPressed("Map"))
		{
			OpenAlmanac();
			GetViewport().SetInputAsHandled();
		}
	}

	public override void _UnhandledInput(InputEvent e)
	{
		if (!_open || !Visible)
		{
			return;
		}
		// The tab (a child) sees _UnhandledInput first and consumes ui_cancel
		// while it has an in-flight selection; a clean ui_cancel falls through to here.
		if (e.IsActionPressed("ui_cancel"))
		{
			Close();
			GetViewport().SetInputAsHandled();
		}
		else if (e.IsActionPressed("TabLeft"))
		{
			CycleTab(-1);
			GetViewport().SetInputAsHandled();
		}
		else if (e.IsActionPressed("TabRight"))
		{
			CycleTab(1);
			GetViewport().SetInputAsHandled();
		}
	}
}
