using System.Collections.Generic;
using Godot;

// Turns a painted document into a WorldState / .hike. The deterministic half of
// the painter: given the same layers it must produce the same world.
//
// Split out of WorldMapState so the model is only the map and this is only what
// is made of it. It holds the WorldState under construction, the terrain-slot
// binding, and the four-stage bake driver; it RESOLVES nothing about the
// document itself — what stands at a column is the model's answer
// (Map.PropOriginAt / Map.PreviewMobAt),
// which is why the map preview and the bake cannot disagree about it.
//
// It does not compile against WorldMapInkData and must not: a display value can
// never decide what a world is made of.
public class WorldMapBake
{
    // The document being baked.
    public readonly WorldMapState Map;

    // The world under construction. Null until BuildWorld runs.
    public WorldState WorldState;

    // Where the .hike is written. The document's own unless a caller redirects
    // this one bake (worldmap_bake's test-output argument).
    public readonly string OutputPath;

    public WorldMapBake(WorldMapState map, string outputPath = "")
    {
        Map = map;
        OutputPath = string.IsNullOrEmpty(outputPath) ? map.Data.OutputWorldPath : outputPath;
    }

    // ---- Bake -----------------------------------------------------------

    // Full build from the current layers: create the WorldState + every chunk,
    // stamp regions/zones, stamp all columns, propagate sunlight.
    public WorldState BuildWorld(System.Action<float, string> progress = null)
    {
        // The painter itself only reads the layer images, so nothing binds the
        // flat block/terrain tables at launch the way StartGame / StartEditor do.
        // The stamp below reads them per voxel, so bind here — this is the only
        // place in the painter that needs them, and it covers both bake entry
        // points (Ctrl+S and WorldMapData's headless "Bake to .hike" button).
        // ChunkMesh.SetTerrains is deliberately not called: no meshes are built.
        // Named rather than left to NullReferenceException from the middle of a
        // bake: `finish` is the tuning every derived channel reads, so a document
        // missing it produces a world with no moss, no climb crust, no fog and a
        // staircase for every painted slope.
        if (Map.Data.finish == null)
        {
            throw new System.InvalidOperationException(
                $"WorldMapData.finish is null on {Map.Data.ResourcePath} — assign a WorldFinishData.");
        }

        // The bake's OWN palette instance, handed to the world it builds. It
        // used to bind process-global tables from this background thread while
        // the painter was live on the main one — which is why "one bake at a
        // time" had to be a rule rather than a consequence.
        // Per-stage timing. The build is minutes on a real document, and which
        // stage is minutes is not guessable from reading it.
        var stageClock = System.Diagnostics.Stopwatch.StartNew();
        var stages = new System.Text.StringBuilder();
        void Stage(string name)
        {
            stages.Append($" {name}={stageClock.ElapsedMilliseconds}ms");
            stageClock.Restart();
        }

        Blocks.Bind();
        var palette = TerrainPalette.Build(Map.Data.terrainPalette);

        var ws = new WorldState(Map.Data.MinChunk, Map.Data.MaxChunk, Map.Data.simData, palette);
        // A placement's forked entry, and anything that entry authors inline,
        // lives in this document - which is a bake input and does not ship.
        ws.AuthoringDocument = Map.Data.PlacementsPath ?? "";
        ws.SourceDocument = Map.Data.ResourcePath ?? "";
        ws.SourceDocumentHash = WorldMapData.HashDocument(ws.SourceDocument);
        BindZoneTerrains(palette);

        // Runtime zone table comes from the PAINTED palette, so a chunk's stamped
        // index and WorldState.Zones[index] are the same list by construction.
        ZoneData[] zones = Map.Zones;
        ws.Zones = new ZoneState[zones.Length];
        for (int i = 0; i < zones.Length; i++)
        {
            ws.Zones[i] = new ZoneState
            {
                Data = zones[i],
                WindDirection = new Vector3(0.7f, 0f, 0.7f),
                Elevation = 0f,
            };
        }
        RegionData[] regions = Map.Regions;
        ws.Regions = new RegionState[regions.Length];
        for (int i = 0; i < regions.Length; i++)
        {
            ws.Regions[i] = new RegionState { Data = regions[i] };
        }
        // The raster and the chunk byte share one encoding (slot + 1, 0 =
        // none), so the palette goes over as it stands.
        ws.Habitats = (HabitatData[])Map.Habitats.Clone();

        for (int cx = Map.Data.MinChunk.X; cx <= Map.Data.MaxChunk.X; cx++)
        {
            for (int cy = Map.Data.MinChunk.Y; cy <= Map.Data.MaxChunk.Y; cy++)
            {
                for (int cz = Map.Data.MinChunk.Z; cz <= Map.Data.MaxChunk.Z; cz++)
                {
                    var coord = new Vector3I(cx, cy, cz);
                    var chunk = new ChunkState(coord);
                    chunk.RegionIndex = SampleRegionIndex(cx, cz);
                    chunk.ZoneIndex = SampleChunkIndex(Map.Zone, cx, cz, Map.ZoneCount);
                    chunk.HabitatIndex = SampleHabitatIndex(cx, cz);
                    ws._chunks[coord] = chunk;
                }
            }
        }

        // The run's quests, party and starting knowledge, off the document's

        // own start content — so a painted .hike carries its own rather than taking

        // whichever world the menu had selected.

        ws.BindStartContent(Map.Data.startContent);


        WorldState = ws;
        Stage("alloc");

        // Stamped a strip at a time purely so the bake can report progress; the
        // result is identical to one whole-map call.
        int width = Map.Data.ImageWidth;
        for (int px = 0; px < width; px++)
        {
            StampColumns(new Rect2I(px, 0, 1, Map.Data.ImageHeight), null);
            if ((px & 15) == 0)
            {
                progress?.Invoke(STAMP_START + (STAMP_END - STAMP_START) * px / width, "Stamping terrain");
            }
        }

        // Stamp the authored subscenes over the terrain, before the routes and
        // the scatter: a scene brings its own floor and its own walls, so
        // anything measured off the ground has to see the building already
        // standing. Entities come with it, which is why this precedes the
        // scatter pass that would otherwise plant trees inside it.
        Stage("columns");
        progress?.Invoke(STAMP_END, "Stamping scenes");
        StampPlacements();
        Stage("scenes");

        // Turn the painted routes into climbable rock, running WORLDGEN'S OWN
        // pass over the world we just stamped: it takes the per-column answers it
        // cannot look up here (a route flag instead of a zone's coverage, the
        // painted water layer instead of a HeightMap) and does the rest itself —
        // the exposed-face walk, the run heights, the per-block growth table.
        // Unpatched, so a marked column's whole face is dressed rather than a
        // fraction of it. Must follow the terrain stamp: it finds walls by
        // walking exposed faces of real voxels.
        progress?.Invoke(STAMP_END, "Cutting climbing routes");
        WorldFinish.StampClimbSurfaces(ws, Map.Data.finish,
            (wx, wz) => Map.ClimbRouteAt(wx - Map.Data.WorldMinX, wz - Map.Data.WorldMinZ) ? 1f : 0f,
            (wx, wz) => Map.WaterSurface(wx - Map.Data.WorldMinX, wz - Map.Data.WorldMinZ),
            Map.Data.climbRouteMinWallVoxels, false);
        Stage("climb");

        // Scatter props/interactives into the fresh WorldState (Sim is null
        // here, so this only adds sim states — the painter's initial entity
        // load spawns the nodes).
        //
        // A spawn entry asks its CONTEXT for the level it should place at
        // (SpawnContext.MobLevel / ForgeLevel). The bake hands it the painted
        // difficulty layer through SpawnContextForBake, so the answer reaches
        // exactly this pass — where worldgen installs its zone-band sampler on
        // the contexts IT builds.
        progress?.Invoke(STAMP_END, "Scattering entities");
        RescatterColumns(new Rect2I(0, 0, Map.Data.ImageWidth, Map.Data.ImageHeight));
        Stage("scatter");

        StampEntities();
        Stage("entities");

        // Everything a finished world derives from its own voxels, through the
        // SAME list worldgen ends on (WorldFinish.Finish): grades, detail, the
        // air pipeline, fog, water currents and the cascades. This used to be
        // four hand-picked calls into WorldGen, so the channels it did not know
        // about — fog, EnvTag, interiorness, currents — baked as zeros and
        // nothing recomputed them on load. A painted world had no fog anywhere
        // and read Outdoor in every building and tunnel.
        //
        // Three things differ from a generated world, and each is a fact about a
        // painted one rather than a switch:
        //   - no zone-weight kernel, so the detail scatter takes each voxel's
        //     own terrain (the painter assigns terrains per column deterministically);
        //   - no river-flow field, so water gets the ambient drift only;
        //   - no sunlight flood, because every consumer of a .hike relights on
        //     open (Main on both load branches, WorldEditor on both its open
        //     paths) and it was ~19s of a ~22s bake, discarded every time. Sky
        //     exposure still runs: it is not serialized, but interiorness — which
        //     is — floods from it.
        progress?.Invoke(WRITE_START, "Deriving world");
        WorldFinish.Finish(ws, Map.Data.finish, new WorldFinish.Options
        {
            MinX = Map.Data.WorldMinX,
            MaxX = Map.Data.WorldMinX + Map.Data.ImageWidth - 1,
            MinZ = Map.Data.WorldMinZ,
            MaxZ = Map.Data.WorldMinZ + Map.Data.ImageHeight - 1,
            MaxGradeStep = Map.MaxGradeStep,
            // Paving is a deliberate bare tread, exactly as a road is — and so
            // is the top of a wall built from a chosen block, and a stamped
            // surface: a building's roof, floor and courtyard are authored, so
            // the scatter has no business dressing them.
            SkipDetailColumn = (wx, wz) =>
                Map.SurfaceBuiltBlockAt(wx - Map.Data.WorldMinX, wz - Map.Data.WorldMinZ) != null
                || IsStampedColumn(wx, wz),
            GroundYAt = GroundYAtWorld,
            // Moss comes off the painted GROUND, because a painted world has no
            // ZoneGenData to ask (its zone layer paints ZoneData, and the two
            // palettes do not correspond). A column's surface terrain and cave terrain
            // are exactly the two coverages the pass wants, so painting a
            // material brings its moss with it — no second brush, and no moss
            // where nothing was painted.
            MossCoverageAt = MossCoverageAtWorld,
            StampWind = StampWind,
            SpawnSpotAt = SpawnSpotAt,
        });
        Stage("finish");
        GD.Print($"[bake] build stages:{stages}");

        // Authored spawn, or the world origin when none is placed.
        int spawnX = Map.Placements.hasSpawn ? Map.Placements.spawnXZ.X : 0;
        int spawnZ = Map.Placements.hasSpawn ? Map.Placements.spawnXZ.Y : 0;
        int spawnH = GroundYAtWorld(spawnX, spawnZ);
        ws.Spawn = new Vector3(spawnX + 0.5f, spawnH + 2f, spawnZ + 0.5f);

        // NOT lit here: the sun flood is step 3 of the bake (BakeRelightAndWrite),
        // after the main thread has stamped the canopy. It IS baked into the file
        // — nothing relights a world on load any more, so a .hike written without
        // it would load black. See LightEngine.LIGHT_VERSION.
        return ws;
    }

