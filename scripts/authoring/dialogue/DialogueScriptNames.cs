using System;
using System.Collections.Generic;
using System.Reflection;
using Godot;

// Which branches the world scripts name. A script's [ConversationKey] constant
// names a branch and the painter placement that speaks it, so finding the character
// takes the world's placements.
public sealed class DialogueScriptNames
{
	// Conversation is the compiled file, or null when no placed NPC has the speaker's
	// name and so whose branch it is cannot be known.
	readonly record struct Use(string World, string Conversation, string Branch, string Constant);

	// Filled at the first question, because loading a painted world's placements is
	// slow.
	List<Use> _uses;

	// The constant that names this branch, or null. One whose speaker is unknown
	// counts for every character of its world.
	public string Find(string world, string character, string branch)
	{
		_uses ??= Collect();
		string conversation = DialoguePaths.CompiledConversation(ProjectSettings.GlobalizePath("res://"), world, character);
		conversation = ProjectSettings.LocalizePath(conversation);
		foreach (Use use in _uses)
		{
			if (use.Branch == branch && (use.Conversation == null ? use.World == world : use.Conversation == conversation))
			{
				return use.Constant;
			}
		}
		return null;
	}

	static List<Use> Collect()
	{
		var uses = new List<Use>();
		var deep = new[] { true };
		foreach (string world in DirAccess.GetDirectoriesAt(WorldScope.WorldsRoot))
		{
			var root = new[] { WorldScope.RootOf(world) };
			var spokenBy = new Dictionary<string, string>();
			foreach (string path in ResourceTypeIndex.In(typeof(WorldMapPlacements), root, deep))
			{
				foreach (EntityPlacement placement in ResourceLoader.Load<WorldMapPlacements>(path)?.entities ?? Array.Empty<EntityPlacement>())
				{
					if (placement?.Name != null && placement.Entry is NpcSpawnEntry { npc.conversation: { } conversation })
					{
						spokenBy.TryAdd(placement.Name, conversation.ResourcePath);
					}
				}
			}
			foreach (string path in ResourceTypeIndex.In(typeof(WorldStartData), root, deep))
			{
				WorldScriptData script = ResourceLoader.Load<WorldStartData>(path)?.scriptData;
				foreach ((FieldInfo field, string branch) in WorldScriptNames.In(script))
				{
					if (field.GetCustomAttribute<ConversationKeyAttribute>() is { } key)
					{
						uses.Add(new Use(world, spokenBy.GetValueOrDefault(key.Speaker), branch, $"{script.GetType().Name}.{field.Name}"));
					}
				}
			}
		}
		return uses;
	}
}
