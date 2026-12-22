using System;
using System.Collections.Generic;
using Godot;

// The selected character's flow, for designing it: a start node wired to the
// branches the conversation opens on, each branch to the group of choices it
// ends on, each choice to the branch it leads to (DialogueGraph). Lines are the
// same boxes as the script view's, with the same marks.
//
// A branch shows only its name until opened; a group of choices and the start
// always show their lines, each choice or opening with its own port, since which
// line a link leaves from is the point of them.
//
// Dragging from a port to a node links it; dragging a link's end off its node
// breaks it, which ends the conversation there; dragging into empty space makes a
// new branch or group there. A line is reordered by dragging its grip or with
// Alt+Up / Alt+Down. Moving a node writes only the layout file, and pins every
// node of the character where it is, so nothing moves on its own after that.
[GlobalClass]
public partial class DialogueGraphView : Control, IDialogueView, IDialogueLineHost
{
	// The port types: what a choice or an opening leads to, and what a branch does.
	const int ToBranch = 0;
	const int ToGroup = 1;

	[Export] public GraphEdit graph;
	[Export] public PackedScene nodeScene;
	[Export] public PackedScene lineScene;
	[Export] public PackedScene openingScene;
	[Export] public Button addButton;
	[Export] public Button deleteButton;
	[Export] public Button scriptButton;
	[Export] public Button arrangeButton;
	[Export] public PopupMenu newMenu;
	// Where a dragged line would land.
	[Export] public Control dropMarker;

	// Pixels.
	[Export] public int nodeWidth = 440;
	[Export] public int startWidth = 320;
	[Export] public int gapX = 80;
	[Export] public int gapY = 30;
	// Commands beside a line are cut short sooner here than in the script view.
	[Export] public float chipWidth = 90;
	// Pixels from a node's top that must be in view for it to count as shown.
	[Export] public float titleReach = 80;
	[Export] public int margin = 24;
	// Pixels: room kept for a node just made, before it has a size.
	[Export] public int newNodeHeight = 90;
	[Export] public float wheelStep = 60;
	[Export] public Color branchPortColor = new Color(1f, 0.95f, 0.8f);
	[Export] public Color groupPortColor = new Color(0.6f, 0.85f, 1f);

	[Export] public string startTitle = "Start";
	// An opening with no condition: the conversation opens there when no other does.
	[Export] public string otherwiseText = "otherwise";
	[Export] public string otherwiseHint = "Opens here when nothing above does";
	[Export] public string derivedHint = "Opens by the branch's own condition, in file order: change it on the branch";
	[Export] public string newBranchTitle = "New branch";
	[Export] public string newGroupTitle = "New group of choices";
	[Export] public string newBranchName = "branch";
	[Export] public string newGroupName = "choices";

	// Pixels: a branch showing only its name, and a group, whose choices are one
	// line each.
	[Export] public int collapsedWidth = 220;
	[Export] public int groupWidth = 320;

	readonly Dictionary<string, DialogueGraphNode> _nodes = new Dictionary<string, DialogueGraphNode>();
	// The nodes showing their lines, by file and node key. View state only: it is
	// kept for the session and never written.
	readonly Dictionary<DialogueFile, HashSet<string>> _expanded = new Dictionary<DialogueFile, HashSet<string>>();
	// A middle-button drag moving the view.
	bool _panning;
	readonly Dictionary<StringName, DialogueGraphNode> _byName = new Dictionary<StringName, DialogueGraphNode>();
	DialogueGraph _graph;
	DialogueFile _shownFile;
	DialogueRow _shownRow;
	DialogueRow _focusNext;
	int _made;
	bool _placeQueued;
	bool _fitQueued;
	bool _fitting;
	const int FitFrames = 2;
	bool _movingNodes;
	readonly Dictionary<DialogueGraphNode, Vector2> _movedFrom = new Dictionary<DialogueGraphNode, Vector2>();

	// A link being dragged: what it will do once let go.
	DialogueRow _breaking;
	(DialogueRow Row, string To)? _linking;
	(DialogueRow Row, EDialogueNode Kind, Vector2 At)? _making;
	bool _refused;
	// A line being dragged by its grip.
	DialogueScriptLine _dragging;
	int _dropAt;

	public DialogueEditor Editor { get; private set; }
	public int IndentWidth => 0;
	public DialogueGraph Graph => _graph;

	DialogueWorkspace Workspace => Editor.Workspace;
	DialogueEditorData Settings => Editor.settings;

