using System;
using System.Collections.Generic;
using System.Linq;

// Plays every way a character's conversations can go, to find choosers that can
// come up empty and gifts that can be taken over and over.
//
// It follows the values the character's own conditions test: variables, from their
// starting value through whatever dialogue writes, and how much of a language the
// player knows. A state is a branch with those values, or "not talking" with them.
// Between conversations the player may learn, and a script may raise a variable
// it uses.
//
// Where it cannot tell, it stops following and so says nothing: past a condition
// file, or an action file that may change one of the values. It does not weigh the
// comprehension gate, which hides choices from a player who cannot follow the
// speaker by design.
public sealed class DialogueFlow
{
	// Reached only by dialogue that counts to large numbers; then nothing is said.
	const int MaxStates = 20000;
	// Not in a conversation, and able to start one.
	const int Idle = -1;
	const int FullPercent = 100;

	// One thing conditions test: a variable or a language.
	sealed class Fact
	{
		// As the warnings name it.
		public string Label;
		public bool IsLanguage;
		// False once anything uses it as a number.
		public bool IsBool = true;
		// A script or another character may change it.
		public bool IsOutside;
		public int Start;
		// The values worth telling apart, for one that can change between
		// conversations. It only ever goes up.
		public readonly SortedSet<int> Levels = new SortedSet<int>();
		// Past every value a condition tells apart; counting stops here.
		public int Low;
		public int High;
	}

	enum EOutcome
	{
		Fails,
		Passes,
		// The value may have been changed by something else, so it is no proof
		// that the same will happen again.
		FailsToday,
		PassesToday,
		Unknown,
	}

	// An action that gives something each time it runs.
	sealed class Gift
	{
		public DialogueCommand Command;
		public DialogueRow Row;
		public bool OnChoice;
		public bool OnEntry;
	}

	struct Edge
	{
		public int From;
		public int To;
		// Indices of the gifts given on the way; null for none.
		public int[] Gifts;
		// Only by cancelling part way through.
		public bool Cancels;
	}

	// The conversation part way through a branch.
	sealed class Moment
	{
		public int[] Values;
		public List<int> Gifts = new List<int>();
		public bool Closed;
		public bool SpeakerGone;
		// An action did something this cannot follow.
		public bool Lost;

		public Moment Copy()
		{
			var copy = (Moment)MemberwiseClone();
			copy.Gifts = new List<int>(Gifts);
			return copy;
		}
	}

	sealed class ValuesComparer : IEqualityComparer<(int Branch, int[] Values)>
	{
		public bool Equals((int Branch, int[] Values) a, (int Branch, int[] Values) b)
		{
			return a.Branch == b.Branch && a.Values.AsSpan().SequenceEqual(b.Values);
		}

		public int GetHashCode((int Branch, int[] Values) state)
		{
			var hash = new HashCode();
			hash.Add(state.Branch);
			foreach (int value in state.Values)
			{
				hash.Add(value);
			}
			return hash.ToHashCode();
		}
	}

	readonly DialogueCharacter _character;
	readonly DialogueProblemList _problems;
	// The language everyone knows.
	readonly string _common;
	readonly List<Fact> _facts = new List<Fact>();
	readonly Dictionary<string, int> _factOf = new Dictionary<string, int>(StringComparer.Ordinal);
	// "The speaker's language" is tested beside a named one, which may be the same.
	bool _speakersLanguageIsAmbiguous;

	readonly List<Gift> _gifts = new List<Gift>();
	readonly Dictionary<DialogueCommand, int> _giftOf = new Dictionary<DialogueCommand, int>();

	readonly List<(int Branch, int[] Values)> _states = new List<(int Branch, int[] Values)>();
	readonly Dictionary<(int Branch, int[] Values), int> _stateOf = new Dictionary<(int Branch, int[] Values), int>(new ValuesComparer());
	readonly List<Edge> _edges = new List<Edge>();

	// The first values each group came up empty with.
	readonly Dictionary<DialogueGroup, int[]> _empty = new Dictionary<DialogueGroup, int[]>();

	public static void Check(DialogueCharacter character, DialogueNameIndex index, DialogueVariableUses uses, DialogueProblemList problems)
	{
		var flow = new DialogueFlow(character, index, problems);
		flow.FindGifts();
		bool gated = character.Groups.Exists(g => g.Responses.TrueForAll(r => r.Condition != null));
		if (flow._gifts.Count == 0 && !gated)
		{
			return;
		}
		flow.FindFacts(uses, index);
		if (!flow.Explore())
		{
			return;
		}
		flow.ReportEmptyChoosers();
		flow.ReportRepeatedGifts();
	}

