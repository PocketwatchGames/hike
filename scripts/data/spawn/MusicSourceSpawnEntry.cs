using System;
using Godot;

// A place in the world that plays music — the only music a player hears in
// play besides the score's region, time-of-day and death cues. Which piece is
// the PLACEMENT's say, so the shared entry carries only the scene and the
// piece is picked per placement (the painter forks the entry, copy-on-write);
// an unpicked one is refused rather than placed silent. How far it carries is
// the scene's MusicEmitter's.
[GlobalClass]
public partial class MusicSourceSpawnEntry : SpawnEntryData
{
    [Export] public PackedScene scene;

    [Export] public MusicTrackData track;

    // The piece names the individual: "music_source: track_tavern".
    public override string VariantName()
    {
        return track == null || string.IsNullOrEmpty(track.ResourcePath)
            ? null : track.ResourcePath.GetFile().GetBaseName();
    }

    public override string MissingPlacementValue()
    {
        return track == null ? "no track" : null;
    }

    public override string InvalidPlacementValue()
    {
        return track != null && track.stream == null
            ? $"track {track.ResourcePath} has no stream."
            : null;
    }

    protected override void SpawnEntities(WorldState ws, Vector3 position, Random rng, SpawnContext context)
    {
        if (scene == null || !CheckPlaceable(position, context, out _))
        {
            return;
        }
        ws.AddEntity(new MusicSourceSimState(position, scene, track)
        {
            RotationY = FacingY(context),
        });
    }
}
