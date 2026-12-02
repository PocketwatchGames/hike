using System.Collections.Generic;
using Godot;

// World-map tab rendered inside AlmanacScreen. The Almanac wrapper owns
// InputSuppressed / hud-visibility / ui_cancel handling; this screen renders
// and drives its own pan / zoom while its tab is visible.
//
// TWO ZOOM LEVELS, EACH WITH ITS OWN RENDER TARGET. Both SubViewports run the
// same minimap shader the HUD uses, at fixed but different resolutions:
//   Overview — `overviewViewMeters` of world across, capped at the world's
//              own extent, linearly filtered and antialiased.
//   Detail   — a window around the pan center at `detailPixelsPerMeter`, sized
//              so it displays 1:1 when fully zoomed in.
// Rendering at a FIXED resolution and magnifying with a nearest filter is the
// point of the split: it is what gives the map an authored pixel size, and what
// leaves several screen pixels per voxel for the per-voxel border lines the
// detail view is meant to draw. Pointing the shader straight at the panel
// instead re-renders at whatever size the panel happens to be, so there is no
// pixel grid to hang a one-pixel line on — the same reason WorldMapCanvas
// magnifies by an integer instead of fitting its image to the control.
//
// Zooming animates ONE framing (center + view radius) that BOTH layers are laid
// out against, so each texture is drawn at the size of the world area it
// actually covers. The two stay registered on each other through the whole
// transition and only their alphas cross-fade.
//
// The circular alpha mask in the shader is disabled via the materials
// (mask_radius = 0.7071, softness = 0). The map fills its panel whatever the
// shape: every "view radius" here is the VERTICAL half-extent, and the width
// follows from ViewAspect (the shader's view_aspect).
//
// Region-name labels and marker icons are overlaid at panel scale, never as
// children of the map layers: those are scaled to the zoom and would magnify
// the icons with them. They project with the same UV math the shader uses, so
// they stay locked to the terrain as the view pans, zooms and resizes.
[GlobalClass]
public partial class WorldMapScreen : Control
{
	// Hosts both map layers plus the label / marker overlays; everything below is
	// positioned in its local px. Its material (map_edge_fade) masks them all with
	// the rough fade at its edges, through clip_children = Only.
	[Export] public Control mapView;

	[ExportGroup("Overview Layer")]
	[Export] public SubViewport overviewViewport;
	// Full-rect ColorRect inside overviewViewport carrying the minimap
	// ShaderMaterial. The shader is UV-driven and samples no TEXTURE, so a
	// ColorRect is all it needs.
	[Export] public ColorRect overviewSurface;
	[Export] public TextureRect overviewRect;
	// World meters per texel of the overview render. Bigger = chunkier.
	[Export(PropertyHint.Range, "0.25,32,0.25,or_greater")] public float overviewMetersPerPixel = 1.25f;
	// World distance from top to bottom of the zoomed-OUT view, in METRES — an absolute scale,
	// not a fraction of the world. A fraction made the overview mean something
	// different in every world: the same setting is a 288 m read on the shipped
	// map and a 5000 m one on a large map, so it could not be authored against.
	//
	// It also pins the render target, which a fraction could not: the target is
	// `overviewViewMeters / overviewMetersPerPixel`, both absolute, so its size
	// is the same in every world instead of growing with the world until it hit
	// the maxViewportPixels clamp.
	//
	// CAPPED at the world's own extent, so the overview never zooms out past the
	// map into void — which means that on a world smaller than this, raising it
	// does nothing and the view simply fits the world.
	[Export(PropertyHint.Range, "32,8192,16,or_greater")] public float overviewViewMeters = 512f;

	[ExportGroup("Detail Layer")]
	[Export] public SubViewport detailViewport;
	[Export] public ColorRect detailSurface;
	[Export] public TextureRect detailRect;
	// Texels per world meter of the zoomed-in render. The detail viewport is
	// sized to the panel, so this also sets how much world the zoomed-in view
	// shows: panelPixels / detailPixelsPerMeter meters on each axis.
	//
	// A free float — nothing wants it integral or a power of two. The map is
	// sampled through a 45° rotation, so a voxel never maps to an axis-aligned
	// block of texels whatever this is; the layer displays 1:1, so there is no
	// magnification step to keep integral; and the step lines are measured in
	// output pixels rather than in cells. Raising it costs no memory either,
	// since the target is the panel's size regardless.
	[Export(PropertyHint.Range, "0.25,32,0.25,or_greater")] public float detailPixelsPerMeter = 15f;

