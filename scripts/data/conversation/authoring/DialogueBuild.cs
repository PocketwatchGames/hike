using System.Collections.Generic;

public sealed class DialogueBuildResult
{
	public DialogueCompilation Compilation;
	// Rows that had no id and were given one, in their files too.
	public List<DialogueRow> AssignedIds = new List<DialogueRow>();
	// How many compiled files were written.
	public int Written;
}

// The whole build: read every dialogue file, check it, give new rows their ids,
// compile, write.
public static class DialogueBuild
{
	public static DialogueBuildResult Run(string repoRoot, DialogueProblemList problems)
	{
		List<DialogueWorld> worlds = DialogueReader.ReadWorlds(repoRoot, problems);
		var index = new DialogueNameIndex(repoRoot, problems);
		var result = new DialogueBuildResult { Compilation = DialogueCompiler.Check(worlds, index, problems) };
		// An error may mean a file was misread, so with one standing no source is
		// written to. Ids that never reached their file must not be compiled either:
		// the next build would pick others.
		if (problems.Errors > 0 || !AssignIds(worlds, index, result, problems))
		{
			return result;
		}
		DialogueCompiler.Emit(result.Compilation, index, repoRoot);
		result.Written = DialogueCompiler.Write(result.Compilation);
		return result;
	}

	static bool AssignIds(List<DialogueWorld> worlds, DialogueNameIndex index, DialogueBuildResult result, DialogueProblemList problems)
	{
		HashSet<string> taken = DialogueIds.Taken(worlds, index);
		bool written = true;
		foreach (DialogueWorld world in worlds)
		{
			foreach (DialogueDocument document in world.Documents)
			{
				List<DialogueRow> rows = DialogueIds.AssignMissing(document, taken);
				if (rows.Count == 0)
				{
					continue;
				}
				if (DialogueIds.WriteAssigned(document, rows, problems))
				{
					result.AssignedIds.AddRange(rows);
				}
				else
				{
					written = false;
				}
			}
		}
		return written;
	}
}
