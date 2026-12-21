using System.Collections.Generic;
using System.IO;

public enum EDialogueSeverity
{
	// A half-finished edit (an unreachable branch, a group nothing points at).
	// Never blocks a build or a playtest.
	Warning,
	// Nothing is written while one stands.
	Error,
}

// One thing wrong with the authored dialogue, and where.
public sealed class DialogueProblem
{
	public EDialogueSeverity Severity;
	// No trailing period; whoever shows it adds their own punctuation.
	public string Message;
	// Full path, or null for a problem with no one file. Line is 1-based, 0 when
	// the problem is the whole file's.
	public string File;
	public int Line;
	// The row to jump to, or null when the problem is not in one.
	public DialogueRow Row;
	// Set on the two warnings about a line's length, so they can be coloured apart.
	public ELineLength Length;

	public bool IsError => Severity == EDialogueSeverity.Error;

	// "intro_fairy.tsv:12", "intro_fairy.tsv", or "".
	public string Where
	{
		get
		{
			if (File == null)
			{
				return "";
			}
			string name = Path.GetFileName(File);
			return Line > 0 ? $"{name}:{Line}" : name;
		}
	}
}

// Everything a read, check, compile or write found, in the order it was found.
public sealed class DialogueProblemList
{
	readonly List<DialogueProblem> _problems = new List<DialogueProblem>();

	public IReadOnlyList<DialogueProblem> All => _problems;
	public int Errors { get; private set; }
	public int Warnings { get; private set; }

	public void Error(DialogueRow row, string message)
	{
		Add(EDialogueSeverity.Error, row.File, row.Line, row, message);
	}

	public void Error(string file, int line, string message)
	{
		Add(EDialogueSeverity.Error, file, line, null, message);
	}

	public void Warn(DialogueRow row, string message)
	{
		Add(EDialogueSeverity.Warning, row.File, row.Line, row, message);
	}

	public void WarnLength(DialogueRow row, ELineLength length, string message)
	{
		Warn(row, message);
		_problems[^1].Length = length;
	}

	public void Warn(string file, int line, string message)
	{
		Add(EDialogueSeverity.Warning, file, line, null, message);
	}

	// Adds everything `other` holds.
	public void Add(DialogueProblemList other)
	{
		_problems.AddRange(other._problems);
		Errors += other.Errors;
		Warnings += other.Warnings;
	}

	void Add(EDialogueSeverity severity, string file, int line, DialogueRow row, string message)
	{
		_problems.Add(new DialogueProblem { Severity = severity, File = file, Line = line, Row = row, Message = message });
		if (severity == EDialogueSeverity.Error)
		{
			Errors++;
		}
		else
		{
			Warnings++;
		}
	}
}
