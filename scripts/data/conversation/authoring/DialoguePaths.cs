using System;
using System.IO;

// Where dialogue lives under a repo root. The root is always passed in: the
// console tool finds it from its own location, the game from res://.
public static class DialoguePaths
{
	const string ConversationsFolder = "conversations";
	const string CompiledSuffix = "_conversation.tres";

	public static string Worlds(string repoRoot)
	{
		return Path.Combine(repoRoot, "resources", "data", "worlds");
	}

	// Holds a world's authored dialogue, and its compiled conversations.
	public static string Conversations(string repoRoot, string world)
	{
		return Path.Combine(Worlds(repoRoot), world, ConversationsFolder);
	}

	// A character's authored dialogue.
	public static string Dialogue(string repoRoot, string world, string character)
	{
		return Path.Combine(Conversations(repoRoot, world), character + ".tsv");
	}

	// Where its nodes sit in the flow graph (DialogueLayout).
	public static string Layout(string repoRoot, string world, string character)
	{
		return Path.Combine(Conversations(repoRoot, world), character + ".layout.json");
	}

	public static string CompiledConversation(string repoRoot, string world, string character)
	{
		return Path.Combine(Conversations(repoRoot, world), character + CompiledSuffix);
	}

	public static bool IsCompiledConversation(string path)
	{
		return path.EndsWith(CompiledSuffix, StringComparison.OrdinalIgnoreCase)
			&& Path.GetFileName(Path.GetDirectoryName(path)) == ConversationsFolder;
	}

	// The authored dialogue a compiled conversation came from.
	public static string SourceOf(string compiledConversation)
	{
		return compiledConversation.Substring(0, compiledConversation.Length - CompiledSuffix.Length) + ".tsv";
	}

	public static string CompiledStrings(string repoRoot, string world)
	{
		return Path.Combine(EnglishStrings(repoRoot), "dialogue", world + ".tsv");
	}

	// Hand-authored text sits directly in this folder; only the subfolder above is
	// compiled.
	public static string EnglishStrings(string repoRoot)
	{
		return Path.Combine(repoRoot, "resources", "localization", "english");
	}

	// The other hand-authored text: what a world folder keeps for itself.
	public static string WorldStrings(string worldFolder)
	{
		return Path.Combine(worldFolder, "localization", "english.tsv");
	}

	public static string CompiledVariables(string repoRoot)
	{
		return Path.Combine(Worlds(repoRoot), "shared", "script_variables", "npc_variables.tres");
	}
}
