using System;
using System.Collections.Generic;

public enum EMarkup
{
    // A span's opening or closing tag.
    Tag,
    // [input:...] or [player_name]: replaced by text of its own.
    Token,
    // The text of a [lang:] span.
    Language,
    // The text of a [narrate] span.
    Narration,
    // Markup that is wrong: the tag or token a problem is about.
    Mistake,
}

// Where one piece of markup sits in a line, in characters.
public readonly struct MarkupPiece
{
    public readonly int Start;
    public readonly int Length;
    public readonly EMarkup Kind;

    public MarkupPiece(int start, int length, EMarkup kind)
    {
        Start = start;
        Length = length;
        Kind = kind;
    }
}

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
    // What a misspelt player name token starts with.
    const string PlayerPrefix = "[player";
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
        Scan(text, languageIds, controlIds, null, report);
    }

    // Walks one line's markup, handing `piece` where each tag, token and span's
    // text sits, and `report` what is wrong with it, in the order Check reports.
    // A span's text is handed over when the span ends, so pieces are not in order
    // of position. Either callback may be null.
    public static void Scan(string text, IReadOnlySet<string> languageIds, IReadOnlySet<string> controlIds, Action<MarkupPiece> piece, Action<string> report)
    {
        piece ??= _ => { };
        report ??= _ => { };
        // The closing tag the span we are inside expects; null outside a span.
        string closeWith = null;
        // Where that span's opening tag is, and where its text starts.
        int openAt = 0;
        int openLength = 0;
        void EndSpan(int at)
        {
            int from = openAt + openLength;
            if (closeWith != null && at > from)
            {
                piece(new MarkupPiece(from, at - from, closeWith == NarrateClose ? EMarkup.Narration : EMarkup.Language));
            }
        }
        void StartSpan(int at, int length, string close)
        {
            EndSpan(at);
            closeWith = close;
            openAt = at;
            openLength = length;
        }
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
                bool matches = closeWith == close;
                if (!matches)
                {
                    report($"'{close}' with no matching open span");
                }
                piece(new MarkupPiece(i, close.Length, matches ? EMarkup.Tag : EMarkup.Mistake));
                EndSpan(i);
                closeWith = null;
                i += close.Length;
                continue;
            }
            if (StartsAt(text, i, PlayerName))
            {
                piece(new MarkupPiece(i, PlayerName.Length, EMarkup.Token));
                i += PlayerName.Length;
                continue;
            }
            if (StartsAt(text, i, PlayerPrefix))
            {
                report($"unknown token starting '{PlayerPrefix}' - the player's name is '{PlayerName}'");
                piece(new MarkupPiece(i, PlayerPrefix.Length, EMarkup.Mistake));
                i++;
                continue;
            }
            if (StartsAt(text, i, NarrateOpen))
            {
                bool nested = closeWith != null;
                if (nested)
                {
                    report($"'{NarrateOpen}' inside another span - spans do not nest");
                }
                piece(new MarkupPiece(i, NarrateOpen.Length, nested ? EMarkup.Mistake : EMarkup.Tag));
                StartSpan(i, NarrateOpen.Length, NarrateClose);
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
                piece(new MarkupPiece(i, text.Length - i, EMarkup.Mistake));
                EndSpan(i);
                return;
            }
            string id = text.Substring(i + open.Length, end - i - open.Length);
            int length = end - i + 1;
            if (open == InputOpen)
            {
                bool known = controlIds.Contains(id);
                if (!known)
                {
                    report($"[input:{id}]: no control has that id - add a row to the ControlSetData (resources/data/gui/controls.tres)");
                }
                piece(new MarkupPiece(i, length, known ? EMarkup.Token : EMarkup.Mistake));
            }
            else
            {
                bool wrong = false;
                if (closeWith != null)
                {
                    report($"'{LanguageOpen}' inside another span - spans do not nest");
                    wrong = true;
                }
                if (id != CommonId && !languageIds.Contains(id))
                {
                    report($"unknown language id '{id}' - no LanguageData under resources/ declares it, and it is not '{CommonId}'");
                    wrong = true;
                }
                piece(new MarkupPiece(i, length, wrong ? EMarkup.Mistake : EMarkup.Tag));
                StartSpan(i, length, LanguageClose);
            }
            i = end + 1;
        }
        if (closeWith != null)
        {
            report($"span left open (missing '{closeWith}')");
            piece(new MarkupPiece(openAt, openLength, EMarkup.Mistake));
            EndSpan(text.Length);
        }
    }

    // The tags and tokens, whole, that could finish the one being typed at the end
    // of `before` (everything from its last '[' on). Empty outside a tag.
    public static List<string> Completions(string before, IEnumerable<string> languageIds, IEnumerable<string> controlIds)
    {
        int open = before.LastIndexOf('[');
        if (open < 0 || before.IndexOf(']', open) >= 0)
        {
            return new List<string>();
        }
        string typed = before.Substring(open);
        var languages = new SortedSet<string>(languageIds, StringComparer.Ordinal) { CommonId };
        var forms = new List<string> { NarrateOpen, NarrateClose, LanguageClose, PlayerName };
        foreach (string id in languages)
        {
            forms.Add(LanguageOpen + id + "]");
        }
        foreach (string id in new SortedSet<string>(controlIds, StringComparer.Ordinal))
        {
            forms.Add(InputOpen + id + "]");
        }
        return forms.FindAll(form => form.Length > typed.Length && form.StartsWith(typed, StringComparison.OrdinalIgnoreCase));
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
