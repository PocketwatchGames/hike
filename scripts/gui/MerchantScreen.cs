using Godot;
using System;
using System.Collections.Generic;

// Modal merchant + gifting screen: the member's inventory, a Give pile they stage
// offers in, and — when trading — the merchant's stock and a Get pile of what
// they ask for. Gift mode hides the merchant's two sides.
//
// The Give and Get piles only POINT at stacks: an offered item stays in the
// inventory (equipped, belted) and a requested one in the stock, greyed out while
// all of it is on the counter. Nothing moves until a commit.
// Trading is all this screen does — no equipping, using or dropping.
//   A  — send the stack across the trade: inventory <-> Give (offer / take
//        back), stock <-> Get (request / return). A greyed-out stack is taken
//        back from where it lies. Hold to send only some.
//        On the Trade / Gift button, press it.
//   B  — close the screen.
[GlobalClass]
public partial class MerchantScreen : Control
{
	// What the merchant says, typed out over the top of the screen, and the tab
	// above it naming them.
	[Export] private TypingText _merchantRemark;
	[Export] private Control _merchantNameTab;
	[Export] private Label _merchantNameLabel;
	// The containers hidden in gift mode.
	[Export] private Control _merchantInventoryPanel;
	[Export] private Control _getPanel;
	[Export] private Button _tradeButton;
	[Export] private InventoryPanel _inventoryPanel;
	[Export] private BackpackPanel _stockGrid;
	[Export] private BackpackPanel _giveGrid;
	[Export] private BackpackPanel _getGrid;
	[Export] private ItemCountPanel _countPanel;
	[Export] private ItemInfoPanel _itemInfoPanel;
	[Export] private ButtonHint _hintSend;
	[Export(PropertyHint.Range, "1,24,1")] private int _giveSlots = 3;
	[Export(PropertyHint.Range, "1,24,1")] private int _getSlots = 3;
	// The stock grid grows past this to fit a merchant with more stacks.
	[Export(PropertyHint.Range, "1,48,1")] private int _stockMinSlots = 9;
	// How long A must be held on a stack to choose how many to send.
	[Export(PropertyHint.Range, "0.1,3,0.05")] private float _holdSeconds = 0.5f;
	// A trade the merchant values at this many times what they hand over is
	// remarked on as generous rather than merely fair.
	[Export(PropertyHint.Range, "1,5,0.05")] private float _generousDealRatio = 1.5f;

	const string SendAction = "ui_select";

	enum ESide
	{
		None,
		// A slot of one of the member's grids — the backpack or a sack.
		Carried,
		Give,
		Stock,
		Get,
	}

	readonly struct Slot
	{
		public readonly ESide side;
		// The member's grid, for a Carried slot.
		public readonly IItemGrid grid;
		public readonly int index;

		public Slot(ESide side, int index, IItemGrid grid = null)
		{
			this.side = side;
			this.grid = grid;
			this.index = index;
		}

		public static readonly Slot None = new(ESide.None, -1);
		public bool IsNone => side == ESide.None;
		public bool Is(Slot other) => side == other.side && grid == other.grid && index == other.index;
	}

	// Stacks on the counter: each slot names a stack still held by its owner and how
	// many of its units are staged. A stack takes one slot however often it is added to.
	sealed class Pile
	{
		readonly ItemState[] _items;
		readonly int[] _counts;

		public Pile(int capacity)
		{
			_items = new ItemState[capacity];
			_counts = new int[capacity];
		}

		public IReadOnlyList<ItemState> Items => _items;
		public IReadOnlyList<int> Counts => _counts;
		public bool IsEmpty => Array.TrueForAll(_items, item => item == null);

		public ItemState At(int index) => index >= 0 && index < _items.Length ? _items[index] : null;

		public int CountOf(ItemState item)
		{
			int index = item != null ? Array.IndexOf(_items, item) : -1;
			return index >= 0 ? _counts[index] : 0;
		}

