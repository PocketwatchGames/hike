using System.Collections.Generic;
using Godot;

// World-map tab rendered inside AlmanacScreen. The Almanac wrapper owns
// InputSuppressed / hud-visibility / ui_cancel handling.
//
// A set of separate maps picked from a list: the whole world, one per discovered
// region, and the collected treasure maps. Each has ONE fixed framing (no zoom, no
// pan), and the screen always opens on the region the party is in.
//
// The terrain is drawn into a SubViewport `chunkPixels` times smaller than the
// panel and magnified with a nearest filter, so the shader works in whole chunky
// pixels. Labels and marker icons are overlaid at panel scale, projecting with the
// same UV math the shader uses.
//
// The map fills its panel whatever the shape: every "view radius" here is the
// VERTICAL half-extent of the panel. The shader's circular alpha mask is disabled
// via the material (mask_radius = 0.7071, softness = 0).
//
// "Map space" is the world spun by -NorthMapRotation: the north-up frame the map
// is drawn in, +Y screen-down.
[GlobalClass]
public partial class WorldMapScreen : Control
{
	// Hosts the map plus the label / marker overlays; everything below is
	// positioned in its local px. Its material (map_edge_fade) masks them all with
	// the rough fade at its edges, through clip_children = Only.
	[Export] public Control mapView;
	[Export] public SubViewport mapViewport;
	// Full-rect ColorRect inside mapViewport carrying the minimap ShaderMaterial.
	[Export] public ColorRect mapSurface;
	// Displays mapViewport's texture over mapView.
	[Export] public TextureRect mapRect;
	// Heading over the map: the name of the map on display.
	[Export] public Label mapTitle;
	// Panel pixels per map pixel. 1 = full resolution.
	[Export(PropertyHint.Range, "1,8,1")] public int chunkPixels = 4;
	// Kept clear between a region's (or the world's) extents and the panel edge, so
	// the edge fade does not eat into it.
	[Export(PropertyHint.Range, "0,200,1")] public float fitMarginPixels = 64f;
	// Cross-fade between the surface and the cutaway view.
	[Export(PropertyHint.Range, "0.05,2,0.01")] public float cutawayTransitionSeconds = 0.3f;
	// How long the old map takes to dissolve, and the new one to come up after it.
	[Export(PropertyHint.Range, "0.05,2,0.01")] public float mapFadeOutSeconds = 0.25f;
	[Export(PropertyHint.Range, "0.05,2,0.01")] public float mapFadeInSeconds = 0.4f;
	// On a region's map, the edge past the region's own chunks: as wide as this,
	// cut by the map's reveal noise like every map edge. 0 = no edge.
	[Export(PropertyHint.Range, "0,48,1,suffix:m")] public float regionFadeMeters = 25f;

	[ExportGroup("Overlays")]
	// Overlay control sized to mapView's rect; region labels are added as
	// children and positioned in local pixels each frame.
	[Export] public Control regionLabels;
	// Shared "?" icon drawn for Sensed (unidentified) map markers. Optional —
	// null falls back to a drawn "?" glyph. Identified markers use their own icon.
	[Export] public Texture2D unknownMarkerIcon;
	[Export(PropertyHint.Range, "8,96,1")] public int markerIconSize = 28;

	[ExportGroup("Map Selector")]
	// Holds one button per map, under a header per section. Pressing a button shows
	// its map; moving focus only moves the highlight.
	[Export] public Container mapList;
	// Around mapList; grows with it until the screen runs out of height.
	[Export] public ScrollContainer mapListScroll;
	// The panel the list is drawn on.
	[Export] public Control mapListPanel;
	[Export] public PackedScene mapButtonScene;
	[Export] public PackedScene mapHeaderScene;
	// Text colour of a treasure map the player has not displayed yet.
	[Export] public Color unviewedMapColor = new Color(0.13f, 0.36f, 0.5f);
	// Drawn at the dig spot (map center) on a treasure map, at its native size.
	[Export] public Texture2D treasureXIcon;

