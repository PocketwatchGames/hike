using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// The bytes of a tab-separated file, split into cells, whichever program saved
// it. Knows nothing of what the cells mean.
//
// A quoted cell - wrapped in quotes, with every inner one doubled - is unwrapped,
// because spreadsheets quote any cell holding a quote, a comma or a line break.
// Anything short of that is a literal quote. A quoted cell cannot hold a tab,
// which is what stops one stray quote swallowing the rows below it.
public sealed class DialogueTsv
{
	public sealed class Cell
	{
		public string Value;
		// Where it sits in the text, quotes included.
		public int Start;
		public int Length;
	}

	public sealed class Record
	{
		// 1-based line it starts on. A quoted cell can hold line breaks, so a
		// record may be several lines long.
		public int Line;
		public readonly List<Cell> Cells = new List<Cell>();
	}

	// A new value for one cell.
	public struct Edit
	{
		public Record Record;
		public int Column;
		public string Value;
	}

	const char ByteOrderMark = '\uFEFF';
	const int Windows1252 = 1252;

	public readonly byte[] Bytes;
	public readonly List<Record> Records = new List<Record>();
	readonly Encoding _encoding;
	readonly string _text;

	// Throws DecoderFallbackException for a file marked UTF-16 that is not.
	public DialogueTsv(byte[] bytes)
	{
		Bytes = bytes;
		_encoding = EncodingOf(bytes);
		_text = _encoding.GetString(bytes);
		Split();
	}

	// FileShare.ReadWrite: the file is routinely still open in the spreadsheet,
	// and that holder's write handle fails the default request.
	public static byte[] ReadBytes(string path)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		using var buffer = new MemoryStream();
		stream.CopyTo(buffer);
		return buffer.ToArray();
	}

	// How a value is written: as it is, unless it would be read back as quoted.
	// Quotes further in are literal to spreadsheets too.
	public static string Quote(string value)
	{
		return value.StartsWith('"') ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
	}

	// The file's bytes with some cells changed and every other one as it was, in
	// its own encoding and line endings.
	public byte[] With(IEnumerable<Edit> edits)
	{
		var splices = new List<(int Start, int Length, string Text)>();
		foreach (Edit edit in edits)
		{
			List<Cell> cells = edit.Record.Cells;
			if (edit.Column < cells.Count)
			{
				splices.Add((cells[edit.Column].Start, cells[edit.Column].Length, Quote(edit.Value)));
			}
			else
			{
				// A trimmed row stops short of the column.
				Cell last = cells[^1];
				splices.Add((last.Start + last.Length, 0, new string('\t', edit.Column - cells.Count + 1) + Quote(edit.Value)));
			}
		}
		// Last first, so the earlier positions stay right.
		splices.Sort((a, b) => b.Start.CompareTo(a.Start));
		var text = new StringBuilder(_text);
		foreach ((int start, int length, string value) in splices)
		{
			text.Remove(start, length).Insert(start, value);
		}
		return _encoding.GetBytes(text.ToString());
	}

	// Excel's "Unicode Text" is UTF-16 with a byte order mark; its plain "Text
	// (Tab delimited)" is Windows-1252, whose curly quotes and accents are not
	// valid UTF-8, so text that fails strict UTF-8 is read as that.
	static Encoding EncodingOf(byte[] bytes)
	{
		if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
		{
			return new UnicodeEncoding(false, true, true);
		}
		if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
		{
			return new UnicodeEncoding(true, true, true);
		}
		var utf8 = new UTF8Encoding(false, true);
		try
		{
			utf8.GetCharCount(bytes);
			return utf8;
		}
		catch (DecoderFallbackException)
		{
			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
			return Encoding.GetEncoding(Windows1252);
		}
	}

	void Split()
	{
		int at = _text.Length > 0 && _text[0] == ByteOrderMark ? 1 : 0;
		int line = 1;
		while (at < _text.Length)
		{
			var record = new Record { Line = line };
			Records.Add(record);
			while (true)
			{
				Cell cell = ReadQuoted(at, ref line) ?? ReadPlain(at);
				record.Cells.Add(cell);
				at = cell.Start + cell.Length;
				if (at >= _text.Length || _text[at] != '\t')
				{
					break;
				}
				at++;
			}
			at += LineBreakAt(at);
			line++;
		}
	}

	Cell ReadPlain(int start)
	{
		int found = _text.AsSpan(start).IndexOfAny('\t', '\r', '\n');
		int length = found < 0 ? _text.Length - start : found;
		return new Cell { Start = start, Length = length, Value = _text.Substring(start, length) };
	}

	// Null when the cell at `start` is not a quoted one.
	Cell ReadQuoted(int start, ref int line)
	{
		if (start >= _text.Length || _text[start] != '"')
		{
			return null;
		}
		var value = new StringBuilder();
		int lineBreaks = 0;
		for (int i = start + 1; i < _text.Length; i++)
		{
			char c = _text[i];
			if (c == '\t')
			{
				return null;
			}
			if (c != '"')
			{
				// The \n of a CRLF counts it.
				lineBreaks += c == '\n' || LineBreakAt(i) == 1 ? 1 : 0;
				value.Append(c);
				continue;
			}
			bool last = i + 1 == _text.Length;
			if (!last && _text[i + 1] == '"')
			{
				value.Append(c);
				i++;
				continue;
			}
			if (!last && _text[i + 1] is not ('\t' or '\r' or '\n'))
			{
				return null;
			}
			line += lineBreaks;
			return new Cell { Start = start, Length = i + 1 - start, Value = value.ToString() };
		}
		return null;
	}

	// Length of the line break at `at`: 2 for CRLF, 1 for either alone, 0 for none.
	int LineBreakAt(int at)
	{
		if (at >= _text.Length || _text[at] is not ('\r' or '\n'))
		{
			return 0;
		}
		return _text[at] == '\r' && at + 1 < _text.Length && _text[at + 1] == '\n' ? 2 : 1;
	}
}
