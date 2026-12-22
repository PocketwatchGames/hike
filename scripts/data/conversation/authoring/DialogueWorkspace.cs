using System;
using System.Collections.Generic;
using System.IO;

// What a save did.
public sealed class DialogueSaveResult
{
	// Files another program changed since they were read. When there are any,
	// nothing was saved: reload or KeepMine each, then save again.
	public List<DialogueFile> Conflicts = new List<DialogueFile>();
	public List<DialogueFile> Saved = new List<DialogueFile>();
	// Files that could not be written, or an error that kept the game's files from
	// being compiled.
	public List<DialogueProblem> Blockers = new List<DialogueProblem>();
	// The compiled files are up to date, and how many had to be written for it.
	public bool Compiled;
	public int Written;
}

// Everything the dialogue tool has open: every character of every world, what is
// wrong with them, the undo history and the selection. All views share one, so an
// edit made in any of them reaches the rest through Changed.
//
// A view changes rows only inside Edit or Type, and repaints itself from the rows
// whenever Changed fires. It never keeps a copy.
public sealed class DialogueWorkspace
{
	public readonly string RepoRoot;
	public readonly DialogueHistory History;

	readonly DialogueLimits _limits;
	readonly List<DialogueWorld> _worlds = new List<DialogueWorld>();
	readonly List<DialogueFile> _files = new List<DialogueFile>();
	// Reported while finding the world folders and while indexing names.
	readonly DialogueProblemList _worldProblems = new DialogueProblemList();
	DialogueProblemList _indexProblems;
	// What the open edit is typing into; null when it is not typing.
	object _typingInto;

	// (world, character, branch) -> the script constant that names the branch, or
	// null. Scripts and maps can only be read by the running game, so it sets this.
	public Func<string, string, string, string> ScriptUse;

	// Rows, problems, unsaved marks or the list of characters changed.
	public event Action Changed;
	public event Action SelectionChanged;

	DialogueWorkspace(string repoRoot, DialogueLimits limits, int undoDepth)
	{
		// Every path compared with this one is a full one.
		RepoRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
		_limits = limits;
		History = new DialogueHistory(undoDepth);
	}

	// Reads everything, which takes about a second. Touches nothing outside itself,
	// so it can run on another thread.
	public static DialogueWorkspace Open(string repoRoot, DialogueLimits limits, int undoDepth)
	{
		var workspace = new DialogueWorkspace(repoRoot, limits, undoDepth);
		foreach (string world in DialogueReader.WorldNames(workspace.RepoRoot, workspace._worldProblems))
		{
			workspace._worlds.Add(new DialogueWorld { Name = world });
			foreach (string path in DialogueReader.FilesOf(workspace.RepoRoot, world))
			{
				workspace.AddFromDisk(world, Path.GetFileNameWithoutExtension(path));
			}
		}
		workspace._indexProblems = new DialogueProblemList();
		workspace.Index = MakeIndex(workspace.RepoRoot, workspace._indexProblems);
		foreach (DialogueFile file in workspace._files)
		{
			workspace.AssignIds(file);
			file.UpdateUnsaved();
		}
		workspace.Check();
		return workspace;
	}

	// ---- What is open ----------------------------------------------------------

	// Every world, those with no characters included, in name order.
	public IReadOnlyList<DialogueWorld> Worlds => _worlds;
	// By world, then by name.
	public IReadOnlyList<DialogueFile> Files => _files;
	public DialogueNameIndex Index { get; private set; }
	// What the rows add up to, as of the last change.
	public DialogueCompilation Compilation { get; private set; }
	public DialogueProblemList Problems => Compilation.Problems;

	public DialogueFile FindFile(string path)
	{
		return _files.Find(f => f.Path == path);
	}

	public DialogueCharacter CharacterOf(DialogueFile file)
	{
		return Compilation.Characters.Find(c => c.Document == file.Document);
	}

	public bool HasUnsaved => _files.Exists(f => f.IsUnsaved);

