using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public enum ETresValue
{
	// A bare word: null, true, false, inf, nan.
	Word,
	Number,
	String,
	StringName,
	NodePath,
	Array,
	// Items alternates key, value.
	Dictionary,
	// Text is the target's path, uid and type - never the file's local id for it,
	// which is layout.
	ExtResource,
	// Text is the sub-resource's id.
	SubResource,
	// Any other constructor, e.g. Vector2(1, 2). Text is its name.
	Call,
}

public sealed class TresValue
{
	public ETresValue Kind;
	public string Text = "";
	public List<TresValue> Items = new List<TresValue>();
	// Array[...] / Dictionary[...]: what the brackets say, null when untyped.
	public string ElementType;
}

public sealed class TresSection
{
	public string Type;
	public Dictionary<string, TresValue> Properties = new Dictionary<string, TresValue>(StringComparer.Ordinal);

	// The C# class of the section's script, from its file name; null without one.
	public string ClassName
	{
		get
		{
			if (!Properties.TryGetValue("script", out TresValue script) || script.Kind != ETresValue.ExtResource)
			{
				return null;
			}
			string path = script.Text.Substring(0, script.Text.IndexOf('\n'));
			int slash = path.LastIndexOf('/');
			return path.EndsWith(".cs", StringComparison.Ordinal) ? path.Substring(slash + 1, path.Length - slash - 4) : null;
		}
	}
}

// A text resource read into plain values, with no Godot running. It covers what
// a generated conversation can contain and refuses the rest: Parse returns null
// for anything it is not sure it understood.
public sealed class TresDocument
{
	public string Type;
	public string ScriptClass;
	public string Uid;
	public string Format;
	// By id, which must be unique.
	public Dictionary<string, TresSection> SubResources = new Dictionary<string, TresSection>(StringComparer.Ordinal);
	public TresSection Root;

	public static TresDocument Parse(string text)
	{
		try
		{
			return new Parser(text).ReadDocument();
		}
		catch (FormatException)
		{
			return null;
		}
	}

	// One property value on its own, e.g. "[]" or "\"\"". Throws on a bad one.
	public static TresValue ParseLiteral(string text)
	{
		return new Parser(text).ReadValue();
	}

	sealed class Parser
	{
		readonly string _text;
		int _at;
		// Local id -> path, uid and type.
		readonly Dictionary<string, string> _externals = new Dictionary<string, string>(StringComparer.Ordinal);
		readonly List<string> _usedSubResources = new List<string>();

		public Parser(string text)
		{
			_text = text;
		}

		public TresDocument ReadDocument()
		{
			var document = new TresDocument();
			SkipSpace();
			Dictionary<string, string> header = ReadTag("gd_resource");
			header.TryGetValue("type", out document.Type);
			header.TryGetValue("script_class", out document.ScriptClass);
			header.TryGetValue("uid", out document.Uid);
			header.TryGetValue("format", out document.Format);
			// load_steps is a progress-bar hint the editor adds or drops.
			AllowOnly(header, "type", "script_class", "uid", "format", "load_steps");

			SkipSpace();
			while (_at < _text.Length)
			{
				if (document.Root != null)
				{
					throw Unsure("a section after [resource]");
				}
				Dictionary<string, string> tag = ReadTag(null);
				switch (tag[TagName])
				{
					case "ext_resource":
						AllowOnly(tag, "type", "uid", "path", "id");
						tag.TryGetValue("uid", out string uid);
						AddUnique(_externals, Required(tag, "id"), $"{Required(tag, "path")}\n{uid}\n{Required(tag, "type")}");
						SkipSpace();
						break;
					case "sub_resource":
						AllowOnly(tag, "type", "id");
						AddUnique(document.SubResources, Required(tag, "id"), ReadProperties(Required(tag, "type")));
						break;
					case "resource":
						AllowOnly(tag);
						document.Root = ReadProperties(document.Type);
						break;
					default:
						throw Unsure($"a [{tag[TagName]}] section");
				}
			}
			if (document.Root == null)
			{
				throw Unsure("no [resource] section");
			}
			foreach (string id in _usedSubResources)
			{
				if (!document.SubResources.ContainsKey(id))
				{
					throw Unsure($"a reference to a missing sub-resource '{id}'");
				}
			}
			return document;
		}

