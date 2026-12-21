using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;

// Drives the real dialogue editor over every existing conversation, on a scratch
// copy of the project's data. Started by the `dialogue_check` cvar from Main._Ready.
//
// On every row it types in every box with real key events, sees the row change, and
// undoes it; then it saves and sees that not one file did. The rest of the screen
// (pickers, renaming, saving, new and deleted characters, files changed on disk) it
// goes through once.
//
// Run windowed with a folder as the value, it also saves pictures of the screen
// there. Headless has no layout to look at.
public sealed class DialogueCheck
{
	const string Tag = "[dialogue_check]";
	// A box's typed text reaches the row, and the row the other views, in deferred
	// calls that may straddle a frame.
	const int SettleFrames = 1;

	// What the dialogue model reads. Resources that name nothing are copied too:
	// deleting a character looks for its conversation in all of them.
	static readonly (string Folder, string[] Patterns)[] Copied =
	{
		("resources", new[] { "*.tres", "*.tsv", "*.json" }),
		("scripts", new[] { "*.cs", "*.cs.uid" }),
		("scenes", new[] { "*.tscn" }),
	};

	readonly SceneTree _tree;
	readonly string _pictures;
	readonly string _root = Path.Combine(Path.GetTempPath(), "hike_dialogue_check_" + Guid.NewGuid().ToString("N"));
	DialogueEditor _editor;
	int _failures;
	int _boxes;

	DialogueWorkspace Workspace => _editor.Workspace;
	Viewport Screen => _editor.GetViewport();

	DialogueCheck(SceneTree tree, string pictures)
	{
		_tree = tree;
		_pictures = pictures;
	}

	// `pictures` is a folder, or "1" for none.
	public static async Task RunAndQuit(SceneTree tree, Node parent, PackedScene editorScene, string pictures)
	{
		var check = new DialogueCheck(tree, Directory.Exists(pictures) ? pictures : null);
		try
		{
			await check.Run(parent, editorScene);
		}
		catch (Exception e)
		{
			check.Fail(e.ToString());
		}
		finally
		{
			check._editor?.Free();
			Directory.Delete(check._root, true);
		}
		GD.Print(check._failures == 0 ? $"{Tag} ok" : $"{Tag} {check._failures} failures");
		tree.Quit(check._failures == 0 ? 0 : 1);
	}

	async Task Run(Node parent, PackedScene editorScene)
	{
		var clock = Stopwatch.StartNew();
		string source = ProjectSettings.GlobalizePath("res://");
		foreach ((string folder, string[] patterns) in Copied)
		{
			foreach (string pattern in patterns)
			{
				foreach (string path in Directory.EnumerateFiles(Path.Combine(source, folder), pattern, SearchOption.AllDirectories))
				{
					string copy = Path.Combine(_root, Path.GetRelativePath(source, path));
					Directory.CreateDirectory(Path.GetDirectoryName(copy));
					File.Copy(path, copy);
				}
			}
		}
		GD.Print($"{Tag} copied the data in {clock.ElapsedMilliseconds}ms");
		clock.Restart();
		_editor = editorScene.Instantiate<DialogueEditor>();
		_editor.RepoRoot = _root;
		parent.AddChild(_editor);
		while (Workspace == null)
		{
			await Frame();
		}
		await Settle();
		GD.Print($"{Tag} opened {Workspace.Files.Count} characters in {clock.ElapsedMilliseconds}ms");
		await Picture("open");
		await Focus(_editor.inspector.plainFields[^1].line);
		await Picture("inspector_end");

		Dictionary<string, (DateTime, string)> before = Everything();
		int rows = 0;
		foreach (DialogueFile file in new List<DialogueFile>(Workspace.Files))
		{
			await SelectCharacter(file);
			for (int i = 0; i < file.Document.Rows.Count; i++)
			{
				_editor.rowList.tree.GetRoot().GetChild(i).Select(0);
				await Settle();
				await CheckRow(file, file.Document.Rows[i]);
				rows++;
			}
		}
		Expect(!Workspace.HasUnsaved, "undoing every edit left something unsaved");
		await Press(Key.S, ctrl: true);
		Expect(_editor.status.Text == "Nothing to save", $"saving with nothing changed said '{_editor.status.Text}'");
		ExpectChanged(before, "saving with nothing changed");
		GD.Print($"{Tag} typed in {_boxes} boxes on {rows} rows, and saving wrote nothing ({clock.ElapsedMilliseconds}ms)");

		await CheckPickers();
		await CheckRenaming();
		await CheckSaving();
		await CheckDisk();
		await CheckCharacters();
		await CheckLeaving();
		GD.Print($"{Tag} finished in {clock.ElapsedMilliseconds}ms");
	}