	// World-sampling spin (radians) that puts game-north (−X,−Z) at the top of
	// the map. +X is screen-right and +Z screen-down in the shader's unrotated
	// frame, so the (−X,−Z) diagonal starts at the upper-left; −π/4 rotates it
	// to straight up. Fed to the shader's map_rotation and mirrored by the label
	// / marker projection below so all three stay locked together. A treasure map
	// drawn at this heading reads the same way up as the world map.
	public const float NorthMapRotation = -Mathf.Pi / 4f;

	// Not CameraDown: that is D-pad down, which navigates the map list.
	const string CutawayAction = "MenuSecondary";

	MapMarkerOverlay _markers;

	// Full-rect overlay drawing the dig-spot X, shown only in treasure-map mode.
	TreasureXMarker _xMarker;

	GameClient _gameClient;

	// In the almanac's bottom hint row, shared with the inventory tab: only written
	// while this screen is on display.
	ButtonHint _hintSelect;
	ButtonHint _hintCutaway;

	public void BindViewHints(ButtonHint select, ButtonHint cutaway)
	{
		_hintSelect = select;
		_hintCutaway = cutaway;
		UpdateViewHints();
	}

	public void Initialize(GameClient gameClient)
	{
		_gameClient = gameClient;
	}

	// Open on this treasure map instead of the current region's. Null = the region.
	public void SetPendingFocus(TreasureMapState map)
	{
		_pendingMap = map;
	}

	// One selectable map. Both null = the whole world; at most one is set.
	readonly record struct MapChoice(RegionData Region, TreasureMapState Treasure);

	readonly record struct RegionExtents(Rect2 MapBounds, Vector2 CentroidXZ);

	readonly MinimapMaterialBinding _binding = new();

	Dictionary<RegionData, RegionExtents> _regionExtents;
	// Per region, one R8 texel per chunk column of the world: 255 = in the region.
	readonly Dictionary<RegionData, ImageTexture> _regionMasks = new();

	// Lazy-created on first visible frame, once WorldState is available.
	readonly Dictionary<RegionData, Label> _labels = new();

	// Held by reference, not row, so the list changing under it can't shift the
	// selection onto a neighbour.
	MapChoice _selected;
	// The map on display. Trails _selected while the old one dissolves.
	MapChoice _shown;
	// How much of _shown is revealed, 0..1.
	float _mapReveal = 1f;
	// Handed in by AlmanacScreen.Open, applied when the screen next shows.
	TreasureMapState _pendingMap;
	// The region the screen opened on, listed first of the regions.
	RegionData _openedRegion;
	// What mapList offers, top to bottom, and the button for each. Rebuilt when a map
	// is collected, a region is discovered or the screen opens.
	readonly List<MapChoice> _choices = new();
	readonly List<Button> _buttons = new();
	// Lowest and highest land on the map on display, what its colours span.
	Vector2 _elevationRange;
	int _listMapCount = -1;
	int _listRegionCount = -1;
	bool _listDirty = true;
	bool _selectionDirty = true;

	// The map's OWN cutaway: it starts on whatever the game is showing and never
	// changes the camera's. `_cutawayBlend` chases it 0 (surface) → 1.
	bool _cutaway;
	float _cutawayBlend;

	public override void _Ready()
	{
		Visible = false;
		VisibilityChanged += OnVisibilityChanged;
		if (mapView != null)
		{
			mapView.Resized += PushEdgeFadeSize;
			PushEdgeFadeSize();
		}
		if (mapList != null)
		{
			mapList.MinimumSizeChanged += FitListHeight;
			Resized += FitListHeight;
		}
		if (mapRect != null && mapViewport != null)
		{
			mapRect.Texture = mapViewport.GetTexture();
		}
	}