		// Stage `count` more units of `item`, up to all of it. False when nothing was
		// added: no free slot, or no units left to stage.
		public bool Add(ItemState item, int count)
		{
			int index = Array.IndexOf(_items, item);
			if (index < 0)
			{
				index = Array.IndexOf(_items, null);
			}
			count = Mathf.Min(count, item.stackCount - CountOf(item));
			if (index < 0 || count <= 0)
			{
				return false;
			}
			_items[index] = item;
			_counts[index] += count;
			return true;
		}

		public bool Remove(ItemState item, int count)
		{
			int index = item != null ? Array.IndexOf(_items, item) : -1;
			if (index < 0 || count <= 0)
			{
				return false;
			}
			SetCount(index, _counts[index] - count);
			return true;
		}

		// Let go of what its owner no longer holds, or holds fewer of (spoiled, spent).
		public void Reconcile(Func<ItemState, bool> held)
		{
			for (int i = 0; i < _items.Length; i++)
			{
				if (_items[i] != null)
				{
					SetCount(i, held(_items[i]) ? Mathf.Min(_counts[i], _items[i].stackCount) : 0);
				}
			}
		}

		public IEnumerable<(ItemState item, int count)> Staged()
		{
			for (int i = 0; i < _items.Length; i++)
			{
				if (_items[i] != null)
				{
					yield return (_items[i], _counts[i]);
				}
			}
		}

		void SetCount(int index, int count)
		{
			_counts[index] = Mathf.Max(0, count);
			if (_counts[index] == 0)
			{
				_items[index] = null;
			}
		}
	}

	Action _onClose;
	GameClient _gameClient;
	Player _player;
	Mob _merchant;
	bool _trading;
	// The moment the remark last spoke, so an unchanged appraisal isn't retyped.
	string _lastMoment;

	Pile _give;
	Pile _get;
	// The merchant's own stacks on sale (secret entries skipped), in display order.
	ItemGrid _stock;

	Slot _focused = Slot.None;

	// A held on a slot: where, for how long, and whether the hold already fired
	// (so its release isn't also a tap). A is the slot button's own press.
	Slot _sendPressed = Slot.None;
	float _sendHeld;
	bool _sendHoldFired;

	bool PickerOpen => _countPanel != null && _countPanel.IsOpen;

	public override void _Ready()
	{
		Visible = false;
		WirePanel(_stockGrid, ESide.Stock);
		WirePanel(_giveGrid, ESide.Give);
		WirePanel(_getGrid, ESide.Get);
		if (_inventoryPanel != null)
		{
			_inventoryPanel.onGridSlotFocused += (grid, index, _) => OnSlotFocused(new Slot(ESide.Carried, index, grid));
			_inventoryPanel.onGridSlotButtonDown += (grid, index, _) => OnSendDown(new Slot(ESide.Carried, index, grid));
			_inventoryPanel.onGridSlotButtonUp += (grid, index, _) => OnSendUp(new Slot(ESide.Carried, index, grid));
			_inventoryPanel.onTabChanged += ApplySlotStates;
			_inventoryPanel.onTabsFocused += () => OnSlotFocused(Slot.None);
		}
		if (_tradeButton != null)
		{
			_tradeButton.Pressed += OnTradeButtonPressed;
			_tradeButton.FocusEntered += OnTradeButtonFocused;
			_tradeButton.MouseEntered += OnTradeButtonMouseEntered;
		}
		_itemInfoPanel?.SetItem(null);
	}

	public override void _ExitTree()
	{
		if (_tradeButton != null)
		{
			_tradeButton.Pressed -= OnTradeButtonPressed;
			_tradeButton.FocusEntered -= OnTradeButtonFocused;
			_tradeButton.MouseEntered -= OnTradeButtonMouseEntered;
		}
		if (_player?.Inventory != null)
		{
			_player.Inventory.onChanged -= Refresh;
		}
	}