	[ExportGroup("Zoom / Pan")]
	[Export(PropertyHint.Range, "0.05,2,0.01")] public float zoomTransitionSeconds = 0.25f;
	// Cross-fade between the surface and the cutaway view.
	[Export(PropertyHint.Range, "0.05,2,0.01")] public float cutawayTransitionSeconds = 0.3f;
	// Pan rate as a fraction of the visible height per second, so it feels the
	// same however far the view is zoomed in.
	[Export(PropertyHint.Range, "0.1,4,0.05")] public float panScreensPerSecond = 0.9f;
	// Safety cap on either render target's longer edge.
	[Export(PropertyHint.Range, "128,4096,1")] public int maxViewportPixels = 2048;

	[ExportGroup("Overlays")]
	// Overlay control sized to mapView's rect; region labels are added as
	// children and positioned in local pixels each frame.
	[Export] public Control regionLabels;
	// Shared "?" icon drawn for Sensed (unidentified) map markers. Optional —
	// null falls back to a drawn "?" glyph. Identified markers use their own icon.
	[Export] public Texture2D unknownMarkerIcon;
	[Export(PropertyHint.Range, "8,96,1")] public int markerIconSize = 28;

	[ExportGroup("Treasure Maps")]
	// Shows the current map's name; pressing it drops down mapList. A hand-rolled
	// dropdown rather than an OptionButton because PopupMenu cannot colour one
	// item's text, and unread maps are marked by colour.
	[Export] public Button mapSelectorButton;
	// Row 0 is the world map, row N treasure map N (SimState.TreasureMaps).
	// Hidden until mapSelectorButton opens it.
	[Export] public ItemList mapList;
	// Text colour of a treasure map the player has not displayed yet.
	[Export] public Color unviewedMapColor = new Color(1f, 0.85f, 0.2f);
	// Zoom used for a treasure map — a small view radius so the marked area reads
	// close-up, versus the radius the world map computes for itself.
	[Export(PropertyHint.Range, "16,200,1")] public float treasureMapViewRadiusMeters = 48f;
	// Icon drawn at the dig spot (map center) on a treasure map. Null = a drawn red X.
	[Export] public Texture2D treasureXIcon;
	// Glyph beside the selector (the focused button opens on ui_accept). Pulses
	// while any collected map is still unviewed.
	[Export] public ButtonHint selectMapButtonHint;

	// World-sampling spin (radians) that puts game-north (−X,−Z) at the top of
	// the map. +X is screen-right and +Z screen-down in the shader's unrotated
	// frame, so the (−X,−Z) diagonal starts at the upper-left; −π/4 rotates it
	// to straight up. Fed to the shader's map_rotation and mirrored by the label
	// / marker projection below so all three stay locked together. A treasure map
	// drawn at this heading reads the same way up as the world map.
	public const float NorthMapRotation = -Mathf.Pi / 4f;

	// Smallest render target we will ask for, so a degenerate panel size cannot
	// produce a zero-area viewport.
	const int MinViewportPixels = 16;

	const string CutawayAction = "CameraDown";

	// Banked (party-only) markers for the zoomed-in view; the zoomed-out view
	// shows the lit campfire alone so the whole-world read stays uncluttered.
	MapMarkerOverlay _overviewMarkers;
	MapMarkerOverlay _detailMarkers;

	// Full-rect overlay drawing the dig-spot X, shown only in treasure-map mode.
	TreasureXMarker _xMarker;

	GameClient _gameClient;

	// In the almanac's bottom hint row, shared with the inventory tab: only written
	// while this screen is on display.
	ButtonHint _hintCutaway;
	ButtonHint _hintZoom;

	public void BindViewHints(ButtonHint cutaway, ButtonHint zoom)
	{
		_hintCutaway = cutaway;
		_hintZoom = zoom;
		UpdateViewHints();
	}

	public void Initialize(GameClient gameClient)
	{
		_gameClient = gameClient;
	}

	// Open on this treasure map instead of the one last shown. Null leaves the
	// selection alone.
	public void SetPendingFocus(TreasureMapState map)
	{
		_pendingMap = map;
	}

	readonly MinimapMaterialBinding _overviewBind = new();
	readonly MinimapMaterialBinding _detailBind = new();

	// Lazy-created on first visible frame, once WorldState is available.
	readonly Dictionary<RegionData, Label> _labels = new();

	// The map on display; null = the world map. Held by reference so a map dug
	// up from earlier in the list doesn't shift the selection onto its neighbour.
	TreasureMapState _selectedMap;
	// Handed in by AlmanacScreen.Open, applied when the screen next shows.
	TreasureMapState _pendingMap;
	// Rebuild the list when the collected-map count changes or a map is first viewed.
	int _listMapCount = -1;
	bool _listDirty = true;

