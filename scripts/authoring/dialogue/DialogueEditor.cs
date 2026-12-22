using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;

// The dialogue editor: the screen that edits the files under
// resources/data/worlds/<world>/conversations/. It holds the open workspace, passes
// every change on to the views, and does what belongs to no one view: undo, save,
// and files changing on disk.
//
// A new view implements IDialogueView and joins Views.
[GlobalClass]
public partial class DialogueEditor : Control
{
	[Export] public DialogueEditorData settings;
	[Export] public DialogueCharacterList characterList;
	[Export] public DialogueRowList rowList;
	[Export] public DialogueScriptView scriptView;
	[Export] public DialogueGraphView graphView;
	[Export] public DialoguePreview preview;
	[Export] public DialogueShopView shopView;
	[Export] public DialogueCharacterHeader characterHeader;
	// The views of the selected character's rows, one at a time.
	[Export] public TabContainer centre;
	[Export] public DialogueInspector inspector;
	// The problems and the search, one at a time.
	[Export] public TabContainer bottom;
	[Export] public DialogueProblemsPanel problemsPanel;
	[Export] public DialogueSearchPanel searchPanel;

	[Export] public Button backButton;
	[Export] public Button saveButton;
	[Export] public Button undoButton;
	[Export] public Button redoButton;
	[Export] public Label status;

	// Shown while a file has been changed by another program.
	[Export] public Control diskBar;
	[Export] public Label diskLabel;
	[Export] public Button reloadButton;
	[Export] public Button keepButton;
	[Export] public Timer diskTimer;

	// Shared by the views.
	[Export] public DialoguePicker picker;
	[Export] public DialogueNamePrompt namePrompt;
	[Export] public AcceptDialog message;
	[Export] public ConfirmationDialog question;
	[Export] public ConfirmationDialog unsavedQuestion;
	[Export] public string dontSaveLabel = "Don't save";

	// The folder whose dialogue is edited. Set before the screen enters the tree.
	public string RepoRoot = ProjectSettings.GlobalizePath("res://");
	public Action onQuitToMenu;

	// Null until it has been read.
	public DialogueWorkspace Workspace { get; private set; }
	// What the views show beside a line. Made with the workspace.
	public DialogueMarks Marks { get; private set; }

	IReadOnlyList<IDialogueView> Views => new IDialogueView[] { characterList, characterHeader, rowList, scriptView, graphView, preview, shopView, inspector, problemsPanel, searchPanel };

	readonly DialogueScriptNames _scriptNames = new DialogueScriptNames();
	DialogueFile _conflict;
	bool _repaintQueued;
	bool _indexing;
	Action _confirmed;
	// Goes to the menu or the desktop, once nothing would be lost.
	Action _leave;

	public override void _Ready()
	{
		// Closing the window has to ask about unsaved changes first.
		GetTree().AutoAcceptQuit = false;
		backButton.Pressed += () => Leave(() => onQuitToMenu?.Invoke());
		saveButton.Pressed += () => Save();
		undoButton.Pressed += Undo;
		redoButton.Pressed += Redo;
		reloadButton.Pressed += () => Settle(Workspace.Reload);
		keepButton.Pressed += () => Settle(Workspace.KeepMine);
		diskTimer.Timeout += CheckDisk;
		question.Confirmed += () => _confirmed();
		unsavedQuestion.Confirmed += OnSaveAndLeave;
		unsavedQuestion.AddButton(dontSaveLabel, right: true).Pressed += () =>
		{
			unsavedQuestion.Hide();
			_leave();
		};
		diskBar.Visible = false;
		PaintToolbar();
		_ = Read();
	}

	public override void _ExitTree()
	{
		GetTree().AutoAcceptQuit = true;
	}

