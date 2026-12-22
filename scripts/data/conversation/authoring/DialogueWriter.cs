using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// Writes a dialogue document in the one layout it has: UTF-8, LF, one line per
// row, every column on every row, the known columns in their fixed order with
// each unknown one after the column it followed. Reading a file this wrote and
// writing it again gives the same bytes.
public static class DialogueWriter
{
	public static string Write(DialogueDocument document)
	{
		var text = new StringBuilder();
		WriteRow(document, text, c => DialogueColumns.Names[(int)c], i => document.ExtraColumns[i].Name);
		// Blank rows at the end are not read back either.
		int count = document.Rows.Count;
		while (count > 0 && document.Rows[count - 1].IsBlank)
		{
			count--;
		}
		for (int i = 0; i < count; i++)
		{
			DialogueRow row = document.Rows[i];
			WriteRow(document, text, c => row[c], row.Extra);
		}
		return text.ToString();
	}

	// False, with an error reported, when the file cannot be written. Leaves a
	// file that already says the same alone. Does not fill in blank ids:
	// DialogueIds.AssignMissing first.
	public static bool Save(DialogueDocument document, DialogueProblemList problems)
	{
		byte[] bytes = new UTF8Encoding(false).GetBytes(Write(document));
		try
		{
			if (!File.Exists(document.File) || !bytes.AsSpan().SequenceEqual(DialogueTsv.ReadBytes(document.File)))
			{
				Directory.CreateDirectory(Path.GetDirectoryName(document.File));
				File.WriteAllBytes(document.File, bytes);
			}
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			problems.Error(document.File, 0, $"cannot write this file - {e.Message}");
			return false;
		}
		document.Source = new DialogueTsv(bytes);
		document.NumberLines();
		return true;
	}

	static void WriteRow(DialogueDocument document, StringBuilder text, Func<EDialogueColumn, string> known, Func<int, string> extra)
	{
		var cells = new List<string>();
		void Extras(EDialogueColumn? after)
		{
			for (int i = 0; i < document.ExtraColumns.Count; i++)
			{
				if (document.ExtraColumns[i].After == after)
				{
					cells.Add(DialogueTsv.Quote(extra(i)));
				}
			}
		}
		Extras(null);
		for (int i = 0; i < DialogueColumns.Names.Count; i++)
		{
			cells.Add(DialogueTsv.Quote(known((EDialogueColumn)i)));
			Extras((EDialogueColumn)i);
		}
		text.AppendJoin('\t', cells).Append('\n');
	}
}