	// What a picker offers for one parameter of a command in `file`.
	public List<DialogueName> Names(DialogueFile file, ECommandParameter type)
	{
		if (type != ECommandParameter.SpeakerVariable)
		{
			return Index.Names(type, file.World);
		}
		var used = new SortedSet<string>(StringComparer.Ordinal);
		DialogueCharacter character = CharacterOf(file);
		foreach (var commands in new[] { character.Conditions(), character.Actions() })
		{
			foreach ((DialogueCommand command, DialogueRow _) in commands)
			{
				foreach (CommandArgument argument in command.Command?.Arguments ?? Array.Empty<CommandArgument>())
				{
					if (argument.Parameter.Type == type)
					{
						used.Add(argument.Text);
					}
				}
			}
		}
		return new List<string>(used).ConvertAll(name => new DialogueName(name));
	}

	// ---- Selection ---------------------------------------------------------------

	public DialogueFile SelectedFile { get; private set; }
	// Null when the file has no rows, or cannot be read.
	public DialogueRow SelectedRow { get; private set; }

	// Without a row, selects the file's first.
	public void Select(DialogueFile file, DialogueRow row = null)
	{
		row ??= file?.Document?.Rows.Count > 0 ? file.Document.Rows[0] : null;
		if (file == SelectedFile && row == SelectedRow)
		{
			return;
		}
		Commit();
		SelectedFile = file;
		SelectedRow = row;
		SelectionChanged?.Invoke();
	}

	// ---- Editing -----------------------------------------------------------------

	// One whole change, undone in one step.
	public void Edit(string name, DialogueFile file, Action change)
	{
		CheckCanEdit(file);
		Commit();
		History.Begin(name, file, SelectedIn(file));
		change();
		Refresh(file, commit: true);
	}

	// One keystroke. Keystrokes `into` the same thing (compared with Equals, such as
	// a (row, column) tuple) are undone together, until Commit or any other change.
	public void Type(string name, DialogueFile file, object into, Action change)
	{
		CheckCanEdit(file);
		if (!into.Equals(_typingInto))
		{
			Commit();
			History.Begin(name, file, SelectedIn(file));
			_typingInto = into;
		}
		change();
		Refresh(file, commit: false);
	}

	// Ends a run of typing: call it when the field loses focus.
	public void Commit()
	{
		if (History.Current != null)
		{
			Refresh(History.Current.File, commit: true);
		}
	}

	void Refresh(DialogueFile file, bool commit)
	{
		if (commit)
		{
			_typingInto = null;
			// Inside the edit, so that undoing past it and back gives the same ids.
			AssignIds(file);
			History.Commit();
		}
		file.UpdateUnsaved();
		Check();
		KeepSelectionValid();
		Changed?.Invoke();
	}

	DialogueRow SelectedIn(DialogueFile file)
	{
		return file == SelectedFile ? SelectedRow : null;
	}

	static void CheckCanEdit(DialogueFile file)
	{
		if (!file.CanEdit)
		{
			throw new InvalidOperationException($"{file.Character} could not be read and must not be edited");
		}
	}

	public void Undo()
	{
		Commit();
		AfterStep(History.Undo(out DialogueRow row), row);
	}

	public void Redo()
	{
		Commit();
		AfterStep(History.Redo(out DialogueRow row), row);
	}

	void AfterStep(DialogueEdit edit, DialogueRow row)
	{
		if (edit == null)
		{
			return;
		}
		Refresh(edit.File, commit: false);
		// Shows what was undone, which may be in another character.
		Select(edit.File, row ?? SelectedIn(edit.File));
	}

	// Writes one row's conversation key: on the row that declares a branch that is
	// the branch's name, so everything pointing at it follows. Returns why not, or
	// null once done.
	public string SetKey(DialogueFile file, DialogueRow row, string key)
	{
		key = DialogueText.Clean(key);
		if (key == row.Key)
		{
			return null;
		}
		if (DialogueRename.DeclaresBranch(row))
		{
			if (key.Length > 0 && !DialogueRename.IsReserved(key))
			{
				return RenameBranch(file, row.Key, key);
			}
			string why = DialogueRename.WhyKeep(row.Key, ScriptUseIn(file));
			if (why != null)
			{
				return why;
			}
		}
		Edit("Change conversation key", file, () => row.Key = key);
		return null;
	}