	void WirePanel(BackpackPanel panel, ESide side)
	{
		if (panel == null)
		{
			return;
		}
		panel.onSlotFocused += (index, _) => OnSlotFocused(new Slot(side, index));
		panel.onSlotButtonDown += (index, _) => OnSendDown(new Slot(side, index));
		panel.onSlotButtonUp += (index, _) => OnSendUp(new Slot(side, index));
	}

	public void Open(Player player, Mob merchant, bool trade = true, Action onClose = null)
	{
		_player = player;
		_merchant = merchant;
		_trading = trade;
		_onClose = onClose;
		_gameClient = GameClient.Current;
		if (_gameClient != null)
		{
			_gameClient.InputSuppressed = true;
		}
		Input.MouseMode = Input.MouseModeEnum.Visible;
		_player?.ClearInteractive();
		_give = new Pile(_giveSlots);
		_get = new Pile(_getSlots);
		PopulateStock();
		if (_player?.Inventory != null)
		{
			_player.Inventory.onChanged += Refresh;
		}
		ResetHold();
		UpdateMerchantName();
		if (_getPanel != null)
		{
			_getPanel.Visible = _trading;
		}
		if (_merchantInventoryPanel != null)
		{
			_merchantInventoryPanel.Visible = _trading;
		}
		Visible = true;
		Say(trade ? ShopMoment.GreetTrade : ShopMoment.GreetGift);
		Refresh();
		Callable.From(ApplyInitialFocus).CallDeferred();
	}

	public void Close()
	{
		if (!Visible)
		{
			return;
		}
		if (_player?.Inventory != null)
		{
			_player.Inventory.onChanged -= Refresh;
		}
		_countPanel?.Dismiss();
		_stockGrid?.ClearVisuals();
		_giveGrid?.ClearVisuals();
		_getGrid?.ClearVisuals();
		_inventoryPanel?.ClearSelectVisuals();
		Visible = false;
		if (_gameClient != null)
		{
			_gameClient.InputSuppressed = false;
		}
		Input.MouseMode = Input.MouseModeEnum.Captured;
		_focused = Slot.None;
		ResetHold();
		_give = null;
		_get = null;
		_stock = null;
		_merchant = null;
		_player = null;
		Action cb = _onClose;
		_onClose = null;
		cb?.Invoke();
	}

	// GrabFocus needs the slot visible-in-tree, hence deferred from Open.
	void ApplyInitialFocus()
	{
		if (!Visible)
		{
			return;
		}
		ItemSlotPanel start = _inventoryPanel?.FirstOccupied() ?? _inventoryPanel?.FirstSlot();
		start?.GrabFocus();
	}

	// ---- Sides -----------------------------------------------------------------

	ItemState ItemAt(Slot slot)
	{
		return slot.side switch
		{
			ESide.Carried => slot.grid?.At(slot.index),
			ESide.Give => _give?.At(slot.index),
			ESide.Stock => _stock?.At(slot.index),
			ESide.Get => _get?.At(slot.index),
			_ => null,
		};
	}

	// The pile a side's stacks are staged in.
	Pile PileOf(ESide side)
	{
		return side switch
		{
			ESide.Carried or ESide.Give => _give,
			ESide.Stock or ESide.Get => _get,
			_ => null,
		};
	}

	// Whether Send takes the stack off the counter: from its pile, or from where it
	// lies greyed out because all of it is staged.
	bool Unstages(Slot slot)
	{
		return slot.side is ESide.Give or ESide.Get || IsFullyStaged(PileOf(slot.side), ItemAt(slot));
	}

	static bool IsFullyStaged(Pile pile, ItemState item)
	{
		return pile != null && item != null && pile.CountOf(item) >= item.stackCount;
	}

	// Something the merchant wanted for themselves: on show in their stock, but
	// not to be had at any price.
	bool IsNotForSale(ESide side, ItemState item)
	{
		return side == ESide.Stock && item != null && _merchant != null && _merchant.Wants(item.data);
	}

