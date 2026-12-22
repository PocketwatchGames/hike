using System;
using System.Collections.Generic;
using Godot;

// A filtered list that drops down from a button: names, and what each one is.
[GlobalClass]
public partial class DialoguePicker : PopupPanel
{
	const int NameColumn = 0;
	const int DescriptionColumn = 1;

	[Export] public LineEdit filter;
	[Export] public Tree list;
	[Export] public string noneLabel = "(none)";

	IReadOnlyList<DialogueName> _choices;
	bool _allowNone;
	Action<DialogueName> _picked;

	public override void _Ready()
	{
		filter.TextChanged += _ => Fill();
		filter.TextSubmitted += _ => Pick(list.GetSelected() ?? First());
		filter.GuiInput += OnFilterInput;
		list.ItemActivated += () => Pick(list.GetSelected());
		list.ItemMouseSelected += (_, _) => Pick(list.GetSelected());
	}

	// `picked` gets null for "none", which is offered only with `allowNone`.
	public void Open(Control under, IReadOnlyList<DialogueName> choices, bool allowNone, Action<DialogueName> picked)
	{
		_choices = choices;
		_allowNone = allowNone;
		_picked = picked;
		filter.Text = "";
		Fill();
		var at = (Vector2I)(under.GetScreenPosition() + new Vector2(0, under.Size.Y));
		var room = (Vector2I)under.GetViewportRect().Size;
		at.X = Mathf.Clamp(at.X, 0, Mathf.Max(0, room.X - Size.X));
		at.Y = Mathf.Clamp(at.Y, 0, Mathf.Max(0, room.Y - Size.Y));
		Popup(new Rect2I(at, Size));
		filter.GrabFocus();
	}

	void Fill()
	{
		list.Clear();
		TreeItem root = list.CreateItem();
		string wanted = filter.Text.Trim();
		if (_allowNone && wanted.Length == 0)
		{
			list.CreateItem(root).SetText(NameColumn, noneLabel);
		}
		for (int i = 0; i < _choices.Count; i++)
		{
			DialogueName choice = _choices[i];
			if (!choice.Text.Contains(wanted, StringComparison.OrdinalIgnoreCase) && !choice.Description.Contains(wanted, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}
			TreeItem item = list.CreateItem(root);
			item.SetText(NameColumn, choice.Text);
			item.SetText(DescriptionColumn, choice.Description);
			item.SetTooltipText(DescriptionColumn, choice.Description);
			item.SetMetadata(NameColumn, i);
		}
	}

	TreeItem First()
	{
		return list.GetRoot().GetFirstChild();
	}

	void OnFilterInput(InputEvent input)
	{
		if (input is InputEventKey { Pressed: true, Keycode: Key.Down } && First() != null)
		{
			filter.AcceptEvent();
			list.GrabFocus();
			First().Select(NameColumn);
		}
	}

	void Pick(TreeItem item)
	{
		if (item == null)
		{
			return;
		}
		Variant index = item.GetMetadata(NameColumn);
		DialogueName choice = index.VariantType == Variant.Type.Nil ? null : _choices[index.AsInt32()];
		Hide();
		_picked(choice);
	}
}