	// Makes a row a player's choice or an NPC's line. Returns why not, or null.
	public string SetPlayer(DialogueFile file, DialogueRow row, bool isPlayer)
	{
		if (isPlayer && DialogueRename.DeclaresBranch(row))
		{
			string why = DialogueRename.WhyKeep(row.Key, ScriptUseIn(file));
			if (why != null)
			{
				return why;
			}
		}
		Edit("Change who speaks", file, () => row.Player = isPlayer ? "x" : "");
		return null;
	}

	// Whether its id is a copy of another's, or not an id at all.
	public bool HasBadId(DialogueRow row)
	{
		var problems = new DialogueProblemList();
		DialogueIds.Check(_worlds, Index, problems);
		foreach (DialogueProblem problem in problems.All)
		{
			if (problem.Row == row)
			{
				return true;
			}
		}
		return false;
	}

	// For a row whose id is a copy of another's, or not an id at all. Never for a
	// good one: its text, translations and lessons are keyed by it.
	public void ReplaceId(DialogueFile file, DialogueRow row)
	{
		Edit("New id", file, () => row.Id = "");
	}

	public string WhyNotRenameBranch(DialogueFile file, string from, string to)
	{
		return DialogueRename.WhyNotBranch(file.Document, from, to, ScriptUseIn(file));
	}

	// Both return why not, or null once done.
	public string RenameBranch(DialogueFile file, string from, string to)
	{
		string why = WhyNotRenameBranch(file, from, to);
		if (why == null)
		{
			Edit("Rename branch", file, () => DialogueRename.Branch(file.Document, file.Layout, from, to));
		}
		return why;
	}

	public string RenameGroup(DialogueFile file, string from, string to)
	{
		string why = DialogueRename.WhyNotGroup(file.Document, to);
		if (why == null)
		{
			Edit("Rename group", file, () => DialogueRename.Group(file.Document, file.Layout, from, to));
		}
		return why;
	}

	// ---- Rows ----------------------------------------------------------------------

	// Each returns why not, or null once done, and selects the row the writer goes
	// on with. Undoing goes back to the row they started from.

	// `at` is a place in the row's text: what follows it becomes the next paragraph.
	public string Split(DialogueFile file, DialogueRow row, int at)
	{
		string why = DialogueStructure.WhyNotSplit(row, at);
		if (why == null)
		{
			DialogueRow second = null;
			Edit("Split line", file, () => second = DialogueStructure.Split(row, at));
			Select(file, second);
		}
		return why;
	}

	public string AddAfter(DialogueFile file, DialogueRow row)
	{
		string why = DialogueStructure.WhyNotAddAfter(row);
		if (why == null)
		{
			DialogueRow added = null;
			Edit("Add line", file, () => added = DialogueStructure.AddAfter(row));
			Select(file, added);
		}
		return why;
	}

	public string WhyNotDeleteRow(DialogueFile file, DialogueRow row)
	{
		return DialogueStructure.WhyNotDelete(row, ScriptUseIn(file));
	}

	// What deleting the row would break that the writer should hear about first,
	// or null. Its text, and its id as a text key, simply go.
	public string DeleteBreaks(DialogueRow row)
	{
		return row.Id.Length > 0 && Index.MayBeUsedOutsideDialogue(row.Id)
			? $"The id '{row.Id}' is written in a script, resource or scene, which will no longer find it."
			: null;
	}

	public string DeleteRow(DialogueFile file, DialogueRow row)
	{
		string why = WhyNotDeleteRow(file, row);
		if (why == null)
		{
			DialogueRow next = null;
			Edit("Delete line", file, () => next = DialogueStructure.Delete(row, file.Layout));
			Select(file, next);
		}
		return why;
	}

	// ---- Flow ----------------------------------------------------------------------

	// `to` is the row's place among DialogueStructure.Siblings once moved. Keeps the
	// row selected.
	public string Move(DialogueFile file, DialogueRow row, int to)
	{
		string why = DialogueStructure.WhyNotMove(row, to);
		if (why == null)
		{
			Edit("Move line", file, () => DialogueStructure.Move(row, to));
			Select(file, row);
		}
		return why;
	}

