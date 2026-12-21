using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

// A res:// reference the generated .tres will point at. `Uid` is null for a
// target that has none of its own (common.tres is one) - Godot accepts a
// path-only [ext_resource], it just backfills the attribute the next time it
// saves the file.
public sealed class DialogueResource
{
	public string ResPath;
	public string Uid;
	public string Name;
	// The world this file belongs to, or null for one every world may name.
	public string World;
	// Only on an authored action or condition: the C# class it holds (its
	// behavior is CommandRegistry.ForClass), and its author's description, null
	// when it has none.
	public string ClassName;
	public string Description;

	// What an authored action or condition does, in plain English.
	public string Describe()
	{
		if (Description != null)
		{
			return Description;
		}
		CommandDescriptor behavior = CommandRegistry.ForClass(ClassName);
		return behavior?.FileTemplate ?? behavior?.Template ?? $"Runs '{Name}'";
	}

	public DialogueResource(string resPath, string uid, string name)
	{
		ResPath = resPath;
		Uid = uid;
		Name = name;
		World = WorldScope.Of(resPath);
	}
}

// Something a cell can name, as a picker offers it.
public sealed class DialogueName
{
	// What goes in the cell.
	public readonly string Text;
	// What it is, in plain English; empty when the name says it.
	public readonly string Description;

	public DialogueName(string text, string description = "")
	{
		Text = text;
		Description = description;
	}
}

// A variable declared by hand under worlds/shared/script_variables/.
public sealed class DialogueAuthoredVariable
{
	public bool IsBool;
	public int Default;
}

// Everything the writer has to name by uid: the conversation scripts, the
// languages, and the authored condition / action resources a cell can name. All of it is read off disk rather than listed here, so a new condition
// becomes available to authors by existing.
//
// Every by-name table is WORLD-SCOPED, the same rule the game's pickers and the
// console's `spawn_loot` apply (WorldScope): a file under worlds/<name>/ may be
// named only by <name>'s dialogue, and shadows an unscoped file of the same name
// there. So a table keeps every file carrying a name, and the lookup picks.
//
// A file that cannot be read is a warning and its name does not resolve, so a
// row that needs it still errors.
public sealed class DialogueNameIndex
{
	readonly string _repoRoot;
	// Written only while indexing; a lookup reports nothing.
	readonly DialogueProblemList _problems;

	// Script class name -> its .cs.uid sidecar value.
	readonly Dictionary<string, DialogueResource> _scripts = new Dictionary<string, DialogueResource>(StringComparer.Ordinal);
	// LanguageData.id (and displayName) -> the .tres holding it.
	readonly Dictionary<string, List<DialogueResource>> _languages = new Dictionary<string, List<DialogueResource>>(StringComparer.OrdinalIgnoreCase);
	// Basename -> the .tres, per script_class, for the inline `teach:` action
	// cell. Keyed by basename rather than by any id inside the file because that
	// is what an author reads off the folder - a language is the exception, and
	// keeps its id because ids are what the [lang:] markup and the
	// language column already use.
	readonly Dictionary<string, Dictionary<string, List<DialogueResource>>> _byScriptClass = new Dictionary<string, Dictionary<string, List<DialogueResource>>>(StringComparer.Ordinal);
	// The ids a [lang:<id>] span and an [input:<id>] token may name.
	readonly HashSet<string> _languageIds = new HashSet<string>(StringComparer.Ordinal);
	readonly HashSet<string> _controlIds = new HashSet<string>(StringComparer.Ordinal);
	readonly DialogueOutsideNames _outsideNames;
	// Every ScriptVariableData.id authored under worlds/shared/script_variables/,
	// so a `var:` cell naming one that does not exist is an error at import
	// rather than a gate that is silently always false at runtime. The npcvars
	// the dialogue declares itself are NOT in here - they are generated.
	readonly Dictionary<string, DialogueAuthoredVariable> _authoredVariables = new Dictionary<string, DialogueAuthoredVariable>(StringComparer.Ordinal);
	// Item basename -> the .tres, for the inline `spawn_loot:` / `teach:item` cells.
	// Scanned from the same roots the console's `spawn_loot` verb scans (items/ and
	// every worlds/<name>/items/), so the two name items identically. Exact
	// match only - no substring convenience here, a build-time reference should
	// say what it means.
	readonly Dictionary<string, List<DialogueResource>> _items = new Dictionary<string, List<DialogueResource>>(StringComparer.OrdinalIgnoreCase);
	// Quest basename -> the .tres, for the inline `start_quest:` /
	// `complete_quest:` cells: every worlds/<name>/quests/, shared included.
	readonly Dictionary<string, List<DialogueResource>> _quests = new Dictionary<string, List<DialogueResource>>(StringComparer.OrdinalIgnoreCase);
	// Authored condition / action files. Separate namespaces, so a gate and a
	// side effect may share a name.
	readonly Dictionary<string, List<DialogueResource>> _conditions = new Dictionary<string, List<DialogueResource>>(StringComparer.OrdinalIgnoreCase);
	readonly Dictionary<string, List<DialogueResource>> _actions = new Dictionary<string, List<DialogueResource>>(StringComparer.OrdinalIgnoreCase);
	// Every hand-authored localization key -> the file that has it. A row's id
	// shares one namespace with these.
	readonly Dictionary<string, string> _locKeys = new Dictionary<string, string>(StringComparer.Ordinal);
	// Reported once each, however many passes meet them.
	readonly HashSet<string> _unreadable = new HashSet<string>(StringComparer.Ordinal);

