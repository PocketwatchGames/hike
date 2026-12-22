using Godot;

// How the world-map painter INKS the map. Purely how the document is drawn and
// picked at — nothing here reaches the bake, so editing it can change what an
// author sees and never what the world becomes.
//
// It is shared rather than per-world: a document points at one of these the way
// it points at world_finish_data.tres. The colour language of the map is a
// property of the TOOL, so every document reading the same one is what stops two
// worlds disagreeing about what a 4m step looks like.
//
// What is NOT here is how many danger levels there are
// (WorldMapData.mobLevelCount): that decodes the painted scalar layer, so it
// says what the world IS, while the swatches below only say how it is shown.
[GlobalClass]
public partial class WorldMapInkData : Resource
{
    // Swatches for the danger ramp, indexed by level. The field between levels
    // is continuous and the map lerps these linearly, so a soft brush edge reads
    // as a gradient rather than as a staircase.
    [Export] public Color[] mobLevelColors =
    {
        new Color(0.35f, 0.55f, 0.35f),
        new Color(0.65f, 0.70f, 0.30f),
        new Color(0.80f, 0.55f, 0.20f),
        new Color(0.75f, 0.30f, 0.20f),
        new Color(0.50f, 0.18f, 0.45f),
    };

    // A painted prop region is marked in ITS OWN LIST'S colour — the same
    // swatch the palette button carries — and the convention there is what the
    // region does to MOVEMENT: black for a barrier, mid-grey for one that can be
    // broken through (see PropListData.mapColor).
    //
    // The weight and the size are GLOBAL, here, and deliberately not per list:
    // every dot sits over ground that has to stay readable under it, so how hard
    // a mark covers that ground is a property of the map. Let it vary per list
    // and two regions differ in two ways at once, which reads as noise rather
    // than as a statement.
    [Export(PropertyHint.Range, "0.1,1,0.05")] public float propDotAlpha = 0.8f;

    // How much of a blocked metre cell the mark fills. Under 1 on purpose: the
    // gap is what keeps the ground visible between the marks, so a painted
    // region reads as an area drawn over the map rather than as a hole cut in
    // it.
    [Export(PropertyHint.Range, "0.1,1,0.05")] public float propDotFraction = 0.8f;

    // What a painted region the tool has NOT selected draws at. The dim is on
    // ALPHA and never on colour, because a prop dot's colour is already spoken
    // for: it says what the region does to movement (see PropListData.mapColor).
    // So the two readings stack rather than compete — a barrier stays black and
    // a breakable one stays grey, and the list being painted is the one drawn at
    // full weight. With no list selected (a view that shows prop dots under some
    // other tool) nothing is being asked and every region draws full.
    [Export(PropertyHint.Range, "0.05,1,0.05")] public float propDotDimAlpha = 0.3f;

    // The mob dot, which is WHITE whatever set it came from: which set a column
    // carries is answered by the selection dimming below, not by a colour.
    [Export(PropertyHint.Range, "0.1,1,0.05")] public float mobDotFraction = 0.55f;

    // What a set the tool has NOT selected draws at. Painting mobs is painting
    // one set, and on a map carrying nine of them "where is this one" cannot be
    // read off nine colours at the same weight — so the others recede rather
    // than the selected one shouting, which keeps the map's overall weight where
    // it was authored. With no set selected at all (a view that shows mob dots
    // under some other tool) there is nothing to pick out and every set draws
    // full.
    [Export(PropertyHint.Range, "0.05,1,0.05")] public float mobDotDimAlpha = 0.35f;

    // A hand-placed entity, and the player spawn. Both are single metres on the
    // map, so they are drawn as flat marks rather than washes.
    [Export] public Color entityInk = new Color(1f, 0.55f, 0.15f);
    [Export] public Color spawnInk = new Color(0.3f, 1f, 1f);

