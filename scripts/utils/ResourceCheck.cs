using Godot;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

// Static integrity check over the authored data, driven by the `resource_check`
// cvar off Main._Ready. The data-side twin of shader_check / block_check: needs
// no world, no menu and no renderer, and quits on its own.
//
// Three passes, each chasing a failure that is invisible from the others' side:
//
//   Tool closure — a Resource type reachable from a typed [Export] on a [Tool]
//   class must itself be [Tool], or the editor materializes it as a base
//   Godot.Resource, the typed setter throws, the field reads EMPTY in the
//   inspector, and the next editor save writes the file back without the
//   reference. That is silent data loss, and it is invisible at runtime (there
//   is no [Tool] gate outside the editor), so no amount of playing finds it.
//   This pass reads the C# type graph, so it reports the gap BEFORE any data is
//   lost rather than after.
//
//   Load sweep — every .tres actually loads, and the script the file names is
//   the script the loaded object ended up with. Catches a renamed or moved
//   class, a broken dependency, and a parse error.
//
//   Damage tags — every damaging template declares the damage TYPE it is made
//   of, so "physical" is never inferred from an empty mask. Rides on the load
//   sweep's loaded graph, since almost every DamageData is a [sub_resource]
//   inside a weapon / mob / status file rather than a .tres of its own.
//
//   Status effects — a Trait is Persistent, and a named effect whose stat rows
//   leave out something it does carries a description.
//
//   Day-clock curves — a Curve over TimeOfDay01 ([TimeOfDayCurve]) must read
//   the same at 0 and 1. The clock wraps from 1 straight to 0 at sunrise in
//   plain sight, so a mismatch is an audible / visible jump every dawn.
//
//   Meat — a MobData.meat never stacks, being one animal's worth.
//
//   Enemy HUD — a hostile mob's hudScale is at least MinEnemyHudScale, so a
//   small enemy's health bar still reads.
//
//   Tool uses — every ItemData.toolUses row names a kind; a None row makes the
//   item serve as nothing while reading as if it did.
//
//   Scene pairs — a `.hikescene` and its `.entities.tres` are one document
//   (SubsceneEntities.PathFor). A rename or copy that moves one without the
//   other is caught here: a scene missing its entities fails to load, and an
//   entities file with no scene is an orphan nothing reads. Each scene is also
//   read in full, so a wrong version or a broken entity file fails here rather
//   than at the next stamp.
//
//   Ammo — every AmmoData names a type, at most one per type is the standard
//   round a weapon falls back to (two would make the fallback depend on grid
//   order), and a thrown weapon stacks and never wears (each unit is spent
//   outright, and stacked units can't carry durability of their own).
public static class ResourceCheck
{
    private const string ResourceRoot = "res://resources";

    public static void RunAndQuit(SceneTree tree)
    {
        var problems = new List<string>();
        int toolTypes = CheckToolClosure(problems);
        int loaded = CheckLoads(problems);
        int scenes = CheckScenePairs(problems);

        GD.Print($"[resource_check] {toolTypes} [Tool] resource types, {loaded} .tres loaded, "
            + $"{_damageTemplates} damage templates typed, {scenes} scenes paired");
        if (problems.Count == 0)
        {
            GD.Print("[resource_check] ok");
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[resource_check] FAIL: {problems.Count} problems");
            foreach (string p in problems)
            {
                sb.AppendLine($"  {p}");
            }
            GD.PrintErr(sb.ToString().TrimEnd());
        }
        GD.Print("[resource_check] done");
        tree.Quit();
    }

    // --- pass 1: [Tool] closure ------------------------------------------

