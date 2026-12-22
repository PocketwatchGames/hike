using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// What a set of worlds compiles to.
public sealed class DialogueCompilation
{
	public DialogueProblemList Problems;
	public List<DialogueCharacter> Characters = new List<DialogueCharacter>();
	public DialogueVariables Variables = new DialogueVariables();
	// Full path -> contents. Empty after Check, and whenever there is an error,
	// so a compilation with an error writes nothing at all.
	public Dictionary<string, string> Outputs = new Dictionary<string, string>(StringComparer.Ordinal);
}

// Authored rows in, the files the game loads out: one ConversationData .tres per
// character, one string table per world, and the npcvar registry. The build and
// the in-game tool both run this; neither touches disk before Write.
//
// The rows are the source and every output is generated. Never hand-edit a
// conversation .tres in the Godot inspector - the next compile overwrites it.
public static class DialogueCompiler
{
	// Everything that can be wrong with the rows, without producing any output. A
	// row with no id yet is not wrong: it gets one when its file is next saved or
	// built.
	//
	// Pass every world: ids and variables are shared between them. `index` may be
	// reused across calls until a file it names is added, moved or changed.
	public static DialogueCompilation Check(IEnumerable<DialogueWorld> worlds, DialogueNameIndex index, DialogueProblemList problems, DialogueLimits limits = null)
	{
		var compilation = new DialogueCompilation { Problems = problems };
		var resolver = new DialogueResolver(index, compilation.Variables, problems);
		DialogueIds.Check(worlds, index, problems);
		foreach (DialogueWorld world in worlds)
		{
			foreach (DialogueDocument document in world.Documents)
			{
				int errors = problems.Errors;
				DialogueCharacter character = DialogueBuilder.Build(document, problems);
				resolver.Resolve(character);
				character.HasErrors = problems.Errors > errors;
				compilation.Characters.Add(character);
			}
		}
		DialogueValidator.Check(compilation.Characters, index, limits ?? DialogueLimits.Default, problems);
		return compilation;
	}

	// `worlds` must be every world: npc_variables.tres is built from all of them.
	public static DialogueCompilation Compile(IReadOnlyList<DialogueWorld> worlds, DialogueNameIndex index, string repoRoot, DialogueProblemList problems)
	{
		DialogueCompilation compilation = Check(worlds, index, problems);
		if (problems.Errors == 0)
		{
			Emit(compilation, index, repoRoot);
		}
		return compilation;
	}

	// Turns a Check that found no errors into output text, still only in memory.
	public static void Emit(DialogueCompilation compilation, DialogueNameIndex index, string repoRoot)
	{
		DialogueProblemList problems = compilation.Problems;
		var writer = new DialogueTresWriter(index);
		var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
		var strings = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
		foreach (DialogueCharacter character in compilation.Characters)
		{
			foreach (DialogueRow row in character.Document.Rows)
			{
				if (row.Id.Length == 0 && DialogueIds.IsNeeded(row))
				{
					problems.Error(row, "this row has no id yet");
				}
			}
			string path = DialoguePaths.CompiledConversation(repoRoot, character.World, character.Name);
			outputs[path] = writer.WriteConversation(character, ExistingUid(path, problems));
			if (!strings.ContainsKey(character.World))
			{
				strings[character.World] = new StringBuilder("key\tvalue\n");
			}
			foreach (KeyValuePair<string, string> line in character.Strings())
			{
				strings[character.World].Append(line.Key).Append('\t').Append(line.Value).Append('\n');
			}
		}
		foreach (KeyValuePair<string, StringBuilder> world in strings)
		{
			outputs[DialoguePaths.CompiledStrings(repoRoot, world.Key)] = world.Value.ToString();
		}
		// Written even when nothing names an npcvar, so SimData's reference to it
		// never dangles.
		string variablesPath = DialoguePaths.CompiledVariables(repoRoot);
		outputs[variablesPath] = writer.WriteVariables(compilation.Variables, ExistingUid(variablesPath, problems));

		foreach (string className in writer.MissingScripts)
		{
			problems.Error(null, 0, $"no .cs.uid sidecar found for {className} - run tools/validate_uids --fix");
		}
		if (problems.Errors == 0)
		{
			compilation.Outputs = outputs;
		}
	}

	// Writes the outputs whose content differs from what is on disk and returns
	// how many. A file that cannot be written is a problem; the rest still are.
	public static int Write(DialogueCompilation compilation)
	{
		int written = 0;
		foreach (KeyValuePair<string, string> output in compilation.Outputs)
		{
			try
			{
				if (IsUpToDate(output.Key, output.Value))
				{
					continue;
				}
				Directory.CreateDirectory(Path.GetDirectoryName(output.Key));
				File.WriteAllText(output.Key, output.Value, new UTF8Encoding(false));
				written++;
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				compilation.Problems.Error(output.Key, 0, $"cannot write this file - {e.Message}");
			}
		}
		return written;
	}

	// Leaving an equal file alone keeps mtimes, and so Godot's importer, quiet -
	// and keeps this from undoing the layout the Godot editor re-saves a .tres in.
	static bool IsUpToDate(string path, string contents)
	{
		if (!File.Exists(path))
		{
			return false;
		}
		string existing;
		try
		{
			// Strict, and keeps a BOM: neither belongs in a file this writes.
			existing = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
		}
		catch (DecoderFallbackException)
		{
			return false;
		}
		if (existing.Replace("\r\n", "\n") == contents)
		{
			return true;
		}
		return path.EndsWith(".tres", StringComparison.Ordinal) && TresContent.AreEqual(existing, contents);
	}

	// Losing the uid would break every reference to the file, so one that cannot
	// be read stops the compile.
	static string ExistingUid(string path, DialogueProblemList problems)
	{
		if (!File.Exists(path))
		{
			return null;
		}
		try
		{
			return DialogueNameIndex.HeaderUid(path);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			problems.Error(path, 0, $"cannot read this file's uid - {e.Message}");
			return null;
		}
	}
}
