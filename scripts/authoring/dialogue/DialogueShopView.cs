using System.Collections.Generic;
using Godot;

// The selected character's shop lines as a form: a box per ShopMoment, in the
// order of ShopMoment.All. Typing writes the character's own `shop:` row for that
// moment, made on the first key and removed when the box is emptied. A moment it
// leaves out shows the default merchant's line (SimData.merchantDefaults, a
// character of its own) greyed in the box; that line is never copied in.
[GlobalClass]
public partial class DialogueShopView : Control, IDialogueView
{
	[Export] public SimData simData;
	[Export] public ScrollContainer scroll;
	[Export] public Container column;
	[Export] public PackedScene fieldScene;
	// {0} is the default merchant's character.
	[Export] public string fallbackHint = "Blank: says {0}'s line, shown greyed";

	readonly List<DialogueShopField> _fields = new List<DialogueShopField>();
	DialogueRow _shownRow;

	public DialogueEditor Editor { get; private set; }
	// The character whose lines every merchant falls back on; null when it has no file.
	public string FallbackName => Fallback()?.Character;

	DialogueWorkspace Workspace => Editor.Workspace;

	public void Open(DialogueEditor editor)
	{
		Editor = editor;
		foreach (string moment in ShopMoment.All)
		{
			var field = fieldScene.Instantiate<DialogueShopField>();
			column.AddChild(field);
			field.Open(this, moment);
			_fields.Add(field);
		}
		VisibilityChanged += () =>
		{
			_shownRow = null;
			Repaint();
		};
	}

	public IReadOnlyList<DialogueShopField> Fields => _fields;

	public DialogueShopField FieldOf(string moment)
	{
		return _fields.Find(f => f.Moment == moment);
	}

	DialogueFile Fallback()
	{
		string path = simData?.merchantDefaults?.ResourcePath;
		return string.IsNullOrEmpty(path) ? null : Workspace.CompiledTo(path.Replace("res://", ""));
	}

	public void Repaint()
	{
		if (!IsVisibleInTree())
		{
			return;
		}
		DialogueFile file = Workspace.SelectedFile;
		DialogueDocument document = file?.CanEdit == true ? file.Document : null;
		DialogueFile fallback = Fallback();
		DialogueDocument defaults = fallback != file && fallback?.CanEdit == true ? fallback.Document : null;
		foreach (DialogueShopField field in _fields)
		{
			string text = document != null ? DialogueShopLines.Find(document, field.Moment)?.Text ?? "" : "";
			string fallbackText = defaults != null ? DialogueShopLines.Find(defaults, field.Moment)?.Text ?? "" : null;
			field.Show(text, fallbackText, document != null);
		}
		DialogueRow row = Workspace.SelectedRow;
		if (row != _shownRow)
		{
			_shownRow = row;
			string moment = row != null ? DialogueShopLines.Moment(row) : null;
			if (moment != null && FieldOf(moment) is { } shown)
			{
				Callable.From(() => scroll.EnsureControlVisible(shown)).CallDeferred();
			}
		}
	}

	// A box with a line of its own selects its row, as every view's boxes do.
	public void Focused(DialogueShopField field)
	{
		DialogueFile file = Workspace.SelectedFile;
		DialogueRow row = file?.CanEdit == true ? DialogueShopLines.Find(file.Document, field.Moment) : null;
		if (row != null)
		{
			Workspace.Select(file, row);
		}
	}

	public void ApplyTyped()
	{
		foreach (DialogueShopField field in _fields)
		{
			if (field.box.HasFocus())
			{
				field.ApplyTyped();
			}
		}
	}
}
