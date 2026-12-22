using System.Collections.Generic;
using Godot;

// The selected character as a screenplay, for working on the words: branches in
// file order with their paragraphs, each group's choices under the first branch
// that leads to it, every line in a box of its own. Flow is designed in the graph;
// here it is only marked (DialogueMarks). The only structure changed here is
// splitting a paragraph, adding a line after another, and deleting one.
[GlobalClass]
public partial class DialogueScriptView : Control, IDialogueView, IDialogueLineHost
{
	[Export] public ScrollContainer scroll;
	[Export] public Container column;
	[Export] public PackedScene lineScene;
	[Export] public PackedScene headingScene;
	[Export] public Button splitButton;
	[Export] public Button addButton;
	[Export] public Button deleteButton;

	// Pixels per step in.
	[Export] public int indentWidth = 24;

	[Export] public string openingsTitle = "Openings";
	[Export] public string unreachedTitle = "Choices nothing leads to";
	[Export] public string shopTitle = "Shop lines";
	[Export] public string straysTitle = "Rows in no branch or group";
	// {0} is a name.
	[Export] public string branchFormat = "{0}";
	[Export] public string groupFormat = "Choices: {0}";
	[Export] public string openingFormat = "Opens on {0}";

	readonly Dictionary<(DialogueRow, EScriptItem, EScriptSection), Control> _shown = new Dictionary<(DialogueRow, EScriptItem, EScriptSection), Control>();
	// The row last brought into view, and the one whose box takes the caret next.
	DialogueRow _shownRow;
	DialogueRow _focusNext;

	public DialogueEditor Editor { get; private set; }
	public int IndentWidth => indentWidth;

	DialogueWorkspace Workspace => Editor.Workspace;

	public void Open(DialogueEditor editor)
	{
		Editor = editor;
		splitButton.Pressed += () => Split(LineOf(Workspace.SelectedRow));
		addButton.Pressed += () => AddAfter(LineOf(Workspace.SelectedRow));
		deleteButton.Pressed += () => Delete(Workspace.SelectedRow);
		VisibilityChanged += () =>
		{
			_shownRow = null;
			Repaint();
		};
	}

	// Not while another view is in front: showing it again repaints it.
	public void Repaint()
	{
		if (!IsVisibleInTree())
		{
			return;
		}
		DialogueFile file = Workspace.SelectedFile;
		DialogueDocument document = file?.CanEdit == true ? file.Document : null;
		List<DialogueScriptItem> items = document != null ? DialogueScript.Of(document) : new List<DialogueScriptItem>();
		// The word count shows the length problems.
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

		var unused = new Dictionary<(DialogueRow, EScriptItem, EScriptSection), Control>(_shown);
		_shown.Clear();
		for (int i = 0; i < items.Count; i++)
		{
			DialogueScriptItem item = items[i];
			var key = (item.Row, item.Kind, item.Section);
			if (!unused.Remove(key, out Control shown))
			{
				shown = (IsLine(item.Kind) ? lineScene : headingScene).Instantiate<Control>();
				column.AddChild(shown);
			}
			column.MoveChild(shown, i);
			_shown[key] = shown;
			if (shown is DialogueScriptLine line)
			{
				DialogueEditorData settings = Editor.settings;
				Color color = item.Row == Workspace.SelectedRow ? settings.selectedColor : settings.playerColor;
				List<DialogueProblem> found = problems.TryGetValue(item.Row, out List<DialogueProblem> f) ? f : new List<DialogueProblem>();
				DialogueRow r = item.Row;
				// Most lines are as they were: one key press changes one row.
				string shownAs = string.Join("\u0001", Editor.Marks.Version, item.Depth, color, file.CanEdit, string.Join("\n", found.ConvertAll(p => p.Message)),
					r.Text, r.Key, r.Goto, r.Language, r.Condition, r.OnStart, r.OnComplete,
					item.Kind == EScriptItem.Choice && DialogueScript.Destination(r) != null);
				if (line.ShownAs != shownAs)
				{
					line.Show(this, item, color, file.CanEdit);
					line.ShowMarks(Editor.Marks.Left(item), Editor.Marks.Right(item), found);
					line.ShownAs = shownAs;
				}
			}
			else
			{
				// A branch's and a group's rows are lines of their own, which show it.
				bool selected = item.Kind == EScriptItem.Opening && item.Row == Workspace.SelectedRow;
				DialogueEditorData settings = Editor.settings;
				((DialogueScriptHeading)shown).Show(this, item, Title(item), selected ? settings.selectedColor : item.Kind == EScriptItem.Section ? settings.quietColor : settings.headingColor, Editor.Marks.Heading(item, exitAlways: true));
			}
		}
		foreach (Control gone in unused.Values)
		{
			column.RemoveChild(gone);
			gone.QueueFree();
		}

		DialogueRow row = Workspace.SelectedRow;
		bool canEdit = document != null && row != null;
		splitButton.Disabled = !canEdit || !DialogueStructure.IsParagraph(row);
		addButton.Disabled = !canEdit || DialogueStructure.WhyNotAddAfter(row) != null;
		deleteButton.Disabled = !canEdit;
		if (_focusNext != null && LineOf(_focusNext) is { } next)
		{
			next.FocusStart();
		}
		_focusNext = null;
		if (row != _shownRow && IsVisibleInTree())
		{
			_shownRow = row;
			Control control = (Control)LineOf(row) ?? HeadingOf(row);
			if (control != null)
			{
				Callable.From(() => scroll.EnsureControlVisible(control)).CallDeferred();
			}
		}
	}