	DialogueFlow(DialogueCharacter character, DialogueNameIndex index, DialogueProblemList problems)
	{
		_character = character;
		_problems = problems;
		_common = index.Language(character.World, TextMarkup.CommonId)?.ResPath;
	}

	// ---- What to follow -------------------------------------------------------

	// Counting on a line or an opening is usually meant to happen every time (how
	// often they have met), so only a choice is held to it. An action whose file
	// decides whether it is safe to repeat is left out: a status effect stops at its
	// own maxStack, and item effects heal or cure as often as they are asked to.
	void FindGifts()
	{
		void Add(DialogueCommand command, DialogueRow row, bool onChoice, bool onEntry)
		{
			bool counts = command.Command.Descriptor.Syntax == ECommandSyntax.VariableWrite;
			if (command.Repeat == ERepeatSafety.Unsafe && (onChoice || !counts))
			{
				_giftOf[command] = _gifts.Count;
				_gifts.Add(new Gift { Command = command, Row = row, OnChoice = onChoice, OnEntry = onEntry });
			}
		}
		foreach (DialogueEntry entry in _character.Entries)
		{
			entry.Actions.ForEach(a => Add(a, entry.Row, false, true));
		}
		foreach (DialogueLine line in _character.Branches.SelectMany(b => b.Lines))
		{
			foreach (DialogueCommand action in line.Actions())
			{
				Add(action, line.Row, false, false);
			}
		}
		foreach (DialogueResponse response in _character.Groups.SelectMany(g => g.Responses))
		{
			foreach (DialogueCommand action in response.Actions())
			{
				Add(action, response.Row, true, false);
			}
		}
	}

	void FindFacts(DialogueVariableUses uses, DialogueNameIndex index)
	{
		foreach ((DialogueCommand condition, DialogueRow _) in _character.Conditions())
		{
			ActionCommand test = condition.Command;
			if (test.Descriptor.Syntax == ECommandSyntax.Understands)
			{
				Fact language = Follow(LanguageKey(condition), () => new Fact
				{
					Label = test.Argument("language").Text ?? "the speaker's language",
					IsLanguage = true,
					High = FullPercent,
					Levels = { 0, FullPercent },
				});
				int threshold = (int)test.Argument("percent").Number;
				language.Levels.Add(threshold);
				language.Levels.Add(Math.Max(0, threshold - 1));
			}
			else if (test.Descriptor.Syntax == ECommandSyntax.VariableTest)
			{
				Fact variable = Follow(condition.VariableId, () =>
				{
					int start = index.AuthoredVariable(condition.VariableId)?.Default ?? 0;
					return new Fact
					{
						Label = test.Descriptor.Prefix + test.Argument("variable").Text,
						IsOutside = uses.MayBeWrittenElsewhere(condition.VariableId, _character.Name),
						Start = start,
						Levels = { start },
					};
				});
				CommandArgument value = test.Argument("value");
				variable.IsBool &= value.IsBool;
				if (value.IsBool)
				{
					variable.Levels.Add(1);
				}
				else
				{
					variable.Levels.Add((int)value.Number);
					// The first value on the far side of the test.
					if (test.Argument("operator").Text is ">" or "<=")
					{
						variable.Levels.Add((int)value.Number + 1);
					}
				}
			}
		}
		foreach ((DialogueCommand action, DialogueRow _) in _character.Actions())
		{
			if (action.VariableId != null && _factOf.TryGetValue(action.VariableId, out int fact))
			{
				CommandArgument value = action.Command.Argument("value");
				_facts[fact].IsBool &= value.IsBool;
				if (action.Command.Argument("operator").Text == "=")
				{
					_facts[fact].Levels.Add((int)value.Number);
				}
			}
		}
		foreach (Fact fact in _facts.Where(f => !f.IsLanguage))
		{
			fact.Low = fact.Levels.Min - 1;
			fact.High = fact.Levels.Max + 1;
		}
		_speakersLanguageIsAmbiguous = _factOf.ContainsKey("") && _facts.Count(f => f.IsLanguage) > 1;
	}

	Fact Follow(string key, Func<Fact> make)
	{
		if (!_factOf.TryGetValue(key, out int fact))
		{
			fact = _facts.Count;
			_facts.Add(make());
			_factOf[key] = fact;
		}
		return _facts[fact];
	}

	// Empty for the speaker's own. A path cannot be a variable's id.
	static string LanguageKey(DialogueCommand understands)
	{
		return understands.FileOf("language")?.ResPath ?? "";
	}

