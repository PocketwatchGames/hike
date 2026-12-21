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
// undoes it; then it saves and sees that not one file did. It reads every character
// in the script view, holding each line's box and word count to its row. The rest
// of the screen (pickers, the script view's split, add and delete, word badges,
// punctuation and markup, renaming, saving, new and deleted characters, files
// changed on disk) it goes through once.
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
		await Focus(_editor.inspector.plainFields[^1].area);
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
		await CheckScriptView();
		await CheckBrokenId();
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
		// The id is in the key's tooltip; its own row shows only to fix it.
		Expect(inspector.idBox.Text == row.Id, $"{row.Where} shows the id '{inspector.idBox.Text}'");
		string about = inspector.keyField.line.TooltipText;
		Expect(!inspector.heading.Visible && about.Contains($"Line {row.Line} of {file.Character}.tsv", StringComparison.Ordinal)
			&& (row.Id.Length == 0 || about.Contains(row.Id, StringComparison.Ordinal)), $"{row.Where}: the key says '{about}', or a heading shows");
		Expect(inspector.idRow.Visible == Workspace.HasBadId(row), $"{row.Where} shows its id row when its id is fine, or the other way");
		Expect(inspector.playerBox.ButtonPressed == row.IsPlayer, $"{row.Where} shows the wrong speaker");
		string was = DialogueWriter.Write(file.Document);

		var fields = new List<DialogueField>(inspector.plainFields) { inspector.gotoField, inspector.languageField };
		// The character's name and description are above the views, once per character.
		if (row == file.Document.Rows[0])
		{
			fields.Add(_editor.characterHeader.nameField);
			fields.Add(_editor.characterHeader.descriptionField);
		}
		// The options text shows only when the checkboxes cannot say what it holds.
		Expect(inspector.optionsField.Visible == (DialogueFields.Home(row, EDialogueColumn.Options).Options.Split(';', StringSplitOptions.RemoveEmptyEntries)
			.Any(o => !DialogueFields.HasOption(o, DialogueBuilder.UndismissableOption) && !DialogueFields.HasOption(o, DialogueBuilder.ScriptedOption))
			|| (!DialogueFields.IsUsed(row, EDialogueColumn.Options) && row.Options.Length > 0)), $"{row.Where} shows its options text when it need not, or the other way");
		foreach (DialogueField field in fields)
		{
			// Hidden boxes are typed in too: they are still where a broken cell is fixed.
			field.Visible = true;
			await CheckBox(row, field.column, field.line != null ? field.line : field.area, was);
		}
		await Settle();

		// Grunts is the row's on-start vocalize, ticked and unticked through the cell.
		string vocalize = _editor.settings.vocalizeCommand;
		bool grunts = ActionCommand.SplitCell(row.OnStart).Contains(vocalize);
		Expect(inspector.gruntsBox.ButtonPressed == grunts, $"{row.Where} shows Grunts {(grunts ? "off" : "on")}");
		if (!inspector.gruntsBox.Disabled)
		{
			await Click(inspector.gruntsBox);
			Expect(ActionCommand.SplitCell(row.OnStart).Contains(vocalize) == !grunts && inspector.gruntsBox.ButtonPressed == !grunts, $"{row.Where}: Grunts wrote '{row.OnStart}'");
			await UndoTo(row, was, "its grunt");
			Expect(inspector.gruntsBox.ButtonPressed == grunts, $"{row.Where} shows Grunts wrongly after undoing");
		}

		foreach (DialogueCommandList list in inspector.commandLists)
		{
			string cell = DialogueFields.Home(row, list.column)[list.column];
			if (!list.raw.Visible)
			{
				Expect(!list.textButton.Disabled, $"{row.Where} {list.column}: the text cannot be opened");
				await Click(list.textButton);
			}
			Expect(list.raw.Visible, $"{row.Where} {list.column}: the text did not open");
			await CheckBox(row, list.column, list.raw, was);
			int shown = 0;
			foreach (Node child in list.rows.GetChildren())
			{
				var command = (DialogueCommandRow)child;
				Expect(command.Said.Length > 0 && !command.IsError && command.commandButton.TooltipText == command.Said, $"{row.Where} {list.column}: '{command.Said}'");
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
			int listed = ActionCommand.SplitCell(cell).Count(t => list.column != EDialogueColumn.OnStart || t != vocalize);
			Expect(shown == listed, $"{row.Where} {list.column}: {shown} commands shown for '{cell}'");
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
		Expect(command.IsError && command.commandButton.SelfModulate == _editor.settings.errorColor && list.raw.Visible && list.textButton.Disabled,
			"a command with nothing filled in shows no error, or does not open the text");
		await Pick(((DialogueParameter)command.parameters.GetChild(0)).pickButton, "scritch", null);
		await Focus(((DialogueParameter)command.parameters.GetChild(1)).box);
		await Press(Key.Key1);
		await Press(Key.Key5);
		Expect(choice.OnComplete.EndsWith("teach:language scritch 15%"), $"the pickers wrote '{choice.OnComplete}'");
		Expect(!command.IsError, $"it still says '{command.Said}'");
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

	// ---- The script view ------------------------------------------------------------------

	async Task CheckScriptView()
	{
		DialogueScriptView view = _editor.scriptView;
		_editor.centre.CurrentTab = 1;
		await Press(Key.Tab, ctrl: true);
		Expect(_editor.centre.GetCurrentTabControl() == view, "Ctrl+Tab did not go round to the script view");

		// Every mark is in the UI font, not drawn from a system fallback.
		Font font = view.GetThemeDefaultFont();
		foreach (string glyph in view.Glyphs)
		{
			foreach (char c in glyph)
			{
				Expect(c == ' ' || c == '{' || c == '}' || char.IsDigit(c) || font.HasChar(c), $"the UI font has no '{c}' (U+{(int)c:X4}) for the script view");
			}
		}

		// Every line of every character, as its row says.
		int lines = 0;
		float tallest = 0;
		float oneRow = float.MaxValue;
		int vocalized = 0;
		foreach (DialogueFile file in new List<DialogueFile>(Workspace.Files))
		{
			await SelectCharacter(file);
			var choices = new HashSet<DialogueRow>();
			foreach (DialogueScriptItem item in DialogueScript.Of(file.Document))
			{
				if (item.Kind == EScriptItem.Choice)
				{
					choices.Add(item.Row);
				}
			}
			foreach (DialogueRow row in file.Document.Rows)
			{
				DialogueScriptLine line = view.LineOf(row);
				if (row.Text.Length == 0)
				{
					continue;
				}
				if (line == null)
				{
					Fail($"{row.Where} is not in the script view");
					continue;
				}
				Expect(TextOf(line.box) == row.Text, $"{row.Where} shows '{TextOf(line.box)}' in the script view");
				int words = TextMarkup.CountWords(row.Text);
				bool long_ = view.Limits.Judge(words) != ELineLength.Fits;
				Expect(line.badge.Visible == long_ && (!long_ || line.badge.Text == words.ToString()), $"{row.Where} shows a count of '{line.badge.Text}' for {words} words");
				// Commands as written, in their own cells' order.
				var marks = new List<(string Text, Color Color, string Hint)>(line.before.Shown);
				marks.AddRange(line.after.Shown);
				foreach ((string said, Color color, string hint) in marks)
				{
					Expect(color != _editor.settings.errorColor, $"{row.Where} has '{said}' in red: {hint}");
				}
				foreach (EDialogueColumn cell in new[] { EDialogueColumn.OnStart, EDialogueColumn.OnComplete })
				{
					foreach (string token in ActionCommand.SplitCell(row[cell]))
					{
						if (cell == EDialogueColumn.OnStart && token == _editor.settings.vocalizeCommand)
						{
							// On the branch's heading for its first paragraph, else in the notes after the line.
							bool opens = !choices.Contains(row) && DialogueFields.BranchStart(row) == row;
							List<(string Text, Color Color, string Hint)> notes = opens ? view.HeadingOf(row)?.chips.Shown : line.after.Shown;
							Expect(notes != null && notes.Exists(m => m.Text == view.vocalizeGlyph && m.Hint == view.vocalizeHint),
								$"{row.Where} vocalizes without its mark on {(opens ? "its heading" : "the right of the line")}");
							Expect(!line.before.Shown.Exists(m => m.Text == view.vocalizeGlyph) && (!opens || !line.after.Shown.Exists(m => m.Text == view.vocalizeGlyph)),
								$"{row.Where} has its vocalize mark in the wrong place");
							Expect(!marks.Exists(m => m.Text.Contains(token, StringComparison.Ordinal)), $"{row.Where} spells out '{token}'");
							vocalized++;
							continue;
						}
						Expect(marks.Exists(m => m.Text.EndsWith(" " + token, StringComparison.Ordinal)), $"{row.Where} does not show '{token}' as written");
					}
				}
				// A choice is marked '>', or '?' when it has a condition, which only the
				// mark's tooltip says.
				List<string> gates = ActionCommand.SplitCell(row.Condition).ToList();
				bool gated = choices.Contains(row) && gates.Count > 0;
				string expected = gated ? view.conditionGlyph : choices.Contains(row) ? view.choiceGlyph : "";
				Expect(line.mark.Text == expected, $"{row.Where} is marked '{line.mark.Text}', not '{expected}'");
				if (gated)
				{
					Expect(line.mark.SelfModulate == view.conditionColor, $"{row.Where}'s condition mark is not the condition colour");
					Expect(gates.TrueForAll(g => line.mark.TooltipText.Contains(g, StringComparison.Ordinal)), $"{row.Where}'s mark does not say '{row.Condition}'");
					Expect(!line.before.Shown.Exists(m => m.Text.StartsWith(view.conditionGlyph, StringComparison.Ordinal)), $"{row.Where} still shows its condition beside the text");
				}
				// One text row high when its text fits on one and nothing beside it wraps.
				if (line.box.GetLineWrapCount(0) == 0 && line.box.GetLineCount() == 1 && line.before.GetLineCount() <= 1 && line.after.GetLineCount() <= 1)
				{
					tallest = Math.Max(tallest, line.Size.Y);
					oneRow = Math.Min(oneRow, line.Size.Y);
				}
				lines++;
			}
		}
		GD.Print($"{Tag} the script view shows all {lines} lines");
		Expect(vocalized > 0, "no line vocalizes, so the vocalize mark was not checked");
		Expect(tallest <= oneRow + 1, $"one-line lines are {oneRow} to {tallest} pixels high");

		// The screen follows the window as it is resized. Only a real window can be.
		if (_pictures != null)
		{
			Window window = _editor.GetWindow();
			Vector2I size = window.Size;
			window.Size = new Vector2I(size.X + 640, size.Y);
			await Settle();
			await Settle();
			Expect(Mathf.IsEqualApprox(_editor.Size.X, _editor.GetViewportRect().Size.X) && _editor.Size.X > size.X,
				$"widening the window to {window.Size.X} left the screen {_editor.Size.X} wide");
			await Picture("script_wide");
			window.Size = size;
			await Settle();
		}

		DialogueFile fairy = await Open("intro_fairy");
		Expect(_editor.characterHeader.descriptionField.line.Text == Find(fairy, r => r.Description.Length > 0).Description,
			$"the header shows '{_editor.characterHeader.descriptionField.line.Text}' for the description");
		await Picture("script_fairy");
		DialogueFile man = await Open("festering_man");
		await Picture("script");
		string was = DialogueWriter.Write(man.Document);
		// Found by what they are: naming their ids here would put them in a script,
		// and deleting would then rightly ask first.
		DialogueRow first = Find(man, r => !r.IsPlayer && r.Key == "impatient");
		DialogueRow second = man.Document.Rows[first.Line - 1];

		// Split in the middle of a branch, at the cursor.
		string text = first.Text;
		int at = text.IndexOf(" she", StringComparison.Ordinal);
		await Focus(view.LineOf(first).box);
		view.LineOf(first).box.SetCaretColumn(at + 1);
		await Press(Key.Enter, ctrl: true);
		DialogueRow made = man.Document.Rows[first.Line - 1];
		Expect(first.Text == text.Substring(0, at) && made.Text == text.Substring(at + 1) && made != second, $"splitting gave '{first.Text}' and '{made.Text}'");
		Expect(made.Key.Length == 0 && DialogueFields.BranchStart(made) == first && made.Id.Length > 0, "the second half is not a paragraph of its own in the same branch");
		Expect(Workspace.SelectedRow == made && view.LineOf(made)?.box.HasFocus() == true, "the second half does not have the caret");
		await Picture("script_split");
		await Press(Key.Z, ctrl: true);
		Expect(DialogueWriter.Write(man.Document) == was, "one undo did not undo a split");

		// Add a paragraph in the middle of a branch, and a choice after a choice.
		await Focus(view.LineOf(first).box);
		await Press(Key.Enter, ctrl: true, shift: true);
		made = man.Document.Rows[first.Line - 1];
		Expect(made.Text.Length == 0 && DialogueFields.BranchStart(made) == first && view.LineOf(made)?.box.HasFocus() == true, "adding after a paragraph gave no empty paragraph with the caret");
		await Type("More.");
		Expect(made.Text == "More." && second.Line == made.Line + 1, $"typing in an added paragraph wrote '{made.Text}'");
		DialogueRow trade = Find(man, r => r.IsPlayer && r.Key == "topics" && r.Goto == "hammer");
		await Focus(view.LineOf(trade).box);
		await Click(view.addButton);
		made = man.Document.Rows[trade.Line - 1];
		Expect(made.IsPlayer && made.Key == trade.Key && view.LineOf(made)?.box.HasFocus() == true, "adding after a choice gave no choice in its group");
		await UndoAll();
		Expect(DialogueWriter.Write(man.Document) == was, "undoing what was added did not put the file back");

		// A choice's condition that names nothing turns its mark red.
		Workspace.Select(man, trade);
		Workspace.Edit("Check", man, () => trade.Condition = "var:no_such_variable");
		await Settle();
		Expect(view.LineOf(trade).mark.Text == view.conditionGlyph && view.LineOf(trade).mark.SelfModulate == _editor.settings.errorColor,
			"a choice whose condition names nothing is not marked as an error");
		await UndoAll();
		Expect(view.LineOf(trade).mark.Text == view.choiceGlyph, "undoing a condition left its mark");

		// Word badges, and the box, change colour over each limit.
		DialogueScriptLine tradeLine = view.LineOf(trade);
		await Focus(tradeLine.box);
		await Type(string.Concat(Enumerable.Repeat(" a", _editor.settings.targetWords)));
		Expect(tradeLine.badge.SelfModulate == _editor.settings.overTargetColor && tradeLine.box.HasThemeColorOverride("background_color"), $"{tradeLine.badge.Text} words is not marked over the target");
		await Type(string.Concat(Enumerable.Repeat(" a", _editor.settings.ceilingWords - _editor.settings.targetWords)));
		Expect(tradeLine.badge.SelfModulate == _editor.settings.overCeilingColor, $"{tradeLine.badge.Text} words is not marked over the ceiling");
		await Picture("script_long");
		await UndoAll();
		Expect(!tradeLine.badge.Visible && !tradeLine.box.HasThemeColorOverride("background_color"), "a short line is still marked long");

		// Typographic punctuation becomes plain as it is typed, here and in the inspector.
		await Focus(tradeLine.box);
		await Type(" \u201CHi\u201D\u2026 \u2018it\u2019s\u2019 a\u2014b");
		const string plain = " \"Hi\"... 'it's' a - b";
		Expect(tradeLine.box.Text == trade.Text && trade.Text.EndsWith(plain.Trim()), $"typed punctuation reads '{tradeLine.box.Text}'");
		await Type("!");
		Expect(trade.Text.EndsWith(plain.Trim() + "!"), $"the caret moved: '{trade.Text}'");
		LineEdit name = _editor.characterHeader.nameField.line;
		await Focus(name);
		await Type("\u2019");
		Expect(name.Text.EndsWith("'"), $"the inspector shows '{name.Text}'");
		await UndoAll();

		// Markup is coloured, and completed.
		await Focus(tradeLine.box);
		await Type(" [nar");
		await Press(Key.Space, ctrl: true);
		bool offered = false;
		foreach (Godot.Collections.Dictionary option in tradeLine.box.GetCodeCompletionOptions())
		{
			offered |= (string)option["display_text"] == TextMarkup.NarrateOpen;
		}
		Expect(offered, "'[nar' offers no '[narrate]'");
		await Picture("script_completion");
		tradeLine.box.ConfirmCodeCompletion();
		await Settle();
		await Settle();
		Expect(trade.Text.EndsWith(" [narrate]"), $"completing wrote '{trade.Text}'");
		await Type("Points.[/narrate] [lang:nope]x");
		Godot.Collections.Dictionary colors = tradeLine.box.SyntaxHighlighter.GetLineSyntaxHighlighting(0);
		int tag = tradeLine.box.Text.IndexOf(TextMarkup.NarrateOpen, StringComparison.Ordinal);
		int mistake = tradeLine.box.Text.IndexOf("[lang:nope]", StringComparison.Ordinal);
		Expect(colors.ContainsKey(tag) && (Color)((Godot.Collections.Dictionary)colors[tag])["color"] == _editor.settings.markupTagColor, "a tag is not coloured as one");
		Expect(colors.ContainsKey(mistake) && (Color)((Godot.Collections.Dictionary)colors[mistake])["color"] == _editor.settings.errorColor, "a mistake is not coloured as one");
		await Picture("script_markup");
		await UndoAll();

		// Delete: the first row of a branch hands it on; the whole of a branch something
		// goes to is refused; Delete in the row list works too.
		Workspace.Select(man, first);
		await Settle();
		await Click(view.deleteButton);
		Expect(first.Document == null && second.Key == "impatient" && second.Text.Length > 0, "deleting a branch's first row did not hand the branch on");
		Expect(Workspace.SelectedRow == second && view.LineOf(second)?.box.HasFocus() == true, "the row in the deleted one's place does not have the caret");
		await Picture("script_deleted");
		await Press(Key.Z, ctrl: true);
		Expect(DialogueWriter.Write(man.Document) == was && Workspace.SelectedRow == first, "one undo did not bring the row back");
		DialogueRow gestures = Find(man, r => r.Key == "gestures" && !r.IsPlayer);
		await Focus(view.LineOf(gestures).box);
		await Press(Key.Delete, ctrl: true, shift: true);
		Expect(gestures.Document != null && _editor.status.Text.Contains("somewhere else"), $"deleting a branch something goes to said '{_editor.status.Text}'");
		_editor.centre.CurrentTab = 1;
		Workspace.Select(man, trade);
		await Settle();
		_editor.rowList.tree.GrabFocus();
		await Press(Key.Delete);
		Expect(trade.Document == null, "Delete in the row list did not delete");
		await UndoAll();
		Expect(DialogueWriter.Write(man.Document) == was, "undoing the deletes did not put the file back");
		_editor.centre.CurrentTab = 0;
		await Settle();
	}

	async Task CheckBrokenId()
	{
		DialogueFile man = await Open("festering_man");
		DialogueRow row = man.Document.Rows[1];
		Workspace.Select(man, row);
		await Settle();
		Expect(!_editor.inspector.idRow.Visible, "a good id shows its row");
		Workspace.Edit("Check", man, () => row.Id = man.Document.Rows[0].Id);
		await Settle();
		Expect(_editor.inspector.idRow.Visible && _editor.inspector.newIdButton.Visible, "a copied id shows no way to fix it");
		await Picture("broken_id");
		await UndoAll();
		Expect(!_editor.inspector.idRow.Visible, "undoing a copied id still shows its row");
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

		// The screen follows the window as it is resized. Only a real window can be.
		if (_pictures != null)
		{
			Window window = _editor.GetWindow();
			Vector2I size = window.Size;
			window.Size = new Vector2I(size.X + 640, size.Y);
			await Settle();
			await Settle();
			Expect(Mathf.IsEqualApprox(_editor.Size.X, _editor.GetViewportRect().Size.X) && _editor.Size.X > size.X,
				$"widening the window to {window.Size.X} left the screen {_editor.Size.X} wide");
			await Picture("script_wide");
			window.Size = size;
			await Settle();
		}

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
		// As a click does: a toggle flips, says so, and then says it was pressed.
		if (button.ToggleMode)
		{
			bool on = !button.ButtonPressed;
			button.SetPressedNoSignal(on);
			button.EmitSignal(BaseButton.SignalName.Toggled, on);
		}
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

	async Task Press(Key key, bool ctrl = false, bool shift = false)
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
				ShiftPressed = shift,
				Pressed = pressed,
			});
		}
		await Settle();
	}

	// Types text as a keyboard would, one character at a time.
	async Task Type(string text)
	{
		foreach (char c in text)
		{
			foreach (bool pressed in new[] { true, false })
			{
				Screen.PushInput(new InputEventKey { Keycode = c == ' ' ? Key.Space : Key.None, Unicode = c, Pressed = pressed });
			}
		}
		await Settle();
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
