using System.Collections.Generic;
using Godot;

// What is wrong with the dialogue, as of the last edit. Clicking a problem selects
// its row.
[GlobalClass]
public partial class DialogueProblemsPanel : Control, IDialogueView
{
	enum Scope
	{
		Character,
		World,
		Everything,
	}

	const int WhereColumn = 0;
	const int MessageColumn = 1;

	[Export] public Label heading;
	// In the order of Scope.
	[Export] public OptionButton scopePicker;
	[Export] public Tree tree;
	// Pixels; 0 takes the room the others leave.
	[Export] public int[] columnWidths = { 320, 0 };

	readonly List<DialogueProblem> _shown = new List<DialogueProblem>();
	DialogueEditor _editor;

	public void Open(DialogueEditor editor)
	{
		_editor = editor;
		DialogueWidgets.SetColumns(tree, columnWidths, "Where", "Problem");
		scopePicker.ItemSelected += _ => Repaint();
		tree.ItemMouseSelected += (_, _) => Go();
		tree.ItemActivated += Go;
	}

	public void Repaint()
	{
		_shown.Clear();
		foreach (bool isError in new[] { true, false })
		{
			foreach (DialogueProblem problem in _editor.Workspace.Problems.All)
			{
				if (problem.IsError == isError && IsInScope(problem))
				{
					_shown.Add(problem);
				}
			}
		}
		int errors = _shown.FindAll(p => p.IsError).Count;
		heading.Text = $"Errors: {errors}   Warnings: {_shown.Count - errors}";
		heading.SelfModulate = errors > 0 ? _editor.settings.errorColor : Colors.White;
		DialogueWidgets.Resize(tree, _shown.Count);
		TreeItem item = tree.GetRoot().GetFirstChild();
		foreach (DialogueProblem problem in _shown)
		{
			item.SetText(WhereColumn, problem.Where);
			item.SetText(MessageColumn, problem.Message);
			item.SetTooltipText(MessageColumn, problem.Message);
			item.SetCustomColor(WhereColumn, _editor.settings.ColorOf(problem));
			item = item.GetNext();
		}
	}

	// One outside every dialogue file is everyone's.
	bool IsInScope(DialogueProblem problem)
	{
		DialogueFile file = FileOf(problem);
		DialogueFile selected = _editor.Workspace.SelectedFile;
		return file == null || (Scope)scopePicker.Selected switch
		{
			Scope.Character => file == selected,
			Scope.World => file.World == selected?.World,
			_ => true,
		};
	}

	DialogueFile FileOf(DialogueProblem problem)
	{
		return problem.File == null ? null : _editor.Workspace.FindFile(problem.File);
	}

	void Go()
	{
		int index = tree.GetSelected()?.GetIndex() ?? _shown.Count;
		if (index < _shown.Count && FileOf(_shown[index]) is { } file)
		{
			_editor.Workspace.Select(file, _shown[index].Row);
		}
	}
}
