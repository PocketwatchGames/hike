using System.Collections.Generic;
using System.Text;
using Godot;

// Reports which course each `.hikescene` keeps its floor on, then quits. A scene's
// y=0 is the first AIR course and its floor is y=-1 (SubscenePlacement
// .SeatOverFloor): that is what the painter and worldgen seat on the ground, so a
// scene built with its floor at y=0 stamps a metre high. Nothing else catches it
// before a bake shows a floating house.
//
// The failure is a scene with NOTHING on its floor course (y=-1) and something
// over it: stamped, it hovers a metre over the ground with a gap beneath. Which
// course is "the floor" is not judged beyond that — a bridge's deck may stand
// above its abutments, a tower may be mostly walls — so the coverage of both
// courses is printed for a reader to sanity-check.
//
// `--headless -- "subscene_check 1"`, self-quitting, no world.
public static class SubsceneCheck
{
    private const string ResourceRoot = "res://resources";

    public static void RunAndQuit(SceneTree tree)
    {
        Blocks.Bind();
        var paths = new List<string>();
        ResourceCheck.Collect(ResourceRoot, paths, "." + WorldEditor.SCENE_FILE_EXTENSION);
        paths.Sort(System.StringComparer.Ordinal);

        var sb = new StringBuilder();
        int wrong = 0;
        foreach (string path in paths)
        {
            SubsceneState sub;
            try
            {
                sub = SubsceneFile.Read(path);
            }
            catch (System.Exception e)
            {
                sb.AppendLine($"  FAIL {path.GetFile()}: {e.Message}");
                wrong++;
                continue;
            }
            int atFloor = CountCovered(sub, -1);
            int atAir = CountCovered(sub, 0);
            string verdict;
            if (atFloor == 0 && atAir > 0)
            {
                verdict = "FAIL nothing on y=-1 - stamps a metre over the ground";
                wrong++;
            }
            else if (atFloor == 0)
            {
                verdict = "nothing on y=-1 or y=0 - check by eye";
            }
            else
            {
                verdict = "ok";
            }
            sb.AppendLine($"  {path.GetFile(),-32} y {-Mathf.RoundToInt(sub.Anchor.Y),3}..{sub.Size.Y - 1 - Mathf.RoundToInt(sub.Anchor.Y),-3}"
                + $" cover@-1={atFloor,-4} cover@0={atAir,-4} {verdict}");
        }
        GD.Print($"[subscene_check] {paths.Count} scenes, floor course y=-1");
        GD.Print(sb.ToString().TrimEnd());
        GD.Print(wrong == 0 ? "[subscene_check] ok" : $"[subscene_check] FAIL: {wrong} scenes");
        tree.Quit();
    }

    // Footprint columns with geometry at authoring Y `y`.
    private static int CountCovered(SubsceneState sub, int y)
    {
        int ly = y + Mathf.RoundToInt(sub.Anchor.Y);
        if (ly < 0 || ly >= sub.Size.Y)
        {
            return 0;
        }
        int count = 0;
        for (int x = 0; x < sub.Size.X; x++)
        {
            for (int z = 0; z < sub.Size.Z; z++)
            {
                if (Solid(sub, x, ly, z))
                {
                    count++;
                }
            }
        }
        return count;
    }

    // Plain scene air is never stamped, so only authored geometry counts.
    private static bool Solid(SubsceneState sub, int x, int ly, int z)
    {
        return ly >= 0 && ly < sub.Size.Y
            && sub.PresenceMask[x, ly, z]
            && Blocks.HasGeometry(sub.Voxels[x, ly, z]);
    }
}
