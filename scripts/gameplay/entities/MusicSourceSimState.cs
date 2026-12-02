using System.Collections.Generic;
using Godot;

// A placed music source (MusicSourceSpawnEntry). Nothing about it changes in
// play, so it stores where it is, its scene and the piece its placement picked.
public class MusicSourceSimState : EntitySimState
{
    public MusicTrackData Track;

    public MusicSourceSimState(Vector3 worldPosition, PackedScene scene, MusicTrackData track)
        : base(worldPosition, scene)
    {
        Track = track;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return MusicSource.Create(sim, this);
    }

    // No body, so nothing to route around.
    public override void GetPathBlockerCells(Node3D entity, List<Vector3I> outCells) { }
}
