using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Godot;

// Packed world file format. Per-chunk addressable so a future streaming
// loader can seek to a single chunk without changing the format.
//
// Layout:
//   Header
//     magic        : 4 bytes "HIKE"
//     version      : uint32
//     min          : Vector3I (3 * int32 = 12 bytes)
//     max          : Vector3I (12 bytes)
//     spawn        : Vector3  (3 * float32 = 12 bytes)
//     simDataPath  : length-prefixed string (resource path, may be empty)
//     startPath    : length-prefixed string (resource path, may be empty)
//     zoneCount  : uint32
//     zones      : zoneCount entries
//       dataPath        : length-prefixed string (ZoneData resource path)
//       windDirection   : Vector3 (12 bytes)
//       elevation       : float32 (4 bytes)
//     regionCount : uint32
//     regions     : regionCount entries
//       dataPath        : length-prefixed string (RegionData resource path;
//                         empty string for border slots)
//     pois, treasures : two name -> position tables, each a uint32 count then
//                       (length-prefixed name, Vector3) per entry, name order
//     persistentEntities : EntitySerializer entity list (non-chunked globals —
//                          the player's companion)
//     chunkCount   : uint32
//   Index : chunkCount entries
//     coord        : Vector3I (12 bytes)
//     offset       : uint64    // absolute byte offset of this chunk's payload
//     length       : uint32    // payload length in bytes
//   Payload : concatenated chunk blobs (see ChunkSerializer)
public static class WorldFile
{
    public const string FILE_EXTENSION = "hike";

