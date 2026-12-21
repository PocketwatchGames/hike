using System;
using System.Collections.Generic;
using System.IO;

// The build's way of running DialogueCompiler: turns the authored conversation
// sheets under resources/data/worlds/<world>/conversations/*.tsv into the
// ConversationData .tres files the game loads, plus the localized text they
// reference. Prints every problem; any error fails the build.
//
//   dotnet run --project tools/conversation_import [-- <repo root>]
class Program
{
	static int Main(string[] args)
	{
		string repoRoot = args.Length >= 1
			? Path.GetFullPath(args[0])
			: Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

		var problems = new DialogueProblemList();
		List<DialogueWorld> worlds = DialogueSheetReader.ReadWorlds(repoRoot, problems);
		var index = new DialogueNameIndex(repoRoot, problems);
		DialogueCompilation compilation = DialogueCompiler.Compile(worlds, index, repoRoot, problems);
		bool compiled = problems.Errors == 0;
		int written = DialogueCompiler.Write(compilation);

		foreach (DialogueProblem problem in problems.All)
		{
			string where = problem.Where.Length > 0 ? problem.Where + ": " : "";
			Console.Error.WriteLine($"ConversationImport: {(problem.IsError ? "ERROR " : "")}{where}{problem.Message}.");
		}
		if (problems.Errors > 0)
		{
			string outcome = compiled ? $"{written} file(s) updated, the rest could not be written" : "nothing written";
			Console.Error.WriteLine($"ConversationImport: {problems.Errors} error(s) - {outcome}.");
			return 1;
		}
		Console.WriteLine($"ConversationImport: {compilation.Characters.Count} conversation(s), {compilation.Variables.Count} npcvar(s), {written} file(s) updated, {problems.Warnings} warning(s).");
		return 0;
	}
}
