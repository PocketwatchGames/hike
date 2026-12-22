using System;
using System.Collections.Generic;
using Godot;

// Where in a conversation an action is written, and so when it runs.
public enum EConversationMoment
{
	// The entry that opened it.
	Opening,
	// A paragraph starting to type, and the player moving past it.
	LineStart,
	LineComplete,
	// A choice being offered, and picked.
	Offered,
	Picked,
}

// One action the runner hands its host to run.
public readonly struct ConversationActionCall
{
	public readonly ConversationAction Action;
	public readonly EConversationMoment Moment;
	// The ConversationEntry, ConversationLine or ConversationResponse it is on.
	public readonly Resource Source;
	// Its place among that cell's actions.
	public readonly int Index;

	public ConversationActionCall(ConversationAction action, EConversationMoment moment, Resource source, int index)
	{
		Action = action;
		Moment = moment;
		Source = source;
		Index = index;
	}
}

// One response of a chooser, and whether the player gets to see it.
public readonly struct ConversationChoice
{
	public readonly ConversationResponse Response;
	public readonly ConversationVisibility.ResponseVisibilityResult Visibility;
	// As authored, markup and all; empty for a silent choice.
	public readonly string Text;

	public ConversationChoice(ConversationResponse response, ConversationVisibility.ResponseVisibilityResult visibility, string text)
	{
		Response = response;
		Visibility = visibility;
		Text = text;
	}
}

// What a ConversationRunner drives: the game's ConversationController, or the
// dialogue editor's preview. Called in the order the conversation happens.
public interface IConversationHost
{
	// It has opened, before the opening entry's actions run.
	void Opened(ConversationRunner runner);

	// The NPC starts a branch: their turn to speak.
	void BranchStarted(ConversationBranch branch);

	// A paragraph, rendered for the reader as it begins, to be typed from the
	// start. Empty for a branch with no paragraphs.
	void ShowLine(string bbcode);

	// Every response of the chooser, seen or not. Returns how many it put up;
	// none closes the conversation.
	int ShowChoices(IReadOnlyList<ConversationChoice> choices);

	// The offered choices' actions have run: the player may pick.
	void AwaitChoice();

	// Runs one action, or, in a preview, says that it would.
	void Run(ConversationActionCall call);

	// A cell's actions have all been run and the conversation is still open.
	void ActionsRan();

	// The speaker grunts: as the conversation opens, and for `vocalize`.
	void Vocalize();

	void Closed();
}

// The flow of one conversation, with no UI: which branch it opens on, the
// paragraphs of each branch one at a time, the chooser and the comprehension
// gate, and when each action runs. It reads the world through
// IConversationWorld and hands every action to its IConversationHost, which in
// the game runs it and in the dialogue editor's preview only lists it.
//
// One runner per conversation: a conversation that a closing callback opens is a
// new runner, so nothing left over from the old one can run in it.
//
// Rules the order follows, each of which content relies on:
//   - A paragraph is rendered BEFORE its start actions run, and each only as it
//     begins, so a later paragraph reads what an earlier one changed
//     ([player_name] after name_player).
//   - A cell's actions all run, in order, even after one closes the
//     conversation; what would have followed them does not.
//   - An action may Hold the conversation: what follows waits for Release.
//   - Every offered choice's start actions run, each time it is offered,
//     stopping between choices if one closes the conversation.
public sealed class ConversationRunner
{
	public enum EState { Hidden, Typing, Choosing }

	readonly ConversationData _conversation;
	readonly IConversationWorld _world;
	readonly IConversationHost _host;

	bool _open;
	EState _state = EState.Hidden;
	ConversationBranch _branch;
	// Each side's tongue carries over until that side switches it. The NPC's
	// starts at the speaker's default and changes on a branch with a language;
	// the player's is null (follow the NPC) until they pick a response with a
	// language, and then stays.
	LanguageData _npcLanguage;
	LanguageData _playerLanguage;
	// The branch's paragraphs as authored, read as it starts, and the
	// ConversationLine behind each, for its actions. Lines with no text are left
	// out.
	readonly List<string> _lines = new List<string>();
	readonly List<ConversationLine> _lineData = new List<ConversationLine>();
	int _lineIndex;
	// Outstanding Hold()s, and what runs once the last is released.
	int _holds;
	Action _resume;

	// Every action, as it is handed to the host. For checks.
	public event Action<ConversationActionCall> ActionHanded;

	public ConversationRunner(ConversationData conversation, IConversationWorld world, IConversationHost host)
	{
		_conversation = conversation;
		_world = world;
		_host = host;
	}

	public ConversationData Conversation => _conversation;
	public IConversationWorld World => _world;
	public bool IsOpen => _open;
	public bool IsHeld => _holds > 0;
	public EState State => _state;
	public ConversationBranch Branch => _branch;
	public LanguageData NpcLanguage => _npcLanguage;
	public LanguageData PlayerLanguage => _playerLanguage;
	// While typing: there is a paragraph on screen to move past. False once the
	// branch's paragraphs are done, or for a branch with none.
	public bool HasLine => _state == EState.Typing && _lineIndex < _lines.Count;
	public ConversationLine CurrentLine => HasLine ? _lineData[_lineIndex] : null;
	// The player may move past the line, or pick a choice, now.
	public bool CanAdvance => _open && !IsHeld && _state == EState.Typing;
	public bool CanPick => _open && !IsHeld && _state == EState.Choosing;
	// Cancel ends it, unless the branch on screen says it cannot be dismissed.
	public bool CanDismiss => _branch == null || _branch.dismissable;