	public DialogueNameIndex(string repoRoot, DialogueProblemList problems)
	{
		_repoRoot = repoRoot;
		_problems = problems;
		_outsideNames = new DialogueOutsideNames(repoRoot);
		IndexScripts();
		IndexResources();
		IndexAuthoredVariables();
		List<string> worlds = WorldFolders();
		IndexItems(worlds);
		IndexQuests(worlds);
		IndexScripted("conditions", _conditions, worlds);
		IndexScripted("actions", _actions, worlds);
		IndexLocKeys(worlds);
	}

	public IReadOnlyDictionary<string, string> LocKeys => _locKeys;

	public IReadOnlySet<string> LanguageIds => _languageIds;
	public IReadOnlySet<string> ControlIds => _controlIds;

	// Null when no file declares it.
	public DialogueAuthoredVariable AuthoredVariable(string id)
	{
		return _authoredVariables.TryGetValue(id, out DialogueAuthoredVariable variable) ? variable : null;
	}

	// Whether a script, resource or scene may read or write this variable. The
	// first call reads them all; it is quick after that.
	public bool MayBeUsedOutsideDialogue(string variable)
	{
		return _outsideNames.MayUse(variable);
	}

	public DialogueResource Script(string className)
	{
		return _scripts.TryGetValue(className, out DialogueResource r) ? r : null;
	}

	public DialogueResource Language(string world, string name)
	{
		return Pick(_languages, world, name);
	}

	DialogueResource ByScriptClass(string scriptClass, string world, string basename)
	{
		return _byScriptClass.TryGetValue(scriptClass, out Dictionary<string, List<DialogueResource>> table)
			? Pick(table, world, basename)
			: null;
	}

	// The file `world`'s dialogue means by `name`: that world's own if it has one,
	// else an unscoped one. Another world's file is never offered, and among
	// equals the first indexed wins.
	static DialogueResource Pick(Dictionary<string, List<DialogueResource>> table, string world, string name)
	{
		if (name == null || !table.TryGetValue(name, out List<DialogueResource> carriers))
		{
			return null;
		}
		DialogueResource unscoped = null;
		foreach (DialogueResource r in carriers)
		{
			if (r.World != null && r.World == world)
			{
				return r;
			}
			if (r.World == null && unscoped == null)
			{
				unscoped = r;
			}
		}
		return unscoped;
	}

	static void Add(Dictionary<string, List<DialogueResource>> table, string name, DialogueResource reference)
	{
		if (!table.TryGetValue(name, out List<DialogueResource> carriers))
		{
			carriers = new List<DialogueResource>();
			table[name] = carriers;
		}
		carriers.Add(reference);
	}

