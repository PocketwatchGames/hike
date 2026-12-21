using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

// The content comparison in both directions. The dangerous mistake is a wrong
// "equal", which would silently drop an edit.
static class TresContentTests
{
	static string Compiled(params string[] rows)
	{
		using var tree = new TestTree();
		tree.Guard(rows);
		return tree.Conversation(tree.Compile(), "guard");
	}

	// Every kind of resource the writer can write: a conversation, and the npcvars.
	static string[] CompiledEverything()
	{
		using var tree = new TestTree();
		tree.Guard(CompilerTests.Everything);
		DialogueCompilation compilation = tree.Compile();
		return new[] { tree.Conversation(compilation, "guard"), compilation.Outputs[DialoguePaths.CompiledVariables(tree.Root)] };
	}

	// What the Godot editor does to a file it re-saves, as seen in committed ones:
	// sections and properties in another order, an untouched property written as
	// null, a value equal to its default dropped, arrays given their type.
	public static string Resave(string text)
	{
		MatchCollection externals = Regex.Matches(text, @"^\[ext_resource [^\n]*\]\n", RegexOptions.Multiline);
		var sections = new List<string>(Regex.Split(text, @"^(?=\[(?:sub_)?resource\b)", RegexOptions.Multiline));
		var result = new List<string> { sections[0].Substring(0, sections[0].IndexOf('\n') + 1).Replace("format=3", "load_steps=9 format=3"), "\n" };
		for (int i = externals.Count - 1; i >= 0; i--)
		{
			result.Add(externals[i].Value);
		}
		result.Add("\n");
		for (int i = sections.Count - 2; i > 0; i--)
		{
			result.Add(ResaveSection(sections[i], text));
		}
		result.Add(ResaveSection(sections[^1], text).TrimEnd('\n') + "\n");
		return string.Join("", result).Replace("ExtResource(\"Script_", "ExtResource(\"9_").Replace("id=\"Script_", "id=\"9_");
	}

	static string ResaveSection(string section, string text)
	{
		string id = Regex.Match(section, @"script = ExtResource\(""([^""]*)""\)").Groups[1].Value;
		string className = Regex.Match(text, $@"/(\w+)\.cs"" id=""{Regex.Escape(id)}""").Groups[1].Value;
		string tag = section.Substring(0, section.IndexOf('\n') + 1);
		var properties = new List<string>();
		foreach (Match match in Regex.Matches(section.Substring(tag.Length), @"^(\w+) = (.*?)\n(?=\w+ = |\n|\z)", RegexOptions.Multiline | RegexOptions.Singleline))
		{
			properties.Add(match.Value);
		}
		properties.Reverse();
		foreach (KeyValuePair<string, string> pair in TresContent.Defaults[className])
		{
			string written = properties.Find(p => p.StartsWith(pair.Key + " = "));
			if (written == null && pair.Value == "null")
			{
				properties.Add($"{pair.Key} = null\n");
			}
			else if (written == $"{pair.Key} = {pair.Value}\n")
			{
				properties.Remove(written);
			}
			else if (written != null && written.StartsWith(pair.Key + " = ["))
			{
				properties[properties.IndexOf(written)] = written.Replace(" = [", $" = Array[ExtResource(\"{id}\")]([").TrimEnd('\n') + ")\n";
			}
		}
		properties.Add("metadata/_custom_type_script = \"uid://whatever\"\n");
		return tag + string.Join("", properties) + "\n";
	}

	public static void AnEditorResaveIsEqual()
	{
		foreach (string text in CompiledEverything())
		{
			string resaved = Resave(text);
			Check.True(resaved != text, "the re-save changed nothing");
			Check.True(TresContent.AreEqual(text, resaved), "a re-save should be equal:\n" + resaved);
			Check.True(TresContent.AreEqual(resaved, text), "in either order");
		}
	}

	// Laid out exactly as the editor re-saved the committed hermit conversation.
	public static void ARealEditorResaveIsEqual()
	{
		const string resaved = """
			[gd_resource type="Resource" script_class="ConversationData" format=3]

			[ext_resource type="Resource" uid="uid://data0dialoguescripts0actions0openshop" path="res://resources/data/dialogue_scripts/actions/open_shop.tres" id="Act_open_shop"]
			[ext_resource type="Script" uid="uid://conversationbranch" path="res://scripts/ConversationBranch.cs" id="Script_ConversationBranch"]
			[ext_resource type="Script" uid="uid://conversationdata" path="res://scripts/ConversationData.cs" id="Script_ConversationData"]
			[ext_resource type="Script" uid="uid://conversationentry" path="res://scripts/ConversationEntry.cs" id="Script_ConversationEntry"]
			[ext_resource type="Script" uid="uid://conversationline" path="res://scripts/ConversationLine.cs" id="Script_ConversationLine"]

			[sub_resource type="Resource" id="Line_greeting_1"]
			script = ExtResource("Script_ConversationLine")
			locKey = &"guard_greeting_01"
			startActions = null
			completeActions = Array[Object]([ExtResource("Act_open_shop")])

			[sub_resource type="Resource" id="Branch_greeting"]
			script = ExtResource("Script_ConversationBranch")
			name = &"greeting"
			lines = Array[ExtResource("Script_ConversationLine")]([SubResource("Line_greeting_1")])
			exitGroup = null

			[sub_resource type="Resource" id="Entry_1"]
			script = ExtResource("Script_ConversationEntry")
			branch = &"greeting"
			actions = null

			[resource]
			script = ExtResource("Script_ConversationData")
			entryBranches = [SubResource("Entry_1")]
			branches = [SubResource("Branch_greeting")]
			responseGroups = []
			nameLocKey = null
			descriptionLocKey = null
			shopLines = null
			""";
		string compiled = Compiled(TestTree.Row("greeting", "Hi.", id: "guard_greeting_01", complete: "open_shop"));
		Check.True(TresContent.AreEqual(resaved, compiled), "should be equal to:\n" + compiled);
	}