	// How many units Send can move from the slot.
	int SendableCount(Slot slot)
	{
		ItemState item = ItemAt(slot);
		Pile pile = PileOf(slot.side);
		if (item == null || pile == null || IsNotForSale(slot.side, item))
		{
			return 0;
		}
		int staged = pile.CountOf(item);
		return Unstages(slot) ? staged : item.stackCount - staged;
	}

	// ---- Focus -----------------------------------------------------------------

	void OnSlotFocused(Slot slot)
	{
		_focused = slot;
		_itemInfoPanel?.SetItem(ItemAt(slot));
		UpdateHints();
	}

	void OnTradeButtonFocused()
	{
		_focused = Slot.None;
		_itemInfoPanel?.SetItem(null);
		UpdateHints();
	}

	void OnTradeButtonMouseEntered()
	{
		_tradeButton?.GrabFocus();
	}

	// ---- A: send across the trade ----------------------------------------------

	void OnSendDown(Slot slot)
	{
		_sendPressed = slot;
		_sendHeld = 0f;
		_sendHoldFired = false;
	}

	void OnSendUp(Slot slot)
	{
		Slot pressed = _sendPressed;
		bool fired = _sendHoldFired;
		_sendPressed = Slot.None;
		_sendHoldFired = false;
		_hintSend?.SetProgress(0f);
		ItemState item = ItemAt(slot);
		// Dragging off the pressed slot before letting go reads as a cancel.
		if (fired || PickerOpen || !pressed.Is(slot) || item == null)
		{
			return;
		}
		Send(slot, SendableCount(slot));
	}

	void TickSendHold(float dt)
	{
		if (_sendPressed.IsNone || _sendHoldFired)
		{
			return;
		}
		ItemState item = ItemAt(_sendPressed);
		if (item == null)
		{
			return;
		}
		_sendHeld += dt;
		_hintSend?.SetProgress(Mathf.Clamp(_sendHeld / _holdSeconds, 0f, 1f));
		if (_sendHeld < _holdSeconds)
		{
			return;
		}
		_sendHoldFired = true;
		_hintSend?.SetProgress(0f);
		Slot slot = _sendPressed;
		int sendable = SendableCount(slot);
		if (sendable <= 1)
		{
			Send(slot, sendable);
			return;
		}
		_countPanel?.Open(sendable, count => Send(slot, count), prompt: Loc.Get(Loc.Keys.stash_send_how_many));
	}

	// A sack goes over the counter empty, or not at all — its contents would be
	// traded away unvalued.
	bool RefuseFilledSack(ItemState item)
	{
		if (!SackState.IsFilled(item))
		{
			return false;
		}
		Say(ShopMoment.EmptySack);
		return true;
	}

	void Send(Slot slot, int count)
	{
		ItemState item = ItemAt(slot);
		Pile pile = PileOf(slot.side);
		bool sent = false;
		if (item != null && pile != null && count > 0)
		{
			if (Unstages(slot))
			{
				sent = pile.Remove(item, count);
			}
			else if (pile != _give || !RefuseFilledSack(item))
			{
				sent = pile.Add(item, count);
			}
		}
		if (sent)
		{
			RemarkOnOffer();
		}
		Refresh();
	}

	// The merchant appraises the deal as it now stands on the counter, not the
	// move that got it there. A line already being said is not restarted.
	void RemarkOnOffer()
	{
		string moment = AppraiseOffer();
		if (moment != null && moment != _lastMoment)
		{
			Say(moment);
		}
	}

