using Godot;
using System;
using System.Collections.Generic;

// The game's view of a conversation. A ConversationRunner decides what happens
// (ConversationRunner.cs); this is its host: the NPC's lines type out in a
// SpeechBubble spawned over the speaker's head, one `responseOptionScene` per
// visible response spawns into `responseOptionsContainer`, the box at the bottom
// of the screen, and every action the runner hands over is run for real. The
// last line's bubble stays up while the player chooses.
//
// Inscriptions (signposts, knowledge stones) use the same panel as a one-line
// reading with no runner — ShowReadable.
//
// Input: ui_accept reveals the typing line, then moves past it; ui_cancel closes
// unless the branch showing is not dismissable. In the chooser, gamepad ui_up /
// ui_down + ui_accept work through the buttons' native focus chain. While an
// action holds the conversation (NamePlayerAction) whatever holds it owns the
// input.
//
// While open, gameClient.InputSuppressed flips on so the same press that
// reveals / advances the line doesn't also fall through to the gameplay
// buttons in Player.ProcessInput.
[GlobalClass]
public partial class ConversationController : Control, IConversationHost
{
	// Where the conversation's bubble is spawned. Lines are BBCode
	// (LanguageText.RenderBbcode), so narration renders in italics.
	[Export] SpeechBubbles bubbles;
	[Export] public GameClient gameClient;
	[Export] PackedScene responseOptionScene;
	[Export] Control responseOptionsContainer;
	[Export] Control responseContainer;
	// The player's press that finishes the typing line, moves to the next
	// one, or picks a response.
	[Export] AudioStreamPlayer advanceSound;

	// The conversation showing; null for an inscription, and while closed.
	ConversationRunner _runner;
	// What its actions act on, with the runner in it.
	ConversationContext _ctx;
	// Showing an inscription, which has one line and closes on the press after it.
	bool _readable;
	// This conversation's bubble; it closes itself if the speaker dies or
	// unloads, which ends the conversation.
	SpeechBubble _bubble;
	// The speaker's running vocalization, cut off by the next one so a fast
	// reader never stacks grunts.
	Fx _voice;
	Action _onClose;
	// Show() before its runner has called Opened.
	ConversationContext _opening;
	Action _openingClose;
	// Set while a conversation replaced by another is put away, whose close must
	// not tear down the new one.
	bool _replacing;

	// Live response buttons spawned into responseOptionsContainer; tracked
	// separately so we can free them on branch transition / close without
	// touching the Label that shares the container.
	readonly List<Button> _responseButtons = new();

	public bool IsOpen => Visible;
	public ConversationRunner Runner => _runner;
	// The line the bubble is typing, as rendered. For checks.
	public string ShownLine { get; private set; }
	// The choices on screen, in order. For checks.
	public IReadOnlyList<Button> ChoiceButtons => _responseButtons;
	// A line is up that the accept press reveals or moves past.
	// Every action as it is run, before it runs. For checks.
	public Action<ConversationActionCall> onActionRun;
	public bool IsTyping => Visible && (_readable || _runner?.State == ConversationRunner.EState.Typing);

	public override void _Ready()
	{
		Visible = false;
	}

	// Opens the panel on a conversation: on ctx.openAt, or the first entry whose
	// condition passes. `onClose` runs exactly once either way — at once when
	// nothing opens.
	public void Show(ConversationData conversation, ConversationContext ctx, Action onClose = null)
	{
		if (conversation == null)
		{
			onClose?.Invoke();
			return;
		}
		var runner = new ConversationRunner(conversation, ctx, this);
		ctx.runner = runner;
		ctx.conversation = conversation;
		_opening = ctx;
		_openingClose = onClose;
		bool opened = runner.Start(ctx.openAt);
		_opening = default;
		_openingClose = null;
		if (!opened)
		{
			onClose?.Invoke();
		}
	}

	// Types `bbcode` out over `source` (a signpost, a knowledge stone) and
	// closes on the press after it is fully shown.
	public void ShowReadable(string bbcode, IInteractive source, Action onClose = null)
	{
		if (string.IsNullOrEmpty(bbcode) || source == null)
		{
			return;
		}
		Close();
		_runner = null;
		_readable = true;
		_ctx = new ConversationContext { player = gameClient?.Player };
		Open(source, onClose, inscribed: true);
		ShowSpeaker(npcSpeaking: true);
		RefreshNameBox();
		ShowLine(bbcode);
	}