		// Not a legal attribute name, so it cannot meet one.
		const string TagName = "[";

		// `[name key=value ...]`, attributes as plain text.
		Dictionary<string, string> ReadTag(string expected)
		{
			Expect('[');
			var tag = new Dictionary<string, string>(StringComparer.Ordinal) { [TagName] = ReadWord() };
			if (expected != null && tag[TagName] != expected)
			{
				throw Unsure($"[{tag[TagName]}] where [{expected}] belongs");
			}
			SkipSpace();
			while (!Accept(']'))
			{
				string key = ReadWord();
				SkipSpace();
				Expect('=');
				SkipSpace();
				TresValue value = ReadValue();
				if (value.Kind != ETresValue.String && value.Kind != ETresValue.Number)
				{
					throw Unsure($"attribute {key}");
				}
				AddUnique(tag, key, value.Text);
				SkipSpace();
			}
			return tag;
		}

		// `name = value` lines up to the next section or the end.
		TresSection ReadProperties(string type)
		{
			var section = new TresSection { Type = type };
			SkipSpace();
			while (_at < _text.Length && _text[_at] != '[')
			{
				int start = _at;
				while (_at < _text.Length && (char.IsLetterOrDigit(_text[_at]) || _text[_at] == '_' || _text[_at] == '/'))
				{
					_at++;
				}
				string name = _text.Substring(start, _at - start);
				if (name.Length == 0)
				{
					throw Unsure("a property name");
				}
				SkipSpace();
				Expect('=');
				SkipSpace();
				AddUnique(section.Properties, name, ReadValue());
				SkipSpace();
			}
			return section;
		}

		public TresValue ReadValue()
		{
			SkipSpace();
			char c = Peek();
			if (c == '"')
			{
				return new TresValue { Kind = ETresValue.String, Text = ReadString() };
			}
			if (c == '&' || c == '^')
			{
				_at++;
				return new TresValue { Kind = c == '&' ? ETresValue.StringName : ETresValue.NodePath, Text = ReadString() };
			}
			if (c == '[')
			{
				return new TresValue { Kind = ETresValue.Array, Items = ReadItems('[', ']') };
			}
			if (c == '{')
			{
				return ReadDictionary();
			}
			if (c == '-' || c == '+' || char.IsAsciiDigit(c))
			{
				return ReadNumber();
			}
			return ReadWordValue();
		}

		TresValue ReadWordValue()
		{
			string word = ReadWord();
			SkipSpace();
			string elementType = null;
			if ((word == "Array" || word == "Dictionary") && Accept('['))
			{
				var types = new List<string>();
				do
				{
					TresValue type = ReadValue();
					types.Add($"{type.Kind}:{type.Text}");
					SkipSpace();
				}
				while (Accept(','));
				Expect(']');
				elementType = string.Join(",", types);
				SkipSpace();
			}
			// The last value in a file ends the text.
			if (_at == _text.Length || _text[_at] != '(')
			{
				if (elementType != null)
				{
					throw Unsure($"{word}[...] with no value");
				}
				return new TresValue { Kind = ETresValue.Word, Text = word };
			}
			List<TresValue> arguments = ReadItems('(', ')');
			switch (word)
			{
				case "Array":
				case "Dictionary":
				{
					ETresValue kind = word == "Array" ? ETresValue.Array : ETresValue.Dictionary;
					if (arguments.Count != 1 || arguments[0].Kind != kind || arguments[0].ElementType != null)
					{
						throw Unsure($"{word}(...) around something else");
					}
					arguments[0].ElementType = elementType;
					return arguments[0];
				}
				case "ExtResource":
				{
					if (!_externals.TryGetValue(OnlyString(word, arguments), out string target))
					{
						throw Unsure("a reference to a missing ext_resource");
					}
					return new TresValue { Kind = ETresValue.ExtResource, Text = target };
				}
				case "SubResource":
				{
					string id = OnlyString(word, arguments);
					_usedSubResources.Add(id);
					return new TresValue { Kind = ETresValue.SubResource, Text = id };
				}
				default:
					return new TresValue { Kind = ETresValue.Call, Text = word, Items = arguments };
			}
		}