	void OnVisibilityChanged()
	{
		if (!Visible)
		{
			SetViewportActive(false);
			return;
		}
		_openedRegion = _gameClient?.GetMapRegion();
		_selected = _pendingMap != null
			? new MapChoice(null, _pendingMap)
			: new MapChoice(_openedRegion, null);
		_pendingMap = null;
		_shown = _selected;
		_mapReveal = 1f;
		_listDirty = true;
		_gameClient?.Sim?.Minimap?.RebuildBlockers();
		SetViewportActive(true);
		_cutaway = _gameClient?.Sim?.Minimap?.Mode == Minimap.EMinimapMode.Indoor;
		_cutawayBlend = _cutaway ? 1f : 0f;
		UpdateViewHints();
	}

	// A treasure map is always the surface.
	bool CanToggleCutaway()
	{
		return _shown.Treasure == null;
	}

	void UpdateViewHints()
	{
		if (!Visible)
		{
			return;
		}
		if (_hintSelect != null)
		{
			_hintSelect.Visible = true;
			_hintSelect.SetHint("ui_accept", Loc.Get(Loc.Keys.map_hint_select));
		}
		if (_hintCutaway != null)
		{
			_hintCutaway.Visible = CanToggleCutaway();
			_hintCutaway.SetHint(CutawayAction, Loc.Get(Loc.Keys.map_hint_cutaway));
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
			if (CanToggleCutaway())
			{
				_cutaway = !_cutaway;
			}
			GetViewport().SetInputAsHandled();
		}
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
		if (mapSurface?.Material is not ShaderMaterial material)
		{
			return;
		}
		// Containers lay out deferred, so the panel has no size on the first frame.
		if (mapView.Size.X < 1f || mapView.Size.Y < 1f)
		{
			return;
		}

		WorldState ws = _gameClient.Sim.WorldState;
		SyncSelector(ws, minimap);
		EnsureOverlays();
		LayoutMap();

		TickMapFade(ws, minimap, (float)delta);
		if (_shown.Treasure != null)
		{
			RenderTreasureMap(material, minimap, _shown.Treasure);
			return;
		}
		RenderChart(material, minimap, ws, (float)delta);
	}

	// ---- framing -----------------------------------------------------------

	void PushEdgeFadeSize()
	{
		(mapView.Material as ShaderMaterial)?.SetShaderParameter("panel_size", mapView.Size);
	}

	// Whole map pixels only, so the rect can overhang the panel by part of one; it is
	// centered to keep the view center on the panel's.
	void LayoutMap()
	{
		Vector2 panel = mapView.Size;
		Vector2I size = new Vector2I(
			Mathf.Max(1, Mathf.CeilToInt(panel.X / chunkPixels)),
			Mathf.Max(1, Mathf.CeilToInt(panel.Y / chunkPixels)));
		if (mapViewport.Size != size)
		{
			mapViewport.Size = size;
		}
		mapRect.Size = size * chunkPixels;
		mapRect.Position = ((panel - mapRect.Size) * 0.5f).Round();
	}

	// A hidden SubViewport with no camera would otherwise keep rendering.
	void SetViewportActive(bool active)
	{
		if (mapViewport != null)
		{
			mapViewport.RenderTargetUpdateMode = active
				? SubViewport.UpdateMode.Always
				: SubViewport.UpdateMode.Disabled;
		}
	}

	static Vector2 MapToWorldOffset(Vector2 mapOffset) => mapOffset.Rotated(NorthMapRotation);
	static Vector2 WorldToMapOffset(Vector2 worldOffset) => worldOffset.Rotated(-NorthMapRotation);

	// Map-space bounding box of a world-XZ rectangle.
	static Rect2 ComputeMapBounds(Rect2 worldRect)
	{
		Rect2 bounds = new Rect2(WorldToMapOffset(worldRect.Position), Vector2.Zero);
		bounds = bounds.Expand(WorldToMapOffset(worldRect.End));
		bounds = bounds.Expand(WorldToMapOffset(new Vector2(worldRect.End.X, worldRect.Position.Y)));
		return bounds.Expand(WorldToMapOffset(new Vector2(worldRect.Position.X, worldRect.End.Y)));
	}

