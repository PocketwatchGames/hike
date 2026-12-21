using System.Collections.Generic;

// One token of an action cell. DialogueBuilder fills in Token; DialogueResolver
// fills in the rest, or reports why it cannot.
public sealed class DialogueAction
{
	public string Token;
	// Null until resolved, and when the token is malformed.
	public ActionCommand Command;
	// What the command names: the item, quest, status effect, thing taught or
	// authored action file. Null for a command that names no file.
	public DialogueResource Target;
	// The variable a `var:` / `npcvar:` writes, an npcvar's namespaced with its
	// character.
	public string VariableId;

	// The `;`-separated commands of a cell.
	public static List<DialogueAction> FromCell(string cell)
	{
		var actions = new List<DialogueAction>();
		foreach (string token in ActionCommand.SplitCell(cell))
		{
			actions.Add(new DialogueAction { Token = token });
		}
		return actions;
	}
}

public enum EDialogueCondition
{
	Variable,
	Understands,
	// An authored condition file, by basename.
	Named,
}

// The one condition of an entry, branch or response; filled in the same way.
public sealed class DialogueCondition
{
	public string Token;
	public EDialogueCondition Kind;
	// Named: the condition file. Understands: the language, null for the
	// speaker's own.
	public DialogueResource Target;
	// Variable: the parsed test, and the id it reads (see DialogueAction).
	public ActionCommand Test;
	public string VariableId;
	// Understands.
	public UnderstandsTest Understands;
}
