using Godot;

// One size class of waterfall. Worldgen measures a cascade once and picks the
// tier; nothing downstream re-derives a size, so a tier IS what "a big
// waterfall" means in this world. Everything a tier looks and sounds like is its
// scene; this resource is only the height that selects it.
//
// Tiers are authored smallest-first on WaterfallData; a fall takes the LAST tier
// whose minFallHeight it clears, so the first entry's threshold is what a
// cascade has to beat to be drawn at all.
[GlobalClass]
public partial class WaterfallTierData : Resource
{
    [Export] public string displayName = "";

    // Fall height, in voxels (1 voxel = 1 m), at or above which a cascade takes
    // this tier.
    [Export(PropertyHint.Range, "0,64,1")] public float minFallHeight = 0f;

    // A scene rooted on Waterfall (scenes/interactives/waterfalls/). Null leaves
    // falls of this tier undrawn.
    [Export] public PackedScene scene;
}
