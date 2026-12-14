using Godot;
using System;
using System.Collections.Generic;

// HUD panel that runs a ConversationData: the NPC's lines type out in a
// SpeechBubble spawned over the speaker's head, then one `responseOptionScene` per
// visible response spawns into `responseOptionsContainer`, the box at the
// bottom of the screen. The last line's bubble stays up while the player
// chooses. Picking a response fires its actions, advances to its destination
// branch (or closes the panel if the destination is empty), and starts the
// next branch's typewriter.
//
// Inscriptions (signposts, knowledge stones) run through the same panel as a
// one-line conversation with no responses — ShowReadable.
//
// State machine:
//   Hidden    — panel offscreen, no conversation
//   Typing    — bubble walking the lines; ui_accept reveals
//               then advances, ui_cancel closes (unless the
//               branch showing is not dismissable)
//   Choosing  — response buttons visible, focus on the first one;
//               gamepad ui_up/ui_down + ui_accept work via the buttons'
//               native focus chain, ui_cancel still closes from this
//               controller's _UnhandledInput
//
// Either state can be HELD by an action that needs the player before the
// conversation goes on (NamePlayerAction): Hold() freezes input, and whatever
// would have followed the actions runs on Release().
//
// Response visibility uses ConversationVisibility (combines authored
// condition + per-response RNG vs. language comprehension). If a branch's
// visible-response set is empty, the conversation ends — there's no "press
// to dismiss" prompt because the typewriter's last ui_accept is what
// transitioned us here.
//
// While open, gameClient.InputSuppressed flips on so the same press that
// reveals / advances the line doesn't also fall through to the gameplay
// buttons in Player.ProcessInput.
[GlobalClass]
public partial class ConversationController : Control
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

	enum EState { Hidden, Typing, Choosing }
	EState _state = EState.Hidden;

	// Stored across the active conversation so response presses can look
	// up their destination branch and fire actions with the same context
	// the entry was opened with.
	ConversationData _conversation;
	ConversationContext _ctx;
	ConversationBranch _currentBranch;
	// Each side's tongue carries over until that side switches it. The NPC's
	// starts at the speaker's default and changes on a branch with a language;
	// the player's is null (follow the NPC) until they pick a response with a
	// language, and then stays.
	LanguageData _npcLanguage;
	LanguageData _playerLanguage;

	// A branch's paragraphs as authored, each rendered only as it begins so it
	// reflects whatever an earlier paragraph's actions changed ([player_name]
	// after name_player). An inscription's single entry is already rendered.
	readonly List<string> _lines = new();
	// The ConversationLine behind each entry of _lines, for its actions. Null
	// for an inscription, which has none.
	readonly List<ConversationLine> _lineData = new();
	int _lineIndex;
	// This conversation's bubble; it closes itself if the speaker dies or
	// unloads, which ends the conversation.
	SpeechBubble _bubble;
	// The speaker's running vocalization, cut off by the next one so a fast
	// reader never stacks grunts.
	Fx _voice;
	Action _onClose;

	// Live response buttons spawned into responseOptionsContainer; tracked
	// separately so we can free them on branch transition / close without
	// touching the Label that shares the container.
	readonly List<Button> _responseButtons = new();

	// Outstanding Hold()s, and what runs once the last is released.
	int _holds;
	Action _resume;

	public bool IsOpen => Visible;
	bool IsHeld => _holds > 0;

	// Pauses the conversation where it stands: input is ignored, and what
	// follows the actions being fired runs only once every hold is released.
	// No-op while closed.
	public void Hold()
	{
		if (Visible)
		{
			_holds++;
		}
	}

	public void Release()
	{
		if (_holds == 0)
		{
			return;
		}
		_holds--;
		if (_holds > 0)
		{
			return;
		}
		Action next = _resume;
		_resume = null;
		if (Visible)
		{
			next?.Invoke();
		}
	}

	public override void _Ready()
	{
		Visible = false;
	}

	// Open the panel on a conversation. Picks the entry branch (or opens on
	// ctx.openAt), fires its actions, then kicks the typewriter. Does nothing
	// if no entry condition matches or the resolved branch is missing. `onClose` runs exactly once
	// either way — at once when nothing opens.
	public void Show(ConversationData conversation, ConversationContext ctx, Action onClose = null)
	{
		if (conversation == null)
		{
			onClose?.Invoke();
			return;
		}
		bool opensAt = ctx.openAt is not null && !ctx.openAt.IsEmpty;
		ConversationEntry entry = opensAt ? null : SelectEntry(conversation, ctx);
		if (!opensAt && entry == null)
		{
			onClose?.Invoke();
			return;
		}
		StringName branchName = opensAt ? ctx.openAt : entry.branch;
		ConversationBranch branch = conversation.FindBranch(branchName);
		if (branch == null)
		{
			// Warned, like the exit-group miss below: an entry naming a branch
			// the conversation does not contain is a DATA error, and returning
			// silently here is indistinguishable from the NPC having nothing to
			// say. In game it reads as the interact prompt flickering once and
			// the panel never opening — with nothing in the log to look up.
			GD.PushWarning($"ConversationController: entry branch '{branchName}' not found in "
				+ $"'{conversation.ResourcePath}' — the conversation has "
				+ $"{conversation.branches?.Count ?? 0} branch(es), so this NPC cannot speak.");
			onClose?.Invoke();
			return;
		}

		_conversation = conversation;
		_ctx = ctx;
		// Set on our stored copy so actions / visibility checks downstream
		// see the same controller reference an OpenShopAction would close.
		_ctx.controller = this;
		_ctx.conversation = conversation;
		_npcLanguage = ctx.speakerLanguage;
		_playerLanguage = null;
		Open(ctx.speaker, onClose, inscribed: false);

		// Fire actions AFTER the panel is wired up so an action that wants
		// to take over the screen (OpenShopAction etc.) can call Close()
		// and have it actually dismiss before StartBranch runs.
		FireActions(entry?.actions, _ctx);
		AfterActions(() =>
		{
			Vocalize();
			StartBranch(branch);
		});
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
		_conversation = null;
		_currentBranch = null;
		_ctx = new ConversationContext { player = gameClient?.Player, controller = this };
		Open(source, onClose, inscribed: true);
		ShowSpeaker(npcSpeaking: true);
		RefreshNameBox();
		_lines.Add(bbcode);
		_lineData.Add(null);
		_lineIndex = 0;
		_state = EState.Typing;
		BeginLine(bbcode);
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
		Visible = false;
		if (SpeechBubble.IsShowing(_bubble))
		{
			_bubble.Close();
		}
		_bubble = null;
		ClearResponseButtons();
		_lines.Clear();
		_lineData.Clear();
		_lineIndex = 0;
		_state = EState.Hidden;
		_conversation = null;
		_currentBranch = null;
		_holds = 0;
		_resume = null;
		if (gameClient != null)
		{
			gameClient.InputSuppressed = false;
		}
		Action cb = _onClose;
		_onClose = null;
		cb?.Invoke();
	}

	// Set up the typewriter for `branch`. If the branch has no lines, jumps
	// straight to the response chooser (which will close the conversation
	// if no responses are visible either).
	void StartBranch(ConversationBranch branch)
	{
		_currentBranch = branch;
		_npcLanguage = branch.language ?? _npcLanguage;
		ClearResponseButtons();
		ShowSpeaker(npcSpeaking: true);
		RefreshNameBox();
		CollectLines(branch);
		_lineIndex = 0;
		_state = EState.Typing;
		if (_lines.Count == 0)
		{
			BeginLine(string.Empty);
			ShowResponseChooser();
			return;
		}
		BeginLine(RenderLine(0));
		FireActions(_lineData[0]?.startActions, _ctx);
	}

	// Loads a whole line into the bubble with nothing yet revealed.
	void BeginLine(string bbcode)
	{
		_bubble?.Begin(bbcode);
	}

	bool IsLineFullyRevealed => _bubble == null || _bubble.IsFullyRevealed;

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

	// Filter the current branch's responses through ConversationVisibility,
	// spawn buttons for the survivors, and grab focus on the first so
	// gamepad navigation lands somewhere sensible. Closes the conversation
	// if no response is visible.
	void ShowResponseChooser()
	{
		_state = EState.Choosing;
		ClearResponseButtons();
		if (_currentBranch == null)
		{
			Close();
			return;
		}
		// Look up the exit group. Empty exitGroup = clean end-of-branch
		// (typewriter done, last line's completeActions fired, nothing left).
		StringName exitGroup = _currentBranch.exitGroup;
		if (exitGroup == default || exitGroup == "" || _conversation == null)
		{
			Close();
			return;
		}
		ConversationResponseGroup group = FindGroup(_conversation, exitGroup);
		if (group == null || group.responses == null || responseOptionScene == null || responseOptionsContainer == null)
		{
			if (group == null)
			{
				GD.PushWarning($"ConversationController: exit group '{exitGroup}' not found in conversation");
			}
			Close();
			return;
		}

		// Visibility context = the group's canonical entry branch, NOT the
		// current branch. Keeps the visible set stable when looping back
		// through a follow-up branch with shorter / different text.
		ConversationBranch primary = FindPrimaryEntryBranch(_conversation, exitGroup);
		LanguageData primaryLang = primary?.language ?? _npcLanguage;
		// Look up the language tuning once. Falls back to a sensible default
		// if SimData is unavailable (e.g. very early bootstrap or tests).
		float grammarWeight = _ctx.sim?.SimData?.languageGrammarWeight ?? 0.2f;
		float visibilityFloor = _ctx.sim?.SimData?.conversationVisibilityFloor ?? 0.5f;
		// Pre-compute the branch score once; Compute mins it with each
		// response's own score so the bottleneck axis caps visibility.
		float branchComp = primary != null
			? ConversationVisibility.ComputeBranchComprehension(primary, primaryLang, _ctx.player, grammarWeight)
			: 1f;
		bool debug = CVars.debugConversation.Value;
		var offered = new List<ConversationResponse>();
		for (int i = 0; i < group.responses.Count; i++)
		{
			ConversationResponse r = group.responses[i];
			if (r == null)
			{
				continue;
			}
			ConversationVisibility.ResponseVisibilityResult vis =
				ConversationVisibility.Compute(r, _ctx, _npcLanguage, _playerLanguage, branchComp, grammarWeight, visibilityFloor);
			// Condition-gated responses stay hidden even in debug — the
			// debug toggle is for the language-comprehension gate only.
			if (!vis.ConditionPassed)
			{
				continue;
			}
			// Roll-hidden + debug-off: skip. Otherwise spawn the button,
			// disabling it when the roll failed so debug shows the gated
			// options visually but unselectable.
			if (!vis.Visible && !debug)
			{
				continue;
			}
			string debugSuffix = debug ? FormatDebugSuffix(vis) : null;
			SpawnResponseButton(r, enabled: vis.Visible, debugSuffix);
			if (vis.Visible)
			{
				offered.Add(r);
			}
		}
		if (_responseButtons.Count == 0)
		{
			Close();
			return;
		}
		// Only responses the player can actually pick are offered — a
		// debug-shown, roll-hidden one stays silent.
		foreach (ConversationResponse r in offered)
		{
			FireActions(r.startActions, _ctx);
			if (!Visible)
			{
				return;
			}
		}
		AfterActions(FocusResponses);
	}

	void FocusResponses()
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

	static ConversationResponseGroup FindGroup(ConversationData conv, StringName name)
	{
		if (conv.responseGroups == null)
		{
			return null;
		}
		for (int i = 0; i < conv.responseGroups.Count; i++)
		{
			ConversationResponseGroup g = conv.responseGroups[i];
			if (g != null && g.name == name)
			{
				return g;
			}
		}
		return null;
	}

	// Resolves the canonical entry branch for a response group. Walks
	// `branches` once: prefer the first branch whose exitGroup matches
	// and isPrimaryGroupEntry is true; fall back to the first branch
	// exiting to the group at all (so a one-incoming-branch group still
	// has an implicit context without authoring the checkbox). Returns
	// null if no branch exits to this group, which leaves branchComp=1
	// and visibility falls to response-only comprehension.
	static ConversationBranch FindPrimaryEntryBranch(ConversationData conv, StringName groupName)
	{
		if (conv.branches == null)
		{
			return null;
		}
		ConversationBranch fallback = null;
		for (int i = 0; i < conv.branches.Count; i++)
		{
			ConversationBranch b = conv.branches[i];
			if (b == null || b.exitGroup != groupName)
			{
				continue;
			}
			if (b.isPrimaryGroupEntry)
			{
				return b;
			}
			fallback ??= b;
		}
		return fallback;
	}

	static string FormatDebugSuffix(ConversationVisibility.ResponseVisibilityResult vis)
	{
		int scorePct = Mathf.RoundToInt(vis.CombinedScore * 100f);
		int rollPct = Mathf.RoundToInt(vis.Roll * 100f);
		return $"[{scorePct}% / {rollPct}%]";
	}

	void SpawnResponseButton(ConversationResponse response, bool enabled, string debugSuffix)
	{
		Node instance = responseOptionScene.Instantiate();
		if (instance is not Button btn)
		{
			GD.PushError($"ConversationController: responseOptionScene root must be a Button (got {instance?.GetType().Name ?? "null"})");
			instance?.QueueFree();
			return;
		}
		StringName key = response.textLocKey;
		string label;
		if (key == default || key == "")
		{
			// Silent / continue option — no localized text at all.
			label = "...";
		}
		else
		{
			// A player response is never scrambled — it is what the party
			// MEANS to say, not what they manage to pronounce, so it reads
			// plainly whatever the tongue. Comprehension still gates it:
			// ConversationVisibility scores the same text and hides the
			// options the party couldn't follow.
			label = LanguageText.Strip(Loc.Get(key), _ctx.player);
		}
		if (debugSuffix != null)
		{
			label += " " + debugSuffix;
		}
		btn.Text = label;
		btn.Disabled = !enabled;
		// Capture `response` in the closure so the handler knows which
		// branch to advance to without an index lookup. Disabled buttons
		// don't emit Pressed, so it's safe to connect unconditionally.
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
		if (_state != EState.Choosing || IsHeld)
		{
			return;
		}
		advanceSound?.Play();
		_playerLanguage = response.language ?? _playerLanguage;
		// Fire actions FIRST so an action can close / redirect before the
		// destination lookup runs.
		FireActions(response.completeActions, _ctx);
		AfterActions(() => FollowResponse(response));
	}

	void FollowResponse(ConversationResponse response)
	{
		StringName dest = response.destination;
		if (dest == default || dest == "")
		{
			Close();
			return;
		}
		ConversationBranch next = _conversation.FindBranch(dest);
		if (next == null)
		{
			GD.PushWarning($"ConversationController: response destination '{dest}' not found in conversation");
			Close();
			return;
		}
		StartBranch(next);
	}

	void ClearResponseButtons()
	{
		for (int i = 0; i < _responseButtons.Count; i++)
		{
			_responseButtons[i].QueueFree();
		}
		_responseButtons.Clear();
	}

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
		if (!Visible || IsHeld)
		{
			return;
		}
		// Cancel works in both Typing and Choosing — Button doesn't
		// consume ui_cancel so the event makes it here from focused
		// response buttons too.
		if (e.IsActionPressed("ui_cancel"))
		{
			GetViewport().SetInputAsHandled();
			if (_currentBranch == null || _currentBranch.dismissable)
			{
				Close();
			}
			return;
		}
		// Accept-to-advance is only the typewriter's concern. In Choosing
		// state the focused Button's _gui_input handles ui_accept and
		// emits Pressed, which routes through OnResponsePressed.
		if (_state != EState.Typing || !e.IsActionPressed("ui_accept"))
		{
			return;
		}
		GetViewport().SetInputAsHandled();
		advanceSound?.Play();

		if (_lineIndex >= _lines.Count)
		{
			ShowResponseChooser();
			return;
		}
		if (!IsLineFullyRevealed)
		{
			_bubble.RevealAll();
			return;
		}
		FireActions(_lineData[_lineIndex]?.completeActions, _ctx);
		AfterActions(AdvanceLine);
	}

	void AdvanceLine()
	{
		_lineIndex++;
		if (_lineIndex >= _lines.Count)
		{
			ShowResponseChooser();
			return;
		}
		BeginLine(RenderLine(_lineIndex));
		FireActions(_lineData[_lineIndex]?.startActions, _ctx);
	}

	// Walks entryBranches in order, returning the first entry whose
	// condition passes (or whose condition is null). The branch lookup
	// itself runs in Show — keeping it here would discard the entry's
	// actions list.
	static ConversationEntry SelectEntry(ConversationData conv, ConversationContext ctx)
	{
		if (conv.entryBranches == null)
		{
			return null;
		}
		for (int i = 0; i < conv.entryBranches.Count; i++)
		{
			ConversationEntry entry = conv.entryBranches[i];
			if (entry == null)
			{
				continue;
			}
			if (entry.condition != null && !entry.condition.Evaluate(ctx))
			{
				continue;
			}
			return entry;
		}
		return null;
	}

	// Fires actions in array order. Null entries are skipped; the runtime
	// does not enforce ordering between actions and the branch text — an
	// action that closes the conversation suppresses the next branch.
	void FireActions(Godot.Collections.Array<ConversationAction> actions, ConversationContext ctx)
	{
		if (actions == null)
		{
			return;
		}
		int count = actions.Count;
		for (int i = 0; i < count; i++)
		{
			ConversationAction a = actions[i];
			if (a != null)
			{
				a.Execute(ctx);
			}
		}
		// An action may have introduced the speaker (LearnNameAction).
		if (Visible)
		{
			RefreshNameBox();
		}
	}

	// Runs `next` - what follows the actions just fired - now, or on Release()
	// if one of them held the conversation. Dropped if one closed it.
	void AfterActions(Action next)
	{
		if (!Visible)
		{
			return;
		}
		if (IsHeld)
		{
			_resume += next;
			return;
		}
		next();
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
		StringName key = _conversation?.SpeakerLocKey(_ctx.sim?.WorldState?.SimState);
		_bubble.SetSpeakerName(IsBlank(key) ? null : Loc.Get(key));
	}

	static bool IsBlank(StringName name)
	{
		return name is null || name.IsEmpty;
	}

	void CollectLines(ConversationBranch branch)
	{
		_lines.Clear();
		_lineData.Clear();
		if (branch.lines == null)
		{
			return;
		}
		int count = branch.lines.Count;
		for (int i = 0; i < count; i++)
		{
			ConversationLine line = branch.lines[i];
			StringName key = line?.locKey;
			if (key == null || key.IsEmpty)
			{
				continue;
			}
			_lines.Add(Loc.Get(key));
			_lineData.Add(line);
		}
	}

	// Paragraph `index` as it reads to the player now, in the NPC's tongue for
	// this branch (only StartBranch changes it).
	string RenderLine(int index)
	{
		if (_lineData[index] == null)
		{
			return _lines[index];
		}
		return LanguageText.RenderBbcode(_lines[index], _npcLanguage, _ctx.player);
	}
}
