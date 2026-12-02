using Godot;
using System;
using System.Text;

// The credits, built from one CreditsData. Opened by the main menu, which
// passes what to restore once the player backs out.
[GlobalClass]
public partial class CreditsScreen : Control
{
	[Export] CreditsData _credits;
	[Export] Label _titleLabel;
	[Export] RichTextLabel _body;
	[Export] Button _backButton;

	Action _onClose;

	public override void _Ready()
	{
		Loc.OnLanguageChanged += Rebuild;
		if (_body != null)
		{
			_body.MetaClicked += OnMetaClicked;
		}
		Rebuild();
	}

	public override void _ExitTree()
	{
		Loc.OnLanguageChanged -= Rebuild;
	}

	public void Open(Action onClose)
	{
		_onClose = onClose;
		Visible = true;
		// Deferred: Open runs from the pressed handler of the button that opened
		// us, before this screen is on screen to take focus.
		_backButton?.CallDeferred(Control.MethodName.GrabFocus);
	}

	// Wired to the Back button, and to ui_cancel below.
	public void Close()
	{
		if (!Visible)
		{
			return;
		}
		Visible = false;
		Action cb = _onClose;
		_onClose = null;
		cb?.Invoke();
	}

	public override void _Input(InputEvent e)
	{
		if (!IsVisibleInTree())
		{
			return;
		}
		if (e.IsActionPressed("ui_cancel"))
		{
			Close();
			GetViewport().SetInputAsHandled();
		}
	}

	void OnMetaClicked(Variant meta)
	{
		string url = meta.AsString();
		if (url.StartsWith("http://") || url.StartsWith("https://"))
		{
			OS.ShellOpen(url);
		}
	}

	void Rebuild()
	{
		if (_titleLabel != null)
		{
			_titleLabel.Text = Loc.Get(Loc.Keys.credits_title);
		}
		if (_backButton != null)
		{
			_backButton.Text = Loc.Get(Loc.Keys.credits_back);
		}
		if (_body == null || _credits?.sections == null)
		{
			return;
		}
		var text = new StringBuilder();
		foreach (CreditSectionData section in _credits.sections)
		{
			if (section == null)
			{
				continue;
			}
			if (text.Length > 0)
			{
				text.Append('\n');
			}
			text.Append("[font_size=32][b]").Append(Escape(Loc.Get(section.headingKey))).Append("[/b][/font_size]\n");
			foreach (CreditEntryData entry in section.entries)
			{
				if (entry != null)
				{
					AppendEntry(text, entry);
				}
			}
		}
		_body.Text = text.ToString();
	}

	static void AppendEntry(StringBuilder text, CreditEntryData entry)
	{
		if (!string.IsNullOrEmpty(entry.work))
		{
			text.Append(Escape(Loc.Format(Loc.Keys.credits_work_by, entry.work, entry.author)));
		}
		else
		{
			text.Append(Escape(entry.author));
			if (entry.roleKey != null && !entry.roleKey.IsEmpty)
			{
				text.Append(" — ").Append(Escape(Loc.Get(entry.roleKey)));
			}
		}
		text.Append('\n');
		if (!string.IsNullOrEmpty(entry.licenseName))
		{
			string license = string.IsNullOrEmpty(entry.licenseUrl)
				? Escape(entry.licenseName)
				: Link(entry.licenseName, entry.licenseUrl);
			text.Append("[font_size=20]").Append(Loc.Format(Loc.Keys.credits_licensed_under, license)).Append("[/font_size]\n");
		}
		if (!string.IsNullOrEmpty(entry.sourceUrl))
		{
			text.Append("[font_size=20]").Append(Loc.Format(Loc.Keys.credits_source, Link(entry.sourceUrl, entry.sourceUrl))).Append("[/font_size]\n");
		}
		text.Append('\n');
	}

	// The URL is printed in full as well as linked: a gamepad can't click it,
	// and a licence asks for it to be shown.
	static string Link(string label, string url)
	{
		return $"[url={url}][u]{Escape(label)}[/u][/url]";
	}

	static string Escape(string s)
	{
		return s.Replace("[", "[lb]");
	}
}
