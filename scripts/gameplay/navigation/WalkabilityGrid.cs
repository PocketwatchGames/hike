using Godot;

// A local 2.5D walkability sample, built on demand around a query origin.
// Each (x,z) cell is sampled by scanning the column for the nearest standable
// surface within a vertical search window; the result encodes the surface Y,
// a flag set, and a per-cell traversal cost given a TraversalProfile.
//
// This is the shared substrate the A* pathfinder, flow field, brownian
// wander, and goal pickers all consult. Per-call samples are served from
// the process-wide SharedWalkabilityCache (below).
//
// Coordinate convention: cell (i,j) covers world XZ in
//   [originX + i, originX + i + 1) x [originZ + j, originZ + j + 1)
// where (originX, originZ) is the integer floor of the requested origin
// minus half the grid extent. SurfaceY is the Y of the air voxel a mob
// would stand IN (its feet on the solid below).
public struct WalkabilityCell
{
    public short surfaceY;     // Y of the air voxel mob stands in; valid only if Walkable
    public CellFlags flags;
    public float cost;         // movement-cost multiplier; 1 = neutral, >1 penalized

    public bool Walkable => (flags & CellFlags.Walkable) != 0;
    public bool IsWater => (flags & CellFlags.Water) != 0;
    // Water too deep to wade — the surface is not footing, it is a swim.
    public bool IsSwim => (flags & CellFlags.Swim) != 0;
    public bool OutOfBounds => (flags & CellFlags.OutOfBounds) != 0;
    // The cell sits inside a damaging prop's danger zone (fire trap, campfire,
    // spike trap). Purely informational on the cell — whether it's avoided is
    // a per-query decision the pathfinder makes via its avoidHazards flag, so
    // wander routes around it while a mob chasing the player still walks in.
    public bool IsHazard => (flags & CellFlags.Hazard) != 0;
    // The cell sits inside an active safety zone (village, lit campfire). Like
    // Hazard it's informational; only a hostile mob's pathfinder avoids it (per
    // MobNavigator.AvoidsSafeZones), so mobs don't chase into a sanctuary while
    // villagers and allies path through freely.
    public bool IsSafeZone => (flags & CellFlags.SafeZone) != 0;
}

[System.Flags]
public enum CellFlags : byte
{
    None = 0,
    Walkable = 1 << 0,    // Mob can stand here given its profile
    Water = 1 << 1,       // The standable surface is a water column (wading/swimming)
    OutOfBounds = 1 << 2, // Column is in an unloaded chunk; pathfinder must not cross
    Hazard = 1 << 3,      // Inside a damaging prop's danger zone (see World hazard grid)
    SafeZone = 1 << 4,    // Inside an active safety zone (see World safe-zone registry)
    Swim = 1 << 5,        // Water column deep enough to swim (implies Water)
}