	// ---- Every column of every row -----------------------------------------------------

	async Task CheckRow(DialogueFile file, DialogueRow row)
	{
		DialogueInspector inspector = _editor.inspector;
		Expect(Workspace.SelectedRow == row, $"{row.Where} was not selected");
		Expect(inspector.idBox.Text == row.Id, $"{row.Where} shows the id '{inspector.idBox.Text}'");
		Expect(inspector.playerBox.ButtonPressed == row.IsPlayer, $"{row.Where} shows the wrong speaker");
		string was = DialogueWriter.Write(file.Document);

		foreach (DialogueField field in new List<DialogueField>(inspector.plainFields) { inspector.gotoField, inspector.languageField })
		{
			await CheckBox(row, field.column, field.line != null ? field.line : field.area, was);
		}
		foreach (DialogueCommandList list in inspector.commandLists)
		{
			await CheckBox(row, list.column, list.raw, was);
			string cell = DialogueFields.Home(row, list.column)[list.column];
			int shown = 0;
			foreach (Node child in list.rows.GetChildren())
			{
				var command = (DialogueCommandRow)child;
				Expect(command.preview.Text.Length > 0 && command.preview.SelfModulate != _editor.settings.errorColor, $"{row.Where} {list.column}: '{command.preview.Text}'");
				for (int i = 0; i < command.parameters.GetChildCount(); i++)
				{
					LineEdit box = ((DialogueParameter)command.parameters.GetChild(i)).box;
					if (box.Visible)
					{
						Expect(box.Editable == (box.Text.Length > 0 || box.PlaceholderText.EndsWith("(optional)")), $"{row.Where} {list.column}: a value cannot be edited");
						await CheckBox(row, list.column, box, was, box.Text);
					}
				}
				shown++;
			}
			Expect(shown == ActionCommand.SplitCell(cell).Count, $"{row.Where} {list.column}: {shown} commands shown for '{cell}'");
		}

		// The name of a branch a script uses is refused, and must then go back.
		LineEdit key = inspector.keyField.line;
		string name = row.Key;
		Expect(key.Text == name, $"{row.Where} shows the key '{key.Text}'");
		await Focus(key);
		await Press(Key.Z);
		Expect(row.Key == name, $"{row.Where}: the key changed before the box was left");
		await Press(Key.Enter);
		Expect(row.Key == name + "z" || _editor.status.Text.Contains("script constant"), $"{row.Where}: the key did not change");
		await UndoTo(row, was, "its key");
		Expect(key.Text == name, $"{row.Where} shows the key '{key.Text}' after undoing");

		await Focus(inspector.playerBox);
		await Press(Key.Space);
		Expect(DialogueWriter.Write(file.Document) != was || _editor.status.Text.Contains("script constant"), $"{row.Where}: the speaker did not change");
		await UndoTo(row, was, "its speaker");
		Expect(inspector.playerBox.ButtonPressed == row.IsPlayer, $"{row.Where} shows the wrong speaker after undoing");
	}

	// Types one letter at the end of a box and undoes it.
	async Task CheckBox(DialogueRow row, EDialogueColumn column, Control box, string was, string expected = null)
	{
		string where = $"{row.Where} {column}";
		expected ??= DialogueFields.Home(row, column)[column];
		Expect(TextOf(box) == expected, $"{where} shows '{TextOf(box)}' for '{expected}'");
		await Focus(box);
		// A number takes a number.
		bool isNumber = expected.Length > 0 && int.TryParse(expected, out _);
		await Press(isNumber ? Key.Key1 : Key.Z);
		Expect(DialogueWriter.Write(row.Document) != was, $"{where} did not change");
		await UndoTo(row, was, column.ToString());
		Expect(TextOf(box) == expected, $"{where} shows '{TextOf(box)}' after undoing");
		_boxes++;
	}

	async Task UndoTo(DialogueRow row, string was, string what)
	{
		if (DialogueWriter.Write(row.Document) != was)
		{
			await Press(Key.Z, ctrl: true);
		}
		Expect(DialogueWriter.Write(row.Document) == was, $"{row.Where}: one undo did not put {what} back");
		Expect(Workspace.SelectedRow == row, $"{row.Where}: undoing {what} selected another row");
	}

	// ---- The rest of the screen ----------------------------------------------------------

