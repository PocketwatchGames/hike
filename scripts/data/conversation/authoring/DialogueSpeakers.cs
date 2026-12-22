using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

// Which language each compiled conversation is spoken in by default, read from
// the NpcData files that point at it: the tongue the dialogue editor's preview
// starts its speaker in. A conversation no NpcData speaks, or whose NpcData
// leaves its language to the species, has none here; the placement decides it.
public static class DialogueSpeakers
{
	static readonly Regex External = new Regex("^\\[ext_resource [^\\]]*path=\"([^\"]+)\"[^\\]]*id=\"([^\"]+)\"\\]", RegexOptions.Multiline);
	static readonly Regex Conversation = new Regex("^conversation = ExtResource\\(\"([^\"]+)\"\\)", RegexOptions.Multiline);
	static readonly Regex Language = new Regex("^language = ExtResource\\(\"([^\"]+)\"\\)", RegexOptions.Multiline);
	const string NpcClass = "script_class=\"NpcData\"";

	// Compiled conversation -> language, both as res:// paths. Where two NpcData
	// speak one conversation, the first by path wins.
	public static Dictionary<string, string> Read(string repoRoot)
	{
		var languages = new Dictionary<string, string>(StringComparer.Ordinal);
		string root = Path.Combine(repoRoot, "resources");
		if (!Directory.Exists(root))
		{
			return languages;
		}
		var files = new List<string>(Directory.EnumerateFiles(root, "*.tres", SearchOption.AllDirectories));
		files.Sort(StringComparer.Ordinal);
		foreach (string path in files)
		{
			string text;
			try
			{
				text = File.ReadAllText(path);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				continue;
			}
			if (!text.Contains(NpcClass, StringComparison.Ordinal))
			{
				continue;
			}
			Match conversation = Conversation.Match(text);
			Match language = Language.Match(text);
			if (!conversation.Success || !language.Success)
			{
				continue;
			}
			var externals = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (Match external in External.Matches(text))
			{
				externals[external.Groups[2].Value] = external.Groups[1].Value;
			}
			if (externals.TryGetValue(conversation.Groups[1].Value, out string conversationPath)
				&& externals.TryGetValue(language.Groups[1].Value, out string languagePath))
			{
				languages.TryAdd(conversationPath, languagePath);
			}
		}
		return languages;
	}

	// How a resource under the repo root is named in a res:// path.
	public static string ResPath(string repoRoot, string path)
	{
		return "res://" + Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
	}
}
