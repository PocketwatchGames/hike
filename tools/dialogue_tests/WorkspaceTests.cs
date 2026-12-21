using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static TestTree;

// The dialogue tool's document: editing, undo, renaming, saving, and other
// programs writing the same files.
static class WorkspaceTests
{
	static readonly string[] Sample =
	{
		Row("greeting", "Hi.", id: "guard_1", name: "Bob", language: "scritch"),
		Row("", "Yes?", id: "guard_2", to: "ask"),
		Row("ask", "Who?", id: "guard_3", player: true, to: "who"),
		Row("ask", "Bye.", id: "guard_4", player: true, to: "greeting"),
		Row("who", "Me.", id: "guard_5", to: "ask"),
	};

	static DialogueWorkspace Open(TestTree tree)
	{
		return DialogueWorkspace.Open(tree.Root, DialogueLimits.Default, 100);
	}

	static DialogueWorkspace OpenSample(out TestTree tree, out DialogueFile guard)
	{
		tree = new TestTree();
		tree.Guard(Sample);
		DialogueWorkspace workspace = Open(tree);
		guard = workspace.Files[0];
		workspace.Select(guard);
		return workspace;
	}

	static string TextOf(DialogueFile file)
	{
		return DialogueWriter.Write(file.Document);
	}

	static readonly string SampleText = Header + "\n" + string.Join("\n", Sample) + "\n";

	static Dictionary<string, (DateTime, string)> Everything(string root)
	{
		return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
			.ToDictionary(p => p, p => (File.GetLastWriteTimeUtc(p), Convert.ToBase64String(File.ReadAllBytes(p))));
	}

	static void SameFiles(Dictionary<string, (DateTime, string)> before, string root, string what)
	{
		Dictionary<string, (DateTime, string)> after = Everything(root);
		List<string> different = after.Keys.Union(before.Keys).Where(p => !before.TryGetValue(p, out var b) || !after.TryGetValue(p, out var a) || a != b).ToList();
		Check.True(different.Count == 0, $"{what} changed {string.Join(", ", different)}");
	}

	// ---- Undo --------------------------------------------------------------------