	public void Open(DialogueEditor editor)
	{
		Editor = editor;
		graph.ConnectionRequest += OnConnectionRequest;
		graph.DisconnectionRequest += OnDisconnectionRequest;
		graph.ConnectionToEmpty += OnConnectionToEmpty;
		graph.ConnectionDragEnded += () => Callable.From(FinishLinkDrag).CallDeferred();
		graph.PopupRequest += OnPopupRequest;
		graph.BeginNodeMove += OnBeginNodeMove;
		graph.EndNodeMove += OnEndNodeMove;
		graph.NodeSelected += OnNodeSelected;
		graph.GuiInput += input => Wheel(input, graph);
		newMenu.IdPressed += OnNewMenu;
		addButton.Pressed += () => AddAfter(LineOf(Workspace.SelectedRow));
		deleteButton.Pressed += () => Delete(Workspace.SelectedRow);
		scriptButton.Pressed += ShowInScript;
		arrangeButton.Pressed += () =>
		{
			if (Workspace.SelectedFile?.CanEdit == true)
			{
				Workspace.Unplace(Workspace.SelectedFile);
				_fitQueued = true;
			}
		};
		dropMarker.Visible = false;
		VisibilityChanged += () =>
		{
			_shownRow = null;
			Repaint();
		};
	}

	// ---- Painting ------------------------------------------------------------------

	// Not while another view is in front: showing it again repaints it.
	public void Repaint()
	{
		if (!IsVisibleInTree())
		{
			return;
		}
		DialogueFile file = Workspace.SelectedFile;
		DialogueDocument document = file?.CanEdit == true ? file.Document : null;
		if (file != _shownFile)
		{
			_shownFile = file;
			foreach (DialogueGraphNode node in _nodes.Values)
			{
				graph.RemoveChild(node);
				node.QueueFree();
			}
			_nodes.Clear();
			_byName.Clear();
			_fitQueued = true;
		}
		_graph = document != null ? DialogueGraph.Of(document) : new DialogueGraph();

		var problems = new Dictionary<DialogueRow, List<DialogueProblem>>();
		foreach (DialogueProblem problem in Workspace.Problems.All)
		{
			if (problem.Row != null && problem.Length == ELineLength.Fits)
			{
				if (!problems.TryGetValue(problem.Row, out List<DialogueProblem> found))
				{
					problems[problem.Row] = found = new List<DialogueProblem>();
				}
				found.Add(problem);
			}
		}

		var unused = new Dictionary<string, DialogueGraphNode>(_nodes);
		_nodes.Clear();
		_byName.Clear();
		foreach (DialogueNode model in _graph.Nodes)
		{
			string key = model.LayoutKey ?? $"{model.Kind}#{model.Head.Line}";
			if (!unused.Remove(key, out DialogueGraphNode node))
			{
				node = nodeScene.Instantiate<DialogueGraphNode>();
				node.Name = $"Node{_made++}";
				graph.AddChild(node);
				node.GuiInput += input => Wheel(input, node);
				node.Resized += QueuePlace;
				DialogueGraphNode toggled = node;
				node.toggle.Pressed += () => Toggle(toggled);
			}
			_nodes[key] = node;
			_byName[node.Name] = node;
			node.Node = model;
			node.Key = key;
			// Only a branch hides its lines.
			node.Expanded = model.Kind != EDialogueNode.Branch || Expanded(file).Contains(key);
			Paint(node, file.CanEdit, problems);
		}
		foreach (DialogueGraphNode gone in unused.Values)
		{
			graph.RemoveChild(gone);
			gone.QueueFree();
		}

		graph.ClearConnections();
		var drawn = new HashSet<(StringName, int, StringName)>();
		foreach (DialogueLink link in _graph.Links)
		{
			if (link.To != null && NodeFor(link.From) is { } from && NodeFor(link.To) is { } to)
			{
				int port = OutputPort(link.From, link.Line);
				if (drawn.Add((from.Name, port, to.Name)))
				{
					graph.ConnectNode(from.Name, port, to.Name, 0);
				}
			}
		}
		Place();

		DialogueRow row = Workspace.SelectedRow;
		DialogueGraphNode selected = NodeFor(row != null ? _graph.NodeOf(row) : null);
		bool canEdit = document != null && row != null;
		addButton.Disabled = !canEdit || DialogueStructure.WhyNotAddAfter(row) != null;
		deleteButton.Disabled = !canEdit;
		scriptButton.Disabled = !canEdit;
		arrangeButton.Disabled = document == null || file.Layout.Nodes.Count == 0;
		if (selected != null && !selected.Selected)
		{
			graph.SetSelected(selected);
		}
		if (_focusNext != null && LineOf(_focusNext) is { } next)
		{
			next.FocusStart();
		}
		_focusNext = null;
		if (row != _shownRow && selected != null && !_fitQueued)
		{
			_shownRow = row;
			Callable.From(() => Reveal(selected)).CallDeferred();
		}
		if (_fitQueued && !_fitting)
		{
			_shownRow = row;
			FitSoon();
		}
	}

