using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

// The value of one parameter in a parsed command.
public sealed class CommandArgument
{
    public CommandParameter Parameter;
    // As written, or the parameter's default; null when it has neither.
    public string Text;
    // Number, Percent and Value: what Text says, with true and false as 1 and 0.
    public double Number;

    public bool IsBool => Text == "true" || Text == "false";
}

// One command as written in an action cell, a condition cell or a placement
// hook, read against its descriptor in CommandRegistry. `;` separates commands.
//
// This only parses. What a name resolves to is the consumer's business: the
// dialogue compiler scans the filesystem (tools/ compiles this file too, so it
// must stay plain C#) and a placement hook asks the running project.
public sealed class ActionCommand
{
    public CommandDescriptor Descriptor;
    // As written, for error messages.
    public string Token;
    // One per Descriptor.Parameters, in the same order.
    public CommandArgument[] Arguments;

    public ActionCommand(CommandDescriptor descriptor, string token)
    {
        Descriptor = descriptor;
        Token = token;
        Arguments = new CommandArgument[descriptor.Parameters.Length];
        for (int i = 0; i < Arguments.Length; i++)
        {
            Arguments[i] = new CommandArgument { Parameter = descriptor.Parameters[i] };
        }
    }

    public CommandArgument Argument(string name)
    {
        return Array.Find(Arguments, a => a.Parameter.Name == name)
            ?? throw new ArgumentException($"{Descriptor.Form} has no parameter '{name}'", nameof(name));
    }

    // For the File form, what the file does is its class's to say
    // (CommandRegistry.ForClass).
    public ERepeatSafety Repeat => Descriptor.RepeatFor?.Invoke(this) ?? Descriptor.Repeat;

    // What a field of Descriptor.Resource that is not a file holds: a string,
    // int, float or bool, or null to leave it at its default.
    public object ValueOf(CommandField field)
    {
        if (field.Value != null)
        {
            return field.Value(this);
        }
        CommandArgument argument = Argument(field.Parameter);
        if (argument.Text == null || argument.Text == argument.Parameter.Default)
        {
            return null;
        }
        return argument.Parameter.Type switch
        {
            ECommandParameter.Number => (int)argument.Number,
            ECommandParameter.Percent => (float)argument.Number,
            _ => argument.Text,
        };
    }

