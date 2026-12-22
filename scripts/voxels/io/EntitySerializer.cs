using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Godot;

// Type-tagged binary serialization for EntitySimState subclasses. Tags are
// stable wire values — append new ones, never reuse old numbers, so old world
// files keep loading after new entity types are added.
public static class EntitySerializer
{
    private enum Tag : byte
    {
        Prop = 1,
        Mob = 2,
        Door = 3,
        Torch = 4,
        Chest = 5,
        Trap = 6,
        Signpost = 7,
        FireTrap = 8,
        BerryTree = 9,
        Loot = 10,
        CampStation = 11,
        KnowledgeSource = 12,
        ClimbableTree = 14,
        Boat = 15,
        BuriedSpot = 16,
        Forge = 18,
        Fountain = 19,
        ForageSpawner = 20,
        SafetyZone = 21,
        Roof = 22,
        Marker = 23,
        Cactus = 24,
        Trapdoor = 25,
        Lever = 26,
        PathHint = 27,
        Waterfall = 28,
        LadderKit = 29,
        DeathSack = 30,
        Bed = 31,
        // 32 and 34 were a cookpot and a crafting station, now a CampStation.
        // 33 was a stash, now a CampStation.
        Trigger = 35,
        BombWall = 36,
        AmbientSound = 37,
        MusicSource = 38,
        Campsite = 39,
        MendStone = 40,
    }

    // Legacy PropType byte values for loot. PropSimState used to cover loot
    // before LootSimState was split out; old world files still carry Tag.Prop
    // with these PropType bytes and must round-trip through the legacy reader.
    // Both bytes now route to the same unified Loot path; the historical split
    // between auto/interact pickup is decided at run time from inventory state.
    private const byte LegacyPropTypeAutoLoot = 2;
    private const byte LegacyPropTypeLoot = 3;

    // String dictionary for the list currently being written / read. Named for
    // its original and dominant contents — resource paths — but any repeated
    // per-entity string belongs in it (the variant pool tag rides it too).
    //
    // Entity payloads reference scenes and resources by index into a table at
    // the head of their list rather than repeating the path string on every
    // entity — a chunk holding 40 trees drawn from 6 scenes stores 6 paths, not
    // 40, and the path was roughly two thirds of a prop record.
    //
    // A list carries its own table by default, which keeps a standalone blob
    // (a subscene, an in-memory clone) self-describing. A container holding many
    // lists should instead open a SHARED table via BeginSharedWrite and store it
    // once — measured on the test world, per-list tables cost 203KB against
    // 411KB of original path bytes, because most chunks hold few entities and
    // the same handful of paths recur in every one of them. That overhead grows
    // with chunk count, so world files hoist one table into the header.
    // Addressability is unaffected: the header is already read up front, so any
    // chunk can still be seeked to and decoded on its own.
    //
    // [ThreadStatic] because worldgen and .hike loading both run off the main
    // thread; the alternative was threading a table argument through ~30 entity
    // cases and every nested list writer. Saved and restored around each list so
    // nesting can't clobber an outer table.
    [ThreadStatic] private static WritePathTable _writePaths;
    [ThreadStatic] private static ReadPathTable _readPaths;
    // True while a shared table is installed, meaning WriteList must not emit
    // its own — the container already wrote it.
    [ThreadStatic] private static bool _sharedWrite;
    // How one ref-table slot stores its resource.
    private enum RefKind : byte
    {
        // A res:// path, re-resolved with GD.Load on read.
        Path = 0,
        // The resource's VALUE — the type to rebuild it as and its stored
        // properties. For a resource no shipped build could resolve a path to.
        Inline = 1,
    }

    public sealed class WritePathTable
    {
        public readonly List<string> Paths = new List<string>();
        // Parallel to Paths: the resource a slot stores BY VALUE, null where the
        // slot stores a path. Grows while WriteTable runs, because encoding one
        // inline resource interns whatever it references.
        public readonly List<Resource> Inline = new List<Resource>();
        // The document whose sub-resources are BAKE INPUTS rather than shipped
        // assets — the world-map painter's placements.tres, where a placement's
        // forked entry and anything that entry authors inline both live.
        public readonly string AuthoringDocument;
        private readonly Dictionary<string, int> _indices = new Dictionary<string, int>();
        private readonly Dictionary<ulong, int> _inlineIndices = new Dictionary<ulong, int>();

        public WritePathTable(string authoringDocument = null)
        {
            AuthoringDocument = authoringDocument ?? "";
        }

        public int Intern(string path)
        {
            path ??= "";
            if (_indices.TryGetValue(path, out int existing))
            {
                return existing;
            }
            int index = Paths.Count;
            Paths.Add(path);
            Inline.Add(null);
            _indices[path] = index;
            return index;
        }

        // A resource reference. Stored as a path when a shipped build can resolve
        // that path, and BY VALUE when it cannot — an in-memory resource, or a
        // sub-resource of the authoring document the world is baked from. Keyed
        // on identity, so two placements sharing one fork share one slot.
        public int Intern(Resource resource)
        {
            if (resource == null)
            {
                return Intern("");
            }
            if (IsShippable(resource.ResourcePath))
            {
                return Intern(resource.ResourcePath);
            }
            ulong id = resource.GetInstanceId();
            if (_inlineIndices.TryGetValue(id, out int existing))
            {
                return existing;
            }
            int index = Paths.Count;
            Paths.Add("");
            Inline.Add(resource);
            _inlineIndices[id] = index;
            return index;
        }

