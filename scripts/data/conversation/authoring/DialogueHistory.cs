using System;
using System.Collections.Generic;

// One undoable change to one character: what its rows and layout held before and
// after.
public sealed class DialogueEdit
{
	public readonly string Name;
	public readonly DialogueFile File;
	// What was selected when it was made, or null.
	readonly DialogueRow _selected;
	readonly DialogueSnapshot _before;
	DialogueSnapshot _after;

	public DialogueEdit(string name, DialogueFile file, DialogueRow selected)
	{
		Name = name;
		File = file;
		_selected = selected;
		_before = new DialogueSnapshot(file);
	}

	// False when nothing changed.
	public bool CaptureAfter()
	{
		_after = new DialogueSnapshot(File);
		return !_after.HasSameValues(_before);
	}

	// Each returns the row to go back to: the one selected when the edit was made,
	// else the first that changed. Null when only the layout or an emptied file did.
	public DialogueRow Undo()
	{
		_before.Restore(File);
		return _selected?.Document != null ? _selected : _before.FirstDifference(_after);
	}

	public DialogueRow Redo()
	{
		_after.Restore(File);
		return _selected?.Document != null ? _selected : _after.FirstDifference(_before);
	}
}

// Undo and redo across every open character. Whatever is about to change a file
// says so first:
//
//     history.Begin("Rename branch", file, selectedRow);
//     DialogueRename.Branch(...);
//     history.Commit();                      // dropped if nothing changed
//
// An edit holds the whole file, which is a few dozen rows, so a new kind of
// change needs nothing here. DialogueWorkspace drives this; views go through it.
public sealed class DialogueHistory
{
	readonly int _depth;
	readonly List<DialogueEdit> _undo = new List<DialogueEdit>();
	readonly List<DialogueEdit> _redo = new List<DialogueEdit>();

	public DialogueHistory(int depth)
	{
		_depth = Math.Max(1, depth);
	}

	// The edit now open, or null.
	public DialogueEdit Current { get; private set; }

	// The edit each would move, or null.
	public DialogueEdit NextUndo => _undo.Count > 0 ? _undo[^1] : null;
	public DialogueEdit NextRedo => _redo.Count > 0 ? _redo[^1] : null;

	public void Begin(string name, DialogueFile file, DialogueRow selected)
	{
		Commit();
		Current = new DialogueEdit(name, file, selected);
	}

	public void Commit()
	{
		DialogueEdit edit = Current;
		Current = null;
		if (edit == null || !edit.CaptureAfter())
		{
			return;
		}
		_undo.Add(edit);
		_redo.Clear();
		if (_undo.Count > _depth)
		{
			_undo.RemoveAt(0);
		}
	}

	// The edit that moved, or null when there was none. `row` is the one to go
	// back to.
	public DialogueEdit Undo(out DialogueRow row)
	{
		Commit();
		DialogueEdit edit = Move(_undo, _redo);
		row = edit?.Undo();
		return edit;
	}

	public DialogueEdit Redo(out DialogueRow row)
	{
		Commit();
		DialogueEdit edit = Move(_redo, _undo);
		row = edit?.Redo();
		return edit;
	}

	// Drops every edit of a file that is gone.
	public void Forget(DialogueFile file)
	{
		if (Current?.File == file)
		{
			Current = null;
		}
		_undo.RemoveAll(e => e.File == file);
		_redo.RemoveAll(e => e.File == file);
	}

	static DialogueEdit Move(List<DialogueEdit> from, List<DialogueEdit> to)
	{
		if (from.Count == 0)
		{
			return null;
		}
		DialogueEdit edit = from[^1];
		from.RemoveAt(from.Count - 1);
		to.Add(edit);
		return edit;
	}
}

// Everything a file's undo has to put back. A row stays the same object through
// an undo, so whatever refers to one keeps working.
sealed class DialogueSnapshot
{
	readonly List<(DialogueRow Row, DialogueRow Values)> _rows = new List<(DialogueRow, DialogueRow)>();
	readonly DialogueExtraColumn[] _extraColumns;
	readonly DialogueLayout _layout;

	public DialogueSnapshot(DialogueFile file)
	{
		foreach (DialogueRow row in file.Document.Rows)
		{
			_rows.Add((row, row.Copy()));
		}
		_extraColumns = file.Document.ExtraColumns.ToArray();
		_layout = file.Layout.Copy();
	}

	public void Restore(DialogueFile file)
	{
		foreach ((DialogueRow row, DialogueRow values) in _rows)
		{
			row.CopyFrom(values);
		}
		file.Document.SetRows(_rows.ConvertAll(r => r.Row));
		file.Document.ExtraColumns.Clear();
		file.Document.ExtraColumns.AddRange(_extraColumns);
		file.Layout.CopyFrom(_layout);
	}

	public bool HasSameValues(DialogueSnapshot other)
	{
		return _rows.Count == other._rows.Count
			&& DifferenceAt(other) == _rows.Count
			&& _extraColumns.AsSpan().SequenceEqual(other._extraColumns)
			&& _layout.Write() == other._layout.Write();
	}

	// Of this snapshot's rows. Where one is missing here, the row now in its place.
	public DialogueRow FirstDifference(DialogueSnapshot other)
	{
		int at = DifferenceAt(other);
		if (at == _rows.Count && _rows.Count == other._rows.Count)
		{
			return null;
		}
		return _rows.Count > 0 ? _rows[Math.Min(at, _rows.Count - 1)].Row : null;
	}

	int DifferenceAt(DialogueSnapshot other)
	{
		int at = 0;
		while (at < _rows.Count && at < other._rows.Count && _rows[at].Row == other._rows[at].Row && _rows[at].Values.HasSameValues(other._rows[at].Values))
		{
			at++;
		}
		return at;
	}
}
