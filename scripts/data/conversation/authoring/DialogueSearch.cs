using System;
using System.Collections.Generic;

// One place a search found: a cell of a row, and where in it the match starts.
public sealed class DialogueSearchHit
{
	public DialogueRow Row;
	public EDialogueColumn Column;
	public int At;

	public string Cell => Row[Column];
}

// Finds a word or phrase in dialogue files: the text the player reads, the
// writer's notes, branch and group names, and the commands in the condition and
// action cells. Case is ignored; markup is searched as written.
public static class DialogueSearch
{
	// In the order a row's hits are listed.
	public static readonly EDialogueColumn[] Columns =
	{
		EDialogueColumn.Text, EDialogueColumn.Name, EDialogueColumn.Description, EDialogueColumn.Notes,
		EDialogueColumn.Key, EDialogueColumn.Goto,
		EDialogueColumn.Condition, EDialogueColumn.OnStart, EDialogueColumn.OnComplete,
	};

	// One hit per cell that holds `query`, in document then row order. Nothing for a
	// blank query.
	public static List<DialogueSearchHit> Find(IEnumerable<DialogueDocument> documents, string query)
	{
		var hits = new List<DialogueSearchHit>();
		query = query?.Trim() ?? "";
		if (query.Length == 0)
		{
			return hits;
		}
		foreach (DialogueDocument document in documents)
		{
			foreach (DialogueRow row in document.Rows)
			{
				foreach (EDialogueColumn column in Columns)
				{
					int at = row[column].IndexOf(query, StringComparison.OrdinalIgnoreCase);
					if (at >= 0)
					{
						hits.Add(new DialogueSearchHit { Row = row, Column = column, At = at });
					}
				}
			}
		}
		return hits;
	}

	// The cell from at most `before` characters ahead of the match, from the start
	// of a word when one begins in that stretch.
	public static string Excerpt(DialogueSearchHit hit, int before, string cut = "...")
	{
		string cell = hit.Cell;
		if (hit.At <= before)
		{
			return cell;
		}
		int from = hit.At - before;
		int space = cell.IndexOf(' ', from, hit.At - from);
		if (space >= 0)
		{
			from = space + 1;
		}
		return cut + cell.Substring(from);
	}
}
