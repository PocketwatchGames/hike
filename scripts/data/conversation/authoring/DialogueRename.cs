using System;

// Changes to a branch's or group's name. Everything that points at it in its own
// file follows: the gotos, a group's other choices, and its place in the graph.
//
// A world script names branches in C#, which nothing here can change, so such a
// branch keeps its name. `scriptUse` says which script constant names a branch,
// or null.
public static class DialogueRename
{
	// Why `from` cannot become `to`, or null.
	public static string WhyNotBranch(DialogueDocument document, string from, string to, Func<string, string> scriptUse)
	{
		to = DialogueText.Clean(to);
		return WhyNotName(to)
			?? (FirstOf(document, to, IsBranchRow) != null ? $"There is already a branch called '{to}'." : null)
			?? WhyKeep(from, scriptUse);
	}

	public static string WhyNotGroup(DialogueDocument document, string to)
	{
		to = DialogueText.Clean(to);
		return WhyNotName(to)
			?? (FirstOf(document, to, r => r.IsPlayer) != null ? $"There is already a group called '{to}'." : null);
	}

	// Why branch `name` must stay, or null.
	public static string WhyKeep(string name, Func<string, string> scriptUse)
	{
		string constant = scriptUse?.Invoke(name);
		return constant != null ? $"'{name}' is named by the script constant {constant}. Change the script first." : null;
	}

	static string WhyNotName(string name)
	{
		if (name.Length == 0)
		{
			return "Type a name.";
		}
		return IsReserved(name)
			? $"'{name}' has a meaning of its own: '{DialogueBuilder.EntryKey}' is an opening and '{ShopMoment.KeyPrefix}' a shop line."
			: null;
	}

	public static bool IsReserved(string name)
	{
		return name.Equals(DialogueBuilder.EntryKey, StringComparison.OrdinalIgnoreCase)
			|| name.StartsWith(ShopMoment.KeyPrefix, StringComparison.OrdinalIgnoreCase);
	}

	// Whether this row is the one that declares its branch. A second row with the
	// same key is a mistake, and nothing points at it.
	public static bool DeclaresBranch(DialogueRow row)
	{
		return IsBranchRow(row) && FirstOf(row.Document, row.Key, IsBranchRow) == row;
	}

	public static void Branch(DialogueDocument document, DialogueLayout layout, string from, string to)
	{
		to = DialogueText.Clean(to);
		FirstOf(document, from, IsBranchRow).Key = to;
		foreach (DialogueRow row in document.Rows)
		{
			if ((row.IsPlayer || row.IsEntry) && row.Goto == from)
			{
				row.Goto = to;
			}
		}
		layout.Rename(DialogueLayout.Branch(from), DialogueLayout.Branch(to));
	}

	public static void Group(DialogueDocument document, DialogueLayout layout, string from, string to)
	{
		to = DialogueText.Clean(to);
		foreach (DialogueRow row in document.Rows)
		{
			if (row.IsPlayer)
			{
				if (row.Key == from)
				{
					row.Key = to;
				}
			}
			else if (!row.IsEntry && !row.IsShopLine && row.Goto == from)
			{
				row.Goto = to;
			}
		}
		layout.Rename(DialogueLayout.Group(from), DialogueLayout.Group(to));
	}

	static bool IsBranchRow(DialogueRow row)
	{
		return !row.IsPlayer && !row.IsEntry && !row.IsShopLine && row.Key.Length > 0;
	}

	static DialogueRow FirstOf(DialogueDocument document, string key, Predicate<DialogueRow> kind)
	{
		foreach (DialogueRow row in document.Rows)
		{
			if (kind(row) && row.Key == key)
			{
				return row;
			}
		}
		return null;
	}
}
