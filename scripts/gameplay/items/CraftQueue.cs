using System.Collections.Generic;

// One job on a craft queue: an item being made, or a piece of gear
// being repaired. Its cost was paid when it was queued — `paid` is what came out,
// refunded if the job is removed — and a repair holds the gear on the station until
// it is done, so nothing can wear it or change its price meanwhile.
public class CraftJob
{
	// A craft: the item made and how many. Null for a repair.
	public ItemData made;
	public int count;
	// A repair: the piece on the station.
	public GearState gear;
	// In-world hours the station spends on it, fixed when queued.
	public double hours;
	public readonly List<SpentItem> paid = new();

	public bool IsRepair => gear != null;

	// The kind of station doing the work.
	public ECampService Service => IsRepair ? ECampService.Repair
		: made?.recipe is { cooked: true } ? ECampService.Cooking : ECampService.Crafting;

	// What the job makes, as the queue and the info panel show it.
	public ItemState Preview()
	{
		if (IsRepair)
		{
			return gear;
		}
		ItemState state = made?.CreateState();
		state?.SetCount(made.IsStackable ? count : 1);
		return state;
	}

	// What the job hands over when it finishes: the repaired gear, or `count` of
	// the item — one stack when it stacks, one state per unit otherwise.
	public List<ItemState> Outputs(double clock)
	{
		var outputs = new List<ItemState>();
		if (IsRepair)
		{
			outputs.Add(gear);
			return outputs;
		}
		if (made == null || count <= 0)
		{
			return outputs;
		}
		int states = made.IsStackable ? 1 : count;
		for (int i = 0; i < states; i++)
		{
			ItemState state = made.CreateState();
			state.SetCount(made.IsStackable ? count : 1);
			outputs.Add(Fresh(state, clock));
		}
		return outputs;
	}

	// What removing the job gives back: everything it was paid with, and the gear
	// it was repairing.
	public List<ItemState> Refund(double clock)
	{
		var refund = new List<ItemState>();
		for (int i = 0; i < paid.Count; i++)
		{
			ItemData data = paid[i].item;
			int left = paid[i].count;
			int perState = data.IsStackable ? System.Math.Max(1, data.maxStack) : 1;
			while (left > 0)
			{
				ItemState state = data.CreateState();
				state.SetCount(System.Math.Min(left, perState));
				left -= state.stackCount;
				refund.Add(Fresh(state, clock));
			}
		}
		if (IsRepair)
		{
			refund.Add(gear);
		}
		return refund;
	}

	// A perishable made or handed back now starts its spoil clock now.
	static ItemState Fresh(ItemState state, double clock)
	{
		if (state.data.spoilDays > 0)
		{
			state.StampSpoilClock(clock + state.data.spoilDays);
		}
		return state;
	}
}

// The work queued at one campsite, done in order, and what it has finished. Only the
// head job is in progress, and it runs on the in-world clock whether or not anyone
// is there: it is done at HeadStartedAtClock + its hours, and Settle hands what it
// made to the Collector, or with nobody there puts it in Completed until somebody
// comes. Completed has no limit, so finished work never holds up the queue.
public class CraftQueue
{
	public const int Capacity = 8;

	readonly List<CraftJob> _jobs = new();
	readonly List<ItemState> _completed = new();

	// The WorldClockDays the head job started at.
	public double HeadStartedAtClock;

	// The completion stash: finished items waiting on the station.
	public IReadOnlyList<ItemState> Completed => _completed;
	public bool HasCompleted => _completed.Count > 0;

	// Takes each finished item while somebody is at the station; null when nobody
	// is. Runtime only, never saved.
	public System.Action<ItemState> Collector;

	public IReadOnlyList<CraftJob> Jobs => _jobs;
	public int Count => _jobs.Count;
	public bool IsEmpty => _jobs.Count == 0;
	public bool IsFull => _jobs.Count >= Capacity;

	public double HeadDoneAtClock => IsEmpty ? 0.0 : HeadStartedAtClock + _jobs[0].hours / Sim.HoursPerDay;

	// The head job's progress at `clock`, 0..1.
	public float HeadProgress(double clock)
	{
		if (IsEmpty)
		{
			return 0f;
		}
		double days = _jobs[0].hours / Sim.HoursPerDay;
		if (days <= 0.0)
		{
			return 1f;
		}
		return (float)System.Math.Clamp((clock - HeadStartedAtClock) / days, 0.0, 1.0);
	}

	public bool Enqueue(CraftJob job, double clock)
	{
		if (job == null || IsFull)
		{
			return false;
		}
		if (IsEmpty)
		{
			HeadStartedAtClock = clock;
		}
		_jobs.Add(job);
		return true;
	}

	// For the serializer, which restores the head's timing itself.
	public void Restore(CraftJob job)
	{
		_jobs.Add(job);
	}

	// Remove job `index`, returning its refund for the caller to hand over.
	// Removing the head starts the next job now.
	public List<ItemState> Cancel(int index, double clock)
	{
		if (index < 0 || index >= _jobs.Count)
		{
			return new List<ItemState>();
		}
		List<ItemState> refund = _jobs[index].Refund(clock);
		_jobs.RemoveAt(index);
		if (index == 0)
		{
			HeadStartedAtClock = clock;
		}
		return refund;
	}

	// Hand over what every job finished by `clock` made, in order, appending each
	// job to `finished`.
	public void Settle(double clock, List<CraftJob> finished)
	{
		while (!IsEmpty && clock >= HeadDoneAtClock)
		{
			CraftJob head = _jobs[0];
			double finishedAt = HeadDoneAtClock;
			head.gear?.Repair();
			List<ItemState> outputs = head.Outputs(finishedAt);
			for (int i = 0; i < outputs.Count; i++)
			{
				if (Collector != null)
				{
					Collector(outputs[i]);
				}
				else
				{
					AddCompleted(outputs[i]);
				}
			}
			_jobs.RemoveAt(0);
			HeadStartedAtClock = finishedAt;
			finished?.Add(head);
		}
	}

	// Leave `item` at the station.
	public void AddCompleted(ItemState item)
	{
		for (int i = 0; i < _completed.Count && item.stackCount > 0; i++)
		{
			if (ItemGrid.Merges(_completed[i], item))
			{
				item.TransferTo(_completed[i], _completed[i].RemainingStackSpace());
			}
		}
		if (item.stackCount > 0)
		{
			_completed.Add(item);
		}
	}

	// Empty the completion stash, handing its items to the caller.
	public List<ItemState> TakeCompleted()
	{
		var taken = new List<ItemState>(_completed);
		_completed.Clear();
		return taken;
	}

	// Finished food spoils while it waits.
	public void PruneCompleted(double clock)
	{
		for (int i = _completed.Count - 1; i >= 0; i--)
		{
			_completed[i].PruneExpired(clock);
			if (_completed[i].stackCount <= 0)
			{
				_completed.RemoveAt(i);
			}
		}
	}
}
