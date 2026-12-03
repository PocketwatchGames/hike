using System.IO;
using Godot;

// One collected treasure map: where it points and how it is drawn, copied off its
// TreasureMapTeachable when charted. It only points at the treasure — the actual
// buried object exists independently in the world. Held in SimState.TreasureMaps
// and serialized by SaveGame; the map removes itself when its tracked object is
// unearthed (BuriedSpot.Dig → SimState.RemoveTreasureMapAt). Runtime state, not
// authored data.
public class TreasureMapState
{
    // Surface world position the X marks — the buried object's location. The
    // treasure-map render centers here, and the map is matched to the dug spot
    // by this position.
    public Vector3 DigLocation;

    // Map heading in radians, fed to the minimap shader's map_rotation.
    public float MapRotation;

    // Metres from the dig spot to the top edge of the drawn map.
    public float ViewRadiusMeters;

    // The drawn disc round the dig spot, and the noise band either side of its
    // edge (the shader's reveal_radius_meters / reveal_margin_meters).
    public float RevealRadiusMeters;
    public float RevealMarginMeters;

    // False until the player has displayed this map on the world-map screen. Drives
    // the selector's "unread" highlight and the pulsing change-map hint.
    public bool Viewed;

    public TreasureMapState()
    {
    }

    public TreasureMapState(Vector3 digLocation, TreasureMapTeachable look)
    {
        DigLocation = digLocation;
        MapRotation = look.ResolveRotation(digLocation);
        ViewRadiusMeters = look.viewRadiusMeters;
        RevealRadiusMeters = look.revealRadiusMeters;
        RevealMarginMeters = look.revealNoiseMarginMeters;
    }

    // Deterministic per-location heading so a map's orientation is fixed
    // (predetermined by the treasure's position), not re-rolled each read —
    // two maps to the same hole are drawn the same way up.
    public static float DeriveRotation(Vector3 location)
    {
        int h = (Mathf.RoundToInt(location.X) * 73856093) ^ (Mathf.RoundToInt(location.Z) * 19349663);
        return (h & 0xFFFF) / 65535f * Mathf.Tau;
    }

    public void Serialize(BinaryWriter w)
    {
        w.Write(DigLocation.X);
        w.Write(DigLocation.Y);
        w.Write(DigLocation.Z);
        w.Write(MapRotation);
        w.Write(ViewRadiusMeters);
        w.Write(RevealRadiusMeters);
        w.Write(RevealMarginMeters);
        w.Write(Viewed);
    }

    public static TreasureMapState Deserialize(BinaryReader r)
    {
        return new TreasureMapState
        {
            DigLocation = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
            MapRotation = r.ReadSingle(),
            ViewRadiusMeters = r.ReadSingle(),
            RevealRadiusMeters = r.ReadSingle(),
            RevealMarginMeters = r.ReadSingle(),
            Viewed = r.ReadBoolean(),
        };
    }
}
