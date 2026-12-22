using System.Collections.Generic;
using Godot;

// Searches text, notes, branch names and commands across the selected character's
// world or every world (DialogueSearch). Clicking a result selects its row, which
// every view follows. Kept up to date as rows change.
[GlobalClass]
public partial class DialogueSearchPanel : Control, IDialogueView
{
	enum Scope
	{
		World,
		Everything,
	}

	const int WhereColumn = 0;
	const int ColumnColumn = 1;
	const int CellColumn = 2;

	[Export] public LineEdit query;
	// In the order of Scope.
	[Export] public OptionButton scopePicker;
	[Export] public Label count;
	[Export] public Tree tree;
	// Pixels; 0 takes the room the others leave.
	[Export] public int[] columnWidths = { 260, 120, 0 };
	// Characters of a cell shown ahead of its match.
	[Export] public int excerptBefore = 40;
	[Export] public int maxShown = 500;
	// {0} is how many were found, {1} how many are listed.
	[Export] public string tooManyFormat = "{1}/{0}";
	// {0} world, {1} file and line, {2} column.
	[Export] public string whereHint = "{0}/{1}, {2}";

	readonly List<DialogueSearchHit> _shown = new List<DialogueSearchHit>();
	DialogueEditor _editor;

	DialogueWorkspace Workspace => _editor.Workspace;

	public void Open(DialogueEditor editor)
	{
		_editor = editor;
		DialogueWidgets.SetColumns(tree, columnWidths, "Where", "Column", "Found");
		query.TextChanged += _ => Repaint();
		scopePicker.ItemSelected += _ => Repaint();
		tree.ItemMouseSelected += (_, _) => Go();
		tree.ItemActivated += Go;
		query.TextSubmitted += _ => GoTo(0);
		VisibilityChanged += Repaint;
	}

	// Ctrl+Shift+F: the query takes the caret, with what it holds selected.
	// Deferred: the tab it is on may only just have been shown.
	public void Begin()
	{
		Callable.From(() =>
		{
			query.GrabFocus();
			query.Edit();
			query.SelectAll();
		}).CallDeferred();
	}

	public void Repaint()
	{
		if (!IsVisibleInTree())
		{
			return;
		}
		string world = (Scope)scopePicker.Selected == Scope.World ? Workspace.SelectedFile?.World : null;
		List<DialogueSearchHit> hits = (Scope)scopePicker.Selected == Scope.World && world == null ? new List<DialogueSearchHit>() : Workspace.Search(query.Text, world);
		_shown.Clear();
		_shown.AddRange(hits.Count > maxShown ? hits.GetRange(0, maxShown) : hits);
		count.Text = query.Text.Trim().Length == 0 ? "" : hits.Count > maxShown ? string.Format(tooManyFormat, hits.Count, maxShown) : hits.Count.ToString();
		DialogueWidgets.Resize(tree, _shown.Count);
		TreeItem item = tree.GetRoot().GetFirstChild();
		foreach (DialogueSearchHit hit in _shown)
		{
			DialogueFile file = Workspace.FindFile(hit.Row.File);
			string column = DialogueColumns.Names[(int)hit.Column];
			item.SetText(WhereColumn, $"{file.Character}:{hit.Row.Line}");
			item.SetTooltipText(WhereColumn, string.Format(whereHint, file.World, hit.Row.Where, column));
			item.SetText(ColumnColumn, column);
			item.SetCustomColor(ColumnColumn, _editor.settings.quietColor);
			item.SetText(CellColumn, DialogueSearch.Excerpt(hit, excerptBefore));
			item.SetTooltipText(CellColumn, hit.Cell);
			bool selected = hit.Row == Workspace.SelectedRow;
			item.SetCustomColor(WhereColumn, selected ? _editor.settings.selectedColor : Colors.White);
			item = item.GetNext();
		}
	}

	void Go()
	{
		GoTo(tree.GetSelected()?.GetIndex() ?? _shown.Count);
	}

	// Selects the row of the index'th result; the views each bring it into sight.
	public void GoTo(int index)
	{
		if (index < _shown.Count && Workspace.FindFile(_shown[index].Row.File) is { } file)
		{
			Workspace.Select(file, _shown[index].Row);
		}
	}

	public IReadOnlyList<DialogueSearchHit> Shown => _shown;
}
