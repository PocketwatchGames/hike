using System;
using System.IO;

// The build's way of running DialogueBuild: compiles the authored dialogue,
// resources/data/worlds/<world>/conversations/<character>.tsv, into the
// ConversationData .tres files the game loads and the localized text they
// reference. Prints every problem; any error fails the build.
//
//   dotnet run --project tools/conversation_import [-- [--convert] [<repo root>]]
//
// --convert splits the retired per-world sheets instead (SheetConversion).
class Program
{
	static int Main(string[] args)
	{
		bool convert = Array.IndexOf(args, "--convert") >= 0;
		string root = Array.Find(args, a => !a.StartsWith('-'));
		string repoRoot = Path.GetFullPath(root ?? Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
		return convert ? Convert(repoRoot) : Build(repoRoot);
	}

	static int Build(string repoRoot)
	{
		var problems = new DialogueProblemList();
		DialogueBuildResult result = DialogueBuild.Run(repoRoot, problems);
		Print(problems);
		foreach (DialogueRow row in result.AssignedIds)
		{
			Console.WriteLine($"ConversationImport: {row.Where}: this row had no id, so it is now '{row.Id}' (saved in the file; reload it if it is open).");
		}
		if (problems.Errors > 0)
		{
			string outcome = result.Compilation.Outputs.Count > 0 ? $"{result.Written} compiled file(s) updated, the rest could not be written" : "nothing compiled";
			Console.Error.WriteLine($"ConversationImport: {problems.Errors} error(s) - {outcome}.");
			return 1;
		}
		Console.WriteLine($"ConversationImport: {result.Compilation.Characters.Count} conversation(s), {result.Compilation.Variables.Count} npcvar(s), {result.Written} file(s) updated, {problems.Warnings} warning(s).");
		return 0;
	}

	static int Convert(string repoRoot)
	{
		var problems = new DialogueProblemList();
		int converted = SheetConversion.Run(repoRoot, problems);
		Print(problems);
		Console.WriteLine($"ConversationImport: {converted} character(s) converted, {problems.Errors} error(s).");
		return problems.Errors > 0 ? 1 : 0;
	}

	static void Print(DialogueProblemList problems)
	{
		foreach (DialogueProblem problem in problems.All)
		{
			string where = problem.Where.Length > 0 ? problem.Where + ": " : "";
			Console.Error.WriteLine($"ConversationImport: {(problem.IsError ? "ERROR " : "")}{where}{problem.Message}.");
		}
	}
}
