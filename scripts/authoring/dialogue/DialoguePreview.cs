using System.Collections.Generic;
using System.IO;
using Godot;

// Plays the selected character's conversation on the same ConversationRunner the
// game uses, compiled from the rows as they stand (saved or not), against a
// world set by hand: the variables it tests and writes, how much of each
// language the player has learned, and the speaker's tongue.
//
// It is the runner's host, as ConversationController is in the game, with one
// difference: no action ever runs. Each is listed where it would fire. The only
// thing taken from one is a variable write, applied to the preview's own
// variables so the branching can be followed, and an action that would close the
// conversation ends it here too. Every choice is shown, the hidden ones dimmed
// with why: the condition that failed, or how much of it the player follows
// against what it needs.
[GlobalClass]
public partial class DialoguePreview : Control, IDialogueView, IConversationHost
{
	// The game's tuning: the languages, the common tongue, the comprehension gate.
	[Export] public SimData simData;
	[Export] public OptionButton from;
	[Export] public Button restartButton;
	[Export] public ScrollContainer scroll;
	[Export] public Container transcript;
	[Export] public Container choices;
	[Export] public Button continueButton;
	[Export] public OptionButton speakerPicker;
	[Export] public Container languages;
	[Export] public Container variables;
	[Export] public PackedScene lineScene;
	[Export] public PackedScene choiceScene;
	[Export] public PackedScene valueScene;
	// Where the character being played is compiled to, so the game's own loader
	// reads it. Never under res://.
	[Export] public string scratchFolder = "user://dialogue_preview";

	[Export] public string openingTitle = "Start";
	[Export] public string noLanguage = "-";
	// Tooltips. {0} and {1} are filled in where they appear.
	[Export] public string fromHint = "Play from the opening, or from a branch as a world script opens it";
	[Export] public string restartHint = "Play again from here";
	[Export] public string staleHint = "Edited since this started: play again to see it";
	[Export] public string continueHint = "Next paragraph";
	[Export] public string speakerHint = "The speaker's own tongue, from the NPC that speaks this. Changing it plays again";
	[Export] public string learnedHint = "How much of {0} the player has learned";
	[Export] public string testedHint = "Tested";
	[Export] public string writtenHint = "Written";
	[Export] public string branchHint = "Branch {0}";
	[Export] public string notRunHint = "{0}. Not run in the preview";
	[Export] public string appliedHint = "{0}. Set in the preview";
	[Export] public string hiddenByConditionHint = "Hidden: only if {0}";
	[Export] public string hiddenByLanguageHint = "Hidden: the player follows {0}% of it, and it needs over {1}%";
	[Export] public string shownByLanguageHint = "Shown: the player follows {0}% of it, and it needs over {1}%";
	[Export] public string rollFormat = "{0}/{1}%";
	[Export] public string nothingToChooseHint = "Ends: no choice can be offered";
	[Export] public string closedByHint = "Ends: '{0}' closes the conversation";
	[Export] public string nothingOpensHint = "Nothing opens: no opening's condition passes";
	[Export] public string notCompiledHint = "Can't play until it has no errors: {0}";
	[Export] public string cannotLoadHint = "Can't play: the compiled conversation would not load";

	DialoguePreviewWorld _world;
	ConversationRunner _runner;
	DialogueFile _file;
	// What is playing, as it was when it started.
	DialogueCharacter _character;
	ConversationData _data;
	// The model behind each compiled entry, line and response.
	readonly Dictionary<Resource, object> _pieces = new Dictionary<Resource, object>();
	readonly List<(DialoguePreviewValue Row, DialoguePlaybackVariable Variable)> _variableRows = new List<(DialoguePreviewValue, DialoguePlaybackVariable)>();
	readonly Dictionary<LanguageData, DialoguePreviewValue> _languageRows = new Dictionary<LanguageData, DialoguePreviewValue>();
	Dictionary<string, string> _speakerLanguages;
	DialoguePreviewLine _paragraph;
	// The branch picked in `from`; null plays from the opening.
	StringName _startAt;
	string _endHint;
	bool _discarding;

	public DialogueEditor Editor { get; private set; }
	DialogueWorkspace Workspace => Editor.Workspace;
	DialogueEditorData Settings => Editor.settings;