		string OnlyString(string call, List<TresValue> arguments)
		{
			if (arguments.Count != 1 || arguments[0].Kind != ETresValue.String)
			{
				throw Unsure($"{call} without one id");
			}
			return arguments[0].Text;
		}

		List<TresValue> ReadItems(char open, char close)
		{
			var items = new List<TresValue>();
			Expect(open);
			SkipSpace();
			while (!Accept(close))
			{
				if (items.Count > 0)
				{
					Expect(',');
				}
				items.Add(ReadValue());
				SkipSpace();
			}
			return items;
		}

		TresValue ReadDictionary()
		{
			var value = new TresValue { Kind = ETresValue.Dictionary };
			Expect('{');
			SkipSpace();
			while (!Accept('}'))
			{
				if (value.Items.Count > 0)
				{
					Expect(',');
				}
				value.Items.Add(ReadValue());
				SkipSpace();
				Expect(':');
				value.Items.Add(ReadValue());
				SkipSpace();
			}
			return value;
		}

		TresValue ReadNumber()
		{
			int start = _at;
			while (_at < _text.Length && (char.IsAsciiDigit(_text[_at]) || _text[_at] is '-' or '+' or '.' or 'e' or 'E'))
			{
				_at++;
			}
			string number = _text.Substring(start, _at - start);
			if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
			{
				throw Unsure($"the number {number}");
			}
			return new TresValue { Kind = ETresValue.Number, Text = number };
		}

		string ReadString()
		{
			Expect('"');
			var value = new StringBuilder();
			while (Peek() != '"')
			{
				char c = _text[_at++];
				if (c != '\\')
				{
					value.Append(c);
					continue;
				}
				char escaped = Peek();
				_at++;
				value.Append(escaped switch
				{
					'"' => '"',
					'\\' => '\\',
					'n' => '\n',
					't' => '\t',
					'r' => '\r',
					_ => throw Unsure($"the escape \\{escaped}"),
				});
			}
			_at++;
			return value.ToString();
		}

		string ReadWord()
		{
			int start = _at;
			while (_at < _text.Length && (char.IsAsciiLetterOrDigit(_text[_at]) || _text[_at] == '_'))
			{
				_at++;
			}
			if (_at == start)
			{
				throw Unsure("a name");
			}
			return _text.Substring(start, _at - start);
		}

		void SkipSpace()
		{
			while (_at < _text.Length && _text[_at] is ' ' or '\t' or '\r' or '\n')
			{
				_at++;
			}
		}

		char Peek()
		{
			return _at < _text.Length ? _text[_at] : throw Unsure("the end of the text");
		}

		bool Accept(char c)
		{
			if (Peek() != c)
			{
				return false;
			}
			_at++;
			return true;
		}

		void Expect(char c)
		{
			if (!Accept(c))
			{
				throw Unsure($"'{Peek()}' where '{c}' belongs");
			}
		}

		void AddUnique<T>(Dictionary<string, T> table, string key, T value)
		{
			if (!table.TryAdd(key, value))
			{
				throw Unsure($"'{key}' twice");
			}
		}

		string Required(Dictionary<string, string> tag, string key)
		{
			return tag.TryGetValue(key, out string value) ? value : throw Unsure($"no {key}");
		}

		void AllowOnly(Dictionary<string, string> tag, params string[] keys)
		{
			foreach (string key in tag.Keys)
			{
				if (key != TagName && Array.IndexOf(keys, key) < 0)
				{
					throw Unsure($"the attribute {key}");
				}
			}
		}

		FormatException Unsure(string what)
		{
			return new FormatException($"unexpected {what} at {_at}");
		}
	}
}
