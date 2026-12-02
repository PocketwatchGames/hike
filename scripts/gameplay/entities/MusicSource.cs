using Godot;

// A place music comes from (MusicSourceSimState): the scene carries a
// MusicEmitter, and the placement's piece is handed to it.
[GlobalClass]
public partial class MusicSource : Node3D, IWorldEntity
{
    [Export] private MusicEmitter _emitter;

    public void OnSpawned(Sim sim) { }

    public static MusicSource Create(Sim sim, MusicSourceSimState data)
    {
        if (data.Scene == null)
        {
            return null;
        }
        var instance = data.Scene.Instantiate<MusicSource>();
        data.SeatTransform(instance);
        if (instance._emitter != null)
        {
            instance._emitter.track = data.Track;
        }
        sim.AddChild(instance);
        return instance;
    }
}