	// false = overview, true = detail. `_zoomBlend` chases it 0 → 1.
	bool _zoomedIn = true;
	float _zoomBlend = 1f;
	// The map's OWN cutaway: it starts on whatever the game is showing and never
	// changes the camera's. `_cutawayBlend` chases it 0 (surface) → 1.
	bool _cutaway;
	float _cutawayBlend;
	// Where the player has panned to, as an offset from the world center, in MAP
	// space (the north-rotated frame the textures are drawn in), meters. Kept in
	// map space because that is the frame pan input arrives in — screen up is −Y
	// here, with no rotation to apply. Stored at the DETAIL level's freedom; each
	// level re-clamps it to its own radius when it draws.
	Vector2 _panOffsetMap;
	// Cleared on open so the first frame with a live world centers on the player.
	bool _panPrimed;

	public override void _Ready()
	{
		Visible = false;
		// This modal is Tab/controller-navigated with no mouse-driven focus, so the
		// selector is unreachable unless we hand it focus when the tab is shown.
		VisibilityChanged += OnVisibilityChanged;
		selectMapButtonHint?.SetHint("ui_accept", string.Empty);
		if (mapSelectorButton != null)
		{
			mapSelectorButton.Pressed += OpenMapList;
		}
		if (mapView != null)
		{
			mapView.Resized += PushEdgeFadeSize;
			PushEdgeFadeSize();
		}
		if (mapList != null)
		{
			mapList.Visible = false;
			mapList.ItemActivated += OnMapListActivated;
			mapList.ItemClicked += OnMapListClicked;
			mapList.GuiInput += OnMapListGuiInput;
			mapList.FocusExited += CloseMapList;
		}
		if (overviewRect != null && overviewViewport != null)
		{
			overviewRect.Texture = overviewViewport.GetTexture();
		}
		if (detailRect != null && detailViewport != null)
		{
			detailRect.Texture = detailViewport.GetTexture();
		}
	}

	void OnVisibilityChanged()
	{
		if (!Visible)
		{
			SetViewportActive(overviewViewport, false);
			SetViewportActive(detailViewport, false);
			CloseMapList();
			return;
		}
		if (_pendingMap != null)
		{
			_selectedMap = _pendingMap;
			_pendingMap = null;
			_listDirty = true;
		}
		if (mapSelectorButton != null)
		{
			// Deferred: the control cannot take focus in the same frame its
			// visibility flips on.
			mapSelectorButton.CallDeferred(Control.MethodName.GrabFocus);
		}
		ResetView();
		_cutaway = _gameClient?.Sim?.Minimap?.Mode == Minimap.EMinimapMode.Indoor;
		_cutawayBlend = _cutaway ? 1f : 0f;
		UpdateViewHints();
	}

	// Zoomed in on the party: how the world map always opens.
	void ResetView()
	{
		_zoomedIn = true;
		_zoomBlend = 1f;
		_panPrimed = false;
	}

	// Only the world map zooms and has a cutaway (a treasure map is always the
	// surface), and the open map list takes the stick and d-pad for itself.
	bool AcceptsViewInput()
	{
		bool listOpen = mapList != null && mapList.Visible;
		return !listOpen && GetSelectedTreasureMap(_gameClient?.Sim?.WorldState?.SimState) == null;
	}

	void UpdateViewHints()
	{
		if (!Visible)
		{
			return;
		}
		bool show = AcceptsViewInput();
		if (_hintCutaway != null)
		{
			_hintCutaway.Visible = show;
			_hintCutaway.SetHint(CutawayAction, Loc.Get(Loc.Keys.map_hint_cutaway));
		}
		if (_hintZoom != null)
		{
			_hintZoom.Visible = show;
			_hintZoom.SetHint("LookUp", Loc.Get(Loc.Keys.map_hint_zoom));
			_hintZoom.GlyphOverrideKeyboard = InputGlyph.MouseWheel;
			_hintZoom.GlyphOverrideGamepad = InputGlyph.RightStick;
		}
	}

	public override void _UnhandledInput(InputEvent e)
	{
		if (!Visible)
		{
			return;
		}
		// Swallowed even where it does nothing, so it never reaches the camera.
		if (e.IsActionPressed(CutawayAction))
		{
			if (AcceptsViewInput())
			{
				_cutaway = !_cutaway;
			}
			GetViewport().SetInputAsHandled();
			return;
		}
		if (e is not InputEventMouseButton mb || !mb.Pressed)
		{
			return;
		}
		if (mb.ButtonIndex == MouseButton.WheelUp)
		{
			_zoomedIn = true;
		}
		else if (mb.ButtonIndex == MouseButton.WheelDown)
		{
			_zoomedIn = false;
		}
		else
		{
			return;
		}
		GetViewport().SetInputAsHandled();
	}

