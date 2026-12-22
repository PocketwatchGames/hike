using System;
using System.Collections.Generic;

// Adding, splitting and deleting rows, so that what a row carried for its branch
// or its character is never lost with it. Each pair is a question (why not, or
// null) and the change itself, which assumes the question said yes.
public static class DialogueStructure
{
	// The columns that describe a whole branch and may sit on any of its rows.
	static readonly EDialogueColumn[] BranchColumns =
	{
		EDialogueColumn.Goto, EDialogueColumn.Language, EDialogueColumn.Condition, EDialogueColumn.Options,
	};

	// The columns that describe the character and may sit on any row.
	static readonly EDialogueColumn[] CharacterColumns = { EDialogueColumn.Name, EDialogueColumn.Description };

	public static bool IsParagraph(DialogueRow row)
	{
		return !row.IsPlayer && DialogueFields.BranchStart(row) != null;
	}

	// ---- Splitting ---------------------------------------------------------------

	// `at` is a place in the row's text.
	public static string WhyNotSplit(DialogueRow row, int at)
	{
		if (!IsParagraph(row))
		{
			return "Only a paragraph can be split. Add another choice after this one instead.";
		}
		if (Before(row, at).Length == 0 || After(row, at).Length == 0)
		{
			return "Put the cursor inside the text, where the second paragraph should start.";
		}
		return null;
	}

	// The text from `at` on becomes a new paragraph after this one, which the
	// player reaches by advancing, so it takes this one's `on complete` with it.
	// This row keeps its id, and the new one gets its own when the edit is
	// committed. Returns the new row.
	public static DialogueRow Split(DialogueRow row, int at)
	{
		var second = new DialogueRow { Text = After(row, at), OnComplete = row.OnComplete };
		row.Text = Before(row, at);
		row.OnComplete = "";
		row.Document.Insert(IndexOf(row) + 1, second);
		return second;
	}

	static string Before(DialogueRow row, int at)
	{
		return DialogueText.Clean(row.Text.Substring(0, Math.Clamp(at, 0, row.Text.Length)));
	}

	static string After(DialogueRow row, int at)
	{
		return DialogueText.Clean(row.Text.Substring(Math.Clamp(at, 0, row.Text.Length)));
	}

	// ---- Adding ------------------------------------------------------------------

	public static string WhyNotAddAfter(DialogueRow row)
	{
		return IsParagraph(row) || (row.IsPlayer && row.Key.Length > 0) ? null : "A line can be added after a paragraph or a choice.";
	}

	// An empty paragraph of the same branch, or an empty choice in the same group
	// that ends the conversation. Returns the new row.
	public static DialogueRow AddAfter(DialogueRow row)
	{
		var added = row.IsPlayer ? new DialogueRow { Player = row.Player, Key = row.Key } : new DialogueRow();
		row.Document.Insert(IndexOf(row) + 1, added);
		return added;
	}

	// ---- Deleting ----------------------------------------------------------------

	// What goes when `row` does: a branch with no other row, or a group with no
	// other choice. Null for each that stays.
	public static (string Branch, string Group) Removes(DialogueRow row)
	{
		string branch = null;
		if (DialogueRename.DeclaresBranch(row) && Heir(row) == null)
		{
			branch = row.Key;
		}
		string group = null;
		if (row.IsPlayer && row.Key.Length > 0 && !Exists(row.Document, r => r != row && r.IsPlayer && r.Key == row.Key))
		{
			group = row.Key;
		}
		return (branch, group);
	}

