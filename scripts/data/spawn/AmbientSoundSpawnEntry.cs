using System;
using Godot;

// An effect a place plays on its own, forever — cave drips, a draught through a
// crack. Placed like any entity: scattered by a spawn list row or a painter
// scatter set, or by hand. It sits on the floor it is placed on and plays a
// looping Fx scene there.
//
// With `requireCeiling` it places nothing where there is no rock overhead within
// `ceilingSearch`, so a cave set painted onto open ground still places its rocks
// and wildlife but not its drips.
[GlobalClass]
public partial class AmbientSoundSpawnEntry : SpawnEntryData
{
    // A looping Fx scene.
    [Export] public PackedScene scene;

    [Export] public bool requireCeiling;

    // How far above the floor to look for rock, in voxels.
    [Export(PropertyHint.Range, "1,32,1")] public int ceilingSearch = 12;

    public override bool NeedsCeiling => requireCeiling;

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (scene == null)
        {
            return;
        }
        if (requireCeiling && !HasCeiling(ws, position))
        {
            return;
        }
        ws.AddEntity(new AmbientSoundSimState(position, scene)
        {
            RotationY = FacingY(context),
        });
    }

    // `position` is the floor's top face.
    private bool HasCeiling(WorldState ws, Vector3 position)
    {
        int wx = Mathf.FloorToInt(position.X);
        int wz = Mathf.FloorToInt(position.Z);
        int floorTop = Mathf.FloorToInt(position.Y);
        for (int y = floorTop; y < floorTop + ceilingSearch; y++)
        {
            if (Blocks.IsSolid(ws.GetBlockWorld(wx, y, wz)))
            {
                return true;
            }
        }
        return false;
    }
}