    // Hand-placed entities, spawned through the SAME path a scattered one takes
    // (SpawnEntryData.TrySpawn with the bake's context), so a chest placed by
    // hand and one rolled by a spawn set differ in position and nothing else.
    //
    // The seed is the column, so re-baking an unchanged document places the same
    // thing twice — an entry that rolls a variant or a loot table must not
    // shuffle between bakes.
    private void StampEntities()
    {
        foreach (EntityPlacement placement in Map.Placements.entities)
        {
            if (placement?.Entry == null)
            {
                continue;
            }
            StampEntity(placement, placement.anchorXZ,
                new Vector2(placement.anchorXZ.X + 0.5f, placement.anchorXZ.Y + 0.5f));
        }
        // A trigger's anchor is its box's min corner; it is seated on the column
        // under its centre and spawned AT the centre, which is what
        // TriggerSpawnEntry recovers the box from.
        foreach (EntityPlacement placement in Map.Placements.triggers)
        {
            if (placement?.Entry is not TriggerSpawnEntry trigger)
            {
                continue;
            }
            StampEntity(placement, trigger.SeatCell(placement.anchorXZ), trigger.CenterXZ(placement.anchorXZ));
        }
    }

    // One placement, seated on the floor of column `seat` and spawned at
    // `spawnXZ` on it.
    private void StampEntity(EntityPlacement placement, Vector2I seat, Vector2 spawnXZ)
    {
        int px = seat.X - Map.Data.WorldMinX;
        int pz = seat.Y - Map.Data.WorldMinZ;
        int floor = placement.floorY;
        if (floor == EntityPlacement.OnTheGround)
        {
            // The top of the COLUMN, edits and stamps included — not the
            // height field. They differ wherever something was carved or
            // built, and an entity that says it stands on the ground should
            // stand on the ground that is there: dig a pit under one and it
            // drops in, drop one on a stamped plaza and it stands on the
            // plaza, rather than hanging at the height the terrain used to
            // be. The stamp is the half the document cannot answer, so it is
            // asked first — SurfaceBelow sees the tunnel mask but never a
            // subscene.
            floor = IsStampedColumn(seat.X, seat.Y)
                ? GroundYAtWorld(seat.X, seat.Y)
                : Map.SurfaceBelow(px, pz, int.MaxValue);
            if (floor < Map.Data.WorldMinY)
            {
                floor = Map.TerrainHeight(px, pz);
            }
        }
        var pos = new Vector3(spawnXZ.X, floor + 1f, spawnXZ.Y);
        uint seed = WorldMapState.Hash(px, pz, WorldMapState.ENTITY_SALT);
        // The eighth turn the placement was aimed at. Set on the shared bake
        // context and cleared again rather than passed: this loop is the one
        // caller that has a facing, and everything else the context answers
        // must keep giving a scattered entity its random yaw. Safe because
        // the bake walks these one at a time on one thread.
        //
        // AuthoredPosition rides along for the same reason and CANNOT live
        // on the shared context: RescatterColumns uses that context too, and
        // a scattered mob must keep the lateral-clearance gate — rejecting a
        // 1-voxel tunnel is exactly what it is for. A hand-placed one is the
        // opposite case: the gate wants 4-connected air around the anchor,
        // which is what a wall is not, so a villager placed in the doorway
        // you aimed at would silently never spawn. It is the same claim
        // WorldGen makes for an entry it drops on an authored subscene
        // marker.
        //
        // The name rides the same way, for the entry that has a use for one
        // (a buried spot becomes that treasure).
        string name = placement.Name;
        SpawnContext context = SpawnContextForBake();
        context.FacingY = placement.FacingRadians;
        context.AuthoredPosition = true;
        context.AuthoredName = name;
        placement.Entry.TrySpawn(WorldState, pos, new System.Random((int)seed), context);
        context.FacingY = null;
        context.AuthoredPosition = false;
        context.AuthoredName = null;

        // A named placement is a named PLACE, whether or not its entity
        // passed the spawn gates — `tp` to it is exactly how you find out.
        if (name != null && !WorldState.PointsOfInterest.TryAdd(name, pos))
        {
            GD.PushError($"[bake] two entities are named '{name}' — the one at "
                + $"{placement.anchorXZ} is not a point of interest");
        }
    }

