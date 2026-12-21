using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

// Headless validator for the scripting-variable bank. Checks that every
// authored reference (ScriptVarCondition / ScriptVarTransition /
// SetScriptVarAction, and the Bool flags QuestData.completedVariable /
// SpawnEntryData.disabledVariable / SimData.foundFirstMapVariable) names a variable that actually exists in
// resources/data/worlds/shared/script_variables/, that ordering comparisons are only used
// on Int variables, and that every declared variable is registered in a
// ScriptVariableRegistry (so it gets seeded at runtime). Compiled conversations
// are left to DialogueValidator, which checks the rows they came from. Emits findings in
// the MSBuild "file(line): warning CODE: text" format so the build surfaces
// them; returns non-zero when any are found (the build target runs it
// non-blocking via ContinueOnError).
//
// Mirrors tools/validate_uids: run `dotnet run --project tools/validate_script_vars`.
class Program
{
    const string VarDeclRoot = "resources/data/worlds/shared/script_variables";
    static readonly string[] RefScanRoots = { "resources", "scenes" };
    static readonly string[] SceneExtensions = { ".tres", ".tscn" };

    // Reference script file names whose blocks carry a `variable` field.
    static readonly string[] RefScriptFiles =
    {
        "ScriptVarCondition.cs",
        "ScriptVarTransition.cs",
        "SetScriptVarAction.cs",
    };

    // Fields naming a Bool flag by name, on any script — the names are distinctive
    // enough not to need a per-script table (QuestData has several subclasses).
    // Blank is legitimate on both: no record / always enabled.
    static readonly Regex FlagFieldRegex = new(@"^\s*(?<field>completedVariable|disabledVariable|foundFirstMapVariable)\s*=\s*&?""(?<id>[^""]*)""", RegexOptions.Compiled);

    const int TypeBool = 0;

    // EScriptVarCompareOp ordinals that only make sense on an Int variable:
    // GreaterThan(4), GreaterOrEqual(5), LessThan(6), LessOrEqual(7).
    static readonly HashSet<int> OrderingOps = new() { 4, 5, 6, 7 };

    static readonly Regex ExtResourceRegex = new(@"\[ext_resource\b(?<attrs>[^\]]*)\]", RegexOptions.Compiled);
    static readonly Regex AttrRegex = new(@"(?<key>\w+)\s*=\s*""(?<val>[^""]*)""", RegexOptions.Compiled);
    static readonly Regex IdRegex = new(@"^\s*id\s*=\s*&?""(?<id>[^""]*)""", RegexOptions.Compiled);
    static readonly Regex TypeRegex = new(@"^\s*type\s*=\s*(?<n>\d+)", RegexOptions.Compiled);
    static readonly Regex VariableRegex = new(@"^\s*variable\s*=\s*&?""(?<id>[^""]*)""", RegexOptions.Compiled);
    static readonly Regex OpRegex = new(@"^\s*op\s*=\s*(?<n>\d+)", RegexOptions.Compiled);
    static readonly Regex ScriptRefRegex = new(@"^\s*script\s*=\s*ExtResource\(\s*""(?<id>[^""]*)""\s*\)", RegexOptions.Compiled);

    sealed class VarDecl
    {
        public int Type;
        public string File = "";
        public bool Registered;
    }

    static int Main(string[] args)
    {
        string repoRoot = ResolveRepoRoot(args);
        var issues = new List<string>();

        Dictionary<string, VarDecl> declared = ScanDeclarations(repoRoot, issues);
        MarkRegistered(repoRoot, declared);
        ScanReferences(repoRoot, declared, issues);

        // Declared but never registered → won't be seeded into the bank.
        foreach (KeyValuePair<string, VarDecl> kv in declared)
        {
            if (!kv.Value.Registered)
            {
                issues.Add($"{kv.Value.File}(1): warning SCRIPTVAR3: variable '{kv.Key}' is declared but not listed in any ScriptVariableRegistry — it won't be seeded at runtime.");
            }
        }

        if (issues.Count == 0)
        {
            Console.WriteLine($"validate_script_vars: OK ({declared.Count} variable(s) declared, references consistent).");
            return 0;
        }
        foreach (string issue in issues)
        {
            Console.WriteLine(issue);
        }
        return 1;
    }

