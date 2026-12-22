using Godot;
using System;
using System.Collections.Generic;
using System.Text;

// Dumps every authored SpawnListData as its RESOLVED rows — what each list
// places, at what rate, under what conditions — then quits. Driven by the
// `spawn_check` cvar off Main._Ready; no world, no menu, no renderer.
//
// The point is the DIFF. A spawn entry is authored data with no runtime error
// mode: mistype a density or drop a spawnCondition while re-shaping these files
// and nothing fails, the world just quietly stops placing something. So the
// dump prints every stored property of every entry rather than a chosen few —
// re-shaping the files is proved to have changed nothing when this output is
// byte-identical across it.
public static class SpawnCheck
{
    private const string ResourceRoot = "res://resources";

    public static void RunAndQuit(SceneTree tree)
    {
        var paths = new List<string>();
        var zonePaths = new List<string>();
        Collect(ResourceRoot, paths, zonePaths);
        paths.Sort(StringComparer.Ordinal);

        var sb = new StringBuilder();
        int lists = 0;
        int rows = 0;
        _failures = 0;
        _scatterLists = ScatterLists(paths, zonePaths);
        foreach (string path in paths)
        {
            if (GD.Load<Resource>(path) is not SpawnListData list)
            {
                continue;
            }
            lists++;
            sb.AppendLine($"== {path}");
            _inScatterList = _scatterLists.Contains(list);
            rows += DumpList(sb, list, "  ");
        }
        GD.Print(sb.ToString().TrimEnd());
        GD.Print($"[spawn_check] {lists} lists, {rows} rows, {_failures} FAIL");
        GD.Print("[spawn_check] done");
        tree.Quit();
    }

    private static int DumpList(StringBuilder sb, SpawnListData list, string indent)
    {
        Godot.Collections.Array<SpawnListRow> rows = list?.rows;
        if (rows == null)
        {
            return 0;
        }
        int count = rows.Count;
        int dumped = 0;
        for (int i = 0; i < count; i++)
        {
            dumped += DumpRow(sb, rows[i], indent, i);
        }
        return dumped;
    }

    // One line per row: the entry's type, everything the ENTRY stores, then
    // everything the ROW stores. Both halves on one line because together they
    // are the whole answer to "what does this list place here" — which is the
    // thing the diff has to hold constant.
    private static int DumpRow(StringBuilder sb, SpawnRow row, string indent, int index)
    {
        if (row?.entry == null)
        {
            sb.AppendLine($"{indent}{index,2}  <null>");
            return 1;
        }
        SpawnEntryData entry = row.entry;
        // A group's member array is skipped here because it is recursed below —
        // rendering it inline as well dumped every member twice, and the second
        // rendering is what made an otherwise clean diff unreadable.
        sb.AppendLine($"{indent}{index,2}  {entry.GetType().Name,-24} "
            + $"{Properties(entry, skip: SpawnGroupData.PropertyName.rows)} "
            + $"{Properties(row, skip: SpawnRow.PropertyName.entry)}".Trim());
        if (entry is CreatureSpawnEntry creature)
        {
            CheckInitialBehavior(sb, indent, creature, row.initialBehavior);
        }
        if (entry is MobSpawnEntry mob)
        {
            CheckInitialBehavior(sb, indent, mob, mob.initialBehavior);
        }
        if (_inScatterList && indent == "  ")
        {
            CheckRolled(sb, indent, entry);
        }
        int dumped = 1;
        if (entry is SpawnGroupData group && group.rows != null)
        {
            int count = group.rows.Count;
            for (int i = 0; i < count; i++)
            {
                dumped += DumpRow(sb, group.rows[i], indent + "    ", i);
            }
        }
        return dumped;
    }

    private static int _failures;
    // The lists whose rows the sim rolls at every rest (painter scatter sets and
    // generator zone lists), as opposed to a placement's or fixture's content.
    private static HashSet<SpawnListData> _scatterLists = new();
    private static bool _inScatterList;

