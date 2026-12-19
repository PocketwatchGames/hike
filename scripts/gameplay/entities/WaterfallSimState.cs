using System;
using System.Collections.Generic;
using Godot;

// One cascade's curtain. It carries no PackedScene of its own: the scene is
// its tier's (WaterfallTierData.scene), picked by height at spawn, so nothing
// about how a fall looks reaches the .hike. What is stored is the lip worldgen
// measured the water pouring over, which WaterfallMeshBuilder sweeps into a
// sheet.
//
// The drop itself is AIR and stays air (see HeightMap.Waterfalls): this entity
// is purely audio-visual, with no collision and no path blocking, so the player
// falls through a waterfall exactly as they fall through the gap it draws in.
//
// WorldPosition is the centre of the sheet at the lip — where the water leaves
// the ground — so the entity files into a chunk near the top of the fall.
public class WaterfallSimState : EntitySimState
{
    // The metre-wide steps of the edge the water pours over, in world columns.
    public readonly WaterfallLip[] Lips;
    // World Y of the water SURFACE at the lip and at the landing — the pool
    // above and the pool (or bed) below, not the voxels under them.
    public readonly float TopY;
    public readonly float BottomY;

    public WaterfallSimState(Vector3 worldPosition, float topY, float bottomY, WaterfallLip[] lips)
        : base(worldPosition, scene: null)
    {
        Lips = lips ?? Array.Empty<WaterfallLip>();
        TopY = topY;
        BottomY = bottomY;
    }

    public float FallHeight => Math.Max(0f, TopY - BottomY);

    // A fall with no lip was measured as a cascade but has no edge to pour over,
    // and one whose tier the author hasn't defined (or gave no scene) is below
    // the size worth drawing.
    public override bool ShouldSpawn(Sim sim) => IsDrawn(sim?.SimData?.waterfalls);

    public bool IsDrawn(WaterfallData style)
        => Lips.Length > 0 && style?.TierFor(FallHeight)?.scene != null;

    // Whether the party can drink from its pool and be quenched.
    public bool IsDrinkable(WaterfallData style)
        => IsDrawn(style) && style.drinkActions.Count > 0 && RestoreNeedsEffect.QuenchesThirst(style.drinkEffects);

    // The middle of the pool it lands in, where it is drunk from.
    public Vector3 PoolCentre(WaterfallData style)
    {
        List<Vector3> landing = Waterfall.EdgePositions(this, style, top: false);
        if (landing.Count == 0)
        {
            return WorldPosition;
        }
        Vector3 centre = Vector3.Zero;
        foreach (Vector3 p in landing)
        {
            centre += p;
        }
        return centre / landing.Count;
    }

    public override Node3D CreateEntity(Sim sim)
    {
        return Waterfall.Create(sim, this);
    }
}
