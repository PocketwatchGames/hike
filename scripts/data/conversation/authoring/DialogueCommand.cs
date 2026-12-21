using System;
using System.Collections.Generic;

// One command of an action cell, or the one condition of an entry, branch or
// response. DialogueBuilder fills in Token; DialogueResolver fills in the rest,
// or reports why it cannot.
public sealed class DialogueCommand
{
	public string Token;
	// Null until resolved, and when the token is malformed.
	public ActionCommand Command;
	// What each of Command.Arguments names; null for one that names no file, and
	// for one that does not exist.
	public DialogueResource[] Files;
	// The variable it writes or tests, an npcvar's namespaced with its character.
	public string VariableId;

	// The `;`-separated commands of a cell.
	public static List<DialogueCommand> FromCell(string cell)
	{
		var commands = new List<DialogueCommand>();
		foreach (string token in ActionCommand.SplitCell(cell))
		{
			commands.Add(new DialogueCommand { Token = token });
		}
		return commands;
	}

	public DialogueResource FileOf(string parameter)
	{
		return Files[Array.IndexOf(Command.Arguments, Command.Argument(parameter))];
	}

	// The authored file this names, or null for an inline command.
	public DialogueResource AuthoredFile => Command?.Descriptor.Syntax == ECommandSyntax.File ? Files[0] : null;

	// How it behaves: whether it needs a speaker, ends the conversation and so on.
	// An authored file behaves as its class does. Null when unresolved, and for a
	// file of an unregistered class.
	public CommandDescriptor Behavior => Command?.Descriptor.Syntax == ECommandSyntax.File
		? CommandRegistry.ForClass(AuthoredFile?.ClassName)
		: Command?.Descriptor;

	// Running it twice. Unsafe for anything unknown. What a file says is not looked
	// at, so a class that depends on it (a variable set or added to) says so.
	public ERepeatSafety Repeat => Command?.Descriptor.Syntax == ECommandSyntax.File
		? Behavior?.RepeatFor != null ? ERepeatSafety.DependsOnFile : Behavior?.Repeat ?? ERepeatSafety.Unsafe
		: Command?.Repeat ?? ERepeatSafety.Unsafe;

	// In plain English; the token itself while it cannot be read.
	public string Describe()
	{
		return AuthoredFile?.Describe() ?? Command?.Describe() ?? Token;
	}
}
