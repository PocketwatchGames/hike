using System.Collections.Generic;
using Godot;
using Godot.Collections;

// One campsite's job queue, shown under every tab of the camp screen. The host binds it to the queue for as
// long as it shows and repaints on onChanged; the panels that work the queue are
// handed this one and add their jobs through Enqueue.
//
// It looks after itself: it settles the queue every frame, so a finished job
// never sits at a full bar, shows the focused job's info, and removes a job on A,
// refunding its cost (and a repair's gear) the way a finished job is collected.
//
// While bound it collects what the queue finishes: into the inventory tab being
// shown, else the player's other grids or the stash, else it bursts onto the ground
// from the station, as a chest's contents do. What finished with nobody here is
// collected the same way on arrival (CollectWaiting).
//
// Its banner is also where those panels say what came of a press.
[GlobalClass]
public partial class CraftQueuePanel : Container
{
	// One per CraftQueue.Capacity, in queue order; the first is the job in progress.
	[Export] private Array<ItemSlotPanel> _slots;
	// The head job's progress, drawn over the first slot.
	[Export] private ProgressBar _headProgress;
	// Shown while a job is focused.
	[Export] private ButtonHint _removeHint;
	// Shared with the rest of the screen, so written only while a job slot is
	// focused, and cleared as focus leaves.
	[Export] private ItemInfoPanel _itemInfoPanel;
	// The screen's own: its open tab is where finished items go first.
	[Export] private InventoryPanel _inventoryPanel;
	[Export] private Control _announcementContainer;
	[Export] private Label _announcementLabel;
	[Export] private TextureRect _announcementIcon;
	// How long the banner stays up; 0 keeps it until the next one.
	[Export(PropertyHint.Range, "0,10,0.1")] private float _announcementSeconds = 3f;

	const string RemoveAction = "ui_select";

	// A job was added, removed or finished.
	public System.Action onChanged;

	Player _player;
	Sim _sim;
	CampsiteSimState _campsite;
	// Where the station being used stands: what nothing has room for bursts from it.
	Vector3 _stationPosition;
	// The queue as last painted, to repaint when the sim's own sweep changed it.
	int _paintedJobCount;
	// Collected items nothing had room for, until EjectOverflow.
	readonly List<ItemState> _overflow = new();
	// The slot under the cursor, empty or not; -1 while focus is elsewhere.
	int _focusedSlot = -1;
	float _announcementRemaining;

	CraftQueue Queue => _campsite?.Queue;
	double Clock => _sim?.WorldClockDays ?? 0.0;

	// Unbound counts as full: there is nowhere to put a job.
	public bool IsFull => Queue == null || Queue.IsFull;

	public override void _Ready()
	{
		int count = _slots?.Count ?? 0;
		for (int i = 0; i < count; i++)
		{
			ItemSlotPanel panel = _slots[i];
			if (panel == null)
			{
				continue;
			}
			int index = i;
			panel.onFocusEntered += _ => FocusSlot(index);
			panel.onButtonUp += _ => Remove(index);
		}
		_removeHint?.SetHint(RemoveAction, Loc.Get(Loc.Keys.craft_queue_remove));
		GetViewport().GuiFocusChanged += OnFocusChanged;
		HideAnnouncement();
		Refresh();
	}

	public override void _ExitTree()
	{
		GetViewport().GuiFocusChanged -= OnFocusChanged;
		Unbind();
	}

	// Show `campsite`'s queue until Unbind, collecting for `player`.
	public void Bind(Player player, CampsiteSimState campsite, Vector3 stationPosition)
	{
		Unbind();
		_player = player;
		_sim = player?.Sim;
		_campsite = campsite;
		_stationPosition = stationPosition;
		if (Queue != null)
		{
			Queue.Collector = Collect;
		}
		if (_sim != null)
		{
			_sim.onCraftJobFinished += OnJobFinished;
		}
		HideAnnouncement();
		Refresh();
	}

	public void Unbind()
	{
		if (Queue != null)
		{
			Queue.Collector = null;
		}
		if (_sim != null)
		{
			_sim.onCraftJobFinished -= OnJobFinished;
		}
		_player = null;
		_sim = null;
		_campsite = null;
		_focusedSlot = -1;
	}

	// Add a job already paid for. The caller checks IsFull before spending.
	public void Enqueue(CraftJob job)
	{
		Queue.Enqueue(job, Clock);
		Changed();
	}

	void Remove(int index)
	{
		CraftQueue queue = Queue;
		if (queue == null || index >= queue.Count)
		{
			return;
		}
		foreach (ItemState item in queue.Cancel(index, Clock))
		{
			Collect(item);
		}
		EjectOverflow();
		_player?.Inventory?.NotifyChanged();
		_campsite.Stash?.NotifyChanged();
		Changed();
	}

	// Collect what finished while nobody was here. Called once the inventory is
	// painted, since its open tab is where the items go.
	public void CollectWaiting()
	{
		if (_player?.Inventory == null || Queue is not { HasCompleted: true } queue)
		{
			return;
		}
		foreach (ItemState item in queue.TakeCompleted())
		{
			Collect(item);
		}
		EjectOverflow();
		_player.Inventory.NotifyChanged();
	}