// Per-mob movement traits, derived from MobData. Held as a struct so it can
// be passed by value into the pathfinder without per-call allocation.
public readonly struct TraversalProfile : System.IEquatable<TraversalProfile>
{
    // The three heights that describe a body on its feet, and the only place
    // they live. TraversalRule turns them into a step classification; nothing
    // else may compare against them directly.
    //
    // stride: crossed silently by ordinary locomotion, up or down.
    // maxStepHeight: the tallest crossing at all, by stride or by a mantle —
    //   so (stride, maxStepHeight] is exactly the mantle band.
    // maxFallHeight: the deepest DROP taken deliberately. Below stride only for
    //   a body that never falls on purpose; equal to maxStepHeight means the
    //   body only ever descends what it could climb back up.
    public readonly int strideHeight;
    public readonly int maxStepHeight;
    public readonly int maxFallHeight;
    public readonly bool CanClimb;
    public readonly bool CanSwim;
    // False if the mob can ONLY traverse water — dry land is impassable. Water
    // cells stay walkable (priced via waterCost / swimCost); dry surfaces are
    // never stored, so A* confines such a mob to the water body. Mirrors
    // MobData.CanTraverseLand.
    public readonly bool CanTraverseLand;
    // True for a land mob that wades shallow water but treats a swim-depth
    // column as a wall (MobData.AvoidsDeepWater). SampleColumn drops deep
    // water cells for it so A* never routes through deep water.
    public readonly bool AvoidsDeepWater;
    public readonly float waterCost;
    // Higher pathfinder cost charged when the water column is at least
    // swimDepthThreshold voxels deep (the mob would be swimming there
    // rather than wading). Routes prefer wading detours over swim legs.
    public readonly float swimCost;
    // Water column depth (voxels) at which a water cell flips from wade to
    // swim cost. Mirrors MobData.swimDepthThreshold; SampleColumn floors
    // it to an int for the voxel-grid check.
    public readonly float swimDepthThreshold;
    public readonly bool CanFly;
    public readonly float clearanceRadius;
    // Vertical clearance the mob needs above the surface to fit, in voxels.
    // From MobData.verticalClearance (default 2); a short mob declares 1 to
    // duck into low slots, a tall one 3+. In the cache key so heights don't
    // share standability samples.
    public readonly int verticalClearance;

    public TraversalProfile(MobData data)
    {
        strideHeight = data?.strideHeight ?? 1;
        maxStepHeight = data?.maxStepHeight ?? 1;
        maxFallHeight = data?.maxFallHeight ?? 4;
        CanClimb = data?.CanClimb ?? false;
        CanSwim = data?.CanSwim ?? true;
        CanTraverseLand = data?.CanTraverseLand ?? true;
        AvoidsDeepWater = data?.AvoidsDeepWater ?? true;
        waterCost = data?.waterCost ?? 5f;
        swimCost = data?.swimCost ?? 15f;
        swimDepthThreshold = data?.swimDepthThreshold ?? 2f;
        CanFly = data?.CanFly ?? false;
        clearanceRadius = data?.clearanceRadius ?? 0.4f;
        verticalClearance = data?.verticalClearance ?? 2;
    }

    // Explicit-value constructor for actors with no MobData — the player — and
    // for an on-foot query of a mob body that never climbs or flies (a nest ring).
    // Exists so the player resolves standability through the SAME sampler mobs
    // use: one definition of "can a body stand here", so the ledge guard can
    // never disagree with where a mob will path.
    //
    // AvoidsDeepWater is false and CanSwim true: the player swims, so a deep
    // water column must stay standable or the ledge guard would wall off every
    // lake. Costs are neutral — the player never runs A* over this.
    public TraversalProfile(int strideHeight, int maxStepHeight, int maxFallHeight, float clearanceRadius,
        int verticalClearance, float swimDepthThreshold)
    {
        this.strideHeight = strideHeight;
        this.maxStepHeight = maxStepHeight;
        this.maxFallHeight = maxFallHeight;
        this.clearanceRadius = clearanceRadius;
        this.verticalClearance = verticalClearance;
        this.swimDepthThreshold = swimDepthThreshold;
        CanClimb = false;
        CanSwim = true;
        CanTraverseLand = true;
        AvoidsDeepWater = false;
        CanFly = false;
        waterCost = 1f;
        swimCost = 1f;
    }

    // The player's body, from its PlayerData: the one definition both the
    // player's own ledge guard and the bake's spawn-spot pass use.
    public static TraversalProfile ForPlayer(PlayerData data)
    {
        return new TraversalProfile(
            1,
            Mathf.RoundToInt(data.mantleMaxRise),
            data.navMaxFallHeight,
            data.navClearanceRadius,
            data.navVerticalClearance,
            data.swimDepthThreshold);
    }

    // IEquatable so SharedWalkabilityCache can key on the profile without
    // boxing through default object.Equals. Most mobs share a small handful
    // of profiles, so structural equality means a swarm of the same species
    // collapses onto a single cache entry per quantized origin.
    public bool Equals(TraversalProfile o)
    {
        return strideHeight == o.strideHeight
            && maxStepHeight == o.maxStepHeight
            && maxFallHeight == o.maxFallHeight
            && CanClimb == o.CanClimb
            && CanSwim == o.CanSwim
            && CanTraverseLand == o.CanTraverseLand
            && AvoidsDeepWater == o.AvoidsDeepWater
            && waterCost == o.waterCost
            && swimCost == o.swimCost
            && swimDepthThreshold == o.swimDepthThreshold
            && CanFly == o.CanFly
            && clearanceRadius == o.clearanceRadius
            && verticalClearance == o.verticalClearance;
    }
    public override bool Equals(object obj) => obj is TraversalProfile o && Equals(o);
    public override int GetHashCode()
    {
        return System.HashCode.Combine(
            System.HashCode.Combine(strideHeight, maxStepHeight, maxFallHeight, CanClimb, CanSwim, CanTraverseLand, AvoidsDeepWater),
            waterCost, swimCost, swimDepthThreshold,
            CanFly, clearanceRadius, verticalClearance);
    }
}

