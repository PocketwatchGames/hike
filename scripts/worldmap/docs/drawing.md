# Drawing the map, and what a rebuild costs

## How the map is drawn (relief + step outlines)


The painter renders the map at **`rasterPixelsPerMeter` (3) pixels per metre**
into a managed `byte[]`, and the canvas draws that at an integer scale rather
than fitting it to the window. Both halves matter: the sub-metre resolution is what lets a step outline
be a thin line on a voxel edge instead of a metre-wide block, and drawing it
unscaled is what keeps those one-pixel lines crisp (a fitted map resamples metres
to fractional pixels and smears them).

**Ctrl+wheel zooms** and **middle-drag pans** once the map overflows the window.
A zoom anchors on the metre under the cursor — the canvas records which metre
that is, lets the painter rescale, then solves the pan that puts the same metre
back under the pointer, so zooming into a feature cannot throw it off screen.

**Rasterising and magnifying are SEPARATE, and that is what makes zoom cheap.**
`rasterPixelsPerMeter` (3) is the resolution the buffer is drawn at;
`WorldMapCanvas.Zoom` is an integer multiple applied at DRAW time, with nearest
filtering, so an integer multiple cannot resample a metre onto fractional pixels
and the one-pixel outlines stay exact. Ctrl+wheel walks one ladder of screen
pixels per metre — 1, 2, then the raster magnified 1..`maxZoomFactor`, i.e.
3, 6, 9, 12 — and **only a change of RASTER touches the buffer**:

| screen px/m | raster x zoom | buffer | cost |
|---|---|---|---|
| 1, 2 | 1x1, 2x1 | 1 MB, 4 MB | rebuild (the cheap end) |
| 3 | 3x1 | 10 MB | rebuild |
| 6, 9, 12 | 3x2, 3x3, 3x4 | 10 MB | **one QueueRedraw** |

The two were one number before, so every notch reallocated the buffer, repainted
all ~295k cells into it, and re-uploaded the result — 72 MB and ~240 ms of CPU at
8 px/m before the GPU saw any of it, which is why zooming in was the slowest
thing in the painter. Nothing about the IMAGE changes when you magnify, only how
big it is drawn. Peak memory fell with it, from 72 MB to a fixed 10 MB, so the
ceiling on zoom is now taste rather than memory — which is why it reaches 12 px/m
where it used to stop at 8.

Over whatever colour the active view returns, the painter composites two things,
so every tool gets the same terrain readability:

- **Relief shading** — a hillshade of the **raw, unsnapped** height field, lit
  from the NW at 45 degrees. **Off by default** (`reliefStrength = 0`): once the
  palette became exact authored bands, shading fought it on two counts. It
  multiplies every band by 0.6-1.1, so no band is the colour it was authored as;
  and it lights one side of every step and darkens the other, which reads as a
  BEVEL around a flatten stroke whose data is perfectly flat (measured: the disk
  is exactly the target height to its last texel, while the relief multiplier
  swings 1.10 to 0.61 across the rim). Height is carried by the bands and the
  step outlines instead. Raise the strength to get the hillshade back.
- **Step outlines** on voxel edges where the surface a BODY meets changes — the
  water where a water-drawing view has water switched on, the ground otherwise,
  so the sea is one flat sheet outlined only at its shore rather than a contour
  map of a seabed hidden under opaque water. Inked on the
  HIGHER side so a line reads as the rim of its plateau. The ink comes from
  `WorldMapInkData.edgeInkSub2m` / `edgeInk2m` / `edgeInkOver2m` (alpha in the
  colour), bucketed by the size of the step: **under 2m, exactly 2m, and more
  than 2m** — which is a TRAVERSAL legend (walk up / mantle / wall) and not a
  height one. That is why the outlines read `WorldMapState.StandSurface` rather
  than the drawn surface: every number in those buckets is measured off the level
  a body is held at, and in water that is `WaterStandDrop` (1m) below the free
  surface — the convention `WalkabilityGrid` stores and the mantle is judged
  against. Without the drop a bank one voxel proud of a lake, which is a real
  mantle out of the water, inked as a walk-up. Depth does not enter into it:
  wading and swimming differ in how a body is held up, not in where the surface
  holding it sits. Every column of one body drops together, so a lake stays one
  flat sheet and only the bucket at its shore changes. The minor bucket is drawn only where `IWorldMapView.ShowsAllSteps`
  is true — on the elevation map the bands already say the height, so a line on
  every metre of every slope is noise, while on a region or zone map the outlines
  are the only height cue there is. Width is
  `edgeWidthFraction` of a metre (min 1px), so lines thicken with zoom instead of
  staying a hairline against big cells, and they grow INTO the higher cell so a
  wide line never spills onto the lower plateau.

Rebuilds inflate their rect by one metre (relief reads neighbours, and the cell
outside a stroke owns the edge it shares with one inside), and run base colour
and outlines as two passes so a line is never overpainted. The texture upload is
flagged and done once per frame in `_Process`, not per motion event.

## What a display rebuild costs

**A full rebuild is ~295k cells (antica), and everything resolved per cell is
multiplied by that** — ~0.5-0.8 s in the Debug build the editor runs. So the two
things an author presses REPEATEDLY, Q/E and R/F, never take a full rebuild.
Numbers below are Debug, measured on antica; Release is several times faster.

