using System;
using System.Collections.Generic;
using Godot;

// WHERE EVERY AUTHORING PALETTE COMES FROM. One table, and it is the only place
// a palette is declared. Read by BOTH authoring tools — the world-map painter
// and the world editor — so a placeable thing appears in both by existing, and
// neither can offer something the other cannot.
//
// Nothing is registered by hand. A palette names the directories it is made of
// (or the block catalog it filters) and every resource of the right type found
// there is offered, so adding a zone, a ground set, a prop set or a placeable
// entity is putting the file in the directory and nothing else. The step this
// replaces — "and now find which array on WorldMapData to append it to" — is
// the one that silently costs you the resource: a torch entry authored months
// ago was simply never added, and nothing anywhere reported it missing.
//
// Two kinds of palette, and the difference is the whole reason a ledger exists:
//
//   - INDEXED. A painted raster stores a slot number, so the slot a file
//     occupies is a wire format. Discovery APPENDS to the document's
//     WorldMapPalettes ledger and never reorders it; the ledger is what fixes a
//     slot to a file forever.
//   - FREE. Nothing stores an index — an EntityPlacement holds its entry by
//     reference, and a preset is a brush that is never written down — so the
//     list is just what is on disk in name order, with no ledger at all.
//
// Directories are scanned non-recursively unless a root says otherwise. The
// entity palette's root is recursive, and there the FOLDER is the section: a
// file directly in spawn_entries/ is an "Interactive", one in
// spawn_entries/mobs/goblin/ files under "Mobs/Goblin". Every file is one row,
// so where it sits is the whole of how it is grouped.

// One directory a palette is made of, and what a tool that GROUPS its palette
// should file that directory's contents under.
//
// The section rides here rather than on the entries because it is already the
// authoring decision the directory makes — `spawn_entries/mobs/` holds mobs by
// definition — so an `[Export] category` on every entry would be the same fact
// typed a second time, in a place it can disagree from.
public readonly struct PaletteRoot
{
    public readonly string Path;
    public readonly string Section;
    // Also take subdirectories, each a nested section named after its folders.
    public readonly bool Recursive;

    public PaletteRoot(string path, string section, bool recursive = false)
    {
        Path = path;
        Section = section;
        Recursive = recursive;
    }
}

public sealed class AuthoringPaletteSource
{
    // Stable key into WorldMapPalettes. Persisted, so it never changes once a
    // document has been saved with it.
    public string Id;

    // What the tool row calls this palette.
    public string Label;

    // The resource type discovered. Subclasses count: SpawnEntryData finds
    // every MobSpawnEntry, ChestSpawnEntry and TorchSpawnEntry there is.
    public Type Type;

    // Directories scanned. Null for a catalog-backed palette.
    public PaletteRoot[] Roots;

    // Catalog-backed palettes filter the game's block list rather than a
    // directory: a block is authored into BlockCatalog, which is already the
    // single registry for the per-voxel byte, so a second copy of that list
    // under resources/ would be a registration step with nothing to add.
    public Func<BlockData, bool> Blocks;

    // Does a painted raster store this palette's index? Indexed palettes get a
    // ledger; free ones do not.
    public bool Indexed;

    private AuthoringPaletteSource(string id, string label, Type type, bool indexed,
        PaletteRoot[] roots = null, Func<BlockData, bool> blocks = null)
    {
        Id = id;
        Label = label;
        Type = type;
        Indexed = indexed;
        Roots = roots;
        Blocks = blocks;
    }

    private const string AUTHORING = "res://resources/data/world_authoring/";
    private const string SHARED = "res://resources/data/worlds/shared/";

    public const string Zones = "zones";
    public const string Regions = "regions";
    public const string Habitats = "habitats";
    public const string TerrainKits = "terrain_kits";
    public const string PropLists = "props";
    public const string ScatterSets = "spawn_scatters";
    public const string WaterTypes = "water_types";
    public const string BuildingBlocks = "building_blocks";
    public const string Entities = "entities";
    public const string Presets = "presets";

