using System.Collections.Generic;

// Every character of one world: the authored documents the rest of this folder
// turns into graphs and then into the compiled files.
public sealed class DialogueWorld
{
	public string Name;
	public List<DialogueDocument> Documents = new List<DialogueDocument>();
}

// One paragraph of an NPC turn and the actions that bracket it. Its loc key is
// its row's id.
public sealed class DialogueLine
{
	public List<DialogueCommand> StartActions;
	public List<DialogueCommand> CompleteActions;
	public DialogueRow Row;
}

// One NPC turn: its paragraphs, in order.
public sealed class DialogueBranch
{
	public string Name;
	public string Language;
	// The file Language names, once resolved.
	public DialogueResource LanguageFile;
	public List<DialogueLine> Lines = new List<DialogueLine>();
	public string ExitGroup = "";
	// Gates opening the conversation on this branch; null when unconditional.
	public DialogueCommand Condition;
	public bool IsPrimaryGroupEntry;
	// From the `options` cell: false when it says `undismissable`.
	public bool Dismissable = true;
	// From the `options` cell: a world script raises this branch, so nothing in the
	// dialogue has to reach it.
	public bool Scripted;
	// First row of the branch, and the rows that claimed its one-per-branch
	// fields - kept so a second claim can name where the first one was.
	public DialogueRow Row;
	public DialogueRow GotoRow;
	public DialogueRow LanguageRow;
	public DialogueRow ConditionRow;
	public DialogueRow OptionsRow;
}

public sealed class DialogueResponse
{
	// Empty for a silent choice, which the game draws as "...": its row still has
	// an id, but no text to key.
	public string LocKey => Row.Text.Length > 0 ? Row.Id : "";
	public string Language;
	// The file Language names, once resolved.
	public DialogueResource LanguageFile;
	public DialogueCommand Condition;
	public string Destination = "";
	public List<DialogueCommand> StartActions = new List<DialogueCommand>();
	public List<DialogueCommand> CompleteActions = new List<DialogueCommand>();
	public DialogueRow Row;
}

public sealed class DialogueGroup
{
	public string Name;
	public List<DialogueResponse> Responses = new List<DialogueResponse>();
	public DialogueRow Row;
}

public sealed class DialogueEntry
{
	public DialogueCommand Condition;
	public string Branch;
	public List<DialogueCommand> Actions = new List<DialogueCommand>();
	public DialogueRow Row;
}

// One `shop:<moment>` row: what this character says at that moment of the
// trade screen.
public sealed class DialogueShopLine
{
	public string Moment;
	public DialogueRow Row;
}

// Everything one character's rows add up to: the graph a ConversationData is
// written from, and the loc rows its text becomes.
public sealed class DialogueCharacter
{
	public DialogueDocument Document;
	public List<DialogueBranch> Branches = new List<DialogueBranch>();
	public List<DialogueGroup> Groups = new List<DialogueGroup>();
	public List<DialogueEntry> Entries = new List<DialogueEntry>();
	public List<DialogueShopLine> ShopLines = new List<DialogueShopLine>();
	// Rows whose text the game shows, in file order.
	public List<DialogueRow> TextRows = new List<DialogueRow>();
	// The rows that give the speaker's name and description; null when none does.
	public DialogueRow NameRow;
	public DialogueRow DescriptionRow;

	public string Name => Document.Character;
	public string World => Document.World;

	public static string NameKeyOf(string character)
	{
		return character + "_name";
	}

	public static string DescriptionKeyOf(string character)
	{
		return character + "_description";
	}

	// The loc rows, key then text. Every row needs its id by now.
	public List<KeyValuePair<string, string>> Strings()
	{
		var strings = new List<KeyValuePair<string, string>>();
		if (NameRow != null)
		{
			strings.Add(new KeyValuePair<string, string>(NameKeyOf(Name), NameRow.Name));
		}
		if (DescriptionRow != null)
		{
			strings.Add(new KeyValuePair<string, string>(DescriptionKeyOf(Name), DescriptionRow.Description));
		}
		foreach (DialogueRow row in TextRows)
		{
			strings.Add(new KeyValuePair<string, string>(row.Id, row.Text));
		}
		return strings;
	}
}
