using System;
using System.Collections.Generic;

// How the text after a command's prefix is read.
public enum ECommandSyntax
{
    // Words separated by spaces, one per parameter.
    Words,
    // <variable> <operator> <value>, writing (`=`, `+=`) or testing (`=`, `>=`, ...).
    VariableWrite,
    VariableTest,
    // understands[:<language>] <operator> <percent>.
    Understands,
    // No prefix: the whole token is the basename of an authored .tres.
    File,
}

// What a parameter names, and so how it is looked up and which picker edits it.
public enum ECommandParameter
{
    // Files, by basename (a language by its LanguageData.id).
    Item,
    Quest,
    StatusEffect,
    Language,
    // An item, named for how it is made.
    Recipe,
    Region,
    // A SpeciesData, for its bestiary entry.
    Bestiary,
    ActionFile,
    ConditionFile,
    // A variable declared under script_variables/, and the speaking character's
    // own, which using it declares.
    Variable,
    SpeakerVariable,
    // Typed as text: they depend on the map, and on the speaker's species.
    Placement,
    BehaviorNode,
    Operator,
    // true, false or a whole number.
    Value,
    // A whole number of 1 or more.
    Number,
    // A share of a language, up to 100. The % is optional.
    Percent,
}

// What happens when the same action runs again.
public enum ERepeatSafety
{
    // Nothing more than the first time.
    Safe,
    // It gives, adds or spends again.
    Unsafe,
    // The file it names decides (a status effect's maxStack).
    DependsOnFile,
}

// What an action does to the conversation it runs in.
public enum EConversationFlow
{
    Continues,
    // Ends it: the next paragraph, chooser or destination never comes.
    Closes,
    // Pauses it until the player answers.
    Holds,
}

public sealed class CommandParameter
{
    public readonly ECommandParameter Type;
    public readonly string Name;
    public bool Optional;
    // The value a left-out parameter has, as it would be typed. Null when leaving
    // it out means something no value says; the preview then uses WhenAbsent.
    public string Default;
    public string WhenAbsent;
    // What is wrong with a value of the wrong type; {0} is the value.
    public string Invalid;

    public CommandParameter(ECommandParameter type, string name)
    {
        Type = type;
        Name = name;
    }

    // The class of the file it names, or null when it names none.
    public string FileClass => Type switch
    {
        ECommandParameter.Item or ECommandParameter.Recipe => "ItemData",
        ECommandParameter.Quest => "QuestData",
        ECommandParameter.StatusEffect => "StatusEffectData",
        ECommandParameter.Language => "LanguageData",
        ECommandParameter.Region => "RegionData",
        ECommandParameter.Bestiary => "SpeciesData",
        ECommandParameter.ActionFile => "ConversationAction",
        ECommandParameter.ConditionFile => "ConversationCondition",
        _ => null,
    };
}

// One property of the resource a command becomes. Exactly one source is set.
public sealed class CommandField
{
    public readonly string Property;
    // The parameter whose value goes in as it is: a file as a reference, a name
    // as a StringName, a number as a number. Left out when the parameter was, or
    // when it says its own default.
    public string Parameter;
    // Any other value: a string (as a StringName), int, float or bool. Null
    // leaves the property at its default.
    public Func<ActionCommand, object> Value;
    // A resource of its own, inside an array of ArrayOf when that is set.
    public CommandResource Child;
    public string ArrayOf;

    public CommandField(string property)
    {
        Property = property;
    }
}

// The resource a command becomes, both in a compiled conversation and when a
// placement hook runs it.
public sealed class CommandResource
{
    public readonly string ClassName;
    public readonly CommandField[] Fields;
    // Set on a resource the game saves by its id in the file: the id is this, the
    // id of its dialogue row and what it names, so an unrelated edit cannot move it.
    public string StableId;
    // True when this or anything inside it has one, so its row needs an id.
    public bool HasStableId => StableId != null || Array.Exists(Fields, f => f.Child != null && f.Child.HasStableId);

    public CommandResource(string className, params CommandField[] fields)
    {
        ClassName = className;
        Fields = fields;
    }
}

// Everything there is to know about one command or condition. The parser, the
// dialogue compiler, placement hooks, the previews and the editor's pickers all
// read it from here (CommandRegistry holds the table).
public sealed class CommandDescriptor
{
    // What the token starts with, e.g. "spawn_loot:". Null for the File form and
    // for a class only an authored file can use.
    public string Prefix;
    // The word after the prefix, where one prefix covers several commands (`teach:`).
    public string Kind;
    public ECommandSyntax Syntax;
    public CommandParameter[] Parameters = Array.Empty<CommandParameter>();
    // How it is written, e.g. "spawn_loot:<item> [count]".
    public string Form
    {
        get => _form ?? WordsForm();
        init => _form = value;
    }
    private readonly string _form;

    // What it does in plain English, with {parameter} where a value goes.
    public string Template;
    // Set when the wording depends on the values.
    public Func<ActionCommand, string> TemplateFor;
    // The same for an authored file of this class with no description of its own.
    // Needed only when Template has values in it, which a file does not show.
    public string FileTemplate;

    // Null for the File form: the file is the resource.
    public CommandResource Resource;
    public string ClassName => Resource?.ClassName;

    public bool NeedsSpeaker;
    public ERepeatSafety Repeat;
    // Set when it depends on the values.
    public Func<ActionCommand, ERepeatSafety> RepeatFor;
    public EConversationFlow Flow;
    // The player may not be able to talk to the speaker again afterwards.
    public bool MayRemoveSpeaker;

    // Set when a painter placement hook can run it. The number is what a baked
    // .hike stores, so it never changes and is never reused; the next free one is
    // 11 (1, 2, 5 and 6 belonged to commands hooks refuse). A hook stores one
    // name and one whole number, so a command with more needs a new .hike format.
    public int? HookId;

    // Error text, following the token. Each has a plain default.
    // Why a hook refuses it, when the reason is not NeedsSpeaker.
    public string HookRefusal;
    public string WhenMissing;
    // {0} is the first value.
    public string WhenExtra;
    // A condition written in an action cell.
    public string WhenAction;

    public CommandParameter Parameter(string name)
    {
        return Array.Find(Parameters, p => p.Name == name)
            ?? throw new ArgumentException($"{Form} has no parameter '{name}'", nameof(name));
    }

    private string WordsForm()
    {
        var words = new List<string>();
        if (Kind != null)
        {
            words.Add(Kind);
        }
        foreach (CommandParameter parameter in Parameters)
        {
            words.Add(parameter.Optional ? $"[{parameter.Name}]" : $"<{parameter.Name}>");
        }
        return Prefix + string.Join(" ", words);
    }
}