	void Paint(DialogueGraphNode node, bool canEdit, Dictionary<DialogueRow, List<DialogueProblem>> problems)
	{
		DialogueNode model = node.Node;
		int width = model.Kind switch
		{
			EDialogueNode.Start => startWidth,
			EDialogueNode.Group => groupWidth,
			_ => node.Expanded ? nodeWidth : collapsedWidth,
		};
		node.CustomMinimumSize = new Vector2(width, 0);
		node.ShowKind(model.Kind);
		bool toggles = model.Kind == EDialogueNode.Branch;
		node.toggle.Visible = toggles;
		node.toggle.Text = node.Expanded ? Settings.collapseGlyph : Settings.expandGlyph;
		node.toggle.TooltipText = node.Expanded ? Settings.collapseHint : Settings.expandHint;
		node.heading.maxWidth = width - margin - (toggles ? node.toggle.GetCombinedMinimumSize().X : 0);
		node.heading.Show(HeadingMarks(model));

		var unused = new Dictionary<DialogueRow, Control>(node.Lines);
		node.Lines.Clear();
		node.Ordered.Clear();
		int shownRows = node.Expanded ? model.Rows.Count : 0;
		for (int i = 0; i < shownRows; i++)
		{
			DialogueRow row = model.Rows[i];
			if (!unused.Remove(row, out Control shown))
			{
				if (model.Kind == EDialogueNode.Start)
				{
					var opening = openingScene.Instantiate<DialogueScriptHeading>();
					opening.chips.maxWidth = startWidth - margin;
					shown = opening;
				}
				else
				{
					var made = lineScene.Instantiate<DialogueScriptLine>();
					made.before.maxWidth = chipWidth;
					made.after.maxWidth = chipWidth;
					DialogueScriptLine line = made;
					made.box.GuiInput += input => Wheel(input, line.box);
					made.mark.GuiInput += input => OnGripInput(line, input);
					shown = made;
					node.AddChild(shown);
					// A choice is one line until it is edited.
					made.Briefed = model.Kind == EDialogueNode.Group;
					made.Reshaped += node.ShrinkSoon;
				}
				if (shown.GetParent() == null)
				{
					node.AddChild(shown);
				}
			}
			// After the head.
			node.MoveChild(shown, i + 1);
			node.Lines[row] = shown;
			node.Ordered.Add(shown);
			if (shown is DialogueScriptLine scriptLine)
			{
				PaintLine(scriptLine, model, row, canEdit, problems);
			}
			else
			{
				PaintOpening((DialogueScriptHeading)shown, _graph.Openings[i]);
			}
		}
		foreach (Control gone in unused.Values)
		{
			node.RemoveChild(gone);
			gone.QueueFree();
		}
		AlignChips(node);
		node.ShrinkSoon();

		// A slot is a child, and the head is the first. Every node is entered at its
		// head. A collapsed branch is left from its head too, an open one after its
		// last line, and the start and a group from each line.
		string slots = $"{model.Kind} {shownRows}";
		if (node.SlotsShownAs != slots)
		{
			node.SlotsShownAs = slots;
			node.ClearAllSlots();
			bool enters = model.Kind != EDialogueNode.Start;
			Color inColor = model.Kind == EDialogueNode.Group ? groupPortColor : branchPortColor;
			int inType = model.Kind == EDialogueNode.Group ? ToGroup : ToBranch;
			bool headLeaves = model.Kind == EDialogueNode.Branch && shownRows == 0;
			node.SetSlot(0, enters, inType, inColor, headLeaves, ToGroup, groupPortColor);
			for (int i = 0; i < shownRows; i++)
			{
				bool leaves = model.Kind != EDialogueNode.Branch || i == shownRows - 1;
				node.SetSlot(i + 1, false, 0, Colors.White, leaves,
					model.Kind == EDialogueNode.Branch ? ToGroup : ToBranch, model.Kind == EDialogueNode.Branch ? groupPortColor : branchPortColor);
			}
		}
	}

	void PaintLine(DialogueScriptLine line, DialogueNode model, DialogueRow row, bool canEdit, Dictionary<DialogueRow, List<DialogueProblem>> problems)
	{
		var item = new DialogueScriptItem { Kind = model.Kind == EDialogueNode.Group ? EScriptItem.Choice : EScriptItem.Paragraph, Row = row, Name = model.Name };
		Color color = row == Workspace.SelectedRow ? Settings.selectedColor : Settings.playerColor;
		List<DialogueProblem> found = problems.TryGetValue(row, out List<DialogueProblem> f) ? f : new List<DialogueProblem>();
		bool grip = canEdit && model.Rows.Count > 1;
		bool destination = DialogueScript.Destination(row) != null;
		string shownAs = string.Join("\u0001", Editor.Marks.Version, color, canEdit, grip, string.Join("\n", found.ConvertAll(p => p.Message)),
			row.Text, row.Key, row.Goto, row.Language, row.Condition, row.OnStart, row.OnComplete, destination);
		if (line.ShownAs == shownAs)
		{
			return;
		}
		line.Show(this, item, color, canEdit, grip);
		line.ShowMarks(Glyphs(Editor.Marks.Left(item)), Glyphs(Editor.Marks.Right(item)), found);
		// A link draws where a choice goes; the line says it only when it ends there
		// or names nothing.
		line.link.Visible = item.Kind == EScriptItem.Choice && !destination;
		line.ShownAs = shownAs;
	}