    private static int CheckToolClosure(List<string> problems)
    {
        Type[] types = typeof(ResourceCheck).Assembly.GetTypes();
        var toolTypes = new List<Type>();
        foreach (Type t in types)
        {
            if (IsResource(t) && IsTool(t))
            {
                toolTypes.Add(t);
            }
        }

        foreach (Type t in toolTypes)
        {
            // A subclass does not inherit [Tool] — Godot's generator reads the
            // attribute off the class itself — so a non-[Tool] subclass of a
            // [Tool] resource has the same problem wherever it is assigned.
            foreach (Type sub in types)
            {
                if (sub != t && t.IsAssignableFrom(sub) && IsResource(sub) && !IsTool(sub))
                {
                    problems.Add($"[Tool] {t.Name} has a non-[Tool] subclass {sub.Name}");
                }
            }

            foreach (MemberInfo member in ExportedMembers(t))
            {
                Type declared = MemberType(member);
                Type element = ElementType(declared);
                if (element == null || !IsResource(element))
                {
                    continue;
                }
                // Only C#-SCRIPTED resources are subject to the rule. A
                // built-in engine type (PackedScene, Texture2D, Curve,
                // AudioStream) has no script for [Tool] to gate, and the editor
                // always materializes it as its real type.
                if (element.Assembly != typeof(ResourceCheck).Assembly)
                {
                    continue;
                }
                // An [Export] typed as bare Godot.Resource has no cast to fail,
                // so it is not subject to the rule either.
                if (element == typeof(Resource) || IsTool(element))
                {
                    continue;
                }
                problems.Add($"[Tool] {t.Name}.{member.Name} is a {element.Name}, which is NOT [Tool] "
                    + "— reads empty in the inspector and is dropped on the next editor save");
            }
        }

        return toolTypes.Count;
    }

    private static bool IsResource(Type t)
    {
        return t != null && !t.IsAbstract && !t.IsGenericTypeDefinition && typeof(Resource).IsAssignableFrom(t);
    }

    // [Tool] is per-class, never inherited — check the class itself.
    private static bool IsTool(Type t) => t.GetCustomAttribute<ToolAttribute>(inherit: false) != null;