	async Task CheckPickers()
	{
		DialogueFile file = await Open("festering_man");
		DialogueInspector inspector = _editor.inspector;
		DialogueRow choice = Find(file, r => r.IsPlayer && r.Goto.Length > 0);
		Workspace.Select(file, choice);
		await Settle();
		string was = DialogueWriter.Write(file.Document);

		await Pick(inspector.gotoField.pickButton, "greeting", "pick_goto");
		Expect(choice.Goto == "greeting", $"the goto picker wrote '{choice.Goto}'");
		await Pick(inspector.languageField.pickButton, "common", null);
		Expect(choice.Language == "common", $"the language picker wrote '{choice.Language}'");

		DialogueCommandList list = Array.Find(inspector.commandLists, l => l.column == EDialogueColumn.OnComplete);
		int had = ActionCommand.SplitCell(choice.OnComplete).Count;
		await Pick(list.addButton, "teach:language", "pick_action");
		var command = (DialogueCommandRow)list.rows.GetChild(had);
		Expect(command.preview.SelfModulate == _editor.settings.errorColor, "a command with nothing filled in shows no error");
		await Pick(((DialogueParameter)command.parameters.GetChild(0)).pickButton, "scritch", null);
		await Focus(((DialogueParameter)command.parameters.GetChild(1)).box);
		await Press(Key.Key1);
		await Press(Key.Key5);
		Expect(choice.OnComplete.EndsWith("teach:language scritch 15%"), $"the pickers wrote '{choice.OnComplete}'");
		Expect(command.preview.SelfModulate == _editor.settings.quietColor, $"it still says '{command.preview.Text}'");
		await Pick(list.addButton, "open_shop", null);
		Expect(choice.OnComplete.EndsWith(";open_shop"), $"picking a file wrote '{choice.OnComplete}'");
		await Picture("commands");
		await Click(((DialogueCommandRow)list.rows.GetChild(had + 1)).upButton);
		Expect(choice.OnComplete.EndsWith("open_shop;teach:language scritch 15%"), $"moving up wrote '{choice.OnComplete}'");
		await Click(((DialogueCommandRow)list.rows.GetChild(had + 1)).removeButton);
		Expect(choice.OnComplete.EndsWith("open_shop"), $"removing wrote '{choice.OnComplete}'");
		await UndoAll();
		Expect(DialogueWriter.Write(file.Document) == was, "undoing the picks did not put the file back");
	}

	async Task CheckRenaming()
	{
		DialogueFile man = await Open("festering_man");
		string was = DialogueWriter.Write(man.Document);
		Workspace.Select(man, Find(man, r => !r.IsPlayer && r.Key == "convo"));
		await Settle();
		await Rename("story", refusal: null);
		Expect(Find(man, r => !r.IsPlayer && r.Key == "story") != null && Find(man, r => r.IsPlayer && r.Goto == "convo") == null
			&& Find(man, r => r.IsPlayer && r.Goto == "story") != null, "the gotos did not follow a renamed branch");
		Expect(Workspace.Problems.Errors == 0, "renaming a branch broke something");
		await UndoAll();
		Expect(DialogueWriter.Write(man.Document) == was, "undoing a rename did not put the file back");

		DialogueFile fairy = await Open("intro_fairy");
		Workspace.Select(fairy, Find(fairy, r => !r.IsPlayer && r.Key == "guts"));
		await Settle();
		await Rename("bowels", refusal: "WorldScriptAntica.SayGuts");
	}

	async Task Rename(string to, string refusal)
	{
		DialogueNamePrompt prompt = _editor.namePrompt;
		await Click(_editor.inspector.renameButton);
		Expect(prompt.Visible, "renaming asked for no name");
		prompt.box.Text = to;
		prompt.box.EmitSignal(LineEdit.SignalName.TextChanged, to);
		await Settle();
		await Picture(refusal != null ? "rename_refused" : "rename");
		Expect(prompt.GetOkButton().Disabled == (refusal != null) && prompt.problem.Text.Contains(refusal ?? ""), $"renaming to '{to}' said '{prompt.problem.Text}'");
		if (refusal == null)
		{
			await Click(prompt.GetOkButton());
		}
		prompt.Hide();
	}

