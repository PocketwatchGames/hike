using System;
using System.Collections.Generic;

// Every command an action cell, a condition cell or a placement hook can hold.
// To add one, add its descriptor here and its ConversationAction (or
// ConversationCondition) subclass; the dialogue tests say what is missing.
//
// Plain C# with no Godot types, because tools/ compiles it too.
public static class CommandRegistry
{
    // Inline forms, in the order an error lists them; then classes only an
    // authored file can use; then the authored file itself.
    public static readonly IReadOnlyList<CommandDescriptor> Actions = new[]
    {
        new CommandDescriptor
        {
            Prefix = "var:",
            Syntax = ECommandSyntax.VariableWrite,
            Form = "var:<variable>=<value> or +=<number>",
            Parameters = Variable(ECommandParameter.Variable),
            Template = "Sets '{variable}' to {value}",
            TemplateFor = c => IsAdd(c) ? "Adds {value} to '{variable}'" : null,
            FileTemplate = "Changes a variable",
            Resource = VariableWrite(),
            Repeat = ERepeatSafety.Unsafe,
            RepeatFor = RepeatOfWrite,
            HookId = 0,
        },
        new CommandDescriptor
        {
            Prefix = "npcvar:",
            Syntax = ECommandSyntax.VariableWrite,
            Form = "npcvar:<variable>=<value> or +=<number>",
            Parameters = Variable(ECommandParameter.SpeakerVariable),
            Template = "Sets the speaker's '{variable}' to {value}",
            TemplateFor = c => IsAdd(c) ? "Adds {value} to the speaker's '{variable}'" : null,
            Resource = VariableWrite(),
            NeedsSpeaker = true,
            Repeat = ERepeatSafety.Unsafe,
            RepeatFor = RepeatOfWrite,
        },
        new CommandDescriptor
        {
            Prefix = "spawn_loot:",
            Parameters = new[]
            {
                new CommandParameter(ECommandParameter.Item, "item"),
                new CommandParameter(ECommandParameter.Number, "count") { Optional = true, Default = "1" },
            },
            Template = "Speaker drops {count} {item}",
            FileTemplate = "Speaker drops items",
            Resource = new CommandResource("DropLootAction",
                List("loot", "ItemCount", new CommandResource("ItemCount",
                    Child("descriptor", new CommandResource("ItemDescriptor", From("item", "item"))),
                    From("count", "count")))),
            NeedsSpeaker = true,
            Repeat = ERepeatSafety.Unsafe,
            WhenMissing = "names no item - say 'spawn_loot:lantern'",
            WhenExtra = "has more than an item and a count - one gift per token, ';'-separate several",
        },
        Teach("language", ECommandParameter.Language, "Player learns {percent} of {name}", "LanguageTeachable", "language", new CommandParameter(ECommandParameter.Percent, "percent")
        {
            Optional = true,
            WhenAbsent = "all",
            Invalid = "teaches '{0}' - say how much of the language, from 1% to 100%",
        }),
        Teach("recipe", ECommandParameter.Recipe, "Player learns how to make {name}", "RecipeTeachable", "recipe"),
        Teach("region", ECommandParameter.Region, "Player learns of the region {name}", "RegionTeachable", "region"),
        Teach("item", ECommandParameter.Item, "Player learns what {name} is", "ItemTeachable", "item"),
        Teach("bestiary", ECommandParameter.Bestiary, "Player learns about {name}", "MobTeachable", "species"),
        new CommandDescriptor
        {
            Prefix = "start_quest:",
            Parameters = new[] { new CommandParameter(ECommandParameter.Quest, "quest") },
            Template = "Starts the quest '{quest}'",
            FileTemplate = "Starts a quest",
            Resource = new CommandResource("StartQuestAction", From("quest", "quest")),
            HookId = 3,
            WhenMissing = "must name exactly one quest - say 'start_quest:find_festering_man'",
        },
        new CommandDescriptor
        {
            Prefix = "complete_quest:",
            Parameters = new[] { new CommandParameter(ECommandParameter.Quest, "quest") },
            Template = "Completes the quest '{quest}'",
            FileTemplate = "Completes a quest",
            Resource = new CommandResource("CompleteQuestAction", From("quest", "quest")),
            HookId = 4,
            WhenMissing = "must name exactly one quest - say 'complete_quest:find_festering_man'",
        },
        new CommandDescriptor
        {
            // The node may end the conversation itself, by removing the speaker.
            Prefix = "behavior:",
            Parameters = new[] { new CommandParameter(ECommandParameter.BehaviorNode, "node") },
            Template = "Speaker switches to its '{node}' behavior",
            FileTemplate = "Speaker switches behavior",
            Resource = new CommandResource("SetSpeakerBehaviorAction", From("behavior", "node")),
            NeedsSpeaker = true,
            MayRemoveSpeaker = true,
            WhenMissing = "must name one behavior node of the speaker's brain - say 'behavior:Escape'",
        },
        new CommandDescriptor
        {
            Prefix = "reappear:",
            Parameters = new[] { new CommandParameter(ECommandParameter.Placement, "place") },
            Template = "Speaker vanishes and reappears at '{place}'",
            FileTemplate = "Speaker vanishes and reappears somewhere else",
            Resource = new CommandResource("ReappearAction", From("place", "place")),
            NeedsSpeaker = true,
            WhenMissing = "must name one place - a named painter placement, e.g. 'reappear:bear_body'",
        },
        new CommandDescriptor
        {
            Prefix = "disable:",
            Parameters = new[] { new CommandParameter(ECommandParameter.Placement, "name") },
            Template = "Switches off '{name}'",
            FileTemplate = "Switches a named placement off or on",
            Resource = new CommandResource("SetEntityDisabledAction", From("entity", "name")),
            // The name may be the speaker's own.
            MayRemoveSpeaker = true,
            HookId = 8,
            WhenMissing = "must name one entity - a named painter placement, e.g. 'disable:this_way3_talk'",
        },
        new CommandDescriptor
        {
            Prefix = "enable:",
            Parameters = new[] { new CommandParameter(ECommandParameter.Placement, "name") },
            Template = "Switches on '{name}'",
            Resource = new CommandResource("SetEntityDisabledAction", From("entity", "name"), Set("disabled", _ => false)),
            HookId = 9,
            WhenMissing = "must name one entity - a named painter placement, e.g. 'enable:this_way3_talk'",
        },
        new CommandDescriptor
        {
            Prefix = "add_status:",
            Parameters = new[] { new CommandParameter(ECommandParameter.StatusEffect, "status") },
            Template = "Player gains '{status}'",
            FileTemplate = "Player gains a status effect",
            Resource = new CommandResource("AddStatusEffectAction", From("effect", "status")),
            Repeat = ERepeatSafety.DependsOnFile,
            HookId = 10,
            WhenMissing = "must name one status effect - the basename of its .tres, e.g. 'add_status:trait_chef'",
        },

        new CommandDescriptor
        {
            Template = "Closes the conversation and opens the speaker's trade screen",
            Resource = new CommandResource("OpenShopAction"),
            NeedsSpeaker = true,
            Flow = EConversationFlow.Closes,
        },
        new CommandDescriptor
        {
            Template = "Closes the conversation and the speaker joins the party",
            Resource = new CommandResource("RecruitToPartyAction"),
            NeedsSpeaker = true,
            Flow = EConversationFlow.Closes,
            MayRemoveSpeaker = true,
        },
        new CommandDescriptor
        {
            Template = "Closes the conversation and the speaker dies",
            Resource = new CommandResource("KillSpeakerAction"),
            NeedsSpeaker = true,
            Flow = EConversationFlow.Closes,
            MayRemoveSpeaker = true,
        },
        new CommandDescriptor
        {
            Template = "Player names their character",
            Resource = new CommandResource("NamePlayerAction"),
            Flow = EConversationFlow.Holds,
        },
        new CommandDescriptor
        {
            Template = "Player changes their character's appearance",
            Resource = new CommandResource("ChangeAppearanceAction"),
            Flow = EConversationFlow.Holds,
        },
        new CommandDescriptor
        {
            Template = "Speaker fades out and stays hidden until a script brings them back",
            Resource = new CommandResource("VanishAction"),
            NeedsSpeaker = true,
            MayRemoveSpeaker = true,
        },
        new CommandDescriptor
        {
            Template = "Speaker grunts",
            Resource = new CommandResource("VocalizeAction"),
            NeedsSpeaker = true,
        },
        new CommandDescriptor
        {
            Template = "Player learns the speaker's name",
            Resource = new CommandResource("LearnNameAction"),
            NeedsSpeaker = true,
        },
        new CommandDescriptor
        {
            Template = "Applies item effects to the player",
            Resource = new CommandResource("ApplyItemEffectsAction"),
            Repeat = ERepeatSafety.DependsOnFile,
        },

        new CommandDescriptor
        {
            Syntax = ECommandSyntax.File,
            Form = "<action file>",
            Parameters = new[] { new CommandParameter(ECommandParameter.ActionFile, "file") },
            Template = "Runs '{file}'",
            HookId = 7,
        },
    };

