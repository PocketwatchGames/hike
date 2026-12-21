using System.IO;

// Where dialogue lives under a repo root. The root is always passed in: the
// console tool finds it from its own location, the game from res://.
public static class DialoguePaths
{
	public static string Worlds(string repoRoot)
	{
		return Path.Combine(repoRoot, "resources", "data", "worlds");
	}

	// Holds a world's authored dialogue, and its compiled conversations.
	public static string Conversations(string repoRoot, string world)
	{
		return Path.Combine(Worlds(repoRoot), world, "conversations");
	}

	public static string CompiledConversation(string repoRoot, string world, string character)
	{
		return Path.Combine(Conversations(repoRoot, world), character + "_conversation.tres");
	}

	public static string CompiledStrings(string repoRoot, string world)
	{
		return Path.Combine(repoRoot, "resources", "localization", "english", "dialogue", world + ".tsv");
	}

	public static string CompiledVariables(string repoRoot)
	{
		return Path.Combine(Worlds(repoRoot), "shared", "script_variables", "npc_variables.tres");
	}
}