	// The file a command's parameter names, or null. `type` must name a file.
	public DialogueResource Find(ECommandParameter type, string world, string name)
	{
		return type switch
		{
			ECommandParameter.Item or ECommandParameter.Recipe => Pick(_items, world, name),
			ECommandParameter.Quest => Pick(_quests, world, name),
			ECommandParameter.StatusEffect => ByScriptClass("StatusEffectData", world, name),
			ECommandParameter.Language => Language(world, name),
			ECommandParameter.Region => ByScriptClass("RegionData", world, name),
			ECommandParameter.Bestiary => ByScriptClass("SpeciesData", world, name),
			ECommandParameter.ActionFile => Pick(_actions, world, name),
			ECommandParameter.ConditionFile => Pick(_conditions, world, name),
			_ => throw new ArgumentException($"a {type} names no file", nameof(type)),
		};
	}

	// Every name Find would accept from `world`'s dialogue for this kind of thing,
	// each once, in name order. Empty for a kind nothing indexes: a placement, a
	// behavior node, the speaker's own variables.
	public List<DialogueName> Names(ECommandParameter type, string world)
	{
		var names = new List<DialogueName>();
		void AddFiles(Dictionary<string, List<DialogueResource>> table)
		{
			foreach (string name in table.Keys)
			{
				DialogueResource file = Pick(table, world, name);
				if (file != null)
				{
					bool describes = type is ECommandParameter.ActionFile or ECommandParameter.ConditionFile;
					names.Add(new DialogueName(file.Name, describes ? file.Describe() : ""));
				}
			}
		}
		switch (type)
		{
			case ECommandParameter.Item or ECommandParameter.Recipe:
				AddFiles(_items);
				break;
			case ECommandParameter.Quest:
				AddFiles(_quests);
				break;
			case ECommandParameter.ActionFile:
				AddFiles(_actions);
				break;
			case ECommandParameter.ConditionFile:
				AddFiles(_conditions);
				break;
			case ECommandParameter.StatusEffect or ECommandParameter.Region or ECommandParameter.Bestiary:
				if (_byScriptClass.TryGetValue(new CommandParameter(type, "").FileClass, out Dictionary<string, List<DialogueResource>> files))
				{
					AddFiles(files);
				}
				break;
			case ECommandParameter.Language:
				foreach (string id in _languageIds)
				{
					if (Language(world, id) != null)
					{
						names.Add(new DialogueName(id));
					}
				}
				break;
			case ECommandParameter.Variable:
				foreach (string id in _authoredVariables.Keys)
				{
					names.Add(new DialogueName(id));
				}
				break;
		}
		names.Sort((a, b) => string.CompareOrdinal(a.Text, b.Text));
		return names;
	}

	// Every folder under worlds/, shared included, in name order.
	List<string> WorldFolders()
	{
		string worldsDir = DialoguePaths.Worlds(_repoRoot);
		var worlds = new List<string>();
		if (Directory.Exists(worldsDir))
		{
			worlds.AddRange(Directory.GetDirectories(worldsDir));
			worlds.Sort(StringComparer.Ordinal);
		}
		return worlds;
	}

	// Three folders, each shadowing the ones after it: the world's own, then the
	// game's in worlds/shared/ (a verb that names a proper noun of the fiction),
	// then the reusable verbs in dialogue_scripts/ (open_shop, recruit_to_party).
	// Pick prefers the world's own by itself; among the unscoped two the first
	// indexed wins, so shared goes first.
	void IndexScripted(string kind, Dictionary<string, List<DialogueResource>> table, List<string> worlds)
	{
		IndexScriptedFolder(Path.Combine(DialoguePaths.Worlds(_repoRoot), "shared", "conversation", kind), table);
		IndexScriptedFolder(Path.Combine(_repoRoot, "resources", "data", "dialogue_scripts", kind), table);
		foreach (string world in worlds)
		{
			IndexScriptedFolder(Path.Combine(world, "conversations", kind), table);
		}
	}

	// Read whole, for the class and description each file holds. The header's
	// script_class is only a fallback: files exist without one.
	void IndexScriptedFolder(string dir, Dictionary<string, List<DialogueResource>> table)
	{
		if (!Directory.Exists(dir))
		{
			return;
		}
		foreach (string path in Directory.EnumerateFiles(dir, "*.tres", SearchOption.TopDirectoryOnly))
		{
			if (!TryReadText(path, out string text))
			{
				continue;
			}
			string name = Path.GetFileNameWithoutExtension(path);
			TresDocument document = TresDocument.Parse(text);
			var reference = new DialogueResource(ResPath(path), UidOf(text.Split('\n', 2)[0]), name)
			{
				ClassName = document?.Root.ClassName ?? document?.ScriptClass,
			};
			if (document != null && document.Root.Properties.TryGetValue("description", out TresValue description)
				&& description.Kind == ETresValue.String && description.Text.Length > 0)
			{
				reference.Description = description.Text;
			}
			Add(table, name, reference);
		}
	}