    // Every ScriptVariableData in the declaration root, whether it is a .tres
    // of its own (the authored ones) or a sub-resource embedded in a registry
    // (npc_variables.tres, which the conversation importer generates from the
    // `npcvar:` cells in the dialogue files). Block-based for that reason: the file
    // header no longer tells you what is inside.
    static Dictionary<string, VarDecl> ScanDeclarations(string repoRoot, List<string> issues)
    {
        var declared = new Dictionary<string, VarDecl>(StringComparer.Ordinal);
        string root = Path.Combine(repoRoot, VarDeclRoot);
        if (!Directory.Exists(root))
        {
            return declared;
        }
        foreach (string file in Directory.EnumerateFiles(root, "*.tres", SearchOption.AllDirectories))
        {
            string[] lines = File.ReadAllLines(file);
            string rel = Relative(repoRoot, file);
            // A declaration embedded in a registry is seeded by construction —
            // nothing has to list it separately.
            bool embeddedInRegistry = lines.Length > 0 && lines[0].Contains("script_class=\"ScriptVariableRegistry\"");

            var declScriptIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                Match m = ExtResourceRegex.Match(line);
                if (!m.Success)
                {
                    continue;
                }
                string? extId = null;
                string? extPath = null;
                foreach (Match a in AttrRegex.Matches(m.Groups["attrs"].Value))
                {
                    if (a.Groups["key"].Value == "id") { extId = a.Groups["val"].Value; }
                    else if (a.Groups["key"].Value == "path") { extPath = a.Groups["val"].Value; }
                }
                if (extId != null && extPath != null && extPath.EndsWith("ScriptVariableData.cs", StringComparison.Ordinal))
                {
                    declScriptIds.Add(extId);
                }
            }
            if (declScriptIds.Count == 0)
            {
                continue;
            }

            string? blockScriptId = null;
            string? blockId = null;
            int blockType = TypeBool;

            void Flush()
            {
                if (blockScriptId != null && declScriptIds.Contains(blockScriptId))
                {
                    if (string.IsNullOrEmpty(blockId))
                    {
                        issues.Add($"{rel}(1): warning SCRIPTVAR4: ScriptVariableData has an empty Id.");
                    }
                    else if (declared.TryGetValue(blockId, out VarDecl? existing))
                    {
                        issues.Add($"{rel}(1): warning SCRIPTVAR5: duplicate variable Id '{blockId}' (also in {existing.File}).");
                    }
                    else
                    {
                        declared[blockId] = new VarDecl { Type = blockType, File = rel, Registered = embeddedInRegistry };
                    }
                }
                blockScriptId = null;
                blockId = null;
                blockType = TypeBool;
            }

            foreach (string line in lines)
            {
                if (line.StartsWith("["))
                {
                    Flush();
                    continue;
                }
                Match sm = ScriptRefRegex.Match(line);
                if (sm.Success) { blockScriptId = sm.Groups["id"].Value; }
                Match im = IdRegex.Match(line);
                if (im.Success) { blockId = im.Groups["id"].Value; }
                Match tm = TypeRegex.Match(line);
                if (tm.Success) { blockType = int.Parse(tm.Groups["n"].Value); }
            }
            Flush();
        }
        return declared;
    }

    // Flags each declared variable referenced by some ScriptVariableRegistry
    // .tres (matched by the variable's source path appearing as an ext_resource).
    static void MarkRegistered(string repoRoot, Dictionary<string, VarDecl> declared)
    {
        var fileToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, VarDecl> kv in declared)
        {
            fileToId[kv.Value.File.Replace('\\', '/')] = kv.Key;
        }
        foreach (string root in EnumerateRoots(repoRoot, RefScanRoots))
        {
            foreach (string file in Directory.EnumerateFiles(root, "*.tres", SearchOption.AllDirectories))
            {
                if (IsExcluded(file))
                {
                    continue;
                }
                string text = File.ReadAllText(file);
                if (!text.Contains("script_class=\"ScriptVariableRegistry\""))
                {
                    continue;
                }
                foreach (Match m in ExtResourceRegex.Matches(text))
                {
                    string? path = null;
                    foreach (Match a in AttrRegex.Matches(m.Groups["attrs"].Value))
                    {
                        if (a.Groups["key"].Value == "path")
                        {
                            path = a.Groups["val"].Value;
                        }
                    }
                    if (path == null || !path.StartsWith("res://"))
                    {
                        continue;
                    }
                    string targetRel = path.Substring("res://".Length);
                    if (fileToId.TryGetValue(targetRel, out string? id))
                    {
                        declared[id].Registered = true;
                    }
                }
            }
        }
    }

    static void ScanReferences(string repoRoot, Dictionary<string, VarDecl> declared, List<string> issues)
    {
        foreach (string root in EnumerateRoots(repoRoot, RefScanRoots))
        {
            foreach (string file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                // Dialogue is checked where it is written: the conversation
                // importer names the row.
                if (IsExcluded(file) || !HasSceneExtension(file) || DialoguePaths.IsCompiledConversation(file))
                {
                    continue;
                }
                ScanFileReferences(repoRoot, file, declared, issues);
            }
        }
    }

    static void ScanFileReferences(string repoRoot, string file, Dictionary<string, VarDecl> declared, List<string> issues)
    {
        string[] lines = File.ReadAllLines(file);
        string rel = Relative(repoRoot, file);

        // ext_resource id -> true when it points at one of our reference scripts.
        var refScriptIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            Match m = ExtResourceRegex.Match(line);
            if (!m.Success)
            {
                continue;
            }
            string? id = null;
            string? path = null;
            foreach (Match a in AttrRegex.Matches(m.Groups["attrs"].Value))
            {
                if (a.Groups["key"].Value == "id") { id = a.Groups["val"].Value; }
                else if (a.Groups["key"].Value == "path") { path = a.Groups["val"].Value; }
            }
            if (id == null || path == null)
            {
                continue;
            }
            foreach (string refFile in RefScriptFiles)
            {
                if (path.EndsWith(refFile, StringComparison.Ordinal))
                {
                    refScriptIds.Add(id);
                    break;
                }
            }
        }
        for (int i = 0; i < lines.Length; i++)
        {
            Match fm = FlagFieldRegex.Match(lines[i]);
            if (fm.Success && fm.Groups["id"].Value.Length > 0)
            {
                ValidateFlagRef(rel, i + 1, fm.Groups["field"].Value, fm.Groups["id"].Value, declared, issues);
            }
        }
        if (refScriptIds.Count == 0)
        {
            return;
        }

        // Walk blocks; a block is delimited by lines starting with '['. Capture
        // its script id + variable/op, validate when the block closes.
        string? blockScriptId = null;
        string? blockVar = null;
        int blockVarLine = 0;
        int blockOp = 0;

        void Flush()
        {
            if (blockScriptId != null && refScriptIds.Contains(blockScriptId) && blockVar != null)
            {
                ValidateRef(rel, blockVarLine, blockVar, blockOp, declared, issues);
            }
            blockScriptId = null;
            blockVar = null;
            blockVarLine = 0;
            blockOp = 0;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.StartsWith("["))
            {
                Flush();
                continue;
            }
            Match sm = ScriptRefRegex.Match(line);
            if (sm.Success) { blockScriptId = sm.Groups["id"].Value; }
            Match vm = VariableRegex.Match(line);
            if (vm.Success) { blockVar = vm.Groups["id"].Value; blockVarLine = i + 1; }
            Match om = OpRegex.Match(line);
            if (om.Success) { blockOp = int.Parse(om.Groups["n"].Value); }
        }
        Flush();
    }

    static void ValidateRef(string rel, int line, string variable, int op, Dictionary<string, VarDecl> declared, List<string> issues)
    {
        if (string.IsNullOrEmpty(variable))
        {
            issues.Add($"{rel}({line}): warning SCRIPTVAR0: ScriptVar reference has an empty variable name.");
            return;
        }
        if (!declared.TryGetValue(variable, out VarDecl? decl))
        {
            issues.Add($"{rel}({line}): warning SCRIPTVAR1: references undeclared scripting variable '{variable}' (add a ScriptVariableData under {VarDeclRoot}/).");
            return;
        }
        if (decl.Type == TypeBool && OrderingOps.Contains(op))
        {
            issues.Add($"{rel}({line}): warning SCRIPTVAR2: ordering comparison used on Bool variable '{variable}' — only Equal/NotEqual/IsTrue/IsFalse apply to a flag.");
        }
    }

    static void ValidateFlagRef(string rel, int line, string field, string variable, Dictionary<string, VarDecl> declared, List<string> issues)
    {
        if (!declared.TryGetValue(variable, out VarDecl? decl))
        {
            issues.Add($"{rel}({line}): warning SCRIPTVAR1: {field} references undeclared scripting variable '{variable}' (add a ScriptVariableData under {VarDeclRoot}/).");
            return;
        }
        if (decl.Type != TypeBool)
        {
            issues.Add($"{rel}({line}): warning SCRIPTVAR6: {field} names Int variable '{variable}' — it is read and written as a Bool flag.");
        }
    }

    static string ResolveRepoRoot(string[] args)
    {
        foreach (string a in args)
        {
            if (a.StartsWith("--root="))
            {
                return Path.GetFullPath(a.Substring("--root=".Length));
            }
        }
        string fromBin = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        if (Directory.Exists(Path.Combine(fromBin, "scripts")))
        {
            return fromBin;
        }
        return Directory.GetCurrentDirectory();
    }

    static IEnumerable<string> EnumerateRoots(string repoRoot, string[] subdirs)
    {
        foreach (string sub in subdirs)
        {
            string full = Path.Combine(repoRoot, sub);
            if (Directory.Exists(full))
            {
                yield return full;
            }
        }
    }

    static bool HasSceneExtension(string file)
    {
        foreach (string ext in SceneExtensions)
        {
            if (file.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    static bool IsExcluded(string fullPath)
    {
        string normalized = fullPath.Replace('\\', '/');
        return normalized.Contains("/.godot/")
            || normalized.Contains("/bin/")
            || normalized.Contains("/obj/")
            || normalized.Contains("/.vs/");
    }

    static string Relative(string repoRoot, string fullPath)
    {
        return Path.GetRelativePath(repoRoot, fullPath).Replace('\\', '/');
    }
}
