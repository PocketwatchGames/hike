using Godot;

// A comic speech bubble whose tail points at an IHudAnchored's hudPosition
// (above a speaker's head, a sign's plate): body, name tab, tail, and a continue hint.
// Spawned by SpeechBubbles; the owner (ConversationController, Hud's need
// remarks) says what to show and when to advance. The body (a TypingText)
// types and sizes the line, the bubble places it.
//
// A bubble is single-use: Close frees it, and it closes itself when its anchor
// dies or an auto-dismissing line has faded. Owners test it with IsShowing.
//
// The root is a full-screen, input-ignoring Control, so its local space IS
// the space GameClient.ProjectToScreen returns; body, tab and hint are
// positioned in it by hand every frame.
[GlobalClass]
public partial class SpeechBubble : Control
{
	[Export] TypingText body;
	[Export] Control nameTab;
	[Export] Label nameLabel;
	// The framed continue hint (a ButtonHint inside its own backing panel).
	[Export] Control continueHint;
	// Drawn after the body so its fill covers the body's border where the
	// tail joins it.
	[Export] Control tail;

	// Screen pixels kept clear at every window edge.
	[Export(PropertyHint.Range, "0,200,1")] public float screenMargin = 24f;
	// Vertical distance from the anchor's projected point to the body's edge.
	[Export(PropertyHint.Range, "0,200,1")] public float tailLength = 36f;
	// Width of the tail where it meets the body.
	[Export(PropertyHint.Range, "4,200,1")] public float tailBaseWidth = 28f;
	// Name tab's top-left, relative to the body's top-left.
	[Export] public Vector2 nameTabOffset = new Vector2(16f, -28f);
	// Hint sits inside the body's bottom-right corner by this much, straddling
	// the bottom border vertically.
	[Export(PropertyHint.Range, "0,200,1")] public float continueHintInset = 16f;
	// Theme type variation for the body text of an inscription (signpost,
	// knowledge stone); spoken lines use the plain RichTextLabel style.
	[Export] public StringName inscriptionTextVariation;
	// An auto-dismissing line (BeginAutoDismiss) stays up this many seconds
	// once fully typed, then fades over fadeSeconds and closes.
	[Export(PropertyHint.Range, "0,10,0.1")] public float holdSeconds = 2.5f;
	[Export(PropertyHint.Range, "0,3,0.05")] public float fadeSeconds = 0.4f;

	IHudAnchored _anchor;
	bool _open;
	bool _flipped;
	Vector2 _tailTip;
	bool _autoDismiss;
	float _holdLeft;
	float _fadeLeft;

	// While true, the hint shows once the line is fully revealed. The owner
	// turns it off while the player is choosing a response.
	public bool AwaitingContinue { get; set; }

	public bool IsFullyRevealed => body == null || body.IsFullyRevealed;

	bool HasLiveAnchor => _anchor != null && (_anchor is not GodotObject obj || IsInstanceValid(obj));

	// False once `bubble` has closed, for any reason, or was never spawned.
	public static bool IsShowing(SpeechBubble bubble)
	{
		return bubble != null && IsInstanceValid(bubble) && bubble._open;
	}

	public override void _Ready()
	{
		Visible = false;
		MouseFilter = MouseFilterEnum.Ignore;
		if (tail != null)
		{
			tail.Draw += DrawTail;
		}
	}

	// `inscribed`: the text is carved or written on `anchor`, not spoken by it.
	// Called by SpeechBubbles.Spawn.
	public void Open(IHudAnchored anchor, bool inscribed)
	{
		_anchor = anchor;
		_open = true;
		body?.SetTextVariation(inscribed ? inscriptionTextVariation : null);
		Visible = true;
	}

	public void Close()
	{
		if (!_open)
		{
			return;
		}
		_open = false;
		_anchor = null;
		Visible = false;
		QueueFree();
	}

	// The tab shows `name`; null or empty hides it.
	public void SetSpeakerName(string name)
	{
		if (nameTab == null || nameLabel == null)
		{
			return;
		}
		bool has = !string.IsNullOrEmpty(name);
		nameLabel.Text = has ? name : string.Empty;
	}

	// Loads a whole BBCode line with nothing revealed yet; an empty line hides
	// the bubble until the next one.
	public void Begin(string bbcode)
	{
		_autoDismiss = false;
		Modulate = Colors.White;
		body?.Begin(bbcode);
		UpdateLayout();
	}

	// Types `bbcode` out, holds, fades and closes on its own — no press.
	public void BeginAutoDismiss(string bbcode)
	{
		AwaitingContinue = false;
		Begin(bbcode);
		_autoDismiss = true;
		_holdLeft = holdSeconds;
		_fadeLeft = fadeSeconds;
	}

	public void RevealAll()
	{
		body?.RevealAll();
	}

	public override void _Process(double delta)
	{
		if (!_open)
		{
			return;
		}
		if (!HasLiveAnchor)
		{
			Close();
			return;
		}
		if (_autoDismiss && !TickAutoDismiss((float)delta))
		{
			return;
		}
		UpdateLayout();
	}

	// Wall clock: the fade is presentational. False once it has closed.
	bool TickAutoDismiss(float delta)
	{
		if (!IsFullyRevealed)
		{
			return true;
		}
		if (_holdLeft > 0f)
		{
			_holdLeft -= delta;
			return true;
		}
		_fadeLeft -= delta;
		if (_fadeLeft <= 0f)
		{
			Close();
			return false;
		}
		Modulate = new Color(1f, 1f, 1f, fadeSeconds > 0f ? _fadeLeft / fadeSeconds : 0f);
		return true;
	}