	void Open(IInteractive anchor, Action onClose, bool inscribed)
	{
		_onClose = onClose;
		if (gameClient != null)
		{
			gameClient.InputSuppressed = true;
		}
		Visible = true;
		if (SpeechBubble.IsShowing(_bubble))
		{
			_bubble.Close();
		}
		_bubble = bubbles?.Spawn(anchor, inscribed);
	}

	public void Close()
	{
		if (!Visible)
		{
			return;
		}
		if (_runner != null && _runner.IsOpen)
		{
			// Comes back through Closed.
			_runner.Close();
			return;
		}
		TearDown();
	}

	void TearDown()
	{
		if (!Visible)
		{
			return;
		}
		Visible = false;
		if (SpeechBubble.IsShowing(_bubble))
		{
			_bubble.Close();
		}
		_bubble = null;
		ClearResponseButtons();
		_runner = null;
		_readable = false;
		ShownLine = null;
		if (gameClient != null)
		{
			gameClient.InputSuppressed = false;
		}
		Action cb = _onClose;
		_onClose = null;
		cb?.Invoke();
	}

	// The player's accept press: reveals a line still typing, else moves past it.
	public void Accept()
	{
		if (_readable)
		{
			if (!IsLineFullyRevealed)
			{
				_bubble.RevealAll();
				return;
			}
			Close();
			return;
		}
		if (_runner == null || !_runner.CanAdvance)
		{
			return;
		}
		if (_runner.HasLine && !IsLineFullyRevealed)
		{
			_bubble.RevealAll();
			return;
		}
		_runner.Advance();
	}

	// The player's cancel press.
	public void Cancel()
	{
		if (_readable || _runner == null || _runner.CanDismiss)
		{
			Close();
		}
	}

	bool IsLineFullyRevealed => _bubble == null || _bubble.IsFullyRevealed;

	// ---- IConversationHost -------------------------------------------------------------

	public void Opened(ConversationRunner runner)
	{
		ConversationRunner replaced = _runner;
		_runner = runner;
		_readable = false;
		_ctx = _opening;
		if (replaced != null && replaced != runner && replaced.IsOpen)
		{
			_replacing = true;
			replaced.Close();
			_replacing = false;
		}
		Open(_ctx.speaker, _openingClose, inscribed: false);
	}

	public void BranchStarted(ConversationBranch branch)
	{
		ClearResponseButtons();
		ShowSpeaker(npcSpeaking: true);
		RefreshNameBox();
	}

	// Loads a whole line into the bubble with nothing yet revealed.
	public void ShowLine(string bbcode)
	{
		ShownLine = bbcode;
		_bubble?.Begin(bbcode);
	}

	// Condition-gated responses stay hidden even in debug — the debug toggle is
	// for the language-comprehension gate only, which shows its hidden responses
	// as disabled buttons with their score and roll.
	public int ShowChoices(IReadOnlyList<ConversationChoice> choices)
	{
		ClearResponseButtons();
		if (responseOptionScene == null || responseOptionsContainer == null)
		{
			return 0;
		}
		bool debug = CVars.debugConversation.Value;
		foreach (ConversationChoice choice in choices)
		{
			ConversationVisibility.ResponseVisibilityResult vis = choice.Visibility;
			if (!vis.ConditionPassed || (!vis.Visible && !debug))
			{
				continue;
			}
			SpawnResponseButton(choice, enabled: vis.Visible, debug ? FormatDebugSuffix(vis) : null);
		}
		return _responseButtons.Count;
	}

	public void AwaitChoice()
	{
		ShowSpeaker(npcSpeaking: false);
		// CallDeferred — focus must be grabbed after the button is in the
		// tree and laid out, otherwise GrabFocus is a silent no-op. Find
		// the first enabled button so debug-disabled rows don't trap
		// initial focus.
		for (int i = 0; i < _responseButtons.Count; i++)
		{
			if (!_responseButtons[i].Disabled)
			{
				_responseButtons[i].CallDeferred(Control.MethodName.GrabFocus);
				break;
			}
		}
	}

	public void Run(ConversationActionCall call)
	{
		onActionRun?.Invoke(call);
		call.Action.Execute(_ctx);
	}

	// An action may have introduced the speaker (LearnNameAction).
	public void ActionsRan()
	{
		RefreshNameBox();
	}

	// The speaker's talk clip, from the speaker, in its voice's pitch. Plays as
	// the conversation opens and wherever a `vocalize` action asks for it.
	public void Vocalize()
	{
		if (_voice != null && IsInstanceValid(_voice))
		{
			_voice.Stop();
		}
		_voice = null;
		VoiceData voice = _ctx.speakerVoice;
		if (voice?.talk == null || _ctx.speaker == null || !IsInstanceValid(_ctx.speaker))
		{
			return;
		}
		_voice = Fx.Create(voice.talk, _ctx.speaker, Vector3.Zero, voice.pitchShift);
	}