	public static void AnyOneCharacterChangedIsDifferent()
	{
		foreach (string text in CompiledEverything())
		{
			int tried = 0;
			for (int i = 0; i < text.Length; i++)
			{
				if (!char.IsAsciiLetterOrDigit(text[i]))
				{
					continue;
				}
				string changed = text.Substring(0, i) + (text[i] == '7' ? '8' : '7') + text.Substring(i + 1);
				int from = Math.Max(0, i - 60);
				Check.True(!TresContent.AreEqual(text, changed), $"a change at {i} went unnoticed: ...{changed.Substring(from, Math.Min(120, text.Length - from))}...");
				tried++;
			}
			Check.True(tried > 500, "too little was tried");
		}
	}

	// A line removed is equal only when it said what the class already defaults to.
	public static void ARemovedPropertyIsDifferentUnlessItWasTheDefault()
	{
		var defaults = new HashSet<string> { "op = 0", "operand = 0", "operand = 1", "threshold = 1", "type = 0" };
		foreach (string text in CompiledEverything())
		{
			int dropped = 0;
			foreach (Match line in Regex.Matches(text, @"^(\w+ = [^\n]*[^{\n])\n", RegexOptions.Multiline))
			{
				bool equal = TresContent.AreEqual(text, text.Remove(line.Index, line.Length));
				Check.True(!equal || defaults.Contains(line.Groups[1].Value), $"removing '{line.Groups[1].Value}' went unnoticed");
				dropped += equal ? 1 : 0;
			}
			Check.True(dropped > 0, "no default was ever dropped, so this tested one direction only");
		}
	}

	public static void RealChangesAreDifferent()
	{
		string text = CompiledEverything()[0];
		void Differ(string find, string replace, string why)
		{
			int at = text.IndexOf(find, StringComparison.Ordinal);
			Check.True(at >= 0, $"'{find}' is not in the compiled text");
			string changed = text.Substring(0, at) + replace + text.Substring(at + find.Length);
			Check.True(!TresContent.AreEqual(text, changed), why + " went unnoticed");
			Check.True(!TresContent.AreEqual(changed, text), why + " went unnoticed the other way round");
		}
		Differ("dismissable = false\n", "", "becoming dismissable");
		Differ("disabled = false\n", "", "enable becoming disable");
		Differ("below = true\n", "", "a gate turned round");
		string writesFalse = "script = ExtResource(\"Script_SetScriptVarAction\")\nvariable = &\"guard_met\"\nop = 0\n";
		Differ(writesFalse + "operand = 0\n", writesFalse, "writing false becoming writing true");
		Differ("count = 3\n", "", "three items becoming one");
		Differ("percent = 10\n", "", "a tenth of a language becoming all of it");
		Differ("SubResource(\"Entry_1\"), SubResource(\"Entry_2\")", "SubResource(\"Entry_2\"), SubResource(\"Entry_1\")", "openings swapped");
		Differ("SubResource(\"Entry_1\"), ", "", "an opening removed");
		Differ("exitGroup = &\"ask\"", "exitGroup = null", "an exit removed");
		Differ("exitGroup = &\"ask\"", "exitGroup = \"ask\"", "a StringName becoming a String");
		Differ("lines = [SubResource(\"Line_bye_1\")]", "lines = null", "a list becoming null");
		Differ("[resource]\n", "[resource]\nresource_name = \"x\"\n", "a property nobody knows");
		Differ("[resource]\n", "[resource]\nmetadata/note = \"x\"\n", "metadata nobody knows");
		Differ("[resource]\n", "[resource]\nlines = []\n", "a property of another class");
		Differ("[resource]\n", "[sub_resource type=\"Resource\" id=\"Extra\"]\n\n[resource]\n", "an extra sub-resource");
		Differ("trade_done\": &\"guard_shop_trade_done\"", "trade_done\": &\"guard_shop_greet_trade\"", "a shop line changed");
		Differ("&\"trade_done\": ", "&\"greet_trade\": ", "a shop moment repeated");
		Differ("Array[Object]", "Array[Resource]", "two element types that disagree");
	}