### The sample is the cutaway's only way into a colour

Every cell is resolved once per rebuild into a `ColumnSample` (`WorldMapInk.Sample`:
the floor shown, whether it is seen through rock, the water standing on it, clipped
by the plane) and `IWorldMapView.ColorAt` is handed THAT, never the plane. The
outlines' heights (`_stand`) and spill edges (`_spills`) are resolved alongside it.
That contract is what makes Q/E incremental: if the plane can only reach a colour
through the sample, comparing samples finds every cell whose colour moved.
**A view that reads the cutaway plane any other way breaks the incremental repaint
silently** — and so does one that reads the sample through anything but the
three things `WorldMapInk.DrawsAlike` compares (floor, buried, and the depth
`WithWater` shades, which stops changing at `waterDeepAtVoxels`).

### Q/E: diff, then repaint the tiles that changed

`ApplyCutaway` → `RepaintChangedColumns`:

- **Skip what cannot change.** Per cell, `ResolveVaries` stores the plane range
  over which its sample can change at all: an unedited column only between its
  terrain top and the top of the water on it; an edited one between its lowest
  edit (or terrain) and one over its highest edit, terrain and water. Off the
  surface band almost nothing is asked — at a plane above the land, nothing.
- **Re-ink edges whose difference moved.** Rock stands one over the plane and
  plane-clipped water drops with it, so a cell can draw alike and still move its
  outline. Only the difference across an edge reaches the ink, so a sea dropping
  as one sheet moves none of its own edges; an edge whose difference did change
  is redrawn only if its ink class or side did (`EdgeClass`).
- **Stamps are sliced at the plane**, so one the step passed through redraws its
  footprint.
- The changed 16x16 tiles rebuild in horizontal runs from the stored samples.

~30 ms a step on average. The worst steps are ~200 ms, and only within
`waterDeepAtVoxels` of a seabed, where the whole floor's depth shading really does
change each step. The first step off the top of the world is still a full
rebuild: crossing it switches several views between their surface colour and
their floor colour, which is a different function, not a different sample.
`IWorldMapView.CutsAway == false` views skip the repaint entirely.

### R/F and selection: a rect, or nothing

`IWorldMapTool.AdjustLevel` returns the map rect whose COLOUR changed (a rotated
stamp's footprint before and after), or null for a tool parameter. Entities,
spawn, trigger and bomb-wall boxes are not in the raster at all: they are
`WorldMapMarks`, rebuilt from the placements and drawn over the texture by the
canvas, so selecting, hovering, rotating or moving one repaints no cells. What
stays in the raster is per-voxel colour — stamp plans and the selected stamp's
lift, prop and mob dots. 7-18 ms a press, mostly the marks.

### Shapes not to reintroduce

- **A per-cell walk of a list.** `StampPlan` resolves footprints, plans, tops,
  seats and a `Cover` (which stamp owns each cell) once per rebuild; the per-cell
  cost is an array read. The old per-cell footprint walk was 52 ms of a full
  rebuild; the string-keyed plan lookup before it, 277 ms.
- **An argument computed to be multiplied by zero.** `Lerp(1, ReliefShade(…), 0)`
  ran the hillshade (four `GetPixel` per cell) because C# evaluates arguments
  eagerly — 150 ms for a feature off by default. Gated on `reliefStrength > 0`.
- **A per-cell query that does not depend on what changed.** Spill edges were
  asked three cached lookups per side on every edge of every repaint; they do not
  depend on the plane, so they are resolved with the samples.
- **A per-entity walk.** `SeatY` walks a stamp's footprint; the marks resolve it
  once per stamp, not per scene entity per pass.
- **Ranges that differ per pass.** A rebuild's samples reach one cell past the
  fill on every side (the outline pass starts a cell back and asks +X / +Z), or
  the rebuilt rect's border inks against a cell this pass never wrote.
- **No coalescing.** `RebuildFull` only sets a flag; `_Process` does the work.

**Verifying a change here**: a partial rebuild must reproduce a full one, and a
scrub of Q/E across the whole range must too — hash `_pixels` after each and
compare to a full rebuild at that level. Both were wrong in ways that looked
stable: the first incremental Q/E left every rock/floor edge inked at its old
height, 38k pixels, invisible unless compared.

## The column gauge

A vertical strip pinned to the map's right edge (`WorldMapColumnGauge`, in `WorldMapCanvas.cs`)
shows the hovered column from the side: every voxel from `WorldMinY` to
`WorldMaxY` in its elevation band (or built block's `minimapColor`), water by
depth wherever the bake would put it (every empty voxel at or under the surface,
carved passages included), a stripe down the edge of ground holding buried
(latent) water — never a tint, since every voxel under the sea starts latent and
a tint turned the whole underground blue — and
labelled lines for sea level (`0`), the cutaway (when cutting; voxels above it
are dimmed) and what the active tool would write. A tool answers
`IWorldMapTool.PaintSpanAt` with a `PaintSpan` — the level it leaves, plus the
voxel run its box covers for a ranged tool — and the gauge draws the box and
labels its far end. Answered by elevation (Flatten ops), water (not in
REPLACE), tunnel and block; a new 3D-positioned tool should answer it too.
Sizes and inks are the `columnGauge*` fields on `WorldMapInkData`.
