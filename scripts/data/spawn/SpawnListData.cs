using Godot;
using Godot.Collections;

// Authored list of things to place, used by the per-zone WorldGen scan passes
// (ZoneGenData.surfaceEntities, caveEntities),
// by the world-map painter's ambient sets, and by the fixture / POI / subscene
// placements.
//
// A SpawnListRow is a shared SpawnEntryData plus this list's own rate and
// conditions for it — so the file reads as a list of named things, and one well.tres is named
// by every list that wants a well rather than re-authored in each. Wrapping the
// array in a resource lets several zones share the whole list too (all four
// biomes pointing at one cave_entities_default.tres).
//
// Differs from SpawnGroupData (cluster around an anchor) in that the WorldGen
// loop scans candidate columns / cave cells, rolls each row's
// squareMetersPerSpawn area chance once per candidate, and spawns on a hit.
[GlobalClass]
public partial class SpawnListData : Resource
{
    [Export] public Array<SpawnListRow> rows = new();

    // Managed mirror of rows: the painter's map preview and the rest roll read
    // them per column / per spawn spot, and a Godot.Collections.Array marshals a
    // Variant on every index and on .Count. Safe to cache without
    // invalidation because *Data is immutable after load.
    private SpawnListRow[] _rowsFlat;

    public SpawnListRow[] RowsFlat
    {
        get
        {
            if (_rowsFlat == null)
            {
                Godot.Collections.Array<SpawnListRow> src = rows;
                int n = src?.Count ?? 0;
                _rowsFlat = new SpawnListRow[n];
                for (int i = 0; i < n; i++)
                {
                    _rowsFlat[i] = src[i];
                }
            }
            return _rowsFlat;
        }
    }

    // Union of every row's bands, so a scan can skip a list with nothing for
    // the band it is scanning without walking its rows. Cached without
    // invalidation because *Data is immutable after load.
    private ESpawnBand? _bands;

    public bool HasRowsIn(ESpawnBand band)
    {
        if (_bands == null)
        {
            ESpawnBand union = ESpawnBand.None;
            if (rows != null)
            {
                foreach (SpawnListRow row in rows)
                {
                    if (row?.entry != null)
                    {
                        union |= row.bands;
                    }
                }
            }
            _bands = union;
        }
        return (_bands.Value & band) != 0;
    }
}