	string AppraiseOffer()
	{
		if (_merchant == null || _give == null)
		{
			return null;
		}
		bool giving = !_give.IsEmpty;
		bool getting = _get != null && !_get.IsEmpty;
		if (!giving && !getting)
		{
			return ShopMoment.TakeBack;
		}
		if (getting)
		{
			if (!giving)
			{
				return ShopMoment.PickStock;
			}
			// The same comparison CommitTrade refuses on.
			float giveValue = _merchant.CalculatePersonalValue(_give.Staged());
			float getValue = RequestedValue();
			if (RefusesTrade(giveValue, getValue))
			{
				return ShopMoment.DealBad;
			}
			return giveValue >= getValue * _generousDealRatio ? ShopMoment.DealGenerous : ShopMoment.DealFair;
		}
		int offered = 0;
		int acceptable = 0;
		foreach ((ItemState item, int count) in _give.Staged())
		{
			offered += count;
			acceptable += _merchant.AcceptableUnits(item.data, count);
		}
		if (acceptable == 0)
		{
			return ShopMoment.OfferUnwanted;
		}
		if (acceptable < offered)
		{
			return ShopMoment.OfferPartial;
		}
		return _trading ? ShopMoment.OfferTrade : ShopMoment.OfferGift;
	}

	// ---- Input / tick ----------------------------------------------------------

	public override void _Process(double delta)
	{
		if (!Visible || _player == null || PickerOpen)
		{
			return;
		}
		TickSendHold((float)delta);
	}

	public override void _UnhandledInput(InputEvent e)
	{
		if (!Visible)
		{
			return;
		}
		if (e.IsActionPressed("ui_cancel") && !PickerOpen)
		{
			Close();
			GetViewport().SetInputAsHandled();
		}
	}

	void ResetHold()
	{
		_sendPressed = Slot.None;
		_sendHeld = 0f;
		_sendHoldFired = false;
		_hintSend?.SetProgress(0f);
	}

	// ---- Merchant remark -------------------------------------------------------

	// The conversation's name once the party knows it, its description until
	// then; a merchant with no conversation goes by its species' name.
	void UpdateMerchantName()
	{
		if (_merchantNameTab == null || _merchantNameLabel == null)
		{
			return;
		}
		ConversationData conversation = _merchant?.SimState?.Conversation;
		string name;
		if (conversation != null)
		{
			StringName key = conversation.SpeakerLocKey(_gameClient?.Sim?.WorldState?.SimState);
			name = key != null ? Loc.Get(key) : null;
		}
		else
		{
			name = _merchant?.mobData?.displayName.ToString();
		}
		_merchantNameLabel.Text = name ?? string.Empty;
		_merchantNameTab.Visible = !string.IsNullOrEmpty(name);
	}

	// Types the merchant's line for a ShopMoment: their own sheet row, else
	// SimData.merchantDefaults'.
	void Say(string moment)
	{
		_lastMoment = moment;
		ConversationData defaults = _gameClient?.Sim?.SimData?.merchantDefaults;
		StringName key = ConversationData.ShopLineKey(_merchant?.SimState?.Conversation, defaults, moment);
		if (key == null)
		{
			GD.PushError($"MerchantScreen: no line for shop moment '{moment}' - add a 'shop:{moment}' row to resources/data/worlds/default_world/conversations/merchant.tsv.");
			_merchantRemark?.Begin(null);
			return;
		}
		_merchantRemark?.Begin(LanguageText.RenderBbcode(Loc.Get(key), _merchant?.SpokenLanguage, _player));
	}

	// ---- Trade / Gift button ---------------------------------------------------

	bool IsGiftCommit()
	{
		return _give != null && !_give.IsEmpty && (_get == null || _get.IsEmpty);
	}

	void OnTradeButtonPressed()
	{
		if (PickerOpen)
		{
			return;
		}
		if (IsGiftCommit())
		{
			CommitGift();
		}
		else
		{
			CommitTrade();
		}
	}

