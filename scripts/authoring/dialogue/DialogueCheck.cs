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
	const int HeadlessWidth = 1920;
	const int HeadlessHeight = 1080;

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
		if (DisplayServer.GetName() == "headless")
		{
			// Headless has a 64x64 window, and the mouse can only reach what fits in
			// it: give the screen the size of a real one.
			_editor.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
			_editor.Size = new Vector2(HeadlessWidth, HeadlessHeight);
		}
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
		await CheckGraph();
		await CheckPreview();
		await CheckSearch();
		await CheckShopLines();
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
		_editor.centre.CurrentTab = _editor.shopView.GetIndex();
		await Press(Key.Tab, ctrl: true);
		Expect(_editor.centre.GetCurrentTabControl() == view, "Ctrl+Tab did not go round to the script view");

		// Every mark is in the UI font, not drawn from a system fallback.
		Font font = view.GetThemeDefaultFont();
		foreach (string glyph in _editor.settings.Glyphs)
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
				bool long_ = _editor.settings.Limits.Judge(words) != ELineLength.Fits;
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
							Expect(notes != null && notes.Exists(m => m.Text == _editor.settings.vocalizeGlyph && m.Hint == _editor.settings.vocalizeHint),
								$"{row.Where} vocalizes without its mark on {(opens ? "its heading" : "the right of the line")}");
							Expect(!line.before.Shown.Exists(m => m.Text == _editor.settings.vocalizeGlyph) && (!opens || !line.after.Shown.Exists(m => m.Text == _editor.settings.vocalizeGlyph)),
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
				string expected = gated ? _editor.settings.conditionGlyph : choices.Contains(row) ? _editor.settings.choiceGlyph : "";
				Expect(line.mark.Text == expected, $"{row.Where} is marked '{line.mark.Text}', not '{expected}'");
				if (gated)
				{
					Expect(line.mark.SelfModulate == _editor.settings.conditionColor, $"{row.Where}'s condition mark is not the condition colour");
					Expect(gates.TrueForAll(g => line.mark.TooltipText.Contains(g, StringComparison.Ordinal)), $"{row.Where}'s mark does not say '{row.Condition}'");
					Expect(!line.before.Shown.Exists(m => m.Text.StartsWith(_editor.settings.conditionGlyph, StringComparison.Ordinal)), $"{row.Where} still shows its condition beside the text");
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
		Expect(view.LineOf(trade).mark.Text == _editor.settings.conditionGlyph && view.LineOf(trade).mark.SelfModulate == _editor.settings.errorColor,
			"a choice whose condition names nothing is not marked as an error");
		await UndoAll();
		Expect(view.LineOf(trade).mark.Text == _editor.settings.choiceGlyph, "undoing a condition left its mark");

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
		_editor.centre.CurrentTab = _editor.rowList.GetIndex();
		Workspace.Select(man, trade);
		await Settle();
		_editor.rowList.tree.GrabFocus();
		await Press(Key.Delete);
		Expect(trade.Document == null, "Delete in the row list did not delete");
		await UndoAll();
		Expect(DialogueWriter.Write(man.Document) == was, "undoing the deletes did not put the file back");
		_editor.centre.CurrentTab = _editor.scriptView.GetIndex();
		await Settle();
	}

	// ---- The graph --------------------------------------------------------------------

	async Task CheckGraph()
	{
		DialogueGraphView view = _editor.graphView;
		GraphEdit graph = view.graph;
		_editor.centre.CurrentTab = _editor.scriptView.GetIndex();
		await Press(Key.Tab, ctrl: true);
		Expect(_editor.centre.GetCurrentTabControl() == view, "Ctrl+Tab from the script did not go to the graph");

		// Every character's links are the ones its rows compile to, with its branches
		// collapsed and expanded; every line is in a box, and every choice and opening
		// shows either way; no two nodes overlap; and opening and closing them all
		// writes nothing.
		int links = 0;
		int boxes = 0;
		foreach (DialogueFile file in new List<DialogueFile>(Workspace.Files))
		{
			await SelectCharacter(file);
			await Settle();
			await Settle();
			string text = DialogueWriter.Write(file.Document);
			bool unsaved = file.IsUnsaved;
			int placed = file.Layout.Nodes.Count;
			Expect(!Workspace.CharacterOf(file).HasErrors, $"{file.Character} has errors");
			foreach (DialogueGraphNode node in view.Nodes)
			{
				bool branch = node.Node.Kind == EDialogueNode.Branch;
				Expect(node.Expanded != branch && (node.Lines.Count == 0) == branch,
					$"{file.Character}: '{node.Node.Name}' does not start with {(branch ? "its name only" : "its lines")}");
			}
			links += CheckDrawn(view, file, expanded: false, ref boxes);
			await ToggleAll(view);
			links += CheckDrawn(view, file, expanded: true, ref boxes);
			await ToggleAll(view);
			Expect(DialogueWriter.Write(file.Document) == text && file.IsUnsaved == unsaved && file.Layout.Nodes.Count == placed,
				$"{file.Character}: opening and closing its nodes changed the file");
		}
		GD.Print($"{Tag} the graph draws all {links} links and {boxes} lines");

		foreach (string character in new[] { "festering_man", "southfork_merchant", "intro_fairy", "intro_librarian", "southfork_leader" })
		{
			await Open(character);
			await Settle();
			await Settle();
			await Settle();
			await Picture("graph_" + character + "_collapsed");
			if (character == "southfork_merchant" && _pictures != null)
			{
				// The whole of it, to see where each choice goes.
				graph.Zoom = graph.ZoomMin;
				var least = new Vector2(float.MaxValue, float.MaxValue);
				foreach (DialogueGraphNode node in view.Nodes)
				{
					least = least.Min(node.PositionOffset);
				}
				await Settle();
				graph.ScrollOffset = least * graph.Zoom - new Vector2(view.margin, view.margin);
				await Settle();
				await Picture("graph_southfork_merchant_whole");
				graph.Zoom = 1;
				await Settle();
			}
		}

		DialogueFile man = await Open("festering_man");
		await Settle();
		await Settle();
		await Settle();
		Dictionary<string, (DateTime, string)> before = Everything();
		string was = DialogueWriter.Write(man.Document);
		DialogueRow trade = Find(man, r => r.IsPlayer && r.Key == "topics" && r.Goto == "hammer");

		// Clicking a collapsed node selects its first row; a row selected in the script
		// selects its node in the graph.
		DialogueGraphNode clueNode = NodeNamed(view, EDialogueNode.Branch, "clue");
		await Reveal(view, clueNode);
		Vector2 clueTitle = clueNode.GetGlobalRect().Position + new Vector2(clueNode.Size.X * graph.Zoom / 3, 8 * graph.Zoom);
		await Drag(clueTitle, clueTitle);
		Expect(Workspace.SelectedRow == clueNode.Node.Head && clueNode.Selected, "clicking a collapsed node did not select its first row");
		Expect(!man.IsUnsaved, "clicking a node changed the file");
		DialogueRow hammerRow = Find(man, r => !r.IsPlayer && r.Key == "hammer");
		_editor.centre.CurrentTab = _editor.scriptView.GetIndex();
		await Settle();
		_editor.scriptView.Go(hammerRow);
		await Settle();
		_editor.centre.CurrentTab = view.GetIndex();
		await Settle();
		await Settle();
		Expect(view.NodeOf(hammerRow)?.Selected == true, "a row selected in the script is not selected in the graph");

		// A middle-button drag moves the view by what the mouse moved, from over a
		// choice or a text box too, a wheel turned during it included; and stops
		// when the button is let go.
		DialogueGraphNode topics = NodeNamed(view, EDialogueNode.Group, "topics");
		DialogueGraphNode where = NodeNamed(view, EDialogueNode.Branch, "where");
		await Reveal(view, topics);
		await MiddleDrag(view, Middle(view.LineOf(trade).brief), "a choice");
		await Expand(view, where);
		await Reveal(view, where);
		await MiddleDrag(view, Middle(view.LineOf(Find(man, r => !r.IsPlayer && r.Key == "where")).box), "a text box");
		Expect(DialogueWriter.Write(man.Document) == was && !man.IsUnsaved, "panning changed the file");
		await Reveal(view, topics);
		await Picture("graph_festering_man_branch_open");

		// A choice is one line until clicked, then a box with the caret, and one line
		// again when the caret leaves.
		DialogueScriptLine traded = view.LineOf(trade);
		await EditChoice(traded);
		await Picture("graph_choice_edited");
		traded.box.ReleaseFocus();
		await Settle();
		Expect(traded.brief.Visible && !traded.box.Visible, "a choice did not go back to one line when the caret left it");

		// Make a link by dragging from a choice's port onto a branch.
		int port = topics.Node.Rows.IndexOf(trade);
		await Reveal(view, topics);
		await Drag(OutputPort(topics, port), InputPort(NodeNamed(view, EDialogueNode.Branch, "where")));
		Expect(trade.Goto == "where", $"dragging a choice onto 'where' wrote '{trade.Goto}'");
		Expect(view.graph.IsNodeConnected(topics.Name, port, where.Name, 0), "the new link is not drawn");
		await Press(Key.Z, ctrl: true);
		Expect(trade.Goto == "hammer" && DialogueWriter.Write(man.Document) == was, "one undo did not take the link back");

		// Break one by dragging its end off the branch it reaches: 'hammer' has only this one.
		DialogueGraphNode hammer = NodeNamed(view, EDialogueNode.Branch, "hammer");
		await Reveal(view, hammer);
		Vector2 end = InputPort(hammer);
		await Drag(end, end + new Vector2(-40, 160));
		Expect(trade.Goto == "", $"dragging a link off its end left '{trade.Goto}'");
		Expect(NodeNamed(view, EDialogueNode.Group, "topics").Node.Rows.Contains(trade) && view.LineOf(trade)?.link.Visible == true
			&& view.LineOf(trade).link.Text == _editor.settings.endsGlyph, "a choice that ends shows no end mark");
		await Picture("graph_unlinked");
		await Press(Key.Z, ctrl: true);
		Expect(trade.Goto == "hammer" && DialogueWriter.Write(man.Document) == was, "one undo did not put the link back");

		// Into empty space: a new branch there, named in a prompt, linked and placed.
		topics = NodeNamed(view, EDialogueNode.Group, "topics");
		await Reveal(view, topics);
		Vector2 from = OutputPort(topics, port);
		Vector2 drop = EmptyDrop(view);
		var stayed = new Dictionary<DialogueGraphNode, Vector2>();
		foreach (DialogueGraphNode node in view.Nodes)
		{
			stayed[node] = node.PositionOffset;
		}
		await Drag(from, drop);
		Expect(_editor.namePrompt.Visible && _editor.namePrompt.box.Text == "branch" && !_editor.namePrompt.GetOkButton().Disabled, "dragging into space asked for no name");
		Vector2 dropped = (drop - graph.GlobalPosition + graph.ScrollOffset) / graph.Zoom;
		await Picture("graph_new_branch");
		await Click(_editor.namePrompt.GetOkButton());
		_editor.namePrompt.Hide();
		DialogueRow made = man.Document.Rows[^1];
		Expect(made.Key == "branch" && trade.Goto == "branch" && Workspace.SelectedRow == made, $"the new branch is '{made.Key}', the choice goes to '{trade.Goto}'");
		bool pinned = man.Layout.TryGet(DialogueLayout.Branch("branch"), out (int X, int Y) at);
		Expect(pinned && new Vector2(at.X, at.Y).DistanceTo(dropped) < 2, $"the new branch is at {at} (pinned {pinned}), not where it was dropped, {dropped}");
		await Settle();
		foreach ((DialogueGraphNode node, Vector2 place) in stayed)
		{
			Expect(node.PositionOffset == place, $"making a branch moved '{node.Node.Name}'");
		}
		Expect(view.LineOf(made)?.box.HasFocus() == true, "the new branch's line does not have the caret");
		await Type("Fresh.");
		Expect(made.Text == "Fresh.", $"typing in the new branch wrote '{made.Text}'");
		await Picture("graph_new_branch_made");
		await UndoAll();
		Expect(DialogueWriter.Write(man.Document) == was && man.Layout.Nodes.Count == 0, "undoing a new branch did not put the file back");

		// Dropped onto a node, the new one is nudged clear of every node, and nothing
		// else moves.
		topics = NodeNamed(view, EDialogueNode.Group, "topics");
		await Reveal(view, topics);
		stayed.Clear();
		foreach (DialogueGraphNode node in view.Nodes)
		{
			stayed[node] = node.PositionOffset;
		}
		await Drag(OutputPort(topics, port), Middle(view.LineOf(trade)));
		Expect(_editor.namePrompt.Visible, "dropping onto a node asked for no name");
		await Click(_editor.namePrompt.GetOkButton());
		_editor.namePrompt.Hide();
		await Settle();
		await Settle();
		DialogueGraphNode nudged = NodeNamed(view, EDialogueNode.Branch, "branch");
		var nudgedRect = new Rect2(nudged.PositionOffset, nudged.Size);
		foreach ((DialogueGraphNode node, Vector2 place) in stayed)
		{
			Expect(node.PositionOffset == place, $"nudging a new branch moved '{node.Node.Name}'");
			Expect(!nudgedRect.Intersects(new Rect2(node.PositionOffset, node.Size)), $"the new branch was left on '{node.Node.Name}'");
		}
		await Reveal(view, nudged);
		await Picture("graph_nudged");
		await UndoAll();
		Expect(DialogueWriter.Write(man.Document) == was && man.Layout.Nodes.Count == 0, "undoing a nudged branch did not put the file back");
		await Expand(view, NodeNamed(view, EDialogueNode.Branch, "where"));
		await Expand(view, NodeNamed(view, EDialogueNode.Branch, "gestures"));

		// Reorder a paragraph by its grip, then back with Alt+Down.
		DialogueRow where1 = Find(man, r => !r.IsPlayer && r.Key == "where");
		DialogueRow where2 = man.Document.Rows[where1.Line - 1];
		DialogueScriptLine second = view.LineOf(where2);
		Expect(second?.mark.Text == _editor.settings.gripGlyph, "a paragraph among others has no grip");
		Expect(NodeNamed(view, EDialogueNode.Branch, "gestures").LineOf(Find(man, r => r.Key == "gestures" && !r.IsPlayer)).mark.Text == "", "a branch's only paragraph has a grip");
		await Reveal(view, NodeNamed(view, EDialogueNode.Branch, "where"));
		await Drag(Middle(second.mark), Middle(view.LineOf(where1).mark) - new Vector2(0, 10));
		Expect(where2.Key == "where" && where1.Key == "" && where2.Goto == "topics" && where1.Goto == "" && where2.Line < where1.Line,
			$"dragging the second paragraph first left '{where2.Key}' -> '{where2.Goto}' at {where2.Line}");
		Expect(Workspace.Problems.Errors == 0, "reordering a paragraph made an error");
		await Picture("graph_reordered");
		await Focus(view.LineOf(where2).box);
		await Press(Key.Down, alt: true);
		Expect(DialogueWriter.Write(man.Document) == was, "Alt+Down did not move it back");
		Expect(view.LineOf(where2)?.box.HasFocus() == true, "the moved line lost the caret");

		// Reorder a choice with Alt+Up, and the other way by its grip.
		DialogueRow clue = Find(man, r => r.IsPlayer && r.Key == "topics" && r.Goto == "clue");
		DialogueRow whereChoice = Find(man, r => r.IsPlayer && r.Key == "topics" && r.Goto == "where");
		await EditChoice(view.LineOf(clue));
		await Press(Key.Up, alt: true);
		Expect(clue.Line < whereChoice.Line && clue.Key == "topics" && whereChoice.Key == "topics", "Alt+Up did not move a choice up");
		Expect(view.graph.IsNodeConnected(NodeNamed(view, EDialogueNode.Group, "topics").Name, 0, NodeNamed(view, EDialogueNode.Branch, "clue").Name, 0),
			"the moved choice's link did not move with it");
		// One line again, as pressing the grip would make it.
		view.LineOf(clue).box.ReleaseFocus();
		await Settle();
		await Drag(Middle(view.LineOf(clue).mark), Middle(view.LineOf(whereChoice).mark) + new Vector2(0, 10));
		Expect(DialogueWriter.Write(man.Document) == was, "dragging the choice back did not put the file back");
		await UndoAll();
		Expect(DialogueWriter.Write(man.Document) == was, "undoing the moves did not put the file back");

		// An edit in either view is in the other.
		DialogueScriptLine inGraph = view.LineOf(trade);
		await EditChoice(inGraph);
		await Type(" Now?");
		Expect(trade.Text.EndsWith(" Now?"), $"typing in the graph wrote '{trade.Text}'");
		_editor.centre.CurrentTab = _editor.scriptView.GetIndex();
		await Settle();
		Expect(TextOf(_editor.scriptView.LineOf(trade).box) == trade.Text, "the script does not show what was typed in the graph");
		await Focus(_editor.scriptView.LineOf(trade).box);
		await Type(" Then.");
		_editor.centre.CurrentTab = view.GetIndex();
		await Settle();
		Expect(TextOf(view.LineOf(trade).box) == trade.Text && view.LineOf(trade).brief.Text == trade.Text && trade.Text.EndsWith("Now? Then."),
			"the graph does not show what was typed in the script");
		await Click(view.scriptButton);
		Expect(_editor.centre.GetCurrentTabControl() == _editor.scriptView && _editor.scriptView.LineOf(trade)?.box.HasFocus() == true, "In script did not show the line in the script");
		_editor.centre.CurrentTab = view.GetIndex();
		await UndoAll();
		Expect(DialogueWriter.Write(man.Document) == was, "undoing the typing did not put the file back");

		// The wheel over a box or a choice moves the view, not the box.
		where = NodeNamed(view, EDialogueNode.Branch, "where");
		await Reveal(view, where);
		Vector2 scrolled = graph.ScrollOffset;
		await Wheel(Middle(view.LineOf(Find(man, r => !r.IsPlayer && r.Key == "where")).box), MouseButton.WheelDown);
		Expect(graph.ScrollOffset.Y > scrolled.Y, "the wheel over a box did not move the view");
		topics = NodeNamed(view, EDialogueNode.Group, "topics");
		await Reveal(view, topics);
		scrolled = graph.ScrollOffset;
		await Wheel(Middle(view.LineOf(trade).brief), MouseButton.WheelDown);
		Expect(graph.ScrollOffset.Y > scrolled.Y, "the wheel over a choice did not move the view");

		// Moving a node writes only its layout, then undoing and saving writes nothing.
		clueNode = NodeNamed(view, EDialogueNode.Branch, "clue");
		await Reveal(view, clueNode);
		Vector2 title = clueNode.GetGlobalRect().Position + new Vector2(clueNode.Size.X * graph.Zoom / 2, 8 * graph.Zoom);
		Vector2 wasAt = clueNode.PositionOffset;
		await Drag(title, title + new Vector2(100, 60));
		Expect(clueNode.PositionOffset != wasAt, "dragging a node's title did not move it");
		Expect(DialogueWriter.Write(man.Document) == was && man.IsUnsaved && man.Layout.Nodes.Count == view.Graph.Nodes.Count,
			$"moving a node did not pin every node ({man.Layout.Nodes.Count} of {view.Graph.Nodes.Count}), or changed the rows");
		await Picture("graph_moved");
		await Press(Key.S, ctrl: true);
		ExpectChanged(before, "moving a node and saving", man.LayoutPath);
		await Press(Key.Z, ctrl: true);
		Expect(man.Layout.Nodes.Count == 0, "one undo did not unpin the nodes");
		await Press(Key.S, ctrl: true);
		ExpectChanged(before, "undoing the move and saving");
		await Picture("graph");

		// Bigger, as on a large monitor.
		if (_pictures != null)
		{
			Window window = _editor.GetWindow();
			Vector2I size = window.Size;
			window.Size = new Vector2I(2560, 1440);
			await Settle();
			await Settle();
			await Open("intro_librarian");
			await Picture("graph_large");
			window.Size = size;
			await Settle();
		}
	}

	// Checks the links drawn against the compiled character, the lines shown, and that
	// nodes don't overlap. Returns the links drawn.
	int CheckDrawn(DialogueGraphView view, DialogueFile file, bool expanded, ref int boxes)
	{
		DialogueCharacter character = Workspace.CharacterOf(file);
		string state = expanded ? "expanded" : "collapsed";
		var named = new Dictionary<(EDialogueNode, string), DialogueGraphNode>();
		foreach (DialogueGraphNode node in view.Nodes)
		{
			named[(node.Node.Kind, node.Node.Name)] = node;
			bool branch = node.Node.Kind == EDialogueNode.Branch;
			Expect(node.Expanded == (expanded || !branch), $"{file.Character}: '{node.Node.Name}' is not {(branch ? state : "showing its lines")}");
			// One box: no title bar, no empty rows. The head is entered, and a branch
			// showing its name only is left from there too.
			int sortable = 0;
			foreach (Node child in node.GetChildren())
			{
				sortable += child is Control { Visible: true } ? 1 : 0;
			}
			Expect(node.GetTitlebarHBox().GetCombinedMinimumSize().Y == 0 && sortable == 1 + node.Lines.Count,
				$"{file.Character} {state}: '{node.Node.Name}' has a title bar or rows with nothing in them");
			Expect(node.Node.Kind == EDialogueNode.Start || (node.GetInputPortCount() == 1 && node.GetInputPortSlot(0) == 0),
				$"{file.Character}: '{node.Node.Name}' is not entered at its head");
			Expect(!branch || node.Expanded || (node.GetOutputPortCount() == 1 && node.GetOutputPortSlot(0) == 0),
				$"{file.Character}: '{node.Node.Name}' with its name only is not left from its head");
		}
		var expected = new HashSet<string>();
		void Expected(EDialogueNode kind, string name, int port, EDialogueNode toKind, string to)
		{
			if (named.TryGetValue((kind, name), out DialogueGraphNode from) && named.TryGetValue((toKind, to), out DialogueGraphNode target))
			{
				expected.Add($"{from.Name}:{port}>{target.Name}:0");
			}
		}
		for (int i = 0; i < character.Entries.Count; i++)
		{
			Expected(EDialogueNode.Start, "", i, EDialogueNode.Branch, character.Entries[i].Branch);
		}
		foreach (DialogueBranch branch in character.Branches)
		{
			Expected(EDialogueNode.Branch, branch.Name, 0, EDialogueNode.Group, branch.ExitGroup);
			foreach (DialogueLine line in branch.Lines)
			{
				boxes += expanded && ExpectBox(view, line.Row) ? 1 : 0;
			}
		}
		foreach (DialogueGroup group in character.Groups)
		{
			for (int i = 0; i < group.Responses.Count; i++)
			{
				Expected(EDialogueNode.Group, group.Name, i, EDialogueNode.Branch, group.Responses[i].Destination);
				bool shown = ExpectBox(view, group.Responses[i].Row);
				DialogueScriptLine choice = view.LineOf(group.Responses[i].Row);
				Expect(choice == null || (choice.Briefed && choice.brief.Visible && !choice.box.Visible && choice.brief.Text == choice.Row.Text && choice.brief.TooltipText == choice.Row.Text),
					$"{group.Responses[i].Row.Where} is not one line with its text in the tooltip");
				boxes += expanded && shown ? 1 : 0;
			}
		}
		var drawn = new HashSet<string>();
		foreach (Godot.Collections.Dictionary connection in view.graph.Connections)
		{
			drawn.Add($"{(StringName)connection["from_node"]}:{(int)connection["from_port"]}>{(StringName)connection["to_node"]}:{(int)connection["to_port"]}");
		}
		Expect(drawn.SetEquals(expected), $"{file.Character} {state} draws {string.Join(" ", drawn)} for {string.Join(" ", expected)}");
		Expect(named.Count == character.Branches.Count + character.Groups.Count + (character.Entries.Count > 0 ? 1 : 0), $"{file.Character} has {named.Count} nodes");
		var rects = new List<(string, Rect2)>();
		foreach (DialogueGraphNode node in view.Nodes)
		{
			var rect = new Rect2(node.PositionOffset, node.Size);
			foreach ((string other, Rect2 placed) in rects)
			{
				Expect(!rect.Intersects(placed), $"{file.Character} {state}: {node.Node.Name} overlaps {other}");
			}
			rects.Add((node.Node.Kind == EDialogueNode.Start ? "the start" : node.Node.Name, rect));
		}
		return expanded ? drawn.Count : 0;
	}

	// Middle-drags from `at` in steps, turning the wheel partway, and checks the view
	// moved by exactly what the mouse did each step and not at all after letting go.
	async Task MiddleDrag(DialogueGraphView view, Vector2 at, string over)
	{
		GraphEdit graph = view.graph;
		var step = new Vector2(-6, -4);
		Vector2 start = graph.ScrollOffset;
		Screen.PushInput(new InputEventMouseMotion { Position = at, GlobalPosition = at });
		Screen.PushInput(new InputEventMouseButton { Position = at, GlobalPosition = at, ButtonIndex = MouseButton.Middle, ButtonMask = MouseButtonMask.Middle, Pressed = true });
		await Settle();
		const int Steps = 8;
		for (int i = 1; i <= Steps; i++)
		{
			at += step;
			Screen.PushInput(new InputEventMouseMotion { Position = at, GlobalPosition = at, Relative = step, ButtonMask = MouseButtonMask.Middle });
			if (i == Steps / 2)
			{
				foreach (bool pressed in new[] { true, false })
				{
					Screen.PushInput(new InputEventMouseButton { Position = at, GlobalPosition = at, ButtonIndex = MouseButton.WheelDown, ButtonMask = MouseButtonMask.Middle, Factor = 1, Pressed = pressed });
				}
			}
			await Settle();
			Expect(graph.ScrollOffset == start - step * i, $"a middle drag over {over} moved the view {graph.ScrollOffset - start} after the mouse moved {step * i}");
		}
		Vector2 held = graph.ScrollOffset;
		await Settle();
		await Settle();
		Expect(graph.ScrollOffset == held, "the view moved on its own after a middle drag stopped");
		Screen.PushInput(new InputEventMouseButton { Position = at, GlobalPosition = at, ButtonIndex = MouseButton.Middle, Pressed = false });
		await Settle();
		Screen.PushInput(new InputEventMouseMotion { Position = at + step, GlobalPosition = at + step, Relative = step });
		await Settle();
		Expect(graph.ScrollOffset == held, "the view moved after the middle button was let go");
	}

	// Clicks a choice's one line, which gives its box the caret at the end.
	async Task EditChoice(DialogueScriptLine line)
	{
		await Reveal(_editor.graphView, _editor.graphView.NodeOf(line.Row));
		Expect(line.brief.Visible, $"{line.Row.Where} is not shown as one line");
		Vector2 at = Middle(line.brief);
		await Drag(at, at);
		Expect(line.box.Visible && line.box.HasFocus() && !line.brief.Visible, $"clicking {line.Row.Where} did not open its box");
		Expect(line.box.GetCaretLine() == line.box.GetLineCount() - 1 && line.box.GetCaretColumn() == line.box.GetLine(line.box.GetCaretLine()).Length,
			$"clicking {line.Row.Where} did not put the caret at its end");
	}

	// Presses every node's toggle, then lets the layout settle.
	async Task ToggleAll(DialogueGraphView view)
	{
		foreach (DialogueGraphNode node in new List<DialogueGraphNode>(view.Nodes))
		{
			if (node.toggle.Visible)
			{
				await Click(node.toggle);
			}
		}
		await Settle();
		await Settle();
		await Settle();
	}

	async Task Expand(DialogueGraphView view, DialogueGraphNode node)
	{
		if (!node.Expanded)
		{
			await Click(node.toggle);
			await Settle();
			await Settle();
		}
	}

	bool ExpectBox(DialogueGraphView view, DialogueRow row)
	{
		DialogueScriptLine line = view.LineOf(row);
		Expect(line != null && TextOf(line.box) == row.Text, $"{row.Where} is not in the graph as '{row.Text}'");
		return line != null;
	}

	// A point in view where a new node would overlap none.
	static Vector2 EmptyDrop(DialogueGraphView view)
	{
		GraphEdit graph = view.graph;
		Rect2 shown = graph.GetGlobalRect();
		const float Step = 20;
		for (float x = shown.Position.X + Step; x < shown.End.X - view.nodeWidth * graph.Zoom; x += Step)
		{
			for (float y = shown.Position.Y + Step; y < shown.End.Y - view.newNodeHeight * graph.Zoom; y += Step)
			{
				var at = new Vector2(x, y);
				var rect = new Rect2((at - graph.GlobalPosition + graph.ScrollOffset) / graph.Zoom, new Vector2(view.nodeWidth, view.newNodeHeight)).Grow(view.gapY / 2f);
				bool clear = true;
				foreach (DialogueGraphNode node in view.Nodes)
				{
					clear &= !rect.Intersects(new Rect2(node.PositionOffset, node.Size));
				}
				if (clear)
				{
					return at;
				}
			}
		}
		throw new InvalidOperationException("the graph has no empty space in view");
	}

	DialogueGraphNode NodeNamed(DialogueGraphView view, EDialogueNode kind, string name)
	{
		foreach (DialogueGraphNode node in view.Nodes)
		{
			if (node.Node.Kind == kind && node.Node.Name == name)
			{
				return node;
			}
		}
		throw new InvalidOperationException($"the graph has no {kind} '{name}'");
	}

	// Scrolls a node into the middle of the graph, so the mouse can reach it.
	async Task Reveal(DialogueGraphView view, DialogueGraphNode node)
	{
		GraphEdit graph = view.graph;
		graph.ScrollOffset = node.PositionOffset * graph.Zoom + node.Size * graph.Zoom / 2 - graph.Size / 2;
		await Settle();
		await Settle();
	}

	static Vector2 OutputPort(DialogueGraphNode node, int port)
	{
		return node.GetGlobalTransform() * node.GetOutputPortPosition(port);
	}

	static Vector2 InputPort(DialogueGraphNode node)
	{
		return node.GetGlobalTransform() * node.GetInputPortPosition(0);
	}

	static Vector2 Middle(Control control)
	{
		return control.GetGlobalRect().GetCenter();
	}

	// Presses the left button at `from`, moves to `to` in steps, and lets go there.
	async Task Drag(Vector2 from, Vector2 to)
	{
		const int Steps = 8;
		Screen.PushInput(new InputEventMouseMotion { Position = from, GlobalPosition = from });
		Screen.PushInput(new InputEventMouseButton { Position = from, GlobalPosition = from, ButtonIndex = MouseButton.Left, ButtonMask = MouseButtonMask.Left, Pressed = true });
		await Settle();
		for (int i = 1; i <= Steps; i++)
		{
			Vector2 at = from.Lerp(to, i / (float)Steps);
			Screen.PushInput(new InputEventMouseMotion { Position = at, GlobalPosition = at, Relative = (to - from) / Steps, ButtonMask = MouseButtonMask.Left });
			await Settle();
		}
		Screen.PushInput(new InputEventMouseButton { Position = to, GlobalPosition = to, ButtonIndex = MouseButton.Left, Pressed = false });
		await Settle();
		await Settle();
	}

	async Task Wheel(Vector2 at, MouseButton button)
	{
		Screen.PushInput(new InputEventMouseMotion { Position = at, GlobalPosition = at });
		foreach (bool pressed in new[] { true, false })
		{
			Screen.PushInput(new InputEventMouseButton { Position = at, GlobalPosition = at, ButtonIndex = button, Factor = 1, Pressed = pressed });
		}
		await Settle();
	}

	// ---- The preview ---------------------------------------------------------------------

	// Every character plays from its opening and from every branch, through to its
	// end on the first choice each time; every action it hands over is listed and
	// none is run; playing never moves the selection; each play starts from a new
	// game's state; and setting a variable or a language changes the choices shown.
	async Task CheckPreview()
	{
		DialoguePreview view = _editor.preview;
		_editor.centre.CurrentTab = view.GetIndex();
		await Settle();
		Dictionary<string, (DateTime, string)> before = Everything();
		int plays = 0;
		int presses = 0;
		foreach (DialogueFile file in new List<DialogueFile>(Workspace.Files))
		{
			await SelectCharacter(file);
			DialogueCharacter character = Workspace.CharacterOf(file);
			// The author's selection, which no play may move.
			DialogueRow selected = file.Document.Rows[file.Document.Rows.Count - 1];
			Workspace.Select(file, selected);
			await Settle();
			Expect(view.from.ItemCount == character.Branches.Count + 1, $"{file.Character}: the preview offers {view.from.ItemCount - 1} start points for {character.Branches.Count} branches");
			for (int start = 0; start < view.from.ItemCount; start++)
			{
				view.from.Select(start);
				view.from.EmitSignal(OptionButton.SignalName.ItemSelected, start);
				await Settle();
				string where = $"{file.Character} from {view.from.GetItemText(start)}";
				ConversationRunner runner = view.Runner;
				if (runner == null)
				{
					Fail($"{where}: did not compile");
					continue;
				}
				if (start > 0)
				{
					Expect(runner.IsOpen || view.ActionsHanded > 0, $"{where}: nothing played");
					Expect(runner.Branch?.name == view.from.GetItemText(start), $"{where}: played '{runner.Branch?.name}'");
				}
				plays++;
				for (int step = 0; step < 60 && runner.IsOpen; step++)
				{
					ExpectShownLine(view, where);
					if (runner.CanAdvance)
					{
						await Click(view.continueButton);
					}
					else if (runner.CanPick)
					{
						DialoguePreviewChoice first = new List<DialoguePreviewChoice>(view.Choices()).Find(c => !c.button.Disabled);
						if (first == null)
						{
							Fail($"{where}: a chooser with nothing to pick is still open");
							break;
						}
						await Click(first.button);
					}
					else
					{
						break;
					}
					presses++;
				}
				Expect(view.ActionsListed == view.ActionsHanded, $"{where}: listed {view.ActionsListed} of the {view.ActionsHanded} actions handed over");
				Expect(Workspace.SelectedFile == file && Workspace.SelectedRow == selected, $"{where}: playing moved the selection");
			}
		}
		Expect(!Workspace.HasUnsaved, "playing changed a file");
		ExpectChanged(before, "playing every conversation");
		GD.Print($"{Tag} the preview played {plays} times through {presses} presses, listing every action and running none");

		// A language's percent picks between festering_man's two answers. Set after
		// the play reaches them: a play starts with no language learned.
		DialogueFile man = await Open("festering_man");
		LanguageData scritch = null;
		foreach (LanguageData language in view.LanguageRows.Keys)
		{
			if (language.id == "scritch")
			{
				scritch = language;
			}
		}
		Expect(scritch != null, "the preview has no row for scritch");
		await PlayTo(view, "greeting");
		await Picture("preview_festering_man");
		Expect(ConditionPassed(view, "Your language is foreign") == true && ConditionPassed(view, "Aye. Even") == false,
			"at 0% scritch the preview does not offer only the common-tongue answer");
		Expect(HiddenReason(view, "Aye. Even")?.StartsWith(_editor.settings.conditionGlyph) == true,
			"the hidden scritch answer does not say which condition hid it");
		int listed = view.ActionsListed;
		view.LanguageRows[scritch].number.Value = 80;
		await Settle();
		Expect(ConditionPassed(view, "Your language is foreign") == false && ConditionPassed(view, "Aye. Even") == true,
			"at 80% scritch the preview does not offer only the scritch answer");
		Expect(view.ActionsListed == listed, "changing a language ran the chooser's actions again");
		await Picture("preview_festering_man_80");
		await PlayTo(view, "greeting");
		Expect(view.World.Learned(scritch) == 0f && view.LanguageRows[scritch].number.Value == 0 && ConditionPassed(view, "Aye. Even") == false,
			"playing again kept the scritch learned in the last play");

		// A variable picks between two others, and is set by the row's tick. The
		// answers are in scritch, which the comprehension gate hides at 0%.
		// At 0% every answer is hidden, so the chooser ends the play, still listed.
		await StartAt(view, "greeting_return");
		await Advance(view);
		Expect(view.Runner != null && !view.Runner.IsOpen && HiddenReason(view, "One of my mates")?.EndsWith("%") == true,
			"at 0% scritch the scritch answer does not show its score against its roll");
		await Picture("preview_festering_man_roll");
		// Set while the paragraph is up, before the chooser is scored.
		await StartAt(view, "greeting_return");
		view.LanguageRows[scritch].number.Value = 100;
		await Advance(view);
		Expect(view.Runner != null && view.Runner.CanPick, "playing 'greeting_return' at 100% scritch did not reach its choices");
		Expect(ConditionPassed(view, "One of my mates") == true && ConditionPassed(view, "My last crewmate") == false,
			"with antica_dead_friend_found unset the preview offers the wrong answers");
		(DialoguePreviewValue row, DialoguePlaybackVariable variable) found = new List<(DialoguePreviewValue Row, DialoguePlaybackVariable Variable)>(view.VariableRows)
			.Find(v => v.Variable.Id == "antica_dead_friend_found");
		Expect(found.row != null, "the preview has no row for antica_dead_friend_found");
		if (found.row != null)
		{
			await Click(found.row.tick);
			Expect(ConditionPassed(view, "One of my mates") == false && ConditionPassed(view, "My last crewmate") == true,
				"ticking antica_dead_friend_found did not change the answers offered");
			await Picture("preview_festering_man_variable");
			await StartAt(view, "greeting_return");
			found = new List<(DialoguePreviewValue Row, DialoguePlaybackVariable Variable)>(view.VariableRows)
				.Find(v => v.Variable.Id == "antica_dead_friend_found");
			Expect(view.World.Variables.GetInt("antica_dead_friend_found") == found.variable.Default && found.row.tick.ButtonPressed == (found.variable.Default != 0),
				"playing again kept antica_dead_friend_found from the last play");
		}
		GD.Print($"{Tag} the preview starts every play from a new game's state");
		Expect(!man.IsUnsaved, "the preview's state changed the file");
		ExpectChanged(before, "setting the preview's state");
	}

	// Plays from `branch` to its chooser.
	async Task PlayTo(DialoguePreview view, string branch)
	{
		await StartAt(view, branch);
		await Advance(view);
		Expect(view.Runner != null && view.Runner.CanPick, $"playing '{branch}' did not reach its choices");
	}

	async Task StartAt(DialoguePreview view, string branch)
	{
		for (int i = 0; i < view.from.ItemCount; i++)
		{
			if (view.from.GetItemText(i) == branch)
			{
				view.from.Select(i);
				view.from.EmitSignal(OptionButton.SignalName.ItemSelected, i);
			}
		}
		await Settle();
	}

	// Through the paragraphs, to the chooser or the end.
	async Task Advance(DialoguePreview view)
	{
		for (int step = 0; step < 20 && view.Runner != null && view.Runner.CanAdvance; step++)
		{
			await Click(view.continueButton);
		}
	}

	// Whether the choice starting `text` passed its condition; null when not shown.
	static bool? ConditionPassed(DialoguePreview view, string text)
	{
		foreach (DialoguePreviewChoice choice in view.Choices())
		{
			if (choice.button.Text.StartsWith(text))
			{
				return choice.Choice.Visibility.ConditionPassed;
			}
		}
		return null;
	}

	// What the hidden choice starting `text` says hid it; null when not hidden.
	static string HiddenReason(DialoguePreview view, string text)
	{
		foreach (DialoguePreviewChoice choice in view.Choices())
		{
			if (choice.button.Text.StartsWith(text) && choice.reason.Visible)
			{
				return choice.reason.Text;
			}
		}
		return null;
	}

	// The paragraph on screen is the line's text as the game renders it.
	void ExpectShownLine(DialoguePreview view, string where)
	{
		ConversationRunner runner = view.Runner;
		if (!runner.HasLine)
		{
			return;
		}
		string want = LanguageText.RenderBbcode(view.World.Text(runner.CurrentLine.locKey), runner.NpcLanguage, view.World);
		DialoguePreviewLine shown = view.Paragraph;
		Expect(shown != null && shown.text.Text == want && new List<DialoguePreviewLine>(view.Transcript()).Contains(shown),
			$"{where}: shows '{shown?.text.Text}' for {runner.CurrentLine.locKey}, which renders '{want}'");
	}

	// ---- Search ----------------------------------------------------------------------------

	// A word two worlds use: every cell that holds it is listed, and each result,
	// clicked with a different view in front, selects its row there.
	async Task CheckSearch()
	{
		const string word = "sanctuary";
		DialogueSearchPanel panel = _editor.searchPanel;
		Dictionary<string, (DateTime, string)> before = Everything();
		await Open("festering_man");
		await Press(Key.F, ctrl: true, shift: true);
		Expect(_editor.bottom.GetCurrentTabControl() == panel, "Ctrl+Shift+F did not open the search");
		Expect(panel.query.HasFocus(), $"Ctrl+Shift+F did not give the search the caret ({Screen.GuiGetFocusOwner()?.Name} has it)");
		await Type(word);

		var expected = new List<(DialogueRow, EDialogueColumn)>();
		foreach (DialogueFile file in Workspace.Files)
		{
			foreach (DialogueRow row in file.Document.Rows)
			{
				foreach (EDialogueColumn column in DialogueSearch.Columns)
				{
					if (row[column].Contains(word, StringComparison.OrdinalIgnoreCase))
					{
						expected.Add((row, column));
					}
				}
			}
		}
		List<(DialogueRow, EDialogueColumn)> shown = panel.Shown.Select(h => (h.Row, h.Column)).ToList();
		Expect(shown.SequenceEqual(expected) && panel.tree.GetRoot().GetChildCount() == expected.Count && panel.count.Text == expected.Count.ToString(),
			$"searching '{word}' listed {shown.Count} cells, not the {expected.Count} that hold it");
		List<string> worlds = shown.Select(h => h.Item1.Document.World).Distinct().ToList();
		Expect(worlds.Count >= 2, $"'{word}' was found only in {string.Join(", ", worlds)}");
		await Picture("search");

		Control[] views = { _editor.scriptView, _editor.graphView, _editor.rowList };
		for (int w = 0; w < worlds.Count; w++)
		{
			int index = shown.FindIndex(h => h.Item1.Document.World == worlds[w]);
			DialogueRow row = shown[index].Item1;
			Control view = views[w % views.Length];
			_editor.centre.CurrentTab = view.GetIndex();
			await Settle();
			TreeItem item = panel.tree.GetRoot().GetChild(index);
			item.Select(0);
			panel.tree.EmitSignal(Tree.SignalName.ItemActivated);
			await Settle();
			await Settle();
			string where = $"the result for {row.Where} in {worlds[w]}, with {view.Name} in front";
			Expect(Workspace.SelectedRow == row && Workspace.SelectedFile.World == worlds[w], $"{where} selected {Workspace.SelectedRow?.Where}");
			Expect(_editor.characterList.worldPicker.GetItemText(_editor.characterList.worldPicker.Selected).StartsWith(worlds[w]), $"{where}: the character list shows another world");
			bool showsIt = view == _editor.scriptView ? (_editor.scriptView.LineOf(row) ?? (Control)_editor.scriptView.HeadingOf(row)) != null
				: view == _editor.graphView ? _editor.graphView.NodeOf(row)?.Selected == true
				: _editor.rowList.tree.GetSelected()?.GetIndex() == row.Line - 2;
			Expect(showsIt, $"{where}: the view does not show it selected");
			Expect(panel.Shown.Count == expected.Count, $"{where}: the results changed on jumping");
		}

		panel.scopePicker.Select(0);
		panel.scopePicker.EmitSignal(OptionButton.SignalName.ItemSelected, 0);
		await Settle();
		string world = Workspace.SelectedFile.World;
		Expect(panel.Shown.Count == expected.Count(h => h.Item1.Document.World == world) && panel.Shown.All(h => h.Row.Document.World == world),
			$"'This world' listed {panel.Shown.Count} results, not only {world}'s");
		panel.scopePicker.Select(1);
		panel.scopePicker.EmitSignal(OptionButton.SignalName.ItemSelected, 1);
		panel.query.Clear();
		panel.query.EmitSignal(LineEdit.SignalName.TextChanged, "");
		await Settle();
		Expect(panel.Shown.Count == 0, "an empty search lists something");
		_editor.bottom.CurrentTab = _editor.problemsPanel.GetIndex();
		Expect(!Workspace.HasUnsaved, "searching changed something");
		ExpectChanged(before, "searching and jumping");
	}

	// ---- Shop lines ------------------------------------------------------------------------

	// Every moment of the default merchant is typed in; emptying one removes its row.
	// Only merchant.tsv changes. Another merchant's empty moment shows the default
	// greyed, and stays without a row of its own until typed in.
	async Task CheckShopLines()
	{
		DialogueShopView view = _editor.shopView;
		DialogueFile merchant = await Open("merchant");
		_editor.centre.CurrentTab = view.GetIndex();
		await Settle();
		Expect(view.Fields.Count == ShopMoment.All.Length && ShopMoment.All.Length == 22, $"the form has {view.Fields.Count} moments");
		Expect(view.FallbackName == merchant.Character, $"the default merchant is '{view.FallbackName}'");
		await Picture("shop_lines");
		Dictionary<string, (DateTime, string)> before = Everything();
		Dictionary<DialogueFile, string> others = Workspace.Files.Where(f => f != merchant).ToDictionary(f => f, f => DialogueWriter.Write(f.Document));
		string original = File.ReadAllText(merchant.Path);
		int rows = merchant.Document.Rows.Count;

		foreach (string moment in ShopMoment.All)
		{
			DialogueShopField field = view.FieldOf(moment);
			DialogueRow row = DialogueShopLines.Find(merchant.Document, moment);
			string had = row?.Text ?? "";
			Expect(field.box.Text == had && field.box.PlaceholderText.Length == 0, $"merchant's {moment} shows '{field.box.Text}' (greyed '{field.box.PlaceholderText}') for '{had}'");
			await Focus(field.box);
			if (row != null)
			{
				Expect(Workspace.SelectedRow == row, $"merchant's {moment}: its box did not select its row");
			}
			await Press(Key.Z);
			Expect(DialogueShopLines.Find(merchant.Document, moment)?.Text == had + "z", $"merchant's {moment}: typing wrote '{DialogueShopLines.Find(merchant.Document, moment)?.Text}'");
		}
		Expect(merchant.Document.Rows.Count == rows && others.All(o => DialogueWriter.Write(o.Key.Document) == o.Value) && Workspace.Files.Count(f => f.IsUnsaved) == 1,
			"typing in merchant's shop lines changed some other character, or added rows");

		// Over both word limits, the badge and the box say so.
		DialogueShopField last = view.FieldOf(ShopMoment.All[^1]);
		await Focus(last.box);
		await Type(string.Concat(Enumerable.Repeat(" word", _editor.settings.ceilingWords)));
		Expect(last.badge.Visible && last.badge.SelfModulate == _editor.settings.overCeilingColor, "a shop line over the ceiling shows no red count");
		await Picture("shop_lines_typed");

		// Emptied, a moment's row goes, and undo brings it back.
		DialogueShopField first = view.FieldOf(ShopMoment.All[0]);
		await Focus(first.box);
		first.box.SelectAll();
		await Press(Key.Backspace);
		Expect(DialogueShopLines.Find(merchant.Document, ShopMoment.All[0]) == null && merchant.Document.Rows.Count == rows - 1 && first.box.Text.Length == 0,
			"emptying a shop line did not remove its row");
		await Press(Key.S, ctrl: true);
		ExpectChanged(before, "saving merchant's shop lines", merchant.Path, DialoguePaths.CompiledStrings(_root, merchant.World), DialoguePaths.CompiledConversation(_root, merchant.World, merchant.Character));
		// Saved, so UndoAll would stop at once: undo until the file reads as it did.
		for (int i = 0; i < ShopMoment.All.Length + 4 && DialogueWriter.Write(merchant.Document) != original; i++)
		{
			await Press(Key.Z, ctrl: true);
		}
		Expect(DialogueWriter.Write(merchant.Document) == original, $"undoing the shop lines did not put merchant back: {FirstDifference(original, DialogueWriter.Write(merchant.Document))}, next undo '{Workspace.History.NextUndo?.Name}'");
		await Press(Key.S, ctrl: true);
		Expect(File.ReadAllText(merchant.Path) == original, "saving after undoing did not write merchant back as it was");

		// Another merchant: the defaults are only shown.
		DialogueFile other = await Open("southfork_merchant");
		await Settle();
		string was = DialogueWriter.Write(other.Document);
		Expect(other.Document.Rows.All(r => !r.IsShopLine), "southfork_merchant has shop rows of its own");
		foreach (string moment in ShopMoment.All)
		{
			DialogueShopField field = view.FieldOf(moment);
			string fallback = DialogueShopLines.Find(merchant.Document, moment)?.Text ?? "";
			Expect(field.box.Text.Length == 0 && field.box.PlaceholderText == fallback, $"southfork_merchant's {moment} shows '{field.box.Text}', greyed '{field.box.PlaceholderText}'");
		}
		await Picture("shop_lines_fallback");
		DialogueShopField greet = view.FieldOf(ShopMoment.GreetTrade);
		await Focus(greet.box);
		await Focus(view.FieldOf(ShopMoment.GreetGift).box);
		Expect(DialogueWriter.Write(other.Document) == was && !other.IsUnsaved, "visiting an empty moment wrote something");
		await Focus(greet.box);
		await Press(Key.Z);
		DialogueRow made = DialogueShopLines.Find(other.Document, ShopMoment.GreetTrade);
		Expect(made?.Text == "z" && DialogueWriter.Write(merchant.Document) == original, "typing in an empty moment did not make southfork_merchant's own row, or touched merchant");
		await Press(Key.Backspace);
		Expect(DialogueWriter.Write(other.Document) == was, "emptying the new line did not remove its row");
		await UndoAll();
		Expect(DialogueWriter.Write(other.Document) == was, "undoing left southfork_merchant changed");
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

	async Task Press(Key key, bool ctrl = false, bool shift = false, bool alt = false)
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
				AltPressed = alt,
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

	static string FirstDifference(string expected, string actual)
	{
		string[] a = expected.Split('\n');
		string[] b = actual.Split('\n');
		for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
		{
			string x = i < a.Length ? a[i] : "<none>";
			string y = i < b.Length ? b[i] : "<none>";
			if (x != y)
			{
				return $"line {i + 1} is '{y}', not '{x}'";
			}
		}
		return "no difference";
	}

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
