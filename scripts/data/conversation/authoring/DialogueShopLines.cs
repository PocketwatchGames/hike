using System;

// A character's shop lines (`shop:<moment>` rows) as a form of ShopMoment.All:
// one text per moment, which writing creates, edits or removes the row for. A
// moment a character leaves without a row falls back to SimData.merchantDefaults
// at the trade screen; nothing here ever writes that fallback into the file.
public static class DialogueShopLines
{
	// A shop row's moment, as the build reads it; null for any other row.
	public static string Moment(DialogueRow row)
	{
		return row.IsShopLine ? row.Key.Substring(ShopMoment.KeyPrefix.Length).Trim() : null;
	}

	// The row the build takes for `moment` (the first, if a copy follows), or null.
	public static DialogueRow Find(DialogueDocument document, string moment)
	{
		foreach (DialogueRow row in document.Rows)
		{
			if (Moment(row) == moment)
			{
				return row;
			}
		}
		return null;
	}

	// Makes `text` what the character says at `moment`. An empty text removes the
	// row, handing on the character's name and description if it held them, unless
	// it is the file's only row. A new row goes among the other shop rows in the
	// order of ShopMoment.All, else at the end. Returns the row that holds the line,
	// or null once there is none.
	public static DialogueRow Set(DialogueDocument document, DialogueLayout layout, string moment, string text)
	{
		if (!ShopMoment.IsKnown(moment))
		{
			throw new ArgumentException($"'{moment}' is not a shop moment", nameof(moment));
		}
		text = DialogueText.Clean(text);
		DialogueRow row = Find(document, moment);
		if (row == null)
		{
			if (text.Length == 0)
			{
				return null;
			}
			row = new DialogueRow { Key = ShopMoment.KeyPrefix + moment, Text = text };
			document.Insert(InsertAt(document, moment), row);
			return row;
		}
		if (text.Length > 0 || DialogueStructure.WhyNotDelete(row, _ => null) != null)
		{
			row.Text = text;
			return row;
		}
		DialogueStructure.Delete(row, layout);
		return null;
	}

	static int InsertAt(DialogueDocument document, string moment)
	{
		int order = Array.IndexOf(ShopMoment.All, moment);
		int afterLast = -1;
		for (int i = 0; i < document.Rows.Count; i++)
		{
			string other = Moment(document.Rows[i]);
			if (other == null)
			{
				continue;
			}
			if (Array.IndexOf(ShopMoment.All, other) > order)
			{
				return i;
			}
			afterLast = i + 1;
		}
		return afterLast >= 0 ? afterLast : document.Rows.Count;
	}
}
