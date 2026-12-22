using System;
using System.Collections.Generic;
using System.Reflection;

// What a world script's string constant NAMES, so worldmap_check can hold it
// against the world it scripts. A name in C# is otherwise invisible to every
// check: a typo'd trigger never fires, a typo'd line is never said, and a
// typo'd variable reads false forever, all without a word. Tag every name
// constant a WorldScriptData subclass uses; an untagged one is unchecked.

// A named painter placement — a waypoint, an entity, a mob.
[AttributeUsage(AttributeTargets.Field)]
public sealed class PlacementNameAttribute : Attribute
{
}

// A named trigger box (WorldMapPlacements.triggers).
[AttributeUsage(AttributeTargets.Field)]
public sealed class TriggerNameAttribute : Attribute
{
}

// A declared script variable.
[AttributeUsage(AttributeTargets.Field)]
public sealed class ScriptVariableNameAttribute : Attribute
{
}

// A branch of the conversation of the mob placed under `speaker`.
[AttributeUsage(AttributeTargets.Field)]
public sealed class ConversationKeyAttribute : Attribute
{
    public readonly string Speaker;
    // Said with WorldScriptApi.Say rather than opened as a conversation, so the
    // branch must be one that ConversationBranch.CanBeSaid allows.
    public bool IsStandingLine;

    public ConversationKeyAttribute(string speaker)
    {
        Speaker = speaker;
    }
}

// The string constants a world script declares, tagged or not.
public static class WorldScriptNames
{
    public static IEnumerable<(FieldInfo Field, string Value)> In(WorldScriptData script)
    {
        const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
        foreach (FieldInfo field in script?.GetType().GetFields(Statics) ?? Array.Empty<FieldInfo>())
        {
            if (field.IsLiteral && field.GetRawConstantValue() is string value)
            {
                yield return (field, value);
            }
        }
    }
}