	public override void _Process(double delta)
	{
		if (!Visible)
		{
			return;
		}
		Minimap minimap = _gameClient?.Sim?.Minimap;
		if (minimap == null || mapView == null || minimap.SurfaceTexture == null)
		{
			return;
		}
		if (overviewSurface?.Material is not ShaderMaterial overviewMat)
		{
			return;
		}
		if (detailSurface?.Material is not ShaderMaterial detailMat)
		{
			return;
		}
		// Containers lay out deferred, so the panel has no size on the first frame.
		if (mapView.Size.X < 1f || mapView.Size.Y < 1f)
		{
			return;
		}

		SimState simState = _gameClient?.Sim?.WorldState?.SimState;
		TreasureMapState treasureMap = GetSelectedTreasureMap(simState);
		if (treasureMap != null && !treasureMap.Viewed)
		{
			treasureMap.Viewed = true;
			_listDirty = true;
		}
		SyncSelector(simState);
		EnsureOverlays();
		EnsureViewportSizes(minimap);

		if (treasureMap != null)
		{
			RenderTreasureMap(detailMat, minimap, treasureMap);
			return;
		}
		// The open list owns the stick / arrows for its own navigation.
		bool acceptInput = mapList == null || !mapList.Visible;
		RenderWorldMap(overviewMat, detailMat, minimap, (float)delta, acceptInput);
	}

	// ---- framing -----------------------------------------------------------

	void PushEdgeFadeSize()
	{
		(mapView.Material as ShaderMaterial)?.SetShaderParameter("panel_size", mapView.Size);
	}

	// Width / height of the map view, and so of both render targets.
	float ComputeViewAspect()
	{
		Vector2 size = mapView.Size;
		return size.X / size.Y;
	}

	// World XZ at the middle of the authored world.
	static Vector2 WorldCenterXZ(Minimap minimap)
	{
		Vector2 extent = minimap.ExtentMeters;
		Vector2I origin = minimap.WorldOriginXZ;
		return new Vector2(origin.X + extent.X * 0.5f, origin.Y + extent.Y * 0.5f);
	}

	// Half-extent that fits the WHOLE world. The map is spun so game-north points
	// up (NorthMapRotation), turning the authored world into a diamond — so the half-extent is the rotated world's bounding box,
	// ((extentX+extentZ)/2 · cos45). Rect corners past the diamond are
	// transparent (void_color).
	static float WorldViewRadius(Minimap minimap)
	{
		Vector2 extent = minimap.ExtentMeters;
		return Mathf.Max(1f, (extent.X + extent.Y) * 0.5f * Mathf.Sqrt2 * 0.5f);
	}

	// Half-extent the OVERVIEW level shows: the authored metre extent, but never
	// more than the world has. Where the cap bites, the overview fits the world
	// exactly and has nothing left to pan.
	float OverviewViewRadius(Minimap minimap)
	{
		return Mathf.Max(1f, Mathf.Min(overviewViewMeters * 0.5f, WorldViewRadius(minimap)));
	}

	// Half-extent the detail render covers: its texel height at the authored
	// texels-per-meter.
	float DetailViewRadius()
	{
		int px = detailViewport?.Size.Y ?? MinViewportPixels;
		return Mathf.Max(1f, px * 0.5f / Mathf.Max(0.05f, detailPixelsPerMeter));
	}

	// Map space is the world spun by −map_rotation: the frame the shader samples
	// in and the frame the textures are drawn in, with +Y screen-down.
	static Vector2 MapToWorldOffset(Vector2 mapOffset) => mapOffset.Rotated(NorthMapRotation);
	static Vector2 WorldToMapOffset(Vector2 worldOffset) => worldOffset.Rotated(-NorthMapRotation);

	// The zoomed-in center may go anywhere on the world: past the edge there is
	// only parchment, and stopping the VIEW at the edge instead would keep places
	// near it from ever being centered.
	static Vector2 ClampToWorld(Vector2 panOffsetMap, Minimap minimap)
	{
		Vector2 half = minimap.ExtentMeters * 0.5f;
		return WorldToMapOffset(MapToWorldOffset(panOffsetMap).Clamp(-half, half));
	}

	// The zoomed-out view stops at the bounding box of the rotated world. An axis
	// it already covers has no room to pan and stays centered.
	Vector2 ClampOverview(Vector2 panOffsetMap, Minimap minimap, float overviewRadius)
	{
		float world = WorldViewRadius(minimap);
		Vector2 room = new Vector2(
			Mathf.Max(0f, world - overviewRadius * ComputeViewAspect()),
			Mathf.Max(0f, world - overviewRadius));
		return panOffsetMap.Clamp(-room, room);
	}