// On-demand sampler. Allocate once per nav query, fill the window via
// Sample(), then read cells through Get(i,j) or GetWorld(wx,wz). Reuse the
// same instance across calls to amortize the array allocation.
public class WalkabilityGrid
{
    // Vertical scan window above/below the requested origin Y when looking
    // for a standable surface. Sized to cover a reasonable cliff drop
    // (chase-down-a-cliff scenarios) plus a couple voxels of slack so the
    // pathfinder sees the surface and can decide per-call whether the mob
    // is allowed to take that drop. Cells beyond this window read as
    // unwalkable — set this to the largest fall the gameplay should ever
    // path through, not a per-mob cap.
    public const int SurfaceSearchRadius = 12;

    // Stacked walkable surfaces stored per (x,z) column. A flat-terrain column
    // has one; an overhang/cave column has the floor AND the surface on the
    // roof above it, etc. A* nodes are (i, j, layer) so a mob can path between
    // these — follow the player down into a cave, across a bridge, under an
    // arch. Bounds memory and A* node count; the sampler keeps the top-down
    // highest this many per column (deeper extras dropped). 4 covers
    // outdoor + cave-floor + a sub-level with room to spare in practice.
    public const int MaxColumnLayers = 4;

    // Minimum vertical voxel gap between two stored layers in one column;
    // a candidate surface closer than this to the layer already stored above
    // it is dropped (kept: the higher one). Collapses near-duplicate surfaces
    // and bounds layer count per the "≤1 walkable surface per N-voxel span"
    // budget. Real stand-in caves clear this easily (a 2-tall cave + roof puts
    // its floor ≥3 below the outdoor surface).
    public const int MinLayerSeparation = 2;

    // Soft wall-avoidance band beyond the mob's body radius. A candidate
    // surface whose nearest wall is within (clearanceRadius + WallAvoidMargin)
    // is still walkable but charged up to WallProximityCost extra, so A*
    // prefers cells away from walls — this pulls a route onto a tunnel's
    // centerline instead of scraping the wall (where separation jitter then
    // jams the body into it). A HARD reject only happens when the body disk
    // actually overlaps a wall (mob physically can't stand there). Global
    // feel tuning shared across mobs, like the other consts here; the per-mob
    // body size that drives the hard reject lives on MobData.clearanceRadius.
    public const float WallAvoidMargin = 0.5f;
    public const float WallProximityCost = 4f;

    // Layered storage: column (i,j)'s layer L lives at
    // (j*_size + i)*MaxColumnLayers + L. Walkable layers are packed from L=0
    // (highest surface) downward; unused trailing slots are default (None).
    // An out-of-bounds column tags slot 0 with CellFlags.OutOfBounds.
    private WalkabilityCell[] _cells;
    private int _size;
    private int _originX;
    private int _originZ;
    private int _originY;

    public int Size => _size;
    public int OriginX => _originX;
    public int OriginZ => _originZ;

    // Build a sizeXsize grid centered on (worldX, worldZ) at the surface
    // height search anchor of worldY, sampling against the given world state
    // and traversal profile. size must be odd so the center cell is the
    // origin column. Pass `world` to also reject cells occupied by
    // path-blocking entities (trees, chests); pass null to skip that check
    // for callers that only care about the voxel grid.
    public void Sample(WorldState ws, Sim sim, in TraversalProfile profile, int worldX, int worldY, int worldZ, int size)
    {
        using var _profSample = Profiler.Sample("WalkabilityGrid.Sample");
        if ((size & 1) == 0)
        {
            size += 1;
        }
        int half = size / 2;
        _size = size;
        _originX = worldX - half;
        _originZ = worldZ - half;
        _originY = worldY;

        int total = size * size * MaxColumnLayers;
        if (_cells == null || _cells.Length < total)
        {
            _cells = new WalkabilityCell[total];
        }
        SharedWalkabilityCache.CopyWindow(ws, sim, profile, _originX, _originZ, worldY, size, _cells);
    }

    // Number of walkable surfaces stacked in column (i,j). Layers are packed
    // from 0 (highest), so this is the count of leading Walkable slots.
    public int LayerCount(int i, int j)
    {
        int baseIdx = (j * _size + i) * MaxColumnLayers;
        int count = 0;
        while (count < MaxColumnLayers && (_cells[baseIdx + count].flags & CellFlags.Walkable) != 0)
        {
            count++;
        }
        return count;
    }

    public WalkabilityCell GetLayer(int i, int j, int layer)
    {
        return _cells[(j * _size + i) * MaxColumnLayers + layer];
    }

    // True if the column sits in an unloaded chunk — the pathfinder must not
    // route through it. Distinct from "no walkable layer" (in-bounds but no
    // standable surface in the search window).
    public bool IsColumnOutOfBounds(int i, int j)
    {
        return (_cells[(j * _size + i) * MaxColumnLayers].flags & CellFlags.OutOfBounds) != 0;
    }

