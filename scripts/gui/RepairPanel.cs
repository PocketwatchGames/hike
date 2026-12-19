using Godot;
using System.Collections.Generic;

// The camp screen's Repair tab: repairs and salvages the items in the screen's own
// inventory, dimming everything that can't be repaired. It shows nothing itself;
// CampScreen hands it the widgets it works through and repaints it.
//
// A repair takes in-world time, so it goes into the station's job queue, shared
// with crafting. Its cost is paid when it is queued, from the maker's carried
// materials, then the stash, and the gear is then handed over by CraftQueuePanel.
// Salvage goes to
// the maker's inventory instead, dropping at their feet what doesn't fit.
//
// On an item slot:
//   A  — queue a repair of the focused gear to full (GearState.ComposeRepairCost
//        and ComposeRepairHours, shown in the info panel). Always known.
//   X  — salvage it into the inventory, when it can be salvaged. A tap salvages
//        one unit; hold to choose how many.
// Nothing else is done to items here: using, equipping, moving and dropping them
// belong to the inventory screen.
[GlobalClass]
public partial class RepairPanel : Container
{
	// How long Salvage must be held on a stack to choose how many.
	[Export(PropertyHint.Range, "0.1,3,0.05")] private float _holdSeconds = 0.5f;

	// The host's, shared between its tabs (BindShared).
	InventoryPanel _inventoryPanel;
	ItemInfoPanel _itemInfoPanel;
	ItemCountPanel _countPanel;
	ButtonHint _hintRepair;
	ButtonHint _hintSalvage;

	const string RepairAction = "ui_select";
	const string SalvageAction = "MenuSecondary";

	Player _maker;
	CraftQueuePanel _queue;
	ItemGrid _stash;

	// The item slot under the cursor: its grid and its index there. Null grid while
	// focus is elsewhere.
	IItemGrid _focusedGrid;
	int _focusedIndex = -1;
	readonly PolledHold _salvage = new(SalvageAction);

	public override void _Ready()
	{
		Visible = false;
	}

	public void BindShared(InventoryPanel inventory, ItemInfoPanel info, ItemCountPanel count, ButtonHint primary, ButtonHint secondary)
	{
		_inventoryPanel = inventory;
		_itemInfoPanel = info;
		_countPanel = count;
		_hintRepair = primary;
		_hintSalvage = secondary;
	}

	// The host paints the inventory and calls Refresh right after.
	public void Open(Player player, CraftQueuePanel queue, ItemGrid stash)
	{
		_maker = player;
		_queue = queue;
		_stash = stash;
		if (_inventoryPanel != null)
		{
			_inventoryPanel.onGridSlotFocused += OnItemFocused;
			_inventoryPanel.onGridSlotButtonUp += OnItemPressed;
			_inventoryPanel.onTabChanged += DimUnrepairable;
			_inventoryPanel.onTabsFocused += ClearFocused;
		}
		GetViewport().GuiFocusChanged += OnFocusChanged;
		_salvage.Arm(_hintSalvage);
		Visible = true;
		// Deferred: GrabFocus needs the slot visible-in-tree.
		Callable.From(ApplyInitialFocus).CallDeferred();
	}

	public void Close()
	{
		if (!Visible)
		{
			return;
		}
		if (_inventoryPanel != null)
		{
			_inventoryPanel.onGridSlotFocused -= OnItemFocused;
			_inventoryPanel.onGridSlotButtonUp -= OnItemPressed;
			_inventoryPanel.onTabChanged -= DimUnrepairable;
			_inventoryPanel.onTabsFocused -= ClearFocused;
		}
		GetViewport().GuiFocusChanged -= OnFocusChanged;
		_countPanel?.Dismiss();
		ClearFocused();
		_stash = null;
		_queue = null;
		_maker = null;
		Visible = false;
	}

	// Whatever the player was already on in the inventory, else the first repairable
	// piece, else the first item, else the first slot.
	void ApplyInitialFocus()
	{
		if (Visible && _inventoryPanel != null && !_inventoryPanel.RaiseFocused())
		{
			(_inventoryPanel.FirstWhere(IsRepairable) ?? _inventoryPanel.FirstOccupied() ?? _inventoryPanel.FirstSlot())?.GrabFocus();
		}
	}

	// The inventory was repainted, or the queue or stash changed.
	public void Refresh()
	{
		DimUnrepairable();
		if (_focusedGrid != null)
		{
			ShowFocused();
		}
	}

	void DimUnrepairable() => _inventoryPanel?.DimUnless(IsRepairable);

	static bool IsRepairable(ItemState item) => item is GearState { IsRepairable: true };

	// ---- Focus ----------------------------------------------------------------