	// Commands and conditions shrink to their glyph, one for all of a cell, so a
	// line's words keep the width; what they do is in the tooltip. The script spells
	// them out.
	List<(string Text, Color Color, string Hint)> Glyphs(List<(string Text, Color Color, string Hint)> marks)
	{
		var shown = new List<(string Text, Color Color, string Hint)>();
		var merged = new Dictionary<string, int>();
		foreach ((string text, Color color, string hint) in marks)
		{
			string glyph = null;
			foreach (string action in new[] { Settings.startGlyph, Settings.completeGlyph, Settings.conditionGlyph })
			{
				if (text.StartsWith(action + " "))
				{
					glyph = action;
				}
			}
			if (glyph == null)
			{
				shown.Add((text, color, hint));
			}
			else if (merged.TryGetValue(glyph, out int at))
			{
				(string was, Color wasColor, string wasHint) = shown[at];
				shown[at] = (was, color == Settings.errorColor ? color : wasColor, wasHint + "\n" + hint);
			}
			else
			{
				merged[glyph] = shown.Count;
				shown.Add((glyph, color, hint));
			}
		}
		return shown;
	}

	void PaintOpening(DialogueScriptHeading shown, DialogueOpening opening)
	{
		var marks = new List<(string, Color, string)>();
		Color quiet = Settings.quietColor;
		DialogueRow row = opening.IsEntry ? opening.Row : DialogueFields.Home(opening.Row, EDialogueColumn.Condition);
		Editor.Marks.AddCommands(marks, row, EDialogueColumn.Condition, Settings.conditionGlyph, Settings.opensIfHint);
		if (marks.Count == 0)
		{
			marks.Add((otherwiseText, quiet, otherwiseHint));
		}
		if (opening.IsEntry)
		{
			Editor.Marks.AddCommands(marks, row, EDialogueColumn.OnStart, Settings.startGlyph, Settings.startHint);
			if (Editor.Marks.Vocalizes(row))
			{
				marks.Add((Settings.vocalizeGlyph, Settings.commandColor, Settings.vocalizeHint));
			}
			if (_graph.Links.Find(l => l.Row == row && l.From == _graph.Start)?.To == null)
			{
				marks.Add((string.Format(Settings.gotoFormat, row.Goto), Settings.errorColor, string.Format(Settings.brokenGotoHint, row.Goto)));
			}
		}
		else
		{
			marks[0] = (marks[0].Item1, marks[0].Item2, marks[0].Item3 + "\n" + derivedHint);
		}
		var item = new DialogueScriptItem { Kind = EScriptItem.Opening, Row = opening.Row };
		(string text, Color color, string hint) = marks[0];
		marks.RemoveAt(0);
		shown.Show(this, item, text, opening.Row == Workspace.SelectedRow ? Settings.selectedColor : color, marks);
		shown.TooltipText = hint;
		shown.CustomMinimumSize = Vector2.Zero;
	}

	List<(string, Color, string)> HeadingMarks(DialogueNode model)
	{
		var marks = new List<(string, Color, string)>();
		switch (model.Kind)
		{
			case EDialogueNode.Start:
				marks.Add((startTitle, Settings.headingColor, ""));
				break;
			case EDialogueNode.Group:
				// Its lines say it is the player's; the name is only for linking to it.
				marks.Add((model.Name, Settings.quietColor, Settings.thenHint));
				break;
			default:
				// The language is a word, so it goes in the name's tooltip rather than the title.
				string language = DialogueFields.Home(model.Head, EDialogueColumn.Language).Language;
				List<(string Text, Color Color, string Hint)> settings = Glyphs(Editor.Marks.Heading(new DialogueScriptItem { Kind = EScriptItem.Branch, Row = model.Head, Name = model.Name }, exitAlways: false));
				string hint = language.Length > 0 ? string.Format(Settings.languageHint, language) : "";
				settings.RemoveAll(m => language.Length > 0 && m.Text == language);
				marks.Add((model.Name, Settings.headingColor, hint));
				marks.AddRange(settings);
				break;
		}
		return marks;
	}

	// The port a link leaves from: a branch has one, a group and the start one per line.
	static int OutputPort(DialogueNode node, int line)
	{
		return node.Kind == EDialogueNode.Branch ? 0 : line;
	}

	DialogueGraphNode NodeFor(DialogueNode model)
	{
		if (model == null)
		{
			return null;
		}
		foreach (DialogueGraphNode node in _nodes.Values)
		{
			if (node.Node == model)
			{
				return node;
			}
		}
		return null;
	}

	public DialogueGraphNode NodeOf(DialogueRow row)
	{
		return row != null && _graph != null ? NodeFor(_graph.NodeOf(row)) : null;
	}

	public IEnumerable<DialogueGraphNode> Nodes => _nodes.Values;