    // Index of the walkable layer whose surface Y is nearest worldY, or -1 if
    // the column has no walkable layer. Used to bind a world-space query point
    // (the mob's feet, a goal) to the specific stacked surface it belongs to.
    public int NearestLayer(int i, int j, float worldY)
    {
        int baseIdx = (j * _size + i) * MaxColumnLayers;
        int best = -1;
        float bestDist = float.MaxValue;
        for (int layer = 0; layer < MaxColumnLayers; layer++)
        {
            WalkabilityCell c = _cells[baseIdx + layer];
            if ((c.flags & CellFlags.Walkable) == 0)
            {
                break;
            }
            float d = Mathf.Abs(c.surfaceY - worldY);
            if (d < bestDist)
            {
                bestDist = d;
                best = layer;
            }
        }
        return best;
    }

    // Convert a (cell, layer) back to a world-space point at that layer's
    // surface, centered horizontally in the cell.
    public Vector3 CellToWorld(int i, int j, int layer)
    {
        WalkabilityCell c = _cells[(j * _size + i) * MaxColumnLayers + layer];
        return new Vector3(_originX + i + 0.5f, c.surfaceY, _originZ + j + 0.5f);
    }

    // Walks a column at (wx, wz) and fills up to MaxColumnLayers stacked
    // walkable surfaces into cells[baseIdx .. baseIdx+MaxColumnLayers), packed
    // from slot 0 (highest surface) downward. Surfaces closer than
    // MinLayerSeparation collapse onto the higher one. If the column is in an
    // unloaded chunk with no surface found above the gap, slot 0 is tagged
    // OutOfBounds (hard "do not enter"); a column with no standable surface at
    // all leaves every slot default (unwalkable).
    //
    // Top-down so the highest surface wins slot 0 — a mob on top of a wall
    // resolves to the wall top, not the trench beside it — while lower slots
    // capture the cave floor / underside of an overhang so A* can path onto
    // them.
    internal static void SampleColumn(WorldState ws, Sim sim, in TraversalProfile profile, int wx, int anchorY, int wz, WalkabilityCell[] cells, int baseIdx)
    {
        using var _profCol = Profiler.Sample("WalkabilityGrid.SampleColumn");
        SampleColumnUnprofiled(ws, sim, profile, wx, anchorY, wz, cells, baseIdx);
    }

