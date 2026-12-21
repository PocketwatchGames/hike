using Godot;
using System.Collections.Generic;
using System.Text;

// Loads a painted world-map document and reports what the bake would make of its
// WATER — how much stands, how much is latent under the ground, how much has
// been erased, and how many spill edges the map inks — then quits. It stops at
// the ink: a CASCADE is measured off baked voxels (WaterfallFinder) and this
// builds no world.
//
// Driven by the `worldmap_check` cvar off Main._Ready: the painter's fast
// self-quitting loop, the same shape as shader_check / block_check. It reads the
// layer images and nothing else — no world is built, no .hike is written — so it
// costs about a boot, where reaching the same answers through the painter means
// opening the UI and baking.
public static class WorldMapCheck
{
    // Every chunk-sized rect repainted on its own must reproduce what one
    // whole-map pass draws. That is the granularity the painter repaints at, and
    // the StampsIn prefilter is the thing most able to break it.
    private static int CompareStampRebuilds(WorldMapState ctx, int w, int h,
        int clipY, out int covered)
    {
        WorldMapState.StampPlan all = ctx.PlanStamps(new Rect2I(0, 0, w, h), clipY);
        covered = 0;
        int disagreements = 0;
        int step = ChunkState.SIZE;
        for (int rx = 0; rx < w; rx += step)
        {
            for (int rz = 0; rz < h; rz += step)
            {
                var rect = new Rect2I(rx, rz, Mathf.Min(step, w - rx), Mathf.Min(step, h - rz));
                WorldMapState.StampPlan local = ctx.PlanStamps(rect, clipY);
                for (int px = rect.Position.X; px < rect.Position.X + rect.Size.X; px++)
                {
                    for (int pz = rect.Position.Y; pz < rect.Position.Y + rect.Size.Y; pz++)
                    {
                        // Compared as the plan's ANSWER — which stamp, and the
                        // local Y it draws — rather than as the colour that
                        // answer inks to. Two stamps inking the same colour
                        // compare equal; two stamps do not.
                        //
                        // By PLACEMENT, never by the index: an index is into the
                        // plan that produced it, and a local plan holds only the
                        // stamps meeting its rect, so the same stamp has
                        // different indices in the two.
                        bool hit = ctx.StampHitAt(all, px, pz, out int i, out int top);
                        SubscenePlacement stamp = hit ? all.Stamps[i] : null;
                        if (hit)
                        {
                            covered++;
                        }
                        bool localHit = ctx.StampHitAt(local, px, pz,
                            out int li, out int localTop);
                        SubscenePlacement localStamp = localHit ? local.Stamps[li] : null;
                        if (localStamp != stamp || localTop != top)
                        {
                            disagreements++;
                        }
                    }
                }
            }
        }
        return disagreements;
    }

    // Every trigger box: where, how big, who trips it and what it does. A box
    // that admits nobody, or does nothing and has no name for a script to
    // react to, is reported — it bakes, and silently never matters.
    private static void ReportTriggers(WorldMapState ctx, StringBuilder sb)
    {
        EntityPlacement[] triggers = ctx.Placements?.triggers ?? System.Array.Empty<EntityPlacement>();
        sb.AppendLine($"[worldmap_check] triggers: {triggers.Length}");
        foreach (EntityPlacement placement in triggers)
        {
            if (placement?.Entry is not TriggerSpawnEntry t)
            {
                sb.AppendLine("[worldmap_check] WARN trigger placement with no TriggerSpawnEntry — it bakes nothing");
                continue;
            }
            Rect2I r = t.Footprint(placement.anchorXZ);
            string name = placement.Name ?? "(unnamed)";
            string floor = placement.floorY == EntityPlacement.OnTheGround ? "ground" : $"y={placement.floorY}";
            sb.AppendLine($"[worldmap_check]   {name}: {r.Size.X}x{r.Size.Y} at {r.Position} on {floor}, "
                + $"-{t.depthBelow}/+{t.heightAbove}, actors={t.actors}, {t.repeat}, "
                + $"enter[{Describe(t.enterSetsVariable, t.enterActions)}] exit[{Describe(t.exitSetsVariable, t.exitActions)}]");
            if (t.actors == ETriggerActors.None)
            {
                sb.AppendLine($"[worldmap_check] WARN trigger {name} admits no actors — it can never fire");
            }
            if (!t.HasEffect(placement.Name != null))
            {
                sb.AppendLine($"[worldmap_check] WARN trigger at {r.Position} does nothing: no variable, no actions, and no name for a world script");
            }
        }
    }

    // Every bomb wall: where, how many cells, how many are rock at bake and how
    // many of those have a face the crack overlay can dress. Three ERRORs, each a
    // wall that bakes and is wrong: one with no exposed rock (invisible, cannot be
    // hit), one with a cell in or beside water (a breach floods it), and two
    // walls claiming one cell (breaking either carves the other's rock).
    private static void ReportBombWalls(WorldMapState ctx, StringBuilder sb)
    {
        var owner = new Dictionary<Vector3I, string>();
        var reported = new HashSet<(string, string)>();
        int count = 0;
        foreach (EntityPlacement placement in ctx.Placements?.entities ?? System.Array.Empty<EntityPlacement>())
        {
            if (WorldMapState.BombWallOf(placement) == null)
            {
                continue;
            }
            count++;
            (Vector3I min, Vector3I size) = ctx.BombWallBox(placement);
            string name = $"{placement.Name ?? "(unnamed)"} at {min}";
            WorldMapState.BombWallSurvey s = ctx.SurveyBombWall(placement);
            string floor = placement.floorY == EntityPlacement.OnTheGround ? "ON THE GROUND" : $"floorY={placement.floorY}";
            sb.AppendLine($"[worldmap_check]   bomb wall {name}: {size.X}x{size.Y}x{size.Z}, {s.Cells} cells, "
                + $"{s.Solid} rock at bake, {s.OpenFaced} with an open face, {floor}, facing {(int)placement.facing * 45}");
            if (s.Cells == 0)
            {
                // Refused at bake (MissingPlacementValue); ReportEntities says so too.
                continue;
            }
            if (s.OpenFaced == 0)
            {
                sb.AppendLine($"[worldmap_check] ERROR bomb wall {name} has no rock with an open face — it is invisible and cannot be broken");
            }
            if (s.Wet > 0)
            {
                sb.AppendLine($"[worldmap_check] ERROR bomb wall {name}: {s.Wet} cell(s) are in or beside water");
            }
            if (placement.floorY == EntityPlacement.OnTheGround)
            {
                sb.AppendLine($"[worldmap_check] WARN bomb wall {name} is seated on the ground — it moves with the terrain and can slide off its rock");
            }
            foreach (Vector3I cell in ctx.BombWallCells(placement))
            {
                if (owner.TryGetValue(cell, out string other))
                {
                    if (other != name && reported.Add((other, name)))
                    {
                        sb.AppendLine($"[worldmap_check] ERROR bomb walls {other} and {name} share cell {cell}");
                    }
                    continue;
                }
                owner[cell] = name;
            }
        }
        sb.AppendLine($"[worldmap_check] bomb walls: {count}");
    }

    // Every placement hook — hand-placed entities and stamped scenes' overrides
    // — with its commands resolved exactly as the bake will. A command that does
    // not resolve is dropped at bake with an error, so it is an ERROR here.
    private static void ReportHooks(WorldMapState ctx, StringBuilder sb)
    {
        string world = WorldScope.Of(ctx.Data?.PlacementsPath);
        int count = 0;
        foreach (EntityPlacement placement in ctx.Placements?.entities ?? System.Array.Empty<EntityPlacement>())
        {
            count += ReportHooksOf(placement?.Entry, placement?.Name ?? $"entity at {placement?.anchorXZ}", world, sb);
        }
        foreach (SubscenePlacement stamp in ctx.Placements?.placements ?? System.Array.Empty<SubscenePlacement>())
        {
            foreach (SubsceneEntityOverride o in stamp?.entityOverrides ?? System.Array.Empty<SubsceneEntityOverride>())
            {
                count += ReportHooksOf(o?.custom, $"{stamp.path.GetFile()} at {stamp.anchorXZ}, entity {o?.entityId}", world, sb);
            }
        }
        sb.AppendLine($"[worldmap_check] placement hooks: {count}");
    }

    private static int ReportHooksOf(SpawnEntryData entry, string where, string world, StringBuilder sb)
    {
        if (entry?.hooks == null || entry.hooks.Count == 0)
        {
            return 0;
        }
        int count = 0;
        foreach (EntityHook hook in entry.hooks)
        {
            if (hook == null)
            {
                continue;
            }
            count++;
            sb.AppendLine($"[worldmap_check]   hook {where}: on {hook.hookEvent}{(hook.once ? " (once)" : "")}: {hook.commands}");
            if (System.Array.IndexOf(entry.HookEvents, hook.hookEvent) < 0)
            {
                sb.AppendLine($"[worldmap_check] ERROR hook {where}: {entry.GetType().Name} never raises {hook.hookEvent}");
            }
            var errors = new List<string>();
            HookCommand[] resolved = EntityHookCommands.Resolve(hook.commands, world, errors);
            foreach (string error in errors)
            {
                sb.AppendLine($"[worldmap_check] ERROR hook {where}: {error}");
            }
            if (resolved.Length == 0 && errors.Count == 0)
            {
                sb.AppendLine($"[worldmap_check] WARN hook {where}: no commands - it does nothing");
            }
        }
        return count;
    }

