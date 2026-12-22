using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// The resources and scenes that point at a compiled conversation: the NpcData
// that speaks it, and anything else that would break without it.
public static class DialogueReferences
{
	// Paths under the repo root, `/`-separated and in order. Reads every resource
	// and scene, so ask only when someone wants to know.
	public static List<string> To(string repoRoot, string world, string character)
	{
		string conversation = DialoguePaths.CompiledConversation(repoRoot, world, character);
		var names = new List<byte[]> { Encoding.UTF8.GetBytes("\"res://" + Relative(repoRoot, conversation) + "\"") };
		string uid = File.Exists(conversation) ? DialogueNameIndex.HeaderUid(conversation) : null;
		if (uid != null)
		{
			names.Add(Encoding.UTF8.GetBytes("\"" + uid + "\""));
		}
		var found = new List<string>();
		foreach ((string folder, string pattern) in new[] { ("resources", "*.tres"), ("resources", "*.tscn"), ("scenes", "*.tres"), ("scenes", "*.tscn") })
		{
			string root = Path.Combine(repoRoot, folder);
			if (!Directory.Exists(root))
			{
				continue;
			}
			foreach (string path in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
			{
				string relative = Relative(repoRoot, path);
				if (relative == Relative(repoRoot, conversation))
				{
					continue;
				}
				byte[] bytes = DialogueTsv.ReadBytes(path);
				if (names.Exists(name => bytes.AsSpan().IndexOf(name) >= 0))
				{
					found.Add(relative);
				}
			}
		}
		found.Sort(StringComparer.Ordinal);
		return found;
	}

	static string Relative(string repoRoot, string path)
	{
		return Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
	}
}
