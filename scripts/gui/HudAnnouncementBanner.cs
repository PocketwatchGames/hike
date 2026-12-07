using Godot;
using System.Collections.Generic;

// The centre-screen region for things the party has just LEARNED (a recipe, a
// language, an identified item, a trait). Owns its own queue: each
// announcement fades in, holds, fades out, and only then does the next one
// start, so a burst of discoveries reads one at a time instead of overwriting.
// An announcement carrying progress fills a bar from its old value to its new one.
//
// Two cards share the region, one showing at a time: the text card, and for a
// TraitGained the trait's own info card.
//
// Presentational, so timing is the node's tween (wall clock) — not dragged by
// slow-mo. Visual style lives on the scene; only the text comes from the data.
[GlobalClass]
public partial class HudAnnouncementBanner : Control
{
	[Export] public Control textCard;
	[Export] public Label label;
	// Optional default entry sound; an Announcement.sound overrides it.
	[Export] public AudioStreamPlayer sound;
	// Shown only for an announcement carrying progress (language understanding).
	// Its range is 0..1.
	[Export] public ProgressBar progressBar;
	// Shown only for an announcement carrying a revealIcon (a rune learned). It
	// fades in after the banner is up, over revealFadeSeconds.
	[Export] public TextureRect revealIcon;
	[Export(PropertyHint.Range, "0,5,0.05")] public float revealFadeSeconds = 1.2f;

	[Export(PropertyHint.Range, "0,5,0.05")] public float fadeInSeconds = 0.4f;
	[Export(PropertyHint.Range, "0,20,0.1")] public float holdSeconds = 2.5f;
	[Export(PropertyHint.Range, "0,5,0.05")] public float fadeOutSeconds = 0.8f;
	// A progress announcement replaces holdSeconds with these three: the bar sits
	// at its old value, fills (its percentage label counting with it), then rests
	// at the new value before the fade out.
	[Export(PropertyHint.Range, "0,5,0.05")] public float progressHoldBeforeSeconds = 0.5f;
	[Export(PropertyHint.Range, "0,5,0.05")] public float progressFillSeconds = 1.5f;
	[Export(PropertyHint.Range, "0,5,0.05")] public float progressHoldAfterSeconds = 1.5f;
	// A TraitGained shows this card, held for traitHoldSeconds.
	[Export] public StatusEffectInfoPanel traitCard;
	[Export(PropertyHint.Range, "0,20,0.1")] public float traitHoldSeconds = 5f;

	readonly Queue<Announcement> _queue = new();
	Tween _tween;
	bool _showing;
	AudioStream _defaultStream;

	public override void _Ready()
	{
		_defaultStream = sound?.Stream;
		MouseFilter = MouseFilterEnum.Ignore;
		HideCard(textCard);
		HideCard(traitCard);
	}

	public void Enqueue(Announcement a)
	{
		if (a == null)
		{
			return;
		}
		_queue.Enqueue(a);
		if (!_showing)
		{
			ShowNext();
		}
	}

	void ShowNext()
	{
		HideCard(textCard);
		HideCard(traitCard);
		if (_queue.Count == 0)
		{
			_showing = false;
			return;
		}
		_showing = true;
		Announcement a = _queue.Dequeue();
		if (a.type == EAnnouncementType.TraitGained && traitCard != null && a.subject is StatusEffectData trait)
		{
			traitCard.SetStatusEffect(trait);
			Play(traitCard, a.sound, traitHoldSeconds);
			return;
		}
		if (textCard == null)
		{
			ShowNext();
			return;
		}
		if (label != null)
		{
			label.Text = FormatText(a);
		}
		bool hasProgress = progressBar != null && a.progressTo.HasValue;
		if (progressBar != null)
		{
			progressBar.Visible = hasProgress;
			if (hasProgress)
			{
				progressBar.Value = a.progressFrom ?? a.progressTo.Value;
			}
		}
		bool hasReveal = revealIcon != null && a.revealIcon != null;
		if (revealIcon != null)
		{
			revealIcon.Visible = hasReveal;
			revealIcon.Texture = a.revealIcon;
			revealIcon.Modulate = new Color(1f, 1f, 1f, 0f);
		}
		PlaySound(a.sound);
		_tween?.Kill();
		textCard.Visible = true;
		_tween = CreateTween();
		_tween.TweenProperty(textCard, "modulate:a", 1f, fadeInSeconds);
		if (hasProgress)
		{
			_tween.TweenInterval(progressHoldBeforeSeconds);
			_tween.TweenProperty(progressBar, "value", (double)a.progressTo.Value, progressFillSeconds)
				.SetTrans(Tween.TransitionType.Cubic)
				.SetEase(Tween.EaseType.Out);
			_tween.TweenInterval(progressHoldAfterSeconds);
		}
		else if (hasReveal)
		{
			_tween.TweenProperty(revealIcon, "modulate:a", 1f, revealFadeSeconds);
			_tween.TweenInterval(holdSeconds);
		}
		else
		{
			_tween.TweenInterval(holdSeconds);
		}
		FadeOutThenNext(textCard);
	}

	// Fades `card` in, holds it `holdSeconds`, fades it out, then the next.
	void Play(Control card, AudioStream stream, float holdSeconds)
	{
		PlaySound(stream);
		_tween?.Kill();
		card.Visible = true;
		_tween = CreateTween();
		_tween.TweenProperty(card, "modulate:a", 1f, fadeInSeconds);
		_tween.TweenInterval(holdSeconds);
		FadeOutThenNext(card);
	}

	void FadeOutThenNext(Control card)
	{
		_tween.TweenProperty(card, "modulate:a", 0f, fadeOutSeconds);
		// Deferred: starting the next tween from inside this one's completion
		// callback would kill the tween that is still finishing.
		_tween.TweenCallback(Callable.From(() => Callable.From(ShowNext).CallDeferred()));
	}

	static void HideCard(Control card)
	{
		if (card == null)
		{
			return;
		}
		card.Visible = false;
		card.Modulate = new Color(card.Modulate.R, card.Modulate.G, card.Modulate.B, 0f);
	}

	void PlaySound(AudioStream overrideStream)
	{
		if (sound == null)
		{
			return;
		}
		sound.Stream = overrideStream ?? _defaultStream;
		if (sound.Stream != null)
		{
			sound.Play();
		}
	}

	// Title on the first line, subtitle (the thing learned) under it.
	static string FormatText(Announcement a)
	{
		string title = a.title ?? string.Empty;
		string subtitle = a.subtitle ?? string.Empty;
		if (string.IsNullOrEmpty(subtitle))
		{
			return title;
		}
		if (string.IsNullOrEmpty(title))
		{
			return subtitle;
		}
		return $"{title}\n{subtitle}";
	}
}