    // Every indexed palette slot whose file is gone or is the wrong type. Run by
    // every bake (WorldMapData.BakeToWorldFile), which refuses the document
    // while any is reported. Returns the number of ERRORs.
    public static int ReportDeadPaletteSlots(WorldMapState ctx, StringBuilder sb)
    {
        int errors = 0;
        foreach (AuthoringPaletteSource source in AuthoringPaletteSource.Table)
        {
            if (!source.Indexed)
            {
                continue;
            }
            string[] slots = ctx.Palettes.For(source.Id).slots ?? System.Array.Empty<string>();
            for (int i = 0; i < slots.Length; i++)
            {
                if (source.IsDeadSlot(slots[i]))
                {
                    sb.AppendLine($"[worldmap_check] ERROR palette {source.Id} slot {i} names {slots[i]}, "
                        + $"which is not a {source.Type.Name} on disk. If the file moved, repoint the slot in "
                        + $"palettes.tres at its new path (keep the slot's position); if it is gone for good, "
                        + $"blank the path to retire the slot (its columns bake as none).");
                    errors++;
                }
            }
        }
        return errors;
    }

    // Every NAME something aims at, held against the names this document gives
    // its placements: the world script's tagged constants (WorldScriptNames), the
    // `disable:` / `enable:` / `reappear:` targets in the world's conversations,
    // trigger actions and placement hooks. Also the two other things dialogue
    // cannot be checked for alone: `behavior:` nodes, which depend on who is
    // speaking, and the branches a script opens. All of it is otherwise unchecked
    // until it fires — and a typo'd trigger never fires at all. Also run by
    // every bake (WorldMapData.BakeToWorldFile). Returns the number of ERRORs.
    public static int ReportReferences(WorldMapState ctx, StringBuilder sb)
    {
        int errors = 0;
        void Error(string message)
        {
            sb.AppendLine($"[worldmap_check] ERROR {message}");
            errors++;
        }

        var entities = new Dictionary<string, EntityPlacement>();
        foreach (EntityPlacement placement in ctx.Placements?.entities ?? System.Array.Empty<EntityPlacement>())
        {
            if (placement?.Name != null)
            {
                entities.TryAdd(placement.Name, placement);
            }
        }
        var triggers = new HashSet<string>();
        foreach (EntityPlacement placement in ctx.Placements?.triggers ?? System.Array.Empty<EntityPlacement>())
        {
            if (placement?.Name == null)
            {
                continue;
            }
            if (entities.ContainsKey(placement.Name) || !triggers.Add(placement.Name))
            {
                Error($"trigger name '{placement.Name}' is used twice - a script, a `disable:` and `tp` reach every one");
            }
        }
        bool Exists(string name) => entities.ContainsKey(name) || triggers.Contains(name);

        int checkedNames = 0;
        void CheckActions(IEnumerable<ConversationAction> actions, string where)
        {
            if (actions == null)
            {
                return;
            }
            foreach (ConversationAction action in actions)
            {
                CommandDescriptor descriptor = CommandRegistry.ForClass(action?.GetType().Name);
                foreach (CommandField field in descriptor?.Resource.Fields ?? System.Array.Empty<CommandField>())
                {
                    if (field.Parameter == null || descriptor.Parameter(field.Parameter).Type != ECommandParameter.Placement)
                    {
                        continue;
                    }
                    checkedNames++;
                    string target = action.Get(field.Property).AsString();
                    if (string.IsNullOrEmpty(target) || !Exists(target))
                    {
                        Error($"{where}: '{target}' is not a named placement in this world");
                    }
                }
            }
        }

        // By conversation file, the branches the world script names.
        var namedByScript = new Dictionary<string, HashSet<string>>();

        // The world script.
        WorldScriptData script = ctx.Data?.startContent?.scriptData;
        if (script != null)
        {
            string[] declared = EntityHookCommands.DeclaredVariables();
            const System.Reflection.BindingFlags Statics = System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.FlattenHierarchy;
            string type = script.GetType().Name;
            foreach (System.Reflection.FieldInfo field in script.GetType().GetFields(Statics))
            {
                if (!field.IsLiteral || field.GetRawConstantValue() is not string value)
                {
                    continue;
                }
                string where = $"{type}.{field.Name} = \"{value}\"";
                if (field.IsDefined(typeof(PlacementNameAttribute), false))
                {
                    checkedNames++;
                    if (!Exists(value))
                    {
                        Error($"{where}: no placement has this name");
                    }
                }
                else if (field.IsDefined(typeof(TriggerNameAttribute), false))
                {
                    checkedNames++;
                    if (!triggers.Contains(value))
                    {
                        Error($"{where}: no trigger box has this name");
                    }
                }
                else if (field.IsDefined(typeof(ScriptVariableNameAttribute), false))
                {
                    checkedNames++;
                    if (System.Array.IndexOf(declared, value) < 0)
                    {
                        Error($"{where}: no script_variables registry declares it");
                    }
                }
                else if (field.GetCustomAttributes(typeof(ConversationKeyAttribute), false) is ConversationKeyAttribute[] { Length: > 0 } keys)
                {
                    checkedNames++;
                    string speaker = keys[0].Speaker;
                    if (!entities.TryGetValue(speaker, out EntityPlacement placed)
                        || placed.Entry is not NpcSpawnEntry { npc.conversation: { } conversation })
                    {
                        Error($"{where}: its speaker '{speaker}' is not a placed NPC with a conversation");
                    }
                    else if (conversation.FindBranch(value) is not { } branch)
                    {
                        Error($"{where}: '{speaker}'s conversation has no branch by that key");
                    }
                    else
                    {
                        if (!namedByScript.TryGetValue(conversation.ResourcePath, out HashSet<string> names))
                        {
                            names = new HashSet<string>();
                            namedByScript[conversation.ResourcePath] = names;
                        }
                        names.Add(value);
                        if (keys[0].IsStandingLine && !branch.CanBeSaid(out string why))
                        {
                            Error($"{where}: that branch cannot be said as a standing line - {why}");
                        }
                    }
                }
            }
        }

        // The world's conversations.
        string world = ctx.Data?.World;
        if (world != null)
        {
            string root = WorldScope.RootOf(world) + "conversations/";
            foreach (string path in ResourceTypeIndex.In(typeof(ConversationData), new[] { root }))
            {
                if (ResourceLoader.Load(path) is not ConversationData conversation)
                {
                    continue;
                }
                foreach ((IEnumerable<ConversationAction> actions, string where) in ActionsOf(conversation))
                {
                    CheckActions(actions, where);
                }
            }
            CheckScriptedMarks(world, namedByScript, sb, Error);
        }

        // The behaviors a conversation sends its speaker into, for each species
        // that speaks it here.
        var spoken = new HashSet<(ConversationData, SpeciesData)>();
        void CheckBehaviors(SpawnEntryData entry)
        {
            if (entry is not NpcSpawnEntry { species: { } species, npc.conversation: { } conversation }
                || !spoken.Add((conversation, species)))
            {
                return;
            }
            foreach ((IEnumerable<ConversationAction> actions, string where) in ActionsOf(conversation))
            {
                foreach (ConversationAction action in actions ?? System.Array.Empty<ConversationAction>())
                {
                    if (action is not SetSpeakerBehaviorAction { behavior: var behavior })
                    {
                        continue;
                    }
                    checkedNames++;
                    if (behavior == null || !species.RunsBehavior(behavior))
                    {
                        Error($"{where}: '{behavior}' is not a behavior of its speaker's species, {species.ResourcePath.GetFile().GetBaseName()}");
                    }
                }
            }
        }
        foreach (EntityPlacement placement in ctx.Placements?.entities ?? System.Array.Empty<EntityPlacement>())
        {
            CheckBehaviors(placement?.Entry);
        }
        foreach (SubscenePlacement stamp in ctx.Placements?.placements ?? System.Array.Empty<SubscenePlacement>())
        {
            foreach (SubsceneEntityOverride o in stamp?.entityOverrides ?? System.Array.Empty<SubsceneEntityOverride>())
            {
                CheckBehaviors(o?.custom);
            }
        }

        // Trigger actions and placement hooks.
        foreach (EntityPlacement placement in ctx.Placements?.triggers ?? System.Array.Empty<EntityPlacement>())
        {
            if (placement?.Entry is TriggerSpawnEntry t)
            {
                string where = $"trigger {placement.Name ?? placement.anchorXZ.ToString()}";
                CheckActions(t.enterActions, where);
                CheckActions(t.exitActions, where);
            }
        }
        void CheckHooks(SpawnEntryData entry, string where)
        {
            foreach (EntityHook hook in entry?.hooks ?? new())
            {
                foreach (string token in ActionCommand.SplitCell(hook?.commands))
                {
                    ActionCommand command = ActionCommand.Parse(token, out _);
                    foreach (CommandArgument argument in command?.Arguments ?? System.Array.Empty<CommandArgument>())
                    {
                        if (argument.Parameter.Type != ECommandParameter.Placement || command.Descriptor.HookId == null)
                        {
                            continue;
                        }
                        checkedNames++;
                        if (!Exists(argument.Text))
                        {
                            Error($"hook {where}: '{argument.Text}' is not a named placement in this world");
                        }
                    }
                }
            }
        }
        foreach (EntityPlacement placement in ctx.Placements?.entities ?? System.Array.Empty<EntityPlacement>())
        {
            CheckHooks(placement?.Entry, placement?.Name ?? $"entity at {placement?.anchorXZ}");
        }
        foreach (SubscenePlacement stamp in ctx.Placements?.placements ?? System.Array.Empty<SubscenePlacement>())
        {
            foreach (SubsceneEntityOverride o in stamp?.entityOverrides ?? System.Array.Empty<SubsceneEntityOverride>())
            {
                CheckHooks(o?.custom, $"{stamp.path.GetFile()} at {stamp.anchorXZ}, entity {o?.entityId}");
            }
        }

        sb.AppendLine($"[worldmap_check] name references: {checkedNames} checked, {errors} broken"
            + (script == null ? " (no world script)" : ""));
        return errors;
    }