	void UpdateLayout()
	{
		bool show = body != null && body.HasText && HasLiveAnchor;
		if (body != null)
		{
			body.Visible = show;
		}
		if (tail != null)
		{
			tail.Visible = show;
		}
		if (nameTab != null && !show)
		{
			nameTab.Visible = false;
		}
		else if (nameTab != null)
		{
			nameTab.Visible = nameLabel != null && !string.IsNullOrEmpty(nameLabel.Text);
		}
		if (continueHint != null)
		{
			continueHint.Visible = show && AwaitingContinue && IsFullyRevealed;
		}
		if (!show || GameClient.Current == null)
		{
			return;
		}

		// Free-floating controls (no container parent) only take their minimum
		// size when told to.
		body.ResetSize();
		nameTab?.ResetSize();
		continueHint?.ResetSize();

		Vector2 anchor = GameClient.Current.ProjectToScreen(_anchor.hudPosition);
		Vector2 screen = Size;
		Vector2 bodySize = body.Size;
		float tabRise = nameTab != null && nameTab.Visible ? Mathf.Max(0f, -nameTabOffset.Y) : 0f;

		float x = anchor.X - bodySize.X * 0.5f;
		x = Mathf.Clamp(x, screenMargin, Mathf.Max(screenMargin, screen.X - screenMargin - bodySize.X));
		float y = anchor.Y - tailLength - bodySize.Y;
		// No room above the speaker: hang the bubble below and point the tail up.
		_flipped = y - tabRise < screenMargin;
		if (_flipped)
		{
			y = anchor.Y + tailLength;
		}
		y = Mathf.Clamp(y, screenMargin + tabRise, Mathf.Max(screenMargin + tabRise, screen.Y - screenMargin - bodySize.Y));
		Vector2 bodyPos = SnapToArtPixel(new Vector2(x, y));
		body.Position = bodyPos;

		if (nameTab != null && nameTab.Visible)
		{
			nameTab.Position = SnapToArtPixel(bodyPos + nameTabOffset);
		}
		if (continueHint != null && continueHint.Visible)
		{
			Vector2 hintSize = continueHint.Size;
			continueHint.Position = SnapToArtPixel(new Vector2(
				bodyPos.X + bodySize.X - continueHintInset - hintSize.X,
				bodyPos.Y + bodySize.Y - hintSize.Y * 0.5f));
		}
		_tailTip = anchor;
		tail?.QueueRedraw();
	}

	PixelStyleBoxFlat BodyStyle => body?.GetThemeStylebox("panel") as PixelStyleBoxFlat;

	// Rounds to the body style's art-pixel grid, so the bubble's stepped edges
	// land on whole screen pixels the way its text does.
	Vector2 SnapToArtPixel(Vector2 p)
	{
		int size = BodyStyle?.pixelSize ?? 1;
		return new Vector2(Mathf.Round(p.X / size) * size, Mathf.Round(p.Y / size) * size);
	}

	// A triangle from the body's near edge to the anchor, rasterized on the body
	// style's art-pixel grid one row at a time. The base slides along that edge to
	// stay under the speaker, kept clear of the rounded corners and (on the bottom
	// edge) the continue hint.
	void DrawTail()
	{
		PixelStyleBoxFlat style = BodyStyle;
		if (body == null || !body.Visible || style == null)
		{
			return;
		}
		int px = style.pixelSize;
		Vector2 bodyPos = body.Position;
		Vector2I art = style.ArtSize(body.Size);
		int border = style.borderWidth;

		// Everything below is in art pixels relative to the body's top-left.
		Vector2 tip = (_tailTip - bodyPos) / px;
		float half = tailBaseWidth * 0.5f / px;
		float minX = style.cornerRadius + half;
		float maxX = art.X - style.cornerRadius - half;
		if (!_flipped && continueHint != null)
		{
			maxX -= (continueHintInset + continueHint.Size.X) / px;
		}
		float baseX = maxX >= minX ? Mathf.Clamp(tip.X, minX, maxX) : art.X * 0.5f;
		// Rows run outward from the edge: down from the bottom, or up from the top.
		int dir = _flipped ? -1 : 1;
		int firstRow = _flipped ? -1 : art.Y;
		int rows = Mathf.Max(1, Mathf.RoundToInt(_flipped ? -tip.Y : tip.Y - art.Y));

		// Erase the body's border across the tail's mouth.
		int mouthLeft = Mathf.RoundToInt(baseX - half) + border;
		int mouthRight = Mathf.RoundToInt(baseX + half) - border;
		for (int b = 1; b <= border; b++)
		{
			DrawArtSpan(bodyPos, px, firstRow - dir * b, mouthLeft, mouthRight, style.bgColor);
		}
		for (int k = 0; k < rows; k++)
		{
			float t = (k + 0.5f) / rows;
			float center = Mathf.Lerp(baseX, tip.X, t);
			float halfWidth = half * (1f - t);
			int left = Mathf.RoundToInt(center - halfWidth);
			int right = Mathf.Max(left + 1, Mathf.RoundToInt(center + halfWidth));
			int row = firstRow + dir * k;
			DrawArtSpan(bodyPos, px, row, left, right, border > 0 ? style.borderColor : style.bgColor);
			DrawArtSpan(bodyPos, px, row, left + border, right - border, style.bgColor);
		}
	}

	// Art columns [left, right) of art row `row`.
	void DrawArtSpan(Vector2 bodyPos, int px, int row, int left, int right, Color color)
	{
		if (right <= left)
		{
			return;
		}
		tail.DrawRect(new Rect2(bodyPos.X + left * px, bodyPos.Y + row * px, (right - left) * px, px), color);
	}
}
