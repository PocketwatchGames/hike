using Godot;

// One musical asset — the stream plus its mix metadata. Authored as a .tres and
// wired into a MusicManager slot, a RegionData, or a MusicEmitter; never loaded
// by path from code.
//
// `stream` is a full piece. A non-looping one is re-played by whoever loops it
// (the manager's beds, an emitter).
// [Tool]: reachable from RegionData, which is in the item closure — see the
// [Tool]-parent rule in the root CLAUDE.md.
[Tool]
[GlobalClass]
public partial class MusicTrackData : Resource
{
    [Export] public AudioStream stream;

    // Per-track trim so the cue table can balance levels without re-rendering
    // audio. Applied on top of MusicManager.masterVolumeDb. 0 dB plays the
    // asset at its authored level.
    [Export(PropertyHint.Range, "-40,6,0.5")] public float volumeDb = 0f;

    // Author-facing label for the music console / debug readout. Not shown to
    // the player, so it isn't localized.
    [Export] public string displayName = "";
}