    // SampleColumn without its Profiler section, for callers off the main
    // thread (the bake's SpawnSpotPass): the profiler's section stack is
    // main-thread state.
    internal static void SampleColumnUnprofiled(WorldState ws, Sim sim, in TraversalProfile profile, int wx, int anchorY, int wz, WalkabilityCell[] cells, int baseIdx)
    {
        for (int layer = 0; layer < MaxColumnLayers; layer++)
        {
            cells[baseIdx + layer] = default;
        }

        int found = 0;
        int lastSurfaceY = int.MaxValue; // highest stored surface (for separation dedup)
        int floorY = anchorY - SurfaceSearchRadius;
        int wy = anchorY + SurfaceSearchRadius;

        while (wy >= floorY)
        {
            if (!ws.IsInBounds(wx, wy, wz))
            {
                // Unloaded voxel: everything below in this column is unknown.
                // Keep whatever surfaces we found above it; if none, the whole
                // column is do-not-enter.
                if (found == 0)
                {
                    cells[baseIdx].flags = CellFlags.OutOfBounds;
                }
                return;
            }
            int here = ws.GetBlockWorld(wx, wy, wz);
            if (Blocks.IsSolid(here))
            {
                wy--;
                continue;
            }

            // Air or water. Need solid (or the floor of a water body) below.
            if (!ws.IsInBounds(wx, wy - 1, wz))
            {
                if (found == 0)
                {
                    cells[baseIdx].flags = CellFlags.OutOfBounds;
                }
                return;
            }

            if (Blocks.IsWater(here))
            {
                // Only the top voxel of a water body is a surface; we hit it
                // first scanning top-down. Find the body's bottom so we can
                // skip past it (and price wade vs swim by depth).
                int waterBottom = wy;
                while (waterBottom - 1 >= floorY && ws.IsInBounds(wx, waterBottom - 1, wz)
                    && Blocks.IsWater(ws.GetBlockWorld(wx, waterBottom - 1, wz)))
                {
                    waterBottom--;
                }
                // Wade vs swim by column depth (mirrors Mob.UpdateWaterState).
                int thresholdVoxels = Mathf.Max(1, Mathf.FloorToInt(profile.swimDepthThreshold));
                int probeY = wy - (thresholdVoxels - 1);
                bool swimming = ws.IsInBounds(wx, probeY, wz) && Blocks.IsWater(ws.GetBlockWorld(wx, probeY, wz));
                // A land mob (avoidsDeepWater) wades shallow water but treats a
                // swim-depth column as a wall — it only ends up swimming when
                // knocked in, so we never route it there.
                bool deepBlocked = swimming && profile.AvoidsDeepWater;
                // A water-bound mob's only footing is swim-depth water: wading
                // depth is ground to it, which it cannot walk, so the shallows
                // are as closed to it as the bank and it can't wedge in them.
                bool shallowBlocked = !swimming && !profile.CanTraverseLand;
                if (profile.CanSwim && !deepBlocked && !shallowBlocked && (found == 0 || lastSurfaceY - wy >= MinLayerSeparation)
                    && ColumnFits(ws, profile, wx, wy, wz, out float waterWallCost))
                {
                    WalkabilityCell wc = default;
                    wc.surfaceY = (short)wy;
                    wc.flags = CellFlags.Walkable | CellFlags.Water;
                    if (swimming)
                    {
                        wc.flags |= CellFlags.Swim;
                    }
                    wc.cost = (swimming ? profile.swimCost : profile.waterCost) * waterWallCost;
                    cells[baseIdx + found] = wc;
                    lastSurfaceY = wy;
                    found++;
                    if (found >= MaxColumnLayers)
                    {
                        return;
                    }
                }
                // Jump below the water body so we don't re-enter it per voxel.
                wy = waterBottom - 1;
                continue;
            }

            // Dry surface: air over solid.
            if (!Blocks.IsSolid(ws.GetBlockWorld(wx, wy - 1, wz)))
            {
                wy--;
                continue;
            }

            // Water-bound mobs can't stand on dry land — skip dry surfaces
            // entirely so A* confines them to the water body. (Water cells above
            // were already stored by the water branch and gated on CanSwim.)
            if (!profile.CanTraverseLand)
            {
                wy--;
                continue;
            }

            // Vertical clearance above the surface — a mob can't stand in a
            // slot shorter than the headroom it needs.
            bool blocked = false;
            for (int h = 1; h < profile.verticalClearance; h++)
            {
                if (!ws.IsInBounds(wx, wy + h, wz) || Blocks.IsSolid(ws.GetBlockWorld(wx, wy + h, wz)))
                {
                    blocked = true;
                    break;
                }
            }
            // Reject if a path-blocking entity (tree, chest) occupies a cell
            // the mob would stand in.
            if (!blocked && sim != null)
            {
                for (int h = 0; h < profile.verticalClearance; h++)
                {
                    if (sim.IsPathBlocked(wx, wy + h, wz))
                    {
                        blocked = true;
                        break;
                    }
                }
            }
            if (blocked)
            {
                wy--;
                continue;
            }

            if ((found == 0 || lastSurfaceY - wy >= MinLayerSeparation)
                && ColumnFits(ws, profile, wx, wy, wz, out float wallCost))
            {
                // Tag (don't reject) cells inside a hazard's danger zone — the
                // surface is still walkable, just flagged so wander/normal
                // pathing can route around it. Same band as the blocker check.
                CellFlags hazardFlag = CellFlags.None;
                if (sim != null)
                {
                    for (int h = 0; h < profile.verticalClearance; h++)
                    {
                        if (sim.IsHazard(wx, wy + h, wz))
                        {
                            hazardFlag = CellFlags.Hazard;
                            break;
                        }
                    }
                }

                // Safety-zone footprint (flat XZ disc, Y-independent). Tagged
                // here mob-agnostically; only a hostile profile's pathfinder
                // routes around it.
                CellFlags safeFlag = (sim != null && sim.IsInSafeZone(wx + 0.5f, wz + 0.5f))
                    ? CellFlags.SafeZone
                    : CellFlags.None;

                // Fold the ground block's speed multiplier into the cell cost as
                // its inverse — a slow block (mud, deep sand) costs more to cross
                // so routes prefer faster footing (roads, packed ground), the
                // same multiplier the player/mob locomotion applies to actual
                // speed. Resolved overlay-aware at Y=wy so it lands on the floor
                // voxel below (wy-1), matching the runtime GroundTypeResolver path.
                float blockSpeedCost = 1f;
                BlockData ground = GroundTypeResolver.ResolveBlock(ws, new Vector3(wx + 0.5f, wy, wz + 0.5f));
                if (ground != null && ground.speedMultiplier > 0.01f)
                {
                    blockSpeedCost = 1f / ground.speedMultiplier;
                }

                WalkabilityCell wc = default;
                wc.surfaceY = (short)wy;
                wc.flags = CellFlags.Walkable | hazardFlag | safeFlag;
                wc.cost = wallCost * blockSpeedCost;
                cells[baseIdx + found] = wc;
                lastSurfaceY = wy;
                found++;
                if (found >= MaxColumnLayers)
                {
                    return;
                }
            }
            wy--;
        }
    }