	// ---- Playing it -----------------------------------------------------------

	// False when there is too much to follow.
	bool Explore()
	{
		StateAt(Idle, _facts.Select(f => f.Start).ToArray());
		for (int i = 0; i < _states.Count; i++)
		{
			if (_states.Count > MaxStates)
			{
				return false;
			}
			Step(i, true);
		}
		// Then the conversations a script opens, from every set of values the
		// player could bring. What the script checked first is not known, so an
		// empty chooser in one is not reported.
		int found = _states.Count;
		for (int branch = 0; branch < _character.Branches.Count; branch++)
		{
			for (int i = 0; _character.Branches[branch].Scripted && i < found; i++)
			{
				if (_states[i].Branch == Idle)
				{
					StateAt(branch, _states[i].Values);
				}
			}
		}
		for (int i = found; i < _states.Count; i++)
		{
			if (_states.Count > MaxStates)
			{
				return false;
			}
			Step(i, false);
		}
		return true;
	}

	int StateAt(int branch, int[] values)
	{
		if (!_stateOf.TryGetValue((branch, values), out int state))
		{
			state = _states.Count;
			_states.Add((branch, values));
			_stateOf[(branch, values)] = state;
		}
		return state;
	}

	void Step(int from, bool noteEmpty)
	{
		if (_states[from].Branch == Idle)
		{
			PassTime(_states[from].Values);
			Open(from);
		}
		else
		{
			Speak(from, _character.Branches[_states[from].Branch], noteEmpty);
		}
	}

	// No edge joins these: a value that changed by itself is no way to repeat
	// something.
	void PassTime(int[] values)
	{
		for (int i = 0; i < _facts.Count; i++)
		{
			if (!_facts[i].IsLanguage && !_facts[i].IsOutside)
			{
				continue;
			}
			foreach (int level in _facts[i].Levels)
			{
				if (level > values[i])
				{
					var later = (int[])values.Clone();
					later[i] = level;
					StateAt(Idle, later);
				}
			}
		}
	}

	void Open(int from)
	{
		bool lasting = true;
		foreach (DialogueEntry entry in _character.Entries)
		{
			EOutcome outcome = Test(entry.Condition, _states[from].Values);
			if (outcome == EOutcome.Unknown)
			{
				return;
			}
			lasting &= outcome is EOutcome.Fails or EOutcome.Passes;
			if (outcome is EOutcome.Passes or EOutcome.PassesToday)
			{
				var moment = new Moment { Values = _states[from].Values };
				Run(entry.Actions, moment);
				Go(from, entry.Branch, moment, lasting);
				return;
			}
		}
	}

	void Speak(int from, DialogueBranch branch, bool noteEmpty)
	{
		var moment = new Moment { Values = _states[from].Values };
		foreach (DialogueLine line in branch.Lines)
		{
			Run(line.StartActions, moment);
			if (moment.Closed || moment.Lost)
			{
				End(from, moment, false);
				return;
			}
			if (branch.Dismissable)
			{
				End(from, moment, true);
			}
			Run(line.CompleteActions, moment);
			if (moment.Closed || moment.Lost)
			{
				End(from, moment, false);
				return;
			}
		}
		DialogueGroup group = _character.FindGroup(branch.ExitGroup);
		if (group == null)
		{
			End(from, moment, false);
			return;
		}

		var offered = new List<(DialogueResponse Response, bool Lasting)>();
		bool unsure = false;
		foreach (DialogueResponse response in group.Responses)
		{
			EOutcome outcome = Test(response.Condition, moment.Values);
			unsure |= outcome == EOutcome.Unknown;
			if (outcome is EOutcome.Passes or EOutcome.PassesToday)
			{
				offered.Add((response, outcome == EOutcome.Passes));
			}
		}
		if (offered.Count == 0)
		{
			if (!unsure)
			{
				if (noteEmpty)
				{
					_empty.TryAdd(group, moment.Values);
				}
				End(from, moment, false);
			}
			return;
		}
		foreach ((DialogueResponse response, bool _) in offered)
		{
			Run(response.StartActions, moment);
			if (moment.Closed || moment.Lost)
			{
				End(from, moment, false);
				return;
			}
		}
		if (branch.Dismissable)
		{
			End(from, moment, true);
		}
		foreach ((DialogueResponse response, bool lasting) in offered)
		{
			Moment picked = moment.Copy();
			Run(response.CompleteActions, picked);
			Go(from, response.Destination, picked, lasting);
		}
	}