	void CommitGift()
	{
		if (_give.IsEmpty)
		{
			Say(ShopMoment.GiftNothingOffered);
			return;
		}
		if (_merchant == null)
		{
			return;
		}
		if (!_merchant.HasReciprocableGift(_player) && !OffersWanted())
		{
			Say(ShopMoment.GiftNothingToReturn);
			return;
		}
		List<ItemState> accepted = TakeAcceptableFromGive(out bool anyLeftover, out float loyaltyGained);
		if (accepted.Count == 0)
		{
			Say(ShopMoment.GiftNoneAccepted);
			return;
		}
		List<LoyaltyGiftState> awarded = _merchant.AcceptGift(accepted, loyaltyGained, _player);
		ApplyAwardedGifts(awarded);
		AddSoldItemsToMerchantInventory(accepted);
		PopulateStock();
		if (awarded.Count > 0)
		{
			Say(ShopMoment.GiftRewarded);
		}
		else if (anyLeftover)
		{
			Say(ShopMoment.GiftPartial);
		}
		else
		{
			Say(ShopMoment.GiftThanks);
		}
		Refresh();
		ReportGiven(accepted);
	}

	// A wanted item is taken even by a merchant with nothing left to give back.
	bool OffersWanted()
	{
		foreach ((ItemState item, int _) in _give.Staged())
		{
			if (_merchant.Wants(item.data))
			{
				return true;
			}
		}
		return false;
	}

	// Last thing a commit does: the world script may react by closing this
	// screen and opening a conversation (WorldScriptApi.OpenConversation).
	void ReportGiven(List<ItemState> accepted)
	{
		if (accepted == null || accepted.Count == 0 || _merchant == null)
		{
			return;
		}
		Sim sim = _player?.Sim;
		string name = sim?.EntityName(_merchant);
		if (string.IsNullOrEmpty(name))
		{
			return;
		}
		var items = new List<ItemData>();
		foreach (ItemState state in accepted)
		{
			if (state?.data != null && !items.Contains(state.data))
			{
				items.Add(state.data);
			}
		}
		sim.DispatchItemsGiven(name, items);
	}

	void CommitTrade()
	{
		if (_give.IsEmpty && _get.IsEmpty)
		{
			Say(ShopMoment.TradeNothing);
			return;
		}
		if (_merchant == null)
		{
			return;
		}
		float giveValue = _merchant.CalculatePersonalValue(_give.Staged());
		float getValue = RequestedValue();
		if (RefusesTrade(giveValue, getValue))
		{
			Say(ShopMoment.TradeRefused);
			return;
		}
		List<ItemState> accepted = TakeAcceptableFromGive(out _, out _);
		foreach (ItemState received in TakeRequestedFromStock())
		{
			int initial = received.stackCount;
			// Acquire, as a pickup does: gear whose equip slot is empty goes on.
			int added = _player?.Inventory?.Acquire(received) ?? 0;
			if (added < initial)
			{
				DropAtMerchant(received);
			}
		}
		float loyaltyGained = giveValue - getValue;
		List<LoyaltyGiftState> awarded = _merchant.AcceptGift(accepted, loyaltyGained, _player);
		ApplyAwardedGifts(awarded);
		AddSoldItemsToMerchantInventory(accepted);
		PopulateStock();
		Say(awarded.Count > 0 ? ShopMoment.TradeDoneGift : ShopMoment.TradeDone);
		Refresh();
		ReportGiven(accepted);
	}

	// An even trade is accepted. An offer worth nothing to the merchant never is,
	// or stock they put no value on would be free.
	static bool RefusesTrade(float giveValue, float getValue)
	{
		return giveValue <= 0f || getValue > giveValue;
	}

	float RequestedValue()
	{
		float value = 0f;
		foreach ((ItemState item, int count) in _get.Staged())
		{
			value += _merchant.PerUnitValue(item.data) * count;
		}
		return value;
	}