	// Sets where a row leads: a branch for a choice or an opening, a group for a
	// paragraph's branch. Empty `to` ends the conversation there.
	public string Link(DialogueFile file, DialogueRow row, string to)
	{
		string why = DialogueStructure.WhyNotLink(row, to);
		if (why == null)
		{
			Edit(to.Length > 0 ? "Link" : "Unlink", file, () => DialogueStructure.Link(row, to));
		}
		return why;
	}

	public string WhyNotNewNode(DialogueFile file, EDialogueNode kind, string name)
	{
		return kind == EDialogueNode.Group ? DialogueRename.WhyNotGroup(file.Document, name) : DialogueRename.WhyNotBranch(file.Document, null, name, null);
	}

	// A new branch or group placed at (x, y) in the graph, and `from` (if any) led
	// to it, as one edit. Selects its row.
	// `pinned` are the other nodes' places to write in the same step, so that what
	// was laid out automatically stays where it was.
	public string NewNode(DialogueFile file, EDialogueNode kind, string name, DialogueRow from, double x, double y,
		IEnumerable<(string Node, double X, double Y)> pinned = null)
	{
		name = DialogueText.Clean(name);
		string why = WhyNotNewNode(file, kind, name);
		if (why == null)
		{
			DialogueRow made = null;
			Edit(kind == EDialogueNode.Group ? "New group" : "New branch", file, () =>
			{
				made = DialogueStructure.AddNode(file.Document, kind, name);
				if (from != null)
				{
					DialogueStructure.Link(from, name);
				}
				foreach ((string node, double px, double py) in pinned ?? Array.Empty<(string, double, double)>())
				{
					file.Layout.Set(node, px, py);
				}
				file.Layout.Set(kind == EDialogueNode.Group ? DialogueLayout.Group(name) : DialogueLayout.Branch(name), x, y);
			});
			Select(file, made);
		}
		return why;
	}

	// Writes where the graph's nodes are, by layout key. Touches only the layout.
	public void Place(DialogueFile file, IEnumerable<(string Node, double X, double Y)> nodes)
	{
		Edit("Move node", file, () =>
		{
			foreach ((string node, double x, double y) in nodes)
			{
				file.Layout.Set(node, x, y);
			}
		});
	}

	// Forgets every node's place, so the graph lays them all out afresh.
	public void Unplace(DialogueFile file)
	{
		Edit("Arrange", file, () =>
		{
			foreach (string node in new List<string>(file.Layout.Nodes))
			{
				file.Layout.Remove(node);
			}
		});
	}

	// ---- Shop lines and search --------------------------------------------------------

	// One keystroke in the shop-lines form: what the character says at `moment`,
	// written to its own `shop:` row, which is made or removed as needed.
	public void TypeShopLine(DialogueFile file, string moment, string text)
	{
		if ((DialogueShopLines.Find(file.Document, moment)?.Text ?? "") == DialogueText.Clean(text))
		{
			return;
		}
		Type("Edit shop line", file, (file.Document, ShopMoment.KeyPrefix + moment), () => DialogueShopLines.Set(file.Document, file.Layout, moment, text));
	}

	// The character whose compiled conversation is at `path`, relative to the repo
	// root (a res:// path without its scheme), or null.
	public DialogueFile CompiledTo(string path)
	{
		string full = Path.GetFullPath(Path.Combine(RepoRoot, path));
		return _files.Find(f => Path.GetFullPath(DialoguePaths.CompiledConversation(RepoRoot, f.World, f.Character)) == full);
	}

	// Every readable file of `world`, or of every world when it is null, by world
	// then name.
	public List<DialogueSearchHit> Search(string query, string world = null)
	{
		var documents = new List<DialogueDocument>();
		foreach (DialogueFile file in _files)
		{
			if (file.CanEdit && (world == null || file.World == world))
			{
				documents.Add(file.Document);
			}
		}
		return DialogueSearch.Find(documents, query);
	}

	Func<string, string> ScriptUseIn(DialogueFile file)
	{
		return branch => ScriptUse?.Invoke(file.World, file.Character, branch);
	}

	// ---- Characters ----------------------------------------------------------------

