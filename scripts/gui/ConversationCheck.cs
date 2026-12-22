using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;

// `conversation_check`: plays every compiled conversation in every world through
// the game's own ConversationController, from its opening and from each branch
// as a world script opens it, pressing accept and picking choices the way a
// player does. Run it in a game: `-- "autostart 1" "exec_delay 4" "exec conversation_check"`.
//
// Each step is held against the conversation's DATA, not against the runner:
// what the controller ran since the last press must be exactly the actions the
// press should fire, in order — the paragraph's complete cell, or the picked
// choice's, then the next paragraph's start cell or every offered choice's start
// cell. The opening must be the first entry whose condition passes, and the line
// on screen the paragraph's text rendered for the player. Actions run for real;
// a world's own names (`reappear:`, `disable:`) are missing in another world and
// only log.
//
// Prints `[conversation_check] ok`, or a FAIL line per problem, then quits with
// exit code 1 on any failure.
public static class ConversationCheck
{
	const string Tag = "[conversation_check]";
	const string WorldsRoot = "res://resources/data/worlds";
	const string ConversationsFolder = "conversations";
	const string CompiledSuffix = "_conversation.tres";
	const string SpeakerSpecies = "standard_npc";
	// A conversation that has not closed after this many presses is looping on
	// the choices it was given; that is the file's business, not a failure.
	const int MaxSteps = 120;
	// Presses to put away whatever a closing action opened (a trade screen).
	const int MaxCancels = 8;
	static readonly Vector3 SpeakerOffset = new Vector3(2f, 0f, 0f);

	static int _failures;
	static int _runs;
	static int _steps;
	static int _actions;
	static bool _running;

	public static void Start()
	{
		if (_running)
		{
			return;
		}
		_running = true;
		_ = Run();
	}

	static async Task Run()
	{
		SceneTree tree = Engine.GetMainLoop() as SceneTree;
		Sim sim = Sim.Current;
		GameClient client = GameClient.Current;
		ConversationController controller = client?.hud?.Conversations;
		if (sim == null || client?.Player == null || controller == null)
		{
			GD.PrintErr($"{Tag} FAIL: no running game with a conversation panel");
			tree?.Quit(1);
			return;
		}
		SpeciesData species = DebugContentIndex.Resolve<SpeciesData>(DebugContentIndex.Species, SpeakerSpecies, out string error);
		if (species == null)
		{
			GD.PrintErr($"{Tag} FAIL: {error}");
			tree.Quit(1);
			return;
		}
		Dictionary<string, string> speakers = DialogueSpeakers.Read(ProjectSettings.GlobalizePath("res://"));
		List<string> paths = CompiledConversations();
		foreach (string path in paths)
		{
			var conversation = GD.Load<ConversationData>(path);
			if (conversation == null)
			{
				Fail(path, "does not load");
				continue;
			}
			LanguageData language = speakers.TryGetValue(path, out string languagePath) ? GD.Load<LanguageData>(languagePath) : null;
			await Play(tree, sim, client, controller, species, conversation, language, null);
			foreach (ConversationBranch branch in conversation.branches)
			{
				await Play(tree, sim, client, controller, species, conversation, language, branch.name);
			}
		}
		if (_failures == 0)
		{
			GD.Print($"{Tag} ok: {paths.Count} conversation(s), {_runs} run(s), {_steps} press(es), {_actions} action(s) in order");
		}
		else
		{
			GD.PrintErr($"{Tag} {_failures} failure(s)");
		}
		tree.Quit(_failures == 0 ? 0 : 1);
	}

	static List<string> CompiledConversations()
	{
		var found = new List<string>();
		foreach (string world in DirAccess.GetDirectoriesAt(WorldsRoot))
		{
			string folder = $"{WorldsRoot}/{world}/{ConversationsFolder}";
			if (!DirAccess.DirExistsAbsolute(folder))
			{
				continue;
			}
			foreach (string file in DirAccess.GetFilesAt(folder))
			{
				if (file.EndsWith(CompiledSuffix))
				{
					found.Add($"{folder}/{file}");
				}
			}
		}
		found.Sort(System.StringComparer.Ordinal);
		return found;
	}

	// ---- One run -----------------------------------------------------------------