	// Center and view radius that just fit `mapBounds` inside the panel's margin.
	(Vector2 centerWorldXZ, float viewRadius) FitView(Rect2 mapBounds)
	{
		Vector2 panel = mapView.Size;
		Vector2 usable = (panel - Vector2.One * (fitMarginPixels * 2f)).Max(Vector2.One);
		float metersPerPixel = Mathf.Max(mapBounds.Size.X / usable.X, mapBounds.Size.Y / usable.Y);
		return (MapToWorldOffset(mapBounds.GetCenter()), Mathf.Max(1f, metersPerPixel * panel.Y * 0.5f));
	}

	// The chunk columns a region owns never change after load, so this runs once.
	Dictionary<RegionData, RegionExtents> GetRegionExtents(WorldState ws)
	{
		if (_regionExtents != null)
		{
			return _regionExtents;
		}
		_regionExtents = new Dictionary<RegionData, RegionExtents>();
		Vector2 columnSize = Vector2.One * ChunkState.SIZE;
		foreach (KeyValuePair<RegionData, HashSet<Vector2I>> kv in ws.RegionColumns)
		{
			Rect2? bounds = null;
			Vector2 centerSum = Vector2.Zero;
			foreach (Vector2I column in kv.Value)
			{
				Rect2 worldRect = new Rect2((Vector2)column * ChunkState.SIZE, columnSize);
				Rect2 columnBounds = ComputeMapBounds(worldRect);
				bounds = bounds?.Merge(columnBounds) ?? columnBounds;
				centerSum += worldRect.GetCenter();
			}
			_regionExtents[kv.Key] = new RegionExtents(bounds.Value, centerSum / kv.Value.Count);
		}
		return _regionExtents;
	}

	// ---- maps --------------------------------------------------------------

	// Dissolve the old map all the way out, swap, then bring the new one up. They are
	// framed differently, so the two are never on screen together.
	void TickMapFade(WorldState ws, Minimap minimap, float delta)
	{
		if (_shown == _selected)
		{
			_mapReveal = Mathf.MoveToward(_mapReveal, 1f, delta / Mathf.Max(0.01f, mapFadeInSeconds));
			return;
		}
		_mapReveal = Mathf.MoveToward(_mapReveal, 0f, delta / Mathf.Max(0.01f, mapFadeOutSeconds));
		if (_mapReveal <= 0f)
		{
			_shown = _selected;
			ApplyShown(ws, minimap);
		}
	}

	// A region's map, or the whole world's: north-up, showing what the party has
	// charted. The whole world shows ground, region names and the lone campfire; a
	// region's map shows what blocks the way and every marker instead.
	void RenderChart(ShaderMaterial material, Minimap minimap, WorldState ws, float delta)
	{
		bool wholeWorld = _shown.Region == null;
		Rect2 mapBounds = wholeWorld
			? ComputeMapBounds(new Rect2(minimap.WorldOriginXZ, minimap.ExtentMeters))
			: GetRegionExtents(ws)[_shown.Region].MapBounds;
		(Vector2 center, float viewRadius) = FitView(mapBounds);

		// State A is always the surface and B the cutaway.
		_cutawayBlend = Mathf.MoveToward(_cutawayBlend, _cutaway ? 1f : 0f,
			delta / Mathf.Max(0.01f, cutawayTransitionSeconds));
		Minimap.StateSnapshot surface = minimap.CaptureState(Minimap.EMinimapMode.Outdoor);
		Minimap.StateSnapshot cutaway = minimap.CaptureState(Minimap.EMinimapMode.Indoor);
		float cutBlend = Mathf.SmoothStep(0f, 1f, _cutawayBlend);

		_binding.Push(material, minimap, minimap.WorldMapExplorationTexture, minimap.ActiveReferenceElevationY,
			surface, cutaway);
		PushFraming(material, center, viewRadius, NorthMapRotation, cutBlend);
		PushRevealDisc(material, center, 0f, 0f);
		if (wholeWorld)
		{
			PushRegionFade(material, null, 0f);
		}
		else
		{
			PushRegionFade(material, GetRegionMask(ws, minimap, _shown.Region), regionFadeMeters);
		}
		material.SetShaderParameter("elevation_span", _elevationRange);
		material.SetShaderParameter("draw_blockers", !wholeWorld);

		if (regionLabels != null)
		{
			regionLabels.Visible = wholeWorld;
			if (wholeWorld)
			{
				UpdateRegionLabels(ws, center, viewRadius);
			}
		}
		_markers.Visible = true;
		_markers.ActiveCampfireOnly = wholeWorld;
		_markers.SetFraming(center, viewRadius, NorthMapRotation);
		_markers.SetCut(minimap, surface, cutaway, cutBlend);
		_xMarker.Visible = false;
	}

