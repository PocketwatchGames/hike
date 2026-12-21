using System.Collections.Generic;
using Godot;

// One resolved hook command: what a placement's typed text (ActionCommand)
// came to once its names were looked up. This is what the sim state carries and
// the .hike stores — paths that ship, never names to scan for — so a loaded
// world does no directory search and cannot fail a lookup the bake passed.
public sealed class HookCommand
{
    public CommandDescriptor Command;
    // The one name the command takes: a variable id, a placement name, or the
    // res:// path of a file.
    public string Ref;
    // An operator, as its index in CommandRegistry.WriteOperators.
    public int Op;
    // The one whole number it takes.
    public int Operand;

    // The live action this runs as — the same resource a conversation cell
    // compiles to, so a door and a dialogue line behave identically. Null (with
    // an error) if the stored path no longer loads.
    public ConversationAction Materialize()
    {
        CommandResource resource = Command.Resource;
        if (resource == null)
        {
            return LoadOrError(Command.Parameters[0].FileClass) as ConversationAction;
        }
        var command = new ActionCommand(Command, Ref);
        foreach (CommandArgument argument in command.Arguments)
        {
            switch (argument.Parameter.Type)
            {
                case ECommandParameter.Operator:
                    argument.Text = CommandRegistry.WriteOperators[Op];
                    break;
                case ECommandParameter.Value:
                case ECommandParameter.Number:
                    argument.Text = Operand.ToString();
                    argument.Number = Operand;
                    break;
                default:
                    argument.Text = Ref;
                    break;
            }
        }
        var action = (ConversationAction)System.Activator.CreateInstance(GameType(resource.ClassName));
        foreach (CommandField field in resource.Fields)
        {
            string fileClass = field.Parameter != null ? command.Argument(field.Parameter).Parameter.FileClass : null;
            Variant? value = fileClass != null ? LoadOrError(fileClass) : command.ValueOf(field) switch
            {
                string name => new StringName(name),
                bool flag => flag,
                int number => number,
                float number => number,
                _ => null,
            };
            if (value is Variant set)
            {
                action.Set(field.Property, set);
            }
        }
        return action;
    }

    private Resource LoadOrError(string className)
    {
        if (ResourceLoader.Load(Ref) is Resource loaded && GameType(className).IsInstanceOfType(loaded))
        {
            return loaded;
        }
        GD.PushError($"HookCommand: '{Ref}' did not load as a {className}.");
        return null;
    }

    // This project uses no namespaces, so a class name is a type name.
    public static System.Type GameType(string className)
    {
        return typeof(ConversationAction).Assembly.GetType(className, throwOnError: true);
    }
}

// One hook as resolved at spawn: immutable, so every entity a placement files
// shares it, and each keeps its own fired flag (EntityHooks).
public sealed class EntityHookSpec
{
    public EEntityEvent On;
    public bool Once;
    public HookCommand[] Commands;
}

// Resolves a hook's typed commands against the project: the grammar is
// ActionCommand's (shared with the conversation importer), the lookups mirror
// the importer's folders and WorldScope's shadowing.
public static class EntityHookCommands
{
    private const string SharedQuests = "res://resources/data/worlds/shared/quests/";
    private const string ScriptActions = "res://resources/data/dialogue_scripts/actions/";
    private const string SharedActions = "res://resources/data/worlds/shared/conversation/actions/";

    // The first problem with `text`, or null when every command resolves.
    public static string FirstError(string text, string world)
    {
        var errors = new List<string>();
        Resolve(text, world, errors);
        return errors.Count > 0 ? errors[0] : null;
    }

    // Every command of `text` that resolves; each one that does not adds a
    // message to `errors` and is left out.
    public static HookCommand[] Resolve(string text, string world, List<string> errors)
    {
        var resolved = new List<HookCommand>();
        foreach (string token in ActionCommand.SplitCell(text))
        {
            ActionCommand command = ActionCommand.Parse(token, out string error);
            if (command == null)
            {
                errors.Add(error);
                continue;
            }
            HookCommand hook = ResolveOne(command, world, out error);
            if (hook == null)
            {
                errors.Add(error);
                continue;
            }
            resolved.Add(hook);
        }
        return resolved.ToArray();
    }

    // A placement's authored hooks, resolved for the events its entry raises.
    // Problems are reported with `where` (the placement) and the hook is
    // dropped; null when nothing is left.
    public static EntityHookSpec[] ResolveHooks(Godot.Collections.Array<EntityHook> hooks,
        EEntityEvent[] raised, string world, string where)
    {
        if (hooks == null || hooks.Count == 0)
        {
            return null;
        }
        var specs = new List<EntityHookSpec>();
        var errors = new List<string>();
        foreach (EntityHook hook in hooks)
        {
            if (hook == null)
            {
                continue;
            }
            if (System.Array.IndexOf(raised, hook.hookEvent) < 0)
            {
                GD.PushError($"{where}: a hook on {hook.hookEvent}, which this entity never raises. Dropped.");
                continue;
            }
            errors.Clear();
            HookCommand[] commands = Resolve(hook.commands, world, errors);
            foreach (string error in errors)
            {
                GD.PushError($"{where}: {hook.hookEvent} hook: {error}. Command dropped.");
            }
            if (commands.Length == 0)
            {
                continue;
            }
            specs.Add(new EntityHookSpec { On = hook.hookEvent, Once = hook.once, Commands = commands });
        }
        return specs.Count > 0 ? specs.ToArray() : null;
    }

