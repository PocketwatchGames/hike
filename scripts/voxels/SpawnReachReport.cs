using System.Collections.Generic;
using System.IO;
using Godot;

// What the spawn reach pass did to a painted world's spawn spots, for the
// painter to draw: the spots it dropped as unreachable, and the ones kept only
// because a reach seed's flood reached them. Spots kept by the natural flood
// are not listed.
//
// A bake OUTPUT, written beside the .hike (`<world>.hike.reach`, gitignored and
// never shipped), because the painter has no baked world to run the flood on.
// It describes the bake that wrote it; the painter says so when the document
// has changed since.
public class SpawnReachReport
{
    public const string SUFFIX = ".reach";

    public enum EKind : byte
    {
        Dropped = 1,
        Seeded = 2,
    }

    public struct SetCount
    {
        public string Label;
        public int Total;
        public int Dropped;
    }

    // WorldMapData.HashDocument of the document as it was baked; the painter
    // compares it with the document now.
    public string DocumentHash = "";

    // Each entry's cell is the one a body stands in; the floor is the voxel below.
    public readonly List<(Vector3I cell, EKind kind)> Spots = new();
    public readonly List<SetCount> Sets = new();

    private Dictionary<long, List<(int floor, EKind kind)>> _columns;

    public static string PathFor(string hikePath)
    {
        return ProjectSettings.GlobalizePath(hikePath) + SUFFIX;
    }

    // The kind of spot listed on the floor drawn at (wx, wz), if any. The map's
    // floor is the document's, so a graded or stamped floor can sit a voxel or
    // two off the baked one; the nearest listed floor within that slack counts.
    public bool TryKindAt(int wx, int wz, int floor, out EKind kind)
    {
        kind = 0;
        _columns ??= BuildColumns();
        if (!_columns.TryGetValue(ColumnKey(wx, wz), out List<(int floor, EKind kind)> list))
        {
            return false;
        }
        int best = FLOOR_SLACK + 1;
        foreach ((int f, EKind k) in list)
        {
            int d = Mathf.Abs(f - floor);
            if (d < best)
            {
                best = d;
                kind = k;
            }
        }
        return best <= FLOOR_SLACK;
    }

    public bool Write(string path)
    {
        string tmp = path + ".tmp";
        try
        {
            using (var w = new BinaryWriter(File.Create(tmp)))
            {
                w.Write(MAGIC);
                w.Write(VERSION);
                w.Write(DocumentHash ?? "");
                w.Write(Sets.Count);
                foreach (SetCount s in Sets)
                {
                    w.Write(s.Label ?? "");
                    w.Write(s.Total);
                    w.Write(s.Dropped);
                }
                w.Write(Spots.Count);
                foreach ((Vector3I cell, EKind kind) in Spots)
                {
                    w.Write(cell.X);
                    w.Write(cell.Y);
                    w.Write(cell.Z);
                    w.Write((byte)kind);
                }
            }
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (IOException e)
        {
            GD.PushError($"SpawnReachReport: could not write '{path}': {e.Message}");
            return false;
        }
    }

    // Null when there is no report, or it is not this version (re-bake).
    public static SpawnReachReport Read(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            using var r = new BinaryReader(File.OpenRead(path));
            if (r.ReadInt32() != MAGIC || r.ReadInt32() != VERSION)
            {
                return null;
            }
            var report = new SpawnReachReport { DocumentHash = r.ReadString() };
            int sets = r.ReadInt32();
            for (int i = 0; i < sets; i++)
            {
                report.Sets.Add(new SetCount { Label = r.ReadString(), Total = r.ReadInt32(), Dropped = r.ReadInt32() });
            }
            int spots = r.ReadInt32();
            for (int i = 0; i < spots; i++)
            {
                var cell = new Vector3I(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                report.Spots.Add((cell, (EKind)r.ReadByte()));
            }
            return report;
        }
        catch (IOException e)
        {
            GD.PushWarning($"SpawnReachReport: could not read '{path}': {e.Message}");
            return null;
        }
    }

    private Dictionary<long, List<(int floor, EKind kind)>> BuildColumns()
    {
        var columns = new Dictionary<long, List<(int, EKind)>>();
        foreach ((Vector3I cell, EKind kind) in Spots)
        {
            long key = ColumnKey(cell.X, cell.Z);
            if (!columns.TryGetValue(key, out List<(int, EKind)> list))
            {
                list = new List<(int, EKind)>(1);
                columns[key] = list;
            }
            list.Add((cell.Y - 1, kind));
        }
        return columns;
    }

    private static long ColumnKey(int wx, int wz)
    {
        return ((long)wx << 32) | (uint)wz;
    }

    private const int MAGIC = 0x48524348; // "HCRH"
    private const int VERSION = 1;
    private const int FLOOR_SLACK = 2;
}