	public DialogueScriptLine LineOf(DialogueRow row)
	{
		return NodeOf(row)?.LineOf(row);
	}

	// ---- Placing ---------------------------------------------------------------------

	// Once at the end of the frame, after a node changed size.
	void QueuePlace()
	{
		if (!_placeQueued)
		{
			_placeQueued = true;
			Callable.From(() =>
			{
				_placeQueued = false;
				if (IsInstanceValid(this) && IsVisibleInTree())
				{
					Place();
				}
			}).CallDeferred();
		}
	}

	void Place()
	{
		DialogueFile file = Workspace.SelectedFile;
		if (_graph == null || file == null || _movingNodes)
		{
			return;
		}
		Dictionary<DialogueNode, (int X, int Y)> places = _graph.Place(file.Layout, SizeOf, gapX, gapY);
		foreach (DialogueGraphNode node in _nodes.Values)
		{
			if (places.TryGetValue(node.Node, out (int X, int Y) at) && node.PositionOffset != new Vector2(at.X, at.Y))
			{
				node.PositionOffset = new Vector2(at.X, at.Y);
			}
		}
	}

	(int W, int H) SizeOf(DialogueNode model)
	{
		DialogueGraphNode node = NodeFor(model);
		if (node == null)
		{
			return (nodeWidth, 0);
		}
		Vector2 size = node.Size.Max(node.GetCombinedMinimumSize());
		return (Mathf.CeilToInt(size.X), Mathf.CeilToInt(size.Y));
	}

	// Moving one node pins them all, as adding one does, so that nothing else jumps.
	void OnBeginNodeMove()
	{
		_movingNodes = true;
		_movedFrom.Clear();
		foreach (DialogueGraphNode node in _nodes.Values)
		{
			_movedFrom[node] = node.PositionOffset;
		}
	}

	void OnEndNodeMove()
	{
		_movingNodes = false;
		DialogueFile file = Workspace.SelectedFile;
		// A click on a node begins and ends a move too.
		bool moved = false;
		foreach (DialogueGraphNode node in _nodes.Values)
		{
			moved |= !_movedFrom.TryGetValue(node, out Vector2 was) || was != node.PositionOffset;
		}
		if (file?.CanEdit != true || !moved)
		{
			return;
		}
		Workspace.Place(file, Places());
	}

	List<(string Node, double X, double Y)> Places()
	{
		var places = new List<(string, double, double)>();
		foreach (DialogueGraphNode node in _nodes.Values)
		{
			if (node.Node.LayoutKey != null)
			{
				places.Add((node.Node.LayoutKey, node.PositionOffset.X, node.PositionOffset.Y));
			}
		}
		return places;
	}

	// GraphEdit sets its scroll range a frame after its nodes move, and clamps an
	// offset set before then to the old one.
	async void FitSoon()
	{
		_fitting = true;
		for (int i = 0; i < FitFrames; i++)
		{
			await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
		}
		_fitting = false;
		if (!IsInstanceValid(this) || !IsVisibleInTree())
		{
			return;
		}
		Fit();
		// Only when the fit left it out entirely: reading starts at the top left.
		if (NodeOf(Workspace.SelectedRow) is { } selected
			&& !new Rect2(graph.ScrollOffset, graph.Size).Intersects(new Rect2(selected.PositionOffset * graph.Zoom, selected.Size * graph.Zoom)))
		{
			Reveal(selected);
		}
	}

	// Shows the top left of the whole graph.
	void Fit()
	{
		_fitQueued = false;
		if (_nodes.Count == 0)
		{
			return;
		}
		Vector2 least = new Vector2(float.MaxValue, float.MaxValue);
		foreach (DialogueGraphNode node in _nodes.Values)
		{
			least = least.Min(node.PositionOffset);
		}
		graph.ScrollOffset = least * graph.Zoom - new Vector2(margin, margin);
	}

	// The marks before and after every line of a node take the same width, so the
	// lines' text starts and ends in one column.
	static void AlignChips(DialogueGraphNode node)
	{
		float before = 0;
		float after = 0;
		foreach (Control shown in node.Ordered)
		{
			if (shown is DialogueScriptLine line)
			{
				before = Mathf.Max(before, line.before.Width);
				after = Mathf.Max(after, line.after.Width);
			}
		}
		foreach (Control shown in node.Ordered)
		{
			if (shown is DialogueScriptLine line)
			{
				Align(line.before, before);
				Align(line.after, after);
			}
		}
	}

	static void Align(DialogueChips chips, float width)
	{
		chips.Visible = width > 0;
		chips.CustomMinimumSize = new Vector2(width, chips.CustomMinimumSize.Y);
	}