	// A single treasure map: terrain only (no labels/markers), framed, spun and cut
	// to its reveal disc as the map says, centered on the dig spot. The disc shows
	// whether or not the party has explored it.
	void RenderTreasureMap(ShaderMaterial material, Minimap minimap, TreasureMapState map)
	{
		// Always the uncut surface, even when the player reads the map under a roof or
		// underground: the dig spot is on the surface. Shaded relative to the dig
		// site's own elevation, biased into the textures' height space.
		Minimap.StateSnapshot surface = minimap.CaptureState(Minimap.EMinimapMode.Outdoor);
		_binding.Push(material, minimap, minimap.ExplorationTexture, map.DigLocation.Y - minimap.HeightBias,
			surface, surface);
		Vector2 center = new Vector2(map.DigLocation.X, map.DigLocation.Z);
		PushFraming(material, center, map.ViewRadiusMeters, map.MapRotation, 1f);
		PushRevealDisc(material, center, map.RevealRadiusMeters, map.RevealMarginMeters);
		PushRegionFade(material, null, 0f);
		material.SetShaderParameter("elevation_span", Vector2.Zero);
		material.SetShaderParameter("draw_blockers", true);

		if (regionLabels != null)
		{
			regionLabels.Visible = false;
		}
		_markers.Visible = false;
		// The dig spot is the view center.
		_xMarker.Position = mapView.Size * 0.5f;
		_xMarker.Visible = true;
	}

	// `viewRadius` is the panel's; the render target covers slightly more.
	void PushFraming(ShaderMaterial mat, Vector2 centerWorldXZ, float viewRadius, float rotation,
		float stateTransition)
	{
		mat.SetShaderParameter("player_world_xz", centerWorldXZ);
		mat.SetShaderParameter("view_radius_meters", viewRadius * mapRect.Size.Y / mapView.Size.Y);
		mat.SetShaderParameter("view_aspect", mapRect.Size.X / mapRect.Size.Y);
		mat.SetShaderParameter("map_rotation", rotation);
		mat.SetShaderParameter("state_transition", stateTransition);
		mat.SetShaderParameter("map_reveal", _mapReveal);
		// What is drawn over the map fades with it.
		Color fade = new Color(1f, 1f, 1f, _mapReveal);
		_markers.Modulate = fade;
		_xMarker.Modulate = fade;
		if (regionLabels != null)
		{
			regionLabels.Modulate = fade;
		}
	}

	// A radius of 0 draws the party's chart; above 0, only the disc.
	static void PushRevealDisc(ShaderMaterial mat, Vector2 centerWorldXZ, float radius, float margin)
	{
		mat.SetShaderParameter("reveal_center_xz", centerWorldXZ);
		mat.SetShaderParameter("reveal_radius_meters", radius);
		mat.SetShaderParameter("reveal_margin_meters", margin);
	}

	// A fade of 0 draws every chunk in full.
	static void PushRegionFade(ShaderMaterial mat, Texture2D mask, float fadeMeters)
	{
		mat.SetShaderParameter("region_mask", mask);
		mat.SetShaderParameter("region_chunk_meters", (float)ChunkState.SIZE);
		mat.SetShaderParameter("region_fade_meters", mask != null ? fadeMeters : 0f);
	}

