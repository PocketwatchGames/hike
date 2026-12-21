using System.Collections.Generic;
using System.IO;

// The rows of one world, in sheet order: the authored document the rest of this
// folder turns into a graph and then into the compiled files.
public sealed class DialogueWorld
{
	public string Name;
	public List<DialogueRow> Rows = new List<DialogueRow>();
}

// One row of an authored conversation sheet, columns resolved by header name.
public sealed class DialogueRow
{
	public string File;
	public int Line;
	public string Character = "";
	public string Name = "";
	public string Description = "";
	public string Options = "";
	public string Player = "";
	public string Key = "";
	public string Goto = "";
	public string Language = "";
	public string Condition = "";
	public string OnStart = "";
	public string OnComplete = "";
	public string Text = "";

	public bool IsPlayer => Player.Trim().Length > 0;
	public string Where => $"{Path.GetFileName(File)}:{Line}";
}

// One paragraph of an NPC turn: its generated loc key and the actions that
// bracket it.
public sealed class DialogueLine
{
	public string Key;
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
	public string LocKey = "";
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
	public string Key;
	public DialogueRow Row;
}

// Everything one character's rows add up to: the graph a ConversationData is
// written from, and the loc rows its text becomes.
public sealed class DialogueCharacter
{
	public string Name;
	public string World;
	public List<DialogueBranch> Branches = new List<DialogueBranch>();
	public List<DialogueGroup> Groups = new List<DialogueGroup>();
	public List<DialogueEntry> Entries = new List<DialogueEntry>();
	public List<DialogueShopLine> ShopLines = new List<DialogueShopLine>();
	public List<KeyValuePair<string, string>> Strings = new List<KeyValuePair<string, string>>();
	public DialogueRow FirstRow;
	// Loc keys of the speaker's name and description, empty when unset; the
	// rows that claimed them, so a second claim can name the first.
	public string NameKey = "";
	public string DescriptionKey = "";
	public DialogueRow NameRow;
	public DialogueRow DescriptionRow;
}