	static bool IsLine(EScriptItem kind)
	{
		return kind is EScriptItem.Paragraph or EScriptItem.Choice or EScriptItem.ShopLine or EScriptItem.Stray;
	}

	string Title(DialogueScriptItem item)
	{
		return item.Kind switch
		{
			EScriptItem.Section => item.Section switch
			{
				EScriptSection.Openings => openingsTitle,
				EScriptSection.UnreachedGroups => unreachedTitle,
				EScriptSection.ShopLines => shopTitle,
				_ => straysTitle,
			},
			EScriptItem.Opening => string.Format(openingFormat, item.Name),
			EScriptItem.Group => string.Format(groupFormat, item.Name),
			_ => string.Format(branchFormat, item.Name),
		};
	}

	// ---- Finding what shows a row ------------------------------------------------------

	public DialogueScriptLine LineOf(DialogueRow row)
	{
		foreach (EScriptItem kind in new[] { EScriptItem.Paragraph, EScriptItem.Choice, EScriptItem.ShopLine, EScriptItem.Stray })
		{
			if (row != null && _shown.TryGetValue((row, kind, EScriptSection.None), out Control shown))
			{
				return (DialogueScriptLine)shown;
			}
		}
		return null;
	}

	public DialogueScriptHeading HeadingOf(DialogueRow row)
	{
		foreach (EScriptItem kind in new[] { EScriptItem.Branch, EScriptItem.Opening, EScriptItem.Group })
		{
			if (row != null && _shown.TryGetValue((row, kind, EScriptSection.None), out Control shown))
			{
				return (DialogueScriptHeading)shown;
			}
		}
		return null;
	}

	// ---- What the lines ask for ---------------------------------------------------------

	// Selects a row and gives its box the caret, as a link or a heading does.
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

	// Puts every box's typing in its row. Call before anything that must see it.
	public void ApplyTyped()
	{
		foreach (Control shown in _shown.Values)
		{
			if (shown is DialogueScriptLine { } line && line.box.HasFocus())
			{
				line.ApplyTyped();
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

	// Order is designed in the graph.
	public bool Move(DialogueScriptLine line, int by)
	{
		return false;
	}

	public void Delete(DialogueRow row)
	{
		ApplyTyped();
		Editor.DeleteRow(row, () => _focusNext = Workspace.SelectedRow);
	}

	// After a change that selected the row to go on with.
	void Then(string why)
	{
		if (why != null)
		{
			Editor.Say(why, isProblem: true);
			return;
		}
		_focusNext = Workspace.SelectedRow;
	}
}