	// On to `branch`, or out of the conversation when it is empty or an action
	// closed it.
	void Go(int from, string branch, Moment moment, bool lasting)
	{
		if (moment.Closed || moment.Lost || branch.Length == 0)
		{
			End(from, moment, false, lasting);
			return;
		}
		int to = StateAt(_character.Branches.FindIndex(b => b.Name == branch), moment.Values);
		AddEdge(from, to, moment, false, lasting);
	}

	void End(int from, Moment moment, bool cancels, bool lasting = true)
	{
		if (!moment.Lost && !moment.SpeakerGone)
		{
			AddEdge(from, StateAt(Idle, moment.Values), moment, cancels, lasting);
		}
	}

	// Only what will happen the same way again can be part of a repeat.
	void AddEdge(int from, int to, Moment moment, bool cancels, bool lasting)
	{
		if (lasting)
		{
			_edges.Add(new Edge { From = from, To = to, Cancels = cancels, Gifts = moment.Gifts.Count > 0 ? moment.Gifts.ToArray() : null });
		}
	}

	// All of a cell's actions run, even after one that closes the conversation.
	void Run(List<DialogueCommand> actions, Moment moment)
	{
		foreach (DialogueCommand action in actions)
		{
			CommandDescriptor behavior = action.Behavior;
			if (behavior == null || MayChangeAFact(action, behavior))
			{
				moment.Lost = true;
				return;
			}
			moment.SpeakerGone |= behavior.MayRemoveSpeaker;
			moment.Closed |= behavior.Flow == EConversationFlow.Closes;
			if (_giftOf.TryGetValue(action, out int gift))
			{
				moment.Gifts.Add(gift);
			}
			if (action.VariableId != null && _factOf.TryGetValue(action.VariableId, out int variable))
			{
				int value = (int)action.Command.Argument("value").Number;
				long sum = action.Command.Argument("operator").Text == "+=" ? (long)moment.Values[variable] + value : value;
				Set(moment, variable, (int)Math.Clamp(sum, _facts[variable].Low, _facts[variable].High));
			}
			else if (TaughtLanguage(action) is { } taught && _factOf.TryGetValue(taught.ResPath, out int language))
			{
				CommandArgument percent = action.Command.Argument("percent");
				int known = Math.Min(FullPercent, moment.Values[language] + (percent.Text == null ? FullPercent : (int)percent.Number));
				Set(moment, language, _facts[language].Levels.Last(l => l <= known));
			}
		}
	}

	static void Set(Moment moment, int fact, int value)
	{
		if (moment.Values[fact] != value)
		{
			moment.Values = (int[])moment.Values.Clone();
			moment.Values[fact] = value;
		}
	}

	static DialogueResource TaughtLanguage(DialogueCommand action)
	{
		return action.AuthoredFile == null && Array.Exists(action.Command.Arguments, a => a.Parameter.Type == ECommandParameter.Language)
			? action.FileOf("name")
			: null;
	}

	// Whether an action may move a followed value in a way its text does not say.
	bool MayChangeAFact(DialogueCommand action, CommandDescriptor behavior)
	{
		if (action.AuthoredFile == null)
		{
			// The speaker's own language may be the one taught.
			return TaughtLanguage(action) != null && _factOf.ContainsKey("");
		}
		bool teaches = behavior.ClassName is "TeachAction" or "ApplyItemEffectsAction";
		return behavior.Syntax == ECommandSyntax.VariableWrite || (teaches && _facts.Exists(f => f.IsLanguage));
	}

	EOutcome Test(DialogueCommand condition, int[] values)
	{
		if (condition == null)
		{
			return EOutcome.Passes;
		}
		ActionCommand test = condition.Command;
		if (test.Descriptor.Syntax == ECommandSyntax.Understands)
		{
			string language = LanguageKey(condition);
			if (language.Length == 0 && _speakersLanguageIsAmbiguous)
			{
				return EOutcome.Unknown;
			}
			int known = language == _common ? FullPercent : values[_factOf[language]];
			return Compare(known, test.Argument("operator").Text, test.Argument("percent").Number) ? EOutcome.Passes : EOutcome.Fails;
		}
		if (test.Descriptor.Syntax != ECommandSyntax.VariableTest)
		{
			return EOutcome.Unknown;
		}
		int variable = _factOf[condition.VariableId];
		CommandArgument operand = test.Argument("value");
		// Any number but 0 is true.
		double value = operand.IsBool ? (values[variable] != 0 ? 1 : 0) : values[variable];
		bool passes = Compare(value, test.Argument("operator").Text, operand.Number);
		return _facts[variable].IsOutside
			? passes ? EOutcome.PassesToday : EOutcome.FailsToday
			: passes ? EOutcome.Passes : EOutcome.Fails;
	}