	// items/, then every world's own items/ folder (worlds/shared/items/ among
	// them) - which world may name each is Pick's business.
	void IndexItems(List<string> worlds)
	{
		IndexFolder(Path.Combine(_repoRoot, "resources", "data", "items"), SearchOption.AllDirectories, _items);
		foreach (string world in worlds)
		{
			IndexFolder(Path.Combine(world, "items"), SearchOption.AllDirectories, _items);
		}
	}

	void IndexQuests(List<string> worlds)
	{
		foreach (string world in worlds)
		{
			IndexFolder(Path.Combine(world, "quests"), SearchOption.AllDirectories, _quests);
		}
	}

	void IndexFolder(string dir, SearchOption depth, Dictionary<string, List<DialogueResource>> table)
	{
		if (!Directory.Exists(dir))
		{
			return;
		}
		foreach (string path in Directory.EnumerateFiles(dir, "*.tres", depth))
		{
			if (TryReadHeader(path, out string header))
			{
				string name = Path.GetFileNameWithoutExtension(path);
				Add(table, name, new DialogueResource(ResPath(path), UidOf(header), name));
			}
		}
	}

	void IndexLocKeys(List<string> worlds)
	{
		var files = new List<string>();
		string english = DialoguePaths.EnglishStrings(_repoRoot);
		if (Directory.Exists(english))
		{
			files.AddRange(Directory.GetFiles(english, "*.tsv", SearchOption.TopDirectoryOnly));
		}
		foreach (string world in worlds)
		{
			files.Add(DialoguePaths.WorldStrings(world));
		}
		foreach (string path in files)
		{
			if (!File.Exists(path) || !TryReadText(path, out string text))
			{
				continue;
			}
			foreach (string line in text.Split('\n'))
			{
				string key = line.Split('\t', 2)[0].Trim();
				if (key.Length > 0)
				{
					_locKeys.TryAdd(key, ResPath(path));
				}
			}
		}
	}

	void IndexScripts()
	{
		string scriptsDir = Path.Combine(_repoRoot, "scripts");
		if (!Directory.Exists(scriptsDir))
		{
			return;
		}
		foreach (string path in Directory.EnumerateFiles(scriptsDir, "*.cs", SearchOption.AllDirectories))
		{
			string sidecar = path + ".uid";
			if (!File.Exists(sidecar))
			{
				continue;
			}
			if (!TryReadText(sidecar, out string uid))
			{
				continue;
			}
			uid = uid.Trim();
			string name = Path.GetFileNameWithoutExtension(path);
			// First one wins; the conversation classes are uniquely named.
			if (!_scripts.ContainsKey(name))
			{
				_scripts[name] = new DialogueResource(ResPath(path), uid, name);
			}
		}
	}

	// One pass over every .tres, dispatched on the script_class its header
	// declares: the languages a language column and `teach:language`
	// name by id, and the basename tables the rest of `teach:` and `add_status:`
	// resolve against. The header is the first line, so only a file that matches
	// is read whole.
	static readonly string[] IndexedClasses = { "RegionData", "SpeciesData", "StatusEffectData" };

	void IndexResources()
	{
		string resourcesDir = Path.Combine(_repoRoot, "resources");
		if (!Directory.Exists(resourcesDir))
		{
			return;
		}
		foreach (string path in Directory.EnumerateFiles(resourcesDir, "*.tres", SearchOption.AllDirectories))
		{
			if (!TryReadHeader(path, out string header))
			{
				continue;
			}
			if (header.Contains("script_class=\"LanguageData\""))
			{
				IndexLanguage(path, header);
				continue;
			}
			if (header.Contains("script_class=\"ControlSetData\""))
			{
				if (TryReadText(path, out string controls))
				{
					foreach (Match id in Regex.Matches(controls, "^id = &\"([^\"]+)\"", RegexOptions.Multiline))
					{
						_controlIds.Add(id.Groups[1].Value);
					}
				}
				continue;
			}
			foreach (string scriptClass in IndexedClasses)
			{
				if (!header.Contains($"script_class=\"{scriptClass}\""))
				{
					continue;
				}
				if (!_byScriptClass.TryGetValue(scriptClass, out Dictionary<string, List<DialogueResource>> table))
				{
					table = new Dictionary<string, List<DialogueResource>>(StringComparer.OrdinalIgnoreCase);
					_byScriptClass[scriptClass] = table;
				}
				string name = Path.GetFileNameWithoutExtension(path);
				Add(table, name, new DialogueResource(ResPath(path), UidOf(header), name));
				break;
			}
		}
	}