	async Task CheckSaving()
	{
		DialogueFile man = await Open("festering_man");
		Dictionary<string, (DateTime, string)> before = Everything();
		TextEdit text = Array.Find(_editor.inspector.plainFields, f => f.column == EDialogueColumn.Text).area;
		await Focus(text);
		await Press(Key.Z);
		Expect(_editor.characterList.tree.GetSelected().GetText(0) == "* festering_man", "an unsaved character is not marked");
		await Press(Key.S, ctrl: true);
		Expect(_editor.characterList.tree.GetSelected().GetText(0) == "festering_man", "a saved character is still marked");
		ExpectChanged(before, "saving one line", man.Path, DialoguePaths.CompiledStrings(_root, man.World));

		before = Everything();
		Workspace.Edit("break", man, () => Workspace.SelectedRow.Goto = "nowhere");
		await Settle();
		await Picture("error");
		Expect(_editor.problemsPanel.tree.GetRoot().GetFirstChild().GetText(1).Contains("nowhere"), "an error is not at the top of the list");
		await Press(Key.S, ctrl: true);
		Expect(_editor.status.Text.Contains("the build will fail"), $"saving with an error said '{_editor.status.Text}'");
		ExpectChanged(before, "saving with an error", man.Path);
		await Press(Key.Z, ctrl: true);
		await Press(Key.Z, ctrl: true);
		await Press(Key.S, ctrl: true);
	}

	async Task CheckDisk()
	{
		DialogueFile man = await Open("festering_man");
		string text = File.ReadAllText(man.Path);
		File.WriteAllText(man.Path, text + "\t\t\t\t\t\t\t\t\t\t\tby hand\t\n");
		_editor.diskTimer.EmitSignal(Godot.Timer.SignalName.Timeout);
		await Settle();
		Expect(_editor.diskBar.Visible, "a file changed on disk was not noticed");
		await Picture("changed_on_disk");
		await Click(_editor.reloadButton);
		Expect(!_editor.diskBar.Visible && man.Document.Rows[^1].Notes == "by hand", "reloading did not read the file again");
		File.WriteAllText(man.Path, text);
		Workspace.Reload(man);
		await Settle();
	}

	async Task CheckCharacters()
	{
		DialogueFile man = await Open("festering_man");
		await Click(_editor.characterList.deleteButton);
		Expect(_editor.message.Visible && _editor.message.DialogText.Contains("festering_man.tres"), $"deleting a character in use said '{_editor.message.DialogText}'");
		await Picture("delete_refused");
		_editor.message.Hide();

		await Click(_editor.characterList.newButton);
		_editor.namePrompt.box.Text = "check_new";
		_editor.namePrompt.box.EmitSignal(LineEdit.SignalName.TextChanged, "check_new");
		await Click(_editor.namePrompt.GetOkButton());
		Expect(_editor.message.Visible && _editor.message.DialogText.Contains("NpcData"), "a new character says nothing about its NpcData");
		_editor.message.Hide();
		DialogueFile made = Workspace.SelectedFile;
		Expect(made.Character == "check_new" && made.World == man.World, "the new character is not selected");
		await Press(Key.S, ctrl: true);
		string compiled = DialoguePaths.CompiledConversation(_root, made.World, made.Character);
		Expect(File.Exists(made.Path) && File.Exists(compiled), $"saving a new character said '{_editor.status.Text}'");

		await Click(_editor.characterList.deleteButton);
		Expect(_editor.question.Visible, "deleting did not ask");
		await Click(_editor.question.GetOkButton());
		Expect(!File.Exists(made.Path) && !File.Exists(compiled) && Workspace.FindFile(made.Path) == null, "the character was not deleted");
	}

	async Task CheckLeaving()
	{
		bool left = false;
		_editor.onQuitToMenu = () => left = true;
		DialogueFile man = await Open("festering_man");
		Workspace.Edit("text", man, () => Workspace.SelectedRow.Text += "z");
		await Click(_editor.backButton);
		Expect(!left && _editor.unsavedQuestion.Visible, "leaving with something unsaved did not ask");
		await Picture("unsaved");
		_editor.unsavedQuestion.Hide();
		_editor.Notification((int)Node.NotificationWMCloseRequest);
		await Settle();
		Expect(_editor.unsavedQuestion.Visible, "closing the window with something unsaved did not ask");
		_editor.unsavedQuestion.Hide();
		await Press(Key.Z, ctrl: true);
		await Click(_editor.backButton);
		Expect(left, "leaving with nothing unsaved asked something");
	}

	// ---- Hands ----------------------------------------------------------------------------

	async Task SelectCharacter(DialogueFile file)
	{
		for (int i = 0; i < Workspace.Worlds.Count; i++)
		{
			if (Workspace.Worlds[i].Name == file.World && Workspace.SelectedFile.World != file.World)
			{
				_editor.characterList.worldPicker.EmitSignal(OptionButton.SignalName.ItemSelected, i);
				await Settle();
			}
		}
		foreach (TreeItem item in _editor.characterList.tree.GetRoot().GetChildren())
		{
			if (item.GetText(0).TrimStart('*', ' ') == file.Character)
			{
				item.Select(0);
			}
		}
		await Settle();
		Expect(Workspace.SelectedFile == file, $"{file.Character} was not selected");
	}