	static bool Compare(double value, string op, double operand)
	{
		return op switch
		{
			"=" => value == operand,
			"!=" => value != operand,
			">" => value > operand,
			">=" => value >= operand,
			"<" => value < operand,
			"<=" => value <= operand,
			_ => throw new ArgumentException($"'{op}' compares nothing", nameof(op)),
		};
	}

	// ---- What came of it ------------------------------------------------------

	void ReportEmptyChoosers()
	{
		foreach (DialogueGroup group in _character.Groups)
		{
			if (!_empty.TryGetValue(group, out int[] values))
			{
				continue;
			}
			var when = new List<string>();
			foreach (int fact in group.Responses.Select(r => _factOf[r.Condition.VariableId ?? LanguageKey(r.Condition)]).Distinct())
			{
				when.Add(Describe(_facts[fact], values[fact]));
			}
			_problems.Warn(group.Row, $"'{group.Name}' has no choice to offer when {string.Join(" and ", when)}, so the conversation stops there - give it a choice for that case, or one with no condition");
		}
	}

	static string Describe(Fact fact, int value)
	{
		return fact.IsLanguage ? $"the player knows {value}% of {fact.Label}"
			: fact.IsBool ? $"{fact.Label} is {(value != 0 ? "true" : "false")}"
			: $"{fact.Label} is {value}";
	}

	// A gift given on the way round a circle of states can be had for ever. One
	// that a counter or a flag stops after a few times is not on a circle.
	void ReportRepeatedGifts()
	{
		if (!_edges.Exists(e => e.Gifts != null))
		{
			return;
		}
		HashSet<int> freely = OnACircle(false);
		HashSet<int> byCancelling = OnACircle(true);
		for (int i = 0; i < _gifts.Count; i++)
		{
			Gift gift = _gifts[i];
			string token = gift.Command.Token;
			if (freely.Contains(i))
			{
				string each = gift.OnChoice ? "the player picks this choice" : gift.OnEntry ? "the conversation opens this way" : "this line is reached";
				_problems.Warn(gift.Row, $"'{token}' happens again every time {each} - set a variable beside it, and put a condition on that variable where the player gets here");
			}
			else if (byCancelling.Contains(i))
			{
				_problems.Warn(gift.Row, $"'{token}' can be had again and again by cancelling the conversation after it, before the variable that stops it is set - set that variable beside it");
			}
		}
	}

	HashSet<int> OnACircle(bool cancelling)
	{
		var next = new List<int>[_states.Count];
		foreach (Edge edge in _edges)
		{
			if (cancelling || !edge.Cancels)
			{
				(next[edge.From] ??= new List<int>()).Add(edge.To);
			}
		}
		int[] circle = Components(next);
		var gifts = new HashSet<int>();
		foreach (Edge edge in _edges)
		{
			if (edge.Gifts != null && (cancelling || !edge.Cancels) && circle[edge.From] == circle[edge.To])
			{
				gifts.UnionWith(edge.Gifts);
			}
		}
		return gifts;
	}

	// The strongly connected component of each state (Tarjan, without recursion).
	static int[] Components(List<int>[] next)
	{
		int count = next.Length;
		var component = new int[count];
		var order = new int[count];
		var low = new int[count];
		var visiting = new int[count];
		Array.Fill(component, -1);
		var open = new Stack<int>();
		var path = new Stack<int>();
		int visited = 0;
		int components = 0;
		for (int root = 0; root < count; root++)
		{
			if (order[root] != 0)
			{
				continue;
			}
			path.Push(root);
			while (path.Count > 0)
			{
				int state = path.Peek();
				if (order[state] == 0)
				{
					order[state] = low[state] = ++visited;
					open.Push(state);
				}
				if (next[state] != null && visiting[state] < next[state].Count)
				{
					int to = next[state][visiting[state]++];
					if (order[to] == 0)
					{
						path.Push(to);
					}
					else if (component[to] < 0)
					{
						low[state] = Math.Min(low[state], order[to]);
					}
					continue;
				}
				path.Pop();
				if (path.Count > 0)
				{
					low[path.Peek()] = Math.Min(low[path.Peek()], low[state]);
				}
				if (low[state] == order[state])
				{
					int member;
					do
					{
						member = open.Pop();
						component[member] = components;
					}
					while (member != state);
					components++;
				}
			}
		}
		return component;
	}
}
