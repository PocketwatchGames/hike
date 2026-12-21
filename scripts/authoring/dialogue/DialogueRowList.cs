using System;
using System.Collections.Generic;
using Godot;

// The selected character's rows in file order, one line each, to select from.
// Delete deletes the selected one.
[GlobalClass]
public partial class DialogueRowList : Control, IDialogueView
{
	const int LineColumn = 0;
	const int KeyColumn = 1;
	const int GotoColumn = 2;
	const int TextColumn = 3;

	[Export] public Tree tree;
	// Pixels; 0 takes the room the others leave.
	[Export] public int[] columnWidths = { 60, 190, 140, 0 };
	[Export] public string playerMark = "> ";

	DialogueEditor _editor;

	public void Open(DialogueEditor editor)
	{
		_editor = editor;
		DialogueWidgets.SetColumns(tree, columnWidths, "Line", "Key", "Goto", "Text");
		tree.ItemSelected += OnItemSelected;
		tree.GuiInput += OnTreeInput;
	}

	void OnTreeInput(InputEvent input)
	{
		if (input is InputEventKey { Pressed: true, Keycode: Key.Delete } key && !key.IsCommandOrControlPressed() && !key.AltPressed)
		{
			_editor.DeleteRow(_editor.Workspace.SelectedRow);
			tree.AcceptEvent();
		}
	}

	public void Repaint()
	{
		IReadOnlyList<DialogueRow> rows = _editor.Workspace.SelectedFile?.Document?.Rows ?? Array.Empty<DialogueRow>();
		var worst = new Dictionary<DialogueRow, DialogueProblem>();
		foreach (DialogueProblem problem in _editor.Workspace.Problems.All)
		{
			if (problem.Row != null && (!worst.TryGetValue(problem.Row, out DialogueProblem other) || (problem.IsError && !other.IsError)))
			{
				worst[problem.Row] = problem;
			}
		}
		DialogueWidgets.Resize(tree, rows.Count);
		TreeItem item = tree.GetRoot().GetFirstChild();
		foreach (DialogueRow row in rows)
		{
			item.SetText(LineColumn, row.Line.ToString());
			item.SetText(KeyColumn, (row.IsPlayer ? playerMark : "") + row.Key);
			item.SetText(GotoColumn, row.Goto);
			item.SetText(TextColumn, row.Text);
			worst.TryGetValue(row, out DialogueProblem problem);
			item.SetCustomColor(LineColumn, problem != null ? _editor.settings.ColorOf(problem) : _editor.settings.quietColor);
			item.SetTooltipText(LineColumn, problem?.Message ?? "");
			if (row == _editor.Workspace.SelectedRow && !item.IsSelected(LineColumn))
			{
				item.Select(LineColumn);
				tree.ScrollToItem(item);
			}
			item = item.GetNext();
		}
	}

	void OnItemSelected()
	{
		DialogueFile file = _editor.Workspace.SelectedFile;
		int index = tree.GetSelected().GetIndex();
		if (index < file?.Document?.Rows.Count)
		{
			_editor.Workspace.Select(file, file.Document.Rows[index]);
		}
	}
}
