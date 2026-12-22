using Godot;

// One moment of the shop-lines form: its name, the character's line for it, and
// the word count when over a limit. With no line of its own, the box shows the
// default merchant's line greyed out, and writes nothing until typed in.
[GlobalClass]
public partial class DialogueShopField : HBoxContainer
{
	[Export] public Label moment;
	[Export] public DialogueTextBox box;
	[Export] public Label badge;

	DialogueShopView _view;

	public string Moment { get; private set; }

	public override void _Ready()
	{
		box.TextChanged += ApplyTyped;
		box.FocusEntered += () => _view.Focused(this);
		box.FocusExited += () => _view.Editor.Workspace?.Commit();
	}

	public void Open(DialogueShopView view, string shopMoment)
	{
		_view = view;
		Moment = shopMoment;
		moment.Text = shopMoment;
		box.Open(view.Editor, markup: true);
	}

	// `fallback` is the default merchant's line, or null for the merchant itself.
	public void Show(string text, string fallback, bool canEdit)
	{
		DialogueEditorData settings = _view.Editor.settings;
		DialogueWidgets.Show(box, text);
		box.Editable = canEdit;
		box.PlaceholderText = fallback ?? "";
		moment.TooltipText = string.Format(settings.shopHint, Moment)
			+ (text.Length > 0 || fallback == null ? "" : "\n" + string.Format(_view.fallbackHint, _view.FallbackName));
		moment.SelfModulate = text.Length > 0 ? Colors.White : settings.quietColor;

		int words = TextMarkup.CountWords(text);
		ELineLength length = settings.Limits.Judge(words);
		badge.Visible = length != ELineLength.Fits;
		badge.Text = words.ToString();
		badge.SelfModulate = settings.ColorOf(length);
		badge.TooltipText = string.Format(settings.wordsHint, words);
		if (length == ELineLength.Fits)
		{
			box.RemoveThemeColorOverride("background_color");
		}
		else
		{
			Color tint = settings.ColorOf(length);
			tint.A = settings.overLimitTint;
			box.AddThemeColorOverride("background_color", tint);
		}
	}

	// Puts what is typed in the row now, rather than at the end of the frame.
	public void ApplyTyped()
	{
		DialogueFile file = _view.Editor.Workspace.SelectedFile;
		if (box.Editable && file?.CanEdit == true)
		{
			_view.Editor.Workspace.TypeShopLine(file, Moment, box.Text);
		}
	}
}