	// For checks.
	public DialoguePreviewWorld World => _world;
	public ConversationRunner Runner => _runner;
	// The paragraph being read, in the transcript.
	public DialoguePreviewLine Paragraph => _paragraph;
	public int ActionsListed { get; private set; }
	// What the runner handed over, every one of which must be listed.
	public int ActionsHanded { get; private set; }
	public IReadOnlyList<(DialoguePreviewValue Row, DialoguePlaybackVariable Variable)> VariableRows => _variableRows;
	public IReadOnlyDictionary<LanguageData, DialoguePreviewValue> LanguageRows => _languageRows;

	public void Open(DialogueEditor editor)
	{
		Editor = editor;
		_world = new DialoguePreviewWorld(simData);
		from.TooltipText = fromHint;
		restartButton.Text = Settings.restartGlyph;
		continueButton.Text = Settings.continueGlyph;
		continueButton.TooltipText = continueHint;
		speakerPicker.TooltipText = speakerHint;
		from.ItemSelected += index =>
		{
			_startAt = index <= 0 ? null : new StringName(from.GetItemText((int)index));
			Play();
		};
		restartButton.Pressed += Play;
		continueButton.Pressed += () =>
		{
			_runner?.Advance();
			PaintControls();
		};
		speakerPicker.ItemSelected += index =>
		{
			_world.speakerLanguage = index <= 0 ? null : simData.languages[(int)index - 1];
			Play();
		};
		speakerPicker.AddItem(noLanguage);
		foreach (LanguageData language in simData.languages)
		{
			speakerPicker.AddItem(language.id);
			if (language == simData.commonTongue)
			{
				continue;
			}
			DialoguePreviewValue row = valueScene.Instantiate<DialoguePreviewValue>();
			languages.AddChild(row);
			LanguageData each = language;
			row.ShowNumber(language.id, 0, 0, LanguageData.FULL_PERCENT, "%", string.Format(learnedHint, language.id));
			row.onChanged = value =>
			{
				_world.SetLearned(each, value / LanguageData.FULL_PERCENT);
				OnStateChanged();
			};
			_languageRows[language] = row;
		}
		VisibilityChanged += Repaint;
	}

	// Not while another view is in front: showing it again repaints it.
	public void Repaint()
	{
		if (!IsVisibleInTree())
		{
			return;
		}
		DialogueFile file = Workspace.SelectedFile;
		if (file != _file)
		{
			_file = file;
			_startAt = null;
			UseSpeaker();
			Play();
			return;
		}
		bool stale = file != null && Workspace.CharacterOf(file) != _character;
		restartButton.SelfModulate = stale ? Settings.warningColor : Colors.White;
		restartButton.TooltipText = stale ? staleHint : restartHint;
	}

	// ---- Playing -------------------------------------------------------------------

	// Plays from `branch`, or the opening when null, as `from` would.
	public void PlayFrom(StringName branch)
	{
		_startAt = branch is null || branch.IsEmpty ? null : branch;
		Play();
	}

	public void Play()
	{
		Discard();
		_character = _file != null && _file.CanEdit ? Workspace.CharacterOf(_file) : null;
		_data = null;
		_pieces.Clear();
		ShowStartPoints();
		ShowVariables();
		restartButton.SelfModulate = Colors.White;
		restartButton.TooltipText = restartHint;
		if (_character == null)
		{
			PaintControls();
			return;
		}
		if (_character.HasErrors)
		{
			DialogueProblem first = System.Linq.Enumerable.FirstOrDefault(Workspace.Problems.All, p => p.IsError && p.Row?.Document == _character.Document);
			AddLine(Settings.problemGlyph, Settings.errorColor, Escape(string.Format(notCompiledHint, first?.Message ?? "")), Settings.errorColor, null, first?.Row);
			PaintControls();
			return;
		}
		_data = Compile(_character);
		if (_data == null)
		{
			AddLine(Settings.problemGlyph, Settings.errorColor, Escape(cannotLoadHint), Settings.errorColor, null, null);
			PaintControls();
			return;
		}
		MapPieces();
		_world.UseText(_character.Strings());
		_runner = new ConversationRunner(_data, _world, this);
		_runner.ActionHanded += _ => ActionsHanded++;
		_endHint = null;
		if (!_runner.Start(_startAt))
		{
			ShowNothingOpens();
		}
		PaintControls();
	}

	// Puts away what was playing without saying it ended.
	void Discard()
	{
		ConversationRunner old = _runner;
		_runner = null;
		if (old != null && old.IsOpen)
		{
			_discarding = true;
			old.Close();
			_discarding = false;
		}
		Clear(transcript);
		Clear(choices);
		_paragraph = null;
		ActionsListed = 0;
		ActionsHanded = 0;
	}