	// Why a new character cannot have this name, or null.
	public string WhyNotNew(string character)
	{
		if (!DialogueReader.IsCharacterName(character))
		{
			return "Use lowercase letters, digits and single underscores, starting with a letter.";
		}
		DialogueFile existing = _files.Find(f => f.Character == character);
		return existing != null ? $"{existing.World} already has a character called '{character}'. Names are shared by every world." : null;
	}

	// The character has no file until it is saved. It starts with one empty branch,
	// because one with nothing in it is an error.
	public DialogueFile New(string world, string character)
	{
		Commit();
		var file = new DialogueFile(RepoRoot, world, character);
		var document = new DialogueDocument(file.Path, world, character);
		document.Add(new DialogueRow { Key = "greeting" });
		file.Start(document);
		Insert(file);
		Check();
		Changed?.Invoke();
		Select(file);
		return file;
	}

	// Removes a character for good: its rows, layout and compiled conversation. It
	// is not undoable. Ask DialogueReferences first; whatever points at it breaks.
	// Returns what went wrong, or null.
	public string Delete(DialogueFile file)
	{
		Commit();
		try
		{
			foreach (string path in new[] { file.Path, file.LayoutPath, DialoguePaths.CompiledConversation(RepoRoot, file.World, file.Character) })
			{
				File.Delete(path);
			}
		}
		// The folder may not exist yet either.
		catch (DirectoryNotFoundException)
		{
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return e.Message;
		}
		Drop(file);
		// Its text and variables are still in the files it shares. With something
		// unsaved, those wait for the next save.
		if (!HasUnsaved)
		{
			Compile(new DialogueSaveResult());
		}
		else
		{
			Check();
		}
		Changed?.Invoke();
		return null;
	}

	void Insert(DialogueFile file)
	{
		int at = _files.FindIndex(f => string.CompareOrdinal(f.World, file.World) > 0
			|| (f.World == file.World && string.CompareOrdinal(f.Path, file.Path) > 0));
		_files.Insert(at < 0 ? _files.Count : at, file);
		SyncDocuments(file.World);
	}

	void Drop(DialogueFile file)
	{
		History.Forget(file);
		_files.Remove(file);
		SyncDocuments(file.World);
		if (SelectedFile == file)
		{
			Select(_files.Find(f => f.World == file.World));
		}
	}

	void AddFromDisk(string world, string character)
	{
		var file = new DialogueFile(RepoRoot, world, character);
		file.Read();
		Insert(file);
	}

	// A world's documents are its files' documents, in the same order.
	void SyncDocuments(string world)
	{
		List<DialogueDocument> documents = _worlds.Find(w => w.Name == world).Documents;
		documents.Clear();
		foreach (DialogueFile file in _files)
		{
			if (file.World == world && file.Document != null)
			{
				documents.Add(file.Document);
			}
		}
	}

	// ---- Disk ----------------------------------------------------------------------

	// Saves every unsaved character, then compiles, so the compiled files never hold
	// something the dialogue files don't.
	public DialogueSaveResult Save()
	{
		Commit();
		var result = new DialogueSaveResult { Conflicts = TakeDiskChanges() };
		if (result.Conflicts.Count > 0)
		{
			return result;
		}
		var problems = new DialogueProblemList();
		foreach (DialogueFile file in _files)
		{
			if (file.IsUnsaved && file.Save(problems))
			{
				result.Saved.Add(file);
			}
		}
		if (problems.Errors > 0)
		{
			result.Blockers.AddRange(problems.All);
			Check();
		}
		else
		{
			Compile(result);
		}
		Changed?.Invoke();
		return result;
	}

	void Compile(DialogueSaveResult result)
	{
		Check();
		if (Problems.Errors == 0)
		{
			DialogueCompiler.Emit(Compilation, Index, RepoRoot);
			result.Written = DialogueCompiler.Write(Compilation);
		}
		result.Compiled = Problems.Errors == 0;
		foreach (DialogueProblem problem in Problems.All)
		{
			if (problem.IsError)
			{
				result.Blockers.Add(problem);
			}
		}
	}