    // Seat each stamp on the ground under its footprint and write it in.
    //
    // The height is WorldGen's own FootprintPlateauY — the most common ground
    // level across the footprint, ties to the lower one — fed the painted
    // terrain instead of a HeightMap. Averaging or taking the max would float a
    // building over a dip or bury it in a rise. The stamp writes only its
    // solid voxels (SubsceneStamper), so terrain and water inside the box stay.
    private void StampPlacements()
    {
        foreach (SubscenePlacement placement in Map.Placements.placements)
        {
            SubsceneState sub = Map.SubsceneFor(placement);
            if (sub == null)
            {
                continue;
            }
            var anchor = new Vector3(placement.anchorXZ.X, Map.SeatY(placement), placement.anchorXZ.Y);
            // The bake's own context, so a scene's mob takes the painted
            // difficulty under it; the stamp's overrides ride along.
            SubsceneStamper.StampAll(WorldState, sub, anchor, SpawnContextForBake(), placement);
            RecordStampedGround(placement);
            GD.Print($"WorldMapState: stamped {placement.path.GetFile()} at {anchor} "
                + $"(size={sub.Size}, rot={(int)placement.rotation * 90}deg, yOffset={placement.yOffset})");
        }
    }

    // Per-column ground a subscene stamp left behind, or NotStamped.
    //
    // A stamp is a PLACEMENT, not a layer: it exists only in the WorldState the
    // bake is building. The document's height queries cannot see one — SolidAt
    // is the height field plus the TUNNEL mask, and nothing writes a stamp into
    // either — so every pass after the `scenes` stage that asks the document
    // "how high is the ground here" gets the bare terrain the building is
    // standing on. That is what seated a hand-placed sign at the painted height
    // instead of on the plaza it was dropped on.
    private const int NotStamped = int.MinValue;
    private int[] _stampedGround;