    private static IEnumerable<MemberInfo> ExportedMembers(Type t)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        foreach (FieldInfo f in t.GetFields(flags))
        {
            if (f.GetCustomAttribute<ExportAttribute>() != null)
            {
                yield return f;
            }
        }
        foreach (PropertyInfo p in t.GetProperties(flags))
        {
            if (p.GetCustomAttribute<ExportAttribute>() != null)
            {
                yield return p;
            }
        }
    }

    private static Type MemberType(MemberInfo m)
    {
        return m is FieldInfo f ? f.FieldType : ((PropertyInfo)m).PropertyType;
    }

    // The Resource type an [Export] ultimately holds: itself, its array element,
    // or the element of a Godot.Collections.Array<T>.
    private static Type ElementType(Type declared)
    {
        if (declared == null)
        {
            return null;
        }
        if (declared.IsArray)
        {
            return declared.GetElementType();
        }
        if (declared.IsGenericType && declared.GetGenericTypeDefinition() == typeof(Godot.Collections.Array<>))
        {
            return declared.GetGenericArguments()[0];
        }
        return declared;
    }

    // --- pass 2: load sweep ----------------------------------------------

    private static int CheckLoads(List<string> problems)
    {
        var paths = new List<string>();
        Collect(ResourceRoot, paths);
        paths.Sort();

        // Every wrapper stays referenced until the sweep is done: a GodotObject
        // finalized mid-sweep can trip the engine's `gchandle.is_released()`
        // FATAL, which kills the process depending only on GC timing.
        var keepAlive = new List<Resource>(paths.Count);
        var standardAmmo = new Dictionary<EAmmoType, string>();
        var runeOwners = new RuneOwners();
        int loaded = 0;
        foreach (string path in paths)
        {
            Resource res;
            try
            {
                res = GD.Load<Resource>(path);
            }
            catch (Exception e)
            {
                problems.Add($"{path}: load threw — {e.Message}");
                continue;
            }
            if (res == null)
            {
                problems.Add($"{path}: failed to load (missing dependency or parse error)");
                continue;
            }
            keepAlive.Add(res);
            loaded++;
            WalkForDamageTags(res, path, problems);
            CheckTimeOfDayCurves(res, path, problems);
            CheckMeatAndTools(res, path, problems);
            CheckAmmo(res, path, standardAmmo, problems);
            CollectRuneOwners(res, path, runeOwners);

            string declared = DeclaredScriptClass(path);
            if (string.IsNullOrEmpty(declared))
            {
                continue;
            }
            string actual = res.GetType().Name;
            if (actual != declared)
            {
                problems.Add($"{path}: declares script_class=\"{declared}\" but loaded as {actual} "
                    + "— the script did not attach (renamed, moved, or the UID points elsewhere)");
            }
        }

        CheckRunes(runeOwners, problems);
        GC.KeepAlive(keepAlive);
        return loaded;
    }

    // --- runes -----------------------------------------------------------

    private sealed class RuneOwners
    {
        public readonly List<(SimData data, string path)> sims = new();
        public readonly List<(SpeciesData data, string path)> species = new();
        public readonly List<(RuneBoneSpawnEntry data, string path)> bones = new();
    }

    private static void CollectRuneOwners(Resource res, string path, RuneOwners owners)
    {
        switch (res)
        {
            case SimData sim: owners.sims.Add((sim, path)); break;
            case SpeciesData species: owners.species.Add((species, path)); break;
            case RuneBoneSpawnEntry bone: owners.bones.Add((bone, path)); break;
        }
    }

    // A sequence is 3..5 registered runes (repeats allowed) and no two species
    // share one — an inscription matching both would be no secret at all. A rune
    // bone entry must bury a bone, and a species it names must have the rune.
    private static void CheckRunes(RuneOwners owners, List<string> problems)
    {
        var registered = new HashSet<RuneData>();
        foreach ((SimData sim, string path) in owners.sims)
        {
            var seen = new HashSet<RuneData>();
            foreach (RuneData rune in sim.runes)
            {
                if (rune == null)
                {
                    problems.Add($"{path}: runes has an empty entry");
                }
                else if (!seen.Add(rune))
                {
                    problems.Add($"{path}: runes lists {rune.ResourcePath} twice");
                }
            }
            registered.UnionWith(seen);
        }

        var sequences = new Dictionary<string, string>();
        foreach ((SpeciesData species, string path) in owners.species)
        {
            RuneData[] sequence = species.RunesFlat;
            if (sequence.Length == 0)
            {
                continue;
            }
            if (sequence.Length < SpeciesData.MinRuneSequence || sequence.Length > SpeciesData.MaxRuneSequence)
            {
                problems.Add($"{path}: rune sequence is {sequence.Length} long — must be "
                    + $"{SpeciesData.MinRuneSequence}..{SpeciesData.MaxRuneSequence}");
            }
            var key = new System.Text.StringBuilder();
            bool complete = true;
            foreach (RuneData rune in sequence)
            {
                if (rune == null)
                {
                    problems.Add($"{path}: rune sequence has an empty entry");
                    complete = false;
                    continue;
                }
                if (!registered.Contains(rune))
                {
                    problems.Add($"{path}: rune {rune.ResourcePath} is not registered on SimData.runes");
                }
                key.Append(rune.ResourcePath).Append('|');
            }
            if (!complete)
            {
                continue;
            }
            if (sequences.TryGetValue(key.ToString(), out string other))
            {
                problems.Add($"{path}: rune sequence is identical to {other}'s — each species' must be its own");
            }
            else
            {
                sequences[key.ToString()] = path;
            }
        }

        foreach ((RuneBoneSpawnEntry entry, string path) in owners.bones)
        {
            if (entry.bone == null)
            {
                problems.Add($"{path}: buries no bone item");
            }
            if (entry.boneSpecies != null
                && (entry.runeNumber < 1 || entry.runeNumber > entry.boneSpecies.RunesFlat.Length))
            {
                problems.Add($"{path}: rune {entry.runeNumber} is outside "
                    + $"{entry.boneSpecies.ResourcePath}'s sequence of {entry.boneSpecies.RunesFlat.Length}");
            }
        }
    }

    private static void CheckAmmo(Resource res, string path, Dictionary<EAmmoType, string> standardAmmo, List<string> problems)
    {
        if (res is AmmoData ammo)
        {
            if (ammo.ammoType == EAmmoType.None)
            {
                problems.Add($"{path}: an AmmoData names no ammoType — no weapon can fire it");
            }
            else if (ammo.isStandard && !standardAmmo.TryAdd(ammo.ammoType, path))
            {
                problems.Add($"{path}: a second standard {ammo.ammoType} round (also {standardAmmo[ammo.ammoType]})");
            }
        }
        if (res is WeaponData { thrown: true } thrown)
        {
            if (thrown.IsStackable && thrown.maxDurability > 0f)
            {
                problems.Add($"{path}: a stacking thrown weapon must not wear (maxDurability {thrown.maxDurability}) — each unit is spent outright, so its wear would be shared by the stack and lost on landing");
            }
            if (!thrown.IsStackable && thrown.maxDurability <= 0f)
            {
                problems.Add($"{path}: a non-stacking thrown weapon must wear (maxDurability {thrown.maxDurability}) — it comes back as itself, so nothing else ever uses it up");
            }
            if (thrown.NeedsAmmo)
            {
                problems.Add($"{path}: a thrown weapon fires itself, not {thrown.ammoType}");
            }
        }
    }

    // A species palette REPLACES the mob's base palette rather than layering on
    // it, so an entry naming no mesh silently leaves the body at its raw texture.
    private static void CheckPalette(MobPalette palette, string path, List<string> problems)
    {
        if (palette?.recolors == null)
        {
            return;
        }
        for (int i = 0; i < palette.recolors.Length; i++)
        {
            MobRecolorEntry entry = palette.recolors[i];
            if (entry == null || entry.meshNames == null || entry.meshNames.Length == 0)
            {
                problems.Add($"{path}: palette.recolors[{i}] names no meshes — it recolors nothing");
            }
        }
    }

    private static void CheckMeatAndTools(Resource res, string path, List<string> problems)
    {
        if (res is MobData mob && mob.meat != null && mob.meat.IsStackable)
        {
            problems.Add($"{path}: meat {mob.meat.ResourcePath} must not stack (maxStack {mob.meat.maxStack})");
        }
        CheckPalette((res as MobData)?.palette ?? (res as SpeciesData)?.palette, path, problems);
        CheckEnemyHudScale(res, path, problems);
        if (res is not ItemData item)
        {
            return;
        }
        if (item.toolUses != null)
        {
            int count = item.toolUses.Count;
            for (int i = 0; i < count; i++)
            {
                if (item.toolUses[i] == null || item.toolUses[i].kind == EToolKind.None)
                {
                    problems.Add($"{path}: toolUses[{i}] names no tool kind");
                }
            }
        }
    }

    // An enemy's health bar and callout must read at a glance whatever its body
    // size, so a hostile mob never shrinks them below this. Prey and friendlies
    // may go smaller.
    private const float MinEnemyHudScale = 0.8f;

    private static void CheckEnemyHudScale(Resource res, string path, List<string> problems)
    {
        MobData mob = res as MobData;
        ETeam team = mob?.team ?? ETeam.Hostile;
        if (res is SpeciesData species)
        {
            if (!species.overridesTeam || species.mob == null)
            {
                return;
            }
            mob = species.mob;
            team = species.team;
        }
        if (mob != null && team == ETeam.Hostile && mob.hudScale < MinEnemyHudScale)
        {
            problems.Add($"{path}: hostile mob hudScale {mob.hudScale} is below the enemy minimum {MinEnemyHudScale}");
        }
    }

    // --- pass 4: day-clock curves wrap ------------------------------------

    // How far apart a [TimeOfDayCurve]'s two ends may sample before the dawn
    // wrap counts as a jump.
    private const float TimeOfDayWrapTolerance = 0.001f;

    private static void CheckTimeOfDayCurves(Resource res, string path, List<string> problems)
    {
        for (Type t = res.GetType(); t != null && t != typeof(Resource); t = t.BaseType)
        {
            CheckTimeOfDayCurves(res, t, path, problems);
        }
    }

    private static void CheckTimeOfDayCurves(Resource res, Type declaring, string path, List<string> problems)
    {
        foreach (MemberInfo m in ExportedMembers(declaring))
        {
            if (m.GetCustomAttribute<TimeOfDayCurveAttribute>() == null)
            {
                continue;
            }
            object value = m is FieldInfo f ? f.GetValue(res) : ((PropertyInfo)m).GetValue(res);
            if (value is not Curve curve || curve.PointCount == 0)
            {
                continue;
            }
            float atStart = curve.Sample(0f);
            float atEnd = curve.Sample(1f);
            if (Mathf.Abs(atStart - atEnd) > TimeOfDayWrapTolerance)
            {
                problems.Add($"{path}: {m.Name} reads {atStart:0.###} at 0 but {atEnd:0.###} at 1 — "
                    + "the day clock wraps 1 → 0 at sunrise, so this jumps every dawn");
            }
        }
    }

    // --- pass 3: damage-type tags ----------------------------------------

    // Every damaging template must declare what it is MADE of. `Damage` marks a
    // template as damaging; the type bits (Physical / Fire / Electrical /
    // Poison / Magical) say which kind, and receivers key resistance and
    // vulnerability off them — Destructible.destroyedBy is authored against
    // exactly that set.
    //
    // Without this the failure is silent both ways: a physical template that
    // forgets Physical lands as a typeless hit no modifier entry can scale and
    // no destructible accepts, and nothing distinguishes it from a template
    // that genuinely has no type. Walking the loaded graph (rather than just
    // the file roots) is the whole point — almost every DamageData is a
    // [sub_resource] inside a weapon, mob or status file, not a .tres of its own.
    private static int _damageTemplates;
    private static readonly HashSet<ulong> _damageVisited = new();

    private static void WalkForDamageTags(Resource res, string path, List<string> problems)
    {
        if (res == null || !_damageVisited.Add(res.GetInstanceId()))
        {
            return;
        }

        EHitTag tags = EHitTag.None;
        string kind = null;
        switch (res)
        {
            case DamageData d: tags = d.tags; kind = nameof(DamageData); break;
            case ContinuousDamageData c: tags = c.tags; kind = nameof(ContinuousDamageData); break;
            case StatusEffectData s:
                // A status effect's tags are its buildup family and nothing
                // else — a damage tag here would resist nothing (a landed DoT is
                // never resisted) and read as though it did.
                EHitTag stray = s.tags & ~HitTags.StatusFamilies;
                if (stray != EHitTag.None)
                {
                    problems.Add($"{path}: a StatusEffectData carries non-family tags ({stray}) — "
                        + "its tags are the buildup family only (Dizzy / Fire / Poison / Electrical / Sunlight / Bleeding)");
                }
                if ((s.category & EEffectCategory.Trait) != 0 && s.durationType != EDurationType.Persistent)
                {
                    problems.Add($"{path}: '{s.displayName}' is Trait-category but {s.durationType} — "
                        + "a trait never ends, so make it Persistent, or drop the Trait category");
                }
                if ((s.category & EEffectCategory.Trait) != 0 && s.endsAtDawn)
                {
                    problems.Add($"{path}: '{s.displayName}' is Trait-category but ends at dawn — "
                        + "a trait never ends, so clear endsAtDawn, or drop the Trait category");
                }
                // Timed at 0 seconds means "nothing times it out", which is only
                // honest when a buildup meter arms and releases it (Wet). An
                // instantaneous effect keeps no state, so it has no lifetime at all.
                if (s.durationType == EDurationType.Timed && s.duration <= 0f && !s.instantaneous
                    && s.buildupBehavior != EBuildupBehavior.ContinuousArm)
                {
                    problems.Add($"{path}: '{s.displayName}' is Timed with no duration — "
                        + "an effect nothing times out is Persistent (Timed 0 is for a ContinuousArm meter's effect)");
                }
                if (!string.IsNullOrEmpty(s.displayName?.ToString()) && string.IsNullOrEmpty(s.description)
                    && StatList.NeedsDescription(s))
                {
                    problems.Add($"{path}: '{s.displayName}' does something its stat rows don't show "
                        + "(StatList.NeedsDescription) and has no description to say so");
                }
                break;
        }
        if (kind != null && (tags & EHitTag.Damage) != 0)
        {
            _damageTemplates++;
            if ((tags & HitTags.DamageTypes) == 0)
            {
                problems.Add($"{path}: a {kind} sets Damage but no damage TYPE "
                    + "(Physical / Fire / Electrical / Poison / Magical) — such a hit is "
                    + "unresistable and breaks no destructible; add the type it is made of");
            }
        }

        // Inherited exports count too, so climb the chain — ExportedMembers is
        // DeclaredOnly.
        for (Type t = res.GetType(); t != null && typeof(Resource).IsAssignableFrom(t); t = t.BaseType)
        {
            foreach (MemberInfo m in ExportedMembers(t))
            {
                object value;
                try
                {
                    value = m is FieldInfo f ? f.GetValue(res) : ((PropertyInfo)m).GetValue(res);
                }
                catch (Exception)
                {
                    // A getter that throws is the [Tool]-closure pass's problem,
                    // not ours — don't let it abort the sweep.
                    continue;
                }
                VisitDamageTagValue(value, path, problems);
            }
        }
    }

    private static void VisitDamageTagValue(object value, string path, List<string> problems)
    {
        switch (value)
        {
            case null:
                return;
            case Resource r:
                WalkForDamageTags(r, path, problems);
                return;
            case Variant v:
                WalkForDamageTags(v.Obj as Resource, path, problems);
                return;
            case string:
                return;
            case System.Array a when a.GetType().GetElementType()?.IsPrimitive == true:
                // PackedFloat32Array / byte buffers — nothing resource-shaped inside.
                return;
            case System.Collections.IEnumerable seq when !IsKeyValuePair(value.GetType()):
                foreach (object item in seq)
                {
                    VisitDamageTagValue(item, path, problems);
                }
                return;
        }

        // A Godot Dictionary enumerates as KeyValuePair, and that is where most
        // damage templates actually live — WeaponData.damageProfiles is keyed by
        // the ItemEvent's damageProfileKey rather than held inline. Missing this
        // case reached only 6 of the ~30 templates in the project.
        Type t = value.GetType();
        if (IsKeyValuePair(t))
        {
            VisitDamageTagValue(t.GetProperty("Value")?.GetValue(value), path, problems);
        }
    }

    private static bool IsKeyValuePair(Type t)
    {
        return t.IsGenericType && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>);
    }

    // The script_class recorded in the .tres header, or null when the file is a
    // built-in resource type (Gradient, Curve, …) that names no script.
    private static string DeclaredScriptClass(string path)
    {
        using FileAccess fa = FileAccess.Open(path, FileAccess.ModeFlags.Read);
        if (fa == null)
        {
            return null;
        }
        string header = fa.GetLine();
        const string Key = "script_class=\"";
        int start = header.IndexOf(Key, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }
        start += Key.Length;
        int end = header.IndexOf('"', start);
        return end < 0 ? null : header.Substring(start, end - start);
    }

    // --- scene pairs ----------------------------------------------------

    private static int CheckScenePairs(List<string> problems)
    {
        var scenes = new List<string>();
        var entityFiles = new List<string>();
        Collect(ResourceRoot, scenes, "." + WorldEditor.SCENE_FILE_EXTENSION);
        Collect(ResourceRoot, entityFiles, SubsceneEntities.FILE_SUFFIX);
        var claimed = new HashSet<string>();
        foreach (string scene in scenes)
        {
            string entities = SubsceneEntities.PathFor(scene);
            claimed.Add(entities);
            if (!entityFiles.Contains(entities))
            {
                problems.Add($"{scene}: its entities file '{entities.GetFile()}' is missing — "
                    + "the two are one scene and must be moved, renamed and copied together");
                continue;
            }
            try
            {
                SubsceneFile.Read(scene);
            }
            catch (Exception e)
            {
                problems.Add($"{scene}: does not read ({e.Message})");
            }
        }
        foreach (string entities in entityFiles)
        {
            if (!claimed.Contains(entities))
            {
                problems.Add($"{entities}: no scene beside it — expected "
                    + $"'{entities[..^SubsceneEntities.FILE_SUFFIX.Length].GetFile()}.{WorldEditor.SCENE_FILE_EXTENSION}'");
            }
        }
        return scenes.Count;
    }

    private static void Collect(string dir, List<string> paths)
    {
        Collect(dir, paths, ".tres");
    }

    internal static void Collect(string dir, List<string> paths, string suffix)
    {
        using DirAccess da = DirAccess.Open(dir);
        if (da == null)
        {
            return;
        }
        da.ListDirBegin();
        for (string entry = da.GetNext(); entry != ""; entry = da.GetNext())
        {
            if (entry.StartsWith("."))
            {
                continue;
            }
            if (da.CurrentIsDir())
            {
                Collect($"{dir}/{entry}", paths, suffix);
                continue;
            }
            string file = entry.EndsWith(".remap") ? entry.Substring(0, entry.Length - ".remap".Length) : entry;
            if (file.EndsWith(suffix))
            {
                paths.Add($"{dir}/{file}");
            }
        }
        da.ListDirEnd();
    }
}

// Marks an [Export] Curve whose X axis is the day clock (TimeOfDay01). The
// clock wraps from 1 to 0 at every sunrise, so resource_check requires the
// curve to read the same at both ends.
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class TimeOfDayCurveAttribute : Attribute
{
}