	public static void UndoPutsEveryKindOfChangeBack()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		DialogueRow second = guard.Document.Rows[1];
		workspace.Edit("text", guard, () => second.Text = "No?");
		workspace.Edit("move", guard, () => guard.Document.Move(second, 3));
		workspace.Edit("remove", guard, () => guard.Document.Remove(second));
		workspace.Edit("insert", guard, () => guard.Document.Insert(1, new DialogueRow { Text = "New." }));
		workspace.Edit("extra", guard, () => second = guard.Document.Rows[1]);
		workspace.Edit("layout", guard, () => guard.Layout.Set(DialogueLayout.Branch("who"), 3, 4));
		string end = TextOf(guard);
		Check.True(workspace.HasUnsaved, "unsaved after editing");
		for (int i = 0; i < 5; i++)
		{
			workspace.Undo();
		}
		Check.True(workspace.History.NextUndo == null, "an edit that changed nothing is not a step");
		Check.Equal(SampleText, TextOf(guard), "after undoing everything");
		Check.True(!workspace.HasUnsaved && guard.Layout.Nodes.Count == 0, "nothing unsaved once undone");
		Check.Equal("Yes?", guard.Document.Rows[1].Text, "the row is back");
		for (int i = 0; i < 5; i++)
		{
			workspace.Redo();
		}
		Check.Equal(end, TextOf(guard), "after redoing everything, new ids included");
		Check.Equal(1, guard.Layout.Nodes.Count, "layout redone");
		workspace.Undo();
		workspace.Edit("other", guard, () => guard.Document.Rows[0].Text = "Ho.");
		Check.True(workspace.History.NextRedo == null, "a new edit drops what was undone");
	}

	public static void ARunOfTypingIsOneStep()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		DialogueRow row = guard.Document.Rows[0];
		int changes = 0;
		workspace.Changed += () => changes++;
		foreach (string text in new[] { "H", "Ho", "Ho " , "Ho t" })
		{
			workspace.Type("Edit text", guard, (row, EDialogueColumn.Text), () => row.Text = text);
		}
		Check.Equal(4, changes, "every keystroke reaches the other views");
		Check.Equal("Ho t", row.Text, "text applies as it is typed");
		workspace.Type("Edit notes", guard, (row, EDialogueColumn.Notes), () => row.Notes = "n");
		workspace.Undo();
		Check.Equal("Ho t|", row.Text + "|" + row.Notes, "typing elsewhere is another step");
		workspace.Undo();
		Check.Equal("Hi.", row.Text, "the whole run undone");
		workspace.Type("Edit text", guard, (row, EDialogueColumn.Text), () => row.Text = "x");
		workspace.Type("Edit text", guard, (row, EDialogueColumn.Text), () => row.Text = "Hi.");
		workspace.Commit();
		Check.True(workspace.History.NextUndo == null, "typed back to what it was");
	}

	public static void UndoShowsWhatItChanged()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		DialogueFile other = workspace.New(World, "other");
		DialogueRow changed = guard.Document.Rows[3];
		workspace.Edit("text", guard, () => changed.Text = "Off with you.");
		workspace.Undo();
		Check.True(workspace.SelectedFile == guard && workspace.SelectedRow == changed, "an edit made from elsewhere shows what it changed");
		workspace.Edit("goto", guard, () => guard.Document.Rows[1].Goto = "");
		workspace.Select(other);
		workspace.Undo();
		Check.True(workspace.SelectedFile == guard && workspace.SelectedRow == changed, "else the row it was made from");
		workspace.Edit("remove", guard, () => guard.Document.Remove(changed));
		Check.True(workspace.SelectedRow == guard.Document.Rows[0], "a removed row is not left selected");
		workspace.Undo();
		Check.True(workspace.SelectedRow == changed, "the row that came back is selected");
	}

	public static void ANewLineGetsItsIdInTheSameStep()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		workspace.Edit("add", guard, () => guard.Document.Insert(1, new DialogueRow { Text = "New." }));
		string id = guard.Document.Rows[1].Id;
		Check.True(id.StartsWith("guard_") && id.Length == 12, $"id <{id}>");
		workspace.Save();
		workspace.Undo();
		workspace.Redo();
		Check.Equal(id, guard.Document.Rows[1].Id, "id after undo and redo");
		workspace.Edit("copy", guard, () => guard.Document.Rows[1].Id = "guard_1");
		Check.Equal(1, workspace.Problems.Errors, "a copied id is an error");
		workspace.ReplaceId(guard, guard.Document.Rows[1]);
		Check.Equal(0, workspace.Problems.Errors, "and a new one fixes it");
		Check.True(guard.Document.Rows[1].Id.Length > 0, "a new id");
	}

	// ---- Renaming ------------------------------------------------------------------

	public static void RenamingABranchMovesEverythingThatNamesIt()
	{
		using var tree = new TestTree();
		tree.Guard(Row("entry", to: "who"), Row("who", "Me.", id: "guard_1", to: "who"), Row("who", "Who?", id: "guard_2", player: true, to: "who"));
		tree.Write($"resources/data/worlds/{World}/conversations/guard.layout.json", "{\n  \"branch:who\": [1, 2],\n  \"group:who\": [3, 4]\n}\n");
		DialogueWorkspace workspace = Open(tree);
		DialogueFile guard = workspace.Files[0];
		string before = TextOf(guard);
		Check.Equal(null, workspace.RenameBranch(guard, "who", " me "), "refusal");
		Check.Equal(Header + "\n" + string.Join("\n", Row("entry", to: "me"), Row("me", "Me.", id: "guard_1", to: "who"), Row("who", "Who?", id: "guard_2", player: true, to: "me")) + "\n",
			TextOf(guard), "the group of the same name, and the branch's goto to it, stay");
		Check.Equal("branch:me group:who", string.Join(" ", guard.Layout.Nodes), "layout");
		Check.Equal(null, workspace.RenameGroup(guard, "who", "ask"), "refusal");
		Check.Equal(Header + "\n" + string.Join("\n", Row("entry", to: "me"), Row("me", "Me.", id: "guard_1", to: "ask"), Row("ask", "Who?", id: "guard_2", player: true, to: "me")) + "\n",
			TextOf(guard), "group renamed");
		Check.Equal("branch:me group:ask", string.Join(" ", guard.Layout.Nodes), "layout");
		Check.Equal(0, workspace.Problems.Errors, "errors");
		workspace.Undo();
		workspace.Undo();
		Check.Equal(before + "branch:who group:who", TextOf(guard) + string.Join(" ", guard.Layout.Nodes), "undone, layout too");
	}

	public static void SomeNamesAreRefused()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		workspace.ScriptUse = (world, character, branch) => (world, character, branch) == (World, "guard", "who") ? "SomeScript.TalkWho" : null;
		void Refused(string why, string message)
		{
			Check.True(why != null && why.Contains(message), $"expected '{message}', got '{why}'");
			Check.Equal(SampleText, TextOf(guard), "the file");
		}
		Refused(workspace.RenameBranch(guard, "who", "me"), "SomeScript.TalkWho");
		DialogueRow who = guard.Document.Rows[4];
		foreach (string key in new[] { "me", "", "entry", "shop:greet_trade" })
		{
			Refused(workspace.SetKey(guard, who, key), "SomeScript.TalkWho");
		}
		Refused(workspace.SetPlayer(guard, who, true), "SomeScript.TalkWho");
		Refused(workspace.RenameBranch(guard, "greeting", "who"), "already a branch");
		Refused(workspace.RenameBranch(guard, "greeting", " "), "Type a name");
		Refused(workspace.RenameBranch(guard, "greeting", "Entry"), "opening");
		Refused(workspace.RenameGroup(guard, "ask", "shop:x"), "shop line");
		Check.Equal(null, workspace.RenameGroup(guard, "ask", "who"), "a group may share a branch's name");
	}

	// The key cell of the row that declares a branch is its name; anywhere else it
	// says what this one row belongs to.
	public static void SettingAKey()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		Check.Equal(null, workspace.SetKey(guard, guard.Document.Rows[0], "hello"), "refusal");
		Check.Equal("hello hello", guard.Document.Rows[0].Key + " " + guard.Document.Rows[3].Goto, "renamed");
		Check.Equal(null, workspace.SetKey(guard, guard.Document.Rows[1], "second"), "refusal");
		Check.Equal("hello second", guard.Document.Rows[3].Goto + " " + workspace.CharacterOf(guard).Branches[1].Name, "a line made a branch of its own");
		Check.Equal(null, workspace.SetKey(guard, guard.Document.Rows[3], "leave"), "refusal");
		Check.Equal("ask leave", guard.Document.Rows[2].Key + " " + guard.Document.Rows[3].Key, "one choice moved to another group");
		workspace.Edit("copy", guard, () => guard.Document.Rows[4].Key = "hello");
		Check.Equal(null, workspace.SetKey(guard, guard.Document.Rows[4], "who"), "refusal");
		Check.Equal("hello", guard.Document.Rows[3].Goto, "nothing follows a second branch of the same name");
	}

	// ---- Where a value belongs -------------------------------------------------------

	public static void ABranchsValuesAreFoundFromAnyOfItsRows()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		IReadOnlyList<DialogueRow> rows = guard.Document.Rows;
		void Home(int row, EDialogueColumn column, int expected)
		{
			Check.Equal(expected, rows.ToList().IndexOf(DialogueFields.Home(rows[row], column)), $"home of {column} on row {row}");
		}
		Home(0, EDialogueColumn.Goto, 1);
		Home(1, EDialogueColumn.Goto, 1);
		Home(1, EDialogueColumn.Language, 0);
		Home(1, EDialogueColumn.Options, 0);
		Home(1, EDialogueColumn.Text, 1);
		Home(3, EDialogueColumn.Language, 3);
		Home(4, EDialogueColumn.Language, 4);
		Home(4, EDialogueColumn.Name, 0);
		Home(4, EDialogueColumn.Description, 0);
		workspace.Edit("second", guard, () => rows[1].Language = "common");
		Home(1, EDialogueColumn.Language, 1);
		Check.Equal(1, workspace.Problems.Errors, "two languages on one branch");
	}

	public static void ARowSaysWhatItIsAndWhereItCanGo()
	{
		using var tree = new TestTree();
		tree.Guard(Sample.Concat(new[] { Row("entry", to: "who"), Row("shop:greet_trade", "Buy."), Row(notes: "later") }).ToArray());
		DialogueDocument guard = Open(tree).Files[0].Document;
		Check.Equal("Paragraph 1 of 'greeting', Paragraph 2 of 'greeting', Choice in 'ask', Choice in 'ask', Paragraph 1 of 'who', Opening, Shop line 'greet_trade', No dialogue",
			string.Join(", ", guard.Rows.Select(DialogueFields.Describe)), "rows");
		string Destinations(int row) => string.Join(" ", DialogueFields.Destinations(guard.Rows[row]).Select(n => n.Text));
		Check.Equal("ask, greeting who, greeting who", $"{Destinations(1)}, {Destinations(2)}, {Destinations(5)}", "destinations");
	}

	public static void OptionsAreSetOneAtATime()
	{
		string options = DialogueFields.WithOption("Undismissable; other", "scripted", true);
		Check.Equal("Undismissable;other;scripted", options, "added");
		Check.True(DialogueFields.HasOption(options, "undismissable") && !DialogueFields.HasOption(options, "script"), "read");
		Check.Equal("other;scripted", DialogueFields.WithOption(options, "undismissable", false), "removed");
	}

	// ---- Saving ------------------------------------------------------------------------

	public static void SavingWithNothingChangedWritesNothing()
	{
		using var tree = new TestTree();
		tree.Guard(Sample);
		tree.Character("everything", CompilerTests.Everything);
		DialogueWorkspace first = Open(tree);
		Check.True(first.Save().Compiled, "first save compiles");
		Dictionary<string, (DateTime, string)> before = Everything(tree.Root);
		DialogueWorkspace workspace = Open(tree);
		foreach (DialogueFile file in workspace.Files)
		{
			foreach (DialogueRow row in file.Document.Rows)
			{
				workspace.Select(file, row);
			}
		}
		DialogueSaveResult result = workspace.Save();
		Check.Equal("True 0 0", $"{result.Compiled} {result.Saved.Count} {result.Written}", "save");
		SameFiles(before, tree.Root, "saving nothing");
	}

	public static void SaveWritesOneFileAndCompiles()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		tree.Write($"resources/data/worlds/{World}/conversations/mood.tsv", "mood\t" + Header + "\tvoiced\nsad\t" + Row("a", "Hi.", id: "mood_1") + "\tyes\n");
		workspace.TakeDiskChanges();
		DialogueFile mood = workspace.Files[1];
		workspace.Edit("text", mood, () => mood.Document.Rows[0].Text = "Ho.");
		workspace.Edit("layout", guard, () => guard.Layout.Set("branch:who", 1, 2));
		DialogueSaveResult result = workspace.Save();
		Check.Equal("guard mood", string.Join(" ", result.Saved.Select(f => f.Character)), "saved");
		Check.True(result.Compiled && !workspace.HasUnsaved, "compiled, nothing unsaved");
		Check.Equal("mood\t" + Header + "\tvoiced\nsad\t" + Row("a", "Ho.", id: "mood_1") + "\tyes\n", File.ReadAllText(mood.Path), "unknown columns survive");
		Check.Equal(SampleText, File.ReadAllText(guard.Path), "moving a node leaves the dialogue alone");
		Check.Equal("{\n  \"branch:who\": [1, 2]\n}\n", File.ReadAllText(guard.LayoutPath), "layout");
		Check.True(File.ReadAllText(DialoguePaths.CompiledStrings(tree.Root, World)).Contains("mood_1\tHo.\n"), "compiled text");
		Check.True(File.Exists(DialoguePaths.CompiledConversation(tree.Root, World, "mood")), "compiled conversation");
	}

	public static void AnErrorAnywhereSavesButDoesNotCompile()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		tree.Character("other", Row("a", "Hi.", id: "other_1", to: "nowhere"));
		workspace.TakeDiskChanges();
		workspace.Edit("text", guard, () => guard.Document.Rows[0].Text = "Ho.");
		DialogueSaveResult result = workspace.Save();
		Check.True(File.ReadAllText(guard.Path).Contains("Ho."), "saved");
		Check.Equal("False other.tsv:2", $"{result.Compiled} {result.Blockers.Single().Where}", "what blocks the compile");
		Check.True(!File.Exists(DialoguePaths.CompiledConversation(tree.Root, World, "guard")), "nothing compiled");
	}

	public static void AFileThatCannotBeWrittenStaysUnsaved()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		workspace.Edit("text", guard, () => guard.Document.Rows[0].Text = "Ho.");
		using (new FileStream(guard.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
		{
			DialogueSaveResult result = workspace.Save();
			Check.Equal("False 1 True", $"{result.Compiled} {result.Blockers.Count} {guard.IsUnsaved}", "save");
		}
		Check.True(workspace.Save().Compiled && !guard.IsUnsaved, "saved once it can be");
	}

	public static void AHandEditedFileGetsItsIdsWhenSaved()
	{
		using var tree = new TestTree();
		tree.Guard(Row("a", "Hi."));
		DialogueWorkspace workspace = Open(tree);
		Check.True(workspace.Files[0].IsUnsaved, "ids to save");
		workspace.Save();
		Check.True(File.ReadAllText(workspace.Files[0].Path).Contains("\nguard_"), "id in the file");
	}

	public static void AFileWithAReadingErrorIsNotTouched()
	{
		using var tree = new TestTree();
		tree.Guard(Row("a", "Two\tparts.", id: "guard_1"));
		tree.Character("Bad", Row("a", "Hi."));
		DialogueWorkspace workspace = Open(tree);
		Check.Equal(2, workspace.Files.Count, "both are listed");
		Check.True(!workspace.Files[0].CanEdit && !workspace.Files[1].CanEdit && !workspace.HasUnsaved, "neither can be edited");
		Dictionary<string, (DateTime, string)> before = Everything(tree.Root);
		Check.True(!workspace.Save().Compiled, "nothing compiles");
		SameFiles(before, tree.Root, "saving");
		File.Delete(workspace.Files[0].Path);
		tree.Guard(Sample);
		foreach (DialogueFile file in workspace.TakeDiskChanges())
		{
			workspace.Reload(file);
		}
		Check.True(workspace.Files.Single().CanEdit && workspace.Problems.Errors == 0, "fixed by hand and reloaded");
	}

	// ---- Other programs ---------------------------------------------------------------

	public static void AFileChangedOutsideIsReloadedOrKept()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		workspace.Select(guard, guard.Document.Rows[3]);
		workspace.Edit("text", guard, () => guard.Document.Rows[0].Text = "Mine.");
		string mine = TextOf(guard);
		string theirs = SampleText.Replace("Yes?", "Theirs?");
		File.WriteAllText(guard.Path, theirs);
		Check.Equal(guard, workspace.Save().Conflicts.Single(), "a save finds it");
		Check.Equal(theirs, File.ReadAllText(guard.Path), "and writes nothing");

		workspace.Reload(guard);
		Check.Equal(theirs, TextOf(guard), "reloaded");
		Check.True(!guard.IsUnsaved && workspace.TakeDiskChanges().Count == 0, "nothing left to say");
		Check.Equal("guard_4", workspace.SelectedRow.Id, "the same row is selected");
		workspace.Undo();
		Check.Equal(mine, TextOf(guard), "undoing the reload");
		Check.True(guard.IsUnsaved, "which is unsaved again");

		File.WriteAllText(guard.Path, SampleText);
		workspace.KeepMine(workspace.TakeDiskChanges().Single());
		Check.Equal(0, workspace.TakeDiskChanges().Count, "asked once");
		Check.True(workspace.Save().Compiled, "save");
		Check.Equal(mine, File.ReadAllText(guard.Path), "mine written over it");
	}

	public static void FilesComeAndGo()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		tree.Character("abbot", Row("a", "Hi.", id: "abbot_1"));
		tree.Write("resources/data/worlds/another/conversations/cook.tsv", Header + "\n" + Row("a", "Hi.", id: "cook_1") + "\n");
		Check.Equal(0, workspace.TakeDiskChanges().Count, "nothing to ask");
		Check.Equal("cook abbot guard", string.Join(" ", workspace.Files.Select(f => f.Character)), "added in order");
		Check.Equal("cook abbot guard", string.Join(" ", workspace.Compilation.Characters.Select(c => c.Name)), "and checked in the build's order");
		File.Delete(guard.Path);
		File.Delete(tree.PathOf("abbot"));
		workspace.Edit("text", guard, () => guard.Document.Rows[0].Text = "Ho.");
		workspace.TakeDiskChanges();
		Check.Equal("cook guard", string.Join(" ", workspace.Files.Select(f => f.Character)), "one with unsaved edits stays");
		workspace.Save();
		Check.True(File.Exists(guard.Path), "and is written back");
	}

	// ---- Characters ------------------------------------------------------------------------

	public static void NewAndDeletedCharacters()
	{
		DialogueWorkspace workspace = OpenSample(out TestTree tree, out DialogueFile guard);
		using TestTree _ = tree;
		foreach (string name in new[] { "", "Cook", "cook ", "guard" })
		{
			Check.True(workspace.WhyNotNew(name) != null, $"'{name}' is refused");
		}
		Check.Equal(null, workspace.WhyNotNew("cook"), "refusal");
		DialogueFile cook = workspace.New(World, "cook");
		Check.True(workspace.SelectedFile == cook && cook.IsUnsaved && !cook.IsOnDisk && workspace.Problems.Errors == 0, "a new character");
		workspace.Save();
		string compiled = DialoguePaths.CompiledConversation(tree.Root, World, "cook");
		Check.True(cook.IsOnDisk && File.Exists(compiled), "saved and compiled");

		Check.Equal(0, DialogueReferences.To(tree.Root, World, "cook").Count, "references");
		tree.Write("resources/npcs/a.tres", $"path=\"res://resources/data/worlds/{World}/conversations/cook_conversation.tres\"");
		Check.Equal("resources/npcs/a.tres", string.Join(" ", DialogueReferences.To(tree.Root, World, "cook")), "references");
		File.WriteAllText(compiled, "[gd_resource uid=\"uid://cook\"]\n");
		tree.Write("resources/npcs/a.tres", "uid=\"uid://cook\"");
		Check.Equal("resources/npcs/a.tres", string.Join(" ", DialogueReferences.To(tree.Root, World, "cook")), "references by uid");

		cook.Layout.Set("branch:greeting", 1, 1);
		workspace.Edit("text", cook, () => cook.Document.Rows[0].Text = "Soup.");
		workspace.Save();
		Check.True(File.Exists(cook.LayoutPath), "layout");
		workspace.Select(cook);
		Check.Equal(null, workspace.Delete(cook), "refusal");
		Check.True(!File.Exists(cook.Path) && !File.Exists(cook.LayoutPath) && !File.Exists(compiled), "all three files are gone");
		Check.True(!File.ReadAllText(DialoguePaths.CompiledStrings(tree.Root, World)).Contains("Soup."), "its text too");
		Check.True(workspace.SelectedFile == guard && workspace.History.NextUndo == null, "nothing left of it");
	}

	// ---- Pickers -----------------------------------------------------------------------------

	public static void PickersOfferWhatACellCanName()
	{
		using var tree = new TestTree();
		tree.Resource("data/worlds/another/items/key.tres", "ItemData");
		tree.Resource($"data/worlds/{World}/items/coin.tres", "ItemData");
		tree.Guard(Row("a", "Hi.", id: "guard_1", complete: "npcvar:met=true;npcvar:count+=1"));
		DialogueWorkspace workspace = Open(tree);
		string Names(ECommandParameter type) => string.Join(" ", workspace.Names(workspace.Files[0], type).Select(n => n.Text));
		Check.Equal("coin lantern", Names(ECommandParameter.Item), "items, not another world's");
		Check.Equal("common scritch", Names(ECommandParameter.Language), "languages by id");
		Check.Equal("find_man", Names(ECommandParameter.Quest), "quests");
		Check.Equal("trait_chef", Names(ECommandParameter.StatusEffect), "status effects");
		Check.Equal("swamp", Names(ECommandParameter.Region), "regions");
		Check.Equal("goblin", Names(ECommandParameter.Bestiary), "species");
		Check.Equal("bridge_down", Names(ECommandParameter.Variable), "variables");
		Check.Equal("count met", Names(ECommandParameter.SpeakerVariable), "the speaker's own");
		Check.Equal("is_night", Names(ECommandParameter.ConditionFile), "conditions");
		Check.Equal("", Names(ECommandParameter.Placement), "placements");
		foreach (ECommandParameter type in Enum.GetValues<ECommandParameter>())
		{
			foreach (DialogueName name in workspace.Index.Names(type, World))
			{
				Check.True(type == ECommandParameter.Variable || workspace.Index.Find(type, World, name.Text) != null, $"{type} '{name.Text}' resolves");
			}
		}
		Check.Equal(CommandRegistry.ForClass("OpenShopAction").Template,
			workspace.Index.Names(ECommandParameter.ActionFile, World).Find(n => n.Text == "open_shop").Description, "an action file says what it does");
	}
}