	// What the controller is showing, so a press that moved it can be told from
	// one that did not.
	struct Shown
	{
		public bool Open;
		public ConversationLine Line;
		// The chooser's first button: a new chooser has new buttons.
		public Button Chooser;

		public bool SameAs(Shown other) => Open == other.Open && Line == other.Line && Chooser == other.Chooser;
	}

	static async Task Play(SceneTree tree, Sim sim, GameClient client, ConversationController controller,
		SpeciesData species, ConversationData conversation, LanguageData language, StringName openAt)
	{
		string where = $"{conversation.ResourcePath.GetFile()} from {(openAt is null ? "the opening" : openAt.ToString())}";
		Player player = client.Player;
		Mob speaker = sim.SpawnMobTransient(species, player.GlobalPosition + SpeakerOffset, ESpawnConditions.None);
		if (speaker == null)
		{
			Fail(where, "no resident chunk to put the speaker in");
			return;
		}
		speaker.SimState.Conversation = conversation;
		speaker.SimState.Language = language;
		await Frame(tree);

		var handed = new List<ConversationActionCall>();
		var expected = new Queue<ConversationActionCall>();
		bool closed = false;
		ConversationEntry entry = openAt is null ? ExpectedOpening(conversation, sim, player, language) : null;
		if (entry != null)
		{
			Expect(expected, entry.actions, EConversationMoment.Opening, entry);
		}
		controller.onActionRun = handed.Add;
		bool spoke = speaker.SpeakDialogue(() => closed = true, openAt);
		ConversationRunner runner = controller.Runner;
		if (!spoke || runner == null)
		{
			bool opens = openAt is not null || entry != null;
			if (opens || !closed)
			{
				Fail(where, "did not open");
			}
			controller.onActionRun = null;
			Despawn(sim, speaker);
			return;
		}
		if (openAt is null && runner.Branch?.name != entry?.branch && entry != null && !runner.IsHeld)
		{
			Fail(where, $"opened on '{runner.Branch?.name}', the first passing entry opens '{entry.branch}'");
		}
		_runs++;
		Shown last = default;
		int visit = 0;
		Check(where, controller, runner, player, handed, expected, ref last);
		for (int step = 0; step < MaxSteps && runner.IsOpen; step++)
		{
			_steps++;
			if (runner.IsHeld)
			{
				await PutAwayHold(tree);
			}
			else if (runner.CanAdvance)
			{
				ConversationLine line = runner.CurrentLine;
				if (line != null)
				{
					Expect(expected, line.completeActions, EConversationMoment.LineComplete, line);
				}
				// The first press reveals a line still typing; the second moves past it.
				controller.Accept();
				if (runner.CurrentLine == line && runner.State == ConversationRunner.EState.Typing && runner.IsOpen)
				{
					controller.Accept();
				}
			}
			else if (runner.CanPick)
			{
				List<ConversationChoice> visible = Visible(runner);
				IReadOnlyList<Button> buttons = controller.ChoiceButtons;
				if (visible.Count != buttons.Count)
				{
					Fail(where, $"{buttons.Count} choice button(s) for {visible.Count} visible choice(s)");
					break;
				}
				int pick = visit++ % visible.Count;
				ConversationResponse response = visible[pick].Response;
				Expect(expected, response.completeActions, EConversationMoment.Picked, response);
				buttons[pick].EmitSignal(BaseButton.SignalName.Pressed);
			}
			await Frame(tree);
			Check(where, controller, runner, player, handed, expected, ref last);
		}
		if (runner.IsOpen)
		{
			controller.Close();
		}
		controller.onActionRun = null;
		if (!closed)
		{
			Fail(where, "closed without its onClose");
		}
		for (int i = 0; i < MaxCancels && client.InputSuppressed; i++)
		{
			await Press(tree, "ui_cancel");
		}
		Despawn(sim, speaker);
		await Frame(tree);
	}

