using System;
using Godot;

// The mend stone's screen: the player's inventory with everything that can't be
// repaired greyed out. Highlighting a repairable piece shows its info panel and
// the Repair hint; A picks it, which closes the screen and hands it to the stone.
// ui_cancel leaves without spending the stone. The world keeps running under it,
// so taking damage closes it. GameClient.OpenMendScreen owns the input gate.
//
// Keep the info column over the screen's center: the cursor is freed there, and
// an item slot under it would take the opening focus.
[GlobalClass]
public partial class MendScreen : Control
{
	[Export] InventoryPanel _inventoryPanel;
	[Export] ItemInfoPanel _itemInfoPanel;
	[Export] ButtonHint _hintRepair;
	[Export] ButtonHint _hintBack;

	const string RepairAction = "ui_select";
	const string BackAction = "ui_cancel";

	Player _player;
	Inventory _inventory;
	Action<GearState> _onPicked;
	Action _onClosed;

	// The slot under the cursor. Null grid while focus is on the tabs.
	IItemGrid _focusedGrid;
	int _focusedIndex = -1;

	public override void _Ready()
	{
		Visible = false;
		if (_inventoryPanel != null)
		{
			_inventoryPanel.onGridSlotFocused += (grid, index, _) => SetFocused(grid, index);
			_inventoryPanel.onGridSlotButtonUp += (grid, index, _) => Pick(grid.At(index));
			_inventoryPanel.onTabChanged += DimUnrepairable;
			_inventoryPanel.onTabsFocused += () => SetFocused(null, -1);
		}
		SetFocused(null, -1);
	}

	public override void _ExitTree()
	{
		Unbind();
	}

	// `onPicked` gets the piece to repair; `onClosed` runs however the screen
	// closes, except when the player dies: the death flow owns input then.
	public void Open(Player player, Action<GearState> onPicked, Action onClosed)
	{
		_player = player;
		_inventory = player.Inventory;
		_onPicked = onPicked;
		_onClosed = onClosed;
		_player.onDamaged += Close;
		if (_inventory != null)
		{
			_inventory.onChanged += Refresh;
		}
		if (GameClient.Current != null)
		{
			GameClient.Current.onPlayerDied += OnPlayerDied;
		}
		_hintBack?.SetHint(BackAction, Loc.Get(Loc.Keys.mend_back));
		SetFocused(null, -1);
		Refresh();
		Visible = true;
		// Deferred: GrabFocus needs the slot visible-in-tree.
		Callable.From(ApplyInitialFocus).CallDeferred();
	}

	void Close()
	{
		if (!Visible)
		{
			return;
		}
		Action closed = _onClosed;
		TearDown();
		closed?.Invoke();
	}

	void OnPlayerDied(Player player) => TearDown();

	void TearDown()
	{
		Unbind();
		SetFocused(null, -1);
		_inventoryPanel?.ClearSelectVisuals();
		Visible = false;
	}

	void Unbind()
	{
		if (_player != null)
		{
			_player.onDamaged -= Close;
		}
		if (_inventory != null)
		{
			_inventory.onChanged -= Refresh;
		}
		if (GameClient.Current != null)
		{
			GameClient.Current.onPlayerDied -= OnPlayerDied;
		}
		_player = null;
		_inventory = null;
		_onPicked = null;
		_onClosed = null;
	}

	void ApplyInitialFocus()
	{
		if (Visible)
		{
			(_inventoryPanel?.FirstWhere(IsRepairable) ?? _inventoryPanel?.FirstOccupied() ?? _inventoryPanel?.FirstSlot())?.GrabFocus();
		}
	}

	void Refresh()
	{
		_inventoryPanel?.Paint(_inventory);
		DimUnrepairable();
		ShowFocused();
	}

	void DimUnrepairable() => _inventoryPanel?.DimUnless(IsRepairable);

	static bool IsRepairable(ItemState item) => item is GearState { IsRepairable: true };

	void SetFocused(IItemGrid grid, int index)
	{
		_focusedGrid = grid;
		_focusedIndex = index;
		ShowFocused();
	}

	void ShowFocused()
	{
		ItemState item = _focusedGrid?.At(_focusedIndex);
		bool repairable = IsRepairable(item);
		_itemInfoPanel?.SetItem(repairable ? item : null);
		_hintRepair?.ShowHint(RepairAction, repairable ? Loc.Get(Loc.Keys.item_repair) : null);
	}

	void Pick(ItemState item)
	{
		if (!Visible || item is not GearState { IsRepairable: true } gear)
		{
			return;
		}
		Action<GearState> picked = _onPicked;
		Close();
		picked?.Invoke(gear);
	}

	public override void _UnhandledInput(InputEvent e)
	{
		if (Visible && e.IsActionPressed(BackAction))
		{
			Close();
			GetViewport().SetInputAsHandled();
		}
	}
}