    // Every action cell of a conversation, and where it is.
    private static IEnumerable<(IEnumerable<ConversationAction> Actions, string Where)> ActionsOf(ConversationData conversation)
    {
        string file = conversation.ResourcePath.GetFile();
        foreach (ConversationEntry entry in conversation.entryBranches ?? new())
        {
            yield return (entry?.actions, file);
        }
        foreach (ConversationBranch branch in conversation.branches ?? new())
        {
            foreach (ConversationLine line in branch?.lines ?? new())
            {
                yield return (line?.startActions, $"{file} {branch.name}");
                yield return (line?.completeActions, $"{file} {branch.name}");
            }
        }
        foreach (ConversationResponseGroup group in conversation.responseGroups ?? new())
        {
            foreach (ConversationResponse response in group?.responses ?? new())
            {
                yield return (response?.startActions, $"{file} {group.name}");
                yield return (response?.completeActions, $"{file} {group.name}");
            }
        }
    }

    // The `scripted` marks in a world's dialogue against the branches its script
    // names. The mark is only in the authored file, so that is what is read. A
    // branch dialogue leads to as well needs no mark.
    private static void CheckScriptedMarks(string world, Dictionary<string, HashSet<string>> namedByScript,
        StringBuilder sb, System.Action<string> error)
    {
        string repoRoot = ProjectSettings.GlobalizePath("res://");
        string folder = DialoguePaths.Conversations(repoRoot, world);
        if (!System.IO.Directory.Exists(folder))
        {
            return;
        }
        string[] files = System.IO.Directory.GetFiles(folder, "*.tsv");
        System.Array.Sort(files, System.StringComparer.Ordinal);
        foreach (string file in files)
        {
            string name = System.IO.Path.GetFileName(file);
            var problems = new DialogueProblemList();
            DialogueDocument document = DialogueReader.Read(file, world, problems);
            DialogueCharacter character = document == null ? null : DialogueBuilder.Build(document, problems);
            if (problems.Errors > 0)
            {
                sb.AppendLine($"[worldmap_check] WARN {name} has errors, so its '{DialogueBuilder.ScriptedOption}' marks were not checked - build to see them");
                continue;
            }
            string compiled = ProjectSettings.LocalizePath(DialoguePaths.CompiledConversation(repoRoot, world, character.Name));
            namedByScript.TryGetValue(compiled, out HashSet<string> named);
            HashSet<string> reached = DialogueValidator.ReachedBranches(character);
            foreach (DialogueBranch branch in character.Branches)
            {
                bool isNamed = named != null && named.Contains(branch.Name);
                if (branch.Scripted && !isNamed)
                {
                    error($"{branch.Row.Where}: branch '{branch.Name}' is marked '{DialogueBuilder.ScriptedOption}', but no [ConversationKey] constant of this world's script names it");
                }
                else if (isNamed && !branch.Scripted && !reached.Contains(branch.Name))
                {
                    error($"{branch.Row.Where}: branch '{branch.Name}' is raised only by the world script - put '{DialogueBuilder.ScriptedOption}' in its options");
                }
            }
        }
    }

    // Waypoints exist only to be named; an unnamed one is a mark that does
    // nothing at all.
    private static void ReportWaypoints(WorldMapState ctx, StringBuilder sb)
    {
        var names = new List<string>();
        foreach (EntityPlacement placement in ctx.Placements?.entities ?? System.Array.Empty<EntityPlacement>())
        {
            if (placement?.Entry is not WaypointSpawnEntry)
            {
                continue;
            }
            if (placement.Name == null)
            {
                sb.AppendLine($"[worldmap_check] WARN unnamed waypoint at {placement.anchorXZ} — a waypoint is only its name");
                continue;
            }
            names.Add(placement.Name);
        }
        sb.AppendLine($"[worldmap_check] waypoints: {names.Count}{(names.Count > 0 ? " (" + string.Join(", ", names) + ")" : "")}");
    }

    private static string Describe(StringName variable, Godot.Collections.Array<ConversationAction> actions)
    {
        var parts = new List<string>();
        if (variable != null && !variable.IsEmpty)
        {
            parts.Add($"{variable}=true");
        }
        if (actions != null)
        {
            foreach (ConversationAction action in actions)
            {
                parts.Add(action == null ? "(empty)"
                    : !string.IsNullOrEmpty(action.ResourcePath) && !action.ResourcePath.Contains("::")
                        ? action.ResourcePath.GetFile().GetBaseName() : action.GetType().Name);
            }
        }
        return string.Join(", ", parts);
    }

    // The hand-placed entities, by entry, and how many of each carry their OWN
    // customized entry rather than the palette's shared one. A fork that failed
    // to save reads as shared again here, which is the failure worth catching:
    // the world still bakes, it just bakes the palette's defaults.
    private static void ReportEntities(WorldMapState ctx, StringBuilder sb)
    {
        EntityPlacement[] entities = ctx.Placements?.entities ?? System.Array.Empty<EntityPlacement>();
        var byEntry = new Dictionary<string, (int Total, int Owned)>();
        foreach (EntityPlacement placement in entities)
        {
            if (placement?.Entry == null)
            {
                continue;
            }
            bool owned = placement.IsCustomized;
            // Grouped by the palette ENTRY a placement came from, so the listing
            // counts "every npc" the way the palette's highlight picks them out
            // — a customized one included, since it is still one of them.
            string name = SpawnEntryData.PaletteName(placement.source);
            if (string.IsNullOrEmpty(name))
            {
                name = placement.Entry.GetType().Name;
            }
            byEntry.TryGetValue(name, out (int Total, int Owned) count);
            byEntry[name] = (count.Total + 1, count.Owned + (owned ? 1 : 0));
        }
        var spread = new StringBuilder();
        foreach (KeyValuePair<string, (int Total, int Owned)> pair in byEntry)
        {
            spread.Append(spread.Length == 0 ? "" : ", ")
                .Append($"{pair.Key}:{pair.Value.Total}");
            if (pair.Value.Owned > 0)
            {
                spread.Append($" ({pair.Value.Owned} customized)");
            }
        }
        sb.AppendLine($"[worldmap_check] entities: {entities.Length} placed — "
            + (spread.Length == 0 ? "none" : spread.ToString()));

        // A placement the bake would refuse (a signpost or book with nothing to
        // say, nothing buried, a rune its sequence lacks) is otherwise only an
        // error line in the bake's log and a hole in the world.
        foreach (EntityPlacement placement in entities)
        {
            string refusal = placement?.Entry?.Refusal();
            if (refusal != null)
            {
                sb.AppendLine($"[worldmap_check] ERROR: {SpawnEntryData.PaletteName(placement.source)} "
                    + $"at {placement.anchorXZ} will not be placed — {refusal}");
            }
        }

        ReportEntityLinks(sb, entities);
        ReportNames(sb, entities, ctx.Data.World);
        ReportScatterSets(sb, ctx);
        ReportPalettes(sb, ctx);
        ReportPaletteEditors(sb, ctx);
        ReportDuplicateEntries(sb, ctx);
        ReportPropsWithoutEntry(sb, ctx);

        // The fork the property panel makes must come back as the SAME entry
        // type. If Duplicate ever returns a bare Resource the panel silently
        // keeps editing the shared palette entry instead, and every signpost in
        // the world changes together — a failure with no error and no visible
        // tell until the bake.
        foreach (EntityPlacement placement in entities)
        {
            if (placement?.source == null || placement.IsCustomized)
            {
                continue;
            }
            if (placement.source.Duplicate(false) is not SpawnEntryData)
            {
                sb.AppendLine($"[worldmap_check] ERROR: {placement.source.GetType().Name} does not survive "
                    + "Duplicate — per-placement entity properties cannot be edited");
            }
            break;
        }
    }