    public static readonly IReadOnlyList<CommandDescriptor> Conditions = new[]
    {
        new CommandDescriptor
        {
            Prefix = "var:",
            Syntax = ECommandSyntax.VariableTest,
            Form = "var:<variable> or var:<variable><operator><value>",
            Parameters = Variable(ECommandParameter.Variable),
            Template = "'{variable}' is {operator} {value}",
            FileTemplate = "Tests a variable",
            Resource = VariableTest(),
        },
        new CommandDescriptor
        {
            Prefix = "npcvar:",
            Syntax = ECommandSyntax.VariableTest,
            Form = "npcvar:<variable> or npcvar:<variable><operator><value>",
            Parameters = Variable(ECommandParameter.SpeakerVariable),
            Template = "The speaker's '{variable}' is {operator} {value}",
            Resource = VariableTest(),
            NeedsSpeaker = true,
        },
        new CommandDescriptor
        {
            Prefix = "understands",
            Syntax = ECommandSyntax.Understands,
            Form = "understands>=<percent>%, understands<<percent>% or understands:<language>...",
            Parameters = new[]
            {
                new CommandParameter(ECommandParameter.Language, "language") { Optional = true, WhenAbsent = "the speaker's language" },
                new CommandParameter(ECommandParameter.Operator, "operator"),
                new CommandParameter(ECommandParameter.Percent, "percent"),
            },
            Template = "Player knows {operator} {percent} of {language}",
            FileTemplate = "Tests how much of a language the player knows",
            Resource = new CommandResource("UnderstandsLanguageCondition",
                From("language", "language"),
                Set("threshold", c => (float)c.Argument("percent").Number / 100f),
                Set("below", c => c.Argument("operator").Text == "<" ? true : null)),
            // For its language, unless the condition names one.
            NeedsSpeaker = true,
            WhenAction = "tests what the player understands - that is a condition, not an action",
        },
        new CommandDescriptor
        {
            Syntax = ECommandSyntax.File,
            Form = "<condition file>",
            Parameters = new[] { new CommandParameter(ECommandParameter.ConditionFile, "file") },
            Template = "'{file}' passes",
        },
    };