	async Task<DialogueFile> Open(string character)
	{
		foreach (DialogueFile file in Workspace.Files)
		{
			if (file.Character == character)
			{
				await SelectCharacter(file);
				return file;
			}
		}
		throw new InvalidOperationException($"there is no {character}");
	}

	static DialogueRow Find(DialogueFile file, Predicate<DialogueRow> match)
	{
		return new List<DialogueRow>(file.Document.Rows).Find(match);
	}

	async Task Pick(Button button, string name, string picture)
	{
		DialoguePicker picker = _editor.picker;
		await Click(button);
		Expect(picker.Visible, $"no picker opened for '{name}'");
		if (picture != null)
		{
			await Picture(picture);
		}
		picker.filter.Text = name;
		picker.filter.EmitSignal(LineEdit.SignalName.TextChanged, name);
		picker.filter.EmitSignal(LineEdit.SignalName.TextSubmitted, name);
		await Settle();
		Expect(!picker.Visible, $"the picker does not offer '{name}'");
		picker.Hide();
	}

	async Task Click(Button button)
	{
		Expect(!button.Disabled && button.IsVisibleInTree(), $"the button {button.Name} cannot be pressed");
		button.EmitSignal(BaseButton.SignalName.Pressed);
		await Settle();
	}

	async Task Focus(Control box)
	{
		box.GrabFocus();
		if (box is LineEdit line)
		{
			line.Edit();
			line.CaretColumn = line.Text.Length;
		}
		else if (box is TextEdit area)
		{
			area.SetCaretLine(area.GetLineCount() - 1);
			area.SetCaretColumn(area.GetLine(area.GetLineCount() - 1).Length);
		}
		await Settle();
	}

	async Task Press(Key key, bool ctrl = false)
	{
		bool isLetter = key is >= Key.Key0 and <= Key.Z;
		foreach (bool pressed in new[] { true, false })
		{
			Screen.PushInput(new InputEventKey
			{
				Keycode = key,
				PhysicalKeycode = key,
				Unicode = isLetter && !ctrl ? char.ToLowerInvariant((char)key) : 0,
				CtrlPressed = ctrl,
				Pressed = pressed,
			});
		}
		await Settle();
	}

	async Task UndoAll()
	{
		while (Workspace.SelectedFile.IsUnsaved)
		{
			await Press(Key.Z, ctrl: true);
		}
	}

	static string TextOf(Control box)
	{
		return DialogueText.SingleLine(box is LineEdit line ? line.Text : ((TextEdit)box).Text);
	}

	async Task Settle()
	{
		for (int i = 0; i < SettleFrames; i++)
		{
			await Frame();
		}
	}

	async Task Frame()
	{
		await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
	}

	async Task Picture(string name)
	{
		if (_pictures == null)
		{
			return;
		}
		await Settle();
		await _tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
		Screen.GetTexture().GetImage().SavePng(Path.Combine(_pictures, $"dialogue_{name}.png"));
	}

	// ---- Findings ---------------------------------------------------------------------------

	void Expect(bool condition, string failure)
	{
		if (!condition)
		{
			Fail(failure);
		}
	}

	void Fail(string failure)
	{
		_failures++;
		GD.PrintErr($"{Tag} FAIL {failure}");
	}

	Dictionary<string, (DateTime, string)> Everything()
	{
		var files = new Dictionary<string, (DateTime, string)>();
		foreach (string path in Directory.EnumerateFiles(Path.Combine(_root, "resources"), "*", SearchOption.AllDirectories))
		{
			files[path] = (File.GetLastWriteTimeUtc(path), Convert.ToBase64String(File.ReadAllBytes(path)));
		}
		return files;
	}

	void ExpectChanged(Dictionary<string, (DateTime, string)> before, string what, params string[] expected)
	{
		Dictionary<string, (DateTime, string)> after = Everything();
		foreach (string path in before.Keys.Union(after.Keys))
		{
			bool changed = !before.TryGetValue(path, out var a) || !after.TryGetValue(path, out var b) || a != b;
			Expect(changed == Array.Exists(expected, e => Path.GetFullPath(e) == Path.GetFullPath(path)), $"{what} {(changed ? "changed" : "did not change")} {Path.GetRelativePath(_root, path)}");
		}
	}
}