    // Marks the entity tool picks out of the rest. A placement whose entry is
    // the one the palette has selected is inked as a MATCH, so choosing "chest"
    // lights every chest already on the map and "where are they" is answered by
    // the palette instead of by hunting; the one placement being edited is inked
    // as the SELECTION over that.
    [Export] public Color entityMatchInk = new Color(1f, 0.9f, 0.35f);
    [Export] public Color entitySelectedInk = new Color(1f, 1f, 1f);

    // An entity a STAMPED SCENE places. Its own colour because it does not
    // behave like a hand placement — it moves with its stamp and cannot be
    // dragged or deleted — and one that has been edited for its stamp is inked
    // as `sceneEntityEditedInk` so the stamps that differ from their scene can
    // be found.
    [Export] public Color sceneEntityInk = new Color(0.45f, 0.7f, 1f);
    [Export] public Color sceneEntityEditedInk = new Color(0.75f, 0.45f, 1f);

    // An entity on a view that does not show props (elevation, water, zone...):
    // still placed, so still marked, but as a faint dot that leaves the view's
    // own colour readable. Its alpha is the weight; blocking regions on those
    // views draw at propDotDimAlpha for the same reason.
    [Export] public Color entityGhostInk = new Color(1f, 1f, 1f, 0.5f);

    // A trigger box: an outline, one display pixel wide, so the ground inside
    // stays readable. Its alpha is the weight on every view but the trigger
    // tool's, where it draws at full strength; the selected box takes
    // `triggerSelectedInk` and a wash of `triggerFillAlpha` over its inside,
    // and the hovered one the selected ink's outline alone.
    [Export] public Color triggerInk = new Color(1f, 0.3f, 0.85f, 0.45f);
    [Export] public Color triggerSelectedInk = new Color(1f, 1f, 1f);
    [Export(PropertyHint.Range, "0,1,0.05")] public float triggerFillAlpha = 0.2f;

    // A bomb wall's box, drawn the way a trigger's is (same wash alpha), at full
    // strength under the bomb-wall and entity tools.
    [Export] public Color bombWallInk = new Color(1f, 0.55f, 0.1f, 0.5f);
    [Export] public Color bombWallSelectedInk = new Color(1f, 0.9f, 0.6f);

    // How far a mark grows, in metres, when the tool is picking it out — the
    // cursor is over it, it is the selection, or it matches the palette entry. A
    // one-metre dot is smaller than the cursor that has to hit it, so growing is
    // what makes the grab predictable and what carries the palette's answer
    // across a map zoomed out past reading a colour. 0 turns the growth off.
    [Export(PropertyHint.Range, "0,4,1")] public int entityMarkHighlightRadius = 1;

    // How far a mark's FACING line reaches, in metres — a one-pixel line out of
    // the mark in the direction the entity is aimed, in the mark's own colour.
    // One pixel rather than a cell: a facing is a direction, and a cell-wide arm
    // at 45 degrees is a staircase, while a pixel line reads as a line at every
    // zoom the map is drawn at. Only long enough to read WHICH WAY off a mark at
    // a glance — a longer arm is not more legible, it just reaches further into
    // a neighbouring mark. 0 turns it off. Quarter-metre steps because the
    // useful values are around one metre, which a half-metre step cannot land
    // either side of.
    [Export(PropertyHint.Range, "0,8,0.25")] public float entityFacingLength = 1.25f;

    // Wash over a placed subscene's footprint. The alpha is the SELECTED
    // strength; an unselected stamp gets a fraction of it, so which one a drag
    // is about is never in doubt.
    [Export] public Color placementInk = new Color(1f, 0.85f, 0.35f, 0.7f);

    // A painted climbing route, inked over the step outline in place of its
    // height ink — so a route reads as the white edge you clicked turning
    // magenta, and nothing else about the map changes.
    [Export] public Color climbInk = new Color(1f, 0.2f, 0.9f, 1f);

    // The Mobs view's reading of the last bake's spawn reach report: floors
    // whose spawn spots were dropped as unreachable, and floors kept only by a
    // reach seed, pulled toward these by `reachTintStrength`.
    [Export] public Color reachDroppedTint = new Color(1f, 0.1f, 0.1f);
    [Export] public Color reachSeededTint = new Color(0.2f, 1f, 0.3f);
    [Export(PropertyHint.Range, "0,1,0.05")] public float reachTintStrength = 0.6f;