	void OnItemFocused(IItemGrid grid, int index, ItemSlotPanel _) => SetFocused(grid, index);

	void OnItemPressed(IItemGrid grid, int index, ItemSlotPanel _) => Repair();

	void ClearFocused() => SetFocused(null, -1);

	// Focus left for something that isn't ours, such as the queue.
	void OnFocusChanged(Control focus)
	{
		if (_focusedGrid != null && _inventoryPanel?.IsAncestorOf(focus) != true)
		{
			ClearFocused();
		}
	}

	void SetFocused(IItemGrid grid, int index)
	{
		_focusedGrid = grid;
		_focusedIndex = index;
		_salvage.Reset(_hintSalvage);
		ShowFocused();
	}

	ItemState FocusedItem() => _focusedGrid?.At(_focusedIndex);

	// The focused item, with what its repair costs and what it salvages into.
	void ShowFocused()
	{
		ItemState item = FocusedItem();
		// Shown whenever the item has yields, even while a missing tool blocks the salvage.
		var yields = item?.data is { IsSalvageable: true } data ? data.salvage : null;
		if (item is GearState { IsRepairable: true } gear)
		{
			_itemInfoPanel?.SetItem(item, reagents: gear.ComposeRepairCost(), hours: RepairHours(gear), salvage: yields, repair: true);
		}
		else
		{
			_itemInfoPanel?.SetItem(item, salvage: yields);
		}
		// Repair is shown even when it can't be queued; a press then announces why.
		_hintRepair?.ShowHint(RepairAction, IsRepairable(item) ? Loc.Get(Loc.Keys.item_repair) : null);
		_hintSalvage?.ShowHint(SalvageAction, CanSalvage(item) ? Loc.Get(Loc.Keys.item_salvage) : null);
	}

	bool PickerOpen => _countPanel != null && _countPanel.IsOpen;

	// ---- Repair ----------------------------------------------------------------

	// How long the repair takes when the maker queues it (EStat.CraftTime).
	double RepairHours(GearState gear) => gear.ComposeRepairHours(_maker?.ComposeStat(EStat.CraftTime) ?? 1f);

	// Pay for the focused piece's repair and put it on the station until it is done.
	void Repair()
	{
		if (PickerOpen || _maker == null || _queue == null || FocusedItem() is not GearState { IsRepairable: true } gear)
		{
			return;
		}
		if (_queue.IsFull)
		{
			_queue.ShowAnnouncement(Loc.Get(Loc.Keys.craft_queue_full), gear.data?.inventorySprite);
			return;
		}
		var job = new CraftJob
		{
			gear = gear,
			hours = RepairHours(gear),
		};
		IItemGrid grid = _focusedGrid;
		int index = _focusedIndex;
		var spent = new List<SpentItem>();
		if (!_maker.SpendReagents(gear.ComposeRepairCost(), _stash, spent))
		{
			_queue.ShowAnnouncement(Loc.Get(Loc.Keys.item_repair_missing), gear.data?.inventorySprite);
			return;
		}
		job.paid.AddRange(spent);
		grid.Take(index, 1);
		_queue.Enqueue(job);
		_maker.Inventory.NotifyChanged();
	}

	// ---- Salvage ----------------------------------------------------------------

	bool CanSalvage(ItemState item) => item != null && ItemTransfer.CanSalvage(item, _maker);

	// Salvage `count` units into the maker's inventory, saying so when some of it
	// had to be dropped.
	void Salvage(IItemGrid grid, int index, int count)
	{
		if (ItemTransfer.Salvage(grid, index, count, _maker))
		{
			_queue?.ShowAnnouncement(Loc.Get(Loc.Keys.item_salvage_dropped), null);
		}
		_maker.Inventory?.NotifyChanged();
		_stash?.NotifyChanged();
	}

	// A tap salvages one unit; a hold on a stack asks how many.
	void TickSalvage(float delta)
	{
		ItemState item = FocusedItem();
		IItemGrid grid = _focusedGrid;
		int index = _focusedIndex;
		PolledHold.EResult salvage = _salvage.Tick(CanSalvage(item), delta, _holdSeconds, _hintSalvage);
		if (salvage == PolledHold.EResult.Hold && item.stackCount > 1)
		{
			_countPanel?.Open(item.stackCount, count => Salvage(grid, index, count), prompt: Loc.Get(Loc.Keys.item_salvage_how_many));
			return;
		}
		if (salvage != PolledHold.EResult.None)
		{
			Salvage(grid, index, 1);
		}
	}

	public override void _Process(double delta)
	{
		if (_maker != null && IsVisibleInTree() && !PickerOpen)
		{
			TickSalvage((float)delta);
		}
	}
}