    // ADD A PALETTE HERE. Nothing else in the painter needs to know it exists —
    // WorldMapState resolves whatever this table declares.
    public static readonly AuthoringPaletteSource[] Table =
    {
        new(Zones, "Zones", typeof(ZoneData), indexed: true,
            roots: new[] { new PaletteRoot(AUTHORING + "zones/", "Zones") }),

        new(Regions, "Regions", typeof(RegionData), indexed: true,
            roots: new[] { new PaletteRoot(SHARED + "regions/", "Regions") }),

        new(Habitats, "Habitats", typeof(HabitatData), indexed: true,
            roots: new[] { new PaletteRoot(SHARED + "habitats/", "Habitats") }),

        new(TerrainKits, "Ground", typeof(TerrainKitData), indexed: true,
            roots: new[] { new PaletteRoot(AUTHORING + "terrain_kits/", "Ground") }),

        // What a painted region is made of. Whether it can be CLEARED is a
        // property of the scenes in the list — a breakable-rock list is a
        // barrier until it is broken — so nothing here has to say which kind of
        // barrier a list makes.
        new(PropLists, "Props", typeof(PropListData), indexed: true,
            roots: new[] { new PaletteRoot(AUTHORING + "props/", "Props") }),

        new(ScatterSets, "Mobs", typeof(SpawnScatterData), indexed: true,
            roots: new[] { new PaletteRoot(AUTHORING + "spawn_scatters/", "Mobs") }),

        // Every block the mesher draws as water, which is the same question
        // Blocks.IsWater asks — so a water type added later is paintable the
        // moment it is in the catalog. Slot 0 of the RASTER is still "whatever
        // the zone says"; these are the explicit overrides.
        new(WaterTypes, "Water", typeof(BlockData), indexed: true,
            blocks: b => b.render == EBlockRender.Water),

        // What the paving and block tools lay: anything solid with a top face.
        // That excludes air and openings (not solid) and the barrier (solid, but
        // textureless — it is never meant to be seen), and it needs no new
        // authored flag to say so. ONE palette for both, because paving.png and
        // the voxel-edit layer store the same slot numbers.
        new(BuildingBlocks, "Blocks", typeof(BlockData), indexed: true,
            blocks: b => b.solid && b.top != null && b.render != EBlockRender.Water),

        // FREE: EntityPlacement holds its entry by reference, so this list may
        // be reordered by a rename with no consequence at all.
        //
        // One row per FILE, filed by its folder (see PaletteRoot.Recursive). The
        // top of worlds/shared/spawn_entries/ is deliberately not a root: every
        // file there is a complete stone or treasure the generator names, and a
        // proper noun (a language, a song verse) belongs on a placement, not on
        // a palette row.
        new(Entities, "Entities", typeof(SpawnEntryData), indexed: false,
            roots: new[]
            {
                new PaletteRoot(AUTHORING + "spawn_entries/", "Interactives", recursive: true),
                new PaletteRoot(SHARED + "spawn_entries/npcs/", "NPCs"),
            }),

        // FREE: a preset is a composite brush stroke. It writes ground, props
        // and zone and is itself never recorded.
        new(Presets, "Presets", typeof(PaintPresetData), indexed: false,
            roots: new[] { new PaletteRoot(AUTHORING + "presets/", "Presets") }),
    };

    public static AuthoringPaletteSource Find(string id)
    {
        foreach (AuthoringPaletteSource source in Table)
        {
            if (source.Id == id)
            {
                return source;
            }
        }
        return null;
    }

    // Everything this palette currently offers, by resource path, in name order.
    // Order matters only for a FREE palette; an indexed one takes its order from
    // the ledger and uses this purely as the set of candidates.
    public string[] Discover()
    {
        if (Blocks != null)
        {
            var found = new List<string>();
            foreach (BlockData block in BlockCatalog.Active.blocks ?? Array.Empty<BlockData>())
            {
                if (block != null && !string.IsNullOrEmpty(block.ResourcePath) && Blocks(block))
                {
                    found.Add(block.ResourcePath);
                }
            }
            found.Sort(StringComparer.Ordinal);
            return found.ToArray();
        }
        var paths = new string[Roots?.Length ?? 0];
        var recursive = new bool[paths.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            paths[i] = Roots[i].Path;
            recursive[i] = Roots[i].Recursive;
        }
        string[] discovered = ResourceTypeIndex.In(Type, paths, recursive);
        // Section order, then name, so stepping through the list (Q/E) walks it
        // in the order a grouped view shows it.
        Array.Sort(discovered, (a, b) =>
        {
            int bySection = string.CompareOrdinal(SectionFor(a), SectionFor(b));
            return bySection != 0 ? bySection : string.CompareOrdinal(a, b);
        });
        return discovered;
    }