	// Indexed from the minimap's world origin, like every other map texture. A
	// region's chunk columns never change after load, so each is built once.
	ImageTexture GetRegionMask(WorldState ws, Minimap minimap, RegionData region)
	{
		if (_regionMasks.TryGetValue(region, out ImageTexture mask))
		{
			return mask;
		}
		Vector2I originChunk = minimap.WorldOriginXZ / ChunkState.SIZE;
		Vector2I size = new Vector2I(
			Mathf.Max(1, Mathf.CeilToInt(minimap.ExtentMeters.X / ChunkState.SIZE)),
			Mathf.Max(1, Mathf.CeilToInt(minimap.ExtentMeters.Y / ChunkState.SIZE)));
		byte[] texels = new byte[size.X * size.Y];
		foreach (Vector2I column in ws.RegionColumns[region])
		{
			Vector2I c = column - originChunk;
			if (c.X >= 0 && c.Y >= 0 && c.X < size.X && c.Y < size.Y)
			{
				texels[c.Y * size.X + c.X] = 255;
			}
		}
		mask = ImageTexture.CreateFromImage(Image.CreateFromData(size.X, size.Y, false, Image.Format.R8, texels));
		_regionMasks[region] = mask;
		return mask;
	}

	// Lazily create the overlays as children of mapView, above the map. The X is
	// added last so it sits on top of the markers.
	void EnsureOverlays()
	{
		if (_markers == null)
		{
			_markers = MapMarkerOverlay.Create(_gameClient, unknownMarkerIcon, markerIconSize,
				fadeWithChartReveal: true, ellipseMask: false);
			mapView.AddChild(_markers);
		}
		if (_xMarker == null)
		{
			_xMarker = new TreasureXMarker { icon = treasureXIcon, MouseFilter = MouseFilterEnum.Ignore };
			mapView.AddChild(_xMarker);
		}
	}

	// ---- map list ----------------------------------------------------------

	void SyncSelector(WorldState ws, Minimap minimap)
	{
		SimState simState = ws.SimState;
		int mapCount = simState.TreasureMaps.Count;
		int regionCount = simState.DiscoveredRegionCount;
		if (_listDirty || mapCount != _listMapCount || regionCount != _listRegionCount)
		{
			_listMapCount = mapCount;
			_listRegionCount = regionCount;
			_listDirty = false;
			RebuildList(ws);
			ApplyShown(ws, minimap);
		}
		if (_selectionDirty)
		{
			_selectionDirty = false;
			HighlightSelection();
		}
	}

	// World map, then the region the party is in, the other discovered regions, and
	// the treasure maps.
	void RebuildList(WorldState ws)
	{
		foreach (Node child in mapList.GetChildren())
		{
			mapList.RemoveChild(child);
			child.QueueFree();
		}
		_choices.Clear();
		_buttons.Clear();

		SimState simState = ws.SimState;
		AddChoice(default, simState);

		var regions = new List<RegionData>();
		Dictionary<RegionData, RegionExtents> extents = GetRegionExtents(ws);
		foreach (RegionState region in ws.Regions)
		{
			// A world's region table can name a region none of its chunks use.
			if (region.Data != null && extents.ContainsKey(region.Data)
				&& simState.IsRegionDiscovered(region.Data) && !regions.Contains(region.Data))
			{
				regions.Add(region.Data);
			}
		}
		if (regions.Remove(_openedRegion))
		{
			regions.Insert(0, _openedRegion);
		}
		if (regions.Count > 0)
		{
			AddHeader(Loc.Keys.map_header_regions);
		}
		foreach (RegionData region in regions)
		{
			AddChoice(new MapChoice(region, null), simState);
		}

		if (simState.TreasureMaps.Count > 0)
		{
			AddHeader(Loc.Keys.map_header_treasure);
		}
		foreach (TreasureMapState map in simState.TreasureMaps)
		{
			AddChoice(new MapChoice(null, map), simState);
		}

		// The selected map may have been dug up.
		if (!_choices.Contains(_selected))
		{
			_selected = default;
		}
		if (!_choices.Contains(_shown))
		{
			_shown = _selected;
		}
		// Up and down stop at the ends instead of wandering off the list.
		Button last = _buttons[^1];
		_buttons[0].FocusNeighborTop = _buttons[0].GetPathTo(_buttons[0]);
		last.FocusNeighborBottom = last.GetPathTo(last);
		_buttons[_choices.IndexOf(_selected)].GrabFocus();
	}