    // The stamp's top surface as seen from above: the highest solid voxel with
    // air over it. For a plaza or a road that is the floor you walk on. For a
    // ROOFED building it is the roof, which is the honest answer to a top-down
    // question — an entity meant to stand inside one is placed against the
    // cutaway plane (WorldMapState.PlacementFloor, which sees stamps) and
    // carries its own floorY, so it never asks this.
    private void RecordStampedGround(SubscenePlacement placement)
    {
        _stampedGround ??= FilledStampedGround();
        // FootprintOf answers in PIXEL space, not world space.
        Rect2I footprint = Map.FootprintOf(placement);
        int worldMinY = WorldState.Min.Y * ChunkState.SIZE;
        int worldMaxY = WorldState.Max.Y * ChunkState.SIZE + ChunkState.SIZE - 1;
        for (int px = footprint.Position.X; px < footprint.Position.X + footprint.Size.X; px++)
        {
            for (int pz = footprint.Position.Y; pz < footprint.Position.Y + footprint.Size.Y; pz++)
            {
                if (px < 0 || pz < 0 || px >= Map.Data.ImageWidth || pz >= Map.Data.ImageHeight)
                {
                    continue;
                }
                int wx = px + Map.Data.WorldMinX;
                int wz = pz + Map.Data.WorldMinZ;
                bool airAbove = true;
                for (int wy = worldMaxY; wy >= worldMinY; wy--)
                {
                    bool solid = Blocks.IsSolid(WorldState.GetBlockWorld(wx, wy, wz));
                    if (solid && airAbove)
                    {
                        // A footprint is a bounding BOX, so most columns inside
                        // one are untouched ground the scene never wrote. Mark
                        // only where the stamp actually moved the surface —
                        // otherwise every building strips the detail scatter
                        // from its whole bounding box, hundreds of columns of
                        // plain terrain included.
                        if (wy != Map.SurfaceBelow(px, pz, int.MaxValue))
                        {
                            _stampedGround[pz * Map.Data.ImageWidth + px] = wy;
                        }
                        break;
                    }
                    airAbove = !solid;
                }
            }
        }
    }