    // Which section a discovered path belongs to — the label on the root it was
    // found in, or "" for a catalog-backed palette. A tool that groups its
    // palette asks this; one that shows a flat list never does.
    //
    // Below a recursive root the section is the folder path, each folder
    // capitalized: spawn_entries/props/furniture/ is "Props/Furniture".
    public string SectionFor(string path)
    {
        string dir = path.GetBaseDir() + "/";
        foreach (PaletteRoot root in Roots ?? Array.Empty<PaletteRoot>())
        {
            if (root.Path == dir)
            {
                return root.Section;
            }
        }
        foreach (PaletteRoot root in Roots ?? Array.Empty<PaletteRoot>())
        {
            if (root.Recursive && dir.StartsWith(root.Path, StringComparison.Ordinal))
            {
                string[] folders = dir.Substring(root.Path.Length).TrimEnd('/').Split('/');
                for (int i = 0; i < folders.Length; i++)
                {
                    folders[i] = folders[i].Capitalize();
                }
                return string.Join("/", folders);
            }
        }
        return "";
    }

    // The palette, resolved to live resources.
    //
    // An INDEXED palette is the ledger in ledger order, extended with whatever
    // discovery found that it does not already list. A slot whose file is gone
    // resolves to null and KEEPS ITS INDEX — the columns painted with it are
    // still out there, so collapsing the hole would re-point every slot after
    // it. A FREE palette ignores the ledger entirely — so a tool with no
    // document open (the world editor) resolves one by passing null.
    public Resource[] Resolve(WorldMapPalettes palettes)
    {
        string[] paths = Discover();
        if (Indexed && palettes == null)
        {
            GD.PushError($"AuthoringPaletteSource: '{Id}' is an indexed palette and needs a "
                + "document's ledger to fix its slots; resolving it without one would hand back "
                + "an order nothing has agreed to.");
            return Array.Empty<Resource>();
        }
        if (Indexed)
        {
            WorldMapPaletteLedger ledger = palettes.For(Id);
            var slots = new List<string>(ledger.slots ?? Array.Empty<string>());
            foreach (string path in paths)
            {
                if (!slots.Contains(path))
                {
                    slots.Add(path);
                }
            }
            ledger.slots = slots.ToArray();
            paths = ledger.slots;
        }
        var resolved = new Resource[paths.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            // A serialized path table, not a hardcoded one: the ledger IS the
            // document's record of what slot i means, exactly as WorldFile's
            // ref table is for a baked world.
            if (string.IsNullOrEmpty(paths[i]))
            {
                // A retired slot (see IsDeadSlot): its columns bake as none.
                continue;
            }
            resolved[i] = ResourceLoader.Exists(paths[i]) ? ResourceLoader.Load<Resource>(paths[i]) : null;
            if (resolved[i] == null)
            {
                GD.PushWarning($"AuthoringPaletteSource: {Id} slot {i} is missing ({paths[i]}); "
                    + "the slot is kept so the columns painted with it do not re-point.");
            }
        }
        return resolved;
    }

    // A slot naming a file that is not there, or not this palette's type. The
    // painter keeps the slot (its columns must not re-point) and still opens the
    // document, but a bake refuses it: the columns painted with it would bake as
    // if unpainted, which is how a moved habitats folder once switched off every
    // loot table in a world without an error. Blanking the slot's path in
    // palettes.tres retires it on purpose.
    public bool IsDeadSlot(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }
        if (!ResourceLoader.Exists(path))
        {
            return true;
        }
        return !Type.IsInstanceOfType(ResourceLoader.Load<Resource>(path));
    }

    // Resolve and narrow in one step. A slot that failed to load, or that loaded
    // as the wrong type, stays as a null hole rather than shifting its
    // neighbours.
    public static T[] Resolve<T>(string id, WorldMapPalettes palettes) where T : Resource
    {
        AuthoringPaletteSource source = Find(id);
        if (source == null)
        {
            GD.PushError($"AuthoringPaletteSource: no palette named '{id}'.");
            return Array.Empty<T>();
        }
        Resource[] loaded = source.Resolve(palettes);
        var typed = new T[loaded.Length];
        for (int i = 0; i < loaded.Length; i++)
        {
            typed[i] = loaded[i] as T;
        }
        return typed;
    }
}