	void IndexLanguage(string path, string header)
	{
		if (!TryReadText(path, out string text))
		{
			return;
		}
		var reference = new DialogueResource(ResPath(path), UidOf(header), Path.GetFileNameWithoutExtension(path));
		Match id = Regex.Match(text, "^id = &\"([^\"]*)\"", RegexOptions.Multiline);
		if (id.Success && id.Groups[1].Value.Length > 0)
		{
			Add(_languages, id.Groups[1].Value, reference);
			_languageIds.Add(id.Groups[1].Value);
		}
		// The display name is a fallback spelling, so it never shadows an id.
		Match display = Regex.Match(text, "^displayName = &?\"([^\"]*)\"", RegexOptions.Multiline);
		if (display.Success && display.Groups[1].Value.Length > 0 && !_languages.ContainsKey(display.Groups[1].Value))
		{
			Add(_languages, display.Groups[1].Value, reference);
		}
	}

	void IndexAuthoredVariables()
	{
		string dir = Path.Combine(_repoRoot, "resources", "data", "worlds", "shared", "script_variables");
		if (!Directory.Exists(dir))
		{
			return;
		}
		foreach (string path in Directory.EnumerateFiles(dir, "*.tres", SearchOption.AllDirectories))
		{
			if (!TryReadText(path, out string text))
			{
				continue;
			}
			if (text.Contains("script_class=\"ScriptVariableRegistry\""))
			{
				// Including the generated npcvar registry, whose embedded
				// declarations are the importer's own output, not authoring.
				continue;
			}
			Match defaultValue = Regex.Match(text, "^defaultValue = (-?[0-9]+)", RegexOptions.Multiline);
			foreach (Match id in Regex.Matches(text, "^id = &\"([^\"]*)\"", RegexOptions.Multiline))
			{
				if (id.Groups[1].Value.Length > 0)
				{
					_authoredVariables[id.Groups[1].Value] = new DialogueAuthoredVariable
					{
						IsBool = !Regex.IsMatch(text, "^type = 1", RegexOptions.Multiline),
						Default = defaultValue.Success ? int.Parse(defaultValue.Groups[1].Value) : 0,
					};
				}
			}
		}
	}

	bool TryReadHeader(string path, out string header)
	{
		try
		{
			header = FirstLine(path) ?? "";
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return Unreadable(path, e, out header);
		}
	}

	bool TryReadText(string path, out string text)
	{
		try
		{
			using (var stream = OpenShared(path))
			using (var reader = new StreamReader(stream))
			{
				text = reader.ReadToEnd();
			}
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return Unreadable(path, e, out text);
		}
	}

	bool Unreadable(string path, Exception e, out string text)
	{
		if (_unreadable.Add(path))
		{
			_problems.Warn(path, 0, $"cannot read this file, so nothing can name it - {e.Message}");
		}
		text = null;
		return false;
	}

	static string FirstLine(string path)
	{
		using (var stream = OpenShared(path))
		using (var reader = new StreamReader(stream))
		{
			return reader.ReadLine();
		}
	}

	// Shared, so a running Godot editor holding the file does not fail the read.
	static FileStream OpenShared(string path)
	{
		return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
	}

	// The uid a .tres declares in its own header, or null if it declares none.
	// Throws if the file cannot be read.
	public static string HeaderUid(string path)
	{
		return UidOf(FirstLine(path) ?? "");
	}

	static string UidOf(string header)
	{
		Match match = Regex.Match(header, "uid=\"(uid://[^\"]+)\"");
		return match.Success ? match.Groups[1].Value : null;
	}

	string ResPath(string fullPath)
	{
		string relative = Path.GetRelativePath(_repoRoot, fullPath).Replace('\\', '/');
		return "res://" + relative;
	}
}