    private int[] FilledStampedGround()
    {
        var a = new int[Map.Data.ImageWidth * Map.Data.ImageHeight];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = NotStamped;
        }
        return a;
    }

    // The ground at a world column for anything running AFTER the scenes stage:
    // what the stamp put there if one covers it, else what the document says.
    // Before that stage there is nothing to add and this is TerrainHeight.
    private int GroundYAtWorld(int wx, int wz)
    {
        int px = wx - Map.Data.WorldMinX;
        int pz = wz - Map.Data.WorldMinZ;
        if (_stampedGround != null
            && px >= 0 && pz >= 0 && px < Map.Data.ImageWidth && pz < Map.Data.ImageHeight)
        {
            int stamped = _stampedGround[pz * Map.Data.ImageWidth + px];
            if (stamped != NotStamped)
            {
                return stamped;
            }
        }
        return Map.TerrainHeight(px, pz);
    }

    private bool IsStampedColumn(int wx, int wz)
    {
        int px = wx - Map.Data.WorldMinX;
        int pz = wz - Map.Data.WorldMinZ;
        return _stampedGround != null
            && px >= 0 && pz >= 0 && px < Map.Data.ImageWidth && pz < Map.Data.ImageHeight
            && _stampedGround[pz * Map.Data.ImageWidth + px] != NotStamped;
    }

    // Bake phase boundaries, as a fraction of the whole job: stamping is most of
    // it, then the sun flood and the file write (RELIGHT_START / WRITE_FILE_START).
    private const float STAMP_START = 0.05f;
    private const float STAMP_END = 0.80f;
    private const float WRITE_START = 0.85f;

    // Map every paintable ground set onto palette slots. Runs after
    // WorldGen.BindActivePalettes, which is what builds that palette.
    private void BindZoneTerrains(TerrainPalette terrains)
    {
        TerrainData[] palette = terrains.Terrains;

        TerrainKitData[] grounds = Map.Terrains;
        _groundTerrains = new ZoneTerrains[grounds.Length];
        for (int i = 0; i < grounds.Length; i++)
        {
            _groundTerrains[i] = TerrainsOf(palette, grounds[i]);
        }
        _defaultTerrains = TerrainsOf(palette, Map.Data.defaultGround);
    }

    private static ZoneTerrains TerrainsOf(TerrainData[] palette, TerrainKitData g)
    {
        // Every slot falls back to the surface one: a set that authors no shore
        // or cave terrain should read as its own ground, not as slot 0's.
        byte surface = SlotOf(palette, g?.surfaceTerrain);
        return new ZoneTerrains
        {
            Surface = surface,
            Shore = g?.shoreTerrain != null ? SlotOf(palette, g.shoreTerrain) : surface,
            Submerged = g?.submergedTerrain != null ? SlotOf(palette, g.submergedTerrain) : surface,
            Cave = g?.caveTerrain != null ? SlotOf(palette, g.caveTerrain) : surface,
        };
    }

    // A ground set may name a terrain the document's authored palette does not
    // carry — that terrain has no slot, and silently falling back to 0 would
    // texture it as some other material.
    //
    // The fix is DATA, never appending the missing terrain here: the per-voxel
    // TerrainId is an INDEX into this palette, so appending at bake time would
    // shift every index and mis-texture the whole world. Append the terrain to
    // TerrainPaletteData instead, which is the one safe edit.
    private static byte SlotOf(TerrainData[] palette, TerrainData terrain)
    {
        if (terrain == null || palette == null)
        {
            return 0;
        }
        for (int i = 0; i < palette.Length; i++)
        {
            if (palette[i] == terrain)
            {
                return (byte)i;
            }
        }
        GD.PushWarning($"WorldMapState: terrain '{terrain.ResourcePath}' is not in this document's terrain "
            + "palette, so columns using it bake as palette slot 0. APPEND it to the TerrainPaletteData "
            + "(never insert or reorder), or drop the ground set that names it.");
        return 0;
    }

    // Re-stamp every column under a texel rect, recording changed voxels.
    public void StampColumns(Rect2I texelRect, List<Vector3I> changed)
    {
        int x0 = Mathf.Max(0, texelRect.Position.X);
        int z0 = Mathf.Max(0, texelRect.Position.Y);
        int x1 = Mathf.Min(Map.Data.ImageWidth, texelRect.Position.X + texelRect.Size.X);
        int z1 = Mathf.Min(Map.Data.ImageHeight, texelRect.Position.Y + texelRect.Size.Y);
        for (int px = x0; px < x1; px++)
        {
            for (int pz = z0; pz < z1; pz++)
            {
                StampColumn(px, pz, changed);
            }
        }
    }

    // Per-column scratch: the kit override in force at each voxel of the column
    // being stamped (index ly), or -1 for the column's own kit.
    private int[] _kitScratch;

    private void StampColumn(int px, int pz, List<Vector3I> changed)
    {
        int wx = Map.Data.WorldMinX + px;
        int wz = Map.Data.WorldMinZ + pz;
        int th = Map.TerrainHeight(px, pz);
        int minY = Map.Data.WorldMinY;

        // The surface road, resolved once: it rides the top solid voxel. Paving
        // on floors under something is per voxel (EditRepave), below.
        BlockData surfacePaving = Map.PavingAt(px, pz);
        int surfacePavedY = surfacePaving != null ? Map.SurfacePavedY(px, pz) : minY - 1;

        // A kit painted on a FLOOR is what that ground is made of, so it carries
        // down through the solid run under the floor until the next open space —
        // otherwise a cliff under a painted floor would show the column's kit.
        _kitScratch ??= new int[Map.Data.VoxelHeight];
        int kitInForce = -1;
        for (int wy = Map.Data.WorldMaxY; wy >= minY; wy--)
        {
            byte e = Map.VoxelEdit(px, pz, wy);
            bool solid = e == WorldMapState.EditAdd || (e != WorldMapState.EditCarve && wy <= th);
            if (!solid)
            {
                kitInForce = -1;
            }
            else
            {
                int k = Map.KitOverrideAt(px, pz, wy);
                if (k >= 0)
                {
                    kitInForce = k;
                }
            }
            _kitScratch[wy - minY] = solid ? kitInForce : -1;
        }

        // Which of the column's zone terrains its ground is made of. Painting a zone
        // changes the material, not just the chunk's runtime behaviour — without
        // this every painted world came out in whichever terrain happened to land in
        // palette slot 0.
        ZoneTerrains columnTerrains = TerrainsAt(px, pz);
        // The top band is submerged where water stands on the column's own ground.
        bool topWet = Map.WaterTopOver(px, pz, th) > th;
        bool topShore = !topWet && Map.IsShoreAt(px, pz);

        // The chunk is resolved once per 16 voxels of column instead of per
        // write. WorldState's world-space setters each hash a Vector3I, and the
        // three-argument SetBlockWorld hashes three times (it reads the block
        // and the shape before writing) — ~3.5 dictionary lookups per voxel over
        // every voxel in the world, which was the whole cost of this pass.
        int lx = wx & ChunkGrid.MASK;
        int lz = wz & ChunkGrid.MASK;
        int cx = wx >> ChunkGrid.SHIFT;
        int cz = wz >> ChunkGrid.SHIFT;
        ChunkState chunk = null;
        int chunkCy = int.MinValue;

        for (int wy = minY; wy <= Map.Data.WorldMaxY; wy++)
        {
            int cy = wy >> ChunkGrid.SHIFT;
            if (cy != chunkCy)
            {
                chunkCy = cy;
                chunk = WorldState.GetChunk(new Vector3I(cx, cy, cz));
            }
            if (chunk == null)
            {
                continue;
            }
            int ly = wy & ChunkGrid.MASK;

            int desired;
            byte edit = Map.VoxelEdit(px, pz, wy);
            bool solid = edit == WorldMapState.EditAdd || (edit != WorldMapState.EditCarve && wy <= th);
            if (solid)
            {
                int kit = _kitScratch[wy - minY];
                ZoneTerrains terrains = kit >= 0 ? TerrainsOfKit(kit) : columnTerrains;
                byte terrain;
                if (edit == WorldMapState.EditAdd)
                {
                    // Added geometry stands above the painted ground, so it takes
                    // the surface terrain — or the submerged one where it was built
                    // into water (the voxel still carries the water it displaced).
                    terrain = Map.WaterAt(px, pz, wy) ? terrains.Submerged : terrains.Surface;
                }
                else if (th - wy <= Map.Data.surfaceDepthVoxels)
                {
                    terrain = topWet ? terrains.Submerged : topShore ? terrains.Shore : terrains.Surface;
                }
                else
                {
                    // Deep rock — unless it is the floor of a pool inside it.
                    terrain = Map.WaterAt(px, pz, wy + 1) && !Map.SolidAt(px, pz, wy + 1)
                        ? terrains.Submerged
                        : terrains.Cave;
                }
                chunk.SetTerrainId(lx, ly, lz, terrain);
                BlockData built = edit == WorldMapState.EditAdd ? Map.AddedBlockAt(px, pz, wy) : null;
                desired = built?.blockId ?? WorldState.Terrains.BlockFor(terrain);
                // Paving replaces the terrain's block on ONE voxel — a repaved
                // floor, or the surface road on the top of the column. The terrain
                // channel keeps its own value: it is what the ground IS made of,
                // which a road laid over it does not change.
                int repave = Map.RepaveIndexAt(px, pz, wy);
                if (repave >= 0)
                {
                    desired = Map.BuildingBlocks[repave].blockId;
                }
                else if (wy == surfacePavedY)
                {
                    desired = surfacePaving.blockId;
                }
            }
            else
            {
                // Open space holds whatever water the voxel was painted with:
                // above the ground, in a passage, wherever. The type is the
                // painted block, else the zone's (standard) water.
                int code = Map.WaterCodeAt(px, pz, wy);
                if (code == WorldMapState.NoWaterCode)
                {
                    desired = Blocks.AirId;
                }
                else
                {
                    int painted = Map.PaintedWaterBlockAt(px, pz, wy);
                    desired = painted >= 0 ? painted : Blocks.DefaultWaterId;
                }
            }

            int current = chunk.Voxels[lx, ly, lz];
            if (changed != null)
            {
                if (current == desired)
                {
                    continue;
                }
                changed.Add(new Vector3I(wx, wy, wz));
            }

            // Ground snaps on Y so the painted terraces read as clean steps;
            // air and water take their block's own default — and a voxel whose
            // block did not move keeps the shape it already had, which is what
            // WorldState's three-argument setter does.
            SharpAxes shape = Blocks.IsNaturalGround(desired)
                ? SharpAxes.Y
                : current == desired ? (SharpAxes)chunk.Shape[lx, ly, lz] : Blocks.DefaultShape(desired);
            chunk.Voxels[lx, ly, lz] = (byte)desired;
            chunk.Shape[lx, ly, lz] = (byte)shape;
        }
    }

    // Re-evaluate the spawn layers for every column under a texel rect: the two
    // prop layers place whatever the painted list stands there, and the mob
    // layer rolls its rows' own rates. Adds sim states on WorldState during the
    // bake.
    public void RescatterColumns(Rect2I texelRect)
    {
        int x0 = Mathf.Max(0, texelRect.Position.X);
        int z0 = Mathf.Max(0, texelRect.Position.Y);
        int x1 = Mathf.Min(Map.Data.ImageWidth, texelRect.Position.X + texelRect.Size.X);
        int z1 = Mathf.Min(Map.Data.ImageHeight, texelRect.Position.Y + texelRect.Size.Y);
        for (int px = x0; px < x1; px++)
        {
            for (int pz = z0; pz < z1; pz++)
            {
                RescatterColumn(px, pz);
            }
        }
    }

    private void RescatterColumn(int px, int pz)
    {
        // Props first and unconditionally: their own gate is CanPlacePropAt, and
        // CanSpawnAt now refuses the very region they are filling.
        ScatterProps(px, pz);
        ESpawnBand band = Map.SpawnBandAt(px, pz);
        if (band != ESpawnBand.None)
        {
            // A swimmer anchors INSIDE the top water voxel, not on its top face:
            // its feet must sample water on the first tick for buoyancy to take
            // it, exactly as WorldGen's water pass anchors.
            float anchorY = band == ESpawnBand.Submerged
                ? Map.WaterSurface(px, pz) + 0.5f
                : Map.TerrainHeight(px, pz) + 1f;
            var pos = new Vector3(Map.Data.WorldMinX + px + 0.5f, anchorY, Map.Data.WorldMinZ + pz + 0.5f);
            SpawnScatterData set = Map.MobSetAt(px, pz, out float mobDensity);
            ScatterMobColumn(set, band, mobDensity, pos, underRock: false,
                i => WorldMapState.Hash(px, pz, WorldMapState.ENTITY_SALT + (uint)i));
        }
        // Then every passage floor in the column, each off its own scatter. The
        // surface pass never reaches one: CanSpawnAt wants the column's top to
        // be the painted ground, which a carve is not.
        for (int floor = Map.PassageFloorBelow(px, pz, int.MaxValue);
            floor >= Map.Data.WorldMinY;
            floor = Map.PassageFloorBelow(px, pz, floor))
        {
            SpawnScatterData set = Map.PassageSpawnSetAt(px, pz, floor, out float density);
            if (set == null)
            {
                continue;
            }
            var pos = new Vector3(Map.Data.WorldMinX + px + 0.5f, floor + 1f, Map.Data.WorldMinZ + pz + 0.5f);
            int floorY = floor;
            ScatterMobColumn(set, ESpawnBand.Dry, density, pos, underRock: true,
                i => WorldMapState.PassageHash(px, pz, floorY, i));
        }
    }

    // Whatever the fill decided stands here. Always PropType.Tree: the type is
    // a wire slot a placed prop files under and not a behaviour — a scene blocks
    // and breaks by what it is built out of — and everything a painted region
    // holds is there to stop the player, whatever its size.
    private void ScatterProps(int px, int pz)
    {
        if (Map.PropOriginAt(px, pz, out WorldMapState.PaintedProp prop))
        {
            PlacePaintedProp(prop, px, pz);
        }
    }

    // At exactly the pose the fill rasterized the footprint at — its column's
    // centre plus the fill's own jitter, at the fill's own yaw. Move or turn it
    // here and the collision stops matching the columns the map says are
    // blocked, which is the one claim this whole model exists to make.
    //
    // Scale is the exception, and only because it is one-directional: the
    // footprint was measured at 1 and the prop only ever grows, so it covers at
    // least what was claimed. See PropListData.scaleJitter.
    private void PlacePaintedProp(WorldMapState.PaintedProp prop, int px, int pz)
    {
        PackedScene scene = Map.PropLists[prop.List]?.SceneAt(prop.Scene);
        if (scene == null)
        {
            return;
        }
        var pos = new Vector3(
            Map.Data.WorldMinX + px + 0.5f + prop.Offset.X,
            Map.PropSeatY(px, pz),
            Map.Data.WorldMinZ + pz + 0.5f + prop.Offset.Y);
        WorldState.AddEntity(new PropSimState(PropType.Tree, pos, scene)
        {
            RotationY = prop.Yaw,
            Scale = prop.Scale,
        });
    }

    // Everything a scatter set places that the sim does not place at runtime
    // (mobs and forage: see SpawnSpotPass.IsRuntimePlacedEntry): each row's OWN authored rate, then its own Spawn logic. The hash
    // decides placement; the seeded Random only fills in details, so the map
    // preview stays exact.
    // `underRock` is false for the surface pass, whose column tops are open sky.
    private void ScatterMobColumn(SpawnScatterData set, ESpawnBand band, float density, Vector3 pos,
        bool underRock, System.Func<int, uint> rowHash)
    {
        SpawnListRow[] rows = set?.RowsFlat;
        if (rows == null)
        {
            return;
        }
        for (int i = 0; i < rows.Length; i++)
        {
            SpawnListRow row = rows[i];
            if (row?.entry == null || !row.SpawnsIn(band) || (!underRock && row.entry.NeedsCeiling)
                || SpawnSpotPass.IsRuntimePlacedEntry(row.entry))
            {
                continue;
            }
            uint h = rowHash(i);
            if (!WorldMapState.AreaRoll(h, row.squareMetersPerSpawn, density))
            {
                continue;
            }
            SpawnContext context = band == ESpawnBand.Submerged ? WaterSpawnContextForBake() : SpawnContextForBake();
            row.TrySpawn(WorldState, pos, new System.Random((int)h), context);
        }
    }

    private SpawnContext _bakeContext;
    private SpawnContext _bakeWaterContext;

    // The bake context for a Submerged row: the same answers, except that the
    // column a group may scatter a member onto is one more swimmable column —
    // a lurker pack spilling onto the beach is not a lurker pack.
    private SpawnContext WaterSpawnContextForBake()
    {
        if (_bakeWaterContext == null)
        {
            SpawnContext land = SpawnContextForBake();
            _bakeWaterContext = new SpawnContext
            {
                SurfaceYAt = land.SurfaceYAt,
                IsValidColumn = (wx, wz) =>
                    Map.SpawnBandAt(wx - Map.Data.WorldMinX, wz - Map.Data.WorldMinZ) == ESpawnBand.Submerged,
                MobLevelOverride = land.MobLevelOverride,
                ForgeLevelOverride = land.ForgeLevelOverride,
            };
        }
        return _bakeWaterContext;
    }

    // Minimal context: the three column queries entries ask about, answered off
    // the painted document rather than a HeightMap.
    private SpawnContext SpawnContextForBake()
    {
        int levelCap = Map.Data.finish.mobLevelCap;
        return _bakeContext ??= new SpawnContext
        {
            SurfaceYAt = GroundYAtWorld,
            IsValidColumn = (wx, wz) => Map.CanSpawnAt(wx - Map.Data.WorldMinX, wz - Map.Data.WorldMinZ),
            IsFlatColumn = (wx, wz) => Map.IsFlatAt(wx - Map.Data.WorldMinX, wz - Map.Data.WorldMinZ),
            // The painted difficulty — the passage a mob stands in, else the
            // surface layer — which is the only thing that knows a mob's level
            // in a world nothing generated.
            MobLevelOverride = (pos, baseLevel) =>
                Mathf.Clamp(baseLevel + Map.MobLevelAtWorld(pos), 0, levelCap),
            // A forge takes its tier from the SAME painted layer. Its own scale
            // matches the mob one by design ("a forge sits at the same tier as
            // monsters in its zone"), and the danger you painted is the only
            // statement about difficulty a painted world contains.
            ForgeLevelOverride = pos => Mathf.Clamp(Map.MobLevelAtWorld(pos), 0, levelCap),
        };
    }

    // What the document says lives at a standable cell: a passage floor's own
    // scatter, else the column's Mobs layer on its painted ground or its water
    // surface. The same gates the entity scatter uses (PassageSpawnSetAt,
    // SpawnBandAt), so a spot exists exactly where a painted spawn could.
    private bool SpawnSpotAt(int wx, int wy, int wz, bool water, out SpawnSpotPass.Answer answer)
    {
        answer = default;
        int px = wx - Map.Data.WorldMinX;
        int pz = wz - Map.Data.WorldMinZ;
        if (px < 0 || pz < 0 || px >= Map.Data.ImageWidth || pz >= Map.Data.ImageHeight)
        {
            return false;
        }
        var pos = new Vector3(wx + 0.5f, wy, wz + 0.5f);
        if (!water && Map.PassageFloorBelow(px, pz, wy) == wy - 1)
        {
            SpawnScatterData passageSet = Map.PassageSpawnSetAt(px, pz, wy - 1, out float passageDensity);
            if (passageSet == null)
            {
                return false;
            }
            answer = new SpawnSpotPass.Answer
            {
                Set = passageSet,
                Band = ESpawnBand.Dry,
                UnderRock = true,
                Level = Map.MobLevelAtWorld(pos),
                Density = passageDensity,
            };
            return true;
        }
        ESpawnBand band = Map.SpawnBandAt(px, pz);
        if (band == ESpawnBand.None)
        {
            return false;
        }
        bool onSurface = band == ESpawnBand.Submerged
            ? water && wy == Map.WaterSurface(px, pz)
            : !water && wy == Map.TerrainHeight(px, pz) + 1;
        if (!onSurface)
        {
            return false;
        }
        SpawnScatterData set = Map.MobSetAt(px, pz, out float density);
        if (set == null)
        {
            return false;
        }
        answer = new SpawnSpotPass.Answer
        {
            Set = set,
            Band = band,
            UnderRock = false,
            Level = Map.MobLevelAtWorld(pos),
            Density = density,
        };
        return true;
    }

    // The moss coverage of the terrains under a world-space column: the surface terrain
    // for open ground and cliff faces, the cave terrain for anything cut into rock.
    private (float surface, float cave) MossCoverageAtWorld(int wx, int wz)
    {
        ZoneTerrains terrains = TerrainsAt(wx - Map.Data.WorldMinX, wz - Map.Data.WorldMinZ);
        TerrainPalette palette = WorldState?.Terrains;
        if (palette == null)
        {
            return (0f, 0f);
        }
        return (palette.TerrainAt(terrains.Surface)?.mossCoverage ?? 0f,
                palette.TerrainAt(terrains.Cave)?.mossCoverage ?? 0f);
    }

    // Painted ground, else the document's default. The zone has no say in the
    // material any more — that is the whole point of splitting them.
    private ZoneTerrains TerrainsAt(int px, int pz)
    {
        return TerrainsOfKit(Map.GroundIndexAt(px, pz));
    }

    private ZoneTerrains TerrainsOfKit(int g)
    {
        return g >= 0 && _groundTerrains != null && g < _groundTerrains.Length ? _groundTerrains[g] : _defaultTerrains;
    }

    private int ZoneIndexAt(int px, int pz)
    {
        Vector2I ct = Map.Data.ColumnTexelToChunkTexel(px, pz);
        int idx = Mathf.RoundToInt(Map.Zone.GetPixel(ct.X, ct.Y).R * 255f);
        return Map.ZoneCount > 0 ? Mathf.Clamp(idx, 0, Map.ZoneCount - 1) : 0;
    }

    // The whole bake. MAIN THREAD: the relight has to see the tree canopy
    // (see LightEngine.LIGHT_VERSION), which only FoliageStamper knows, and it
    // instantiates scenes. The painter does not call this — it launches
    // worldmap_bake as its own process (WorldMapBakeProcess), whose main thread
    // has nothing else to do.
    public bool Bake(System.Action<float, string> progress = null)
    {
        return BakeBuild(progress) && BakeStampOccluders() && BakeRelightAndWrite(progress);
    }

    // Step 1 — the painted document to voxels. The long one.
    private bool BakeBuild(System.Action<float, string> progress)
    {
        if (string.IsNullOrEmpty(OutputPath))
        {
            GD.PrintErr($"WorldMapState: {Map.Data.NoWorldMessage()}");
            return false;
        }
        _bakeClock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            progress?.Invoke(0f, "Building chunks");
            BuildWorld(progress);
            _bakeBuildMs = _bakeClock.ElapsedMilliseconds;
            return true;
        }
        catch (System.Exception e)
        {
            GD.PrintErr($"WorldMapState: world export failed: {e}");
            return false;
        }
    }

    // Step 2 — Rasterize the sun occluders (tree canopies, roofs, entity
    // voxels) so the relight below sees them. Milliseconds.
    private SpawnReachReport _reach;

    private bool BakeStampOccluders()
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            FoliageStamper.Stamp(WorldState);
            EntityVoxelStamper.Stamp(WorldState);
            ClimbLedgeStamper.Stamp(WorldState);
            _reach = SpawnReach.Run(WorldState, Map.Data.finish);
            _bakeStampMs = sw.ElapsedMilliseconds;
            return true;
        }
        catch (System.Exception e)
        {
            GD.PrintErr($"WorldMapState: occluder stamp failed: {e}");
            return false;
        }
    }

    // Step 3 — the sun flood and the file write.
    private bool BakeRelightAndWrite(System.Action<float, string> progress)
    {
        try
        {
            progress?.Invoke(RELIGHT_START, "Lighting");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            LightEngine.Relight(WorldState, r => progress?.Invoke(
                RELIGHT_START + r * (WRITE_FILE_START - RELIGHT_START), "Lighting"));
            long relightMs = sw.ElapsedMilliseconds;
            progress?.Invoke(WRITE_FILE_START, "Writing .hike");
            sw.Restart();
            WorldFile.Write(OutputPath, WorldState);
            // After the .hike, so a report on disk always belongs to a bake
            // that landed; the painter draws it in the Mobs view.
            if (_reach != null)
            {
                _reach.DocumentHash = WorldState.SourceDocumentHash;
                _reach.Write(SpawnReachReport.PathFor(OutputPath));
            }
            long writeMs = sw.ElapsedMilliseconds;
            progress?.Invoke(1f, "Done");
            long ms = _bakeClock != null ? _bakeClock.ElapsedMilliseconds : 0;
            GD.Print($"WorldMapState: baked world to {OutputPath} in {ms}ms");
            // Phase breakdown, because a bake is minutes and "it was slow" is not
            // a place to start optimizing from.
            GD.Print($"[bake] build={_bakeBuildMs}ms occluderStamp={_bakeStampMs}ms relight={relightMs}ms write={writeMs}ms");
            return true;
        }
        catch (System.Exception e)
        {
            GD.PrintErr($"WorldMapState: world export failed: {e}");
            return false;
        }
    }

    // Progress boundaries for the two passes that follow BuildWorld.
    private const float RELIGHT_START = 0.9f;
    private const float WRITE_FILE_START = 0.98f;

    private System.Diagnostics.Stopwatch _bakeClock;
    private long _bakeBuildMs;
    private long _bakeStampMs;

    private byte SampleChunkIndex(Image img, int cx, int cz, int count)
    {
        int lcx = cx - Map.Data.MinChunk.X;
        int lcz = cz - Map.Data.MinChunk.Z;
        if (lcx < 0 || lcx >= img.GetWidth() || lcz < 0 || lcz >= img.GetHeight())
        {
            return 0;
        }
        return WorldMapState.ClampIndex((byte)Mathf.RoundToInt(img.GetPixel(lcx, lcz).R * 255f), count);
    }

    private byte SampleRegionIndex(int cx, int cz)
    {
        var texel = new Vector2I(cx - Map.Data.MinChunk.X, cz - Map.Data.MinChunk.Z);
        if (texel.X < 0 || texel.X >= Map.Region.GetWidth() || texel.Y < 0 || texel.Y >= Map.Region.GetHeight())
        {
            return 0;
        }
        return (byte)(Map.RegionIndexAt(texel) + 1);
    }

    // Before the wind layer existed the painter skipped this pass altogether, so
    // a baked .hike shipped a subgrid of stored zeros — signed zero, so not a
    // wrong wind, just no wind at all for the grass, the motes and mob drift to
    // read.
    private byte SampleHabitatIndex(int cx, int cz)
    {
        var texel = new Vector2I(cx - Map.Data.MinChunk.X, cz - Map.Data.MinChunk.Z);
        if (texel.X < 0 || texel.X >= Map.Habitat.GetWidth() || texel.Y < 0 || texel.Y >= Map.Habitat.GetHeight())
        {
            return 0;
        }
        int idx = Map.HabitatIndexAt(texel);
        return idx >= 0 && Map.Habitats[idx] != null ? (byte)(idx + 1) : (byte)0;
    }

    private void StampWind(WorldState ws)
    {
        foreach (ChunkState chunk in ws._chunks.Values)
        {
            if (Map.WindForChunk(chunk.ChunkCoord.X, chunk.ChunkCoord.Z, out Vector3 dir, out float speed))
            {
                WindGen.FillChunkWind(chunk, dir * speed);
            }
            else
            {
                WindGen.ComputeChunkWind(ws, chunk);
            }
        }
    }

    private struct ZoneTerrains
    {
        public byte Surface;
        public byte Shore;
        public byte Submerged;
        public byte Cave;
    }

    private ZoneTerrains[] _groundTerrains;
    private ZoneTerrains _defaultTerrains;
}