    // By EScriptVarSetOp and EScriptVarCompareOp ordinal; a comparison with true
    // or false has two ordinals of its own, IsTrue and IsFalse, before these.
    public static readonly string[] WriteOperators = { "=", "+=" };
    public static readonly string[] TestOperators = { "=", "!=", ">", ">=", "<", "<=" };
    public static readonly string[] UnderstandsOperators = { ">=", "<" };
    private const int IsTrueOp = 0;
    private const int IsFalseOp = 1;
    private const int FirstNumberOp = 2;

    private static readonly Dictionary<string, CommandDescriptor> ByClass = IndexClasses();

    // The descriptor that says how an authored file of this class behaves, or null
    // for an unregistered class.
    public static CommandDescriptor ForClass(string className)
    {
        return className != null && ByClass.TryGetValue(className, out CommandDescriptor descriptor) ? descriptor : null;
    }

    // The command a .hike stores as `id`, or null.
    public static CommandDescriptor ForHook(int id)
    {
        foreach (CommandDescriptor descriptor in Actions)
        {
            if (descriptor.HookId == id)
            {
                return descriptor;
            }
        }
        return null;
    }

    private static Dictionary<string, CommandDescriptor> IndexClasses()
    {
        var byClass = new Dictionary<string, CommandDescriptor>(StringComparer.Ordinal);
        foreach (IReadOnlyList<CommandDescriptor> list in new[] { Actions, Conditions })
        {
            foreach (CommandDescriptor descriptor in list)
            {
                if (descriptor.ClassName != null)
                {
                    // Several commands may share a class; the first speaks for it.
                    byClass.TryAdd(descriptor.ClassName, descriptor);
                }
            }
        }
        return byClass;
    }

