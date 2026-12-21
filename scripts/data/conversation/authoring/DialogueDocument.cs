using System;
using System.Collections.Generic;
using System.IO;

// The columns of a dialogue file, in the order they are written. `text` is last
// so a row rarely ends in a tab.
public enum EDialogueColumn
{
	Id,
	Name,
	Description,
	Options,
	Player,
	Key,
	Goto,
	Language,
	Condition,
	OnStart,
	OnComplete,
	Notes,
	Text,
}

public static class DialogueColumns
{
	// The header of each column, by EDialogueColumn.
	public static readonly IReadOnlyList<string> Names = new[]
	{
		"id", "name", "description", "options", "player", "conversation key", "goto", "language", "condition", "on start", "on complete", "notes", "text",
	};

	public static bool TryParse(string header, out EDialogueColumn column)
	{
		for (int i = 0; i < Names.Count; i++)
		{
			if (Names[i].Equals(header, StringComparison.OrdinalIgnoreCase))
			{
				column = (EDialogueColumn)i;
				return true;
			}
		}
		column = default;
		return false;
	}
}

// A column nothing here knows, kept so that saving never drops someone's data.
public sealed class DialogueExtraColumn
{
	public string Name;
	// The known column it follows; null for one ahead of them all.
	public EDialogueColumn? After;
}

// One character's authored dialogue: the rows of
// worlds/<world>/conversations/<character>.tsv, in the writer's order. The build
// reads it and compiles it; the in-game tool holds one, edits it and saves it
// with DialogueWriter.
public sealed class DialogueDocument
{
	// Full path.
	public readonly string File;
	public readonly string World;
	public readonly string Character;
	// In file order.
	public readonly List<DialogueExtraColumn> ExtraColumns = new List<DialogueExtraColumn>();
	// The file as last read or saved; null until a new document is first saved.
	public DialogueTsv Source;

	readonly List<DialogueRow> _rows = new List<DialogueRow>();

	public DialogueDocument(string file, string world, string character)
	{
		File = file;
		World = world;
		Character = character;
	}

	// Blank rows included. A row is the same object for as long as it is in the
	// document, wherever it moves and whatever is written in it.
	public IReadOnlyList<DialogueRow> Rows => _rows;

	public void Add(DialogueRow row)
	{
		Insert(_rows.Count, row);
	}

	public void Insert(int index, DialogueRow row)
	{
		if (row.Document != null)
		{
			throw new ArgumentException("the row is already in a document", nameof(row));
		}
		_rows.Insert(index, row);
		row.Document = this;
		NumberLines();
	}

	public void Remove(DialogueRow row)
	{
		if (!_rows.Remove(row))
		{
			throw new ArgumentException("the row is not in this document", nameof(row));
		}
		row.Document = null;
		NumberLines();
	}

	// `index` is where the row ends up.
	public void Move(DialogueRow row, int index)
	{
		Remove(row);
		Insert(index, row);
	}

	// Replaces every row. A row in both lists stays the same object.
	public void SetRows(IEnumerable<DialogueRow> rows)
	{
		foreach (DialogueRow row in _rows)
		{
			row.Document = null;
		}
		_rows.Clear();
		foreach (DialogueRow row in rows)
		{
			_rows.Add(row);
			row.Document = this;
		}
		NumberLines();
	}

	// Where each row lands when the document is written: one line each, under the
	// header.
	public void NumberLines()
	{
		for (int i = 0; i < _rows.Count; i++)
		{
			_rows[i].Line = i + 2;
		}
	}
}

// One row. Every value is cleaned (DialogueText) as it is set, so what is in
// memory is always exactly what a save and a read would give back.
public sealed class DialogueRow
{
	readonly string[] _cells = new string[DialogueColumns.Names.Count];
	// By DialogueDocument.ExtraColumns; shorter when the last ones are blank.
	readonly List<string> _extras = new List<string>();

	public DialogueRow()
	{
		Array.Fill(_cells, "");
	}