	void AddHeader(Loc.Keys key)
	{
		Label header = mapHeaderScene.Instantiate<Label>();
		header.Text = Loc.Get(key);
		mapList.AddChild(header);
	}

	void AddChoice(MapChoice choice, SimState simState)
	{
		Button button = mapButtonScene.Instantiate<Button>();
		button.Text = FormatMapName(choice, simState);
		button.Pressed += () => Select(choice);
		mapList.AddChild(button);
		_choices.Add(choice);
		_buttons.Add(button);
	}

	void Select(MapChoice choice)
	{
		_selected = choice;
		// Even when it was already selected: pressing a toggle flipped it.
		_selectionDirty = true;
	}

	void HighlightSelection()
	{
		for (int i = 0; i < _choices.Count; i++)
		{
			if (_choices[i].Treasure is { Viewed: false })
			{
				_buttons[i].AddThemeColorOverride("font_color", unviewedMapColor);
			}
			else
			{
				_buttons[i].RemoveThemeColorOverride("font_color");
			}
			_buttons[i].SetPressedNoSignal(_choices[i] == _selected);
		}
	}

	// What follows from the map on display changing.
	void ApplyShown(WorldState ws, Minimap minimap)
	{
		if (_shown.Treasure != null)
		{
			_shown.Treasure.Viewed = true;
		}
		else
		{
			_elevationRange = minimap.ComputeLandHeightRange(
				_shown.Region != null ? ws.RegionColumns[_shown.Region] : null);
		}
		if (mapTitle != null)
		{
			mapTitle.Text = FormatMapName(_shown, ws.SimState);
		}
		_selectionDirty = true;
		UpdateViewHints();
	}

	static string FormatMapName(MapChoice choice, SimState simState)
	{
		if (choice.Region != null)
		{
			return choice.Region.displayName.ToString();
		}
		if (choice.Treasure != null)
		{
			return Loc.Format(Loc.Keys.map_option_treasure,
				(simState.TreasureMaps.IndexOf(choice.Treasure) + 1).ToString());
		}
		return Loc.Get(Loc.Keys.map_option_world);
	}

	// A ScrollContainer asks for no height of its own: give it the list's, up to what
	// the screen has left around the panel.
	void FitListHeight()
	{
		float frame = mapListPanel.GetCombinedMinimumSize().Y - mapListScroll.GetCombinedMinimumSize().Y;
		float height = Mathf.Clamp(mapList.GetCombinedMinimumSize().Y, 0f, Mathf.Max(0f, Size.Y - frame));
		if (!Mathf.IsEqualApprox(mapListScroll.CustomMinimumSize.Y, height))
		{
			mapListScroll.CustomMinimumSize = new Vector2(mapListScroll.CustomMinimumSize.X, height);
		}
	}

	// ---- region labels -----------------------------------------------------

	// Mirrors the world→UV math in minimap.gdshader so labels track the shader's
	// rendered content exactly: a centroid at centerWorldXZ sits mid-panel and
	// ±viewRadius lands on its top / bottom edge. Each label is centered on its
	// centroid.
	void UpdateRegionLabels(WorldState ws, Vector2 centerWorldXZ, float viewRadius)
	{
		Vector2 panelSize = regionLabels.Size;
		float diameter = viewRadius * 2f;
		foreach (KeyValuePair<RegionData, RegionExtents> kv in GetRegionExtents(ws))
		{
			RegionData region = kv.Key;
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

			Vector2 centroid = kv.Value.CentroidXZ;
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