	// A render target `height` texels tall in the panel's shape, scaled down whole
	// if its longer edge would pass the cap.
	Vector2I ViewportSize(float height)
	{
		float aspect = ComputeViewAspect();
		float cap = Mathf.Max(MinViewportPixels, maxViewportPixels);
		height *= Mathf.Min(1f, cap / (height * Mathf.Max(1f, aspect)));
		return new Vector2I(
			Mathf.Max(MinViewportPixels, Mathf.RoundToInt(height * aspect)),
			Mathf.Max(MinViewportPixels, Mathf.RoundToInt(height)));
	}

	static void SetViewportSize(SubViewport viewport, Vector2I size)
	{
		if (viewport != null && viewport.Size != size)
		{
			viewport.Size = size;
		}
	}

	// The overview covers the whole world at the authored meters-per-texel; the
	// detail render matches the panel so it displays 1:1 when fully zoomed in.
	void EnsureViewportSizes(Minimap minimap)
	{
		SetViewportSize(overviewViewport,
			ViewportSize(Mathf.Ceil(OverviewViewRadius(minimap) * 2f / Mathf.Max(0.05f, overviewMetersPerPixel))));
		SetViewportSize(detailViewport, ViewportSize(mapView.Size.Y));
	}

	// ---- world map ---------------------------------------------------------

	// Whole-authored-world view, north-up, with region labels and banked markers.
	void RenderWorldMap(ShaderMaterial overviewMat, ShaderMaterial detailMat, Minimap minimap, float delta,
		bool acceptInput)
	{
		Vector2 worldCenter = WorldCenterXZ(minimap);
		float overviewRadius = OverviewViewRadius(minimap);
		float detailRadius = DetailViewRadius();

		// Wait for a real player rather than priming on a null: an unspawned
		// party would park the detail view on the world origin and never retry.
		Player player = _gameClient?.Player;
		if (!_panPrimed && player != null)
		{
			Vector3 anchor = player.GlobalPosition;
			_panOffsetMap = WorldToMapOffset(new Vector2(anchor.X - worldCenter.X, anchor.Z - worldCenter.Y));
			_panPrimed = true;
		}

		// Zoom is a discrete two-level toggle; only the blend between them animates.
		if (acceptInput && Input.IsActionJustPressed("LookUp"))
		{
			_zoomedIn = true;
		}
		else if (acceptInput && Input.IsActionJustPressed("LookDown"))
		{
			_zoomedIn = false;
		}
		_zoomBlend = Mathf.MoveToward(_zoomBlend, _zoomedIn ? 1f : 0f, delta / Mathf.Max(0.01f, zoomTransitionSeconds));
		float t = Mathf.SmoothStep(0f, 1f, _zoomBlend);

		// A view radius is a multiplier, so the zoom interpolates geometrically —
		// a linear lerp crawls at the wide end and lurches at the near one.
		float viewRadius = Mathf.Exp(Mathf.Lerp(Mathf.Log(overviewRadius), Mathf.Log(detailRadius), t));

		Vector2 pan = acceptInput ? Input.GetVector("MoveLeft", "MoveRight", "MoveUp", "MoveDown") : Vector2.Zero;
		if (pan != Vector2.Zero)
		{
			_panOffsetMap += pan * (panScreensPerSecond * viewRadius * 2f * delta);
		}
		// Each level has its OWN clamp, and the DISPLAYED center interpolates between
		// the two, so the zoomed-out level can sit on the world center while the
		// detail level keeps the pan. The STORED pan takes the looser, detail one:
		// clamping it to the overview would lose where the player had been looking.
		_panOffsetMap = ClampToWorld(_panOffsetMap, minimap);
		Vector2 overviewCenterMap = ClampOverview(_panOffsetMap, minimap, overviewRadius);
		Vector2 detailCenterMap = _panOffsetMap;
		Vector2 viewCenterMap = overviewCenterMap.Lerp(detailCenterMap, t);
		Vector2 viewCenterWorld = worldCenter + MapToWorldOffset(viewCenterMap);

		// State A is always the surface and B the cutaway.
		_cutawayBlend = Mathf.MoveToward(_cutawayBlend, _cutaway ? 1f : 0f,
			delta / Mathf.Max(0.01f, cutawayTransitionSeconds));
		Minimap.StateSnapshot surface = minimap.CaptureState(Minimap.EMinimapMode.Outdoor);
		Minimap.StateSnapshot cutaway = minimap.CaptureState(Minimap.EMinimapMode.Indoor);
		float stateTransition = Mathf.SmoothStep(0f, 1f, _cutawayBlend);

		_overviewBind.Push(overviewMat, minimap, minimap.WorldMapExplorationTexture, minimap.ActiveReferenceElevationY,
			surface, cutaway);
		PushFraming(overviewMat, worldCenter + MapToWorldOffset(overviewCenterMap), overviewRadius,
			NorthMapRotation, stateTransition, 0f);
		_detailBind.Push(detailMat, minimap, minimap.WorldMapExplorationTexture, minimap.ActiveReferenceElevationY,
			surface, cutaway);
		PushFraming(detailMat, worldCenter + MapToWorldOffset(detailCenterMap), detailRadius,
			NorthMapRotation, stateTransition, 0f);

		// The overview stays at full alpha underneath and the detail dissolves over
		// it, so charted ground reads as a straight cross-fade with no panel showing
		// through at half blend.
		LayoutLayer(overviewRect, overviewCenterMap, overviewRadius, viewCenterMap, viewRadius, 1f, t < 0.999f);
		LayoutLayer(detailRect, detailCenterMap, detailRadius, viewCenterMap, viewRadius, t, t > 0.001f);
		SetViewportActive(overviewViewport, t < 0.999f);
		SetViewportActive(detailViewport, t > 0.001f);

		// Region names belong to the whole-world read only.
		UpdateRegionLabels(viewCenterWorld, viewRadius);
		if (regionLabels != null)
		{
			regionLabels.Modulate = new Color(1f, 1f, 1f, 1f - t);
			regionLabels.Visible = t < 0.999f;
		}
		FrameMarkers(_overviewMarkers, viewCenterWorld, viewRadius, 1f - t);
		FrameMarkers(_detailMarkers, viewCenterWorld, viewRadius, t);
		if (_xMarker != null)
		{
			_xMarker.Visible = false;
		}
	}

