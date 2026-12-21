using System;
using System.Collections.Generic;
using System.Globalization;

// Do two .tres texts load to the same data? The Godot editor re-saves a compiled
// conversation in a layout of its own - sections and properties reordered,
// defaults dropped or spelled out as null, arrays given their type - and none of
// that is a change.
//
// Wrongly answering "equal" silently drops an author's edit; wrongly answering
// "different" only rewrites a file. So every doubt is "different": a file that
// does not parse, a class or property with no known default, a sub-resource
// under another id (a language lesson is saved by its id), a reference whose uid
// or type differs.
public static class TresContent
{
	// The default of every exported property on the classes DialogueTresWriter
	// writes, as the .tres literal for it: what a property missing from the file
	// loads as. The dialogue tests hold this against the C# sources.
	public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Defaults = new Dictionary<string, IReadOnlyDictionary<string, string>>
	{
		["ConversationData"] = Row("entryBranches", "null", "branches", "null", "responseGroups", "null", "nameLocKey", "null", "descriptionLocKey", "null", "shopLines", "null"),
		["ConversationEntry"] = Row("condition", "null", "branch", "null", "actions", "null"),
		["ConversationBranch"] = Row("name", "null", "language", "null", "lines", "[]", "exitGroup", "null", "isPrimaryGroupEntry", "false", "dismissable", "true"),
		["ConversationLine"] = Row("locKey", "null", "startActions", "null", "completeActions", "null"),
		["ConversationResponse"] = Row("textLocKey", "null", "language", "null", "condition", "null", "destination", "null", "startActions", "null", "completeActions", "null"),
		["ConversationResponseGroup"] = Row("name", "null", "responses", "null"),
		["ScriptVarCondition"] = Row("variable", "null", "op", "0", "operand", "0", "description", "\"\""),
		["UnderstandsLanguageCondition"] = Row("language", "null", "threshold", "1", "below", "false", "description", "\"\""),
		["SetScriptVarAction"] = Row("variable", "null", "op", "0", "operand", "1", "description", "\"\""),
		["DropLootAction"] = Row("loot", "[]", "description", "\"\""),
		["ItemCount"] = Row("descriptor", "null", "count", "1"),
		["ItemDescriptor"] = Row("item", "null", "statusEffects", "[]", "level", "0"),
		["TeachAction"] = Row("concepts", "[]", "description", "\"\""),
		["LanguageTeachable"] = Row("language", "null", "percent", "100"),
		["RecipeTeachable"] = Row("recipe", "null"),
		["RegionTeachable"] = Row("region", "null"),
		["ItemTeachable"] = Row("item", "null"),
		["MobTeachable"] = Row("species", "null"),
		["StartQuestAction"] = Row("quest", "null", "description", "\"\""),
		["CompleteQuestAction"] = Row("quest", "null", "description", "\"\""),
		["AddStatusEffectAction"] = Row("effect", "null", "description", "\"\""),
		["SetSpeakerBehaviorAction"] = Row("behavior", "null", "description", "\"\""),
		["ReappearAction"] = Row("place", "null", "description", "\"\""),
		["SetEntityDisabledAction"] = Row("entity", "null", "disabled", "true", "description", "\"\""),
		["ScriptVariableRegistry"] = Row("variables", "[]"),
		["ScriptVariableData"] = Row("id", "null", "type", "0", "defaultValue", "0", "description", "\"\""),
	};

	// The editor's note of which script a resource was made from; the script
	// property already says it.
	const string EditorTypeNote = "metadata/_custom_type_script";
	const string ScriptProperty = "script";

	public static bool AreEqual(string a, string b)
	{
		TresDocument left = TresDocument.Parse(a);
		TresDocument right = TresDocument.Parse(b);
		if (left == null || right == null || left.Uid != right.Uid || left.Type != right.Type || left.ScriptClass != right.ScriptClass
			|| left.Format != right.Format || left.SubResources.Count != right.SubResources.Count)
		{
			return false;
		}
		foreach (KeyValuePair<string, TresSection> pair in left.SubResources)
		{
			if (!right.SubResources.TryGetValue(pair.Key, out TresSection other) || !SameSection(pair.Value, other))
			{
				return false;
			}
		}
		return SameSection(left.Root, right.Root);
	}

