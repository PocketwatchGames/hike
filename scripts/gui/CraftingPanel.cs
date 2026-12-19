using Godot;
using Godot.Collections;
using System.Collections.Generic;

// The camp screen's Crafting tab, and its Cooking tab (_cooking), which differ only
// in the recipes they make (RecipeData.cooked): the experiment slots with their
// Craft button, and the learned recipes, beside the screen's own inventory — in
// which everything but materials is dimmed. CampScreen hands it the widgets it
// shares with the other tabs and repaints it.
//
// Crafting takes in-world time, so it goes into the station's job queue, shared
// with repairs. A job's cost is paid when it is queued — from the maker's carried
// materials, then the stash — so what is affordable already leaves out everything
// queued. What the queue finishes is handed over by CraftQueuePanel.
//
// An instant recipe (RecipeData.IsInstant, the basic meals) skips the queue: it is
// made on the spot, full queue or not, and handed to the maker.
//
// A recipe is learned by experimenting: stage materials in the experiment slots
// and press Craft. A match (Recipes.TryMatch) teaches the recipe and crafts it,
// paid with them. Anything else is wasted.
// Whatever is still staged goes back when the tab closes.
//
// On a recipe:      A  — craft it. Only learned recipes are listed.
// On an experiment slot: A — take one unit back.
// On an item slot:  A  — stage one unit of a material for an experiment.
[GlobalClass]
public partial class CraftingPanel : Container
{
	// Makes the cooked recipes, rather than all the others.
	[Export] private bool _cooking;
	// The staged materials of an experiment, one panel per staging slot.
	[Export] private Array<ItemSlotPanel> _experimentSlots;
	// Tries the staged materials against every recipe made here.
	[Export] private Button _experimentButton;
	[Export] private Control _recipeButtonContainer;
	[Export] private Label _noRecipesLabel;
	[Export] private PackedScene _recipeButtonScene;

	const string PrimaryHintAction = "ui_select";

	// The host's, shared between its tabs (BindShared).
	InventoryPanel _inventoryPanel;
	ItemInfoPanel _itemInfoPanel;
	// The A button hint: Craft on a recipe or the experiment button, Remove on a
	// staged material, Add on a material.
	ButtonHint _buttonHintPrimary;

	Player _maker;
	CraftQueuePanel _queue;
	ItemGrid _stash;

	// The item slot under the cursor — in one of the maker's grids, the stash or the
	// experiment. Null grid while focus is elsewhere.
	IItemGrid _focusedGrid;
	int _focusedIndex = -1;
	// The recipe under the cursor, when it isn't an item slot.
	ItemData _focusedRecipe;
	bool _experimentButtonFocused;
	// The materials staged for an experiment, detached from the maker's items
	// until Craft spends them or they go back. One slot per experiment panel.
	ItemGrid _experiment;
	// Diff-rebuilt so the focused recipe button survives a refresh.
	readonly System.Collections.Generic.Dictionary<ItemData, Button> _recipeButtons = new();

	public override void _Ready()
	{
		Visible = false;
		int count = _experimentSlots?.Count ?? 0;
		_experiment = new ItemGrid(count);
		for (int i = 0; i < count; i++)
		{
			ItemSlotPanel panel = _experimentSlots[i];
			if (panel == null)
			{
				continue;
			}
			int index = i;
			panel.onFocusEntered += _ => SetFocused(_experiment, index);
			panel.onButtonUp += _ => OnExperimentPressed(index);
			panel.SetItem(null);
		}
		if (_experimentButton != null)
		{
			_experimentButton.Pressed += OnExperimentCommit;
			_experimentButton.FocusEntered += () => SetFocused(experimentButton: true);
			_experimentButton.MouseEntered += _experimentButton.GrabFocus;
		}
	}

