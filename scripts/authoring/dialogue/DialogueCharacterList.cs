using System.Collections.Generic;
using Godot;

// The characters of one world, with how many errors and warnings each has.
[GlobalClass]
public partial class DialogueCharacterList : Control, IDialogueView
{
	const int NameColumn = 0;
	const int ErrorsColumn = 1;
	const int WarningsColumn = 2;

	[Export] public OptionButton worldPicker;
	[Export] public Tree tree;
	// Pixels; 0 takes the room the others leave.
	[Export] public int[] columnWidths = { 0, 40, 55 };
	[Export] public Button newButton;
	[Export] public Button deleteButton;
	[Export] public string unsavedMark = "* ";

	readonly List<DialogueFile> _shown = new List<DialogueFile>();
	DialogueEditor _editor;
	// The selected character's world, or one with no characters.
	string _world;

	DialogueWorkspace Workspace => _editor.Workspace;

	public void Open(DialogueEditor editor)
	{
		_editor = editor;
		DialogueWidgets.SetColumns(tree, columnWidths, "Character", "Err", "Warn");
		worldPicker.ItemSelected += index => ShowWorld(Workspace.Worlds[(int)index].Name);
		tree.ItemSelected += OnItemSelected;
		newButton.Pressed += OnNewPressed;
		deleteButton.Pressed += OnDeletePressed;
	}

	void ShowWorld(string world)
	{
		_world = world;
		foreach (DialogueFile file in Workspace.Files)
		{
			if (file.World == world)
			{
				Workspace.Select(file);
				return;
			}
		}
		Workspace.Select(null);
		Repaint();
	}

	public void Repaint()
	{
		_world = Workspace.SelectedFile?.World ?? _world ?? Workspace.Worlds[0].Name;
		var errors = new Dictionary<string, int>();
		var warnings = new Dictionary<string, int>();
		foreach (DialogueProblem problem in Workspace.Problems.All)
		{
			if (problem.File != null)
			{
				Dictionary<string, int> counts = problem.IsError ? errors : warnings;
				counts[problem.File] = counts.GetValueOrDefault(problem.File) + 1;
			}
		}

		_shown.Clear();
		worldPicker.Clear();
		foreach (DialogueWorld world in Workspace.Worlds)
		{
			int characters = 0;
			int broken = 0;
			foreach (DialogueFile file in Workspace.Files)
			{
				if (file.World == world.Name)
				{
					characters++;
					broken += errors.GetValueOrDefault(file.Path);
					if (world.Name == _world)
					{
						_shown.Add(file);
					}
				}
			}
			worldPicker.AddItem($"{world.Name} ({characters})" + (broken > 0 ? $", errors: {broken}" : ""));
			if (world.Name == _world)
			{
				worldPicker.Select(worldPicker.ItemCount - 1);
			}
		}

		DialogueWidgets.Resize(tree, _shown.Count);
		TreeItem item = tree.GetRoot().GetFirstChild();
		foreach (DialogueFile file in _shown)
		{
			item.SetText(NameColumn, (file.IsUnsaved ? unsavedMark : "") + file.Character);
			ShowCount(item, ErrorsColumn, errors.GetValueOrDefault(file.Path), _editor.settings.errorColor);
			ShowCount(item, WarningsColumn, warnings.GetValueOrDefault(file.Path), _editor.settings.warningColor);
			if (file == Workspace.SelectedFile && !item.IsSelected(NameColumn))
			{
				item.Select(NameColumn);
				tree.ScrollToItem(item);
			}
			item = item.GetNext();
		}
		deleteButton.Disabled = Workspace.SelectedFile == null;
	}

	static void ShowCount(TreeItem item, int column, int count, Color color)
	{
		item.SetText(column, count > 0 ? count.ToString() : "");
		item.SetCustomColor(column, color);
	}

	void OnItemSelected()
	{
		int index = tree.GetSelected().GetIndex();
		// The one already open keeps its selected row.
		if (index < _shown.Count && _shown[index] != Workspace.SelectedFile)
		{
			Workspace.Select(_shown[index]);
		}
	}

	void OnNewPressed()
	{
		_editor.namePrompt.Ask($"New character in {_world}", "", Workspace.WhyNotNew, name =>
		{
			Workspace.New(_world, name);
			_editor.Tell($"Nobody speaks {name}'s conversation yet.\n\nSave, then point an NpcData at {name}_conversation.tres in the Godot inspector.");
		});
	}

	void OnDeletePressed()
	{
		DialogueFile file = Workspace.SelectedFile;
		List<string> users = DialogueReferences.To(Workspace.RepoRoot, file.World, file.Character);
		if (users.Count > 0)
		{
			_editor.Tell($"{file.Character} cannot be deleted while something uses its conversation:\n\n{string.Join("\n", users)}");
			return;
		}
		_editor.Confirm($"Delete {file.Character} for good? Its dialogue, graph layout and compiled conversation all go, and undo does not bring them back.", "Delete", () =>
		{
			string why = Workspace.Delete(file);
			_editor.Say(why ?? $"Deleted {file.Character}", isProblem: why != null);
		});
	}
}