	ConversationData Compile(DialogueCharacter character)
	{
		var writer = new DialogueTresWriter(Workspace.Index);
		string text = writer.WriteConversation(character, null);
		foreach (string missing in writer.MissingScripts)
		{
			GD.PushError($"[DialoguePreview] no .cs.uid sidecar for {missing}");
			return null;
		}
		string folder = ProjectSettings.GlobalizePath(scratchFolder);
		Directory.CreateDirectory(folder);
		string path = scratchFolder + "/" + character.Name + ".tres";
		File.WriteAllText(ProjectSettings.GlobalizePath(path), text);
		// Never cached: the next play compiles the rows afresh.
		return ResourceLoader.Load<ConversationData>(path, null, ResourceLoader.CacheMode.Ignore);
	}

	// The compiler writes the model's pieces in its own order (DialoguePlayback).
	void MapPieces()
	{
		int entries = _data.entryBranches?.Count ?? 0;
		for (int i = 0; i < entries; i++)
		{
			_pieces[_data.entryBranches[i]] = DialoguePlayback.EntryAt(_character, i);
		}
		foreach (ConversationBranch branch in _data.branches ?? new Godot.Collections.Array<ConversationBranch>())
		{
			int lines = branch.lines?.Count ?? 0;
			for (int i = 0; i < lines; i++)
			{
				_pieces[branch.lines[i]] = DialoguePlayback.LineAt(_character, branch.name, i);
			}
		}
		foreach (ConversationResponseGroup group in _data.responseGroups ?? new Godot.Collections.Array<ConversationResponseGroup>())
		{
			int responses = group.responses?.Count ?? 0;
			for (int i = 0; i < responses; i++)
			{
				_pieces[group.responses[i]] = DialoguePlayback.ResponseAt(_character, group.name, i);
			}
		}
	}

	DialogueRow RowOf(Resource piece)
	{
		if (piece == null || !_pieces.TryGetValue(piece, out object model))
		{
			return null;
		}
		return model switch
		{
			DialogueEntry entry => entry.Row,
			DialogueLine line => line.Row,
			DialogueResponse response => response.Row,
			_ => null,
		};
	}

	List<DialogueCommand> CellOf(ConversationActionCall call)
	{
		_pieces.TryGetValue(call.Source, out object model);
		return call.Moment switch
		{
			EConversationMoment.Opening => (model as DialogueEntry)?.Actions,
			EConversationMoment.LineStart => (model as DialogueLine)?.StartActions,
			EConversationMoment.LineComplete => (model as DialogueLine)?.CompleteActions,
			EConversationMoment.Offered => (model as DialogueResponse)?.StartActions,
			_ => (model as DialogueResponse)?.CompleteActions,
		};
	}

	void ShowNothingOpens()
	{
		AddLine(Settings.endsGlyph, Settings.quietColor, Escape(nothingOpensHint), Settings.quietColor, nothingOpensHint, null);
		foreach (DialogueEntry entry in _character.Entries)
		{
			if (entry.Condition != null)
			{
				AddLine(Settings.conditionGlyph, Settings.errorColor, Escape(entry.Condition.Token), Settings.quietColor,
					string.Format(Settings.opensIfHint, entry.Condition.Describe()), entry.Row);
			}
		}
	}

	void UseSpeaker()
	{
		_speakerLanguages ??= DialogueSpeakers.Read(Workspace.RepoRoot);
		LanguageData speaker = null;
		if (_file != null && _speakerLanguages.TryGetValue(DialogueSpeakers.ResPath(Workspace.RepoRoot, DialoguePaths.CompiledConversation(Workspace.RepoRoot, _file.World, _file.Character)), out string path))
		{
			speaker = new List<LanguageData>(simData.languages).Find(l => l.ResourcePath == path);
		}
		_world.speakerLanguage = speaker;
		speakerPicker.Select(speaker == null ? 0 : simData.languages.IndexOf(speaker) + 1);
	}

	void ShowStartPoints()
	{
		from.Clear();
		from.AddItem(openingTitle);
		int selected = 0;
		foreach (DialogueBranch branch in _character?.Branches ?? new List<DialogueBranch>())
		{
			from.AddItem(branch.Name);
			if (_startAt != null && branch.Name == _startAt.ToString())
			{
				selected = from.ItemCount - 1;
			}
		}
		from.Select(selected);
	}