	// Matches what was handed since the last step against what should have been,
	// then adds what the new state should hand next.
	static void Check(string where, ConversationController controller, ConversationRunner runner, Player player,
		List<ConversationActionCall> handed, Queue<ConversationActionCall> expected, ref Shown last)
	{
		var now = new Shown
		{
			Open = runner.IsOpen,
			Line = runner.IsOpen && runner.State == ConversationRunner.EState.Typing ? runner.CurrentLine : null,
			Chooser = runner.IsOpen && runner.State == ConversationRunner.EState.Choosing && controller.ChoiceButtons.Count > 0 ? controller.ChoiceButtons[0] : null,
		};
		if (!now.SameAs(last) && now.Open)
		{
			if (now.Line != null)
			{
				Expect(expected, now.Line.startActions, EConversationMoment.LineStart, now.Line);
				string text = LanguageText.RenderBbcode(Loc.Get(now.Line.locKey), runner.NpcLanguage, player);
				if (controller.ShownLine != text)
				{
					Fail(where, $"shows '{controller.ShownLine}' for {now.Line.locKey}, which renders '{text}'");
				}
			}
			else if (now.Chooser != null)
			{
				foreach (ConversationChoice choice in Visible(runner))
				{
					Expect(expected, choice.Response.startActions, EConversationMoment.Offered, choice.Response);
				}
			}
		}
		last = now;
		foreach (ConversationActionCall call in handed)
		{
			_actions++;
			if (expected.Count == 0)
			{
				Fail(where, $"handed {Describe(call)}, which nothing fires there");
				continue;
			}
			ConversationActionCall want = expected.Dequeue();
			if (want.Action != call.Action || want.Moment != call.Moment || want.Source != call.Source || want.Index != call.Index)
			{
				Fail(where, $"handed {Describe(call)} where {Describe(want)} was due");
			}
		}
		handed.Clear();
		// What a hold delays is still due; what a close cut off never comes.
		if (!runner.IsOpen)
		{
			expected.Clear();
		}
		else if (!runner.IsHeld && expected.Count > 0)
		{
			Fail(where, $"never handed {Describe(expected.Peek())}");
			expected.Clear();
		}
	}

	static ConversationEntry ExpectedOpening(ConversationData conversation, Sim sim, Player player, LanguageData language)
	{
		var world = new ConversationContext { sim = sim, player = player, speakerLanguage = language };
		foreach (ConversationEntry entry in conversation.entryBranches)
		{
			if (entry != null && (entry.condition == null || entry.condition.Evaluate(world)))
			{
				return entry;
			}
		}
		return null;
	}

	static List<ConversationChoice> Visible(ConversationRunner runner)
	{
		var visible = new List<ConversationChoice>();
		foreach (ConversationChoice choice in runner.EvaluateChoices() ?? new List<ConversationChoice>())
		{
			if (choice.Visibility.Visible)
			{
				visible.Add(choice);
			}
		}
		return visible;
	}

	static void Expect(Queue<ConversationActionCall> expected, Godot.Collections.Array<ConversationAction> cell, EConversationMoment moment, Resource source)
	{
		if (cell == null)
		{
			return;
		}
		int count = cell.Count;
		for (int i = 0; i < count; i++)
		{
			if (cell[i] != null)
			{
				expected.Enqueue(new ConversationActionCall(cell[i], moment, source, i));
			}
		}
	}

	// The name box confirms on Enter; the appearance screen backs out on cancel.
	static async Task PutAwayHold(SceneTree tree)
	{
		Input.ParseInputEvent(new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter, Pressed = true });
		Input.ParseInputEvent(new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter, Pressed = false });
		await Frame(tree);
		await Press(tree, "ui_cancel");
	}

	static async Task Press(SceneTree tree, string action)
	{
		Input.ParseInputEvent(new InputEventAction { Action = action, Pressed = true });
		Input.ParseInputEvent(new InputEventAction { Action = action, Pressed = false });
		await Frame(tree);
	}

	static void Despawn(Sim sim, Mob speaker)
	{
		if (GodotObject.IsInstanceValid(speaker))
		{
			sim.DestroyEntity(speaker);
		}
	}

	static async Task Frame(SceneTree tree)
	{
		await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
	}

	static string Describe(ConversationActionCall call)
	{
		string source = call.Source switch
		{
			ConversationLine line => line.locKey,
			ConversationResponse response => response.textLocKey,
			ConversationEntry entry => $"entry '{entry.branch}'",
			_ => "?",
		};
		return $"{call.Action?.GetType().Name} ({call.Moment} {source} #{call.Index})";
	}

	static void Fail(string where, string message)
	{
		_failures++;
		GD.PrintErr($"{Tag} FAIL {where}: {message}");
	}
}
