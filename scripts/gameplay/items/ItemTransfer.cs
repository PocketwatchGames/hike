using System;
using Godot;

// Moves items between any two IItemGrids — the one implementation of "put this
// over there" that every two-sided item screen shares.
public static class ItemTransfer
{
	// Move `count` units onto a chosen slot. Within one member's grids (one grid,
	// or backpack <-> sack) this is Inventory.Move — nothing leaves the inventory.
	// Across owners a whole stack may swap with what is there (the displaced item
	// takes the emptied source slot); a partial one only merges or fills an empty
	// slot. Checked before anything is detached, so a refused move changes nothing.
	public static bool MoveTo(IItemGrid from, int fromIndex, int count, IItemGrid to, int toIndex)
	{
		if (from == null || to == null)
		{
			return false;
		}
		if (from == to)
		{
			return from.MoveWithin(fromIndex, toIndex, count);
		}
		if (from is Inventory.CarriedGrid carriedFrom && to is Inventory.CarriedGrid carriedTo && carriedFrom.owner == carriedTo.owner)
		{
			return carriedFrom.owner.Move(carriedFrom, fromIndex, carriedTo, toIndex, count);
		}
		ItemState source = from.At(fromIndex);
		if (source?.data == null || count <= 0 || toIndex < 0 || toIndex >= to.Capacity)
		{
			return false;
		}
		bool whole = count >= source.stackCount;
		ItemState target = to.At(toIndex);
		bool merges = ItemGrid.Merges(target, source);
		if (!to.Accepts(source.data))
		{
			return false;
		}
		if (merges && target.RemainingStackSpace() <= 0)
		{
			return false;
		}
		if (target != null && !merges && (!whole || !from.Accepts(target.data)))
		{
			return false;
		}
		ItemState moving = from.Take(fromIndex, count);
		ItemState leftover = to.PlaceAt(toIndex, moving, allowSwap: whole, out ItemState displaced);
		Return(from, fromIndex, displaced);
		Return(from, fromIndex, leftover);
		return true;
	}

	// Send `count` units to wherever they fit in `to` — matching stacks first,
	// then the first empty slot. What doesn't fit stays where it was. Returns the
	// units sent.
	public static int Send(IItemGrid from, int fromIndex, int count, IItemGrid to)
	{
		if (from == null || to == null || from == to)
		{
			return 0;
		}
		ItemState source = from.At(fromIndex);
		if (source?.data == null || count <= 0 || !to.CanFullyAdd(source.data, 1))
		{
			return 0;
		}
		ItemState moving = from.Take(fromIndex, Math.Min(count, source.stackCount));
		int taken = moving.stackCount;
		ItemState leftover = to.Add(moving);
		Return(from, fromIndex, leftover);
		return taken - (leftover?.stackCount ?? 0);
	}

	// Put a detached item away: into `first` when given, then the player's own
	// grids, then `stash`. Returns what none of them has room for, or null.
	public static ItemState Stow(ItemState item, Player player, ItemGrid stash, IItemGrid first = null)
	{
		// The backpack goes through TryAdd, which also belts what belongs there.
		if (first != null && first != player.Inventory.Backpack)
		{
			item = first.Add(item);
		}
		if (item == null)
		{
			return null;
		}
		int wanted = item.stackCount;
		if (player.Inventory.TryAdd(item) >= wanted)
		{
			return null;
		}
		return stash != null && first != stash ? stash.Add(item) : item;
	}

	// Salvage up to `count` units of the stack at `from[fromIndex]` (fewer when the
	// tool breaks partway). The yields go into the player's inventory, and whatever
	// it has no room for is dropped at their feet. Returns true when any was dropped.
	public static bool Salvage(IItemGrid from, int fromIndex, int count, Player player)
	{
		ItemState source = from?.At(fromIndex);
		if (count <= 0 || !CanSalvage(source, player))
		{
			return false;
		}
		ItemData data = source.data;
		count = Math.Min(count, source.stackCount);
		var yields = new System.Collections.Generic.List<ItemState>();
		for (int i = 0; i < count && CanSalvage(source, player); i++)
		{
			from.Take(fromIndex, 1);
			data.Salvage(player, yields);
		}
		bool dropped = false;
		foreach (ItemState state in yields)
		{
			int wanted = state.stackCount;
			if (player.Inventory.TryAdd(state) < wanted)
			{
				player.DropAtFeet(state);
				dropped = true;
			}
		}
		return dropped;
	}

	// What can be salvaged is the item's say (ItemData.CanSalvage). A filled sack
	// is refused: its contents leave with it, and salvage would destroy them.
	public static bool CanSalvage(ItemState item, Player player)
	{
		return player != null && item?.data != null && item.data.CanSalvage(player) && !SackState.IsFilled(item);
	}

	// Put something that came out of `grid` back: its own slot first (empty after a
	// whole take, or still holding the rest of a partial one), else anywhere.
	static void Return(IItemGrid grid, int index, ItemState item)
	{
		if (item == null)
		{
			return;
		}
		ItemState rest = grid.PlaceAt(index, item, allowSwap: false, out _);
		rest = rest != null ? grid.Add(rest) : null;
		if (rest != null)
		{
			GD.PushError($"ItemTransfer: no room to return {rest.stackCount}x '{rest.data?.ResourcePath}' — it is lost.");
		}
	}
}