    private static HashSet<SpawnListData> ScatterLists(List<string> listPaths, List<string> zonePaths)
    {
        var lists = new HashSet<SpawnListData>();
        foreach (string path in listPaths)
        {
            if (GD.Load<Resource>(path) is SpawnScatterData scatter)
            {
                lists.Add(scatter);
            }
        }
        foreach (string path in zonePaths)
        {
            if (GD.Load<Resource>(path) is ZoneGenData zone)
            {
                if (zone.surfaceEntities != null)
                {
                    lists.Add(zone.surfaceEntities);
                }
                if (zone.caveEntities != null)
                {
                    lists.Add(zone.caveEntities);
                }
            }
        }
        return lists;
    }

    // A scatter row is either rolled at every rest or baked; say which where it
    // is not obvious, and fail a setting a rolled row cannot honour.
    private static void CheckRolled(StringBuilder sb, string indent, SpawnEntryData entry)
    {
        if (SpawnSpotPass.IsRolledEntry(entry))
        {
            foreach (MobSpawnEntry mob in Mobs(entry))
            {
                if (!mob.respawnsOnRest)
                {
                    _failures++;
                    sb.AppendLine($"{indent}    FAIL respawnsOnRest is off on {StringExtensions.GetFile(mob.ResourcePath)}, "
                        + "but a scatter row is rolled afresh at every rest; place a one-off by hand");
                }
            }
        }
        else if (entry is SpawnGroupData group)
        {
            SpawnEntryData baked = SpawnSpotPass.BakedMemberOf(group);
            if (baked != null && Mobs(group).GetEnumerator().MoveNext())
            {
                string name = string.IsNullOrEmpty(baked.ResourcePath)
                    ? baked.GetType().Name
                    : StringExtensions.GetFile(baked.ResourcePath);
                sb.AppendLine($"{indent}    note: baked, not rolled: {name} cannot be rolled, so the group stays put");
            }
        }
    }

    private static IEnumerable<MobSpawnEntry> Mobs(SpawnEntryData entry)
    {
        if (entry is MobSpawnEntry mob)
        {
            yield return mob;
        }
        else if (entry is SpawnGroupData group && group.rows != null)
        {
            foreach (SpawnGroupRow row in group.rows)
            {
                foreach (MobSpawnEntry member in Mobs(row?.entry))
                {
                    yield return member;
                }
            }
        }
    }

    // An initialBehavior is a free-typed node name. The mob falls back to its
    // brain's idle at spawn, so a bad one is silent until the first behavior
    // completes, and then errors on every completion for the mob's lifetime.
    // Checked against the entry's species, and a node the
    // species' abilities prune counts as missing, as it does at runtime.
    private static void CheckInitialBehavior(StringBuilder sb, string indent, CreatureSpawnEntry entry, StringName behavior)
    {
        if (behavior is null || behavior.IsEmpty)
        {
            return;
        }
        var species = new List<SpeciesData>();
        if (entry.species != null)
        {
            species.Add(entry.species);
        }
        foreach (SpeciesData s in species)
        {
            if (s != null && !BrainRuns(s, behavior))
            {
                _failures++;
                sb.AppendLine($"{indent}    FAIL initialBehavior '{behavior}' is not a node {StringExtensions.GetFile(s.ResourcePath)}'s brain runs");
            }
        }
    }

    private static bool BrainRuns(SpeciesData species, StringName behavior)
    {
        Godot.Collections.Array<BehaviorNode> nodes = SpeciesData.BrainFor(species, species.mob)?.behaviors;
        if (nodes == null)
        {
            return false;
        }
        foreach (BehaviorNode node in nodes)
        {
            if (node != null && node.name == behavior)
            {
                return (node.requiredAbilities & ~species.abilities) == 0;
            }
        }
        return false;
    }

    // Every property Godot would STORE for this resource, in declaration order.
    // Storage usage is the right filter: it is exactly the set a .tres can
    // carry, so a property that vanishes from this dump is one that would
    // vanish from the file.
    private static string Properties(Resource res, StringName skip = null)
    {
        var sb = new StringBuilder();
        foreach (Godot.Collections.Dictionary prop in res.GetPropertyList())
        {
            var usage = (PropertyUsageFlags)(long)prop["usage"];
            if ((usage & PropertyUsageFlags.Storage) == 0)
            {
                continue;
            }
            var name = (string)prop["name"];
            if (name == "script" || name.StartsWith("metadata/") || name == skip)
            {
                continue;
            }
            Variant value = res.Get(name);
            string text = Format(value);
            if (text == null)
            {
                continue;
            }
            sb.Append($" {name}={text}");
        }
        return sb.ToString().TrimStart();
    }