    private static HookCommand ResolveOne(ActionCommand command, string world, out string error)
    {
        error = null;
        CommandDescriptor descriptor = command.Descriptor;
        if (descriptor.NeedsSpeaker)
        {
            error = $"'{command.Token}' acts on a speaker, and a placement has none";
            return null;
        }
        if (descriptor.HookId == null)
        {
            error = $"'{command.Token}' {descriptor.HookRefusal ?? "cannot run on a placement hook"}";
            return null;
        }
        var hook = new HookCommand { Command = descriptor };
        foreach (CommandArgument argument in command.Arguments)
        {
            string name = argument.Text;
            switch (argument.Parameter.Type)
            {
                case ECommandParameter.Operator:
                    hook.Op = System.Array.IndexOf(CommandRegistry.WriteOperators, name);
                    break;
                case ECommandParameter.Value:
                case ECommandParameter.Number:
                    hook.Operand = (int)argument.Number;
                    break;
                case ECommandParameter.Variable:
                    if (System.Array.IndexOf(DeclaredVariables(), name) < 0)
                    {
                        error = $"'{command.Token}' writes '{name}', which no script_variables registry declares";
                        return null;
                    }
                    hook.Ref = name;
                    break;
                case ECommandParameter.Placement:
                    // Checked against the world's placements by worldmap_check
                    // (ReportReferences), which knows them all.
                    hook.Ref = name;
                    break;
                default:
                    hook.Ref = FindFile(argument.Parameter, name, world, out error);
                    if (hook.Ref == null)
                    {
                        return null;
                    }
                    break;
            }
        }
        if (descriptor.Syntax == ECommandSyntax.File && ActsOnSpeaker(hook.Ref))
        {
            error = $"'{command.Token}' acts on a speaker, and a placement has none";
            return null;
        }
        return hook;
    }

    // The res:// path of the file a parameter names, or null with `error`.
    private static string FindFile(CommandParameter parameter, string name, string world, out string error)
    {
        System.Type type = HookCommand.GameType(parameter.FileClass);
        string path;
        string complaint;
        switch (parameter.Type)
        {
            case ECommandParameter.Quest:
                path = Find(type, name, QuestRoots(world));
                complaint = $"unknown quest '{name}' - no .tres by that basename under worlds/shared/quests/"
                    + (world != null ? $" or worlds/{world}/quests/" : "");
                break;
            case ECommandParameter.ActionFile:
                path = Find(type, name, ActionRoots(world));
                complaint = $"unknown action '{name}' - no .tres by that name in dialogue_scripts/actions/, worlds/shared/conversation/actions/"
                    + (world != null ? $" or worlds/{world}/conversations/actions/" : "");
                break;
            case ECommandParameter.StatusEffect:
                path = FindScoped(type, name, world);
                complaint = $"unknown status effect '{name}' - no StatusEffectData .tres by that basename";
                break;
            default:
                path = FindScoped(type, name, world);
                complaint = $"unknown {parameter.Name} '{name}' - no {parameter.FileClass} .tres by that basename";
                break;
        }
        error = path == null ? complaint : null;
        return path;
    }

    private static bool ActsOnSpeaker(string actionPath)
    {
        return CommandRegistry.ForClass(ResourceLoader.Load(actionPath)?.GetType().Name)?.NeedsSpeaker ?? false;
    }

    // Most specific first: a world's own file shadows a shared one.
    private static string[] QuestRoots(string world)
    {
        return world != null
            ? new[] { WorldScope.RootOf(world) + "quests/", SharedQuests }
            : new[] { SharedQuests };
    }

    private static string[] ActionRoots(string world)
    {
        return world != null
            ? new[] { WorldScope.RootOf(world) + "conversations/actions/", SharedActions, ScriptActions }
            : new[] { SharedActions, ScriptActions };
    }

    private static string Find(System.Type type, string basename, string[] roots)
    {
        foreach (string root in roots)
        {
            foreach (string path in ResourceTypeIndex.In(type, new[] { root }))
            {
                if (path.GetFile().GetBaseName() == basename)
                {
                    return path;
                }
            }
        }
        return null;
    }

    // A `type` file named `basename` anywhere under resources/ that `world` is
    // offered: the world's own shadows an unscoped one (WorldScope).
    private static string FindScoped(System.Type type, string basename, string world)
    {
        string unscoped = null;
        foreach (string path in ResourceTypeIndex.Candidates(type, world))
        {
            if (path.GetFile().GetBaseName() != basename)
            {
                continue;
            }
            if (WorldScope.Of(path) != null)
            {
                return path;
            }
            unscoped ??= path;
        }
        return unscoped;
    }

    // Every declared variable id, of either type.
    public static string[] DeclaredVariables()
    {
        var names = new List<string>();
        foreach (string path in ResourceTypeIndex.Candidates(typeof(ScriptVariableRegistry), null))
        {
            if (ResourceLoader.Load(path) is not ScriptVariableRegistry registry)
            {
                continue;
            }
            foreach (ScriptVariableData variable in registry.variables)
            {
                if (variable?.id != null && !variable.id.IsEmpty)
                {
                    names.Add(variable.id.ToString());
                }
            }
        }
        return names.ToArray();
    }
}