	public void BindShared(InventoryPanel inventory, ItemInfoPanel info, ButtonHint primary)
	{
		_inventoryPanel = inventory;
		_itemInfoPanel = info;
		_buttonHintPrimary = primary;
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
			_inventoryPanel.onGridSlotButtonUp += Stage;
			_inventoryPanel.onTabChanged += DimUnstageable;
			_inventoryPanel.onTabsFocused += ClearFocused;
		}
		GetViewport().GuiFocusChanged += OnFocusChanged;
		Visible = true;
		// Deferred: GrabFocus needs the just-shown nodes visible-in-tree.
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
			_inventoryPanel.onGridSlotButtonUp -= Stage;
			_inventoryPanel.onTabChanged -= DimUnstageable;
			_inventoryPanel.onTabsFocused -= ClearFocused;
			_inventoryPanel.GridPanel?.LinkLeft(null);
		}
		GetViewport().GuiFocusChanged -= OnFocusChanged;
		ReturnStaged();
		ClearFocused();
		_stash = null;
		_queue = null;
		_maker = null;
		Visible = false;
	}

	// Whatever the player was already on in the inventory, else the first material,
	// else a recipe that can be made now, else the first item, else the first slot.
	void ApplyInitialFocus()
	{
		if (!Visible || _inventoryPanel == null || _inventoryPanel.RaiseFocused())
		{
			return;
		}
		ItemSlotPanel material = _inventoryPanel.FirstWhere(Stageable);
		if (material == null && GrabFirstAvailableRecipeFocus())
		{
			return;
		}
		(material ?? _inventoryPanel.FirstOccupied() ?? _inventoryPanel.FirstSlot())?.GrabFocus();
	}

	SimState WorldSim => _maker?.Sim?.WorldState?.SimState;

	// The inventory was repainted, or the queue or stash changed.
	public void Refresh()
	{
		RefreshExperiment();
		DimUnstageable();
		RefreshRecipes();
		LinkFocus();
		if (HasFocused)
		{
			ShowFocused();
		}
	}

	// Left from the inventory comes here and right goes back.
	void LinkFocus()
	{
		Control slot = _inventoryPanel?.FirstSlot()?.FocusTarget;
		Control last = _experimentSlots is { Count: > 0 } ? _experimentSlots[^1]?.FocusTarget : null;
		if (slot == null || last == null)
		{
			return;
		}
		_inventoryPanel.GridPanel.LinkLeft(last);
		last.FocusNeighborRight = last.GetPathTo(slot);
		if (_experimentButton != null)
		{
			_experimentButton.FocusNeighborRight = _experimentButton.GetPathTo(slot);
		}
		foreach (Button button in _recipeButtons.Values)
		{
			button.FocusNeighborRight = button.GetPathTo(slot);
		}
	}

	void DimUnstageable() => _inventoryPanel?.DimUnless(Stageable);

	// Craft is enabled only while something is staged.
	void RefreshExperiment()
	{
		for (int i = 0; i < _experiment.Capacity; i++)
		{
			_experimentSlots[i]?.SetItem(_experiment.At(i));
		}
		if (_experimentButton != null)
		{
			_experimentButton.Disabled = _experiment.OccupiedCount() == 0;
		}
	}

	// One button per learned recipe made here. It is available when it can be paid now and
	// there is room for the work; otherwise disabled, but still previewed on focus.
	void RefreshRecipes()
	{
		SimData simData = _maker?.Sim?.SimData;
		SimState worldSim = WorldSim;
		if (simData == null || worldSim == null)
		{
			return;
		}
		var materials = new List<ItemState>(_maker.Materials(_stash));
		var listed = new HashSet<ItemData>();
		int recipeCount = simData.recipes.Count;
		for (int i = 0; i < recipeCount; i++)
		{
			ItemData item = simData.recipes[i];
			if (item?.recipe == null || !item.recipe.HasInputs || item.recipe.cooked != _cooking || !worldSim.IsRecipeDiscovered(item))
			{
				continue;
			}
			listed.Add(item);
			if (!_recipeButtons.TryGetValue(item, out Button button))
			{
				button = CreateRecipeButton(item);
				if (button == null)
				{
					continue;
				}
				_recipeButtons[item] = button;
			}
			button.Disabled = !HasRoomFor(item.recipe) || Recipes.CountAffordable(item.recipe.inputs, materials) <= 0;
		}
		foreach (ItemData item in new List<ItemData>(_recipeButtons.Keys))
		{
			if (!listed.Contains(item))
			{
				_recipeButtons[item].QueueFree();
				_recipeButtons.Remove(item);
			}
		}
		if (_noRecipesLabel != null)
		{
			_noRecipesLabel.Visible = _recipeButtons.Count == 0;
		}
	}

	Button CreateRecipeButton(ItemData item)
	{
		if (_recipeButtonScene == null || _recipeButtonContainer == null)
		{
			return null;
		}
		Button button = _recipeButtonScene.Instantiate<Button>();
		button.Text = item.displayName.ToString();
		button.Icon = item.inventorySprite;
		button.Pressed += () => OnRecipeSelected(item);
		button.FocusEntered += () => SetFocused(recipe: item);
		// Hover grabs focus, matching ItemSlotPanel, so mouse and gamepad preview
		// the same way.
		button.MouseEntered += button.GrabFocus;
		_recipeButtonContainer.AddChild(button);
		return button;
	}

	// Focus the first recipe that can be made now. False when there is none.
	bool GrabFirstAvailableRecipeFocus()
	{
		if (_recipeButtonContainer == null)
		{
			return false;
		}
		foreach (Node child in _recipeButtonContainer.GetChildren())
		{
			if (child is Button button && button.Visible && !button.Disabled)
			{
				button.GrabFocus();
				return true;
			}
		}
		return false;
	}

	// ---- Focus ----------------------------------------------------------------

	bool HasFocused => _focusedGrid != null || _focusedRecipe != null || _experimentButtonFocused;

	void OnItemFocused(IItemGrid grid, int index, ItemSlotPanel _) => SetFocused(grid, index);

	void ClearFocused() => SetFocused();

	// Focus left for something that isn't ours, such as the queue.
	void OnFocusChanged(Control focus)
	{
		if (HasFocused && !IsAncestorOf(focus) && _inventoryPanel?.IsAncestorOf(focus) != true)
		{
			ClearFocused();
		}
	}

	void SetFocused(IItemGrid grid = null, int index = -1, ItemData recipe = null, bool experimentButton = false)
	{
		_focusedGrid = grid;
		_focusedIndex = index;
		_focusedRecipe = recipe;
		_experimentButtonFocused = experimentButton;
		ShowFocused();
	}

	// The info panel and the A hint for whatever is focused: a recipe's inputs,
	// hours and yield, or an item and what it salvages into.
	void ShowFocused()
	{
		ItemState item = _focusedGrid?.At(_focusedIndex);
		if (_focusedRecipe != null)
		{
			RecipeData recipe = _focusedRecipe.recipe;
			ItemState made = _focusedRecipe.CreateState();
			made.SetCount(_focusedRecipe.IsStackable ? recipe?.count ?? 1 : 1);
			// The recipe is learned, so its output reads identified.
			_itemInfoPanel?.SetItem(made, forceIdentified: true, reagents: recipe?.inputs, hours: recipe != null ? MakerHours(recipe.hours) : -1.0, count: recipe?.count ?? 1);
		}
		else
		{
			_itemInfoPanel?.SetItem(item, salvage: item?.data is { IsSalvageable: true } data ? data.salvage : null);
		}
		_buttonHintPrimary?.ShowHint(PrimaryHintAction, PrimaryLabel(item));
	}

	string MakeLabel => Loc.Get(_cooking ? Loc.Keys.station_cook : Loc.Keys.station_craft);

	// What A does to the focused thing, or null for nothing.
	string PrimaryLabel(ItemState item)
	{
		if (_focusedRecipe != null)
		{
			bool craftable = HasRoomFor(_focusedRecipe.recipe) && _maker != null
				&& Recipes.CountAffordable(_focusedRecipe.recipe?.inputs, _maker.Materials(_stash)) > 0;
			return craftable ? MakeLabel : null;
		}
		if (_experimentButtonFocused)
		{
			return _experiment?.OccupiedCount() > 0 ? MakeLabel : null;
		}
		if (!Stageable(item))
		{
			return null;
		}
		return Loc.Get(_focusedGrid == _experiment ? Loc.Keys.station_remove : Loc.Keys.station_add);
	}

	// ---- Experimenting ------------------------------------------------------------

	static bool Stageable(ItemState item) => item?.data != null && item.data.IsMaterial;

	// A on a material stages one unit of it.
	void Stage(IItemGrid grid, int index, ItemSlotPanel _)
	{
		if (_experiment == null || !Stageable(grid?.At(index)))
		{
			return;
		}
		if (ItemTransfer.Send(grid, index, 1, _experiment) > 0)
		{
			_maker.Inventory.NotifyChanged();
		}
	}

	// A on a staged material takes one unit back.
	void OnExperimentPressed(int index)
	{
		if (_experiment?.At(index) == null)
		{
			return;
		}
		GiveToMaker(_experiment.Take(index, 1));
		_maker.Inventory.NotifyChanged();
	}

	// Try the staged materials. A match teaches the recipe and crafts it, paid with
	// them; anything else is wasted. Refused outright, spending nothing, while the
	// queue is full, unless what it makes doesn't need the queue.
	void OnExperimentCommit()
	{
		SimData simData = _maker?.Sim?.SimData;
		if (_experiment == null || _experiment.OccupiedCount() == 0 || simData == null || _queue == null)
		{
			return;
		}
		ItemData made = Recipes.TryMatch(_experiment.Slots, simData.recipes, _cooking);
		if (!HasRoomFor(made?.recipe))
		{
			_queue.ShowAnnouncement(Loc.Get(Loc.Keys.craft_queue_full), null);
			return;
		}
		var spent = new List<SpentItem>();
		for (int i = 0; i < _experiment.Capacity; i++)
		{
			ItemState staged = _experiment.At(i);
			if (staged != null)
			{
				spent.Add(new SpentItem(staged.data, staged.stackCount));
			}
		}
		_experiment.Clear();
		if (made == null)
		{
			_queue.ShowAnnouncement(Loc.Get(Loc.Keys.craft_experiment_failed), null);
			_maker.Inventory.NotifyChanged();
			return;
		}
		// Learned the moment it is attempted; the discovery banner announces it.
		WorldSim?.DiscoverRecipe(made);
		StartCraft(made, spent);
	}

	// Whether work on `recipe` can start: it is instant, or the queue has a free slot.
	bool HasRoomFor(RecipeData recipe) => _queue != null && (!_queue.IsFull || recipe is { IsInstant: true });

	// Queue a craft already paid for with `spent`, or make it now when it is instant.
	void StartCraft(ItemData made, List<SpentItem> spent)
	{
		var job = new CraftJob
		{
			made = made,
			count = Mathf.Max(1, made.recipe.count),
			hours = MakerHours(made.recipe.hours),
		};
		job.paid.AddRange(spent);
		if (!made.recipe.IsInstant)
		{
			_queue.Enqueue(job);
			return;
		}
		foreach (ItemState output in job.Outputs(_maker.Sim.WorldClockDays))
		{
			GiveToMaker(output);
		}
		_queue.ShowAnnouncement(_maker.Sim.FinishedText(job), made.inventorySprite);
		_maker.Inventory.NotifyChanged();
	}

	// What `hours` of station work takes when the maker queues it (EStat.CraftTime).
	double MakerHours(double hours) => hours * (_maker?.ComposeStat(EStat.CraftTime) ?? 1f);

	// Everything still staged goes back.
	void ReturnStaged()
	{
		if (_experiment == null)
		{
			return;
		}
		for (int i = 0; i < _experiment.Capacity; i++)
		{
			GiveToMaker(_experiment.Take(i, int.MaxValue));
		}
	}

	// Into the maker's grids, then the stash; whatever neither has room for is
	// dropped at the maker's feet.
	void GiveToMaker(ItemState item)
	{
		if (item == null || _maker?.Inventory == null)
		{
			return;
		}
		_maker.DropAtFeet(ItemTransfer.Stow(item, _maker, _stash));
	}

	// ---- Crafting ---------------------------------------------------------------

	// Craft a learned recipe, paying its inputs now. An unavailable
	// recipe's button is disabled upstream, so a spend that still fails here just
	// declines silently.
	void OnRecipeSelected(ItemData item)
	{
		RecipeData recipe = item?.recipe;
		SimState worldSim = WorldSim;
		if (recipe == null || !recipe.HasInputs || !HasRoomFor(recipe) || worldSim == null || !worldSim.IsRecipeDiscovered(item))
		{
			return;
		}
		var spent = new List<SpentItem>();
		if (_maker == null || !_maker.SpendReagents(recipe.inputs, _stash, spent))
		{
			return;
		}
		// The maker knows what they are making, so an unidentified kind (a potion)
		// is identified.
		worldSim.IdentifyItem(item);
		StartCraft(item, spent);
	}
}
