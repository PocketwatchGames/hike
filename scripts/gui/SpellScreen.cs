using System;
using Godot;
using Godot.Collections;

// Recipe tab rendered inside AlmanacScreen. Lists every recipe the party knows
// (SimState.IsRecipeDiscovered). Focusing a row shows the item and its inputs.
//
// View only — recipes are learned out in the world (scrolls / teaching). The Almanac wrapper
// owns InputSuppressed / hud-visibility / ui_cancel handling; this screen just
// rebuilds when its tab is shown.
[GlobalClass]
public partial class SpellScreen : Control
{
	GameClient _gameClient;
	[Export] PackedScene _spellButtonScene;
	[Export] Control _spellListContainer;
	[Export] ItemInfoPanel _itemInfoPanel;
	[Export] Label _noSpellsLabel;

	public void Initialize(GameClient gameClient)
	{
		_gameClient = gameClient;
	}

	public override void _Ready()
	{
		VisibilityChanged += OnVisibilityChanged;
		ShowNothing();
	}

	void OnVisibilityChanged()
	{
		if (Visible)
		{
			Rebuild();
		}
	}

	// One button per known recipe. The container also owns
	// the "No Recipes Known!" label, so only Button children are freed.
	void Rebuild()
	{
		if (_spellListContainer == null)
		{
			return;
		}
		foreach (Node child in _spellListContainer.GetChildren())
		{
			if (child is Button)
			{
				child.QueueFree();
			}
		}

		SimData simData = _gameClient?.Sim?.SimData;
		SimState worldSim = _gameClient?.Sim?.WorldState?.SimState;
		Button firstButton = null;
		Action showFirst = null;
		if (simData != null && worldSim != null)
		{
			int recipeCount = simData.recipes?.Count ?? 0;
			for (int i = 0; i < recipeCount; i++)
			{
				ItemData item = simData.recipes[i];
				if (item == null || !worldSim.IsRecipeDiscovered(item))
				{
					continue;
				}
				Action show = () => ShowItemDetail(item);
				Button b = CreateRecipeButton(worldSim.GetItemDisplayName(item), item.inventorySprite, show);
				if (b != null && firstButton == null)
				{
					firstButton = b;
					showFirst = show;
				}
			}
		}

		bool any = firstButton != null;
		if (_noSpellsLabel != null)
		{
			_noSpellsLabel.Visible = !any;
		}
		if (any)
		{
			// Fill the detail now: the deferred GrabFocus's FocusEntered would
			// leave it blank until end of frame, and doesn't reliably fire when
			// the screen opens straight onto this tab.
			showFirst();
			firstButton.CallDeferred(Control.MethodName.GrabFocus);
		}
		else
		{
			ShowNothing();
		}
	}

	Button CreateRecipeButton(string text, Texture2D icon, Action showDetail)
	{
		if (_spellButtonScene == null || _spellListContainer == null)
		{
			return null;
		}
		Button button = _spellButtonScene.Instantiate<Button>();
		if (button == null)
		{
			return null;
		}
		button.Text = text;
		button.Icon = icon;
		button.FocusEntered += showDetail;
		// Mouse hover grabs focus so the detail tracks the cursor the same way
		// D-pad navigation does.
		button.MouseEntered += button.GrabFocus;
		_spellListContainer.AddChild(button);
		return button;
	}

	// A known recipe's output reads identified.
	void ShowItemDetail(ItemData item)
	{
		_itemInfoPanel?.SetItem(item.CreateState(), forceIdentified: true, reagents: item.recipe?.inputs);
	}

	void ShowNothing()
	{
		_itemInfoPanel?.SetItem(null);
	}
}