	// `scriptUse` names the script constant that names a branch, or null.
	public static string WhyNotDelete(DialogueRow row, Func<string, string> scriptUse)
	{
		if (row.Document.Rows.Count == 1)
		{
			return "This is the character's only row. Delete the character instead.";
		}
		(string branch, string group) = Removes(row);
		if (branch != null)
		{
			string why = DialogueRename.WhyKeep(branch, scriptUse);
			if (why != null)
			{
				return why;
			}
			List<DialogueRow> leading = FindAll(row.Document, r => r != row && (r.IsPlayer || r.IsEntry) && r.Goto == branch);
			if (leading.Count > 0)
			{
				return $"This is all of branch '{branch}', and {Lines(leading)} {(leading.Count == 1 ? "goes" : "go")} to it. Point {(leading.Count == 1 ? "it" : "them")} somewhere else first.";
			}
		}
		if (group != null)
		{
			List<DialogueRow> leading = FindAll(row.Document, r => r != row && !r.IsPlayer && !r.IsEntry && !r.IsShopLine && r.Goto == group);
			if (leading.Count > 0)
			{
				return $"This is the last choice in '{group}', and {Lines(leading)} {(leading.Count == 1 ? "goes" : "go")} to it. Point {(leading.Count == 1 ? "it" : "them")} somewhere else first.";
			}
		}
		return null;
	}

	// Removes the row. When it declares a branch that has more rows, the next one
	// takes the branch's name. Whatever it held for its branch (goto, language,
	// condition, options) or for the character (name, description) moves to a row
	// that stays, unless that row already holds its own. A branch or group that is
	// gone leaves the graph's layout too. Returns the row now in its place.
	public static DialogueRow Delete(DialogueRow row, DialogueLayout layout)
	{
		DialogueDocument document = row.Document;
		(string branch, string group) = Removes(row);
		DialogueRow start = row.IsPlayer ? null : DialogueFields.BranchStart(row);
		DialogueRow heir = start == row ? Heir(row) : null;
		if (heir != null)
		{
			heir.Key = row.Key;
		}
		DialogueRow branchHome = heir ?? (start != row ? start : null);
		if (branchHome != null)
		{
			Hand(row, branchHome, BranchColumns);
		}
		int index = IndexOf(row);
		document.Remove(row);
		DialogueRow next = document.Rows[Math.Min(index, document.Rows.Count - 1)];
		DialogueRow characterHome = FindAll(document, r => r.HasDialogue).Find(r => r.Line >= next.Line) ?? next;
		Hand(row, characterHome, CharacterColumns);
		if (branch != null)
		{
			layout.Remove(DialogueLayout.Branch(branch));
		}
		if (group != null)
		{
			layout.Remove(DialogueLayout.Group(group));
		}
		return next;
	}

	// The row that takes over a branch whose declaring row goes: its next one, an
	// empty paragraph included.
	static DialogueRow Heir(DialogueRow start)
	{
		foreach (DialogueRow row in start.Document.Rows)
		{
			if (row != start && DialogueFields.BranchStart(row) == start)
			{
				return row;
			}
		}
		return null;
	}

	// `move` empties what was handed on: the row stays, and a branch field held
	// twice is an error.
	static void Hand(DialogueRow from, DialogueRow to, EDialogueColumn[] columns, bool move = false)
	{
		foreach (EDialogueColumn column in columns)
		{
			if (from[column].Length > 0 && to[column].Length == 0)
			{
				to[column] = from[column];
				if (move)
				{
					from[column] = "";
				}
			}
		}
	}

	// ---- Moving ------------------------------------------------------------------

	// What a row can be moved among, in order: the rows of its branch (empty
	// paragraphs included), or the choices of its group. Empty for anything else.
	public static List<DialogueRow> Siblings(DialogueRow row)
	{
		if (row.IsPlayer)
		{
			return row.Key.Length > 0 ? FindAll(row.Document, r => r.IsPlayer && r.Key == row.Key) : new List<DialogueRow>();
		}
		DialogueRow start = DialogueFields.BranchStart(row);
		return start != null ? FindAll(row.Document, r => DialogueFields.BranchStart(r) == start) : new List<DialogueRow>();
	}

	// `to` is the row's place among its siblings once moved.
	public static string WhyNotMove(DialogueRow row, int to)
	{
		List<DialogueRow> siblings = Siblings(row);
		if (siblings.Count < 2)
		{
			return "Only a paragraph among others in its branch, or a choice among others in its group, can be moved.";
		}
		return to < 0 || to >= siblings.Count ? "It is already at that end." : null;
	}

