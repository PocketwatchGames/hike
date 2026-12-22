using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

// Where a character's branches and groups sit in the flow graph:
// <character>.layout.json beside its dialogue file, one line per node, sorted.
// Kept apart so that moving a node never touches the dialogue. A node with no
// entry is placed automatically; the build never reads this.
public sealed class DialogueLayout
{
	readonly SortedDictionary<string, (int X, int Y)> _positions = new SortedDictionary<string, (int X, int Y)>(StringComparer.Ordinal);

	// A branch and a group may share a name, so a node's key says which it is.
	public static string Branch(string name)
	{
		return "branch:" + name;
	}

	public static string Group(string name)
	{
		return "group:" + name;
	}

	public IReadOnlyCollection<string> Nodes => _positions.Keys;

	public bool TryGet(string node, out (int X, int Y) position)
	{
		return _positions.TryGetValue(node, out position);
	}

	// Rounded to whole pixels.
	public void Set(string node, double x, double y)
	{
		_positions[node] = (Round(x), Round(y));
	}

	public void Remove(string node)
	{
		_positions.Remove(node);
	}

	public void Rename(string from, string to)
	{
		if (_positions.Remove(from, out (int X, int Y) position))
		{
			_positions[to] = position;
		}
	}

	public DialogueLayout Copy()
	{
		var copy = new DialogueLayout();
		copy.CopyFrom(this);
		return copy;
	}

	public void CopyFrom(DialogueLayout other)
	{
		_positions.Clear();
		foreach (KeyValuePair<string, (int X, int Y)> node in other._positions)
		{
			_positions.Add(node.Key, node.Value);
		}
	}

	static int Round(double value)
	{
		return (int)Math.Round(value, MidpointRounding.AwayFromZero);
	}

	// Empty when there is no file. One that cannot be understood is a warning and
	// also reads as empty: only positions are lost.
	public static DialogueLayout Read(string path, DialogueProblemList problems)
	{
		var layout = new DialogueLayout();
		if (!File.Exists(path))
		{
			return layout;
		}
		try
		{
			using JsonDocument json = JsonDocument.Parse(File.ReadAllText(path));
			foreach (JsonProperty node in json.RootElement.EnumerateObject())
			{
				if (node.Value.GetArrayLength() != 2)
				{
					throw new FormatException($"'{node.Name}' is not an x and a y");
				}
				layout.Set(node.Name, node.Value[0].GetDouble(), node.Value[1].GetDouble());
			}
			return layout;
		}
		// InvalidOperationException: valid JSON of another shape.
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
		{
			problems.Warn(path, 0, $"cannot read this layout, so every node is placed automatically - {e.Message}");
			return new DialogueLayout();
		}
	}

	public string Write()
	{
		var lines = new List<string>();
		foreach (KeyValuePair<string, (int X, int Y)> node in _positions)
		{
			lines.Add($"  \"{JsonEncodedText.Encode(node.Key, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\": [{node.Value.X}, {node.Value.Y}]");
		}
		return lines.Count == 0 ? "{}\n" : "{\n" + string.Join(",\n", lines) + "\n}\n";
	}

	// Leaves a file that already says the same alone. An empty layout has no file:
	// none is made, and one that was there is removed. False, with an error
	// reported, when it cannot be written.
	public bool Save(string path, DialogueProblemList problems)
	{
		string text = Write();
		try
		{
			if (_positions.Count == 0)
			{
				if (File.Exists(path))
				{
					File.Delete(path);
				}
			}
			else if (!File.Exists(path) || File.ReadAllText(path) != text)
			{
				File.WriteAllText(path, text, new UTF8Encoding(false));
			}
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			problems.Error(path, 0, $"cannot write this file - {e.Message}");
			return false;
		}
	}
}
