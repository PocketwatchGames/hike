using Godot;
using System;

// "Sleep Until Sunrise", "Sleep Until Rested" (the controlled member's fatigue is
// gone) and "Rest 1 Hour", each handing its length to the
// onSleep callback supplied by the opener: the camp screen's Sleep tab, or a Bed
// opening it standalone from the HUD. Whether a sleep is a rest is Sim.Sleep's
// call — it is one exactly when it reaches the sunrise.
//
// Opened with an onCancel callback (standalone) it dismisses itself on
// ui_cancel; opened without one (the camp tab) its host owns ui_cancel.
[GlobalClass]
public partial class SleepScreen : Control
{
	[Export] Button _oneHourButton;
	[Export] Button _untilSunButton;
	[Export] Button _untilRestedButton;

	// Fraction of max health healed per in-world hour slept, supplied by the
	// campfire or bed. Sim.Sleep scales it by the sleep's quality.
	float _healFractionPerHour;
	// Invoked with (length, healFractionPerHour).
	Action<ESleepLength, double> _onSleep;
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

	public void Open(Player player, float healFractionPerHour, Action<ESleepLength, double> onSleep, Action onCancel = null)
	{
		_healFractionPerHour = healFractionPerHour;
		_onSleep = onSleep;
		_onCancel = onCancel;
		if (_untilRestedButton != null)
		{
			_untilRestedButton.Disabled = player == null || player.ComposeHoursUntilRested() <= 0.0;
		}
		RefreshLabels();
		Visible = true;
		// Focus the first button so keyboard / gamepad can drive the menu the
		// moment the tab opens. Deferred — the control only just became visible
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
		_onSleep?.Invoke(ESleepLength.Nap, _healFractionPerHour);
	}

	void OnUntilSunPressed()
	{
		_onSleep?.Invoke(ESleepLength.UntilSunrise, _healFractionPerHour);
	}

	void OnUntilRestedPressed()
	{
		_onSleep?.Invoke(ESleepLength.UntilRested, _healFractionPerHour);
	}

	public override void _UnhandledInput(InputEvent e)
	{
		if (!Visible || _onCancel == null)
		{
			return;
		}
		if (e.IsActionPressed("ui_cancel"))
		{
			Action cancel = _onCancel;
			Close();
			cancel.Invoke();
			GetViewport().SetInputAsHandled();
		}
	}
}