	public void Closed()
	{
		if (!_replacing)
		{
			TearDown();
		}
	}

	// ---- Buttons -------------------------------------------------------------------------

	static string FormatDebugSuffix(ConversationVisibility.ResponseVisibilityResult vis)
	{
		int scorePct = Mathf.RoundToInt(vis.CombinedScore * 100f);
		int rollPct = Mathf.RoundToInt(vis.Roll * 100f);
		return $"[{scorePct}% / {rollPct}%]";
	}

	void SpawnResponseButton(ConversationChoice choice, bool enabled, string debugSuffix)
	{
		Node instance = responseOptionScene.Instantiate();
		if (instance is not Button btn)
		{
			GD.PushError($"ConversationController: responseOptionScene root must be a Button (got {instance?.GetType().Name ?? "null"})");
			instance?.QueueFree();
			return;
		}
		// A silent / continue option has no text at all. A player response is
		// never scrambled — it is what the party MEANS to say, not what they
		// manage to pronounce, so it reads plainly whatever the tongue.
		// Comprehension still gates it: ConversationVisibility scores the same
		// text and hides the options the party couldn't follow.
		string label = choice.Text.Length == 0 ? "..." : LanguageText.Strip(choice.Text, _ctx.player);
		if (debugSuffix != null)
		{
			label += " " + debugSuffix;
		}
		btn.Text = label;
		btn.Disabled = !enabled;
		// Disabled buttons don't emit Pressed, so it's safe to connect
		// unconditionally.
		ConversationResponse response = choice.Response;
		btn.Pressed += () => OnResponsePressed(response);
		// FocusAll is the Button default, but be explicit so a custom
		// scene with focus_mode overridden still navigates.
		btn.FocusMode = FocusModeEnum.All;
		responseOptionsContainer.AddChild(btn);
		_responseButtons.Add(btn);
	}

	void OnResponsePressed(ConversationResponse response)
	{
		// A held chooser's buttons are still on screen and clickable.
		if (_runner == null || !_runner.CanPick)
		{
			return;
		}
		advanceSound?.Play();
		_runner.Pick(response);
	}

	void ClearResponseButtons()
	{
		for (int i = 0; i < _responseButtons.Count; i++)
		{
			_responseButtons[i].QueueFree();
		}
		_responseButtons.Clear();
	}

	// ---- Frames and input ------------------------------------------------------------

	// The bubble closed itself: the speaker died or its chunk unloaded.
	public override void _Process(double delta)
	{
		if (Visible && !SpeechBubble.IsShowing(_bubble))
		{
			Close();
		}
	}

	public override void _UnhandledInput(InputEvent e)
	{
		// While held, whatever holds it owns the input.
		if (!Visible || _runner?.IsHeld == true)
		{
			return;
		}
		// Cancel works in both typing and choosing — Button doesn't consume
		// ui_cancel so the event makes it here from focused response buttons
		// too.
		if (e.IsActionPressed("ui_cancel"))
		{
			GetViewport().SetInputAsHandled();
			Cancel();
			return;
		}
		// Accept-to-advance is only the typewriter's concern. While choosing,
		// the focused Button's _gui_input handles ui_accept and emits Pressed,
		// which routes through OnResponsePressed.
		if (!IsTyping || !e.IsActionPressed("ui_accept"))
		{
			return;
		}
		GetViewport().SetInputAsHandled();
		advanceSound?.Play();
		Accept();
	}

	// Swaps between the NPC talking (continue hint armed) and the party
	// choosing (response box up, the last line's bubble left on screen).
	void ShowSpeaker(bool npcSpeaking)
	{
		if (responseContainer != null)
		{
			responseContainer.Visible = !npcSpeaking;
		}
		if (_bubble != null)
		{
			_bubble.AwaitingContinue = npcSpeaking;
		}
	}

	// The speaker's name once the party knows it, their description until then,
	// and no tab at all for a source that has neither.
	void RefreshNameBox()
	{
		if (_bubble == null)
		{
			return;
		}
		StringName key = _runner?.Conversation?.SpeakerLocKey(_ctx.sim?.WorldState?.SimState);
		_bubble.SetSpeakerName(IsBlank(key) ? null : Loc.Get(key));
	}

	static bool IsBlank(StringName name)
	{
		return name is null || name.IsEmpty;
	}
}