	// ---- The state it plays against -------------------------------------------------

	void ShowVariables()
	{
		Clear(variables);
		_variableRows.Clear();
		if (_character == null || _character.HasErrors)
		{
			return;
		}
		foreach (DialoguePlaybackVariable variable in DialoguePlayback.Variables(_character, Workspace.Compilation.Variables, Workspace.Index))
		{
			DialoguePreviewValue row = valueScene.Instantiate<DialoguePreviewValue>();
			variables.AddChild(row);
			DialoguePlaybackVariable each = variable;
			row.onChanged = value =>
			{
				_world.SetValue(each.Id, value);
				OnStateChanged();
			};
			_variableRows.Add((row, variable));
			// Seeded before anything plays, so a write never lands on an unseen one.
			_world.Value(variable.Id, variable.Default);
		}
		PaintVariables();
	}

	void PaintVariables()
	{
		foreach ((DialoguePreviewValue row, DialoguePlaybackVariable variable) in _variableRows)
		{
			long value = _world.Value(variable.Id, variable.Default);
			var uses = new List<string>();
			if (variable.IsTested)
			{
				uses.Add(testedHint);
			}
			if (variable.IsWritten)
			{
				uses.Add(writtenHint);
			}
			string hint = $"{variable.Id}: {string.Join(", ", uses)}";
			if (variable.IsBool)
			{
				row.ShowBool(variable.Written, value != 0, hint);
			}
			else
			{
				row.ShowNumber(variable.Written, value, -999, 999, "", hint);
			}
		}
	}

	// A value was set by hand: what is on screen now reads as it would.
	void OnStateChanged()
	{
		if (_runner == null || !_runner.IsOpen)
		{
			return;
		}
		if (_runner.HasLine && _paragraph != null)
		{
			_paragraph.text.Text = _runner.RenderCurrentLine();
		}
		if (_runner.State == ConversationRunner.EState.Choosing)
		{
			List<ConversationChoice> now = _runner.EvaluateChoices();
			if (now != null)
			{
				ShowChoices(now);
			}
		}
	}

	// ---- IConversationHost -------------------------------------------------------------

	public void Opened(ConversationRunner runner)
	{
	}

	public void BranchStarted(ConversationBranch branch)
	{
		Clear(choices);
		DialogueRow row = _character.FindBranch(branch.name)?.Row;
		AddLine("", Settings.headingColor, Escape(branch.name), Settings.headingColor, string.Format(branchHint, branch.name), row);
	}

	public void ShowLine(string bbcode)
	{
		if (string.IsNullOrEmpty(bbcode))
		{
			_paragraph = null;
			return;
		}
		DialogueRow row = RowOf(_runner?.CurrentLine);
		_paragraph = AddLine("", Colors.White, bbcode, Colors.White, null, row);
		if (row != null && row != Workspace.SelectedRow)
		{
			Workspace.Select(_file, row);
		}
	}

	public int ShowChoices(IReadOnlyList<ConversationChoice> offered)
	{
		Clear(choices);
		int visible = 0;
		foreach (ConversationChoice choice in offered)
		{
			_pieces.TryGetValue(choice.Response, out object model);
			var response = model as DialogueResponse;
			ConversationVisibility.ResponseVisibilityResult vis = choice.Visibility;
			string label = choice.Text.Length == 0 ? "..." : LanguageText.Strip(choice.Text, _world);
			string reason = null;
			string hint = Settings.choiceHint;
			Color color = Settings.quietColor;
			if (!vis.ConditionPassed)
			{
				reason = $"{Settings.conditionGlyph} {response?.Condition?.Token}";
				hint = string.Format(hiddenByConditionHint, response?.Condition?.Describe());
				color = Settings.errorColor;
			}
			else if (vis.Roll > 0f)
			{
				int score = Mathf.RoundToInt(vis.CombinedScore * 100f);
				int roll = Mathf.RoundToInt(vis.Roll * 100f);
				reason = string.Format(rollFormat, score, roll);
				hint = string.Format(vis.Visible ? shownByLanguageHint : hiddenByLanguageHint, score, roll);
				color = vis.Visible ? Settings.quietColor : Settings.warningColor;
			}
			DialoguePreviewChoice row = choiceScene.Instantiate<DialoguePreviewChoice>();
			choices.AddChild(row);
			row.Show(choice, response?.Row, label, vis.Visible, reason, color, hint);
			row.button.Pressed += () => Pick(row);
			if (vis.Visible)
			{
				visible++;
			}
		}
		return visible;
	}