	async Task Read()
	{
		Say("Reading the dialogue...");
		string root = RepoRoot;
		DialogueLimits limits = settings.Limits;
		int undoSteps = settings.undoSteps;
		DialogueWorkspace workspace;
		try
		{
			workspace = await Task.Run(() => DialogueWorkspace.Open(root, limits, undoSteps));
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			GD.PushError($"[DialogueEditor] {e}");
			Say($"The dialogue could not be read: {e.Message}", isProblem: true);
			return;
		}
		if (!IsInstanceValid(this) || !IsInsideTree())
		{
			return;
		}
		Workspace = workspace;
		Marks = new DialogueMarks(this);
		Workspace.ScriptUse = _scriptNames.Find;
		foreach (IDialogueView view in Views)
		{
			view.Open(this);
		}
		Workspace.Changed += OnChanged;
		Workspace.SelectionChanged += QueueRepaint;
		if (Workspace.Files.Count > 0)
		{
			Workspace.Select(Workspace.Files[0]);
		}
		diskTimer.Start();
		Say("");
		QueueRepaint();
	}

	// ---- Painting --------------------------------------------------------------------

	// Once at the end of the frame: one edit can change several things, and a list
	// cannot rebuild itself inside its own click.
	void QueueRepaint()
	{
		if (!_repaintQueued)
		{
			_repaintQueued = true;
			Callable.From(Repaint).CallDeferred();
		}
	}

	// What the status line says is about how things stood before.
	void OnChanged()
	{
		Say("");
		QueueRepaint();
	}

	void Repaint()
	{
		_repaintQueued = false;
		if (!IsInsideTree())
		{
			return;
		}
		foreach (IDialogueView view in Views)
		{
			view.Repaint();
		}
		PaintToolbar();
	}

	void PaintToolbar()
	{
		DialogueHistory history = Workspace?.History;
		string undo = history?.Current?.Name ?? history?.NextUndo?.Name;
		string redo = history?.NextRedo?.Name;
		undoButton.Disabled = undo == null;
		undoButton.TooltipText = $"Undo {undo} (Ctrl+Z)";
		redoButton.Disabled = redo == null;
		redoButton.TooltipText = $"Redo {redo} (Ctrl+Y)";
		saveButton.Disabled = Workspace == null;
	}

	// The status line. Not for anything that must be read before going on.
	public void Say(string text, bool isProblem = false)
	{
		status.Text = text;
		status.TooltipText = text;
		status.SelfModulate = isProblem ? settings.errorColor : Colors.White;
	}

	public void Tell(string text)
	{
		message.DialogText = text;
		message.PopupCentered();
	}

	public void Confirm(string text, string yes, Action confirmed)
	{
		_confirmed = confirmed;
		question.DialogText = text;
		question.OkButtonText = yes;
		question.PopupCentered();
	}

	// ---- Keys ------------------------------------------------------------------------

	// Before the focused box gets the key: a text box has an undo of its own, which
	// knows nothing of the other views.
	public override void _Input(InputEvent input)
	{
		if (Workspace == null || input is not InputEventKey { Pressed: true } key || !key.IsCommandOrControlPressed() || key.AltPressed)
		{
			return;
		}
		if (key.Keycode == Key.Tab)
		{
			centre.CurrentTab = (centre.CurrentTab + (key.ShiftPressed ? centre.GetTabCount() - 1 : 1)) % centre.GetTabCount();
		}
		else if (key.Keycode == Key.F && key.ShiftPressed)
		{
			bottom.CurrentTab = searchPanel.GetIndex();
			searchPanel.Begin();
		}
		else if (key.Keycode == Key.S)
		{
			Save();
		}
		else if (key.Keycode == Key.Z && !key.ShiftPressed)
		{
			Undo();
		}
		else if (key.Keycode is Key.Y or Key.Z)
		{
			Redo();
		}
		else
		{
			return;
		}
		GetViewport().SetInputAsHandled();
	}

	// Applies what boxes hold and have not handed on yet. Call before anything that
	// must see it.
	void ApplyTyped()
	{
		inspector.ApplyTyped();
		scriptView.ApplyTyped();
		graphView.ApplyTyped();
		shopView.ApplyTyped();
	}

	void Undo()
	{
		ApplyTyped();
		Workspace.Undo();
	}

	void Redo()
	{
		ApplyTyped();
		Workspace.Redo();
	}

	// ---- Rows ------------------------------------------------------------------------