    // How far a painted water type pulls the map's water colour toward that
    // block's own minimapColor. Not 1: the depth shading underneath is what says
    // how DEEP the water is, and replacing it outright would trade one answer
    // for the other. At 0 a painted type is invisible on the map, which is
    // exactly the state this exists to fix.
    [Export(PropertyHint.Range, "0,1,0.01")] public float waterTypeTintStrength = 0.62f;

    // How far the TOP metre of a band is lerped toward white. The metres between
    // spread evenly up to it, so this is the whole contrast range of a band in
    // one number: 1 would take the highest metre to pure white and lose the hue
    // that says which band it is, while 0 would flatten every metre onto the
    // authored base and lose the step. Half keeps both readable.
    [Export(PropertyHint.Range, "0,1,0.01")] public float elevationBandMaxBrightness = 0.5f;

    // Elevation palette. Height is read as bands of `metersPerBand`: the band
    // picks a colour from this cycle, and the metre within the band lifts it
    // toward white, so a step is always visible — a lift inside a band, a hue
    // change across one — without any contour trickery.
    //
    // These are BASE colours, the darkest metre of their band, so they are
    // authored at part value: a fully saturated base has no headroom left to
    // lift into and its four metres would be indistinguishable. No blue, cyan or
    // violet anywhere in either cycle: blue is WATER on every map, and ground
    // drawn in it reads as flooded. Append more to delay the repeat.
    //
    // This cycle runs UP from sea level; ground below it takes belowSeaBandHues,
    // counted down, so a dug basin never wraps into the top of this cycle.
    [Export] public Color[] elevationBandHues =
    {
        new Color(0.5f, 0.5f, 0f), new Color(0f, 0.5f, 0f), new Color(0.5f, 0.25f, 0f),
        new Color(0.5f, 0f, 0f), new Color(0.5f, 0f, 0.5f), new Color(0.25f, 0.5f, 0f),
        new Color(0.5f, 0f, 0.25f), new Color(0.5f, 0.5f, 0.5f),
    };

    // Bands below sea level, the first just under the waterline. Earth tones, so
    // dry ground dug under the sea reads as dug ground and not as water.
    [Export] public Color[] belowSeaBandHues =
    {
        new Color(0.45f, 0.38f, 0.25f), new Color(0.38f, 0.25f, 0.12f),
        new Color(0.3f, 0.3f, 0.28f), new Color(0.25f, 0.15f, 0.08f),
    };

    [Export(PropertyHint.Range, "1,16,1")] public int metersPerBand = 4;

    // Submerged ground is drawn as flat water, NOT as a tinted seabed: depth and
    // height would otherwise speak the same colour language and the eye cannot
    // separate "low" from "underwater". Two shades only — down to
    // waterDeepAtVoxels under the surface, lerped between the two stops.
    // Step outlines still draw over both, so the bed's shape is readable without
    // its height being legible.
    [Export] public Color shallowWaterColor = new Color(0.35f, 0.60f, 0.90f);
    [Export] public Color deepWaterColor = new Color(0.10f, 0.20f, 0.60f);
    // Depth at which water reaches deepWaterColor; shallower lerps toward
    // shallowWaterColor, so a shoreline is pale and anything past this is dark.
    [Export(PropertyHint.Range, "1,32,1")] public int waterDeepAtVoxels = 4;

    // Edge of water that pours over a bare drop — a waterfall. Bright, because
    // it is a thing to notice rather than to read past.
    // Waterfall edges are drawn WIDER than a contour line and at full alpha.
    // They are a warning, not a height cue: a spill is the one thing about
    // painted water the depth shading cannot show, and at the ordinary
    // edgeWidthFraction (a single pixel at 3 px/m) a bright teal reads as a
    // faint fringe on the shoreline it is trying to flag. As a fraction of a
    // metre cell, like edgeWidthFraction; 1 floods the whole cell.
    [Export(PropertyHint.Range, "0.05,1,0.01")] public float waterfallEdgeWidthFraction = 0.67f;