	// A single treasure map: terrain only (no labels/markers), zoomed in, spun to
	// the map's own random heading, centered on the dig spot, with fog forced off
	// (min_reveal = 1) so the marked land shows even if never explored. Only state
	// B is used — no crossfade — so state_transition is pinned to 1. Drawn on the
	// detail layer at panel scale; the world map's own view is parked so switching
	// back to it opens on the party again.
	void RenderTreasureMap(ShaderMaterial detailMat, Minimap minimap, TreasureMapState map)
	{
		ResetView();

		// Always the uncut surface, even when the player reads the map under a roof or
		// underground: the dig spot is on the surface. Shaded relative to the dig
		// site's own elevation, biased into the textures' height space.
		Minimap.StateSnapshot surface = minimap.CaptureState(Minimap.EMinimapMode.Outdoor);
		_detailBind.Push(detailMat, minimap, minimap.ExplorationTexture, map.DigLocation.Y - minimap.HeightBias,
			surface, surface);
		Vector2 center = new Vector2(map.DigLocation.X, map.DigLocation.Z);
		PushFraming(detailMat, center, treasureMapViewRadiusMeters, map.MapRotation, 1f, 1f);
		LayoutLayer(overviewRect, Vector2.Zero, 1f, Vector2.Zero, 1f, 0f, false);
		LayoutLayer(detailRect, Vector2.Zero, treasureMapViewRadiusMeters,
			Vector2.Zero, treasureMapViewRadiusMeters, 1f, true);
		SetViewportActive(overviewViewport, false);
		SetViewportActive(detailViewport, true);

		HideOverlays();
		if (_xMarker != null)
		{
			// Dig spot is the view center; place the X there in mapView space,
			// matching the marker-icon projection.
			_xMarker.Position = mapView.Size * 0.5f;
			_xMarker.Visible = true;
		}
	}

	// ---- layers ------------------------------------------------------------

	// Scale and place one render target so the world area it covers (its own
	// center + radius, in map space) lands exactly where the current view framing
	// says it should. This is what keeps the two layers registered on each other
	// mid-zoom.
	void LayoutLayer(TextureRect rect, Vector2 texCenterMap, float texRadius,
		Vector2 viewCenterMap, float viewRadius, float alpha, bool visible)
	{
		if (rect == null)
		{
			return;
		}
		rect.Visible = visible;
		if (!visible)
		{
			return;
		}
		Vector2 panel = mapView.Size;
		float pxPerMeter = panel.Y / Mathf.Max(0.001f, viewRadius * 2f);
		Vector2 size = new Vector2(ComputeViewAspect(), 1f) * (texRadius * 2f * pxPerMeter);
		Vector2 center = panel * 0.5f + (texCenterMap - viewCenterMap) * pxPerMeter;
		rect.Size = size;
		rect.Position = center - size * 0.5f;
		// A transparent SubViewport's texture is premultiplied (the rects' material
		// blends it so), which makes a fade scale rgb as well as alpha.
		rect.Modulate = new Color(alpha, alpha, alpha, alpha);
	}

