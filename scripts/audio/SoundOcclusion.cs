using Godot;

// Whether rock stands between a world sound and the listener. Walks the voxels
// the straight line between them passes through (Amanatides–Woo) against the
// CPU WorldState, so it needs no physics query and costs a few dozen array
// reads for a source in earshot.
//
// A straight line, so a sound just round a bend in the same cave reads as
// blocked; a caller that should still be heard there muffles rather than mutes.
public static class SoundOcclusion
{
    public static bool IsBlocked(WorldState ws, Vector3 from, Vector3 to)
    {
        Vector3 delta = to - from;
        float length = delta.Length();
        if (length < Mathf.Epsilon)
        {
            return false;
        }
        Vector3 dir = delta / length;

        int x = Mathf.FloorToInt(from.X);
        int y = Mathf.FloorToInt(from.Y);
        int z = Mathf.FloorToInt(from.Z);
        int endX = Mathf.FloorToInt(to.X);
        int endY = Mathf.FloorToInt(to.Y);
        int endZ = Mathf.FloorToInt(to.Z);

        int stepX = dir.X > 0f ? 1 : -1;
        int stepY = dir.Y > 0f ? 1 : -1;
        int stepZ = dir.Z > 0f ? 1 : -1;
        // Distance along the line to cross one whole voxel on each axis, and to
        // reach the first boundary from the start point.
        float deltaX = dir.X != 0f ? Mathf.Abs(1f / dir.X) : float.MaxValue;
        float deltaY = dir.Y != 0f ? Mathf.Abs(1f / dir.Y) : float.MaxValue;
        float deltaZ = dir.Z != 0f ? Mathf.Abs(1f / dir.Z) : float.MaxValue;
        float maxX = dir.X != 0f ? (stepX > 0 ? x + 1 - from.X : from.X - x) * deltaX : float.MaxValue;
        float maxY = dir.Y != 0f ? (stepY > 0 ? y + 1 - from.Y : from.Y - y) * deltaY : float.MaxValue;
        float maxZ = dir.Z != 0f ? (stepZ > 0 ? z + 1 - from.Z : from.Z - z) * deltaZ : float.MaxValue;

        // The two endpoint voxels are where the source and listener ARE, so
        // neither counts as in the way.
        while (true)
        {
            if (maxX < maxY && maxX < maxZ)
            {
                if (maxX > length) { return false; }
                x += stepX;
                maxX += deltaX;
            }
            else if (maxY < maxZ)
            {
                if (maxY > length) { return false; }
                y += stepY;
                maxY += deltaY;
            }
            else
            {
                if (maxZ > length) { return false; }
                z += stepZ;
                maxZ += deltaZ;
            }
            if (x == endX && y == endY && z == endZ)
            {
                return false;
            }
            if (Blocks.IsSolid(ws.GetBlockWorld(x, y, z)))
            {
                return true;
            }
        }
    }
}