    public static void RunAndQuit(SceneTree tree, string path)
    {
        WorldMapData data = ResourceLoader.Load<WorldMapData>(path.Trim());
        if (data == null)
        {
            GD.PrintErr($"[worldmap_check] could not load '{path}' as a WorldMapData. "
                + "Usage `worldmap_check res://path/to/world_map.tres`");
            tree.Quit();
            return;
        }

        WorldMapState ctx;
        try
        {
            ctx = new WorldMapState(data);
        }
        catch (System.Exception e)
        {
            GD.PrintErr($"[worldmap_check] could not open the document's layers: {e}");
            tree.Quit();
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"[worldmap_check] {StringExtensions.GetFile(data.ResourcePath)} — "
            + $"{data.sizeChunksX}x{data.sizeChunksZ} chunks ({data.ImageWidth}x{data.ImageHeight} m), "
            + $"seaLevel {data.seaLevel}");

        int w = data.ImageWidth;
        int h = data.ImageHeight;
        int standing = 0;
        int latent = 0;
        int erased = 0;
        int edges = 0;
        // Spawn eligibility, counted by WHY a column was refused rather than as
        // one total: the interesting number after any change to CanSpawnAt is
        // which clause moved.
        int spawnable = 0;
        int wet = 0;
        int grade = 0;
        int walled = 0;
        int edited = 0;
        // The voxel-edit layer, reported because a document that reads all-zero
        // here bakes with no tunnels and no built geometry and nothing else says
        // so until you are standing in it.
        int carved = 0;
        int added = 0;
        int addedAboveGround = 0;
        int addedBuilt = 0;
        // Passages: carved voxels by the level they carry (slot 0 = the
        // surface's) and by scatter set, then their floors — how many there
        // are, how many have a scatter painted, how many of those the spawn
        // gate accepts, and how many roll a spawn.
        var passageLevels = new int[WorldMapState.MaxPassageLevel + 2];
        var passageSets = new System.Collections.Generic.SortedDictionary<int, int>();
        int passageFloors = 0;
        int passageFloorsPainted = 0;
        int passageFloorsEligible = 0;
        int refusalKinds = System.Enum.GetValues<WorldMapState.EPassageRefusal>().Length;
        var passageRefused = new int[refusalKinds];
        var passageRefusedBelowSea = new int[refusalKinds];
        int passageSpawns = 0;
        // The two prop layers, counted as PAINTED columns against the props that
        // will actually stand. Placement is one per column, so the gap between
        // the two numbers is entirely what CanPlacePropAt refused — water, a
        // carve or a build over the surface, paving, a placement's footprint. A
        // wide gap is a painted region the bake will furnish only in patches,
        // which is a barrier with holes in it.
        int blockingPainted = 0;
        int blockingCovered = 0;
        int blockingStanding = 0;
        int blockingUncovered = 0;
        int blockingClearings = 0;
        int blockingNoFit = 0;
        int pavedSurface = 0;
        int pavedUnder = 0;
        int pavedStranded = 0;
        int pavedBuiltOver = 0;
        for (int px = 0; px < w; px++)
        {
            for (int pz = 0; pz < h; pz++)
            {
                if (ctx.Underwater(px, pz))
                {
                    standing++;
                }
                else if (ctx.HasWater(px, pz))
                {
                    latent++;
                }
                else
                {
                    erased++;
                }
                if (ctx.Underwater(px, pz))
                {
                    wet++;
                }
                else if (ctx.IsGradeAt(px, pz))
                {
                    grade++;
                }
                else if (ctx.InBlockingRegion(px, pz))
                {
                    walled++;
                }
                else if (ctx.SurfaceBelow(px, pz, int.MaxValue) != ctx.TerrainHeight(px, pz))
                {
                    edited++;
                }
                else if (ctx.CanSpawnAt(px, pz))
                {
                    spawnable++;
                }
                if (ctx.PaintedPropAt(px, pz) != null)
                {
                    blockingPainted++;
                    if (!ctx.PropCoversAt(px, pz) && ctx.CanPlacePropAt(px, pz))
                    {
                        // A clearing the fill deliberately left behind the
                        // barrier, or a hole in the barrier itself.
                        if (ctx.PropInteriorAt(px, pz))
                        {
                            blockingClearings++;
                        }
                        else if (ctx.PropNoFitAt(px, pz))
                        {
                            blockingNoFit++;
                        }
                        else
                        {
                            blockingUncovered++;
                        }
                    }
                }
                if (ctx.PropCoversAt(px, pz))
                {
                    blockingCovered++;
                }
                if (ctx.PropOriginAt(px, pz, out WorldMapState.PaintedProp _))
                {
                    blockingStanding++;
                }
                if (ctx.PavingAt(px, pz) != null)
                {
                    // A block-tool build stands on the floor it was laid on,
                    // and paving never replaces a built voxel.
                    if (ctx.SurfacePavedY(px, pz) < data.WorldMinY)
                    {
                        pavedBuiltOver++;
                    }
                    else
                    {
                        pavedSurface++;
                    }
                }

                int th = ctx.TerrainHeight(px, pz);
                for (int wy = data.WorldMinY; wy <= data.WorldMaxY; wy++)
                {
                    byte edit = ctx.VoxelEdit(px, pz, wy);
                    if (edit == WorldMapState.EditCarve)
                    {
                        carved++;
                        passageLevels[ctx.PassageLevelAt(px, pz, wy) + 1]++;
                        int slot = ctx.PassageScatterSlotAt(px, pz, wy);
                        if (slot >= 0)
                        {
                            passageSets[slot] = passageSets.GetValueOrDefault(slot) + 1;
                        }
                    }
                    else if (edit == WorldMapState.EditRepave)
                    {
                        // A repaved floor that is no longer a floor lays nothing:
                        // terrain repainted under it, or something built on it.
                        // Only a floor under something is repaved per voxel — a
                        // surface road is re-resolved every bake.
                        if (ctx.SolidAt(px, pz, wy) && !ctx.SolidAt(px, pz, wy + 1))
                        {
                            pavedUnder++;
                        }
                        else
                        {
                            pavedStranded++;
                        }
                    }
                    else if (edit == WorldMapState.EditAdd)
                    {
                        added++;
                        if (ctx.AddedBlockIndexAt(px, pz, wy) >= 0)
                        {
                            addedBuilt++;
                        }
                        if (wy > th)
                        {
                            addedAboveGround++;
                        }
                    }
                }
                for (int floor = ctx.PassageFloorBelow(px, pz, int.MaxValue);
                    floor >= data.WorldMinY;
                    floor = ctx.PassageFloorBelow(px, pz, floor))
                {
                    passageFloors++;
                    if (ctx.PassageScatterAt(px, pz, floor + 1, out _) != null)
                    {
                        passageFloorsPainted++;
                        var why = ctx.PassageSpawnRefusal(px, pz, floor, out _, out _);
                        if (why == WorldMapState.EPassageRefusal.None)
                        {
                            passageFloorsEligible++;
                        }
                        else
                        {
                            passageRefused[(int)why]++;                            if (floor < data.seaLevel)
                            {
                                passageRefusedBelowSea[(int)why]++;
                            }
                        }
                    }
                    if (ctx.PreviewPassageMobAt(px, pz, floor) >= 0)
                    {
                        passageSpawns++;
                    }
                }
                for (int d = 0; d < 4; d++)
                {
                    int nx = px + (d == 0 ? 1 : d == 1 ? -1 : 0);
                    int nz = pz + (d == 2 ? 1 : d == 3 ? -1 : 0);
                    if (nx >= 0 && nx < w && nz >= 0 && nz < h && ctx.SpillsOver(px, pz, nx, nz))
                    {
                        edges++;
                    }
                }
            }
        }
        // Latent is the resting state of a world nobody has erased water in, not
        // a warning: every dry column above the sea holds the prefill under it.
        sb.AppendLine($"[worldmap_check] water: {standing} columns standing, {latent} latent, "
            + $"{erased} erased (of {w * h})");

        // Anything left over was refused by the paving or placement clause.
        sb.AppendLine($"[worldmap_check] spawnable: {spawnable} columns "
            + $"(refused {wet} wet, {grade} grade, {walled} inside a blocking region, "
            + $"{edited} carved/built over, "
            + $"{w * h - spawnable - wet - grade - walled - edited} paved/built)");

        // The standing count is exactly what the bake will place, and the covered
        // count is exactly what it will block: both read the same fill, which is
        // the whole point of resolving placement on the model.
        //
        // UNCOVERED must be 0. It counts painted columns the fill could have
        // filled and did not AND that are not deep enough inside the region to
        // be a deliberate clearing — i.e. a hole in the barrier itself, the one
        // thing this whole model exists to rule out. Clearings are reported
        // beside it because they are the saving: entities not spent on ground
        // behind the barrier.
        sb.AppendLine($"[worldmap_check] props: {blockingPainted} columns painted, "
            + $"{blockingCovered} blocked by {blockingStanding} props, "
            + $"{blockingClearings} interior clearings, {blockingNoFit} too tight for the list, "
            + $"{blockingUncovered} uncovered (must be 0)");

        sb.AppendLine($"[worldmap_check] paving: {pavedSurface} columns on the surface, "
            + $"{pavedUnder} repaved floors under something, {pavedStranded} stranded repaves (no floor at their level), "
            + $"{pavedBuiltOver} under a block-tool build");

        sb.AppendLine($"[worldmap_check] voxel edits: {carved} carved, {added} added "
            + $"({addedAboveGround} of them above the height map, {addedBuilt} of a chosen block)");

        var levelSpread = new StringBuilder($"surface:{passageLevels[0]}");
        for (int i = 1; i < passageLevels.Length; i++)
        {
            if (passageLevels[i] > 0)
            {
                levelSpread.Append($", L{i - 1}:{passageLevels[i]}");
            }
        }
        var setSpread = new StringBuilder();
        foreach (var kvp in passageSets)
        {
            string label = kvp.Key < ctx.ScatterSets.Length ? ctx.ScatterSets[kvp.Key]?.Label : null;
            setSpread.Append(setSpread.Length == 0 ? "" : ", ")
                .Append($"{label ?? $"dead slot {kvp.Key}"}:{kvp.Value}");
        }
        sb.AppendLine($"[worldmap_check] passage levels (carved voxels): {levelSpread}");
        sb.AppendLine($"[worldmap_check] passage scatter (carved voxels): "
            + (setSpread.Length == 0 ? "none" : setSpread.ToString()));
        // Painted but ineligible is the number to watch: floors a scatter was
        // painted over that the gate refuses (flooded, a crawlway, paved, under
        // a stamp) — the passage's version of a patchy barrier.
        sb.AppendLine($"[worldmap_check] passage floors: {passageFloors}, {passageFloorsPainted} with a scatter, "
            + $"{passageFloorsEligible} of those spawnable, {passageSpawns} previewing a spawn");
        for (int i = 0; i < refusalKinds; i++)
        {
            if (passageRefused[i] > 0)
            {
                sb.AppendLine($"[worldmap_check]   refused {(WorldMapState.EPassageRefusal)i}: {passageRefused[i]} "
                    + $"({passageRefusedBelowSea[i]} below sea level)");
            }
        }

        // Edges the MAP inks, not cascades the world builds: a fall is measured
        // off the baked voxels (WaterfallFinder), which this check has none of.
        sb.AppendLine($"[worldmap_check] spill edges inked: {edges}");
        // Stamps are composited onto EVERY view now, fed by a per-rebuild
        // StampsIn() prefilter — so the invariant that matters is the one the
        // prefilter could break: a partial rebuild must reproduce a full one.
        // Compared here at the state level, chunk-sized rect by chunk-sized
        // rect, because that is the granularity the painter actually repaints
        // at and it needs no display buffer to check.
        WorldMapState.StampPlan allStamps = ctx.PlanStamps(new Rect2I(0, 0, w, h));
        int disagreements = CompareStampRebuilds(ctx, w, h, int.MaxValue, out int covered);
        sb.AppendLine($"[worldmap_check] stamps: {allStamps.Stamps.Length} placed, "
            + $"{covered} columns drawn, "
            + $"{disagreements} partial-vs-full disagreements (must be 0)");
        ReportSceneEntities(sb, ctx);

        // Again on a CUTAWAY, which is the same invariant through the extra
        // `baseYs` array — parallel to the candidate list, so a prefilter that
        // returned a different set would pair a stamp with another's seat. The
        // clip is put one metre over the first stamp's base so it genuinely
        // straddles some geometry rather than trivially hiding everything.
        if (allStamps.Stamps.Length > 0)
        {
            int clip = ctx.StampBaseY(allStamps.Stamps[0]) + 1;
            int cutDisagreements = CompareStampRebuilds(ctx, w, h, clip, out int cutCovered);
            sb.AppendLine($"[worldmap_check] stamps cut at Y={clip}: {cutCovered} columns drawn, "
                + $"{cutDisagreements} partial-vs-full disagreements (must be 0)");

            // The SLICE itself: a stamp's plan is the topmost solid voxel of the
            // scene AT OR BELOW the plane, so walking the plane down a building
            // must change what the plan draws. Reported as the plan's solid
            // columns and its own top at each metre of the first stamp — a
            // sequence that never moves means the cut is showing the roof
            // whatever the plane does, which is exactly what it used to do.
            // The TALLEST stamp, not the first: a one-storey slab slices
            // correctly and says nothing, while a building with rooms in it is
            // the case this exists for.
            int probeIndex = 0;
            for (int i = 1; i < allStamps.Stamps.Length; i++)
            {
                if (ctx.StampHeight(allStamps.Stamps[i]) > ctx.StampHeight(allStamps.Stamps[probeIndex]))
                {
                    probeIndex = i;
                }
            }
            SubscenePlacement probe = allStamps.Stamps[probeIndex];
            int baseY = ctx.StampBaseY(probe);
            var slice = new System.Text.StringBuilder();
            for (int y = ctx.StampHeight(probe) - 1; y >= 0; y--)
            {
                WorldMapState.StampPlan cut = ctx.PlanStamps(
                    new Rect2I(0, 0, w, h), baseY + y);
                // Columns with material right AT the plane against ones showing
                // something further down. A solid block answers "all at" at
                // every level; a building with rooms in it answers "walls at,
                // floor below", which is the case the slice exists for.
                int at = 0;
                int below = 0;
                foreach (int t in cut.Tops[probeIndex])
                {
                    if (t < 0) { continue; }
                    if (t == y) { at++; } else { below++; }
                }
                slice.Append($" y{y}:{at}at/{below}under");
            }
            sb.AppendLine($"[worldmap_check] stamp slice ({ctx.StampHeight(probe)}m tall, per level):{slice}");
        }

        // The painted difficulty layer, which mobs read through
        // SpawnContext.MobLevelOverride and forges through ForgeLevelOverride.
        // Reported as the rounded tiers those two actually receive: a world that
        // reads all-zero here bakes every forge at the mildest tier and every mob
        // at its species base, which is invisible until you are standing there.
        var tiers = new int[16];
        int maxTier = 0;
        for (int px = 0; px < w; px++)
        {
            for (int pz = 0; pz < h; pz++)
            {
                int level = Mathf.Clamp(Mathf.RoundToInt(ctx.MobLevelAt(px, pz)), 0, tiers.Length - 1);
                tiers[level]++;
                maxTier = Mathf.Max(maxTier, level);
            }
        }
        var spread = new StringBuilder();
        for (int i = 0; i <= maxTier; i++)
        {
            spread.Append(i == 0 ? "" : ", ").Append($"L{i}:{tiers[i]}");
        }
        sb.AppendLine($"[worldmap_check] danger: {spread} columns");

        ReportEntities(ctx, sb);
        ReportTriggers(ctx, sb);
        ReportBombWalls(ctx, sb);
        ReportHooks(ctx, sb);
        ReportWaypoints(ctx, sb);
        ReportReferences(ctx, sb);
        ReportDeadPaletteSlots(ctx, sb);

        ReportWater(ctx, sb);
        ReportCliffLedges(ctx, sb);

        sb.Append("[worldmap_check] done");
        GD.Print(sb.ToString());
        tree.Quit();
    }