	// Deletes a row of the selected character, saying why not, or asking first when
	// something outside dialogue may name its id. `done` runs once it is gone.
	public void DeleteRow(DialogueRow row, Action done = null)
	{
		DialogueFile file = Workspace.SelectedFile;
		if (row == null || file?.CanEdit != true)
		{
			return;
		}
		string why = Workspace.WhyNotDeleteRow(file, row);
		if (why != null)
		{
			Say(why, isProblem: true);
			return;
		}
		void Delete()
		{
			Workspace.DeleteRow(file, row);
			done?.Invoke();
		}
		string breaks = Workspace.DeleteBreaks(row);
		if (breaks != null)
		{
			Confirm($"{breaks}\n\nDelete line {row.Line} anyway?", "Delete", Delete);
		}
		else
		{
			Delete();
		}
	}

	// ---- Saving ----------------------------------------------------------------------

	// True when everything is saved and the compiled files are up to date.
	bool Save()
	{
		ApplyTyped();
		DialogueSaveResult result = Workspace.Save();
		if (result.Conflicts.Count > 0)
		{
			ShowConflicts(result.Conflicts);
			Say("Not saved: choose what to do with the file that changed on disk first", isProblem: true);
			return false;
		}
		string saved = result.Saved.Count == 0 ? "Nothing to save" : $"Saved {string.Join(", ", result.Saved.ConvertAll(f => f.Character))}";
		if (result.Compiled)
		{
			Say(saved + (result.Written > 0 ? $". Compiled files written: {result.Written}" : ""));
			return true;
		}
		DialogueProblem first = result.Blockers[0];
		Say(Workspace.HasUnsaved ? $"Not saved: {first.Message}"
			: $"{saved}, but not compiled: the build will fail until every error is fixed ({result.Blockers.Count}, first {first.Where})", isProblem: true);
		return false;
	}

	public override void _Notification(int what)
	{
		if (what == NotificationWMCloseRequest && IsInsideTree())
		{
			Leave(() => GetTree().Quit());
		}
		else if (what == NotificationApplicationFocusIn && Workspace != null)
		{
			CheckDisk();
			_ = RefreshIndex();
		}
	}

	void Leave(Action leave)
	{
		ApplyTyped();
		Workspace?.Commit();
		if (Workspace?.HasUnsaved != true)
		{
			leave();
			return;
		}
		_leave = leave;
		var unsaved = new List<string>();
		foreach (DialogueFile file in Workspace.Files)
		{
			if (file.IsUnsaved)
			{
				unsaved.Add(file.Character);
			}
		}
		unsavedQuestion.DialogText = $"Not saved: {string.Join(", ", unsaved)}";
		unsavedQuestion.PopupCentered();
	}

	// Stays when something is wrong, so that it gets read.
	void OnSaveAndLeave()
	{
		if (Save())
		{
			_leave();
		}
	}

	// ---- Other programs --------------------------------------------------------------

	void CheckDisk()
	{
		ShowConflicts(Workspace.TakeDiskChanges());
	}

	// One at a time.
	void ShowConflicts(List<DialogueFile> conflicts)
	{
		_conflict = conflicts.Count > 0 ? conflicts[0] : null;
		diskBar.Visible = _conflict != null;
		if (_conflict != null)
		{
			diskLabel.Text = $"{_conflict.Character} was changed by another program."
				+ (_conflict.IsUnsaved ? " Reloading replaces your unsaved changes to it; undo brings them back." : "");
		}
	}

	void Settle(Action<DialogueFile> how)
	{
		how(_conflict);
		CheckDisk();
	}

	// For a resource made or renamed in the Godot editor while this window was behind
	// it.
	async Task RefreshIndex()
	{
		if (_indexing)
		{
			return;
		}
		_indexing = true;
		try
		{
			string root = Workspace.RepoRoot;
			var problems = new DialogueProblemList();
			DialogueNameIndex index = await Task.Run(() => DialogueWorkspace.MakeIndex(root, problems));
			if (IsInstanceValid(this) && IsInsideTree())
			{
				Workspace.UseIndex(index, problems);
			}
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			// Something is being written there. The next return to the window retries.
			GD.PushWarning($"[DialogueEditor] {e.Message}");
		}
		finally
		{
			_indexing = false;
		}
	}
}