    // Horizontal body-fit + wall-proximity test for a candidate surface whose
    // standing voxel is (wx, wy, wz). The mob is modeled as a disk of radius
    // profile.clearanceRadius centered in the cell; we scan the surrounding
    // solid voxels across the mob's standing band [wy, wy+verticalClearance)
    // and find the nearest one. Returns false (do-not-stand) if the disk
    // overlaps any solid — the body physically can't fit. Otherwise returns
    // true and sets wallCostMultiplier to a soft penalty (>=1) that grows as
    // the nearest wall approaches within WallAvoidMargin of the body edge, so
    // A* steers toward open centerlines without sealing narrow corridors.
    //
    // Distances are exact closest-point disk-vs-voxel-footprint tests, so the
    // rule is self-tuning by body size: a 0.4 mob clears a wall-flush 1m cell
    // (0.1m gap) but a 0.6 mob does not, and a 1-wide tunnel stays passable
    // for the former because every cell is penalized equally.
    internal static bool ColumnFits(WorldState ws, in TraversalProfile profile, int wx, int wy, int wz, out float wallCostMultiplier)
    {
        wallCostMultiplier = 1f;
        float radius = profile.clearanceRadius;
        // Solids past this Chebyshev ring can't reach the disk or its margin.
        int ring = Mathf.CeilToInt(radius + WallAvoidMargin);
        int band = Mathf.Max(1, profile.verticalClearance);
        float nearestGap = float.MaxValue; // body-edge-to-wall distance, min over neighbours

        for (int ndz = -ring; ndz <= ring; ndz++)
        {
            for (int ndx = -ring; ndx <= ring; ndx++)
            {
                if (ndx == 0 && ndz == 0)
                {
                    continue; // own column: already known air at the surface
                }
                // Closest point of neighbour voxel [ndx,ndx+1]x[ndz,ndz+1]
                // (cell-local coords) to the cell center at (0.5, 0.5).
                float ddx = 0.5f - Mathf.Clamp(0.5f, ndx, ndx + 1);
                float ddz = 0.5f - Mathf.Clamp(0.5f, ndz, ndz + 1);
                float dist = Mathf.Sqrt(ddx * ddx + ddz * ddz);
                float gap = dist - radius;
                if (gap >= WallAvoidMargin)
                {
                    continue; // too far to fail the fit or contribute a penalty
                }
                bool solid = false;
                for (int h = 0; h < band; h++)
                {
                    int sx = wx + ndx;
                    int sy = wy + h;
                    int sz = wz + ndz;
                    // Unknown (unloaded) neighbours are treated as non-blocking;
                    // column-level OutOfBounds already gates do-not-enter.
                    if (ws.IsInBounds(sx, sy, sz) && Blocks.IsSolid(ws.GetBlockWorld(sx, sy, sz)))
                    {
                        solid = true;
                        break;
                    }
                }
                if (!solid)
                {
                    continue;
                }
                if (gap < 0f)
                {
                    return false; // disk overlaps a wall — mob can't stand here
                }
                if (gap < nearestGap)
                {
                    nearestGap = gap;
                }
            }
        }

        if (nearestGap < WallAvoidMargin)
        {
            float t = 1f - nearestGap / WallAvoidMargin; // 1 at touching, 0 at margin edge
            wallCostMultiplier = 1f + WallProximityCost * t;
        }
        return true;
    }
}

// Process-wide cache of walkability samples, one TILE per chunk column per
// height band per profile. A tile holds the exact SampleColumn result for each
// of its 16x16 voxel columns, so a window assembled from tiles is identical to
// sampling the window directly with the same anchor: tiling changes how much is
// shared, never what a column reads.
//
// Why tiles, not windows: SampleColumn costs ~6 us, and a window keyed on the
// mob's position had to be resampled whole (~1500 columns) every few metres of
// travel even though almost all of it overlapped a window already cached. A
// tile is shared by every same-profile body whose window touches it, so a mob
// walking into a new chunk usually finds its tiles already sampled.
//
// Lifetime: tiles live until unused for TtlMs (SweepStale) or until something
// a column reads changes: a voxel write in their chunk or a neighbour
// (InvalidateChunk), or a path blocker, hazard or safe zone appearing or
// leaving over one of their columns (InvalidateColumn / InvalidateDisc).
public static class SharedWalkabilityCache
{
    private const int TileSize = ChunkState.SIZE;
    private const int TileShift = 4;

