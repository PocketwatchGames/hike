using System;
using System.Collections.Generic;

// The markup authored text may hold: [lang:<id>]...[/lang], [narrate]...
// [/narrate], [input:<control>] and [player_name]. LanguageText renders it; this
// is what it looks like, whether a line uses it properly, and how long the line
// is without it.
//
// Plain C# with no Godot types, because tools/ compiles it too.
public static class TextMarkup
{
    public const string LanguageOpen = "[lang:";
    public const string LanguageClose = "[/lang]";
    public const string NarrateOpen = "[narrate]";
    public const string NarrateClose = "[/narrate]";
    public const string InputOpen = "[input:";
    public const string PlayerName = "[player_name]";
    // The language id that is always understood. Everyone is born speaking it.
    public const string CommonId = "common";

    public static bool StartsAt(string text, int index, string tag)
    {
        return string.CompareOrdinal(text, index, tag, 0, tag.Length) == 0;
    }

    // Reports every mistake in the markup of one line: spans left open, closed
    // twice or nested, and ids nothing declares. No trailing period.
    public static void Check(string text, IReadOnlySet<string> languageIds, IReadOnlySet<string> controlIds, Action<string> report)
    {
        // The closing tag the span we are inside expects; null outside a span.
        string closeWith = null;
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] != '[')
            {
                i++;
                continue;
            }
            string close = StartsAt(text, i, LanguageClose) ? LanguageClose
                : StartsAt(text, i, NarrateClose) ? NarrateClose
                : null;
            if (close != null)
            {
                if (closeWith != close)
                {
                    report($"'{close}' with no matching open span");
                }
                closeWith = null;
                i += close.Length;
                continue;
            }
            if (StartsAt(text, i, PlayerName))
            {
                i += PlayerName.Length;
                continue;
            }
            if (StartsAt(text, i, "[player"))
            {
                report($"unknown token starting '[player' - the player's name is '{PlayerName}'");
                i++;
                continue;
            }
            if (StartsAt(text, i, NarrateOpen))
            {
                if (closeWith != null)
                {
                    report($"'{NarrateOpen}' inside another span - spans do not nest");
                }
                closeWith = NarrateClose;
                i += NarrateOpen.Length;
                continue;
            }
            string open = StartsAt(text, i, LanguageOpen) ? LanguageOpen
                : StartsAt(text, i, InputOpen) ? InputOpen
                : null;
            if (open == null)
            {
                i++;
                continue;
            }
            int end = text.IndexOf(']', i + open.Length);
            if (end < 0)
            {
                report($"unterminated '{open}' tag");
                return;
            }
            string id = text.Substring(i + open.Length, end - i - open.Length);
            if (open == InputOpen)
            {
                if (!controlIds.Contains(id))
                {
                    report($"[input:{id}]: no control has that id - add a row to the ControlSetData (resources/data/gui/controls.tres)");
                }
            }
            else
            {
                if (closeWith != null)
                {
                    report($"'{LanguageOpen}' inside another span - spans do not nest");
                }
                if (id != CommonId && !languageIds.Contains(id))
                {
                    report($"unknown language id '{id}' - no LanguageData under resources/ declares it, and it is not '{CommonId}'");
                }
                closeWith = LanguageClose;
            }
            i = end + 1;
        }
        if (closeWith != null)
        {
            report($"span left open (missing '{closeWith}')");
        }
    }

    // Words as the player sees them. A token is one word and a span's tags are
    // none; punctuation on its own (a dash) is not a word.
    public static int CountWords(string text)
    {
        int words = 0;
        bool inWord = false;
        int i = 0;
        while (i < text.Length)
        {
            int length = TagLengthAt(text, i, out bool isToken);
            if (length > 0)
            {
                inWord |= isToken;
                i += length;
                continue;
            }
            // A line break is written as a literal \n.
            bool lineBreak = StartsAt(text, i, "\\n");
            if (lineBreak || char.IsWhiteSpace(text[i]))
            {
                words += inWord ? 1 : 0;
                inWord = false;
            }
            else
            {
                inWord |= char.IsLetterOrDigit(text[i]);
            }
            i += lineBreak ? 2 : 1;
        }
        return words + (inWord ? 1 : 0);
    }

    // Length of the tag at `index`, or 0. A token is replaced by text of its own.
    private static int TagLengthAt(string text, int index, out bool isToken)
    {
        isToken = false;
        if (text[index] != '[')
        {
            return 0;
        }
        foreach (string tag in new[] { LanguageClose, NarrateOpen, NarrateClose })
        {
            if (StartsAt(text, index, tag))
            {
                return tag.Length;
            }
        }
        isToken = StartsAt(text, index, PlayerName) || StartsAt(text, index, InputOpen);
        if (!isToken && !StartsAt(text, index, LanguageOpen))
        {
            return 0;
        }
        int end = text.IndexOf(']', index);
        return end < 0 ? 0 : end - index + 1;
    }
}