	// Also the queue's Collector: while bound, OnJobFinished follows and ejects.
	void Collect(ItemState item)
	{
		ItemState left = ItemTransfer.Stow(item, _player, _campsite.Stash, _inventoryPanel?.ShownGrid);
		if (left != null)
		{
			_overflow.Add(left);
		}
	}

	void EjectOverflow()
	{
		if (_overflow.Count == 0)
		{
			return;
		}
		_sim.EjectLoot(_overflow, _stationPosition + Vector3.Up);
		_overflow.Clear();
		ShowAnnouncement(Loc.Get(Loc.Keys.item_salvage_dropped), null);
	}

	void OnJobFinished(CampsiteSimState campsite, CraftJob job)
	{
		if (campsite != _campsite)
		{
			return;
		}
		// Hidden through a sleep, where the event log carries the news.
		if (IsVisibleInTree())
		{
			ShowAnnouncement(_sim.FinishedText(job), job.Preview()?.data?.inventorySprite);
		}
		EjectOverflow();
		_player?.Inventory?.NotifyChanged();
		Changed();
	}

	void Changed()
	{
		Refresh();
		onChanged?.Invoke();
	}

	// ---- Painting ---------------------------------------------------------------

	void Refresh()
	{
		CraftQueue queue = Queue;
		_paintedJobCount = queue?.Count ?? 0;
		int count = _slots?.Count ?? 0;
		for (int i = 0; i < count; i++)
		{
			CraftJob job = i < _paintedJobCount ? queue.Jobs[i] : null;
			// A non-stacking item made several at a time still shows how many.
			int countBadge = job != null && !job.IsRepair && job.made != null && !job.made.IsStackable && job.count > 1 ? job.count : -1;
			_slots[i]?.SetItem(job?.Preview(), countBadge);
		}
		RefreshProgress();
		ShowFocused();
	}

	void RefreshProgress()
	{
		CraftQueue queue = Queue;
		bool running = queue != null && !queue.IsEmpty;
		if (_headProgress != null)
		{
			_headProgress.Visible = running;
			_headProgress.Value = running ? queue.HeadProgress(Clock) : 0.0;
		}
	}

	// ---- Focus --------------------------------------------------------------------

	void OnFocusChanged(Control focus)
	{
		if (_focusedSlot >= 0 && !IsAncestorOf(focus))
		{
			FocusSlot(-1);
		}
	}

	void FocusSlot(int index)
	{
		_focusedSlot = index;
		if (index < 0)
		{
			_itemInfoPanel?.SetItem(null);
		}
		ShowFocused();
	}

	// The focused job's output, what was paid for it and its hours.
	void ShowFocused()
	{
		CraftQueue queue = Queue;
		CraftJob job = queue != null && _focusedSlot >= 0 && _focusedSlot < queue.Count ? queue.Jobs[_focusedSlot] : null;
		if (_removeHint != null)
		{
			_removeHint.Visible = job != null;
		}
		if (_focusedSlot < 0)
		{
			return;
		}
		if (job == null)
		{
			_itemInfoPanel?.SetItem(null);
			return;
		}
		_itemInfoPanel?.SetItem(job.Preview(), forceIdentified: !job.IsRepair, reagents: PaidRows(job), hours: job.hours,
			count: job.IsRepair ? 0 : job.count, repair: job.IsRepair);
	}

	static List<MaterialCount> PaidRows(CraftJob job)
	{
		var rows = new List<MaterialCount>();
		for (int i = 0; i < job.paid.Count; i++)
		{
			rows.Add(new MaterialCount { item = job.paid[i].item, count = job.paid[i].count });
		}
		return rows;
	}

	// ---- Banner -------------------------------------------------------------------

	public void ShowAnnouncement(string text, Texture2D icon)
	{
		if (_announcementContainer == null)
		{
			return;
		}
		if (_announcementLabel != null)
		{
			_announcementLabel.Text = text ?? string.Empty;
		}
		if (_announcementIcon != null)
		{
			_announcementIcon.Texture = icon;
			_announcementIcon.Visible = icon != null;
		}
		_announcementContainer.Visible = true;
		_announcementRemaining = Mathf.Max(0f, _announcementSeconds);
	}

	void HideAnnouncement()
	{
		_announcementRemaining = 0f;
		if (_announcementContainer != null)
		{
			_announcementContainer.Visible = false;
		}
	}

	public override void _Process(double delta)
	{
		if (_campsite == null || !IsVisibleInTree())
		{
			return;
		}
		_sim?.SettleCraftQueue(_campsite);
		if (_campsite.Queue.Count != _paintedJobCount)
		{
			Changed();
		}
		RefreshProgress();
		if (_announcementRemaining > 0f)
		{
			_announcementRemaining -= (float)delta;
			if (_announcementRemaining <= 0f)
			{
				HideAnnouncement();
			}
		}
	}
}