    // The scan anchor is quantized to bands this tall, and every column of a
    // band is scanned from its centre. SampleColumn searches
    // +/-SurfaceSearchRadius around the anchor, so a body anywhere in the band
    // keeps its surface well inside the scan.
    private const int BandHeight = 4;
    private const int BandShift = 2;

    private const long TtlMs = 10_000;

    // Hard cap against unbounded growth as the player roams; a tile is
    // TileSize^2 x MaxColumnLayers cells (8 KB). Eviction drops the oldest
    // quarter when it trips.
    private const int MaxEntries = 4096;

    private sealed class Tile
    {
        public readonly WalkabilityCell[] Cells = new WalkabilityCell[TileSize * TileSize * WalkabilityGrid.MaxColumnLayers];
        public ulong LastUsedMs;
    }

    private readonly struct Key : System.IEquatable<Key>
    {
        public readonly int Tx;
        public readonly int Tz;
        public readonly int Band;
        public readonly TraversalProfile Profile;

        public Key(int tx, int tz, int band, in TraversalProfile profile)
        {
            Tx = tx;
            Tz = tz;
            Band = band;
            Profile = profile;
        }

        public bool Equals(Key o) => Tx == o.Tx && Tz == o.Tz && Band == o.Band && Profile.Equals(o.Profile);
        public override bool Equals(object obj) => obj is Key k && Equals(k);
        public override int GetHashCode()
        {
            unchecked
            {
                int h = Tx * 73856093;
                h ^= Tz * 83492791;
                h ^= Band * 19349663;
                h ^= Profile.GetHashCode();
                return h;
            }
        }
    }

    private static readonly System.Collections.Generic.Dictionary<Key, Tile> _cache = new();
    private static readonly System.Collections.Generic.List<Key> _scratchKeys = new();
    // Tiles whose entity-derived flags changed, dropped in one pass before the
    // next read: a chunk's props register hundreds of blocker cells as they
    // stream in, and a cache scan per cell would cost more than the samples.
    private static readonly System.Collections.Generic.HashSet<Godot.Vector2I> _staleTiles = new();
    public static int EntryCount => _cache.Count;

    // Bumped by every invalidation, so a memo kept outside this cache
    // (PlayerWalkField) can tell its samples may be stale.
    public static int Epoch { get; private set; }

    // Fill dst (size x size columns, MaxColumnLayers each, row-major from
    // (originX, originZ)) from the tiles it overlaps, sampling any tile missing.
    public static void CopyWindow(WorldState ws, Sim sim, in TraversalProfile profile,
        int originX, int originZ, int anchorWorldY, int size, WalkabilityCell[] dst)
    {
        const int L = WalkabilityGrid.MaxColumnLayers;
        DropStaleTiles();
        int band = anchorWorldY >> BandShift;
        ulong now = Godot.Time.GetTicksMsec();
        int endX = originX + size;
        int endZ = originZ + size;
        for (int tz = originZ >> TileShift; tz <= (endZ - 1) >> TileShift; tz++)
        {
            int tileZ0 = tz << TileShift;
            int z0 = System.Math.Max(originZ, tileZ0);
            int z1 = System.Math.Min(endZ, tileZ0 + TileSize);
            for (int tx = originX >> TileShift; tx <= (endX - 1) >> TileShift; tx++)
            {
                int tileX0 = tx << TileShift;
                int x0 = System.Math.Max(originX, tileX0);
                int x1 = System.Math.Min(endX, tileX0 + TileSize);
                Tile tile = GetOrSample(ws, sim, profile, tx, tz, band, now);
                int run = (x1 - x0) * L;
                for (int z = z0; z < z1; z++)
                {
                    int src = ((z - tileZ0) * TileSize + (x0 - tileX0)) * L;
                    int dstIdx = ((z - originZ) * size + (x0 - originX)) * L;
                    System.Array.Copy(tile.Cells, src, dst, dstIdx, run);
                }
            }
        }
    }