    // Cliff-face ledges: a column 2 below a neighbour (a mantle down from the
    // top, diagonals included since the mantle probe reaches across a corner)
    // and 3 or more above another (a drop nothing mantles). Read off the
    // WEATHERED stand field, which is what the bake stamps, and attributed to
    // the painted elevation or to weathering by testing the raw field too. A
    // 2m rim on a cliff is invisible on the map's banding and found otherwise
    // only by walking the cliff top.
    private static void ReportCliffLedges(WorldMapState ctx, StringBuilder sb)
    {
        const int MANTLE_DROP = 2;
        const int CLIFF_DROP = 3;
        const int MAX_LISTED = 40;
        int w = ctx.Data.ImageWidth;
        int h = ctx.Data.ImageHeight;
        int Weathered(int x, int z) => Mathf.Max(ctx.TerrainHeight(x, z), ctx.WaterSurface(x, z));
        bool IsLedge(System.Func<int, int, int> height, int x, int z)
        {
            int c = height(x, z);
            bool reached = false;
            bool overCliff = false;
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    int nx = x + dx;
                    int nz = z + dz;
                    if ((dx == 0 && dz == 0) || nx < 0 || nz < 0 || nx >= w || nz >= h)
                    {
                        continue;
                    }
                    int n = height(nx, nz);
                    reached |= n - c == MANTLE_DROP;
                    overCliff |= (dx == 0 || dz == 0) && c - n >= CLIFF_DROP;
                }
            }
            return reached && overCliff;
        }

        int painted = 0;
        int weathered = 0;
        var listed = new List<string>();
        for (int x = 0; x < w; x++)
        {
            for (int z = 0; z < h; z++)
            {
                if (!IsLedge(Weathered, x, z))
                {
                    continue;
                }
                bool fromPaint = IsLedge(ctx.StandHeight, x, z);
                if (fromPaint) { painted++; } else { weathered++; }
                if (listed.Count < MAX_LISTED)
                {
                    Vector2I world = ctx.WorldXZ(new Vector2I(x, z));
                    listed.Add($"({world.X},{Weathered(x, z) + 1},{world.Y}){(fromPaint ? "" : "w")}");
                }
            }
        }
        sb.AppendLine($"[worldmap_check] cliff ledges: {painted + weathered} ({painted} painted, {weathered} from weathering, marked w)"
            + (listed.Count > 0 ? ": " + string.Join(" ", listed) : ""));
    }

    // Water, per voxel. OPEN water is what the bake fills (water in a voxel that
    // comes out empty); BURIED water is latent in ground and fills only once the
    // ground is carved away. Reported by type, because a document reading all
    // "zone's" here bakes every body as whatever its zone says and nothing else
    // tells you. FLOATING water — an open water voxel over open air — is almost
    // always a box painted shallower than the ground it was meant to reach, or
    // ground dug out from under a pool, and in game it hangs in the air.
    private static void ReportWater(WorldMapState ctx, StringBuilder sb)
    {
        WorldMapData data = ctx.Data;
        var openByType = new System.Collections.Generic.Dictionary<int, long>();
        long buried = 0;
        long floating = 0;
        int stackedColumns = 0;
        for (int px = 0; px < data.ImageWidth; px++)
        {
            for (int pz = 0; pz < data.ImageHeight; pz++)
            {
                if (ctx.WaterSurface(px, pz) < data.WorldMinY)
                {
                    continue;
                }
                int bodies = 0;
                bool inBody = false;
                for (int wy = data.WorldMinY; wy <= data.WorldMaxY; wy++)
                {
                    if (!ctx.WaterAt(px, pz, wy))
                    {
                        inBody = false;
                        continue;
                    }
                    if (ctx.SolidAt(px, pz, wy))
                    {
                        buried++;
                        inBody = false;
                        continue;
                    }
                    if (!inBody)
                    {
                        bodies++;
                        inBody = true;
                        if (wy > data.WorldMinY && !ctx.SolidAt(px, pz, wy - 1) && !ctx.WaterAt(px, pz, wy - 1))
                        {
                            floating++;
                        }
                    }
                    int type = ctx.WaterTypeIndexAt(px, pz, wy);
                    openByType[type] = openByType.GetValueOrDefault(type) + 1;
                }
                if (bodies > 1)
                {
                    stackedColumns++;
                }
            }
        }
        foreach (System.Collections.Generic.KeyValuePair<int, long> kv in openByType)
        {
            if (kv.Key < 0)
            {
                sb.AppendLine($"[worldmap_check] water, zone's: {kv.Value} open voxels");
                continue;
            }
            BlockData b = ctx.WaterTypes[kv.Key];
            bool ok = b != null && b.render == EBlockRender.Water;
            sb.AppendLine($"[worldmap_check] water type {kv.Key} {(b != null ? b.blockName.ToString() : "<empty palette slot>")}"
                + $"{(ok ? "" : "  <-- NOT A WATER BLOCK, bakes as the zone's")}: {kv.Value} open voxels");
        }
        sb.AppendLine($"[worldmap_check] water: {buried} buried voxels (latent until carved), "
            + $"{stackedColumns} columns with more than one body");
        if (floating > 0)
        {
            sb.AppendLine($"[worldmap_check] WARNING water: {floating} bodies floating over open air "
                + "(a box shallower than its ground, or ground dug out from under it)");
        }
    }

    // What each palette resolved to, and — for the INDEXED ones — the slot each
    // resource occupies.
    //
    // The slot is the point. A painted raster stores it, so this is the only
    // readout that can catch a ledger whose order has moved: a document whose
    // zone 4 stopped being the hub does not error, it just bakes a different
    // world. A DEAD slot (its file gone) is reported rather than skipped, since
    // the columns painted with it are still out there.
    // What each paintable scatter set actually spawns, at the rate it is authored
    // at — the same listing the painter's panel shows for the selected set, off
    // the same helper. It is the one place a density is legible as a NUMBER
    // rather than as square metres between spawns.
    // The entities the stamps' scenes place, and each stamp's own forks of them.
    // An override whose id the scene no longer has, or whose type no longer
    // matches what the scene places there, bakes as nothing at all — the
    // scene's own entry stands — so this is the one place either is visible.
    private static void ReportSceneEntities(System.Text.StringBuilder sb, WorldMapState ctx)
    {
        int entities = 0;
        int overrides = 0;
        int uncutShown = 0;
        int neverShown = 0;
        foreach (SubscenePlacement stamp in ctx.Placements.placements)
        {
            SubsceneState sub = ctx.SubsceneFor(stamp);
            if (sub == null)
            {
                continue;
            }
            entities += sub.Entities.Count;
            // The painter draws an entity only on the slice its floor is on. With
            // the plane at the entity's own floor it must draw, or no plane ever
            // shows it and it cannot be selected — which is what a wrong
            // SceneEntityFloor convention would do to every scene entity at once.
            foreach (SceneEntity entity in sub.Entities)
            {
                int floor = ctx.SceneEntityFloor(stamp, sub, entity);
                if (ctx.IsSceneEntityShown(stamp, sub, entity, int.MaxValue))
                {
                    uncutShown++;
                }
                if (!ctx.IsSceneEntityShown(stamp, sub, entity, floor))
                {
                    neverShown++;
                    sb.AppendLine($"[worldmap_check] WARNING: scene entity never drawn: {stamp.path.GetFile()} "
                        + $"at {stamp.anchorXZ}, entity {entity.Id} ({entity.Placement.Label()}) on floor Y={floor}");
                }
                // A scene may hold an entity bare (a book whose text each stamp
                // picks); a stamp that never picked it bakes without it.
                string refusal = entity.EntryFor(stamp)?.Refusal();
                if (refusal != null)
                {
                    sb.AppendLine($"[worldmap_check] ERROR: {stamp.path.GetFile()} at {stamp.anchorXZ}, entity "
                        + $"{entity.Id} ({entity.Placement.Label()}) will not be placed — {refusal}. Pick it on "
                        + "this stamp in the painter, or on the entity in the scene editor.");
                }
            }
            foreach (SubsceneEntityOverride o in stamp.entityOverrides ?? System.Array.Empty<SubsceneEntityOverride>())
            {
                if (o?.custom == null)
                {
                    continue;
                }
                overrides++;
                SceneEntity entity = sub.Entities.Find(e => e.Id == o.entityId);
                string where = $"{stamp.path.GetFile()} at {stamp.anchorXZ}, entity {o.entityId}";
                if (entity == null)
                {
                    sb.AppendLine($"[worldmap_check] ERROR: orphaned override: {where} — the scene has no such "
                        + "entity, so this stamp bakes without it. Restore the entity in the scene editor (undo its "
                        + "delete and save), or remove the override from placements.tres.");
                }
                else if (entity.HasMismatchedOverride(stamp))
                {
                    sb.AppendLine($"[worldmap_check] ERROR: mismatched override: {where} is a "
                        + $"{o.custom.GetType().Name} but the scene places {entity.Placement.Label()}, so it is ignored");
                }
                else
                {
                    sb.AppendLine($"[worldmap_check]   override {where}: {entity.Placement.Label()}");
                }
            }
        }
        sb.AppendLine($"[worldmap_check] scene entities: {entities} across the stamps, {overrides} overridden per stamp");
        sb.AppendLine($"[worldmap_check] scene entities by slice: {uncutShown} on the uncut map, "
            + $"{entities - uncutShown} under a roof or floor, {neverShown} drawn on no slice (must be 0)");
        int handShown = 0;
        int handAbsolute = 0;
        foreach (EntityPlacement placement in ctx.Placements.entities)
        {
            if (placement == null)
            {
                continue;
            }
            handAbsolute += placement.floorY == EntityPlacement.OnTheGround ? 0 : 1;
            handShown += ctx.IsEntityShown(placement, int.MaxValue) ? 1 : 0;
        }
        sb.AppendLine($"[worldmap_check] hand placements: {ctx.Placements.entities.Length}, "
            + $"{handAbsolute} on a recorded floor, {handShown} on the uncut map");
    }

    private static void ReportScatterSets(System.Text.StringBuilder sb, WorldMapState ctx)
    {
        foreach (SpawnScatterData set in ctx.ScatterSets)
        {
            if (set == null)
            {
                continue;
            }
            List<(string Name, string Rate)> listed =
                EntityInspector.ScatterRows(set);
            sb.AppendLine($"[worldmap_check] scatter set {set.Label}: {listed.Count} entries");
            foreach ((string name, string rate) in listed)
            {
                sb.AppendLine($"[worldmap_check]   {name,-28} {rate}");
            }
        }
    }

    private static void ReportPalettes(System.Text.StringBuilder sb, WorldMapState ctx)
    {
        foreach (AuthoringPaletteSource source in AuthoringPaletteSource.Table)
        {
            if (!source.Indexed)
            {
                sb.AppendLine($"[worldmap_check] palette {source.Id}: "
                    + $"{source.Discover().Length} found (free — no slots stored)");
                continue;
            }
            string[] slots = ctx.Palettes.For(source.Id).slots ?? System.Array.Empty<string>();
            var dead = new List<string>();
            for (int i = 0; i < slots.Length; i++)
            {
                if (source.IsDeadSlot(slots[i]))
                {
                    dead.Add($"{i}={slots[i].GetFile()}");
                }
            }
            sb.AppendLine($"[worldmap_check] palette {source.Id}: {slots.Length} slots"
                + (dead.Count > 0 ? $"  DEAD: {string.Join(", ", dead)}" : ""));
            for (int i = 0; i < slots.Length; i++)
            {
                string label = string.IsNullOrEmpty(slots[i]) ? "(retired)" : slots[i].GetFile().GetBaseName();
                sb.AppendLine($"[worldmap_check]   {i,3}  {label}");
            }
        }
    }

    // What the property panel actually lets an author set on a placement of each
    // palette entry — the answer to "can I give this NPC its own conversation?",
    // which otherwise takes opening the painter and clicking one.
    //
    // Uses the panel's OWN classifier rather than a second copy of the rules, so
    // a property that stops being editable is reported the day it stops. It
    // doubles as the check on ResourceTypeIndex: a picker row showing 0
    // candidates means the scan failed to see that type's files, which in the
    // panel looks exactly like "there are none authored".
    private static void ReportPaletteEditors(System.Text.StringBuilder sb, WorldMapState ctx)
    {
        // Per palette ENTRY, not per type: what a row may be set to is the
        // entry's own answer, so one line per class would report whichever entry
        // happened to come first and a broken variants list on any other would
        // be invisible.
        var seen = new HashSet<string>();
        foreach (SpawnEntryData entry in ctx.EntityPalette)
        {
            if (entry == null
                || !seen.Add($"{entry.GetType().Name}/{SpawnEntryData.PaletteName(entry)}"))
            {
                continue;
            }
            var editable = new List<string>();
            var picks = new List<string>();
            var locked = new List<string>();
            foreach (Godot.Collections.Dictionary property in
                EntityInspector.OrderedProperties(entry))
            {
                var name = new StringName(property["name"].AsString());
                EntityInspector.EPropertyEditor kind =
                    EntityInspector.EditorFor(entry, name,
                        (Variant.Type)(long)property["type"],
                        (PropertyHint)(long)property["hint"], ctx.Data.World,
                        out System.Type resourceType, out string[] names,
                        out Resource[] resources);
                if (kind == EntityInspector.EPropertyEditor.ResourcePick)
                {
                    // A row constrained to the entry's own set reports its own
                    // count and is marked, so the listing distinguishes "every
                    // conversation in the project" from "this entry's 13 goblins".
                    picks.Add(resources != null
                        ? $"{name}({resources.Length} offered)"
                        : $"{name}({ResourceTypeIndex.Candidates(resourceType, ctx.Data.World).Length})");
                }
                else if (kind == EntityInspector.EPropertyEditor.NamePick)
                {
                    picks.Add($"{name}({names.Length})");
                }
                else if (kind == EntityInspector.EPropertyEditor.List)
                {
                    // The element's own fields, classified the way the panel
                    // will build them, so a list whose item picker found no
                    // items reports that rather than just "list".
                    System.Type[] kinds = entry.RecordKinds(name, EntityInspector.Kinds(resourceType));
                    editable.Add(EntityInspector.ListPicksFiles(resourceType, ctx.Data.World)
                        ? $"{name}[pick {resourceType.Name}]"
                        : kinds.Length > 0
                            ? $"{name}[kinds: {DescribeKinds(kinds, ctx.Data.World)}]"
                            : $"{name}[{resourceType.Name}: {DescribeElement(resourceType, ctx.Data.World)}]");
                }
                else if (kind == EntityInspector.EPropertyEditor.Record)
                {
                    editable.Add($"{name}{{{resourceType.Name}: {DescribeElement(resourceType, ctx.Data.World)}}}");
                }
                else if (kind == EntityInspector.EPropertyEditor.ReadOnly)
                {
                    locked.Add(name.ToString());
                }
                else
                {
                    editable.Add(name.ToString());
                }
            }
            sb.AppendLine($"[worldmap_check] {SpawnEntryData.PaletteName(entry)} ({entry.GetType().Name}) panel — "
                + $"edit: {Join(editable)} | pick: {Join(picks)} | no editor yet: {Join(locked)}");
        }
    }

    private static string Join(List<string> items)
        => items.Count == 0 ? "none" : string.Join(", ", items);

    // A list of kinds: each kind the "+ add" menu offers, with its own fields.
    private static string DescribeKinds(System.Type[] kinds, string world)
    {
        var parts = new List<string>();
        foreach (System.Type kind in kinds)
        {
            parts.Add($"{EntityInspector.KindLabel(kind)}{{{DescribeElement(kind, world)}}}");
        }
        return string.Join("; ", parts);
    }

    // Nested records and lists are described inside their parent, in the same
    // {record} / [list] notation the top level uses. The depth guard mirrors the
    // panel's, for the same self-containing-type reason.
    private static string DescribeElement(System.Type element, string world, int depth = 1)
    {
        const int MaxDepth = 4;
        var fields = new List<string>();
        foreach (Godot.Collections.Dictionary property in EntityInspector.ElementProperties(element))
        {
            var name = new StringName(property["name"].AsString());
            EntityInspector.EPropertyEditor kind = EntityInspector.ElementEditorFor(
                element, name, (Variant.Type)(long)property["type"], (PropertyHint)(long)property["hint"],
                world, out System.Type resourceType);
            bool nests = depth < MaxDepth;
            fields.Add(kind switch
            {
                EntityInspector.EPropertyEditor.ResourcePick =>
                    $"{name}({ResourceTypeIndex.Candidates(resourceType, world).Length})",
                EntityInspector.EPropertyEditor.Record when nests =>
                    $"{name}{{{resourceType.Name}: {DescribeElement(resourceType, world, depth + 1)}}}",
                EntityInspector.EPropertyEditor.List when nests =>
                    EntityInspector.ListPicksFiles(resourceType, world)
                        ? $"{name}[pick {resourceType.Name}]"
                        : $"{name}[{resourceType.Name}: {DescribeElement(resourceType, world, depth + 1)}]",
                EntityInspector.EPropertyEditor.ReadOnly
                    or EntityInspector.EPropertyEditor.Record
                    or EntityInspector.EPropertyEditor.List => $"{name}(read-only)",
                _ => name.ToString(),
            });
        }
        return string.Join(" ", fields);
    }

    // Palette rows that are the same thing twice: two entry files of one type
    // whose every authored field matches. Each row is meant to be a distinct
    // thing to place, so a pair like this is a copy someone made and forgot —
    // and the two will drift the first time only one of them is edited.
    // minSpacing is left out: a placement never reads it.
    private static void ReportDuplicateEntries(System.Text.StringBuilder sb, WorldMapState ctx)
    {
        var byKey = new Dictionary<string, List<SpawnEntryData>>();
        foreach (SpawnEntryData entry in ctx.EntityPalette)
        {
            if (entry == null)
            {
                continue;
            }
            var key = new System.Text.StringBuilder(entry.GetType().Name);
            foreach (Godot.Collections.Dictionary property in entry.GetPropertyList())
            {
                var usage = (PropertyUsageFlags)(long)property["usage"];
                var name = new StringName(property["name"].AsString());
                if ((usage & PropertyUsageFlags.ScriptVariable) == 0 || !SpawnEntryData.IsHandPlacedProperty(name))
                {
                    continue;
                }
                key.Append('|').Append(name).Append('=').Append(Fingerprint(entry.Get(name)));
            }
            string k = key.ToString();
            if (!byKey.TryGetValue(k, out List<SpawnEntryData> group))
            {
                byKey[k] = group = new List<SpawnEntryData>();
            }
            group.Add(entry);
        }
        int found = 0;
        foreach (List<SpawnEntryData> group in byKey.Values)
        {
            if (group.Count < 2)
            {
                continue;
            }
            found++;
            sb.AppendLine($"[worldmap_check] WARN identical palette rows: "
                + string.Join(", ", group.ConvertAll(e => e.ResourcePath))
                + " — keep one");
        }
        if (found == 0)
        {
            sb.AppendLine("[worldmap_check] palette rows: no duplicates");
        }
    }

    // Every prop scene has a palette row. A prop is placeable because a
    // PropSpawnEntry names it, and nothing else would notice a new scene that
    // never got one — it would simply be missing from the list. A "prop scene"
    // is any scene under scenes/props/ whose root runs PropInstance or a subclass.
    private const string PROP_SCENE_DIR = "res://scenes/props/";

    private static void ReportPropsWithoutEntry(System.Text.StringBuilder sb, WorldMapState ctx)
    {
        var named = new HashSet<string>();
        foreach (SpawnEntryData entry in ctx.EntityPalette)
        {
            if (entry is PropSpawnEntry prop && prop.scene != null)
            {
                named.Add(prop.scene.ResourcePath);
            }
        }
        var missing = new List<string>();
        foreach (string path in PropScenes(PROP_SCENE_DIR))
        {
            if (!named.Contains(path))
            {
                missing.Add(path.GetFile().GetBaseName());
            }
        }
        sb.AppendLine(missing.Count == 0
            ? "[worldmap_check] prop scenes: every one has a palette entry"
            : $"[worldmap_check] WARN {missing.Count} prop scene(s) have no entry under "
                + $"spawn_entries/props/ and cannot be placed: {string.Join(", ", missing)}");
    }

    private static IEnumerable<string> PropScenes(string dir)
    {
        foreach (string sub in DirAccess.GetDirectoriesAt(dir))
        {
            foreach (string path in PropScenes(dir + sub + "/"))
            {
                yield return path;
            }
        }
        foreach (string file in DirAccess.GetFilesAt(dir))
        {
            if (file.EndsWith(".tscn") && RootIsProp(dir + file))
            {
                yield return dir + file;
            }
        }
    }

    // Read off the packed state rather than instancing the scene: the root is
    // node 0, and its "script" property names the class.
    private static bool RootIsProp(string path)
    {
        SceneState state = ResourceLoader.Load<PackedScene>(path)?.GetState();
        if (state == null || state.GetNodeCount() == 0)
        {
            return false;
        }
        for (int i = 0; i < state.GetNodePropertyCount(0); i++)
        {
            if (state.GetNodePropertyName(0, i) == "script"
                && state.GetNodePropertyValue(0, i).As<Script>() is Script script)
            {
                System.Type type = System.Type.GetType(script.GetGlobalName());
                return type != null && typeof(PropInstance).IsAssignableFrom(type);
            }
        }
        return false;
    }

    // A value as the duplicate comparison sees it: a file by its path, a list by
    // its elements, and anything else by its text. By value rather than by
    // reference, because two palette files naming the same scene hold two
    // references to one resource and must compare equal.
    private static string Fingerprint(Variant value)
    {
        switch (value.VariantType)
        {
            case Variant.Type.Object:
                var resource = value.As<Resource>();
                return resource == null ? "null"
                    : !string.IsNullOrEmpty(resource.ResourcePath) ? resource.ResourcePath
                    : $"<{resource.GetType().Name}>";
            case Variant.Type.Array:
                var parts = new List<string>();
                foreach (Variant item in value.AsGodotArray())
                {
                    parts.Add(Fingerprint(item));
                }
                return $"[{string.Join(",", parts)}]";
            default:
                return value.ToString();
        }
    }

    // Named placements — every point of interest a painted world has, and every
    // treasure a map can chart. A name is typed twice (on the placement and on
    // whatever refers to it), so this is the only place a mismatch shows before
    // someone stands in the world: the bake keeps the FIRST of two equal names,
    // and a map naming a treasure nobody buried charts nothing.
    //
    // Treasures are listed with the map scrolls that chart them, found by loading
    // every ScrollData — few, and only here. A map reached some
    // other way (a knowledge stone's TreasureMapTeachable) is not seen.
    private static void ReportNames(System.Text.StringBuilder sb, EntityPlacement[] entities, string world)
    {
        var byName = new SortedDictionary<string, List<EntityPlacement>>(System.StringComparer.Ordinal);
        int emptyLoot = 0;
        foreach (EntityPlacement placement in entities)
        {
            if (placement?.Entry is LootSpawnEntry loot && loot.item?.item == null)
            {
                emptyLoot++;
            }
            string name = placement?.Name;
            if (name == null)
            {
                continue;
            }
            if (!byName.TryGetValue(name, out List<EntityPlacement> named))
            {
                named = new List<EntityPlacement>();
                byName[name] = named;
            }
            named.Add(placement);
        }
        if (byName.Count > 0)
        {
            Dictionary<string, List<string>> maps = TreasureMapsByName(world);
            var listed = new List<string>();
            var treasures = new List<string>();
            foreach (KeyValuePair<string, List<EntityPlacement>> pair in byName)
            {
                EntityPlacement first = pair.Value[0];
                listed.Add($"{pair.Key} = {first.Label()}");
                if (first.Entry is BuriedSpotSpawnEntry)
                {
                    treasures.Add(maps.TryGetValue(pair.Key, out List<string> items)
                        ? $"{pair.Key} <- {string.Join(", ", items)}"
                        : $"{pair.Key} <- no map charts it");
                }
                if (pair.Value.Count > 1)
                {
                    sb.AppendLine($"[worldmap_check] ERROR: {pair.Value.Count} entities are named "
                        + $"'{pair.Key}' — only the first becomes a point of interest or a treasure");
                }
            }
            sb.AppendLine($"[worldmap_check] named: {Join(listed)}");
            if (treasures.Count > 0)
            {
                sb.AppendLine($"[worldmap_check] treasures: {Join(treasures)}");
            }
        }
        if (emptyLoot > 0)
        {
            sb.AppendLine($"[worldmap_check] ERROR: {emptyLoot} loot placement(s) have no item and "
                + "will NOT spawn — select each and pick its item");
        }
    }

    // Treasure name -> the map items this document's world may hand out that chart it.
    private static Dictionary<string, List<string>> TreasureMapsByName(string world)
    {
        var maps = new Dictionary<string, List<string>>();
        void Add(string treasure, string path)
        {
            if (string.IsNullOrEmpty(treasure))
            {
                return;
            }
            if (!maps.TryGetValue(treasure, out List<string> items))
            {
                items = new List<string>();
                maps[treasure] = items;
            }
            items.Add(path.GetFile().GetBaseName());
        }
        foreach (string path in ResourceTypeIndex.Candidates(typeof(ScrollData), world))
        {
            if (ResourceLoader.Load<ScrollData>(path)?.concept is TreasureMapTeachable map)
            {
                Add(map.treasureName, path);
            }
        }
        return maps;
    }

    // Lever-to-trapdoor wiring, which is authored as a word typed twice and so
    // fails exactly the way an untyped identifier always does: silently. A lever
    // whose tag matches nothing throws its handle and opens no floor, and nothing
    // at runtime says so — the lever simply finds no trapdoor to trigger.
    //
    // A tagged trapdoor with no lever is reported too: it still opens by hand, so
    // it is not broken, but the tag is dead and usually means the lever's spelling
    // drifted.
    private static void ReportEntityLinks(System.Text.StringBuilder sb, EntityPlacement[] entities)
    {
        var levers = new Dictionary<string, int>();
        var trapdoors = new Dictionary<string, int>();
        int untargetedLevers = 0;
        int plainTrapdoors = 0;
        foreach (EntityPlacement placement in entities)
        {
            switch (placement?.Entry)
            {
                case LeverSpawnEntry lever:
                    if (string.IsNullOrEmpty(lever.targetLinkTag))
                    {
                        untargetedLevers++;
                        break;
                    }
                    levers.TryGetValue(lever.targetLinkTag, out int n);
                    levers[lever.targetLinkTag] = n + 1;
                    break;
                case TrapdoorSpawnEntry trapdoor:
                    if (string.IsNullOrEmpty(trapdoor.linkTag))
                    {
                        plainTrapdoors++;
                        break;
                    }
                    trapdoors.TryGetValue(trapdoor.linkTag, out int m);
                    trapdoors[trapdoor.linkTag] = m + 1;
                    break;
            }
        }
        if (levers.Count == 0 && trapdoors.Count == 0
            && untargetedLevers == 0 && plainTrapdoors == 0)
        {
            return;
        }
        var wiring = new List<string>();
        var dangling = new List<string>();
        var tags = new SortedSet<string>(levers.Keys);
        tags.UnionWith(trapdoors.Keys);
        foreach (string tag in tags)
        {
            levers.TryGetValue(tag, out int leverCount);
            trapdoors.TryGetValue(tag, out int trapdoorCount);
            wiring.Add($"{tag}: {leverCount} lever -> {trapdoorCount} trapdoor");
            if (trapdoorCount == 0)
            {
                dangling.Add($"{leverCount} lever(s) target '{tag}' and NO trapdoor carries it");
            }
            else if (leverCount == 0)
            {
                dangling.Add($"{trapdoorCount} trapdoor(s) carry '{tag}' and no lever targets it");
            }
        }
        sb.AppendLine($"[worldmap_check] entity links: {Join(wiring)}"
            + (plainTrapdoors == 0 ? "" : $" | {plainTrapdoors} player-operated trapdoor(s)"));
        if (untargetedLevers > 0)
        {
            sb.AppendLine($"[worldmap_check] ERROR: {untargetedLevers} lever(s) have no target link "
                + "tag and will NOT spawn — edit each placement and type the trapdoor's tag");
        }
        foreach (string line in dangling)
        {
            sb.AppendLine($"[worldmap_check] WARNING: {line}");
        }
    }
}
