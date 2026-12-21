using System;
using System.Collections.Generic;
using System.Text;

// A command the way its pickers hold it: which command it is, and what has been
// typed for each parameter so far, complete or not. Reads from a cell's text and
// writes back to it, so the text stays the only copy.
//
// Unlike ActionCommand this accepts a command with values still missing or wrong;
// what is wrong with it is ActionCommand's to say.
public sealed class CommandDraft
{
    public readonly CommandDescriptor Descriptor;
    private readonly string[] _values;

    private CommandDraft(CommandDescriptor descriptor)
    {
        Descriptor = descriptor;
        _values = new string[descriptor.Parameters.Length];
        Array.Fill(_values, "");
    }

    // One per Descriptor.Parameters; "" for one left out.
    public IReadOnlyList<string> Values => _values;

    // The operators its Operator parameter may be.
    public IReadOnlyList<string> Operators => Descriptor.Syntax switch
    {
        ECommandSyntax.VariableWrite => CommandRegistry.WriteOperators,
        ECommandSyntax.VariableTest => CommandRegistry.TestOperators,
        ECommandSyntax.Understands => CommandRegistry.UnderstandsOperators,
        _ => Array.Empty<string>(),
    };

    // A command just picked, with nothing filled in but the usual operator and value.
    public static CommandDraft New(CommandDescriptor descriptor)
    {
        var draft = new CommandDraft(descriptor);
        for (int i = 0; i < draft._values.Length; i++)
        {
            draft._values[i] = descriptor.Parameters[i].Type switch
            {
                ECommandParameter.Operator => draft.Operators[0],
                ECommandParameter.Value => "true",
                _ => "",
            };
        }
        return draft;
    }

    // An authored action or condition file.
    public static CommandDraft File(string name, bool isCondition)
    {
        foreach (CommandDescriptor descriptor in isCondition ? CommandRegistry.Conditions : CommandRegistry.Actions)
        {
            if (descriptor.Syntax == ECommandSyntax.File)
            {
                var draft = new CommandDraft(descriptor);
                draft._values[0] = name;
                return draft;
            }
        }
        throw new InvalidOperationException("no File form is registered");
    }

    // Null when the pickers cannot hold `token` without losing part of it, such as
    // one with a word too many. It is then edited as text.
    public static CommandDraft Read(string token, bool isCondition)
    {
        token = token.Trim();
        IReadOnlyList<CommandDescriptor> commands = isCondition ? CommandRegistry.Conditions : CommandRegistry.Actions;
        CommandDescriptor descriptor = ActionCommand.Find(commands, token);
        if (descriptor == null
            || (descriptor.Syntax == ECommandSyntax.Understands && !ActionCommand.IsUnderstandsTest(token, descriptor.Prefix)))
        {
            return token.Length == 0 || token.IndexOfAny(new[] { ' ', '\t', ':', '=' }) >= 0 ? null : File(token, isCondition);
        }
        string body = token.Substring(descriptor.Prefix.Length).Trim();
        switch (descriptor.Syntax)
        {
            case ECommandSyntax.VariableWrite:
            case ECommandSyntax.VariableTest:
            {
                var draft = new CommandDraft(descriptor);
                ActionCommand.SplitVariable(body, out draft._values[0], out string op, out draft._values[2]);
                if (op.Length == 0 && isCondition)
                {
                    draft._values[2] = "true";
                }
                draft._values[1] = op is "" or "==" ? "=" : op;
                return draft.HasKnownOperator(1) ? draft : null;
            }
            case ECommandSyntax.Understands:
            {
                var draft = new CommandDraft(descriptor);
                bool named = ActionCommand.SplitUnderstands(body, out string language, out draft._values[1], out draft._values[2]);
                draft._values[0] = language.TrimStart(':').Trim();
                return named && draft.HasKnownOperator(1) && (language.Length == 0 || language[0] == ':') ? draft : null;
            }
            default:
                return ReadWords(descriptor, commands, body);
        }
    }

    private static CommandDraft ReadWords(CommandDescriptor descriptor, IReadOnlyList<CommandDescriptor> commands, string body)
    {
        string[] words = body.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (descriptor.Kind != null)
        {
            string prefix = descriptor.Prefix;
            string kind = words.Length > 0 ? words[0].ToLowerInvariant() : null;
            descriptor = null;
            foreach (CommandDescriptor candidate in commands)
            {
                if (candidate.Prefix == prefix && candidate.Kind == kind)
                {
                    descriptor = candidate;
                }
            }
            if (descriptor == null)
            {
                return null;
            }
            words = words[1..];
        }
        if (words.Length > descriptor.Parameters.Length)
        {
            return null;
        }
        var draft = new CommandDraft(descriptor);
        for (int i = 0; i < words.Length; i++)
        {
            draft._values[i] = descriptor.Parameters[i].Type == ECommandParameter.Percent ? words[i].TrimEnd('%') : words[i];
        }
        return draft;
    }

    private bool HasKnownOperator(int parameter)
    {
        foreach (string op in Operators)
        {
            if (op == _values[parameter])
            {
                return true;
            }
        }
        return false;
    }

    // Anything that would end the value early is dropped, and a space, which no
    // name has, becomes an underscore.
    public void Set(int parameter, string value)
    {
        ECommandParameter type = Descriptor.Parameters[parameter].Type;
        if (type == ECommandParameter.Operator)
        {
            _values[parameter] = value;
            return;
        }
        bool isName = type is not (ECommandParameter.Value or ECommandParameter.Number or ECommandParameter.Percent);
        string stops = Descriptor.Syntax == ECommandSyntax.Words ? ";\"" : ";\"=<>!+:";
        var kept = new StringBuilder();
        foreach (char c in value.TrimStart())
        {
            if (char.IsWhiteSpace(c))
            {
                kept.Append(isName ? "_" : "");
            }
            else if (!stops.Contains(c) && (c != '%' || type != ECommandParameter.Percent))
            {
                kept.Append(c);
            }
        }
        _values[parameter] = kept.ToString();
    }

    // The command as a cell holds it. A value after a missing one is left out,
    // because it would read back in the missing one's place.
    public string Write()
    {
        switch (Descriptor.Syntax)
        {
            case ECommandSyntax.VariableWrite:
            case ECommandSyntax.VariableTest:
                return Descriptor.Prefix + string.Concat(_values);
            case ECommandSyntax.Understands:
                return $"{Descriptor.Prefix}{(_values[0].Length > 0 ? ":" + _values[0] : "")}{_values[1]}{_values[2]}%";
            case ECommandSyntax.File:
                return _values[0];
        }
        var words = new List<string>();
        if (Descriptor.Kind != null)
        {
            words.Add(Descriptor.Kind);
        }
        for (int i = 0; i < _values.Length && _values[i].Length > 0; i++)
        {
            words.Add(Descriptor.Parameters[i].Type == ECommandParameter.Percent ? _values[i] + "%" : _values[i]);
        }
        return Descriptor.Prefix + string.Join(" ", words);
    }
}
