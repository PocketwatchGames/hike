using System;
using System.Collections.Generic;
using System.IO;

// Every word in the game's scripts, resources and scenes, so a variable that is
// written or read outside dialogue can be told from a forgotten one. A word
// proves only that something may use the name, which is enough to say nothing.
//
// The files are read on the first question and never again.
public sealed class DialogueOutsideNames
{
	const ulong HashSeed = 14695981039346656037;
	const ulong HashPrime = 1099511628211;

	readonly string _repoRoot;
	// 64-bit FNV-1a hashes: the words of a whole project, kept as numbers.
	HashSet<ulong> _words;
	// A file could not be read, so any name might be in it.
	bool _incomplete;

	public DialogueOutsideNames(string repoRoot)
	{
		_repoRoot = repoRoot;
	}

	public bool MayUse(string name)
	{
		if (_words == null)
		{
			Scan();
		}
		ulong hash = HashSeed;
		foreach (char c in name)
		{
			if (!IsWord(c))
			{
				// Not one word, so the scan could not have found it.
				return true;
			}
			hash = (hash ^ c) * HashPrime;
		}
		return _incomplete || _words.Contains(hash);
	}

	void Scan()
	{
		_words = new HashSet<ulong>();
		// Declarations, and what dialogue itself compiles to, are not uses.
		string declarations = Path.GetDirectoryName(DialoguePaths.CompiledVariables(_repoRoot)) + Path.DirectorySeparatorChar;
		foreach ((string folder, string pattern) in new[] { ("scripts", "*.cs"), ("resources", "*.tres"), ("resources", "*.tscn"), ("scenes", "*.tres"), ("scenes", "*.tscn") })
		{
			string root = Path.Combine(_repoRoot, folder);
			if (!Directory.Exists(root))
			{
				continue;
			}
			foreach (string path in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
			{
				if (path.StartsWith(declarations, StringComparison.OrdinalIgnoreCase) || DialoguePaths.IsCompiledConversation(path))
				{
					continue;
				}
				try
				{
					AddWords(DialogueTsv.ReadBytes(path));
				}
				catch (Exception e) when (e is IOException or UnauthorizedAccessException)
				{
					_incomplete = true;
				}
			}
		}
	}

	void AddWords(byte[] bytes)
	{
		ulong hash = HashSeed;
		bool inWord = false;
		foreach (byte b in bytes)
		{
			if (IsWord((char)b))
			{
				hash = (hash ^ b) * HashPrime;
				inWord = true;
			}
			else if (inWord)
			{
				_words.Add(hash);
				hash = HashSeed;
				inWord = false;
			}
		}
		if (inWord)
		{
			_words.Add(hash);
		}
	}

	static bool IsWord(char c)
	{
		return char.IsAsciiLetterOrDigit(c) || c == '_';
	}
}