	// Take out of the inventory every offered unit the merchant will accept; the
	// rest stays offered for the player to take back.
	List<ItemState> TakeAcceptableFromGive(out bool anyLeftover, out float loyaltyGained)
	{
		anyLeftover = false;
		loyaltyGained = 0f;
		var taking = new List<(ItemState item, int count)>();
		foreach ((ItemState item, int count) in _give.Staged())
		{
			int units = _merchant.AcceptableUnits(item.data, count);
			if (units < count)
			{
				anyLeftover = true;
			}
			if (units > 0)
			{
				loyaltyGained += _merchant.PerUnitValue(item.data) * units;
				taking.Add((item, units));
			}
		}
		// Off the counter first: the take repaints this screen.
		foreach ((ItemState item, int count) in taking)
		{
			_give.Remove(item, count);
		}
		return _player?.Inventory?.TakeAll(taking) ?? new List<ItemState>();
	}

	// Take everything requested out of the merchant's inventory.
	List<ItemState> TakeRequestedFromStock()
	{
		var taken = new List<ItemState>();
		foreach ((ItemState item, int count) in new List<(ItemState item, int count)>(_get.Staged()))
		{
			_get.Remove(item, count);
			if (count < item.stackCount)
			{
				taken.Add(item.SplitOff(count));
				continue;
			}
			_merchant.Inventory.RemoveAll(entry => entry?.item == item);
			taken.Add(item);
		}
		// The bought stacks are the player's now; the stock must stop showing them.
		PopulateStock();
		return taken;
	}

	void ApplyAwardedGifts(List<LoyaltyGiftState> awarded)
	{
		if (awarded == null || awarded.Count == 0 || _player == null)
		{
			return;
		}
		GameClient gc = GameClient.Current;
		foreach (LoyaltyGiftState gift in awarded)
		{
			if (gift == null)
			{
				continue;
			}
			if (gift.item != null)
			{
				// Ejected like a chest's contents, not handed into the backpack: the
				// world pickup is where a scroll or potion does its real work.
				ItemState state = gift.item;
				ItemData given = state.data;
				if (_merchant != null)
				{
					_player.Sim?.EjectLoot(new List<ItemState> { state }, _merchant.GlobalPosition + Vector3.Up);
				}
				gc?.Announce(new Announcement
				{
					type = EAnnouncementType.GiftReceived,
					title = "Gift Received",
					subtitle = given.displayName.ToString(),
					icon = given.inventorySprite,
				});
			}
		}
	}

	void DropAtMerchant(ItemState item)
	{
		if (item == null || item.stackCount <= 0 || _merchant == null || _player?.Sim == null)
		{
			return;
		}
		Vector3 basePos = _merchant.GlobalPosition + Vector3.Up * 0.5f;
		Vector3 offset = new Vector3((GD.Randf() - 0.5f) * 0.6f, 0f, (GD.Randf() - 0.5f) * 0.6f);
		Vector3 impulse = new Vector3((GD.Randf() - 0.5f) * 2f, 1.5f, (GD.Randf() - 0.5f) * 2f);
		_player.Sim.DropItem(item, basePos + offset, impulse, requireInteract: true);
	}

	// ---- Merchant stock -----------------------------------------------------------

	void PopulateStock()
	{
		var items = new List<ItemState>();
		if (_merchant?.Inventory != null)
		{
			foreach (MobInventoryItem entry in _merchant.Inventory)
			{
				if (entry == null || entry.secret || entry.item?.data == null || entry.item.stackCount <= 0)
				{
					continue;
				}
				items.Add(entry.item);
			}
		}
		_stock = new ItemGrid(Mathf.Max(_stockMinSlots, items.Count));
		for (int i = 0; i < items.Count; i++)
		{
			_stock[i] = items[i];
		}
	}

