using System.Collections.Generic;
using Godot;

// A placed ambient effect (AmbientSoundSpawnEntry). Nothing about it changes in
// play, so it stores only where it is and which Fx scene it plays.
public class AmbientSoundSimState : EntitySimState
{
    public AmbientSoundSimState(Vector3 worldPosition, PackedScene scene)
        : base(worldPosition, scene)
    {
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return AmbientSound.Create(sim, this);
    }

    // No body, so nothing to route around.
    public override void GetPathBlockerCells(Node3D entity, List<Vector3I> outCells) { }
}