	// Set by the document that holds the row.
	public DialogueDocument Document { get; internal set; }
	// 1-based line in the file.
	public int Line { get; internal set; }

	public string this[EDialogueColumn column]
	{
		get => _cells[(int)column];
		set => _cells[(int)column] = DialogueText.Clean(value);
	}

	public string Id { get => this[EDialogueColumn.Id]; set => this[EDialogueColumn.Id] = value; }
	public string Name { get => this[EDialogueColumn.Name]; set => this[EDialogueColumn.Name] = value; }
	public string Description { get => this[EDialogueColumn.Description]; set => this[EDialogueColumn.Description] = value; }
	public string Options { get => this[EDialogueColumn.Options]; set => this[EDialogueColumn.Options] = value; }
	public string Player { get => this[EDialogueColumn.Player]; set => this[EDialogueColumn.Player] = value; }
	public string Key { get => this[EDialogueColumn.Key]; set => this[EDialogueColumn.Key] = value; }
	public string Goto { get => this[EDialogueColumn.Goto]; set => this[EDialogueColumn.Goto] = value; }
	public string Language { get => this[EDialogueColumn.Language]; set => this[EDialogueColumn.Language] = value; }
	public string Condition { get => this[EDialogueColumn.Condition]; set => this[EDialogueColumn.Condition] = value; }
	public string OnStart { get => this[EDialogueColumn.OnStart]; set => this[EDialogueColumn.OnStart] = value; }
	public string OnComplete { get => this[EDialogueColumn.OnComplete]; set => this[EDialogueColumn.OnComplete] = value; }
	public string Notes { get => this[EDialogueColumn.Notes]; set => this[EDialogueColumn.Notes] = value; }
	public string Text { get => this[EDialogueColumn.Text]; set => this[EDialogueColumn.Text] = value; }

	// The value under DialogueDocument.ExtraColumns[index].
	public string Extra(int index)
	{
		return index < _extras.Count ? _extras[index] : "";
	}

	// Kept as written: only what the file format cannot hold is changed.
	public void SetExtra(int index, string value)
	{
		while (_extras.Count <= index)
		{
			_extras.Add("");
		}
		_extras[index] = DialogueText.SingleLine(value);
	}

	// Another row holding the same values, in no document.
	public DialogueRow Copy()
	{
		var copy = new DialogueRow();
		copy.CopyFrom(this);
		return copy;
	}

	public void CopyFrom(DialogueRow other)
	{
		Array.Copy(other._cells, _cells, _cells.Length);
		_extras.Clear();
		_extras.AddRange(other._extras);
	}

	public bool HasSameValues(DialogueRow other)
	{
		if (!_cells.AsSpan().SequenceEqual(other._cells))
		{
			return false;
		}
		for (int i = 0; i < Math.Max(_extras.Count, other._extras.Count); i++)
		{
			if (Extra(i) != other.Extra(i))
			{
				return false;
			}
		}
		return true;
	}

	public string File => Document.File;
	public string Where => $"{Path.GetFileName(File)}:{Line}";

	public bool IsPlayer => Player.Length > 0;
	// Declares a way into the conversation rather than a branch of its own.
	public bool IsEntry => !IsPlayer && Key.Equals(DialogueBuilder.EntryKey, StringComparison.OrdinalIgnoreCase);
	public bool IsShopLine => !IsPlayer && Key.StartsWith(ShopMoment.KeyPrefix, StringComparison.OrdinalIgnoreCase);

	public bool IsBlank => Array.TrueForAll(_cells, c => c.Length == 0) && _extras.TrueForAll(e => e.Length == 0);

	// False for a row that is blank, only a writer's note, or only the character's
	// own name and description.
	public bool HasDialogue => Options.Length > 0 || Player.Length > 0 || Key.Length > 0 || Goto.Length > 0 || Language.Length > 0
		|| Condition.Length > 0 || OnStart.Length > 0 || OnComplete.Length > 0 || Text.Length > 0;
}