    public const uint MAGIC = 0x454B4948; // 'HIKE' little-endian
    // v5: chunk payload gained a per-voxel Shape byte (SharpAxes) channel between
    //     Voxels and Sunlight, plus a fog-density byte array after Sunlight.
    // v6: chunk payload appended a per-voxel TerrainId byte (index into the
    //     world's TerrainData[]) after fog-density, before entities.
    // v7: chunk payload appended a per-voxel OverlayId byte after TerrainId.
    // v8: chunk payload appended per-voxel DetailGroup + DetailStrength bytes
    //     after OverlayId — painted detail-sprite scatter (grass/flowers/etc).
    // v9: header gained a zones table (data path + windDirection + elevation
    //     per zone); chunk payload appended a 1-byte ZoneIndex selecting
    //     a zone from that table.
    // v10: chunk payload appended a coarse windFactor subgrid (4³ bytes per
    //      chunk) before zoneIndex — drives the wind_map 3D shader global,
    //      damps water/foliage/audio in caves and indoors.
    // v11: chunk payload appended a coarse envTag subgrid (4³ bytes per
    //      chunk, EnvironmentTag enum) after windFactor, before zoneIndex
    //      — drives audio reverb-bus blending and outdoor-layer attenuation.
    // v12: Mob entity payload appended a SpawnAtNight bool (after
    //      InitialBehavior) — surface goblins are flagged so their nodes only
    //      activate when the chunk loads at night.
    // v13: Torch entity payload appended an AutoLightAtNight bool (after
    //      Active) — surface campfires are flagged so they ignite when their
    //      chunk activates after dark.
    // v14: Chest entity payload appended a SpawnAtNight bool (after Active) —
    //      campfire-encampment chests are flagged so they only materialize when
    //      the chunk activates after dark.
    // v15: header gained a regions table (RegionData resource path per region);
    //      chunk payload appended a 1-byte RegionIndex selecting an entry from
    //      that table after ZoneIndex. Regions are an independent top-level
    //      subdivision from zones — a single named region can span multiple
    //      biomes, and the zone field used to double as the region anchor.
    // v16: chunk payload appended two coarse current subgrids (4³ bytes each:
    //      currentX then currentZ) between envTag and zoneIndex — drives the
    //      water_current_map 3D shader global, advecting ripple normals on
    //      the water surface to visualize streams/rivers/tidal flow.
    // v17: chunk payload appended three coarse wind-velocity subgrids
    //      (4³ bytes each: windVelocityX, Y, Z) after currentZ. Stored as
    //      the RGB channels of the existing wind_map texture (alpha kept
    //      as WindFactor) so per-cell air currents can flow through caves,
    //      mountain passes, and other authored regions instead of the
    //      whole world sharing a single global wind_dir.
    // v18: Mob entity payload appended persistent villager state
    //      (WillTrade, Loyalty, Conversation, Inventory[], LoyaltyGifts[],
    //      GiftCounts{}) after Language so a villager's per-instance stock
    //      and accumulated relationship state survive save/load. Chest
    //      entity payload appended a Contents item-list after LootItems —
    //      the live ItemState inventory used by stash-style chests.
    // v19: Mob entity payload dropped the four stun fields (Stun, Stunned,
    //      StunRecoverMs, StunRechargeStartMs) — dizziness is now expressed
    //      as a normal status effect fed by buildup, and status effects
    //      aren't persisted (same as poison / wet). Mobs saved in the dizzy
    //      state load awake; their dizzy buildup meter resets to zero.
    // v20: Mob and Chest entity payloads replaced the SpawnAtNight bool with a
    //      1-byte ESpawnConditions bitmask (Day/Night/Clear), so spawns can be
    //      gated on time-of-day AND weather (e.g. sparrows spawn Day | Clear).
    // v21: Prop entity payload appended a RotationY float (after the legacy
    //      PickedUp byte) so WorldGen's per-tree random Y rotation round-trips
    //      through .hike export/import instead of collapsing back to 0 on load.
    // v22: Mob entity payload appended an Elite bool + EliteStatusEffect resource
    //      ref (after GiftCounts) — elite mobs render 25% larger and carry a
    //      signature status effect drawn at spawn from their zone's pool.
    // v23: header gained a persistent-entities section (an EntitySerializer entity
    //      list) after the regions table, before chunkCount. These are non-chunked
    //      always-resident entities — the player's companion — that are owned
    //      globally rather than filed under a chunk, so chunk eviction can't
    //      destroy them. Written/read with the same EntitySerializer as chunk
    //      entity lists.
    // v24: Mob entity payload appended per-instance MobDescriptor overrides — a
    //      MobPalette resource ref + held-weapon PackedScene ref + EHand byte
    //      (after StayCommanded) — so composed biome variants (desert/swamp
    //      goblins) keep their recolor and weapon across save/load instead of
    //      reverting to the base species.
    // v25: Mob entity payload dropped the per-elite EliteStatusEffect resource ref
    //      (the zone-pool signature is retired — elites are now authored as
    //      dedicated *_elite.tres MobDescriptors) and appended two per-instance
    //      MobDescriptor fields after Weapons: a status-effect list
    //      (StatusEffectData resource refs) — buffs/auras applied to every spawn
    //      regardless of Elite, where an elite's signature now lives — then a HUD
    //      badge icon (Texture2D resource ref, may be null). So a composed mob
    //      keeps its effects and badge across save/load.
    // v26: Mob entity payload appended a per-elite crown scene override
    //      (EliteMobDescriptor.crownScene, PackedScene ref, may be null) after the
    //      badge — so an elite that authors its own crown keeps it across
    //      save/load instead of reverting to the shared SimData.EliteCrownScene.
    // v27: Campfire entity payload dropped the AutoLightAtNight bool — campfires
    //      now spawn unlit (except the party spawn fire) and are lit by the
    //      player, with lighting one dousing all others (only one lit at a time).
    // v28: Mob entity payload appended a difficulty tier int (MobSimState.Level,
    //      from MobDescriptor.level + the worldgen level field) after the recruit
    //      template — scales health/armor/damage by the per-level curve, shown as HUD pips.
    // v29: Day-count time model — the day/night clock pauses at midnight and only
    //      a sleep advances to sunrise. Dawn deadlines moved from a wall-clock
    //      (GameTimeMs) projection to a day number: ForgeSimState.ReactivateMs
    //      (ulong) → ReactivateDay (int); ItemState.removeTimeMs (ulong) →
    //      removeOnDay (int) in the item wire format.
    // v30: Regrow deadlines unified onto RegrowSimState.RegrowDay. BerryTree
    //      payload replaced its terminal Picked (bool) with RegrowDay (int) —
    //      bushes now regrow after an authored number of days instead of staying
    //      bare forever. New ForageSpawner entity (tag 20): pos + scene + item +
    //      RegrowDays + RegrowDay — a persistent anchor that regrows scattered
    //      pickups (mushrooms). Forge/Fountain fields renamed to RegrowDay (same
    //      int wire, no layout change).
    // v31: ItemState wire format stores spoil cohorts instead of one stackCount +
    //      removeOnDay pair — a cohort count followed by each (units, removeOnDay)
    //      so per-batch food spoilage persists. A same-kind stack now shows as one
    //      inventory pile regardless of acquisition day and consumes oldest-first.
    // v32: Fire/spike traps serialize a baked environment Level (int) — FireTrap
    //      after its phase offset, Trap after Disarmed — so their damage + status
    //      potency scale with the zone they sit in.
    // v33: BuriedSpot serializes a per-instance TreasureName (string) so a
    //      worldgen-placed treasure can be pointed at by a treasure map by name.
    // v34: every EntitySerializer entity list is now prefixed by a resource-path
    //      table, and entities reference scenes / resources by 7-bit-encoded
    //      index into it instead of repeating the path string. One table for the
    //      whole file, written into the header before the persistent-entity list
    //      (chunk reads pass Header.PathTable to ChunkSerializer.Read). Also
    //      collapses the per-entity GD.Load to one per distinct path.
    // v36: new Roof entity (tag 22): pos + RoofStyleData ref + sizeX/sizeZ
    //      (float) + seam-axis byte + slope degrees. The editor's Roofs tool
    //      drag-authors these; the mesh is regenerated from the dimensions at
    //      spawn, so there is no scene ref in the payload.
    // v37: Roof entity payload appended a per-instance `broken` float (0..1).
    //      How derelict a roof is moved off RoofStyleData so one hut can be
    //      falling apart beside an intact one of the same material; the style
    //      keeps only the hole size and edge raggedness.
    // v38: Roof entity payload appended a form byte — gable (the original shape)
    //      or hip, whose ends slope in to the seam at the side pitch instead of
    //      standing as vertical gable walls, so a square footprint peaks at a
    //      point. Hips take the eave overhang on all four edges and oversail
    //      nothing, so `rakeOverhang` is now gable-only.
    // v39: every entity payload appended a variant pool tag (interned through
    //      the shared string table, so ~1 byte each). Subscene stamping reads it
    //      to decide whether an entity spawns; it rides into the world file so
    //      the editor can round-trip a scene through a live WorldState without
    //      dropping it.
    // v41: Trap and FireTrap payloads dropped their baked environment-tier `Level`
    //      int. Traps carry no level of their own — they read as identical wherever
    //      they sit, so their damage is sized to the victim (DamageData.hazardProfile)
    //      rather than to the zone.
    // v42: the per-voxel byte is a BlockData.blockId, not a VoxelType. Same
    //      width, different meaning — v41 and earlier cannot be read.
    // v43: new Waterfall entity tag — the voxel columns a cascade's sheet hangs
    //      in, so the ribbon can be skinned at spawn. The drop stays air.
    // v44: chunks append an optional per-voxel overlay FACE mask — a present
    //      flag, then the block only when a chunk actually carries one. Says
    //      which of a voxel's six faces its overlay dresses, so ivy (and the
    //      climbability that rides on it) can sit on one wall of a corner.
    // v45: the Waterfall payload carries the LIP the water pours over (the water
    //      surface above and below, plus the metre-wide steps of the edge and
    //      the direction each pours in) instead of the columns of v43. The sheet
    //      is swept off that edge as a jet; the columns described where water
    //      would STAND if the drop were filled, which is a slab, not a fall.
    // v46: the header records the KIT PALETTE this world was baked against, as
    //      the resource path of each slot. Every ChunkState.TerrainId byte is an
    //      index into that table, and until now nothing in the file named it —
    //      so reordering the palette (which was itself derived from the zone
    //      list, and therefore moved whenever a zone was added) silently
    //      re-textured every world already baked. The bytes stay valid, they
    //      just mean a different terrain, which is exactly the failure a version
    //      number cannot catch. Main.LoadWorldFromFile compares and refuses.
    //      Slots APPENDED after the bake are fine and deliberately accepted.
    // v47: the DETAIL palette's slots are recorded the same way. DetailGroup
    //      bytes index it 1-based, and it is derived from the terrains'
    //      defaultDetail — so repointing one terrain's detail moves that table
    //      without moving the terrain palette, which the v46 check would pass.
    // v49: named points of interest. Worldgen resolves them from authored zone
    //      data and nothing recomputes them on load, so every POI was lost
    //      through a .hike or worldgen-cache round trip — which is every run
    //      but a cache MISS.
    // v50: StartContentPath names a WorldStartData rather than the WorldGenData
    //      that used to own the same three fields. Same field, same position,
    //      different payload TYPE — so a v49 file passes the version gate and
    //      then throws an InvalidCastException out of the middle of the load.
    //      A payload's type is as much the format as its layout is.
    // v51: every resource reference in an entity payload is a ref-table slot,
    //      and a slot can hold the resource's VALUE instead of a path. A
    //      sub-resource of the painter's placements.tres has a path nothing but
    //      the painter can resolve, so a baked world referencing one loaded it as
    //      a silent null in any build that (correctly) did not ship the authoring
    //      document. The weapon, status-effect and item-state lists also stopped
    //      spelling their references out as bare path strings.
    // v52: coiled ropes (Tag.CoiledRope). A new entity tag, so a v51 file's
    //      entity stream is readable only up to the first one.
    // v53: every entity's common trailing fields gained a uniform Scale float
    //      (after the pool tag), so a placement can vary a prop's size without
    //      a scene per size. The world-map prop fill is what writes it.
    // v54: chunks carry their baked mantleable ledge lips (ChunkState.ClimbLips).
    //      The mesher used to re-derive them per build from voxels alone, which
    //      could not see the props standing on a ledge; the answer is now decided
    //      once, by the producer, where the entities exist.
    // v55: MobDescriptor is gone — a spawn source names a SpeciesData directly
    //      and carries the elite signature itself (MobSpawnEntry.species /
    //      .elite). No payload changed, but a placement's forked spawn entry is
    //      stored BY VALUE with its property NAMES (see EntitySerializer
    //      .WriteInline), and `descriptor` / `levelOverride` are no longer among
    //      them. The descriptor .tres a stored path ref pointed at are deleted too.
    // v56: named buried treasures (WorldState.TreasureSpots) ride in the header
    //      beside the POIs. They were re-registered by each BuriedSpot as it
    //      streamed in, so a treasure map for anywhere out of streaming range
    //      charted nothing — and was used up doing it. The BuriedSpot payload
    //      also carries its contents (item, count, payload entry) and names a
    //      BuriedSpotStyleData where it named a BuriedSpotData.
    // v57: the ItemState wire format carries the item's status-effect instances
    //      (weapon mods, forge enchantments), its boon menu, and its subclass
    //      state (weapon ammo, lantern lit + fuel). A modded item in a chest used
    //      to come back plain.
    // v58: wells and cauldrons are Fountains. The Well tag is gone, and the
    //      Fountain payload carries its drink (ItemEffect refs), cooldown days and
    //      enabling script variable, where the effect used to be baked into the scene.
    // v59: the header carries a BakeId, fresh on every write — the identity a
    //      save game checks its world against (SaveGame, WorldOrigin).
    // v60: the Mob payload carries VitalsFinalized, distinguishing a mob whose
    //      Health/Armor are a composed (possibly wounded) pool from one still
    //      holding the raw base vitals worldgen baked. Baked elites used to load
    //      at their base pool against a cap that counted the elite MaxHealth buff.
    // v61: every entity carries trailing script fields — the author's name for
    //      it and a disabled gate (a Bool script variable + which value disables
    //      it), stamped from the placement by SpawnEntryData.Spawn. The Fountain
    //      payload drops its own enabling variable, which the gate replaces.
    // v62: a status-effect instance carries its UntilSunrise deadline day, and
    //      the ItemState wire format drops the whole-item removeOnDay nothing set.
    // v63: every in-world deadline is an absolute WorldClockDays (double) rather
    //      than a day number — a status effect's expiry, each spoil cohort, and
    //      the regrow deadline of berry trees, forges, fountains and forage
    //      spawners. The Forge payload gains its use count (Uses), which seeds
    //      its offer in place of the day.
    // v64: a lantern's subclass state is its fuel alone — lit is no longer
    //      stored, because a lantern is lit exactly while it is equipped.
    // v65: a chest's payload is its Contents item list alone — the separate
    //      item-path + count loot recipe is gone, so chest loot carries its full
    //      ItemState (a lantern's fuel, mods, level). The Loot payload carries
    //      its composed ItemState (null for a plain drop).
    // v66: a chest's payload carried its lock (a LockData ref).
    // v67: ...and no longer does — a chest's lock is its scene's.
    // v68: a chest's payload carries its rigged trap (a RiggedTrapData ref,
    //      empty when untrapped) between its spawn conditions and its contents.
    // v69: a mob's outfit mesh-name list is replaced by its NpcAppearanceData
    //      ref.
    // v70: a lantern carries no subclass state — its oil is the carrier's.
    // v71: a mob's stored loot is its carried loot alone — the body's drops are a
    //      ranged roll made at death.
    // v72: every entity carries a trailing discovered flag (EntitySimState
    //      .Discovered), so a perceived Discoverable stays seen across streaming.
    // v73: props and berry trees carry a BreakState (broken flag, then the
    //      restore deadlines while broken). A prop's flag took the byte that was
    //      its always-false legacy PickedUp flag.
    // v74: a torch's payload dropped its AutoLightAtNight bool — a torch or
    //      lamp is lit until doused.
    // v75: the coiled rope became a ladder kit (Tag.LadderKit, same slot and
    //      payload) and its scene moved, so a v74 file names a scene that is gone.
    // v76: a door's payload carries its lock (a LockData ref, empty when
    //      unlocked) after its Active flag.
    // v77: a mob's payload carries RespawnsOnRest after Alive (an NPC stays
    //      dead through a rest); Bed / Cookpot / Stash tags added, Tent removed.
    // v78: an item's subclass state leads with gear durability (GearState), and
    //      a weapon's adds the magazine capacity wear has cost it after its ammo.
    // v79: a hotbar tool (ToolData — the shovel) is gear, so its item state
    //      writes durability.
    // v80: a weapon's item state is gear durability alone — ammo is carried as
    //      AmmoData items now, not a magazine on the weapon.
    // v81: CraftingStation tag added.
    // v82: a cookpot's payload carries its meal (a MealData ref, empty when
    //      none) and the WorldClockDays it goes off at, after Lit.
    // v83: a crafting station's payload carries its craft queue (CraftQueue).
    // v84: a mob's payload carries PlacedDead after Alive.
    // v85: every authored item is a full item state — a mob's carried loot and
    //      loyalty gifts, a buried spot's contents and a forage spawner's
    //      template item (gifts also carry their language fields inline).
    // v86: header gained a habitats table (HabitatData resource path per
    //      habitat) after regions; chunk payload gained a 1-byte HabitatIndex
    //      (1-based, 0 = none) after RegionIndex. Fairy chance and the loot
    //      breakables/creatures give up moved off ZoneData onto HabitatData.
    // v87: a knowledge stone's and a loyalty gift's language int (component
    //      flags) is a lesson number plus a float percent (LanguageData).
    // v88: a signpost's and a knowledge stone's language + text are one
    //      InscriptionData reference.
    // v89: a weapon's and an armor piece's item state carries its rune
    //      inscription (RuneInscription) after gear durability; a rune bone's
    //      carries its species and rune position (RuneBoneState).
    // v90: Trigger tag added (TriggerSimState: box, actors, repeat, enter/exit
    //      variable + actions, fired flags); a mob's payload carries
    //      ScriptFollowing and Hidden after PlacedDead.
    // v91: a mob's payload carries Invulnerable after Hidden.
    // v92: KnowledgeStone tag becomes KnowledgeSource; after the lesson and
    //      percent it carries its `teaches` concept list (count + refs).
    // v93: a knowledge source carries no lesson / percent (its inscription is
    //      the lesson); a loyalty gift carries no language fields.
    // v94: every entity's common trailer ends with its placement's hooks
    //      (event, once, fired, resolved commands).
    // v95: BombWall tag added (BombWallSimState: scene, crack surface, broken
    //      flag, world cells); EEntityEvent gains Break.
    // v96: every entity's common trailer carries a Disabled bool in place of
    //      its disabled variable + EDisabledWhen; the header carries the painted
    //      document a world was baked from and a hash of its files, after BakeId.
    // v97: an item carries its buildup meters after its status effects, and no
    //      longer the instances those meters armed.
    // v98: a chunk's RegionIndex is 1-based, 0 = no region.
    // v99: a Mob carries SeenByPlayer after Hidden.
    // v100: a Cookpot carries MealSatiation after MealGoneAtClock.
    // v101: a Mob ends with its nest state (flag, brood count, spawn deadline).
    // v102: a Mob carries its WantedItems after RecruitTemplate.
    // v103: a status-effect instance carries EndsAtDawn before its clock deadline.
    // v104: a CraftingStation carries Lit before its craft queue.
    // v105: a Campfire carries its craft queue after Active.
    // v106: the Cookpot tag is gone; a cookpot is a CraftingStation.
    // v107: a Campfire carries its Services after Active.
    // v108: a Campfire's Services lost the Sleep bit; a v107 file still sets it.
    // v109: the Campfire and CraftingStation tags are one CampStation: Lit,
    //      Services, HazardRadius, craft queue.
    // v110: a Bed carries HasWater after its scene.
    // v111: a craft queue lost HeadBlocked and ends with its completion stash.
    // v112: the Stash tag is gone; a stash is a CampStation. A CampStation carries
    //      its one Service, HasFire, Lit, Standalone, CampsiteId and HazardRadius,
    //      and its craft queue moved to the new Campsite, beside a stash.
    // v113: a Campsite carries its StashCapacity, and its stash only when it has one.
    // v114: a Bed no longer carries HasWater — its campsite's water sources decide.
    // v115: a Bed is a camp station and carries Standalone and CampsiteId; a
    //      Campsite carries HasWater after its StashCapacity.
    // v116: header gained the spawn-set table (SpawnListData path per set) and
    //      the mob level cap after habitats; a chunk payload ends with its
    //      SpawnSpots.
    public const uint VERSION = 116;

