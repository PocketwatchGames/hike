using System;
using Godot;

// One value the preview plays against: a variable, or how much of a language is
// learned. True/false is a tick box, anything else a number.
[GlobalClass]
public partial class DialoguePreviewValue : HBoxContainer
{
	[Export] public Label title;
	[Export] public CheckBox tick;
	[Export] public SpinBox number;

	public Action<long> onChanged;
	bool _showing;

	public override void _Ready()
	{
		tick.Toggled += on =>
		{
			if (!_showing)
			{
				onChanged?.Invoke(on ? 1 : 0);
			}
		};
		number.ValueChanged += value =>
		{
			if (!_showing)
			{
				onChanged?.Invoke((long)Math.Round(value));
			}
		};
	}

	public void ShowBool(string name, bool value, string hint)
	{
		Show(name, hint, isBool: true);
		_showing = true;
		tick.SetPressedNoSignal(value);
		_showing = false;
	}

	public void ShowNumber(string name, long value, double min, double max, string suffix, string hint)
	{
		Show(name, hint, isBool: false);
		_showing = true;
		number.MinValue = min;
		number.MaxValue = max;
		number.Suffix = suffix ?? "";
		number.SetValueNoSignal(value);
		_showing = false;
	}

	void Show(string name, string hint, bool isBool)
	{
		title.Text = name;
		TooltipText = hint ?? "";
		title.TooltipText = TooltipText;
		tick.TooltipText = TooltipText;
		number.TooltipText = TooltipText;
		tick.Visible = isBool;
		number.Visible = !isBool;
	}
}