	// Picks up characters another program added or removed, and returns those it
	// changed, for the writer to choose between Reload and KeepMine. Cheap enough to
	// call every second or two.
	public List<DialogueFile> TakeDiskChanges()
	{
		var changed = new List<DialogueFile>();
		var dropped = new List<DialogueFile>();
		foreach (DialogueFile file in _files)
		{
			if (!file.HasChangedOnDisk())
			{
				continue;
			}
			if (file.IsOnDisk)
			{
				changed.Add(file);
			}
			else if (file.IsUnsaved)
			{
				// Its rows now exist only here, and the next save writes them back.
				file.KeepOverDisk();
			}
			else
			{
				dropped.Add(file);
			}
		}
		dropped.ForEach(Drop);
		bool added = false;
		foreach (string name in DialogueReader.WorldNames(RepoRoot, new DialogueProblemList()))
		{
			if (!_worlds.Exists(w => w.Name == name))
			{
				_worlds.Add(new DialogueWorld { Name = name });
				_worlds.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
				added = true;
			}
		}
		foreach (DialogueWorld world in _worlds)
		{
			foreach (string path in DialogueReader.FilesOf(RepoRoot, world.Name))
			{
				if (FindFile(path) != null)
				{
					continue;
				}
				AddFromDisk(world.Name, Path.GetFileNameWithoutExtension(path));
				DialogueFile file = FindFile(path);
				AssignIds(file);
				file.UpdateUnsaved();
				added = true;
			}
		}
		if (added || dropped.Count > 0)
		{
			Check();
			Changed?.Invoke();
		}
		return changed;
	}

	// Replaces what is open with what is on disk. Undo brings it back.
	public void Reload(DialogueFile file)
	{
		Commit();
		string selected = file == SelectedFile ? SelectedRow?.Id : null;
		if (file.CanEdit)
		{
			History.Begin("Reload", file, SelectedIn(file));
		}
		if (!file.Read())
		{
			History.Forget(file);
			SyncDocuments(file.World);
		}
		if (file.CanEdit)
		{
			AssignIds(file);
		}
		History.Commit();
		if (!file.CanEdit)
		{
			History.Forget(file);
		}
		file.UpdateUnsaved();
		Check();
		KeepSelectionValid(selected);
		Changed?.Invoke();
	}

	// Ignores what is on disk, and overwrites it on the next save.
	public void KeepMine(DialogueFile file)
	{
		file.KeepOverDisk();
		Changed?.Invoke();
	}

	// Everything a cell can name, with the slow first question already asked. Can run
	// on another thread; hand the result to UseIndex.
	public static DialogueNameIndex MakeIndex(string repoRoot, DialogueProblemList problems)
	{
		var index = new DialogueNameIndex(repoRoot, problems);
		index.MayBeUsedOutsideDialogue("");
		return index;
	}

	// After files outside the dialogue may have changed.
	public void UseIndex(DialogueNameIndex index, DialogueProblemList problems)
	{
		Index = index;
		_indexProblems = problems;
		Check();
		Changed?.Invoke();
	}

	// ---- Checking --------------------------------------------------------------------

	void Check()
	{
		var problems = new DialogueProblemList();
		problems.Add(_worldProblems);
		problems.Add(_indexProblems);
		foreach (DialogueFile file in _files)
		{
			problems.Add(file.ReadProblems);
		}
		Compilation = DialogueCompiler.Check(_worlds, Index, problems, _limits);
	}

	void AssignIds(DialogueFile file)
	{
		if (!file.CanEdit)
		{
			return;
		}
		foreach (DialogueRow row in file.Document.Rows)
		{
			if (row.Id.Length == 0 && DialogueIds.IsNeeded(row))
			{
				DialogueIds.AssignMissing(file.Document, DialogueIds.Taken(_worlds, Index));
				return;
			}
		}
	}

	void KeepSelectionValid(string id = null)
	{
		if (SelectedRow == null || SelectedRow.Document != SelectedFile.Document || SelectedFile.Document == null)
		{
			DialogueRow same = null;
			foreach (DialogueRow row in SelectedFile?.Document?.Rows ?? Array.Empty<DialogueRow>())
			{
				if (same == null && !string.IsNullOrEmpty(id) && row.Id == id)
				{
					same = row;
				}
			}
			Select(SelectedFile, same);
		}
	}
}