    public struct IndexEntry
    {
        public Vector3I Coord;
        public ulong Offset;
        public uint Length;
    }

    public struct ZoneEntry
    {
        public string DataPath;
        public Vector3 WindDirection;
        public float Elevation;
    }

    public struct RegionEntry
    {
        public string DataPath;
    }

    public struct Header
    {
        public Vector3I Min;
        public Vector3I Max;
        public Vector3 Spawn;
        public string SimDataPath;

        // Resource path of the WorldGenData whose scriptData / startingParty /
        // initialKnowledge this world starts a run with. Empty on a world baked
        // without one; the loader then leaves WorldState's defaults alone.
        public string StartContentPath;
        public ZoneEntry[] Zones;
        public RegionEntry[] Regions;
        // HabitatData resource path per habitat; ChunkState.HabitatIndex - 1
        // indexes it. See VERSION v86.
        public string[] Habitats;
        // SpawnListData resource path per set; SpawnSpot.SetSlot - 1 indexes it.
        public string[] SpawnSets;
        public int MobLevelCap;
        // Named points of interest baked with the world — see VERSION v49.
        public Dictionary<string, Vector3> PointsOfInterest;
        // Named buried treasures still in the ground — see VERSION v56.
        public Dictionary<string, Vector3> TreasureSpots;
        // Resource path per terrain-palette slot, in slot order — what every
        // TerrainId byte in this file indexes. See VERSION v46.
        public string[] TerrainSlots;
        // The same for the detail palette, which DetailGroup bytes index
        // 1-based. Recorded separately because it is derived from the terrains'
        // defaultDetail and so can move without the terrain palette moving.
        public string[] DetailSlots;
        // Shared by every entity list in the file. Chunk reads must pass it to
        // ChunkSerializer.Read or their path indices resolve against nothing.
        public EntitySerializer.ReadPathTable PathTable;
        public List<EntitySimState> PersistentEntities;
        public uint ChunkCount;
        // Fresh on every Write: two bakes of the same document differ here.
        public string BakeId;
        // The painted document (WorldMapData path) this world was baked from and
        // WorldMapData.HashDocument of its files then. Empty for a generated
        // world. Lets a dev load warn that the document has moved on.
        public string SourceDocument;
        public string SourceDocumentHash;
    }