	// The siblings swap places in the file and nothing else moves, so a group whose
	// choices are spread through the file keeps them where they are. A branch's name
	// is written on its first row, so it goes to whichever row is first now, with
	// the branch fields (goto, language, condition, options) the old first row held.
	// A row's own cells, its id and its actions included, go with it.
	public static void Move(DialogueRow row, int to)
	{
		DialogueDocument document = row.Document;
		List<DialogueRow> siblings = Siblings(row);
		DialogueRow first = siblings[0];
		var places = siblings.ConvertAll(IndexOf);
		siblings.Remove(row);
		siblings.Insert(to, row);
		var rows = new List<DialogueRow>(document.Rows);
		for (int i = 0; i < places.Count; i++)
		{
			rows[places[i]] = siblings[i];
		}
		document.SetRows(rows);
		if (!row.IsPlayer && siblings[0] != first)
		{
			DialogueRow now = siblings[0];
			now.Key = first.Key;
			first.Key = "";
			Hand(first, now, BranchColumns, move: true);
		}
	}

	// ---- Linking -----------------------------------------------------------------

	// What a row's goto can name, and so what a link from it may be drawn to: a
	// branch from a choice or an opening, a group from a paragraph (which writes the
	// goto of its whole branch). Empty `to` ends the conversation there.
	public static string WhyNotLink(DialogueRow row, string to)
	{
		if (row.IsShopLine)
		{
			return "A shop line leads nowhere.";
		}
		if (to.Length == 0)
		{
			return null;
		}
		if (row.IsPlayer || row.IsEntry)
		{
			DialogueRow branch = FindAll(row.Document, r => DialogueRename.DeclaresBranch(r) && r.Key == to).Find(_ => true);
			if (branch == null)
			{
				return $"There is no branch called '{to}'.";
			}
			bool hasEntries = Exists(row.Document, r => r.IsEntry);
			if (row.IsPlayer && !hasEntries && DialogueFields.Home(branch, EDialogueColumn.Condition).Condition.Length > 0)
			{
				return $"'{to}' has a condition, which only gates opening the conversation on it, so a choice going there would walk past it. Put the condition on the choice instead.";
			}
			return null;
		}
		if (DialogueFields.BranchStart(row) == null)
		{
			return "Only a branch, a choice or an opening leads somewhere.";
		}
		return DialogueFields.Groups(row.Document).Exists(g => g.Text == to) ? null : $"There is no group called '{to}'.";
	}

	public static void Link(DialogueRow row, string to)
	{
		GotoHome(row).Goto = to;
	}

	// The row whose goto says where `row` leads: its own, or for a paragraph the one
	// that holds its branch's.
	public static DialogueRow GotoHome(DialogueRow row)
	{
		return row.IsPlayer || row.IsEntry ? row : DialogueFields.Home(row, EDialogueColumn.Goto);
	}

	// ---- New branches and groups -----------------------------------------------------

	// A new branch of one empty paragraph, or a new group of one empty choice that
	// ends the conversation, at the end of the file. Returns its row.
	public static DialogueRow AddNode(DialogueDocument document, EDialogueNode kind, string name)
	{
		var row = kind == EDialogueNode.Group ? new DialogueRow { Player = "x", Key = name } : new DialogueRow { Key = name };
		document.Add(row);
		return row;
	}

	// ---- Rows --------------------------------------------------------------------

	static int IndexOf(DialogueRow row)
	{
		return row.Line - 2;
	}

	static bool Exists(DialogueDocument document, Predicate<DialogueRow> match)
	{
		return FindAll(document, match).Count > 0;
	}

	static List<DialogueRow> FindAll(DialogueDocument document, Predicate<DialogueRow> match)
	{
		return new List<DialogueRow>(document.Rows).FindAll(match);
	}

	static string Lines(List<DialogueRow> rows)
	{
		return (rows.Count == 1 ? "line " : "lines ") + string.Join(", ", rows.ConvertAll(r => r.Line.ToString()));
	}
}