    // Null for "not worth printing" (an unset or zero-ish value), so the dump
    // stays readable and a line only grows when an author actually set
    // something. Resources print as their FILE, which is what makes the row
    // stable when an embedded sub-resource is hoisted into a shared .tres —
    // the identity is the same either way.
    private static string Format(Variant value)
    {
        switch (value.VariantType)
        {
            case Variant.Type.Nil:
                return null;
            case Variant.Type.Bool:
                return value.AsBool() ? "true" : null;
            case Variant.Type.Int:
                long i = value.AsInt64();
                return i == 0 ? null : i.ToString();
            case Variant.Type.Float:
                float f = value.AsSingle();
                return Mathf.IsZeroApprox(f) ? null : f.ToString("0.####");
            case Variant.Type.String:
            case Variant.Type.StringName:
                string s = value.AsString();
                return string.IsNullOrEmpty(s) ? null : s;
            case Variant.Type.Object:
                var res = value.As<Resource>();
                if (res == null)
                {
                    return null;
                }
                // An embedded sub-resource has no file of its own; name it by
                // its type plus its own stored properties so hoisting it into a
                // file is still a visible, checkable change.
                string path = res.ResourcePath;
                if (string.IsNullOrEmpty(path) || path.Contains("::"))
                {
                    return $"<{res.GetType().Name}: {Properties(res)}>";
                }
                return StringExtensions.GetFile(path);
            case Variant.Type.Array:
            case Variant.Type.PackedStringArray:
                var array = value.AsGodotArray();
                if (array.Count == 0)
                {
                    return null;
                }
                var parts = new List<string>();
                foreach (Variant element in array)
                {
                    parts.Add(Format(element) ?? "<null>");
                }
                return $"[{string.Join(", ", parts)}]";
            default:
                string other = value.ToString();
                return string.IsNullOrEmpty(other) ? null : other;
        }
    }

    // Only files whose header names a SpawnListData are loaded — the header is
    // one line, where loading every .tres under resources/ is the 669-file
    // sweep resource_check pays for.
    private static void Collect(string dir, List<string> paths, List<string> zonePaths)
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
                Collect($"{dir}/{entry}", paths, zonePaths);
                continue;
            }
            string file = entry.EndsWith(".remap") ? entry.Substring(0, entry.Length - ".remap".Length) : entry;
            if (!file.EndsWith(".tres"))
            {
                continue;
            }
            string declared = DeclaredClass($"{dir}/{file}");
            _listClasses ??= SpawnListClassNames();
            if (declared != null && _listClasses.Contains(declared))
            {
                paths.Add($"{dir}/{file}");
            }
            else if (declared == nameof(ZoneGenData))
            {
                zonePaths.Add($"{dir}/{file}");
            }
        }
        da.ListDirEnd();
    }

    // Cheap pre-filter so the sweep opens ~800 files but LOADS only the spawn
    // lists among them: a .tres names its class on its first line.
    //
    // The set of names is read off the TYPE GRAPH rather than written here as a
    // literal. It was `Contains("script_class=\"SpawnListData\"")`, and the day
    // SpawnScatterData subclassed SpawnListData every scatter set silently left
    // the dump — 60 rows that stopped being checked with nothing to say so,
    // which is precisely the failure mode this whole file exists to catch.
    private static HashSet<string> _listClasses;

    private static string DeclaredClass(string path)
    {
        using FileAccess fa = FileAccess.Open(path, FileAccess.ModeFlags.Read);
        if (fa == null)
        {
            return null;
        }
        string header = fa.GetLine();
        int at = header.IndexOf("script_class=\"", StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }
        at += "script_class=\"".Length;
        int end = header.IndexOf('"', at);
        return end > at ? header.Substring(at, end - at) : null;
    }

    private static HashSet<string> SpawnListClassNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Type t in typeof(SpawnListData).Assembly.GetTypes())
        {
            if (typeof(SpawnListData).IsAssignableFrom(t))
            {
                names.Add(t.Name);
            }
        }
        return names;
    }
}