    private static Tile GetOrSample(WorldState ws, Sim sim, in TraversalProfile profile, int tx, int tz, int band, ulong now)
    {
        var key = new Key(tx, tz, band, profile);
        if (_cache.TryGetValue(key, out Tile hit))
        {
            hit.LastUsedMs = now;
            Profiler.IncrementCounter("walkability_cache_hits");
            return hit;
        }
        Profiler.IncrementCounter("walkability_cache_misses");

        var tile = new Tile { LastUsedMs = now };
        int anchorY = (band << BandShift) + BandHeight / 2;
        int tileX0 = tx << TileShift;
        int tileZ0 = tz << TileShift;
        for (int j = 0; j < TileSize; j++)
        {
            for (int i = 0; i < TileSize; i++)
            {
                WalkabilityGrid.SampleColumn(ws, sim, profile, tileX0 + i, anchorY, tileZ0 + j,
                    tile.Cells, (j * TileSize + i) * WalkabilityGrid.MaxColumnLayers);
            }
        }
        _cache[key] = tile;
        if (_cache.Count > MaxEntries)
        {
            EvictOldest();
        }
        return tile;
    }

    private static void EvictOldest()
    {
        int target = MaxEntries * 3 / 4;
        var entries = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<Key, Tile>>(_cache);
        entries.Sort((a, b) => a.Value.LastUsedMs.CompareTo(b.Value.LastUsedMs));
        int toRemove = _cache.Count - target;
        for (int i = 0; i < toRemove; i++)
        {
            _cache.Remove(entries[i].Key);
        }
    }

    // A blocker, hazard or safe-zone cell changed over this voxel column. These
    // are read only at the column itself (never by a neighbour's ColumnFits), so
    // only its own tile goes stale.
    public static void InvalidateColumn(int wx, int wz)
    {
        _staleTiles.Add(new Godot.Vector2I(wx >> TileShift, wz >> TileShift));
        Epoch++;
    }

    // Every tile a safe-zone disc can touch.
    public static void InvalidateDisc(float cx, float cz, float radius)
    {
        int tx0 = Godot.Mathf.FloorToInt(cx - radius) >> TileShift;
        int tx1 = Godot.Mathf.FloorToInt(cx + radius) >> TileShift;
        int tz0 = Godot.Mathf.FloorToInt(cz - radius) >> TileShift;
        int tz1 = Godot.Mathf.FloorToInt(cz + radius) >> TileShift;
        for (int tz = tz0; tz <= tz1; tz++)
        {
            for (int tx = tx0; tx <= tx1; tx++)
            {
                _staleTiles.Add(new Godot.Vector2I(tx, tz));
            }
        }
        Epoch++;
    }

    private static void DropStaleTiles()
    {
        if (_staleTiles.Count == 0)
        {
            return;
        }
        _scratchKeys.Clear();
        foreach (Key key in _cache.Keys)
        {
            if (_staleTiles.Contains(new Godot.Vector2I(key.Tx, key.Tz)))
            {
                _scratchKeys.Add(key);
            }
        }
        for (int i = 0; i < _scratchKeys.Count; i++)
        {
            _cache.Remove(_scratchKeys[i]);
        }
        _staleTiles.Clear();
    }

    // Drops every tile in the chunk column at chunkCoord and its eight
    // neighbours: ColumnFits reads past a column's own voxels, so a write at a
    // chunk's edge changes columns in the tile beside it. Every band goes,
    // since a column's +/-SurfaceSearchRadius scan crosses chunk layers.
    public static void InvalidateChunk(Godot.Vector3I chunkCoord)
    {
        Epoch++;
        _scratchKeys.Clear();
        foreach (Key key in _cache.Keys)
        {
            if (System.Math.Abs(key.Tx - chunkCoord.X) <= 1 && System.Math.Abs(key.Tz - chunkCoord.Z) <= 1)
            {
                _scratchKeys.Add(key);
            }
        }
        for (int i = 0; i < _scratchKeys.Count; i++)
        {
            _cache.Remove(_scratchKeys[i]);
        }
    }

    // Drop tiles that haven't been touched in a while. Driven from Sim.Tick
    // on the spawn-cleanup interval — must stay on a real gameplay tick, NOT a
    // diagnostics path, or it silently stops running in shipping builds.
    public static void SweepStale()
    {
        ulong now = Godot.Time.GetTicksMsec();
        _scratchKeys.Clear();
        foreach (var kv in _cache)
        {
            if (now - kv.Value.LastUsedMs > (ulong)TtlMs)
            {
                _scratchKeys.Add(kv.Key);
            }
        }
        for (int i = 0; i < _scratchKeys.Count; i++)
        {
            _cache.Remove(_scratchKeys[i]);
        }
    }
}