	// A layer contributing nothing this frame stops rendering entirely — these
	// are full-screen shader passes and the map is a modal.
	static void SetViewportActive(SubViewport viewport, bool active)
	{
		if (viewport == null)
		{
			return;
		}
		SubViewport.UpdateMode want = active ? SubViewport.UpdateMode.Always : SubViewport.UpdateMode.Disabled;
		if (viewport.RenderTargetUpdateMode != want)
		{
			viewport.RenderTargetUpdateMode = want;
		}
	}

	void PushFraming(ShaderMaterial mat, Vector2 centerWorldXZ, float viewRadius, float rotation,
		float stateTransition, float minReveal)
	{
		mat.SetShaderParameter("player_world_xz", centerWorldXZ);
		mat.SetShaderParameter("view_radius_meters", viewRadius);
		mat.SetShaderParameter("view_aspect", ComputeViewAspect());
		mat.SetShaderParameter("map_rotation", rotation);
		mat.SetShaderParameter("state_transition", stateTransition);
		mat.SetShaderParameter("min_reveal", minReveal);
	}

	// ---- overlays ----------------------------------------------------------

	// Lazily create the panel-scale overlays as children of mapView, above both
	// map layers. The X is added last so it sits on top of the markers.
	void EnsureOverlays()
	{
		if (mapView == null)
		{
			return;
		}
		if (_overviewMarkers == null)
		{
			_overviewMarkers = MapMarkerOverlay.Create(_gameClient, unknownMarkerIcon, markerIconSize,
				fadeWithChartReveal: true, circleMaskFraction: 0f);
			_overviewMarkers.ActiveCampfireOnly = true;
			mapView.AddChild(_overviewMarkers);
		}
		if (_detailMarkers == null)
		{
			_detailMarkers = MapMarkerOverlay.Create(_gameClient, unknownMarkerIcon, markerIconSize,
				fadeWithChartReveal: true, circleMaskFraction: 0f);
			mapView.AddChild(_detailMarkers);
		}
		if (_xMarker == null)
		{
			_xMarker = new TreasureXMarker { icon = treasureXIcon, MouseFilter = MouseFilterEnum.Ignore };
			mapView.AddChild(_xMarker);
		}
	}

	static void FrameMarkers(MapMarkerOverlay overlay, Vector2 centerWorldXZ, float viewRadius, float alpha)
	{
		if (overlay == null)
		{
			return;
		}
		overlay.Visible = alpha > 0.001f;
		if (!overlay.Visible)
		{
			return;
		}
		overlay.Modulate = new Color(1f, 1f, 1f, alpha);
		overlay.SetFraming(centerWorldXZ, viewRadius, NorthMapRotation);
	}

	// Hide the world-map-only overlays (region labels + markers) for treasure mode.
	void HideOverlays()
	{
		if (regionLabels != null)
		{
			regionLabels.Visible = false;
		}
		if (_overviewMarkers != null)
		{
			_overviewMarkers.Visible = false;
		}
		if (_detailMarkers != null)
		{
			_detailMarkers.Visible = false;
		}
	}

	// ---- treasure-map selector --------------------------------------------

	// Rebuild the list from the collected maps when their count changes (a map
	// found or dug up) or one is first viewed, and keep the button's caption and
	// the hint's pulse in step with it.
	void SyncSelector(SimState simState)
	{
		int count = simState?.TreasureMaps.Count ?? 0;
		if (count != _listMapCount)
		{
			_listMapCount = count;
			_listDirty = true;
		}
		if (!_listDirty)
		{
			return;
		}
		_listDirty = false;

		bool anyUnviewed = false;
		if (mapList != null)
		{
			mapList.Clear();
			mapList.AddItem(Loc.Get(Loc.Keys.map_option_world));
		}
		for (int i = 0; i < count; i++)
		{
			TreasureMapState map = simState.TreasureMaps[i];
			anyUnviewed |= !map.Viewed;
			if (mapList == null)
			{
				continue;
			}
			int row = mapList.AddItem(Loc.Format(Loc.Keys.map_option_treasure, (i + 1).ToString()));
			if (!map.Viewed)
			{
				mapList.SetItemCustomFgColor(row, unviewedMapColor);
			}
		}
		if (mapSelectorButton != null)
		{
			int selected = SelectedRow(simState);
			mapSelectorButton.Text = selected == 0
				? Loc.Get(Loc.Keys.map_option_world)
				: Loc.Format(Loc.Keys.map_option_treasure, selected.ToString());
		}
		selectMapButtonHint?.SetGlowing(anyUnviewed);
	}

