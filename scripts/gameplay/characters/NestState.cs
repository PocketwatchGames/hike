using System.Collections.Generic;
using Godot;

// A nest's brood (see NestData), on the nest's MobSimState. The count is the
// truth and is saved; the bodies are transient and are re-made from it.
public class NestState
{
    // Brood that exist, with a body or not. A brood whose body unloaded alive is
    // still counted — it went back into the nest. Only a death lowers it.
    public int BroodCount;
    // GameTimeMs the next brood is due; 0 while the brood is full. A deadline
    // rather than an accumulator, so it keeps running while the nest is unloaded
    // and AdvanceTo catches up on return.
    public ulong NextSpawnMs;
    // Brood with a live body. On the state rather than the nest node, so a body
    // that outlives the nest's own chunk reload (a stray) is still counted
    // against the reloaded nest. Runtime only.
    public readonly List<Mob> Resident = new();

    public void AdvanceTo(ulong nowMs, NestData data)
    {
        if (BroodCount >= data.maxBrood)
        {
            NextSpawnMs = 0;
            return;
        }
        ulong intervalMs = (ulong)Mathf.Max(1f, data.spawnIntervalSeconds * 1000f);
        if (NextSpawnMs == 0)
        {
            NextSpawnMs = nowMs + intervalMs;
            return;
        }
        while (BroodCount < data.maxBrood && nowMs >= NextSpawnMs)
        {
            BroodCount++;
            NextSpawnMs += intervalMs;
        }
        if (BroodCount >= data.maxBrood)
        {
            NextSpawnMs = 0;
        }
    }

    public void OnBroodDied(ulong nowMs, NestData data)
    {
        BroodCount = Mathf.Max(0, BroodCount - 1);
        AdvanceTo(nowMs, data);
    }

    public void Reset(NestData data)
    {
        BroodCount = data.PrespawnCount();
        NextSpawnMs = 0;
    }

    // Brood counted but without a body right now.
    public int MissingBodies()
    {
        for (int i = Resident.Count - 1; i >= 0; i--)
        {
            Mob mob = Resident[i];
            if (!GodotObject.IsInstanceValid(mob) || mob.IsQueuedForDeletion() || !mob.alive)
            {
                Resident.RemoveAt(i);
            }
        }
        return Mathf.Max(0, BroodCount - Resident.Count);
    }
}