	static bool SameSection(TresSection a, TresSection b)
	{
		if (a.Type != b.Type || a.ClassName != b.ClassName)
		{
			return false;
		}
		IReadOnlyDictionary<string, string> defaults = null;
		if (a.ClassName != null)
		{
			Defaults.TryGetValue(a.ClassName, out defaults);
		}
		var names = new HashSet<string>(a.Properties.Keys, StringComparer.Ordinal);
		names.UnionWith(b.Properties.Keys);
		foreach (string name in names)
		{
			if (name == EditorTypeNote)
			{
				continue;
			}
			string literal = null;
			bool known = defaults != null && defaults.TryGetValue(name, out literal);
			a.Properties.TryGetValue(name, out TresValue left);
			b.Properties.TryGetValue(name, out TresValue right);
			if (left == null || right == null)
			{
				if (!known)
				{
					return false;
				}
				left ??= TresDocument.ParseLiteral(literal);
				right ??= TresDocument.ParseLiteral(literal);
			}
			if (!SameValue(left, right, known || name == ScriptProperty))
			{
				return false;
			}
		}
		return true;
	}

	// `declared`: the C# field decides a collection's element type, so a literal
	// that leaves it out loads the same as one that says it, and a number's
	// spelling does not matter.
	static bool SameValue(TresValue a, TresValue b, bool declared)
	{
		if (a.Kind == ETresValue.Number && b.Kind == ETresValue.Number)
		{
			return declared ? SameNumber(a.Text, b.Text) : a.Text == b.Text;
		}
		if (a.Kind != b.Kind || a.Text != b.Text || a.Items.Count != b.Items.Count)
		{
			return false;
		}
		if (a.ElementType != b.ElementType && !(declared && (a.ElementType == null || b.ElementType == null)))
		{
			return false;
		}
		if (a.Kind == ETresValue.Dictionary)
		{
			return SameEntries(a, b, declared);
		}
		for (int i = 0; i < a.Items.Count; i++)
		{
			if (!SameValue(a.Items[i], b.Items[i], declared))
			{
				return false;
			}
		}
		return true;
	}

	// Keys and values alternate in Items. Their order is not data. A key repeated
	// on either side matches twice or leaves another unmatched, so it differs.
	static bool SameEntries(TresValue a, TresValue b, bool declared)
	{
		var matched = new HashSet<int>();
		for (int i = 0; i < a.Items.Count; i += 2)
		{
			for (int j = 0; j < b.Items.Count; j += 2)
			{
				if (!SameValue(a.Items[i], b.Items[j], declared))
				{
					continue;
				}
				if (!matched.Add(j) || !SameValue(a.Items[i + 1], b.Items[j + 1], declared))
				{
					return false;
				}
			}
		}
		return matched.Count * 2 == a.Items.Count;
	}

	static bool SameNumber(string a, string b)
	{
		bool aWhole = long.TryParse(a, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long aLong);
		bool bWhole = long.TryParse(b, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long bLong);
		if (aWhole && bWhole)
		{
			return aLong == bLong;
		}
		if (!double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double aReal)
			|| !double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double bReal))
		{
			return false;
		}
		// Every float these classes export is a C# float, and the editor may print
		// one at double precision (0.6 as 0.6000000238418579).
		return aWhole || bWhole ? aReal == bReal : (float)aReal == (float)bReal;
	}

	static IReadOnlyDictionary<string, string> Row(params string[] pairs)
	{
		var row = new Dictionary<string, string>(StringComparer.Ordinal);
		for (int i = 0; i < pairs.Length; i += 2)
		{
			row[pairs[i]] = pairs[i + 1];
		}
		return row;
	}
}
