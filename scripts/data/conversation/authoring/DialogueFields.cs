using System;
using System.Collections.Generic;

// Where a value belongs, for a view that shows one row. A branch's goto, language,
// condition and options may sit on any of its rows, and a character's name and
// description on any row of the file, so the cell to edit is often not the
// selected row's own.
public static class DialogueFields
{
	// The first row of the NPC branch `row` is part of; null for a choice, an entry,
	// a shop line, and a row with no branch above it. A row with no dialogue inside
	// a branch's run is part of it: an empty paragraph, which text would make one.
	public static DialogueRow BranchStart(DialogueRow row)
	{
		DialogueRow start = null;
		foreach (DialogueRow each in row.Document.Rows)
		{
			if (each.HasDialogue)
			{
				if (each.IsPlayer || each.IsEntry || each.IsShopLine)
				{
					start = null;
				}
				else if (each.Key.Length > 0)
				{
					start = each;
				}
			}
			if (each == row)
			{
				return start;
			}
		}
		return null;
	}

	// The row whose cell holds `column` for `row`: its own when it has a value, else
	// the one that does, else where a new value is best put.
	public static DialogueRow Home(DialogueRow row, EDialogueColumn column)
	{
		if (row[column].Length > 0)
		{
			return row;
		}
		switch (column)
		{
			case EDialogueColumn.Name or EDialogueColumn.Description:
			{
				foreach (DialogueRow each in row.Document.Rows)
				{
					if (each[column].Length > 0)
					{
						return each;
					}
				}
				return row.Document.Rows[0];
			}
			case EDialogueColumn.Goto or EDialogueColumn.Language or EDialogueColumn.Condition or EDialogueColumn.Options:
			{
				DialogueRow start = BranchStart(row);
				if (start == null)
				{
					return row;
				}
				foreach (DialogueRow each in row.Document.Rows)
				{
					if (each[column].Length > 0 && BranchStart(each) == start)
					{
						return each;
					}
				}
				return start;
			}
			default:
				return row;
		}
	}

	// Whether the build reads this column on this kind of row. One it doesn't is
	// ignored or an error.
	public static bool IsUsed(DialogueRow row, EDialogueColumn column)
	{
		switch (column)
		{
			case EDialogueColumn.Options:
				return !row.IsPlayer && !row.IsEntry && !row.IsShopLine;
			case EDialogueColumn.Goto or EDialogueColumn.Condition or EDialogueColumn.OnStart:
				return !row.IsShopLine;
			case EDialogueColumn.Language or EDialogueColumn.OnComplete:
				return !row.IsShopLine && !row.IsEntry;
			case EDialogueColumn.Text:
				return !row.IsEntry;
			default:
				return true;
		}
	}

	// What a row is, for a heading: "Choice in 'ask'".
	public static string Describe(DialogueRow row)
	{
		if (!row.HasDialogue && BranchStart(row) == null)
		{
			return "No dialogue";
		}
		if (row.IsPlayer)
		{
			return row.Key.Length > 0 ? $"Choice in '{row.Key}'" : "Choice in no group";
		}
		if (row.IsEntry)
		{
			return "Opening";
		}
		if (row.IsShopLine)
		{
			return $"Shop line '{row.Key.Substring(ShopMoment.KeyPrefix.Length)}'";
		}
		DialogueRow start = BranchStart(row);
		if (start == null)
		{
			return "Paragraph of no branch";
		}
		int paragraph = 0;
		foreach (DialogueRow each in row.Document.Rows)
		{
			if (BranchStart(each) == start)
			{
				paragraph++;
			}
			if (each == row)
			{
				break;
			}
		}
		return $"Paragraph {paragraph} of '{start.Key}'";
	}

	// What this row's goto can name: a branch leads to a group of choices, and
	// anything else to a branch.
	public static List<DialogueName> Destinations(DialogueRow row)
	{
		return row.IsPlayer || row.IsEntry ? Branches(row.Document) : Groups(row.Document);
	}

	// Each name once, in file order, with the first thing said there.
	public static List<DialogueName> Branches(DialogueDocument document)
	{
		return Names(document, row => BranchStart(row) == row);
	}

	public static List<DialogueName> Groups(DialogueDocument document)
	{
		return Names(document, row => row.IsPlayer && row.Key.Length > 0);
	}

	static List<DialogueName> Names(DialogueDocument document, Predicate<DialogueRow> declares)
	{
		var names = new List<DialogueName>();
		foreach (DialogueRow row in document.Rows)
		{
			if (declares(row) && !names.Exists(n => n.Text == row.Key))
			{
				names.Add(new DialogueName(row.Key, row.Text));
			}
		}
		return names;
	}

	public static bool HasOption(string options, string option)
	{
		return ActionCommand.SplitCell(options).Exists(o => Is(o, option));
	}

	public static string WithOption(string options, string option, bool on)
	{
		List<string> all = ActionCommand.SplitCell(options);
		all.RemoveAll(o => Is(o, option));
		if (on)
		{
			all.Add(option);
		}
		return ActionCommand.JoinCell(all);
	}

	static bool Is(string option, string other)
	{
		return option.Equals(other, StringComparison.OrdinalIgnoreCase);
	}
}