    [Export] public Color waterfallInk = new Color(0.25f, 1f, 0.9f, 1f);

    // Solid rock at a cutaway view's clip level with nothing hollow anywhere
    // beneath it — the one case with no floor to draw. Flat and dark by design:
    // it is the ABSENCE of a readable surface, and anything with hue in it would
    // enter the elevation palette's colour language and start looking like a
    // height. It is also the ink a BURIED floor is dithered against, which is
    // what makes the dither mean "seen through rock" rather than merely "dark".
    [Export] public Color cutawayRockColor = new Color(0.03f, 0.03f, 0.05f);

    // Ink for the outline drawn on a voxel edge where the height changes, by how
    // big that change is: under 2m, exactly 2m, over 2m. ALPHA IS PART OF THE
    // COLOUR — a step reads louder by being both stronger and more opaque, and
    // splitting the two across a colour and a float only invites them to drift.
    //
    // edgeInkSub2m is drawn ONLY on views whose colour does not already encode
    // elevation (see IWorldMapView.ColorShowsElevation): on the elevation map it
    // would run a line along every metre of every slope, saying nothing the
    // bands have not already said.
    [Export] public Color edgeInkSub2m = new Color(1f, 1f, 1f, 0.35f);
    [Export] public Color edgeInk2m = new Color(1f, 1f, 1f, 0.5961f);
    [Export] public Color edgeInkOver2m = new Color(0f, 0f, 0f, 0.8314f);

    // The column gauge pinned to the map's right edge: the hovered column's
    // voxels bottom to top, with the sea, the cutaway and what the active tool
    // would write marked on it. Its height is a fraction of the map's, so the
    // world's whole height always fits.
    [Export(PropertyHint.Range, "4,64,1")] public int columnGaugeWidth = 20;
    [Export(PropertyHint.Range, "0.2,1,0.05")] public float columnGaugeHeightFraction = 0.9f;
    [Export(PropertyHint.Range, "0,200,1")] public int columnGaugeRightMargin = 16;
    [Export(PropertyHint.Range, "8,32,1")] public int columnGaugeFontSize = 12;
    [Export] public Color columnGaugeAirColor = new Color(0f, 0f, 0f, 0.55f);
    // Voxels above the cutaway are drawn at this alpha: the view has cut them away.
    [Export(PropertyHint.Range, "0,1,0.05")] public float columnGaugeAboveCutAlpha = 0.35f;
    [Export] public Color columnGaugeSeaInk = new Color(1f, 1f, 1f, 0.9f);
    [Export] public Color columnGaugeCutawayInk = new Color(1f, 0.55f, 0.15f, 1f);
    [Export] public Color columnGaugePaintInk = new Color(1f, 0.95f, 0.3f, 1f);
    // Fill of the box a ranged tool (tunnel, block) covers; its outline is the paint ink.
    [Export] public Color columnGaugeRangeFill = new Color(1f, 0.95f, 0.3f, 0.25f);
    // A stripe down the edge of ground that holds buried (latent) water — what a
    // carve there would flood (docs/water.md). A stripe, not a tint, so the ground
    // keeps its own band colour: every voxel under the sea starts latent, and a
    // tint turned the whole underground blue.
    [Export] public Color columnGaugeLatentWaterInk = new Color(0.4f, 0.7f, 1f, 1f);
    [Export(PropertyHint.Range, "0,1,0.05")] public float columnGaugeLatentStripeFraction = 0.2f;

    // The swatch for a danger level, clamped so a colour list shorter than
    // WorldMapData.mobLevelCount still draws instead of throwing.
    public Color MobLevelColor(int level)
    {
        if (mobLevelColors == null || mobLevelColors.Length == 0)
        {
            return Colors.White;
        }
        return mobLevelColors[Mathf.Clamp(level, 0, mobLevelColors.Length - 1)];
    }
}
