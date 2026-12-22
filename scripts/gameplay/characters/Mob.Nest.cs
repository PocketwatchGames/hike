using System.Collections.Generic;
using Godot;

// Mob — a nest (SpeciesData.nest): keeps its brood's count on its sim state
// (NestState) and gives that count bodies. The first tick after the nest
// materializes places every missing body in a ring around it, away from the
// player; after that a missing body comes out beside the nest (prespawnMinRadius
// to emergeMaxRadius), one per emergeIntervalSeconds. Never AT the nest: a
// body's spawn point is its home, and its resting behaviour returns there. Runs in the cold band — the deadline is on the sim
// clock, so tick granularity only delays a spawn, never loses one.
public partial class Mob
{
    // Main-thread scratch shared by every nest; a ring flood is rare (a nest load).
    private static readonly WalkabilityGrid NestRingGrid = new();
    private static readonly List<Vector3> NestRingCells = new();

    // False until this NODE has placed its brood once; a reloaded nest is a new node.
    private bool _nestPrespawned;
    private ulong _nextEmergeMs;

    private void TickNest()
    {
        NestState nest = _simState.Nest;
        NestData data = _simState.Species?.nest;
        if (nest == null || data == null || data.brood == null || _world == null)
        {
            return;
        }
        ulong now = _world.GameTimeMs;
        nest.AdvanceTo(now, data);
        int missing = nest.MissingBodies();
        if (!_nestPrespawned)
        {
            _nestPrespawned = true;
            _nextEmergeMs = now + EmergeIntervalMs(data);
            PrespawnBrood(data, missing);
            return;
        }
        if (missing <= 0 || now < _nextEmergeMs)
        {
            return;
        }
        _nextEmergeMs = now + EmergeIntervalMs(data);
        if (!CollectNestRing(data, data.emergeMaxRadius, minPlayerDistance: 0f))
        {
            return;
        }
        Vector3 cell = NestRingCells[GD.RandRange(0, NestRingCells.Count - 1)];
        NestRingCells.Clear();
        _world.SpawnBrood(this, data, cell, (float)GD.RandRange(-Mathf.Pi, Mathf.Pi));
    }

    // Fills NestRingCells with standable cells reachable from the nest, between
    // prespawnMinRadius and maxRadius, inside entity range and at least
    // minPlayerDistance from the player. False (and empty) when there are none.
    // The flood WALKS, as a chest's loot ejection does: stride steps only, no
    // mantles, no drops, no further than maxRadius along the ground. Never the
    // brood's own profile: a climber's or flier's skips every height cap, and
    // the nav grid has no ceilings, so a tunnel nest flooded up through the rock
    // onto the hilltop over it.
    private bool CollectNestRing(NestData data, float maxRadius, float minPlayerDistance)
    {
        NestRingCells.Clear();
        MobData broodMob = data.brood.mob;
        if (broodMob == null)
        {
            return false;
        }
        float minRadius = Mathf.Min(data.prespawnMinRadius, maxRadius);
        var onFoot = new TraversalProfile(broodMob.strideHeight, broodMob.maxStepHeight, broodMob.maxFallHeight,
            broodMob.clearanceRadius, broodMob.verticalClearance, broodMob.swimDepthThreshold);
        int maxPath = Mathf.CeilToInt(maxRadius);
        NavigationGoals.CollectReachableStandableCells(_world, onFoot, NestRingGrid, GlobalPosition,
            minRadius, maxRadius, maxPath, allowFalling: false, NestRingCells, maxPath, allowMantle: false);

        Vector3? playerPos = _world.player?.GlobalPosition;
        float minPlayerSq = minPlayerDistance * minPlayerDistance;
        for (int i = NestRingCells.Count - 1; i >= 0; i--)
        {
            Vector3 cell = NestRingCells[i];
            bool nearPlayer = playerPos != null && cell.DistanceSquaredTo(playerPos.Value) < minPlayerSq;
            if (nearPlayer || !_world.IsInEntityRange(cell))
            {
                NestRingCells.RemoveAtSwap(i);
            }
        }
        return NestRingCells.Count > 0;
    }

    private static ulong EmergeIntervalMs(NestData data)
    {
        return (ulong)Mathf.Max(0f, data.emergeIntervalSeconds * 1000f);
    }

    private void PrespawnBrood(NestData data, int count)
    {
        if (count <= 0)
        {
            return;
        }
        if (!CollectNestRing(data, data.prespawnMaxRadius, data.prespawnMinPlayerDistance))
        {
            return;
        }

        // Without replacement, so two bodies never share a cell. Whatever finds no
        // cell comes out beside the nest on later ticks.
        for (int n = 0; n < count && NestRingCells.Count > 0; n++)
        {
            int pick = GD.RandRange(0, NestRingCells.Count - 1);
            Vector3 cell = NestRingCells[pick];
            NestRingCells.RemoveAtSwap(pick);
            _world.SpawnBrood(this, data, cell, (float)GD.RandRange(-Mathf.Pi, Mathf.Pi));
        }
        NestRingCells.Clear();
    }

    // A brood died: the nest's count drops and its timer starts.
    private void NotifyNestOfDeath()
    {
        MobSimState nestState = _simState.BroodOf;
        NestData data = nestState?.Species?.nest;
        if (nestState?.Nest == null || data == null || _world == null)
        {
            return;
        }
        nestState.Nest.OnBroodDied(_world.GameTimeMs, data);
    }
}