        // A "<file>::<id>" sub-resource resolves as long as <file> ships — true
        // of every authored .tres, and the reason such references are still
        // stored by path. It is NOT true of the authoring document: everything
        // else under a painted world's map/ folder is a bake input excluded from
        // an export, and a reference into one loaded as a silent null.
        private bool IsShippable(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }
            if (AuthoringDocument.Length == 0)
            {
                return true;
            }
            int sub = path.IndexOf("::", StringComparison.Ordinal);
            return sub <= 0 || string.CompareOrdinal(path.Substring(0, sub), AuthoringDocument) != 0;
        }
    }

    // One resource stored by value: the C# type to rebuild it as, and its stored
    // properties, each either a packed Variant or another table slot.
    internal sealed class InlineRecord
    {
        public string TypeName;
        public string[] Names;
        public byte[][] Blobs;
        // -1 where the field is a Blob, else the slot the field references.
        public int[] Refs;
    }

    public sealed class ReadPathTable
    {
        public readonly string[] Paths;
        // One GD.Load per distinct path instead of one per entity referencing it.
        // Materialized inline slots land here too, for the same reason.
        public readonly Resource[] Loaded;
        // Parallel to Paths: the value of a slot stored inline, null elsewhere.
        internal readonly InlineRecord[] Inline;

        internal ReadPathTable(string[] paths, InlineRecord[] inline = null)
        {
            Paths = paths;
            Loaded = new Resource[paths.Length];
            Inline = inline ?? new InlineRecord[paths.Length];
        }
    }

    // Installs a table spanning every list written until EndSharedWrite. The
    // caller writes the returned table with WriteTable once all its lists are
    // serialized — which means it must buffer them, since interning only
    // finishes when the last list does.
    public static WritePathTable BeginSharedWrite(string authoringDocument = null)
    {
        _writePaths = new WritePathTable(authoringDocument);
        _sharedWrite = true;
        return _writePaths;
    }

    public static void EndSharedWrite()
    {
        _writePaths = null;
        _sharedWrite = false;
    }

    // The read-side twin of BeginSharedWrite: every ReadRef / ReadItem / ReadList
    // until EndSharedRead resolves against `table`.
    public static void BeginSharedRead(ReadPathTable table)
    {
        _readPaths = table;
    }

    public static void EndSharedRead()
    {
        _readPaths = null;
    }

    // A resource reference outside an entity list — for a container (the save
    // game) that stores its own records against the shared table. Only valid
    // between BeginSharedWrite / EndSharedWrite (resp. Begin/EndSharedRead).
    public static void WriteRef(BinaryWriter w, Resource resource)
    {
        if (_writePaths == null)
        {
            throw new InvalidOperationException("EntitySerializer.WriteRef outside BeginSharedWrite");
        }
        WriteResource(w, resource);
    }

    public static T ReadRef<T>(BinaryReader r) where T : Resource
    {
        if (_readPaths == null)
        {
            throw new InvalidOperationException("EntitySerializer.ReadRef outside BeginSharedRead");
        }
        return ReadPathRef<T>(r);
    }

    // One ItemState in the entity wire format, under the same shared-table rule
    // as WriteRef. Null writes as an absent item and reads back as null.
    public static void WriteItem(BinaryWriter w, ItemState item)
    {
        if (_writePaths == null)
        {
            throw new InvalidOperationException("EntitySerializer.WriteItem outside BeginSharedWrite");
        }
        WriteItemState(w, item);
    }

    public static ItemState ReadItem(BinaryReader r)
    {
        if (_readPaths == null)
        {
            throw new InvalidOperationException("EntitySerializer.ReadItem outside BeginSharedRead");
        }
        return ReadItemState(r);
    }

    // Buffered, because encoding an inline resource interns the resources IT
    // references and so appends further slots — the count is only final once the
    // last entry is out.
    public static void WriteTable(BinaryWriter w, WritePathTable table)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            for (int i = 0; i < table.Paths.Count; i++)
            {
                Resource inline = table.Inline[i];
                if (inline == null)
                {
                    bw.Write((byte)RefKind.Path);
                    bw.Write(table.Paths[i]);
                    continue;
                }
                bw.Write((byte)RefKind.Inline);
                WriteInline(bw, table, inline);
            }
        }
        w.Write7BitEncodedInt(table.Paths.Count);
        w.Write(ms.ToArray());
    }

    public static ReadPathTable ReadTable(BinaryReader r)
    {
        int pathCount = r.Read7BitEncodedInt();
        var paths = new string[pathCount];
        var inline = new InlineRecord[pathCount];
        for (int i = 0; i < pathCount; i++)
        {
            if ((RefKind)r.ReadByte() == RefKind.Inline)
            {
                paths[i] = "";
                inline[i] = ReadInline(r);
                continue;
            }
            paths[i] = r.ReadString();
        }
        return new ReadPathTable(paths, inline);
    }

    public static void WriteList(BinaryWriter w, IReadOnlyList<EntitySimState> entities)
    {
        if (_sharedWrite)
        {
            // The container owns the table; entities go straight out.
            WriteEntities(w, entities);
            return;
        }

        // Standalone list: entities are serialized to a buffer first because the
        // table they populate has to be written ahead of them.
        WritePathTable outer = _writePaths;
        var table = new WritePathTable(outer?.AuthoringDocument);
        _writePaths = table;
        byte[] payload;
        try
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteEntities(bw, entities);
            }
            payload = ms.ToArray();
        }
        finally
        {
            _writePaths = outer;
        }

        WriteTable(w, table);
        w.Write(payload);
    }

    // A Rolled entity is never written: a rest roll reproduces it.
    private static void WriteEntities(BinaryWriter w, IReadOnlyList<EntitySimState> entities)
    {
        int count = entities?.Count ?? 0;
        uint written = 0;
        for (int i = 0; i < count; i++)
        {
            if (!entities[i].Rolled)
            {
                written++;
            }
        }
        w.Write(written);
        for (int i = 0; i < count; i++)
        {
            if (!entities[i].Rolled)
            {
                WriteOne(w, entities[i]);
            }
        }
    }

    // `shared` is the container's table when the list was written under
    // BeginSharedWrite; null means the list carries its own. Every container
    // demands an exact version match, so there is one layout to read.
    public static List<EntitySimState> ReadList(BinaryReader r, ReadPathTable shared = null)
    {
        ReadPathTable outer = _readPaths;
        _readPaths = shared ?? ReadTable(r);
        try
        {
            uint count = r.ReadUInt32();
            var list = new List<EntitySimState>((int)count);
            for (uint i = 0; i < count; i++)
            {
                list.Add(ReadOne(r));
            }
            return list;
        }
        finally
        {
            _readPaths = outer;
        }
    }

    // Tag + per-kind payload, then RotationY, the variant pool tag, the scale and
    // the script fields (name, disabled flag) and the discovered flag as common
    // trailing fields — every entity carries them, so writing them once here
    // beats threading them through 21 payloads. Trailing rather than leading
    // because the payload is what constructs the state; ReadOne assigns them
    // afterwards. The pool tag goes through the string table, so the common case
    // (a scene reusing a handful of pool names) costs one byte per entity.
    private static void WriteOne(BinaryWriter w, EntitySimState e)
    {
        WritePayload(w, e);
        w.Write(e.RotationY);
        WriteInternedString(w, e.Tag);
        w.Write(e.Scale);
        WriteInternedString(w, e.Name ?? "");
        w.Write(e.Disabled);
        w.Write(e.Discovered);
        WriteHooks(w, e.Hooks);
    }

    // A placement's hooks: per hook its event, once flag, this entity's fired
    // flag and the resolved commands. Zero hooks is one byte.
    private static void WriteHooks(BinaryWriter w, EntityHooks hooks)
    {
        if (hooks == null)
        {
            w.Write7BitEncodedInt(0);
            return;
        }
        w.Write7BitEncodedInt(hooks.Specs.Length);
        for (int i = 0; i < hooks.Specs.Length; i++)
        {
            EntityHookSpec spec = hooks.Specs[i];
            w.Write((byte)spec.On);
            w.Write(spec.Once);
            w.Write(hooks.Fired[i]);
            w.Write7BitEncodedInt(spec.Commands.Length);
            foreach (HookCommand command in spec.Commands)
            {
                w.Write((byte)command.Command.HookId.Value);
                WriteInternedString(w, command.Ref ?? "");
                w.Write(command.Op);
                w.Write(command.Operand);
            }
        }
    }

    private static EntityHooks ReadHooks(BinaryReader r)
    {
        int count = r.Read7BitEncodedInt();
        if (count == 0)
        {
            return null;
        }
        var specs = new EntityHookSpec[count];
        var fired = new bool[count];
        for (int i = 0; i < count; i++)
        {
            var spec = new EntityHookSpec
            {
                On = (EEntityEvent)r.ReadByte(),
                Once = r.ReadBoolean(),
            };
            fired[i] = r.ReadBoolean();
            spec.Commands = new HookCommand[r.Read7BitEncodedInt()];
            for (int c = 0; c < spec.Commands.Length; c++)
            {
                byte id = r.ReadByte();
                spec.Commands[c] = new HookCommand
                {
                    Command = CommandRegistry.ForHook(id) ?? throw new InvalidDataException($"placement hook runs command {id}, which CommandRegistry does not have"),
                    Ref = ReadInternedString(r),
                    Op = r.ReadInt32(),
                    Operand = r.ReadInt32(),
                };
            }
            specs[i] = spec;
        }
        return new EntityHooks(specs, fired);
    }

    private static void WritePayload(BinaryWriter w, EntitySimState e)
    {
        switch (e)
        {
            case PropSimState prop:
                w.Write((byte)Tag.Prop);
                WriteVec3(w, prop.WorldPosition);
                WriteScene(w, prop.Scene);
                w.Write((byte)prop.Type);
                WriteBreak(w, prop.Break);
                break;

            case LootSimState loot:
                w.Write((byte)Tag.Loot);
                WriteVec3(w, loot.WorldPosition);
                WriteResource(w, loot.Data);
                w.Write(loot.PickedUp);
                // The composed state, when the spawn built one (mods, level,
                // ammo); null means "synthesize a fresh one at pickup".
                WriteItemState(w, loot.Item);
                break;

            case MobSimState mob:
                w.Write((byte)Tag.Mob);
                WriteVec3(w, mob.WorldPosition);
                WriteScene(w, mob.Scene);
                WriteResource(w, mob.MobData);
                // Species variant ref (bestiary identity + recolor/loot/modifier
                // source). May be null for editor-placed mobs built from a bare
                // MobData. Adding this field changed the Mob wire layout — old
                // .hike files predating it must be re-exported.
                WriteResource(w, mob.Species);
                WriteVec3(w, mob.SpawnPosition);
                w.Write(mob.SpawnRotationY);
                w.Write(mob.Alive);
                w.Write(mob.PlacedDead);
                w.Write(mob.ScriptFollowing);
                w.Write(mob.Hidden);
                w.Write(mob.SeenByPlayer);
                w.Write(mob.Invulnerable);
                w.Write(mob.RespawnsOnRest);
                w.Write(mob.Burrowed);
                w.Write(mob.Burrowing);
                w.Write(mob.BurrowTimeMs);
                w.Write(mob.MaxHealth);
                w.Write(mob.Health);
                w.Write(mob.Armor);
                w.Write(mob.PerceptionTargets[0].perception);
                w.Write(mob.PerceptionTargets[0].triggered);
                w.Write(mob.PlayerPerception);
                w.Write(mob.MemoryTimeMs);
                w.Write((byte)mob.DiscoveryState);
                w.Write(mob.InitialBehavior != null ? mob.InitialBehavior.ToString() : "");
                w.Write((byte)mob.SpawnConditions);
                WriteResource(w, mob.Language);
                // Merchant / loyalty / conversation state — persisted so a
                // villager's per-instance stock, accumulated loyalty, and
                // remaining gift rewards survive save/load and chunk eviction.
                w.Write(mob.WillTrade);
                w.Write(mob.Loyalty);
                WriteResource(w, mob.Conversation);
                int invCount = mob.Inventory?.Count ?? 0;
                w.Write(invCount);
                for (int i = 0; i < invCount; i++)
                {
                    MobInventoryItem entry = mob.Inventory[i];
                    WriteItemState(w, entry?.item);
                    w.Write(entry?.loyaltyCost ?? 0f);
                    w.Write(entry?.secret ?? false);
                }
                int giftCount = mob.LoyaltyGifts?.Count ?? 0;
                w.Write(giftCount);
                for (int i = 0; i < giftCount; i++)
                {
                    LoyaltyGiftState gift = mob.LoyaltyGifts[i];
                    WriteItemState(w, gift?.item);
                    w.Write(gift?.requiredLoyalty ?? 0f);
                }
                int giftCountsCount = mob.GiftCounts?.Count ?? 0;
                w.Write(giftCountsCount);
                if (mob.GiftCounts != null)
                {
                    foreach (KeyValuePair<ItemData, int> kvp in mob.GiftCounts)
                    {
                        WriteResource(w, kvp.Key);
                        w.Write(kvp.Value);
                    }
                }
                // Elite flag (signature effect + badge ride StatusEffects / Badge
                // below). Persisted so a reloaded elite keeps its size + crown.
                w.Write(mob.Elite);
                // Companion state — Tamed flips the mob to the player's side
                // (effective team Friendly, so the player can't friendly-fire
                // it) and re-registers it as the active companion on spawn;
                // StayCommanded is its hold/follow toggle. Persisted so a tamed
                // pet survives world-file save/load: a fresh WorldGen spawns the
                // starter companion already tamed, but a reloaded world has to
                // restore the flag or the dog comes back wild (huntable, not
                // following).
                w.Write(mob.Tamed);
                w.Write(mob.StayCommanded);
                // Per-instance overrides: palette recolor (SpeciesData) + spawn
                // weapon loadout (MobSpawnEntry). Resource refs, may be null —
                // persisted so a reloaded variant keeps its look and equipment.
                WriteResource(w, mob.Palette);
                WriteWeaponList(w, mob.Weapons);
                // Per-instance species status effects (SpeciesData) — a
                // buff/aura channel applied regardless of Elite. Resource-ref
                // list, may be empty.
                WriteStatusEffectList(w, mob.StatusEffects);
                // HUD badge icon (EliteData.badge), resource ref, may be null.
                WriteResource(w, mob.Badge);
                // Per-elite crown scene override (EliteData.crownScene),
                // scene ref, may be null (then SimData.EliteCrownScene is used).
                WriteScene(w, mob.EliteCrownScene);
                // Carried loot (MobSimState.Loot); the body's drops are rolled at
                // death and not stored.
                WriteItemList(w, (IReadOnlyList<ItemState>)mob.Loot ?? System.Array.Empty<ItemState>());
                // Per-instance item-preference overrides (NpcSpawnEntry):
                // resource-ref list of standalone ItemTagPreference .tres, may
                // be empty. Appended last so older world files still parse.
                int prefCount = mob.ItemPreferences?.Count ?? 0;
                w.Write(prefCount);
                for (int i = 0; i < prefCount; i++)
                {
                    WriteResource(w, mob.ItemPreferences[i]);
                }
                // Per-individual look (NpcSpawnEntry.appearance), resource ref,
                // may be null.
                WriteResource(w, mob.Appearance);
                // Per-individual idle-pose override (NpcSpawnEntry.IdleAnimation):
                // a clip name, may be empty. Appended last so older world files
                // still parse.
                w.Write(mob.IdleAnimation != null ? mob.IdleAnimation.ToString() : "");
                // Recruitable-NPC party-member template (NpcSpawnEntry
                // .recruitTemplate): a standalone PlayerState .tres, resource
                // ref, may be null. Appended last so older world files still parse.
                WriteResource(w, mob.RecruitTemplate);
                int wantedCount = mob.WantedItems?.Count ?? 0;
                w.Write(wantedCount);
                for (int i = 0; i < wantedCount; i++)
                {
                    WriteResource(w, mob.WantedItems[i]);
                }
                // Difficulty tier (MobSpawnEntry.level + worldgen level field).
                // Scales health/armor/damage by the per-level curve, so it must
                // persist or a reloaded mob would revert to base stats. Appended last so older
                // world files still parse.
                w.Write(mob.Level);
                // Whether the vitals above are a composed pool or still the raw
                // base ones (see MobSimState.VitalsFinalized). A worldgen bake
                // writes false and Mob.Initialize fills them on load; a save
                // writes true and the wounded pool is preserved. Without it the
                // reader cannot tell the two apart.
                w.Write(mob.VitalsFinalized);
                // A nest's brood count and spawn deadline (NestState); the brood
                // themselves are transient and never written.
                w.Write(mob.Nest != null);
                if (mob.Nest != null)
                {
                    w.Write(mob.Nest.BroodCount);
                    w.Write(mob.Nest.NextSpawnMs);
                }
                break;

            case DoorSimState door:
                w.Write((byte)Tag.Door);
                WriteVec3(w, door.WorldPosition);
                WriteScene(w, door.Scene);
                w.Write(door.Active);
                WriteResource(w, door.Lock);
                break;

            case BoatSimState boat:
                w.Write((byte)Tag.Boat);
                WriteVec3(w, boat.WorldPosition);
                WriteScene(w, boat.Scene);
                break;

            case TrapdoorSimState trapdoor:
                w.Write((byte)Tag.Trapdoor);
                WriteVec3(w, trapdoor.WorldPosition);
                WriteScene(w, trapdoor.Scene);
                w.Write(trapdoor.Open);
                w.Write(trapdoor.LinkTag ?? string.Empty);
                break;

            case LadderKitSimState kit:
                w.Write((byte)Tag.LadderKit);
                WriteVec3(w, kit.WorldPosition);
                WriteScene(w, kit.Scene);
                w.Write(kit.Deployed);
                break;

            case LeverSimState lever:
                w.Write((byte)Tag.Lever);
                WriteVec3(w, lever.WorldPosition);
                WriteScene(w, lever.Scene);
                w.Write(lever.TargetLinkTag ?? string.Empty);
                w.Write(lever.On);
                break;

            // Before CampStationSimState, which it is.
            case BedSimState bed:
                w.Write((byte)Tag.Bed);
                WriteVec3(w, bed.WorldPosition);
                WriteScene(w, bed.Scene);
                w.Write(bed.Standalone);
                w.Write(bed.CampsiteId);
                break;

            case CampStationSimState station:
                w.Write((byte)Tag.CampStation);
                WriteVec3(w, station.WorldPosition);
                WriteScene(w, station.Scene);
                w.Write((byte)station.Service);
                w.Write(station.HasFire);
                w.Write(station.Lit);
                w.Write(station.Standalone);
                w.Write(station.CampsiteId);
                w.Write(station.HazardRadius);
                break;

            case CampsiteSimState campsite:
                w.Write((byte)Tag.Campsite);
                WriteVec3(w, campsite.WorldPosition);
                WriteScene(w, campsite.Scene);
                w.Write(campsite.Id);
                w.Write(campsite.Radius);
                w.Write(campsite.StashCapacity);
                w.Write(campsite.HasWater);
                w.Write(campsite.Stash != null);
                campsite.Stash?.Serialize(w);
                WriteCraftQueue(w, campsite.Queue);
                break;

            case TorchSimState torch:
                w.Write((byte)Tag.Torch);
                WriteVec3(w, torch.WorldPosition);
                WriteScene(w, torch.Scene);
                w.Write(torch.Active);
                break;

            case ChestSimState chest:
                w.Write((byte)Tag.Chest);
                WriteVec3(w, chest.WorldPosition);
                WriteScene(w, chest.Scene);
                w.Write(chest.Active);
                w.Write((byte)chest.SpawnConditions);
                WriteResource(w, chest.Trap);
                WriteItemList(w, chest.Contents);
                break;

            case DeathSackSimState sack:
                w.Write((byte)Tag.DeathSack);
                WriteVec3(w, sack.WorldPosition);
                WriteScene(w, sack.Scene);
                WriteItemList(w, sack.Contents);
                break;

            case TrapSimState trap:
                w.Write((byte)Tag.Trap);
                WriteVec3(w, trap.WorldPosition);
                WriteScene(w, trap.Scene);
                w.Write(trap.Disarmed);
                break;

            case SignpostSimState signpost:
                w.Write((byte)Tag.Signpost);
                WriteVec3(w, signpost.WorldPosition);
                WriteScene(w, signpost.Scene);
                WriteResource(w, signpost.Inscription);
                break;

            case KnowledgeSourceSimState source:
                w.Write((byte)Tag.KnowledgeSource);
                WriteVec3(w, source.WorldPosition);
                WriteScene(w, source.Scene);
                WriteResource(w, source.Inscription);
                WriteResourceList(w, source.Teaches);
                break;

            case FireTrapSimState fire:
                w.Write((byte)Tag.FireTrap);
                WriteVec3(w, fire.WorldPosition);
                WriteScene(w, fire.Scene);
                w.Write(fire.PhaseOffsetSeconds);
                break;

            case CactusSimState cactus:
                w.Write((byte)Tag.Cactus);
                WriteVec3(w, cactus.WorldPosition);
                WriteScene(w, cactus.Scene);
                break;

            case BerryTreeSimState berry:
                w.Write((byte)Tag.BerryTree);
                WriteVec3(w, berry.WorldPosition);
                WriteScene(w, berry.Scene);
                w.Write(berry.BerryCount);
                w.Write(berry.RegrowAtClock);
                WriteBreak(w, berry.Break);
                break;

            case ClimbableTreeSimState climbTree:
                w.Write((byte)Tag.ClimbableTree);
                WriteVec3(w, climbTree.WorldPosition);
                WriteScene(w, climbTree.Scene);
                break;

            case BuriedSpotSimState buried:
                w.Write((byte)Tag.BuriedSpot);
                WriteVec3(w, buried.WorldPosition);
                WriteScene(w, buried.Scene);
                WriteResource(w, buried.Style);
                WriteItemList(w, buried.Contents);
                WriteResource(w, buried.Payload);
                w.Write(buried.Excavated);
                w.Write(buried.TreasureName ?? "");
                break;

            case ForgeSimState forge:
                w.Write((byte)Tag.Forge);
                WriteVec3(w, forge.WorldPosition);
                WriteScene(w, forge.Scene);
                w.Write(forge.Level);
                w.Write(forge.RegrowAtClock);
                w.Write((int)forge.Slot);
                w.Write(forge.Uses);
                break;

            case FountainSimState fountain:
                w.Write((byte)Tag.Fountain);
                WriteVec3(w, fountain.WorldPosition);
                WriteScene(w, fountain.Scene);
                w.Write(fountain.Effects.Length);
                foreach (ItemEffect effect in fountain.Effects)
                {
                    WriteResource(w, effect);
                }
                w.Write(fountain.CooldownDays);
                w.Write(fountain.RegrowAtClock);
                break;

            case MendStoneSimState mendStone:
                w.Write((byte)Tag.MendStone);
                WriteVec3(w, mendStone.WorldPosition);
                WriteScene(w, mendStone.Scene);
                w.Write(mendStone.CooldownDays);
                w.Write(mendStone.RegrowAtClock);
                break;

            case ForageSpawnerSimState forage:
                w.Write((byte)Tag.ForageSpawner);
                WriteVec3(w, forage.WorldPosition);
                WriteScene(w, forage.Scene);
                WriteItemState(w, forage.Item);
                w.Write(forage.RegrowDays);
                w.Write(forage.RegrowAtClock);
                break;

            case SafetyZoneSimState safety:
                w.Write((byte)Tag.SafetyZone);
                WriteVec3(w, safety.WorldPosition);
                WriteScene(w, safety.Scene);
                break;

            case TriggerSimState trigger:
                w.Write((byte)Tag.Trigger);
                WriteVec3(w, trigger.WorldPosition);
                WriteVec3(w, trigger.Box.Position);
                WriteVec3(w, trigger.Box.Size);
                w.Write((int)trigger.Actors);
                w.Write((byte)trigger.Repeat);
                WriteInternedString(w, trigger.EnterSetsVariable?.ToString() ?? "");
                WriteActionList(w, trigger.EnterActions);
                WriteInternedString(w, trigger.ExitSetsVariable?.ToString() ?? "");
                WriteActionList(w, trigger.ExitActions);
                w.Write(trigger.EnterFired);
                w.Write(trigger.ExitFired);
                break;

            // No scene ref: a roof has no authored mesh, only a style to skin
            // the geometry rebuilt from these dimensions at spawn.
            case RoofSimState roof:
                w.Write((byte)Tag.Roof);
                WriteVec3(w, roof.WorldPosition);
                WriteResource(w, roof.Style);
                w.Write(roof.SizeX);
                w.Write(roof.SizeZ);
                w.Write((byte)roof.SeamAxis);
                w.Write(roof.SlopeDegrees);
                w.Write(roof.Broken);
                w.Write((byte)roof.Form);
                break;

            // The pool name it belongs to rides the common trailing Tag, so a
            // marker's payload is just where it stands (plus the editor's pin
            // scene, which is all that ever draws it).
            case MarkerSimState marker:
                w.Write((byte)Tag.Marker);
                WriteVec3(w, marker.WorldPosition);
                WriteScene(w, marker.Scene);
                break;

            // Same shape as a marker, and for the same reason: the hint name
            // rides the common trailing Tag, so the payload is just where the
            // path is meant to touch (plus the editor's pin scene).
            case PathHintSimState hint:
                w.Write((byte)Tag.PathHint);
                WriteVec3(w, hint.WorldPosition);
                WriteScene(w, hint.Scene);
                break;

            // The cells are stored, not re-derived: they are what the placement
            // picked, and once broken the rock that would identify them is gone.
            case BombWallSimState wall:
                w.Write((byte)Tag.BombWall);
                WriteVec3(w, wall.WorldPosition);
                WriteScene(w, wall.Scene);
                WriteResource(w, wall.CrackSurface);
                w.Write(wall.Broken);
                w.Write7BitEncodedInt(wall.Cells.Length);
                foreach (Vector3I cell in wall.Cells)
                {
                    w.Write(cell.X);
                    w.Write(cell.Y);
                    w.Write(cell.Z);
                }
                break;

            // No scene ref and no style ref: a waterfall is the edge its water
            // pours over, swept into a sheet at spawn, and everything else about
            // how it looks comes off SimData. The edge has to be stored because
            // it can't be re-derived — the drop is air, which is what a river
            // ending at a cliff looks like too.
            case WaterfallSimState waterfall:
                w.Write((byte)Tag.Waterfall);
                WriteVec3(w, waterfall.WorldPosition);
                w.Write(waterfall.TopY);
                w.Write(waterfall.BottomY);
                w.Write(waterfall.Lips.Length);
                foreach (WaterfallLip lip in waterfall.Lips)
                {
                    w.Write(lip.X);
                    w.Write(lip.Z);
                    w.Write((sbyte)lip.DirX);
                    w.Write((sbyte)lip.DirZ);
                }
                break;

            case AmbientSoundSimState sound:
                w.Write((byte)Tag.AmbientSound);
                WriteVec3(w, sound.WorldPosition);
                WriteScene(w, sound.Scene);
                break;

            case MusicSourceSimState music:
                w.Write((byte)Tag.MusicSource);
                WriteVec3(w, music.WorldPosition);
                WriteScene(w, music.Scene);
                WriteResource(w, music.Track);
                break;

            default:
                throw new InvalidOperationException($"EntitySerializer has no writer for {e.GetType().Name}");
        }
    }

    // A breakable's BreakState: one byte, false when standing (every prop ever
    // written before props could break, whose byte here was an always-false
    // legacy flag), then the restore deadlines only while broken.
    private static void WriteBreak(BinaryWriter w, BreakState b)
    {
        w.Write(b.Broken);
        if (b.Broken)
        {
            w.Write(b.RestsLeft);
            w.Write(b.RestoreAtClock);
        }
    }

    private static void ReadBreak(BinaryReader r, BreakState b)
    {
        b.Broken = r.ReadBoolean();
        if (b.Broken)
        {
            b.RestsLeft = r.ReadInt32();
            b.RestoreAtClock = r.ReadDouble();
        }
    }

    // Mirrors WriteOne: payload first, then the common trailing rotation. It has
    // to be assigned after the payload because the payload is what constructs
    // the state. A payload that returns null (an unknown tag) still consumes it,
    // so the stream stays aligned.
    private static EntitySimState ReadOne(BinaryReader r)
    {
        EntitySimState state = ReadPayload(r);
        float rotationY = r.ReadSingle();
        string tag = ReadInternedString(r);
        float scale = r.ReadSingle();
        string name = ReadInternedString(r);
        bool disabled = r.ReadBoolean();
        bool discovered = r.ReadBoolean();
        EntityHooks hooks = ReadHooks(r);
        if (state != null)
        {
            state.RotationY = rotationY;
            state.Tag = tag;
            state.Scale = scale;
            state.Name = name.Length > 0 ? name : null;
            state.Disabled = disabled;
            state.Discovered = discovered;
            state.Hooks = hooks;
        }
        return state;
    }

    private static EntitySimState ReadPayload(BinaryReader r)
    {
        var tag = (Tag)r.ReadByte();
        switch (tag)
        {
            case Tag.Prop:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                byte typeByte = r.ReadByte();
                // Legacy migration: pre-split PropSimState covered loot too.
                // Old world files with the retired AutoLoot/Loot PropType
                // bytes are upgraded to LootSimState on read; new code only
                // ever writes Tree/Foliage under Tag.Prop. Data is null —
                // Loot's runtime pickup probe handles the null-Data path the
                // same way it handled the legacy AutoLoot case (no item to
                // deposit, just despawn).
                // The byte that follows was its PickedUp flag.
                if (typeByte == LegacyPropTypeAutoLoot || typeByte == LegacyPropTypeLoot)
                {
                    var loot = new LootSimState(pos, data: null);
                    loot.PickedUp = r.ReadBoolean();
                    return loot;
                }
                var prop = new PropSimState((PropType)typeByte, pos, scene);
                ReadBreak(r, prop.Break);
                return prop;
            }
            case Tag.Loot:
            {
                Vector3 pos = ReadVec3(r);
                var data = ReadResource<ItemData>(r);
                bool pickedUp = r.ReadBoolean();
                var loot = new LootSimState(pos, data);
                loot.PickedUp = pickedUp;
                loot.Item = ReadItemState(r);
                return loot;
            }
            case Tag.Mob:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var mobData = ReadResource<MobData>(r);
                var species = ReadResource<SpeciesData>(r);
                Vector3 spawnPos = ReadVec3(r);
                float spawnRotationY = r.ReadSingle();
                bool alive = r.ReadBoolean();
                bool placedDead = r.ReadBoolean();
                bool scriptFollowing = r.ReadBoolean();
                bool hidden = r.ReadBoolean();
                bool seenByPlayer = r.ReadBoolean();
                bool invulnerable = r.ReadBoolean();
                bool respawnsOnRest = r.ReadBoolean();
                bool burrowed = r.ReadBoolean();
                bool burrowing = r.ReadBoolean();
                ulong burrowTimeMs = r.ReadUInt64();
                float maxHealth = r.ReadSingle();
                float health = r.ReadSingle();
                float armor = r.ReadSingle();
                float targetPerception = r.ReadSingle();
                bool targetTriggered = r.ReadBoolean();
                float playerPerception = r.ReadSingle();
                ulong memoryTimeMs = r.ReadUInt64();
                var perceptionState = (EPlayerPerceptionState)r.ReadByte();
                string initialBehavior = r.ReadString();
                var spawnConditions = (ESpawnConditions)r.ReadByte();
                var language = ReadResource<LanguageData>(r);
                bool willTrade = r.ReadBoolean();
                float loyalty = r.ReadSingle();
                var conversation = ReadResource<ConversationData>(r);
                int invCount = r.ReadInt32();
                var inventory = new List<MobInventoryItem>(invCount);
                for (int i = 0; i < invCount; i++)
                {
                    ItemState invItem = ReadItemState(r);
                    float loyaltyCost = r.ReadSingle();
                    bool secret = r.ReadBoolean();
                    inventory.Add(new MobInventoryItem
                    {
                        item = invItem,
                        loyaltyCost = loyaltyCost,
                        secret = secret,
                    });
                }
                int giftCount = r.ReadInt32();
                var loyaltyGifts = new List<LoyaltyGiftState>(giftCount);
                for (int i = 0; i < giftCount; i++)
                {
                    loyaltyGifts.Add(new LoyaltyGiftState
                    {
                        item = ReadItemState(r),
                        requiredLoyalty = r.ReadSingle(),
                    });
                }
                int giftCountsCount = r.ReadInt32();
                var giftCounts = new Dictionary<ItemData, int>(giftCountsCount);
                for (int i = 0; i < giftCountsCount; i++)
                {
                    var key = ReadResource<ItemData>(r);
                    int val = r.ReadInt32();
                    if (key != null)
                    {
                        giftCounts[key] = val;
                    }
                }
                bool elite = r.ReadBoolean();
                bool tamed = r.ReadBoolean();
                bool stayCommanded = r.ReadBoolean();
                var palette = ReadResource<MobPalette>(r);
                var weapons = ReadWeaponList(r);
                var statusEffects = ReadStatusEffectList(r);
                var badge = ReadResource<Texture2D>(r);
                var eliteCrownScene = ReadScene(r);
                List<ItemState> loot = ReadItemList(r);
                int prefCount = r.ReadInt32();
                var itemPreferences = new List<ItemTagPreference>(prefCount);
                for (int i = 0; i < prefCount; i++)
                {
                    itemPreferences.Add(ReadResource<ItemTagPreference>(r));
                }
                var appearance = ReadResource<NpcAppearanceData>(r);
                string idleAnimation = r.ReadString();
                var recruitTemplate = ReadResource<PlayerState>(r);
                int wantedCount = r.ReadInt32();
                var wantedItems = new List<ItemData>(wantedCount);
                for (int i = 0; i < wantedCount; i++)
                {
                    ItemData wanted = ReadResource<ItemData>(r);
                    if (wanted != null)
                    {
                        wantedItems.Add(wanted);
                    }
                }

                // Live facing arrives in the common trailing field (ReadOne
                // assigns it); only the authored spawn facing is in the payload.
                var mob = new MobSimState(pos, rotationY: 0f, spawnPos, spawnRotationY, scene, mobData);
                mob.Species = species;
                mob.Language = language;
                if (!string.IsNullOrEmpty(initialBehavior))
                {
                    mob.InitialBehavior = initialBehavior;
                }
                mob.SpawnConditions = spawnConditions;
                mob.Alive = alive;
                mob.PlacedDead = placedDead;
                mob.ScriptFollowing = scriptFollowing;
                mob.Hidden = hidden;
                mob.SeenByPlayer = seenByPlayer;
                mob.Invulnerable = invulnerable;
                mob.RespawnsOnRest = respawnsOnRest;
                mob.Burrowed = burrowed;
                mob.Burrowing = burrowing;
                mob.BurrowTimeMs = burrowTimeMs;
                mob.MaxHealth = maxHealth;
                mob.Health = health;
                mob.Armor = armor;
                mob.PerceptionTargets[0].perception = targetPerception;
                mob.PerceptionTargets[0].triggered = targetTriggered;
                mob.PlayerPerception = playerPerception;
                mob.MemoryTimeMs = memoryTimeMs;
                mob.DiscoveryState = perceptionState;
                mob.WillTrade = willTrade;
                mob.Loyalty = loyalty;
                mob.Conversation = conversation;
                mob.Inventory = inventory;
                mob.LoyaltyGifts = loyaltyGifts;
                mob.GiftCounts = giftCounts;
                mob.Elite = elite;
                mob.Tamed = tamed;
                mob.StayCommanded = stayCommanded;
                mob.Palette = palette;
                mob.Weapons = weapons;
                mob.StatusEffects = statusEffects;
                mob.Badge = badge;
                mob.EliteCrownScene = eliteCrownScene;
                mob.Loot = loot.Count > 0 ? loot : null;
                mob.ItemPreferences = itemPreferences;
                mob.Appearance = appearance;
                if (!string.IsNullOrEmpty(idleAnimation))
                {
                    mob.IdleAnimation = idleAnimation;
                }
                mob.RecruitTemplate = recruitTemplate;
                mob.WantedItems = wantedItems;
                mob.Level = r.ReadInt32();
                mob.VitalsFinalized = r.ReadBoolean();
                if (r.ReadBoolean())
                {
                    mob.Nest = new NestState
                    {
                        BroodCount = r.ReadInt32(),
                        NextSpawnMs = r.ReadUInt64(),
                    };
                }
                return mob;
            }
            case Tag.Door:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                bool active = r.ReadBoolean();
                LockData doorLock = ReadResource<LockData>(r);
                var door = new DoorSimState(pos, rotationY: 0f, scene);
                door.Active = active;
                door.Lock = doorLock;
                return door;
            }
            case Tag.Boat:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                return new BoatSimState(pos, rotationY: 0f, scene);
            }
            case Tag.Trapdoor:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                bool open = r.ReadBoolean();
                string linkTag = r.ReadString();
                var trapdoor = new TrapdoorSimState(pos, rotationY: 0f, scene);
                trapdoor.Open = open;
                trapdoor.LinkTag = linkTag;
                return trapdoor;
            }
            case Tag.LadderKit:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                bool deployed = r.ReadBoolean();
                var kit = new LadderKitSimState(pos, rotationY: 0f, scene);
                kit.Deployed = deployed;
                return kit;
            }
            case Tag.Lever:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                string targetLinkTag = r.ReadString();
                bool on = r.ReadBoolean();
                var lever = new LeverSimState(pos, rotationY: 0f, scene);
                lever.TargetLinkTag = targetLinkTag;
                lever.On = on;
                return lever;
            }
            case Tag.Torch:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                bool active = r.ReadBoolean();
                var torch = new TorchSimState(pos, scene);
                torch.Active = active;
                return torch;
            }
            case Tag.CampStation:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                return new CampStationSimState(pos, scene)
                {
                    Service = (ECampService)r.ReadByte(),
                    HasFire = r.ReadBoolean(),
                    Lit = r.ReadBoolean(),
                    Standalone = r.ReadBoolean(),
                    CampsiteId = r.ReadInt32(),
                    HazardRadius = r.ReadSingle(),
                };
            }
            case Tag.Campsite:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var campsite = new CampsiteSimState(pos, scene, 0)
                {
                    Id = r.ReadInt32(),
                    Radius = r.ReadSingle(),
                    StashCapacity = r.ReadInt32(),
                    HasWater = r.ReadBoolean(),
                };
                if (r.ReadBoolean())
                {
                    var stash = new ItemGrid(0);
                    stash.RestoreAtSavedSize(r);
                    campsite.RestoreStash(stash);
                }
                ReadCraftQueue(r, campsite.Queue);
                return campsite;
            }
            case Tag.Chest:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                bool active = r.ReadBoolean();
                var spawnConditions = (ESpawnConditions)r.ReadByte();
                RiggedTrapData trap = ReadResource<RiggedTrapData>(r);
                var chest = new ChestSimState(pos, scene)
                {
                    Active = active,
                    SpawnConditions = spawnConditions,
                    Trap = trap,
                };
                chest.Contents.AddRange(ReadItemList(r));
                return chest;
            }
            case Tag.DeathSack:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var sack = new DeathSackSimState(pos, scene);
                sack.Contents.AddRange(ReadItemList(r));
                return sack;
            }
            case Tag.Trap:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                bool disarmed = r.ReadBoolean();
                var trap = new TrapSimState(pos, scene);
                trap.Disarmed = disarmed;
                trap.HazardRadius = TrapSimState.DefaultHazardRadius;
                return trap;
            }
            case Tag.Signpost:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var inscription = ReadResource<InscriptionData>(r);
                return new SignpostSimState(pos, scene, inscription);
            }
            case Tag.KnowledgeSource:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var inscription = ReadResource<InscriptionData>(r);
                Godot.Collections.Array<TeachableConcept> teaches = ReadResourceList<TeachableConcept>(r);
                return new KnowledgeSourceSimState(pos, scene, inscription, teaches);
            }
            case Tag.FireTrap:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                float phaseOffset = r.ReadSingle();
                var fire = new FireTrapSimState(pos, scene);
                fire.PhaseOffsetSeconds = phaseOffset;
                fire.HazardRadius = FireTrapSimState.DefaultHazardRadius;
                return fire;
            }
            case Tag.Cactus:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var cactus = new CactusSimState(pos, scene);
                cactus.HazardRadius = CactusSimState.DefaultHazardRadius;
                return cactus;
            }
            case Tag.BerryTree:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                int berryCount = r.ReadInt32();
                double berryRegrowAt = r.ReadDouble();
                var berry = new BerryTreeSimState(pos, scene, berryCount);
                berry.RegrowAtClock = berryRegrowAt;
                ReadBreak(r, berry.Break);
                return berry;
            }
            case Tag.ClimbableTree:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                return new ClimbableTreeSimState(pos, scene);
            }
            case Tag.BuriedSpot:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var buried = new BuriedSpotSimState(pos, scene, ReadResource<BuriedSpotStyleData>(r));
                buried.Contents.AddRange(ReadItemList(r));
                buried.Payload = ReadResource<SpawnEntryData>(r);
                buried.Excavated = r.ReadBoolean();
                buried.TreasureName = r.ReadString();
                return buried;
            }
            case Tag.Bed:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                return new BedSimState(pos, scene)
                {
                    Standalone = r.ReadBoolean(),
                    CampsiteId = r.ReadInt32(),
                };
            }
            case Tag.Forge:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                int level = r.ReadInt32();
                double reactivateAt = r.ReadDouble();
                var slot = (EUpgradeSlot)r.ReadInt32();
                var forge = new ForgeSimState(pos, scene, level, slot);
                forge.RegrowAtClock = reactivateAt;
                forge.Uses = r.ReadInt32();
                return forge;
            }
            case Tag.Fountain:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var effects = new ItemEffect[r.ReadInt32()];
                for (int i = 0; i < effects.Length; i++)
                {
                    effects[i] = ReadResource<ItemEffect>(r);
                }
                int cooldownDays = r.ReadInt32();
                var fountain = new FountainSimState(pos, scene, effects, cooldownDays);
                fountain.RegrowAtClock = r.ReadDouble();
                return fountain;
            }
            case Tag.MendStone:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var mendStone = new MendStoneSimState(pos, scene, r.ReadInt32());
                mendStone.RegrowAtClock = r.ReadDouble();
                return mendStone;
            }
            case Tag.ForageSpawner:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                ItemState item = ReadItemState(r);
                int regrowDays = r.ReadInt32();
                double regrowAt = r.ReadDouble();
                var forage = new ForageSpawnerSimState(pos, scene, item, regrowDays);
                forage.RegrowAtClock = regrowAt;
                return forage;
            }
            case Tag.SafetyZone:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                return new SafetyZoneSimState(pos, scene);
            }
            case Tag.Trigger:
            {
                Vector3 pos = ReadVec3(r);
                Vector3 boxPos = ReadVec3(r);
                Vector3 boxSize = ReadVec3(r);
                var trigger = new TriggerSimState(pos, new Aabb(boxPos, boxSize))
                {
                    Actors = (ETriggerActors)r.ReadInt32(),
                    Repeat = (ETriggerRepeat)r.ReadByte(),
                };
                trigger.EnterSetsVariable = ReadOptionalName(r);
                trigger.EnterActions = ReadActionList(r);
                trigger.ExitSetsVariable = ReadOptionalName(r);
                trigger.ExitActions = ReadActionList(r);
                trigger.EnterFired = r.ReadBoolean();
                trigger.ExitFired = r.ReadBoolean();
                return trigger;
            }
            case Tag.Roof:
            {
                Vector3 pos = ReadVec3(r);
                var style = ReadResource<RoofStyleData>(r);
                float sizeX = r.ReadSingle();
                float sizeZ = r.ReadSingle();
                var seamAxis = (ERoofSeamAxis)r.ReadByte();
                float slopeDegrees = r.ReadSingle();
                float broken = r.ReadSingle();
                var form = (ERoofForm)r.ReadByte();
                return new RoofSimState(pos, style, sizeX, sizeZ, seamAxis, form, slopeDegrees, broken);
            }
            case Tag.Marker:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                // Pool tag comes from the common trailing field ReadOne applies.
                return new MarkerSimState(pos, "", scene);
            }
            case Tag.PathHint:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                // Hint name comes from the common trailing field, as above.
                return new PathHintSimState(pos, "", scene);
            }
            case Tag.BombWall:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var surface = ReadResource<BlockSurfaceData>(r);
                bool broken = r.ReadBoolean();
                var cells = new Vector3I[r.Read7BitEncodedInt()];
                for (int i = 0; i < cells.Length; i++)
                {
                    cells[i] = new Vector3I(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                }
                // Facing comes from the common trailing field ReadOne applies.
                return new BombWallSimState(pos, 0f, scene, surface, cells) { Broken = broken };
            }
            case Tag.Waterfall:
            {
                Vector3 pos = ReadVec3(r);
                float topY = r.ReadSingle();
                float bottomY = r.ReadSingle();
                int count = r.ReadInt32();
                var lips = new WaterfallLip[count];
                for (int i = 0; i < count; i++)
                {
                    int x = r.ReadInt32();
                    int z = r.ReadInt32();
                    lips[i] = new WaterfallLip(x, z, r.ReadSByte(), r.ReadSByte());
                }
                return new WaterfallSimState(pos, topY, bottomY, lips);
            }
            case Tag.AmbientSound:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                return new AmbientSoundSimState(pos, scene);
            }
            case Tag.MusicSource:
            {
                Vector3 pos = ReadVec3(r);
                PackedScene scene = ReadScene(r);
                var track = ReadResource<MusicTrackData>(r);
                return new MusicSourceSimState(pos, scene, track);
            }
            default:
                throw new InvalidOperationException($"Unknown entity tag {(byte)tag}");
        }
    }

    // A trigger's actions: shipped action files by path, a placement's inline
    // ones by value (flat records — see WriteInline).
    private static void WriteActionList(BinaryWriter w, ConversationAction[] actions)
    {
        w.Write7BitEncodedInt(actions.Length);
        foreach (ConversationAction action in actions)
        {
            WriteResource(w, action);
        }
    }

    private static ConversationAction[] ReadActionList(BinaryReader r)
    {
        int count = r.Read7BitEncodedInt();
        var list = new List<ConversationAction>(count);
        for (int i = 0; i < count; i++)
        {
            ConversationAction action = ReadResource<ConversationAction>(r);
            if (action != null)
            {
                list.Add(action);
            }
        }
        return list.ToArray();
    }

    private static StringName ReadOptionalName(BinaryReader r)
    {
        string name = ReadInternedString(r);
        return name.Length > 0 ? new StringName(name) : null;
    }

    private static void WriteVec3(BinaryWriter w, Vector3 v)
    {
        w.Write(v.X);
        w.Write(v.Y);
        w.Write(v.Z);
    }

    private static Vector3 ReadVec3(BinaryReader r)
    {
        float x = r.ReadSingle();
        float y = r.ReadSingle();
        float z = r.ReadSingle();
        return new Vector3(x, y, z);
    }

    private static void WriteScene(BinaryWriter w, PackedScene scene)
    {
        WriteResource(w, scene);
    }

    private static PackedScene ReadScene(BinaryReader r)
    {
        return ReadPathRef<PackedScene>(r);
    }

    private static void WriteResource(BinaryWriter w, Resource resource)
    {
        w.Write7BitEncodedInt(_writePaths.Intern(resource));
    }

    private static T ReadResource<T>(BinaryReader r) where T : Resource
    {
        return ReadPathRef<T>(r);
    }

    // Plain strings share the resource-path table: a pool tag repeats across
    // every entity in its pool, which is exactly what the table is good at.
    // Read back as text rather than resolved to a Resource.
    private static void WriteInternedString(BinaryWriter w, string value)
    {
        w.Write7BitEncodedInt(_writePaths.Intern(value ?? ""));
    }

    private static string ReadInternedString(BinaryReader r)
    {
        int index = r.Read7BitEncodedInt();
        ReadPathTable table = _readPaths;
        if (index < 0 || index >= table.Paths.Length)
        {
            throw new InvalidDataException($"Entity string index {index} outside the list's table of {table.Paths.Length}.");
        }
        return table.Paths[index] ?? "";
    }

    private static T ReadPathRef<T>(BinaryReader r) where T : Resource
    {
        return Resolve(r.Read7BitEncodedInt()) as T;
    }

    private static Resource Resolve(int index)
    {
        ReadPathTable table = _readPaths;
        if (index < 0 || index >= table.Paths.Length)
        {
            throw new InvalidDataException($"Entity path index {index} outside the list's table of {table.Paths.Length}.");
        }
        if (table.Loaded[index] != null)
        {
            return table.Loaded[index];
        }
        if (table.Inline[index] != null)
        {
            return Materialize(index);
        }
        if (string.IsNullOrEmpty(table.Paths[index]))
        {
            return null;
        }
        return table.Loaded[index] = LoadRef<Resource>(table.Paths[index]);
    }

    // True when the slot holds nothing at all, which is what a null reference
    // interns to. Distinct from a load FAILURE, which also resolves to null but
    // still names a path.
    private static bool IsNullRef(int index)
    {
        return _readPaths.Inline[index] == null && string.IsNullOrEmpty(_readPaths.Paths[index]);
    }

    // A resource BY VALUE. Nested references go back through the table, so a
    // shipped asset an inline resource points at is still stored as a path.
    //
    // Flat records only: a non-empty Array or Dictionary property is REFUSED
    // rather than guessed at. A resource with structure of its own has earned a
    // .tres of its own, and half-writing one is the silent data loss this path
    // exists to remove.
    private static void WriteInline(BinaryWriter w, WritePathTable table, Resource resource)
    {
        w.Write(resource.GetType().FullName ?? "");
        var names = new List<string>();
        var blobs = new List<byte[]>();
        var refs = new List<int>();
        foreach (Godot.Collections.Dictionary property in resource.GetPropertyList())
        {
            if (((PropertyUsageFlags)property["usage"].AsInt64() & PropertyUsageFlags.Storage) == 0)
            {
                continue;
            }
            string name = property["name"].AsString();
            // Engine bookkeeping. resource_path especially must not round-trip:
            // the value is stored here precisely because that path resolves to
            // nothing, and restoring it would re-register the rebuilt copy under
            // a path pointing at a document the build does not ship.
            if (name == "script" || name.StartsWith("resource_", StringComparison.Ordinal))
            {
                continue;
            }
            Variant value = resource.Get(name);
            if (value.VariantType == Variant.Type.Nil)
            {
                continue;
            }
            if (value.VariantType == Variant.Type.Object)
            {
                names.Add(name);
                blobs.Add(null);
                refs.Add(table.Intern(value.As<Resource>()));
                continue;
            }
            if (value.VariantType == Variant.Type.Array || value.VariantType == Variant.Type.Dictionary)
            {
                bool empty = value.VariantType == Variant.Type.Array
                    ? value.AsGodotArray().Count == 0 : value.AsGodotDictionary().Count == 0;
                if (!empty)
                {
                    GD.PushError($"EntitySerializer: '{resource.GetType().Name}.{name}' is a non-empty collection on a resource "
                        + $"with no shippable path ('{resource.ResourcePath}'), so it cannot be baked by value. Give that "
                        + "resource its own .tres. The field is being dropped.");
                }
                continue;
            }
            names.Add(name);
            blobs.Add(GD.VarToBytes(value));
            refs.Add(-1);
        }

        w.Write7BitEncodedInt(names.Count);
        for (int i = 0; i < names.Count; i++)
        {
            w.Write(names[i]);
            w.Write(refs[i] >= 0);
            if (refs[i] >= 0)
            {
                w.Write7BitEncodedInt(refs[i]);
                continue;
            }
            w.Write7BitEncodedInt(blobs[i].Length);
            w.Write(blobs[i]);
        }
    }

    private static InlineRecord ReadInline(BinaryReader r)
    {
        var record = new InlineRecord { TypeName = r.ReadString() };
        int count = r.Read7BitEncodedInt();
        record.Names = new string[count];
        record.Blobs = new byte[count][];
        record.Refs = new int[count];
        for (int i = 0; i < count; i++)
        {
            record.Names[i] = r.ReadString();
            if (r.ReadBoolean())
            {
                record.Refs[i] = r.Read7BitEncodedInt();
                continue;
            }
            record.Refs[i] = -1;
            record.Blobs[i] = r.ReadBytes(r.Read7BitEncodedInt());
        }
        return record;
    }

    // Rebuilt by C# type name rather than by attaching the script: a resource
    // the editor materializes as a bare Godot.Resource cannot be cast back to
    // the type whose field it is about to be assigned to. Registered in Loaded
    // BEFORE its fields are set, so a cycle between two inline resources ends.
    private static Resource Materialize(int index)
    {
        ReadPathTable table = _readPaths;
        InlineRecord record = table.Inline[index];
        Type type = Type.GetType(record.TypeName);
        if (type == null || Activator.CreateInstance(type) is not Resource resource)
        {
            GD.PushError($"EntitySerializer: no resource type '{record.TypeName}' to rebuild an inline reference as.");
            return null;
        }
        table.Loaded[index] = resource;
        for (int i = 0; i < record.Names.Length; i++)
        {
            resource.Set(record.Names[i], record.Refs[i] >= 0
                ? Variant.From(Resolve(record.Refs[i]))
                : GD.BytesToVar(record.Blobs[i]));
        }
        return resource;
    }

    // A resource embedded in another document (a SpeciesData's StatusEffectData,
    // an NPC appearance's MobPalette) has a "<file>::<id>" path, and GD.Load only
    // resolves that form from the resource cache. Loading the outer document
    // first registers its sub-resources, so the second load hits the cache.
    // Only reached for a document the build SHIPS — a sub-resource of the world's
    // authoring document is stored by value instead (WritePathTable.Intern).
    private static T LoadRef<T>(string path) where T : Resource
    {
        int sub = path.IndexOf("::", System.StringComparison.Ordinal);
        if (sub > 0)
        {
            GD.Load<Resource>(path.Substring(0, sub));
        }
        return GD.Load<T>(path);
    }

    // Weapon loadout (MobSimState.Weapons), stamped from SpeciesData.weapons at
    // spawn: count + each WeaponData resource path. Null/empty writes a 0 count
    // and reads back as null (a mob that never attacks).
    private static void WriteWeaponList(BinaryWriter w, Godot.Collections.Array<WeaponData> weapons)
    {
        int count = weapons?.Count ?? 0;
        w.Write(count);
        for (int i = 0; i < count; i++)
        {
            WriteResource(w, weapons[i]);
        }
    }

    private static Godot.Collections.Array<WeaponData> ReadWeaponList(BinaryReader r)
    {
        int count = r.ReadInt32();
        if (count <= 0)
        {
            return null;
        }
        var weapons = new Godot.Collections.Array<WeaponData>();
        for (int i = 0; i < count; i++)
        {
            weapons.Add(ReadResource<WeaponData>(r));
        }
        return weapons;
    }

    // A list of resource refs: count + each one's table index. Null/empty
    // writes a 0 count and reads back as null.
    private static void WriteResourceList<[MustBeVariant] T>(BinaryWriter w, Godot.Collections.Array<T> resources) where T : Resource
    {
        int count = resources?.Count ?? 0;
        w.Write(count);
        for (int i = 0; i < count; i++)
        {
            WriteResource(w, resources[i]);
        }
    }

    private static Godot.Collections.Array<T> ReadResourceList<[MustBeVariant] T>(BinaryReader r) where T : Resource
    {
        int count = r.ReadInt32();
        if (count <= 0)
        {
            return null;
        }
        var resources = new Godot.Collections.Array<T>();
        for (int i = 0; i < count; i++)
        {
            resources.Add(ReadResource<T>(r));
        }
        return resources;
    }

    // Per-instance descriptor status effects (MobSimState.StatusEffects): count +
    // each StatusEffectData resource path. Null/empty writes a 0 count and reads
    // back as null.
    private static void WriteStatusEffectList(BinaryWriter w, Godot.Collections.Array<StatusEffectData> effects)
    {
        int count = effects?.Count ?? 0;
        w.Write(count);
        for (int i = 0; i < count; i++)
        {
            WriteResource(w, effects[i]);
        }
    }

    private static Godot.Collections.Array<StatusEffectData> ReadStatusEffectList(BinaryReader r)
    {
        int count = r.ReadInt32();
        if (count <= 0)
        {
            return null;
        }
        var effects = new Godot.Collections.Array<StatusEffectData>();
        for (int i = 0; i < count; i++)
        {
            effects.Add(ReadResource<StatusEffectData>(r));
        }
        return effects;
    }

    // ItemState wire format: ItemData resource path + the base ItemState fields,
    // then the item's status-effect instances and buildup meters (a Wet or Dirty
    // instance is re-armed from its meter, never stored), its boon menu, and its subclass
    // state (length-prefixed, see ItemState.WriteSubclassState).
    // The stack's units are stored as spoil cohorts — a count and each cohort's
    // (units, spoilAtClock) pair — so per-batch spoilage survives save/load; then
    // cooldownExpireMs, cooldownDurationMs, touched, level.
    private static void WriteItemState(BinaryWriter w, ItemState item)
    {
        if (item == null || item.data == null)
        {
            WriteResource(w, null);
            return;
        }
        WriteResource(w, item.data);
        w.Write(item.CohortCount);
        for (int i = 0; i < item.CohortCount; i++)
        {
            item.GetCohort(i, out int count, out double spoilAtClock);
            w.Write(count);
            w.Write(spoilAtClock);
        }
        w.Write(item.cooldownExpireMs);
        w.Write(item.cooldownDurationMs);
        w.Write(item.touched);
        w.Write(item.level);
        WriteStatusEffects(w, item.statusEffects.EnumerateUnmetered());
        WriteBuildups(w, item.statusEffects.EnumerateBuildupsForSave());
        w.Write(item.possibleBoons.Count);
        foreach (BoonData boon in item.possibleBoons)
        {
            WriteResource(w, boon);
        }
        using var sub = new MemoryStream();
        using (var sw = new BinaryWriter(sub, Encoding.UTF8, leaveOpen: true))
        {
            item.WriteSubclassState(sw);
        }
        w.Write7BitEncodedInt((int)sub.Length);
        w.Write(sub.GetBuffer(), 0, (int)sub.Length);
    }

    private static ItemState ReadItemState(BinaryReader r)
    {
        // An absent item writes the null reference and nothing else, so the
        // trailing fields are only there when the reference names something.
        int slot = r.Read7BitEncodedInt();
        if (IsNullRef(slot))
        {
            return null;
        }
        // Read all trailing fields unconditionally to keep the stream aligned
        // even if the resource itself has been renamed/removed since the file
        // was written — a missing item silently drops the slot, but the
        // following entries still parse correctly.
        var data = Resolve(slot) as ItemData;
        int cohortCount = r.ReadInt32();
        var cohorts = new (int count, double spoilAtClock)[System.Math.Max(0, cohortCount)];
        for (int i = 0; i < cohortCount; i++)
        {
            cohorts[i] = (r.ReadInt32(), r.ReadDouble());
        }
        ulong cooldownExpireMs = r.ReadUInt64();
        ulong cooldownDurationMs = r.ReadUInt64();
        bool touched = r.ReadBoolean();
        int level = r.ReadInt32();
        List<StatusEffectRecord> effects = ReadStatusEffects(r);
        List<(StatusEffectData data, float amount)> buildups = ReadBuildups(r);
        var boons = new List<BoonData>();
        int boonCount = r.ReadInt32();
        for (int i = 0; i < boonCount; i++)
        {
            if (ReadResource<BoonData>(r) is BoonData boon)
            {
                boons.Add(boon);
            }
        }
        byte[] subclassState = r.ReadBytes(r.Read7BitEncodedInt());
        if (data == null)
        {
            return null;
        }
        ItemState state = data.CreateState();
        // Rebuild the ledger from the persisted cohorts (AddUnits merges same-day
        // entries, so the stack matches what was written).
        state.ClearCohorts();
        for (int i = 0; i < cohorts.Length; i++)
        {
            state.AddUnits(cohorts[i].count, cohorts[i].spoilAtClock);
        }
        state.cooldownExpireMs = cooldownExpireMs;
        state.cooldownDurationMs = cooldownDurationMs;
        state.touched = touched;
        state.level = level;
        state.statusEffects.RestoreBuildups(buildups);
        foreach (StatusEffectRecord effect in effects)
        {
            effect.AddTo(state.statusEffects);
        }
        state.possibleBoons.AddRange(boons);
        if (subclassState.Length > 0)
        {
            using var sr = new BinaryReader(new MemoryStream(subclassState));
            state.ReadSubclassState(sr);
        }
        return state;
    }

    // One status-effect instance as the wire stores it: what Add needs to rebuild
    // it, plus a sunrise cutoff and its clock deadline. A millisecond timer is
    // NOT stored - Add re-arms it from the load, so a Timed effect restarts its
    // full window - but a clock deadline is absolute and comes back exactly as
    // written.
    public readonly record struct StatusEffectRecord(StatusEffectData Data, int Level, EUpgradeSlot AppliedSlot,
        float Potency, HazardProfileData Hazard, EWeaponModScope Scope, int ChargeIndex, bool EndsAtDawn, double ExpireClockDays)
    {
        public static StatusEffectRecord From(StatusEffectState state)
        {
            return new StatusEffectRecord(state.data, state.level, state.appliedUpgradeSlot, state.potency,
                state.hazardProfile, state.weaponModScope, state.weaponModChargeIndex, state.endsAtDawn, state.expireClockDays);
        }

        public StatusEffectState AddTo(StatusEffectController controller)
        {
            StatusEffectState state = controller.Add(Data, Level, AppliedSlot, Potency, Hazard, EndsAtDawn);
            if (state != null)
            {
                state.weaponModScope = Scope;
                state.weaponModChargeIndex = ChargeIndex;
                if (ExpireClockDays != 0.0)
                {
                    state.expireClockDays = ExpireClockDays;
                }
            }
            return state;
        }
    }

    // Status-effect instances, under the shared-table rule of WriteRef. A record
    // whose StatusEffectData no longer resolves is dropped on read.
    public static void WriteStatusEffects(BinaryWriter w, IEnumerable<StatusEffectState> states)
    {
        var kept = new List<StatusEffectState>();
        foreach (StatusEffectState state in states)
        {
            if (state?.data != null)
            {
                kept.Add(state);
            }
        }
        w.Write(kept.Count);
        foreach (StatusEffectState state in kept)
        {
            WriteResource(w, state.data);
            w.Write(state.level);
            w.Write((int)state.appliedUpgradeSlot);
            w.Write(state.potency);
            WriteResource(w, state.hazardProfile);
            w.Write((int)state.weaponModScope);
            w.Write(state.weaponModChargeIndex);
            w.Write(state.endsAtDawn);
            w.Write(state.expireClockDays);
        }
    }

    public static List<StatusEffectRecord> ReadStatusEffects(BinaryReader r)
    {
        int count = r.ReadInt32();
        var records = new List<StatusEffectRecord>(count);
        for (int i = 0; i < count; i++)
        {
            var data = ReadResource<StatusEffectData>(r);
            int level = r.ReadInt32();
            var slot = (EUpgradeSlot)r.ReadInt32();
            float potency = r.ReadSingle();
            var hazard = ReadResource<HazardProfileData>(r);
            var scope = (EWeaponModScope)r.ReadInt32();
            int chargeIndex = r.ReadInt32();
            bool endsAtDawn = r.ReadBoolean();
            double expireClockDays = r.ReadDouble();
            if (data != null)
            {
                records.Add(new StatusEffectRecord(data, level, slot, potency, hazard, scope, chargeIndex, endsAtDawn, expireClockDays));
            }
        }
        return records;
    }

    // Buildup meters, under the same rule. The instance a meter armed is not
    // written: RestoreBuildups re-arms it.
    public static void WriteBuildups(BinaryWriter w, IEnumerable<(StatusEffectData data, float amount)> buildups)
    {
        var kept = new List<(StatusEffectData data, float amount)>(buildups);
        w.Write(kept.Count);
        foreach ((StatusEffectData data, float amount) in kept)
        {
            WriteResource(w, data);
            w.Write(amount);
        }
    }

    public static List<(StatusEffectData data, float amount)> ReadBuildups(BinaryReader r)
    {
        int count = r.ReadInt32();
        var buildups = new List<(StatusEffectData data, float amount)>(count);
        for (int i = 0; i < count; i++)
        {
            var data = ReadResource<StatusEffectData>(r);
            float amount = r.ReadSingle();
            if (data != null)
            {
                buildups.Add((data, amount));
            }
        }
        return buildups;
    }

    // The head's timing, then each job: a repair's gear or a craft's item and
    // count, its hours, and what it was paid with; last, the completion stash.
    private static void WriteCraftQueue(BinaryWriter w, CraftQueue queue)
    {
        w.Write(queue.HeadStartedAtClock);
        w.Write(queue.Count);
        for (int i = 0; i < queue.Count; i++)
        {
            CraftJob job = queue.Jobs[i];
            w.Write(job.IsRepair);
            if (job.IsRepair)
            {
                WriteItemState(w, job.gear);
            }
            else
            {
                WriteResource(w, job.made);
                w.Write(job.count);
            }
            w.Write(job.hours);
            w.Write(job.paid.Count);
            for (int p = 0; p < job.paid.Count; p++)
            {
                WriteResource(w, job.paid[p].item);
                w.Write(job.paid[p].count);
            }
        }
        WriteItemList(w, queue.Completed);
    }

    private static void ReadCraftQueue(BinaryReader r, CraftQueue queue)
    {
        queue.HeadStartedAtClock = r.ReadDouble();
        int count = r.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            var job = new CraftJob();
            if (r.ReadBoolean())
            {
                job.gear = ReadItemState(r) as GearState;
            }
            else
            {
                job.made = ReadResource<ItemData>(r);
                job.count = r.ReadInt32();
            }
            job.hours = r.ReadDouble();
            int paidCount = r.ReadInt32();
            for (int p = 0; p < paidCount; p++)
            {
                ItemData item = ReadResource<ItemData>(r);
                int units = r.ReadInt32();
                if (item != null)
                {
                    job.paid.Add(new SpentItem(item, units));
                }
            }
            if (job.gear != null || job.made != null)
            {
                queue.Restore(job);
            }
        }
        foreach (ItemState item in ReadItemList(r))
        {
            if (item != null)
            {
                queue.AddCompleted(item);
            }
        }
    }

    private static void WriteItemList(BinaryWriter w, IReadOnlyList<ItemState> items)
    {
        int count = items?.Count ?? 0;
        w.Write(count);
        for (int i = 0; i < count; i++)
        {
            WriteItemState(w, items[i]);
        }
    }

    private static List<ItemState> ReadItemList(BinaryReader r)
    {
        int count = r.ReadInt32();
        var list = new List<ItemState>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(ReadItemState(r));
        }
        return list;
    }
}
