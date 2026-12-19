using Godot;
using System;

// "Sleep Until Sunrise", "Sleep Until Rested" (the controlled member's fatigue is
// gone) and "Rest 1 Hour", each handing its length to the onSleep callback.
// Opened by a Bed (GameClient.OpenSleepScreen). Whether a sleep is a rest is
// Sim.Sleep's call — it is one exactly when it reaches the sunrise.
// ui_cancel dismisses it.
[GlobalClass]
public partial class SleepScreen : Control
{
	[Export] Button _oneHourButton;
	[Export] Button _untilSunButton;
	[Export] Button _untilRestedButton;

	// What the bed gives its sleepers, handed on to _onSleep.
	SleepComfort _comfort;
	Action<ESleepLength, SleepComfort> _onSleep;
	Action _onCancel;

	public override void _Ready()
	{
		Visible = false;
		if (_oneHourButton != null) { _oneHourButton.Pressed += OnOneHourPressed; }
		if (_untilSunButton != null) { _untilSunButton.Pressed += OnUntilSunPressed; }
		if (_untilRestedButton != null) { _untilRestedButton.Pressed += OnUntilRestedPressed; }
	}

	public override void _ExitTree()
	{
		if (_oneHourButton != null) { _oneHourButton.Pressed -= OnOneHourPressed; }
		if (_untilSunButton != null) { _untilSunButton.Pressed -= OnUntilSunPressed; }
		if (_untilRestedButton != null) { _untilRestedButton.Pressed -= OnUntilRestedPressed; }
	}

	public void Open(Player player, SleepComfort comfort, Action<ESleepLength, SleepComfort> onSleep, Action onCancel)
	{
		_comfort = comfort;
		_onSleep = onSleep;
		_onCancel = onCancel;
		if (_untilRestedButton != null)
		{
			_untilRestedButton.Disabled = player == null || player.ComposeHoursUntilRested() <= 0.0;
		}
		RefreshLabels();
		Visible = true;
		// Focus the first button so keyboard / gamepad can drive the menu the
		// moment it opens. Deferred — the control only just became visible
		// this frame, and GrabFocus needs it visible-in-tree to take.
		_untilSunButton?.CallDeferred(Control.MethodName.GrabFocus);
	}

	// The clock runs while the menu is up, so what would save can change under it.
	public override void _Process(double delta)
	{
		if (Visible)
		{
			RefreshLabels();
		}
	}

	// Only a sleep that reaches the sunrise saves, and its button says so.
	void RefreshLabels()
	{
		Sim sim = Sim.Current;
		if (sim == null)
		{
			return;
		}
		if (_untilRestedButton != null)
		{
			_untilRestedButton.Text = Loc.Get(sim.ReachesSunrise(ESleepLength.UntilRested)
				? Loc.Keys.sleep_until_rested_save : Loc.Keys.sleep_until_rested);
		}
		if (_oneHourButton != null)
		{
			_oneHourButton.Text = Loc.Get(sim.ReachesSunrise(ESleepLength.Nap)
				? Loc.Keys.sleep_one_hour_save : Loc.Keys.sleep_one_hour);
		}
	}

	public void Close()
	{
		Visible = false;
		_onSleep = null;
		_onCancel = null;
	}

	void OnOneHourPressed()
	{
		_onSleep?.Invoke(ESleepLength.Nap, _comfort);
	}

	void OnUntilSunPressed()
	{
		_onSleep?.Invoke(ESleepLength.UntilSunrise, _comfort);
	}

	void OnUntilRestedPressed()
	{
		_onSleep?.Invoke(ESleepLength.UntilRested, _comfort);
	}

	public override void _UnhandledInput(InputEvent e)
	{
		if (!Visible)
		{
			return;
		}
		if (e.IsActionPressed("ui_cancel"))
		{
			Action cancel = _onCancel;
			Close();
			cancel?.Invoke();
			GetViewport().SetInputAsHandled();
		}
	}
}