    // ---- Shorthand for the table ----------------------------------------------

    private static CommandField From(string property, string parameter)
    {
        return new CommandField(property) { Parameter = parameter };
    }

    private static CommandField Set(string property, Func<ActionCommand, object> value)
    {
        return new CommandField(property) { Value = value };
    }

    private static CommandField Child(string property, CommandResource child)
    {
        return new CommandField(property) { Child = child };
    }

    private static CommandField List(string property, string elementClass, CommandResource only)
    {
        return new CommandField(property) { Child = only, ArrayOf = elementClass };
    }

    private static CommandDescriptor Teach(string kind, ECommandParameter type, string template, string conceptClass, string property, CommandParameter amount = null)
    {
        var name = new CommandParameter(type, "name");
        CommandField target = From(property, "name");
        var concept = amount != null
            ? new CommandResource(conceptClass, target, From(amount.Name, amount.Name))
            : new CommandResource(conceptClass, target);
        // A language lesson is remembered by its resource path (Player.LessonSourceKey).
        concept.StableId = "Teach";
        return new CommandDescriptor
        {
            Prefix = "teach:",
            Kind = kind,
            Parameters = amount != null ? new[] { name, amount } : new[] { name },
            Template = template,
            FileTemplate = "Teaches the player something",
            Resource = new CommandResource("TeachAction", List("concepts", "TeachableConcept", concept)),
            HookRefusal = "- a lesson is identified by the file it comes from, and a hook is not one; teach from an authored action file instead",
            WhenMissing = $"names a kind but nothing to teach - say 'teach:{kind} <name>'",
            WhenExtra = amount != null
                ? $"- a partial lesson is 'teach:{kind} {{0}} <percent>%', e.g. 'teach:{kind} {{0}} 10%'; leave it off to teach the whole tongue"
                : "has more than a kind and a name - only a language takes an amount, and ';'-separates several things taught",
        };
    }

    private static CommandParameter[] Variable(ECommandParameter type)
    {
        return new[]
        {
            new CommandParameter(type, "variable"),
            new CommandParameter(ECommandParameter.Operator, "operator"),
            new CommandParameter(ECommandParameter.Value, "value"),
        };
    }

    private static CommandResource VariableWrite()
    {
        return new CommandResource("SetScriptVarAction",
            From("variable", "variable"),
            Set("op", c => Array.IndexOf(WriteOperators, c.Argument("operator").Text)),
            Set("operand", c => (int)c.Argument("value").Number));
    }

    private static CommandResource VariableTest()
    {
        return new CommandResource("ScriptVarCondition",
            From("variable", "variable"),
            Set("op", TestOp),
            Set("operand", c => c.Argument("value").IsBool ? 0 : (int)c.Argument("value").Number));
    }

    private static object TestOp(ActionCommand command)
    {
        string written = command.Argument("operator").Text;
        CommandArgument value = command.Argument("value");
        if (value.IsBool)
        {
            return (written == "=") == (value.Number != 0) ? IsTrueOp : IsFalseOp;
        }
        return FirstNumberOp + Array.IndexOf(TestOperators, written);
    }

    private static bool IsAdd(ActionCommand command)
    {
        return command.Argument("operator").Text == "+=";
    }

    private static ERepeatSafety RepeatOfWrite(ActionCommand command)
    {
        return IsAdd(command) ? ERepeatSafety.Unsafe : ERepeatSafety.Safe;
    }
}