    // The non-empty `;`-separated tokens of a cell, trimmed.
    public static List<string> SplitCell(string cell)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(cell))
        {
            return tokens;
        }
        foreach (string part in cell.Split(';'))
        {
            string token = part.Trim();
            if (token.Length > 0)
            {
                tokens.Add(token);
            }
        }
        return tokens;
    }

    // The reverse: a cell holding these tokens.
    public static string JoinCell(IEnumerable<string> tokens)
    {
        return string.Join(";", tokens);
    }

    // One action token, or null with `error` saying why.
    public static ActionCommand Parse(string token, out string error)
    {
        token = token?.Trim() ?? "";
        if (token.Length == 0)
        {
            error = "an empty command";
            return null;
        }
        CommandDescriptor descriptor = Find(CommandRegistry.Actions, token);
        if (descriptor != null)
        {
            return Read(descriptor, CommandRegistry.Actions, token, out error);
        }
        CommandDescriptor condition = Find(CommandRegistry.Conditions, token);
        if (condition != null)
        {
            return Fail(token, condition.WhenAction ?? "is a condition, not an action", out error);
        }
        if (token.IndexOfAny(new[] { ' ', '\t', ':', '=' }) >= 0)
        {
            return Fail(token, $"is not a command - an action file is named by its basename alone, and the inline forms are {string.Join(", ", Prefixes(CommandRegistry.Actions))}", out error);
        }
        return ReadFile(CommandRegistry.Actions, token, out error);
    }

    // One condition token, or null with `error` saying why.
    public static ActionCommand ParseCondition(string token, out string error)
    {
        token = token?.Trim() ?? "";
        CommandDescriptor descriptor = Find(CommandRegistry.Conditions, token);
        if (descriptor != null && (descriptor.Syntax != ECommandSyntax.Understands || IsUnderstandsTest(token, descriptor.Prefix)))
        {
            return Read(descriptor, CommandRegistry.Conditions, token, out error);
        }
        if (Find(CommandRegistry.Actions, token) != null)
        {
            return Fail(token, "is an action, not a condition (the gate for 'does the player know it yet' is e.g. 'understands<100%')", out error);
        }
        return ReadFile(CommandRegistry.Conditions, token, out error);
    }

    // The first inline form `token` starts as, or null.
    internal static CommandDescriptor Find(IReadOnlyList<CommandDescriptor> commands, string token)
    {
        foreach (CommandDescriptor descriptor in commands)
        {
            if (descriptor.Prefix != null && token.StartsWith(descriptor.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                return descriptor;
            }
        }
        return null;
    }

    private static List<string> Prefixes(IReadOnlyList<CommandDescriptor> commands)
    {
        var prefixes = new List<string>();
        foreach (CommandDescriptor descriptor in commands)
        {
            if (descriptor.Prefix != null && !prefixes.Contains(descriptor.Prefix))
            {
                prefixes.Add(descriptor.Prefix);
            }
        }
        return prefixes;
    }

    private static ActionCommand Read(CommandDescriptor descriptor, IReadOnlyList<CommandDescriptor> commands, string token, out string error)
    {
        return descriptor.Syntax switch
        {
            ECommandSyntax.VariableWrite or ECommandSyntax.VariableTest => ReadVariable(descriptor, token, out error),
            ECommandSyntax.Understands => ReadUnderstands(descriptor, token, out error),
            _ => ReadWords(descriptor, commands, token, out error),
        };
    }

    private static ActionCommand ReadFile(IReadOnlyList<CommandDescriptor> commands, string token, out string error)
    {
        error = null;
        foreach (CommandDescriptor descriptor in commands)
        {
            if (descriptor.Syntax == ECommandSyntax.File)
            {
                var command = new ActionCommand(descriptor, token);
                command.Arguments[0].Text = token;
                return command;
            }
        }
        throw new InvalidOperationException("no File form is registered");
    }

    private static ActionCommand Fail(string token, string why, out string error)
    {
        error = $"'{token}' {why}";
        return null;
    }

    // ---- Words ----------------------------------------------------------------

    private static ActionCommand ReadWords(CommandDescriptor descriptor, IReadOnlyList<CommandDescriptor> commands, string token, out string error)
    {
        error = null;
        string[] words = token.Substring(descriptor.Prefix.Length).Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (descriptor.Kind != null)
        {
            descriptor = FindKind(descriptor.Prefix, commands, token, words, out error);
            if (descriptor == null)
            {
                return null;
            }
            words = words[1..];
        }

        CommandParameter[] parameters = descriptor.Parameters;
        string misfit = $"does not fit '{descriptor.Form}'";
        if (words.Length < Array.FindAll(parameters, p => !p.Optional).Length)
        {
            return Fail(token, descriptor.WhenMissing ?? misfit, out error);
        }
        // Nothing looks up a placement or a brain node, so a quoted one is caught here.
        bool quotedName = descriptor.Kind == null && parameters.Length == 1 && words[0].Contains('"');
        if (words.Length > parameters.Length || quotedName)
        {
            string why = descriptor.WhenExtra ?? descriptor.WhenMissing ?? misfit;
            return Fail(token, why.Replace("{0}", words.Length > 0 ? words[0] : ""), out error);
        }

        var command = new ActionCommand(descriptor, token);
        for (int i = 0; i < parameters.Length; i++)
        {
            string word = i < words.Length ? words[i] : parameters[i].Default;
            command.Arguments[i].Text = word;
            if (word != null && !ReadNumber(command.Arguments[i], out string why))
            {
                return Fail(token, (parameters[i].Invalid ?? why).Replace("{0}", word), out error);
            }
        }
        return command;
    }

    // `teach:` is the only prefix with kinds.
    private static CommandDescriptor FindKind(string prefix, IReadOnlyList<CommandDescriptor> commands, string token, string[] words, out string error)
    {
        error = null;
        string kind = words.Length > 0 ? words[0].ToLowerInvariant() : null;
        var kinds = new List<string>();
        foreach (CommandDescriptor descriptor in commands)
        {
            if (descriptor.Prefix != prefix)
            {
                continue;
            }
            if (descriptor.Kind == kind)
            {
                return descriptor;
            }
            kinds.Add(descriptor.Kind);
        }
        string all = string.Join(", ", kinds);
        Fail(token, kind == null
            ? $"names nothing - say '{prefix}{all} <name>'"
            : $"teaches a '{kind}', which is not a kind of thing - say one of {all}", out error);
        return null;
    }

    // Fills in Number where the parameter is one. False, with `why`, when it is not.
    private static bool ReadNumber(CommandArgument argument, out string why)
    {
        why = null;
        switch (argument.Parameter.Type)
        {
            case ECommandParameter.Number:
            {
                bool valid = int.TryParse(argument.Text, out int number) && number >= 1;
                argument.Number = number;
                why = $"has a {argument.Parameter.Name} of '{{0}}', which is not a whole number of 1 or more";
                return valid;
            }
            case ECommandParameter.Percent:
            {
                string amount = argument.Text.EndsWith("%") ? argument.Text[..^1] : argument.Text;
                bool valid = float.TryParse(amount, NumberStyles.Float, CultureInfo.InvariantCulture, out float percent)
                    && percent > 0f && percent <= 100f;
                argument.Number = percent;
                why = $"has a {argument.Parameter.Name} of '{{0}}', which is not a percent from 1% to 100%";
                return valid;
            }
            default:
                return true;
        }
    }

    // ---- Variables ------------------------------------------------------------

    // Longest first so "+=" is not read as "=" and ">=" is not read as ">".
    private static readonly string[] Operators = { "+=", "!=", ">=", "<=", "==", "=", ">", "<" };

    // `op` is empty when there is none.
    internal static void SplitVariable(string body, out string name, out string op, out string value)
    {
        // Earliest operator wins; on a tie the longest does, so "customs+=1"
        // splits on "+=" rather than on the "=" one character later.
        int split = body.Length;
        op = "";
        foreach (string candidate in Operators)
        {
            int at = body.IndexOf(candidate, StringComparison.Ordinal);
            if (at >= 0 && (at < split || (at == split && candidate.Length > op.Length)))
            {
                split = at;
                op = candidate;
            }
        }
        name = body.Substring(0, split).Trim();
        value = body.Substring(split + op.Length).Trim();
    }

    // `<name><op><value>`. A write takes `=true`, `=false`, `=<int>` or `+=<int>`;
    // a test takes every operator but `+=`, or a bare name for `=true`.
    private static ActionCommand ReadVariable(CommandDescriptor descriptor, string token, out string error)
    {
        error = null;
        string body = token.Substring(descriptor.Prefix.Length).Trim();
        SplitVariable(body, out string name, out string op, out string value);
        if (name.Length == 0)
        {
            return Fail(token, "names no variable", out error);
        }
        if (op.Length > 0 && value.Length == 0)
        {
            return Fail(token, $"ends on '{op}' with nothing after it", out error);
        }

        bool isBool = value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase);
        bool isNumber = int.TryParse(value, out int number);
        if (descriptor.Syntax == ECommandSyntax.VariableWrite)
        {
            if (op.Length == 0)
            {
                return Fail(token, $"names a variable but not what to write - say '{token}=true'", out error);
            }
            if (op == "+=" && !isNumber)
            {
                return Fail(token, $"adds '{value}', which is not a whole number", out error);
            }
            if (op != "+=" && op != "=" && op != "==")
            {
                return Fail(token, "compares - an action writes, so it takes = or += only", out error);
            }
            if (!isBool && !isNumber)
            {
                return Fail(token, $"writes '{value}', which is neither true/false nor a whole number", out error);
            }
        }
        else if (op == "+=")
        {
            return Fail(token, "adds to a variable - a condition reads one, it does not write it", out error);
        }
        else if (op.Length == 0)
        {
            op = "=";
            value = "true";
            isBool = true;
        }
        else if (isBool && op != "=" && op != "==" && op != "!=")
        {
            return Fail(token, "orders a true/false variable - only = and != mean anything on a bool", out error);
        }
        else if (!isBool && !isNumber)
        {
            return Fail(token, $"compares against '{value}', which is neither true/false nor a whole number", out error);
        }

        var command = new ActionCommand(descriptor, token);
        command.Arguments[0].Text = name;
        command.Arguments[1].Text = op == "==" ? "=" : op;
        command.Arguments[2].Text = isBool ? value.ToLowerInvariant() : value;
        command.Arguments[2].Number = isBool ? (command.Arguments[2].Text == "true" ? 1 : 0) : number;
        return command;
    }

    // ---- Understanding --------------------------------------------------------

    // Anything else starting with the word is the name of a condition file.
    internal static bool IsUnderstandsTest(string token, string prefix)
    {
        return token.Length > prefix.Length && ":><=!".Contains(token[prefix.Length]);
    }

    // `:<language>`, the operator and the rest; false when there is no operator.
    internal static bool SplitUnderstands(string body, out string language, out string op, out string value)
    {
        int at = body.IndexOfAny(new[] { '>', '<', '=', '!' });
        language = at < 0 ? body.Trim() : body.Substring(0, at).Trim();
        op = null;
        value = "";
        if (at < 0)
        {
            return false;
        }
        string rest = body.Substring(at);
        op = rest.StartsWith(">=", StringComparison.Ordinal) ? ">="
            : rest.StartsWith("<", StringComparison.Ordinal) && !rest.StartsWith("<=", StringComparison.Ordinal) ? "<"
            : null;
        value = op == null ? rest : rest.Substring(op.Length).Trim().TrimEnd('%').Trim();
        return true;
    }

    // Only >= and < exist: the gate and its negation, which is every way the two
    // sides of one threshold are used.
    private static ActionCommand ReadUnderstands(CommandDescriptor descriptor, string token, out string error)
    {
        error = null;
        string body = token.Substring(descriptor.Prefix.Length).Trim();
        if (!SplitUnderstands(body, out string languagePart, out string op, out string value))
        {
            return Fail(token, "has no threshold - say e.g. 'understands>=60%'", out error);
        }
        if (languagePart.Length > 0 && (languagePart[0] != ':' || languagePart.Length == 1))
        {
            return Fail(token, "- name a language as 'understands:<id>>=60%'", out error);
        }
        if (op == null)
        {
            return Fail(token, "- an understanding gate is '>=' or '<' (the gate and its negation)", out error);
        }
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int percent) || percent < 0 || percent > 100)
        {
            return Fail(token, $"compares against '{value}', which is not a whole percent from 0 to 100", out error);
        }

        var command = new ActionCommand(descriptor, token);
        command.Arguments[0].Text = languagePart.Length > 0 ? languagePart.Substring(1).Trim() : null;
        command.Arguments[1].Text = op;
        command.Arguments[2].Text = value;
        command.Arguments[2].Number = percent;
        return command;
    }

    // ---- Plain English --------------------------------------------------------

    // What the command does, e.g. "Speaker drops 2 lead balls". For a named file
    // this knows only the name; DialogueCommand.Describe knows the file.
    public string Describe()
    {
        var text = new StringBuilder(Descriptor.TemplateFor?.Invoke(this) ?? Descriptor.Template);
        foreach (CommandArgument argument in Arguments)
        {
            text.Replace("{" + argument.Parameter.Name + "}", Words(argument));
        }
        // `=` reads as nothing between "is" and the value.
        return text.Replace("  ", " ").ToString();
    }

    private string Words(CommandArgument argument)
    {
        if (argument.Text == null)
        {
            return argument.Parameter.WhenAbsent ?? "";
        }
        switch (argument.Parameter.Type)
        {
            case ECommandParameter.Operator:
                return argument.Text switch
                {
                    "!=" => "not",
                    ">" => "more than",
                    ">=" => "at least",
                    "<" => "less than",
                    "<=" => "at most",
                    _ => "",
                };
            case ECommandParameter.Percent:
                return argument.Number.ToString("0.##", CultureInfo.InvariantCulture) + "%";
            case ECommandParameter.Number:
            case ECommandParameter.Value:
                return argument.Text;
            case ECommandParameter.Item:
            {
                CommandArgument count = Array.Find(Arguments, a => a.Parameter.Type == ECommandParameter.Number);
                string item = argument.Text.Replace('_', ' ');
                return count != null && count.Number != 1 ? Plural(item) : item;
            }
            default:
                return argument.Parameter.FileClass != null && Descriptor.Syntax != ECommandSyntax.File ? argument.Text.Replace('_', ' ') : argument.Text;
        }
    }

    private static string Plural(string noun)
    {
        if (noun.EndsWith('s') && !noun.EndsWith("ss"))
        {
            // Already plural: "caltrops".
            return noun;
        }
        if (noun.EndsWith('y') && noun.Length > 1 && !"aeiou".Contains(noun[^2]))
        {
            return noun[..^1] + "ies";
        }
        bool hisses = noun.EndsWith("ss") || noun.EndsWith('x') || noun.EndsWith("ch") || noun.EndsWith("sh");
        return noun + (hisses ? "es" : "s");
    }
}