	// List row of the map on display: 0 = world map, N = treasure map N. A map
	// dug up while selected reads as the world map.
	int SelectedRow(SimState simState)
	{
		if (_selectedMap == null || simState == null)
		{
			return 0;
		}
		return simState.TreasureMaps.IndexOf(_selectedMap) + 1;
	}

	TreasureMapState GetSelectedTreasureMap(SimState simState)
	{
		return SelectedRow(simState) > 0 ? _selectedMap : null;
	}

	void OpenMapList()
	{
		if (mapList == null)
		{
			return;
		}
		mapList.Visible = true;
		int row = SelectedRow(_gameClient?.Sim?.WorldState?.SimState);
		if (row < mapList.ItemCount)
		{
			mapList.Select(row);
			mapList.EnsureCurrentIsVisible();
		}
		mapList.GrabFocus();
		UpdateViewHints();
	}

	void CloseMapList()
	{
		if (mapList == null || !mapList.Visible)
		{
			return;
		}
		mapList.Visible = false;
		UpdateViewHints();
		if (Visible && mapSelectorButton != null)
		{
			mapSelectorButton.CallDeferred(Control.MethodName.GrabFocus);
		}
	}

	void ChooseRow(long row)
	{
		SimState simState = _gameClient?.Sim?.WorldState?.SimState;
		int idx = (int)row - 1;
		_selectedMap = simState != null && idx >= 0 && idx < simState.TreasureMaps.Count
			? simState.TreasureMaps[idx]
			: null;
		_listDirty = true;
		CloseMapList();
	}

	void OnMapListActivated(long row)
	{
		ChooseRow(row);
	}

	void OnMapListClicked(long row, Vector2 atPosition, long mouseButtonIndex)
	{
		if (mouseButtonIndex == (long)MouseButton.Left)
		{
			ChooseRow(row);
		}
	}

	// Cancel closes the list, not the whole almanac behind it.
	void OnMapListGuiInput(InputEvent e)
	{
		if (e.IsActionPressed("ui_cancel"))
		{
			CloseMapList();
			mapList.AcceptEvent();
		}
	}

	// ---- region labels -----------------------------------------------------

	// Mirrors the world→UV math in minimap.gdshader so labels track the shader's
	// rendered content exactly: a centroid at centerWorldXZ sits mid-panel and
	// ±viewRadius lands on its top / bottom edge. Each label is centered on its
	// centroid.
	void UpdateRegionLabels(Vector2 centerWorldXZ, float viewRadius)
	{
		if (regionLabels == null)
		{
			return;
		}
		WorldState ws = _gameClient?.Sim?.WorldState;
		if (ws == null)
		{
			return;
		}
		IReadOnlyDictionary<RegionData, Vector2> centroids = ws.RegionCentroidsXZ;
		if (centroids == null || centroids.Count == 0)
		{
			return;
		}

		Vector2 panelSize = regionLabels.Size;
		float diameter = viewRadius * 2f;
		if (diameter <= 0f)
		{
			return;
		}

		foreach (var kv in centroids)
		{
			RegionData region = kv.Key;
			if (region == null)
			{
				continue;
			}
			if (!_labels.TryGetValue(region, out Label label))
			{
				label = CreateRegionLabel(region);
				regionLabels.AddChild(label);
				_labels[region] = label;
			}

			bool show = ws.SimState.IsRegionDiscovered(region);
			label.Visible = show;
			if (!show)
			{
				continue;
			}

			Vector2 centroid = kv.Value;
			// Mirror the shader: screen offset → world offset is a +NorthMapRotation
			// spin, so world offset → screen inverts it.
			Vector2 px = panelSize * 0.5f + WorldToMapOffset(centroid - centerWorldXZ) * (panelSize.Y / diameter);
			Vector2 labelSize = label.Size;
			label.Position = new Vector2(px.X - labelSize.X * 0.5f, px.Y - labelSize.Y * 0.5f);
		}
	}

	Label CreateRegionLabel(RegionData region)
	{
		Label label = new Label();
		label.Text = region.displayName.ToString();
		label.HorizontalAlignment = HorizontalAlignment.Center;
		label.VerticalAlignment = VerticalAlignment.Center;
		label.MouseFilter = Control.MouseFilterEnum.Ignore;
		// Dark outline keeps the name readable over both bright surface
		// tiles and dark void margins. Match the panel's warm border tint
		// so the labels feel like part of the map's frame, not the HUD.
		label.AddThemeColorOverride("font_color", new Color(0.95f, 0.92f, 0.78f, 1f));
		label.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
		label.AddThemeConstantOverride("outline_size", 4);
		return label;
	}

}