	public void AwaitChoice()
	{
		PaintControls();
	}

	public void Run(ConversationActionCall call)
	{
		ActionsListed++;
		List<DialogueCommand> cell = CellOf(call);
		DialogueCommand command = cell != null && call.Index < cell.Count ? cell[call.Index] : null;
		string token = command?.Token ?? call.Action.GetType().Name;
		bool after = call.Moment is EConversationMoment.LineComplete or EConversationMoment.Picked;
		string glyph = after ? Settings.completeGlyph : Settings.startGlyph;
		string format = call.Moment switch
		{
			EConversationMoment.LineComplete => Settings.completeHint,
			EConversationMoment.Offered => Settings.offeredHint,
			EConversationMoment.Picked => Settings.pickedHint,
			_ => Settings.startHint,
		};
		string said = string.Format(format, command?.Describe() ?? token);
		string hint = string.Format(notRunHint, said);
		if (call.Action is SetScriptVarAction write)
		{
			ScriptVarOps.Apply(_world.Variables, write.variable, write.op, write.operand);
			hint = string.Format(appliedHint, said);
		}
		string shown = token == Settings.vocalizeCommand ? Settings.vocalizeGlyph : $"{glyph} {token}";
		AddLine("", Settings.commandColor, Escape(shown), Settings.commandColor, hint, RowOf(call.Source));
		if (CommandRegistry.ForClass(call.Action.GetType().Name)?.Flow == EConversationFlow.Closes)
		{
			_endHint = string.Format(closedByHint, token);
			_runner?.Close();
		}
	}

	public void ActionsRan()
	{
		PaintVariables();
	}

	public void Vocalize()
	{
		AddLine(Settings.vocalizeGlyph, Settings.commandColor, "", Settings.commandColor, Settings.vocalizeHint, null);
	}

	public void Closed()
	{
		if (_discarding)
		{
			return;
		}
		string hint = _endHint ?? (_runner?.State == ConversationRunner.EState.Choosing && choices.GetChildCount() > 0 ? nothingToChooseHint : Settings.endsHint);
		AddLine(Settings.endsGlyph, Settings.quietColor, "", Settings.quietColor, hint, null);
		foreach (Node child in choices.GetChildren())
		{
			((DialoguePreviewChoice)child).button.Disabled = true;
		}
		PaintVariables();
		PaintControls();
	}

	// ---- What the author does ------------------------------------------------------

	// As the player picking it: said, then its actions, then where it leads.
	public void Pick(DialoguePreviewChoice row)
	{
		if (_runner == null || !_runner.CanPick || !row.Choice.Visibility.Visible)
		{
			return;
		}
		AddLine(Settings.choiceGlyph, Settings.playerColor, Escape(row.button.Text), Settings.playerColor, Settings.choiceHint, row.Row);
		Clear(choices);
		_runner.Pick(row.Choice.Response);
		PaintControls();
	}

	public IEnumerable<DialoguePreviewChoice> Choices()
	{
		foreach (Node child in choices.GetChildren())
		{
			if (!child.IsQueuedForDeletion())
			{
				yield return (DialoguePreviewChoice)child;
			}
		}
	}

	public IEnumerable<DialoguePreviewLine> Transcript()
	{
		foreach (Node child in transcript.GetChildren())
		{
			if (!child.IsQueuedForDeletion())
			{
				yield return (DialoguePreviewLine)child;
			}
		}
	}

	void PaintControls()
	{
		bool typing = _runner != null && _runner.CanAdvance;
		continueButton.Disabled = !typing;
	}

	// ---- Widgets ---------------------------------------------------------------------

	DialoguePreviewLine AddLine(string mark, Color markColor, string bbcode, Color color, string hint, DialogueRow row)
	{
		DialoguePreviewLine line = lineScene.Instantiate<DialoguePreviewLine>();
		transcript.AddChild(line);
		line.Show(mark, markColor, bbcode, color, hint, row);
		line.onClicked = r => Workspace.Select(_file, r);
		Callable.From(() => scroll.ScrollVertical = (int)scroll.GetVScrollBar().MaxValue).CallDeferred();
		return line;
	}

	static void Clear(Node parent)
	{
		foreach (Node child in parent.GetChildren())
		{
			parent.RemoveChild(child);
			child.QueueFree();
		}
	}

	static string Escape(string text)
	{
		return LanguageText.EscapeBbcode(text);
	}
}