	void AddSoldItemsToMerchantInventory(IList<ItemState> sold)
	{
		if (_merchant?.Inventory == null || sold == null)
		{
			return;
		}
		foreach (ItemState taken in sold)
		{
			if (taken?.data == null || taken.stackCount <= 0)
			{
				continue;
			}
			int remaining = taken.stackCount;
			if (taken.data.IsStackable)
			{
				foreach (MobInventoryItem entry in _merchant.Inventory)
				{
					if (remaining <= 0)
					{
						break;
					}
					if (entry?.item?.data != taken.data || entry.secret)
					{
						continue;
					}
					int space = entry.item.RemainingStackSpace();
					if (space <= 0)
					{
						continue;
					}
					int moved = Mathf.Min(space, remaining);
					entry.item.AddUnits(moved, 0);
					remaining -= moved;
				}
			}
			if (remaining > 0)
			{
				ItemState fresh = taken.data.CreateState();
				fresh.SetCount(remaining);
				_merchant.Inventory.Add(new MobInventoryItem
				{
					item = fresh,
					loyaltyCost = 0f,
					secret = false,
				});
			}
		}
	}

	// ---- Repaint -----------------------------------------------------------------

	void Refresh()
	{
		// An offered sack something has since landed in is no longer tradeable.
		_give?.Reconcile(item => _player?.Inventory?.Contains(item) == true && !SackState.IsFilled(item));
		_get?.Reconcile(item => _stock.IndexOf(item) >= 0);
		_stockGrid?.Refresh(_stock?.Slots);
		_giveGrid?.Refresh(_give?.Items, _give?.Counts);
		_getGrid?.Refresh(_get?.Items, _get?.Counts);
		_inventoryPanel?.Paint(_player?.Inventory);
		ApplySlotStates();
		_itemInfoPanel?.SetItem(ItemAt(_focused));
		if (_tradeButton != null)
		{
			_tradeButton.Text = IsGiftCommit() ? "Gift" : "Trade";
		}
		UpdateHints();
	}

	// What a pile does to the stacks it points at, which the plain repaint doesn't
	// know: one staged whole is greyed out, one staged in part shows what is left.
	void ApplySlotStates()
	{
		ApplySlotStates(_inventoryPanel?.GridPanel, _give);
		ApplySlotStates(_stockGrid, _get);
		if (_stockGrid == null)
		{
			return;
		}
		foreach (ItemSlotPanel slot in _stockGrid.EnumerateSlots())
		{
			slot.SetUnavailable(IsNotForSale(ESide.Stock, slot.Item));
		}
	}

	static void ApplySlotStates(BackpackPanel panel, Pile pile)
	{
		if (panel == null)
		{
			return;
		}
		foreach (ItemSlotPanel slot in panel.EnumerateSlots())
		{
			ItemState item = slot.Item;
			int staged = pile?.CountOf(item) ?? 0;
			bool whole = IsFullyStaged(pile, item);
			slot.SetDimmed(whole);
			if (staged > 0 && !whole)
			{
				slot.SetItem(item, item.stackCount - staged);
			}
		}
	}

	void UpdateHints()
	{
		string label;
		if (_focused.IsNone)
		{
			// On the Trade / Gift button, A presses it.
			bool onButton = _tradeButton != null && _tradeButton.HasFocus();
			label = onButton ? _tradeButton.Text : null;
		}
		else
		{
			label = SendableCount(_focused) > 0 ? SendVerb(_focused) : null;
		}
		ShowHint(_hintSend, SendAction, label);
	}

	string SendVerb(Slot slot)
	{
		bool unstages = Unstages(slot);
		if (slot.side is ESide.Stock or ESide.Get)
		{
			return Loc.Get(unstages ? Loc.Keys.merchant_return : Loc.Keys.merchant_request);
		}
		return Loc.Get(unstages ? Loc.Keys.merchant_take_back : Loc.Keys.merchant_offer);
	}

	// A null label hides the hint.
	static void ShowHint(ButtonHint hint, string action, string label)
	{
		if (hint == null)
		{
			return;
		}
		hint.Visible = label != null;
		if (label != null)
		{
			hint.SetHint(action, label);
		}
	}
}
