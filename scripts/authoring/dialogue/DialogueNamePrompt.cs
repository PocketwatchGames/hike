using System;
using Godot;

// Asks for one name, saying as it is typed why it will not do.
[GlobalClass]
public partial class DialogueNamePrompt : ConfirmationDialog
{
	[Export] public LineEdit box;
	[Export] public Label problem;

	string _initial;
	bool _takesInitial;
	Func<string, string> _whyNot;
	Action<string> _accepted;

	public override void _Ready()
	{
		RegisterTextEnter(box);
		box.TextChanged += _ => Check();
		Confirmed += OnConfirmed;
	}

	// `whyNot` gives the reason a name is refused, or null. The initial name is
	// taken as it is only with `takesInitial` (a suggestion, not the name it had).
	public void Ask(string title, string initial, Func<string, string> whyNot, Action<string> accepted, bool takesInitial = false)
	{
		Title = title;
		_initial = initial;
		_takesInitial = takesInitial;
		_whyNot = whyNot;
		_accepted = accepted;
		box.Text = initial;
		Check();
		PopupCentered();
		box.GrabFocus();
		box.SelectAll();
	}

	void Check()
	{
		string name = box.Text.Trim();
		string why = name == _initial && !_takesInitial ? "" : _whyNot(name);
		problem.Text = why ?? "";
		GetOkButton().Disabled = why != null;
	}

	void OnConfirmed()
	{
		string name = box.Text.Trim();
		if ((name != _initial || _takesInitial) && _whyNot(name) == null)
		{
			_accepted(name);
		}
	}
}