	// Opens on `openAt`, skipping the entries and their actions, or else on the
	// first entry whose condition passes. False, with nothing told to the host,
	// when nothing opens.
	public bool Start(StringName openAt = null)
	{
		if (_conversation == null)
		{
			return false;
		}
		bool opensAt = openAt is not null && !openAt.IsEmpty;
		ConversationEntry entry = opensAt ? null : FirstOpening();
		if (!opensAt && entry == null)
		{
			return false;
		}
		StringName branchName = opensAt ? openAt : entry.branch;
		ConversationBranch branch = _conversation.FindBranch(branchName);
		if (branch == null)
		{
			// A DATA error, and in game indistinguishable from the NPC having
			// nothing to say: the interact prompt flickers once and nothing opens.
			GD.PushWarning($"ConversationRunner: entry branch '{branchName}' not found in "
				+ $"'{_conversation.ResourcePath}' — the conversation has "
				+ $"{_conversation.branches?.Count ?? 0} branch(es), so this NPC cannot speak.");
			return false;
		}
		_npcLanguage = _world.SpeakerLanguage;
		_playerLanguage = null;
		_open = true;
		_host.Opened(this);
		// After the host is up, so an action that takes over the screen
		// (OpenShopAction) can close it before the branch starts.
		Fire(entry?.actions, EConversationMoment.Opening, entry);
		AfterActions(() =>
		{
			_host.Vocalize();
			StartBranch(branch);
		});
		return true;
	}

	// The entry the conversation opens on now: the first whose condition passes
	// (or that has none). Null when none does.
	public ConversationEntry FirstOpening()
	{
		if (_conversation?.entryBranches == null)
		{
			return null;
		}
		int count = _conversation.entryBranches.Count;
		for (int i = 0; i < count; i++)
		{
			ConversationEntry entry = _conversation.entryBranches[i];
			if (entry == null)
			{
				continue;
			}
			if (entry.condition != null && !entry.condition.Evaluate(_world))
			{
				continue;
			}
			return entry;
		}
		return null;
	}

	// Moves past the paragraph on screen: its complete actions, then the next
	// paragraph or the chooser. The host reveals a line still typing itself.
	public void Advance()
	{
		if (!CanAdvance)
		{
			return;
		}
		if (_lineIndex >= _lines.Count)
		{
			ShowChooser();
			return;
		}
		ConversationLine line = _lineData[_lineIndex];
		Fire(line?.completeActions, EConversationMoment.LineComplete, line);
		AfterActions(AdvanceLine);
	}

	public void Pick(ConversationResponse response)
	{
		if (!CanPick || response == null)
		{
			return;
		}
		_playerLanguage = response.language ?? _playerLanguage;
		// Actions first, so one can close or redirect before the destination.
		Fire(response.completeActions, EConversationMoment.Picked, response);
		AfterActions(() => Follow(response));
	}

	// Pauses the conversation where it stands: what follows the actions being
	// run waits until every hold is released. No-op while closed.
	public void Hold()
	{
		if (_open)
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
		if (_open)
		{
			next?.Invoke();
		}
	}

	// The speaker's grunt, for VocalizeAction.
	public void Vocalize()
	{
		_host.Vocalize();
	}

	public void Close()
	{
		if (!_open)
		{
			return;
		}
		_open = false;
		_state = EState.Hidden;
		_lines.Clear();
		_lineData.Clear();
		_lineIndex = 0;
		_holds = 0;
		_resume = null;
		_host.Closed();
	}

	// The paragraph on screen as it reads to the reader now, or null.
	public string RenderCurrentLine()
	{
		return HasLine ? RenderLine(_lineIndex) : null;
	}

	// The chooser that follows the branch on screen, as it would be shown now;
	// runs nothing. Null when the branch ends the conversation or its group is
	// missing.
	public List<ConversationChoice> EvaluateChoices()
	{
		ConversationResponseGroup group = ExitGroup(warn: false);
		return group?.responses == null ? null : Evaluate(group);
	}

	void StartBranch(ConversationBranch branch)
	{
		_branch = branch;
		_npcLanguage = branch.language ?? _npcLanguage;
		_host.BranchStarted(branch);
		CollectLines(branch);
		_lineIndex = 0;
		_state = EState.Typing;
		if (_lines.Count == 0)
		{
			_host.ShowLine(string.Empty);
			ShowChooser();
			return;
		}
		_host.ShowLine(RenderLine(0));
		Fire(_lineData[0].startActions, EConversationMoment.LineStart, _lineData[0]);
	}