	public static void LayoutIsNotAChange()
	{
		string text = CompiledEverything()[0];
		void Same(string find, string replace)
		{
			Check.True(text.Contains(find), $"'{find}' is not in the compiled text");
			Check.True(TresContent.AreEqual(text, text.Replace(find, replace)), $"'{replace}' for '{find}' should be equal");
		}
		Same("\n", "\r\n");
		Same("threshold = 0.5", "threshold = 0.500000001");
		Same("threshold = 1", "threshold = 1.0");
		Same("percent = 10", "percent = 10.0");
		Same("&\"greet_trade\": &\"guard_shop_greet_trade\",\n&\"trade_done\": &\"guard_shop_trade_done\"",
			"&\"trade_done\": &\"guard_shop_trade_done\", &\"greet_trade\": &\"guard_shop_greet_trade\"");
	}

	public static void WhatDoesNotParseIsNeverEqual()
	{
		string text = CompiledEverything()[0];
		foreach (string broken in new[]
		{
			"", "x", text.Substring(0, text.Length / 2), text.Replace("[resource]", ""), text + "stray", text + text, "\uFEFF" + text, "; a comment\n" + text,
			text.Replace("branches = [", "branches = [,"), text.Replace("name = &\"greeting\"", "name = &\"gree\\qting\""),
			text.Replace("name = &\"greeting\"", "name = &\"greeting\"\nname = &\"greeting\""), text.Replace("SubResource(\"Entry_1\")", "SubResource(\"Entry_99\")"),
		})
		{
			string start = broken.Substring(0, Math.Min(80, broken.Length));
			Check.True(!TresContent.AreEqual(broken, broken), $"text that cannot be read is equal to nothing, itself included: {start}");
			Check.True(!TresContent.AreEqual(text, broken), $"nor to the real thing: {start}");
		}
	}

	// TresContent.Defaults repeats what the C# classes say. If one changes and
	// the other does not, a file could be called equal when it is not.
	public static void DefaultsMatchTheClasses()
	{
		var sources = new Dictionary<string, string>();
		foreach (string path in Directory.EnumerateFiles(Path.Combine(Check.RepoRoot, "scripts"), "*.cs", SearchOption.AllDirectories))
		{
			sources[Path.GetFileNameWithoutExtension(path)] = Regex.Replace(File.ReadAllText(path), @"//[^\n]*", "");
		}
		foreach (KeyValuePair<string, IReadOnlyDictionary<string, string>> row in TresContent.Defaults)
		{
			var exported = new SortedDictionary<string, string>(StringComparer.Ordinal);
			for (string name = row.Key; name != "Resource"; name = Regex.Match(sources[name], $@"\bclass {name}\s*:\s*(\w+)").Groups[1].Value)
			{
				Check.True(sources.ContainsKey(name), $"no source for '{name}', a base of {row.Key}");
				MatchCollection fields = Regex.Matches(sources[name], @"\[Export\b[^\]]*\]\s*public\s+([\w.<>, ]+?)\s+(\w+)\s*(?:=\s*([^;]+))?;");
				Check.Equal(Regex.Matches(sources[name], @"\[Export\b").Count, fields.Count, $"exports of {name} this test can read");
				foreach (Match field in fields)
				{
					exported[field.Groups[2].Value] = DefaultOf(field.Groups[1].Value, field.Groups[3].Value.Trim(), sources);
				}
			}
			var expected = new SortedDictionary<string, string>(new Dictionary<string, string>(row.Value), StringComparer.Ordinal);
			Check.Equal(string.Join(", ", exported), string.Join(", ", expected), $"TresContent.Defaults[\"{row.Key}\"] against the class");
		}
	}

	static string DefaultOf(string type, string initializer, Dictionary<string, string> sources)
	{
		if (initializer.Length == 0)
		{
			return type == "bool" ? "false" : type is "int" or "float" || EnumBody(type, sources) != null ? "0" : "null";
		}
		if (initializer == "new()")
		{
			return "[]";
		}
		Match member = Regex.Match(initializer, @"^(\w+)\.(\w+)$");
		if (!member.Success)
		{
			return Regex.Replace(initializer, @"^([\d.]+)f$", "$1");
		}
		string body = EnumBody(member.Groups[1].Value, sources);
		if (body != null)
		{
			return Array.FindIndex(body.Split(','), m => m.Trim() == member.Groups[2].Value).ToString();
		}
		return Regex.Match(sources[member.Groups[1].Value], $@"\bconst \w+ {member.Groups[2].Value} = ([\d.]+)f?;").Groups[1].Value;
	}

	static string EnumBody(string name, Dictionary<string, string> sources)
	{
		foreach (string source in sources.Values)
		{
			Match match = Regex.Match(source, $@"\benum {Regex.Escape(name)}\s*\{{([^}}]*)\}}");
			if (match.Success)
			{
				return match.Groups[1].Value;
			}
		}
		return null;
	}
}