    // Writes every chunk in `worldState` to `path`. Used by the world_export
    // CVar to convert a procedurally-generated WorldState into a file.
    public static void Write(string path, WorldState worldState)
    {
        string osPath = ProjectSettings.GlobalizePath(path);
        string dir = Path.GetDirectoryName(osPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Stable ordering keeps file output deterministic for diffing/testing.
        var coords = new List<Vector3I>(worldState._chunks.Keys);
        coords.Sort((a, b) =>
        {
            int c = a.X.CompareTo(b.X);
            if (c != 0) { return c; }
            c = a.Y.CompareTo(b.Y);
            if (c != 0) { return c; }
            return a.Z.CompareTo(b.Z);
        });

        // Serialize each chunk's blob into a buffer first so we know its length
        // before writing the index. Memory cost is bounded by total world size
        // and this is an offline export tool, not a hot path.
        //
        // The buffering is also what lets one resource-path table cover the whole
        // file: interning isn't complete until the last chunk is serialized, and
        // the table has to land in the header ahead of them all.
        EntitySerializer.WritePathTable pathTable = EntitySerializer.BeginSharedWrite(worldState.AuthoringDocument);
        var blobs = new List<byte[]>(coords.Count);
        byte[] persistentBlob;
        try
        {
            foreach (Vector3I coord in coords)
            {
                ChunkState chunk = worldState._chunks[coord];
                List<EntitySimState> entities = worldState.GetEntities(coord);
                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
                ChunkSerializer.Write(bw, chunk, entities);
                bw.Flush();
                blobs.Add(ms.ToArray());
            }

            using var pms = new MemoryStream();
            using (var pbw = new BinaryWriter(pms, Encoding.UTF8, leaveOpen: true))
            {
                EntitySerializer.WriteList(pbw, worldState.PersistentEntities);
            }
            persistentBlob = pms.ToArray();
        }
        finally
        {
            EntitySerializer.EndSharedWrite();
        }

        // Written beside the target and renamed over it, so a bake killed mid-
        // write (the painter restarts its bake process on every save) or a
        // failed write never leaves a truncated world where the last good one was.
        string tmpPath = osPath + ".tmp";
        using (FileStream fs = File.Create(tmpPath))
        using (var w = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
        {

            // --- Header ---
            w.Write(MAGIC);
            w.Write(VERSION);
            WriteVec3I(w, worldState.Min);
            WriteVec3I(w, worldState.Max);
            w.Write(worldState.Spawn.X);
            w.Write(worldState.Spawn.Y);
            w.Write(worldState.Spawn.Z);
            w.Write(worldState.SimData != null ? worldState.SimData.ResourcePath : "");
            // v48: what a run in this world starts with (quests, party, knowledge).
            // A path to the resource that AUTHORS them, not the values: knowledge is
            // authored as embedded sub-resources, which have no path of their own.
            w.Write(worldState.StartContentPath ?? "");
            w.Write(Guid.NewGuid().ToString("N"));
            w.Write(worldState.SourceDocument ?? "");
            w.Write(worldState.SourceDocumentHash ?? "");
            TerrainPalette palette = worldState.Terrains ?? TerrainPalette.Empty;
            string[] terrainSlots = palette.SlotNames();
            w.Write((uint)terrainSlots.Length);
            for (int i = 0; i < terrainSlots.Length; i++)
            {
                w.Write(terrainSlots[i]);
            }
            string[] detailSlots = palette.DetailSlotNames();
            w.Write((uint)detailSlots.Length);
            for (int i = 0; i < detailSlots.Length; i++)
            {
                w.Write(detailSlots[i]);
            }
            ZoneState[] zones = worldState.Zones ?? [];
            w.Write((uint)zones.Length);
            for (int i = 0; i < zones.Length; i++)
            {
                w.Write(zones[i].Data != null ? zones[i].Data.ResourcePath : "");
                w.Write(zones[i].WindDirection.X);
                w.Write(zones[i].WindDirection.Y);
                w.Write(zones[i].WindDirection.Z);
                w.Write(zones[i].Elevation);
            }
            RegionState[] regions = worldState.Regions ?? [];
            w.Write((uint)regions.Length);
            for (int i = 0; i < regions.Length; i++)
            {
                w.Write(regions[i].Data != null ? regions[i].Data.ResourcePath : "");
            }
            HabitatData[] habitats = worldState.Habitats ?? [];
            w.Write((uint)habitats.Length);
            for (int i = 0; i < habitats.Length; i++)
            {
                w.Write(habitats[i] != null ? habitats[i].ResourcePath : "");
            }
            SpawnListData[] spawnSets = worldState.SpawnSets ?? [];
            w.Write((uint)spawnSets.Length);
            for (int i = 0; i < spawnSets.Length; i++)
            {
                w.Write(spawnSets[i] != null ? spawnSets[i].ResourcePath : "");
            }
            w.Write(worldState.MobLevelCap);
            WriteNamedPositions(w, worldState.PointsOfInterest);
            WriteNamedPositions(w, worldState.TreasureSpots);
            // One resource-path table for every entity list in the file — chunk
            // lists and the persistent list alike. Must precede both.
            EntitySerializer.WriteTable(w, pathTable);
            // Persistent (non-chunked) globals — the companion. Written before
            // chunkCount so the index's fixed-size accounting (payloadStart below)
            // stays correct; fs.Position after this naturally includes these bytes.
            w.Write(persistentBlob);
            w.Write((uint)coords.Count);

            // --- Index ---
            // Index entries are fixed size (12 + 8 + 4 = 24 bytes), so the payload
            // start offset is deterministic from the header.
            const int INDEX_ENTRY_SIZE = 12 + 8 + 4;
            long headerEnd = fs.Position;
            long payloadStart = headerEnd + (long)coords.Count * INDEX_ENTRY_SIZE;
            ulong runningOffset = (ulong)payloadStart;
            for (int i = 0; i < coords.Count; i++)
            {
                WriteVec3I(w, coords[i]);
                w.Write(runningOffset);
                w.Write((uint)blobs[i].Length);
                runningOffset += (ulong)blobs[i].Length;
            }

            // --- Payload ---
            for (int i = 0; i < blobs.Count; i++)
            {
                w.Write(blobs[i]);
            }
        }
        File.Move(tmpPath, osPath, overwrite: true);
    }

    public static Header ReadHeader(BinaryReader r)
    {
        uint magic = r.ReadUInt32();
        if (magic != MAGIC)
        {
            throw new InvalidDataException($"Not a HIKE world file (magic = 0x{magic:X8})");
        }
        uint version = r.ReadUInt32();
        if (version != VERSION)
        {
            // Says what to DO about it: the only fix is to write the file again
            // from whatever produced it, and a bare version number does not
            // suggest that to whoever hits it months later.
            throw new InvalidDataException(
                $"Unsupported HIKE world file version {version} (this build writes {VERSION}) "
                + "— re-bake it from the world-map painter, or clear the worldgen cache.");
        }

        var header = new Header
        {
            Min = ReadVec3I(r),
            Max = ReadVec3I(r),
            Spawn = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
            SimDataPath = r.ReadString(),
            StartContentPath = r.ReadString(),
            BakeId = r.ReadString(),
            SourceDocument = r.ReadString(),
            SourceDocumentHash = r.ReadString(),
        };
        uint terrainSlotCount = r.ReadUInt32();
        header.TerrainSlots = new string[terrainSlotCount];
        for (uint i = 0; i < terrainSlotCount; i++)
        {
            header.TerrainSlots[i] = r.ReadString();
        }
        uint detailSlotCount = r.ReadUInt32();
        header.DetailSlots = new string[detailSlotCount];
        for (uint i = 0; i < detailSlotCount; i++)
        {
            header.DetailSlots[i] = r.ReadString();
        }
        uint zoneCount = r.ReadUInt32();
        header.Zones = new ZoneEntry[zoneCount];
        for (uint i = 0; i < zoneCount; i++)
        {
            header.Zones[i] = new ZoneEntry
            {
                DataPath = r.ReadString(),
                WindDirection = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                Elevation = r.ReadSingle(),
            };
        }
        uint regionCount = r.ReadUInt32();
        header.Regions = new RegionEntry[regionCount];
        for (uint i = 0; i < regionCount; i++)
        {
            header.Regions[i] = new RegionEntry { DataPath = r.ReadString() };
        }
        uint habitatCount = r.ReadUInt32();
        header.Habitats = new string[habitatCount];
        for (uint i = 0; i < habitatCount; i++)
        {
            header.Habitats[i] = r.ReadString();
        }
        uint spawnSetCount = r.ReadUInt32();
        header.SpawnSets = new string[spawnSetCount];
        for (uint i = 0; i < spawnSetCount; i++)
        {
            header.SpawnSets[i] = r.ReadString();
        }
        header.MobLevelCap = r.ReadInt32();
        header.PointsOfInterest = ReadNamedPositions(r);
        header.TreasureSpots = ReadNamedPositions(r);
        header.PathTable = EntitySerializer.ReadTable(r);
        header.PersistentEntities = EntitySerializer.ReadList(r, header.PathTable);
        header.ChunkCount = r.ReadUInt32();
        return header;
    }

    public static IndexEntry ReadIndexEntry(BinaryReader r)
    {
        return new IndexEntry
        {
            Coord = ReadVec3I(r),
            Offset = r.ReadUInt64(),
            Length = r.ReadUInt32(),
        };
    }

    private static void WriteVec3I(BinaryWriter w, Vector3I v)
    {
        w.Write(v.X);
        w.Write(v.Y);
        w.Write(v.Z);
    }

    private static Vector3I ReadVec3I(BinaryReader r)
    {
        int x = r.ReadInt32();
        int y = r.ReadInt32();
        int z = r.ReadInt32();
        return new Vector3I(x, y, z);
    }

    // A name -> position table (POIs, treasures). Written in name order so an
    // unchanged world bakes to identical bytes whatever order it was built in.
    private static void WriteNamedPositions(BinaryWriter w, Dictionary<string, Vector3> table)
    {
        var names = new List<string>(table.Keys);
        names.Sort(StringComparer.Ordinal);
        w.Write((uint)names.Count);
        foreach (string name in names)
        {
            Vector3 p = table[name];
            w.Write(name);
            w.Write(p.X);
            w.Write(p.Y);
            w.Write(p.Z);
        }
    }

    private static Dictionary<string, Vector3> ReadNamedPositions(BinaryReader r)
    {
        uint count = r.ReadUInt32();
        var table = new Dictionary<string, Vector3>((int)count);
        for (uint i = 0; i < count; i++)
        {
            string name = r.ReadString();
            table[name] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        }
        return table;
    }
}