	// Scrolls a node into view when its title is not: centred where it fits, else
	// with its top left in the corner, where its reading starts.
	void Reveal(DialogueGraphNode node)
	{
		if (!IsInstanceValid(node) || !node.IsInsideTree())
		{
			return;
		}
		Rect2 view = new Rect2(graph.ScrollOffset, graph.Size);
		Rect2 rect = new Rect2(node.PositionOffset * graph.Zoom, node.Size * graph.Zoom);
		var title = new Rect2(rect.Position, new Vector2(Mathf.Min(rect.Size.X, graph.Size.X), Mathf.Min(rect.Size.Y, titleReach * graph.Zoom)));
		if (view.Encloses(title))
		{
			return;
		}
		Vector2 offset = rect.Position + rect.Size / 2 - graph.Size / 2;
		Vector2 corner = rect.Position - new Vector2(margin, margin);
		graph.ScrollOffset = new Vector2(rect.Size.X + margin * 2 > graph.Size.X ? corner.X : offset.X, rect.Size.Y + margin * 2 > graph.Size.Y ? corner.Y : offset.Y);
	}

	// The mouse wheel over a node or one of its boxes moves the view, as it does over
	// the graph; with Ctrl it zooms. A box would otherwise keep it.
	void Wheel(InputEvent input, Control over)
	{
		if (input is not InputEventMouseButton { Pressed: true } button
			|| button.ButtonIndex is not (MouseButton.WheelUp or MouseButton.WheelDown or MouseButton.WheelLeft or MouseButton.WheelRight))
		{
			return;
		}
		float sign = button.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelLeft ? -1 : 1;
		float factor = button.Factor > 0 ? button.Factor : 1;
		if (button.IsCommandOrControlPressed())
		{
			// About the mouse, as the graph's own zoom is.
			Vector2 mouse = graph.GetLocalMousePosition();
			Vector2 under = (mouse + graph.ScrollOffset) / graph.Zoom;
			graph.Zoom = sign < 0 ? graph.Zoom * graph.ZoomStep : graph.Zoom / graph.ZoomStep;
			graph.ScrollOffset = under * graph.Zoom - mouse;
		}
		else if (button.ShiftPressed || button.ButtonIndex is MouseButton.WheelLeft or MouseButton.WheelRight)
		{
			graph.ScrollOffset += new Vector2(sign * wheelStep * factor, 0);
		}
		else
		{
			graph.ScrollOffset += new Vector2(0, sign * wheelStep * factor);
		}
		over.AcceptEvent();
	}

	// ---- Links ---------------------------------------------------------------------------

	// The row whose goto a node's output port writes, or null (with the reason said)
	// for an opening that is a branch's own condition.
	DialogueRow RowOfPort(StringName nodeName, long port)
	{
		if (!_byName.TryGetValue(nodeName, out DialogueGraphNode node))
		{
			return null;
		}
		DialogueNode model = node.Node;
		switch (model.Kind)
		{
			case EDialogueNode.Start:
				DialogueOpening opening = _graph.Openings[(int)port];
				if (!opening.IsEntry)
				{
					Editor.Say(derivedHint, isProblem: true);
					_refused = true;
					return null;
				}
				return opening.Row;
			case EDialogueNode.Branch:
				return model.Rows[^1];
			default:
				return model.Rows[(int)port];
		}
	}

	void OnConnectionRequest(StringName fromNode, long fromPort, StringName toNode, long toPort)
	{
		DialogueRow row = RowOfPort(fromNode, fromPort);
		if (row != null && _byName.TryGetValue(toNode, out DialogueGraphNode to))
		{
			_linking = (row, to.Node.Name);
		}
	}

	// Taking a link's end off its node: it goes at once, and the change is made when
	// the drag ends, as one edit with wherever it is dropped.
	void OnDisconnectionRequest(StringName fromNode, long fromPort, StringName toNode, long toPort)
	{
		DialogueRow row = RowOfPort(fromNode, fromPort);
		if (row != null)
		{
			_breaking = row;
			graph.DisconnectNode(fromNode, (int)fromPort, toNode, (int)toPort);
		}
	}

	void OnConnectionToEmpty(StringName fromNode, long fromPort, Vector2 releasePosition)
	{
		DialogueRow row = RowOfPort(fromNode, fromPort);
		if (row != null)
		{
			EDialogueNode kind = _byName[fromNode].Node.Kind == EDialogueNode.Branch ? EDialogueNode.Group : EDialogueNode.Branch;
			_making = (row, kind, (releasePosition + graph.ScrollOffset) / graph.Zoom);
		}
	}

	void FinishLinkDrag()
	{
		DialogueFile file = Workspace.SelectedFile;
		(DialogueRow Row, string To)? linking = _linking;
		(DialogueRow Row, EDialogueNode Kind, Vector2 At)? making = _making;
		DialogueRow breaking = _breaking;
		bool refused = _refused;
		_linking = null;
		_making = null;
		_breaking = null;
		_refused = false;
		if (file?.CanEdit != true)
		{
			return;
		}
		string why = null;
		if (linking is { } link)
		{
			why = Workspace.Link(file, link.Row, link.To);
		}
		else if (making is { } make)
		{
			AskForNode(make.Kind, make.Row, make.At);
		}
		else if (breaking != null)
		{
			why = Workspace.Link(file, breaking, "");
		}
		if (why != null)
		{
			Editor.Say(why, isProblem: true);
		}
		if (why != null || refused)
		{
			// Puts back what the drag took off.
			Repaint();
		}
	}