	void AdvanceLine()
	{
		_lineIndex++;
		if (_lineIndex >= _lines.Count)
		{
			ShowChooser();
			return;
		}
		_host.ShowLine(RenderLine(_lineIndex));
		Fire(_lineData[_lineIndex].startActions, EConversationMoment.LineStart, _lineData[_lineIndex]);
	}

	// The exit group's responses through the comprehension gate. Closes the
	// conversation when the branch has none, or when the host puts none up.
	void ShowChooser()
	{
		_state = EState.Choosing;
		ConversationResponseGroup group = _branch == null ? null : ExitGroup(warn: true);
		if (group?.responses == null)
		{
			Close();
			return;
		}
		List<ConversationChoice> choices = Evaluate(group);
		if (_host.ShowChoices(choices) == 0)
		{
			Close();
			return;
		}
		// Only responses the player can actually pick are offered.
		foreach (ConversationChoice choice in choices)
		{
			if (!choice.Visibility.Visible)
			{
				continue;
			}
			Fire(choice.Response.startActions, EConversationMoment.Offered, choice.Response);
			if (!_open)
			{
				return;
			}
		}
		AfterActions(_host.AwaitChoice);
	}

	// Null when the branch ends the conversation; warns when it names a group
	// that does not exist.
	ConversationResponseGroup ExitGroup(bool warn)
	{
		StringName exitGroup = _branch?.exitGroup;
		if (exitGroup is null || exitGroup.IsEmpty)
		{
			return null;
		}
		int count = _conversation.responseGroups?.Count ?? 0;
		for (int i = 0; i < count; i++)
		{
			ConversationResponseGroup g = _conversation.responseGroups[i];
			if (g != null && g.name == exitGroup)
			{
				return g;
			}
		}
		if (warn)
		{
			GD.PushWarning($"ConversationRunner: exit group '{exitGroup}' not found in '{_conversation.ResourcePath}'");
		}
		return null;
	}

	List<ConversationChoice> Evaluate(ConversationResponseGroup group)
	{
		// Scored against the group's canonical entry branch, NOT the current one,
		// so the visible set stays stable when looping back through a follow-up
		// branch with shorter or different text.
		ConversationBranch primary = PrimaryEntryBranch(group.name);
		LanguageData primaryLanguage = primary?.language ?? _npcLanguage;
		SimData simData = _world.SimData;
		float grammarWeight = simData?.languageGrammarWeight ?? 0.2f;
		float visibilityFloor = simData?.conversationVisibilityFloor ?? 0.5f;
		float branchComprehension = primary != null
			? ConversationVisibility.ComputeBranchComprehension(primary, primaryLanguage, _world, grammarWeight)
			: 1f;
		var choices = new List<ConversationChoice>();
		int count = group.responses.Count;
		for (int i = 0; i < count; i++)
		{
			ConversationResponse response = group.responses[i];
			if (response == null)
			{
				continue;
			}
			ConversationVisibility.ResponseVisibilityResult visibility = ConversationVisibility.Compute(
				response, _world, _npcLanguage, _playerLanguage, branchComprehension, grammarWeight, visibilityFloor);
			StringName key = response.textLocKey;
			string text = key is null || key.IsEmpty ? string.Empty : _world.Text(key);
			choices.Add(new ConversationChoice(response, visibility, text));
		}
		return choices;
	}

	// The branch whose text a group's comprehension is scored against: the one
	// marked isPrimaryGroupEntry, else the first that exits to it. Null when none
	// does, which scores the responses on their own.
	ConversationBranch PrimaryEntryBranch(StringName groupName)
	{
		if (_conversation.branches == null)
		{
			return null;
		}
		ConversationBranch fallback = null;
		int count = _conversation.branches.Count;
		for (int i = 0; i < count; i++)
		{
			ConversationBranch b = _conversation.branches[i];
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

	void Follow(ConversationResponse response)
	{
		StringName destination = response.destination;
		if (destination is null || destination.IsEmpty)
		{
			Close();
			return;
		}
		ConversationBranch next = _conversation.FindBranch(destination);
		if (next == null)
		{
			GD.PushWarning($"ConversationRunner: response destination '{destination}' not found in '{_conversation.ResourcePath}'");
			Close();
			return;
		}
		StartBranch(next);
	}

	void Fire(Godot.Collections.Array<ConversationAction> actions, EConversationMoment moment, Resource source)
	{
		if (actions == null)
		{
			return;
		}
		int count = actions.Count;
		for (int i = 0; i < count; i++)
		{
			ConversationAction action = actions[i];
			if (action != null)
			{
				var call = new ConversationActionCall(action, moment, source, i);
				ActionHanded?.Invoke(call);
				_host.Run(call);
			}
		}
		if (_open)
		{
			_host.ActionsRan();
		}
	}

	// Runs `next` - what follows the actions just run - now, or on Release() if
	// one of them held the conversation. Dropped if one closed it.
	void AfterActions(Action next)
	{
		if (!_open)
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
			_lines.Add(_world.Text(key));
			_lineData.Add(line);
		}
	}

	// In the NPC's tongue for this branch (only StartBranch changes it).
	string RenderLine(int index)
	{
		return LanguageText.RenderBbcode(_lines[index], _npcLanguage, _world.Reader);
	}
}
