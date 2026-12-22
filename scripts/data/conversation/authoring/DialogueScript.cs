using System.Collections.Generic;

public enum EScriptItem
{
	// A heading over a part of the script that is not a branch: ESection says which.
	Section,
	// An `entry` row: a way into the conversation.
	Opening,
	// A branch's heading. Its row is the one that declares it.
	Branch,
	Paragraph,
	// A heading over a group's choices.
	Group,
	Choice,
	ShopLine,
	// A row the build cannot place: a choice with no group, a paragraph with no
	// branch above it.
	Stray,
}

public enum EScriptSection
{
	None,
	Openings,
	// Groups no branch leads to.
	UnreachedGroups,
	ShopLines,
	Strays,
}

public sealed class DialogueScriptItem
{
	public EScriptItem Kind;
	public EScriptSection Section;
	// The row it shows: for a heading, the row that declares its branch or the
	// group's first choice. Null for a section.
	public DialogueRow Row;
	// A branch's or group's name.
	public string Name = "";
	// Indent steps: a group's choices sit under the branch that leads to them.
	public int Depth;
}

// A character's rows as the script view reads them: branches in file order, each
// with its paragraphs, and a group's choices under the first branch that leads to
// it. Groups nothing leads to come after the branches, then shop lines, then rows
// that belong nowhere. A row with no dialogue (blank, or only a note) is an empty
// paragraph inside a branch's run, and left out anywhere else.
public static class DialogueScript
{
	sealed class Branch
	{
		public DialogueRow Start;
		public readonly List<DialogueRow> Rows = new List<DialogueRow>();
		public string Exit = "";
	}

	public static List<DialogueScriptItem> Of(DialogueDocument document)
	{
		var openings = new List<DialogueRow>();
		var branches = new List<Branch>();
		var starts = new Dictionary<DialogueRow, Branch>();
		// By name, in the order each is first written.
		var groups = new List<(string Name, List<DialogueRow> Choices)>();
		var shopLines = new List<DialogueRow>();
		var strays = new List<DialogueRow>();
		foreach (DialogueRow row in document.Rows)
		{
			if (!row.HasDialogue && DialogueFields.BranchStart(row) == null)
			{
				continue;
			}
			if (row.IsPlayer)
			{
				if (row.Key.Length == 0)
				{
					strays.Add(row);
					continue;
				}
				int at = groups.FindIndex(g => g.Name == row.Key);
				if (at < 0)
				{
					groups.Add((row.Key, new List<DialogueRow>()));
					at = groups.Count - 1;
				}
				groups[at].Choices.Add(row);
			}
			else if (row.IsEntry)
			{
				openings.Add(row);
			}
			else if (row.IsShopLine)
			{
				shopLines.Add(row);
			}
			else
			{
				DialogueRow start = DialogueFields.BranchStart(row);
				if (start == null)
				{
					strays.Add(row);
					continue;
				}
				if (!starts.TryGetValue(start, out Branch branch))
				{
					branch = new Branch { Start = start };
					starts.Add(start, branch);
					branches.Add(branch);
				}
				branch.Rows.Add(row);
				if (branch.Exit.Length == 0)
				{
					branch.Exit = row.Goto;
				}
			}
		}

		var items = new List<DialogueScriptItem>();
		if (openings.Count > 0)
		{
			items.Add(new DialogueScriptItem { Kind = EScriptItem.Section, Section = EScriptSection.Openings });
			openings.ForEach(row => items.Add(new DialogueScriptItem { Kind = EScriptItem.Opening, Row = row, Name = row.Goto }));
		}
		var placed = new HashSet<string>();
		void AddGroup(string name, List<DialogueRow> choices)
		{
			placed.Add(name);
			items.Add(new DialogueScriptItem { Kind = EScriptItem.Group, Row = choices[0], Name = name, Depth = 1 });
			choices.ForEach(row => items.Add(new DialogueScriptItem { Kind = EScriptItem.Choice, Row = row, Name = name, Depth = 1 }));
		}
		foreach (Branch branch in branches)
		{
			items.Add(new DialogueScriptItem { Kind = EScriptItem.Branch, Row = branch.Start, Name = branch.Start.Key });
			branch.Rows.ForEach(row => items.Add(new DialogueScriptItem { Kind = EScriptItem.Paragraph, Row = row, Name = branch.Start.Key }));
			int group = groups.FindIndex(g => g.Name == branch.Exit);
			if (group >= 0 && !placed.Contains(branch.Exit))
			{
				AddGroup(groups[group].Name, groups[group].Choices);
			}
		}
		bool unreached = false;
		foreach ((string name, List<DialogueRow> choices) in groups)
		{
			if (!placed.Contains(name))
			{
				if (!unreached)
				{
					items.Add(new DialogueScriptItem { Kind = EScriptItem.Section, Section = EScriptSection.UnreachedGroups });
					unreached = true;
				}
				AddGroup(name, choices);
			}
		}
		if (shopLines.Count > 0)
		{
			items.Add(new DialogueScriptItem { Kind = EScriptItem.Section, Section = EScriptSection.ShopLines });
			shopLines.ForEach(row => items.Add(new DialogueScriptItem { Kind = EScriptItem.ShopLine, Row = row, Name = row.Key }));
		}
		if (strays.Count > 0)
		{
			items.Add(new DialogueScriptItem { Kind = EScriptItem.Section, Section = EScriptSection.Strays });
			strays.ForEach(row => items.Add(new DialogueScriptItem { Kind = EScriptItem.Stray, Row = row, Name = row.Key }));
		}
		return items;
	}

	// The row whose start a choice's goto names, or null.
	public static DialogueRow Destination(DialogueRow choice)
	{
		if (choice.Goto.Length == 0)
		{
			return null;
		}
		foreach (DialogueRow row in choice.Document.Rows)
		{
			if (DialogueRename.DeclaresBranch(row) && row.Key == choice.Goto)
			{
				return row;
			}
		}
		return null;
	}
}