	void OnPopupRequest(Vector2 at)
	{
		if (Workspace.SelectedFile?.CanEdit != true)
		{
			return;
		}
		_menuAt = (at + graph.ScrollOffset) / graph.Zoom;
		newMenu.Position = (Vector2I)(graph.GetScreenPosition() + at);
		newMenu.Popup();
	}

	Vector2 _menuAt;

	void OnNewMenu(long id)
	{
		AskForNode(id == 0 ? EDialogueNode.Branch : EDialogueNode.Group, null, _menuAt);
	}

	// Asks for a name, then makes the node at `at` (graph pixels), led to from `from`.
	void AskForNode(EDialogueNode kind, DialogueRow from, Vector2 at)
	{
		DialogueFile file = Workspace.SelectedFile;
		string stem = kind == EDialogueNode.Group ? newGroupName : newBranchName;
		string name = stem;
		for (int i = 2; Workspace.WhyNotNewNode(file, kind, name) != null; i++)
		{
			name = stem + i;
		}
		Editor.namePrompt.Ask(kind == EDialogueNode.Group ? newGroupTitle : newBranchTitle, name, n => Workspace.WhyNotNewNode(file, kind, n), accepted =>
		{
			Vector2 free = FreeSpot(at, new Vector2(nodeWidth, newNodeHeight));
			if (kind == EDialogueNode.Branch)
			{
				Expanded(file).Add(DialogueLayout.Branch(accepted));
			}
			string why = Workspace.NewNode(file, kind, accepted, from, free.X, free.Y, Places());
			if (why != null)
			{
				Editor.Say(why, isProblem: true);
			}
			else
			{
				_focusNext = Workspace.SelectedRow;
			}
		}, takesInitial: true);
	}

	// The nearest place to `at` (graph pixels, a top left) where a node of `size`
	// overlaps none: `at` itself, else pushed down or right past what it hits,
	// whichever is nearer.
	Vector2 FreeSpot(Vector2 at, Vector2 size)
	{
		var taken = new List<Rect2>();
		foreach (DialogueGraphNode node in _nodes.Values)
		{
			taken.Add(new Rect2(node.PositionOffset, node.Size).Grow(gapY / 2f));
		}
		Vector2 Push(Vector2 axis)
		{
			Vector2 spot = at;
			for (int tries = 0; tries <= taken.Count; tries++)
			{
				Rect2 hit = taken.Find(r => r.Intersects(new Rect2(spot, size)));
				if (hit.Size == Vector2.Zero)
				{
					return spot;
				}
				spot = axis.X > 0 ? new Vector2(hit.End.X, spot.Y) : new Vector2(spot.X, hit.End.Y);
			}
			return spot;
		}
		Vector2 down = Push(Vector2.Down);
		Vector2 right = Push(Vector2.Right);
		return down.DistanceTo(at) <= right.DistanceTo(at) ? down : right;
	}

	HashSet<string> Expanded(DialogueFile file)
	{
		if (!_expanded.TryGetValue(file, out HashSet<string> keys))
		{
			_expanded[file] = keys = new HashSet<string>();
		}
		return keys;
	}

	void Toggle(DialogueGraphNode node)
	{
		DialogueFile file = Workspace.SelectedFile;
		if (file == null || node.Key == null)
		{
			return;
		}
		HashSet<string> keys = Expanded(file);
		if (!keys.Remove(node.Key))
		{
			keys.Add(node.Key);
		}
		ApplyTyped();
		Repaint();
	}

	void OnNodeSelected(Node selected)
	{
		if (selected is DialogueGraphNode node && node.Node != null && !node.Node.Rows.Contains(Workspace.SelectedRow) && node.Node.Head?.Document != null)
		{
			Workspace.Select(Workspace.SelectedFile, node.Node.Head);
		}
	}

	// ---- Reordering ------------------------------------------------------------------------

	void OnGripInput(DialogueScriptLine line, InputEvent input)
	{
		if (input is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } && line.box.Editable
			&& DialogueStructure.Siblings(line.Row).Count > 1)
		{
			ApplyTyped();
			_dragging = line;
			_dropAt = -1;
			line.mark.AcceptEvent();
		}
	}

	public override void _Input(InputEvent input)
	{
		if (Pan(input))
		{
			GetViewport().SetInputAsHandled();
			return;
		}
		DragLine(input);
	}

	// A middle-button drag anywhere over the graph, text boxes included, moves the
	// view by exactly what the mouse moved. A menu or prompt over the graph is a
	// window of its own and gets the button first. It is done here, before the graph
	// sees the button: GraphEdit's own pan stops for good at the first wheel event of the
	// drag (its panner takes the wheel's release for the end of a drag), and the
	// wheel moved the view as well, so a wheel that rolls as it is pressed or
	// spins freely made the view jump and then stop following the mouse.
	bool Pan(InputEvent input)
	{
		switch (input)
		{
			case InputEventMouseButton { ButtonIndex: MouseButton.Middle } button:
				if (button.Pressed && !_panning && IsVisibleInTree() && graph.GetGlobalRect().HasPoint(button.Position))
				{
					_panning = true;
					return true;
				}
				if (!button.Pressed && _panning)
				{
					_panning = false;
					return true;
				}
				return false;
			case InputEventMouseMotion motion when _panning:
				graph.ScrollOffset -= motion.Relative;
				return true;
			case InputEventMouseButton when _panning:
				// The wheel and other buttons while the view is held.
				return true;
			default:
				return false;
		}
	}

	// While a line is dragged by its grip: where it would land, and the move when let go.
	void DragLine(InputEvent input)
	{
		if (_dragging == null)
		{
			return;
		}
		if (input is InputEventMouseMotion motion)
		{
			ShowDrop(motion.GlobalPosition);
			GetViewport().SetInputAsHandled();
		}
		else if (input is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false } release)
		{
			ShowDrop(release.GlobalPosition);
			DialogueScriptLine line = _dragging;
			int to = _dropAt;
			_dragging = null;
			dropMarker.Visible = false;
			GetViewport().SetInputAsHandled();
			List<DialogueRow> siblings = DialogueStructure.Siblings(line.Row);
			if (to >= 0 && siblings.IndexOf(line.Row) != to)
			{
				MoveTo(line, to);
			}
		}
	}

	// `at` is a point on the screen. The line lands among the others where the point
	// is: after every line whose middle is above it.
	void ShowDrop(Vector2 at)
	{
		DialogueGraphNode node = NodeOf(_dragging.Row);
		if (node == null)
		{
			return;
		}
		var others = node.Ordered.FindAll(c => c != _dragging);
		int index = others.FindAll(c => c.GetGlobalRect().GetCenter().Y < at.Y).Count;
		_dropAt = index;
		Rect2 rect = node.GetGlobalRect();
		float y = index == 0 ? others[0].GetGlobalRect().Position.Y
			: index == others.Count ? others[^1].GetGlobalRect().End.Y
			: (others[index - 1].GetGlobalRect().End.Y + others[index].GetGlobalRect().Position.Y) / 2;
		dropMarker.GlobalPosition = new Vector2(rect.Position.X, y - dropMarker.Size.Y / 2);
		dropMarker.Size = new Vector2(rect.Size.X, dropMarker.Size.Y);
		dropMarker.Visible = true;
	}

	public bool Move(DialogueScriptLine line, int by)
	{
		if (line?.Row?.Document == null)
		{
			return false;
		}
		int at = DialogueStructure.Siblings(line.Row).IndexOf(line.Row);
		MoveTo(line, at + by);
		return true;
	}

	void MoveTo(DialogueScriptLine line, int to)
	{
		line.ApplyTyped();
		string why = Workspace.Move(Workspace.SelectedFile, line.Row, to);
		if (why != null)
		{
			Editor.Say(why, isProblem: true);
			return;
		}
		_focusNext = line.Row;
	}

	// ---- What the lines ask for -------------------------------------------------------------

	public void Go(DialogueRow row)
	{
		if (row == null)
		{
			return;
		}
		_focusNext = row;
		Workspace.Select(Workspace.SelectedFile, row);
		Repaint();
	}

	public void ApplyTyped()
	{
		foreach (DialogueGraphNode node in _nodes.Values)
		{
			foreach (Control shown in node.Ordered)
			{
				if (shown is DialogueScriptLine line && line.box.HasFocus())
				{
					line.ApplyTyped();
				}
			}
		}
	}

	public void Split(DialogueScriptLine line)
	{
		if (line == null)
		{
			return;
		}
		line.ApplyTyped();
		Then(Workspace.Split(Workspace.SelectedFile, line.Row, line.CaretInCell()));
	}

	public void AddAfter(DialogueScriptLine line)
	{
		if (line == null)
		{
			return;
		}
		line.ApplyTyped();
		Then(Workspace.AddAfter(Workspace.SelectedFile, line.Row));
	}

	public void Delete(DialogueRow row)
	{
		ApplyTyped();
		Editor.DeleteRow(row, () => _focusNext = Workspace.SelectedRow);
	}

	void Then(string why)
	{
		if (why != null)
		{
			Editor.Say(why, isProblem: true);
			return;
		}
		_focusNext = Workspace.SelectedRow;
	}

	// The selected line in the script view.
	void ShowInScript()
	{
		DialogueRow row = Workspace.SelectedRow;
		ApplyTyped();
		Editor.centre.CurrentTab = Editor.scriptView.GetIndex();
		Editor.scriptView.Go(row);
	}
}
