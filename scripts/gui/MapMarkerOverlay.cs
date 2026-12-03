using Godot;

// Draws discovered map markers over a minimap-style surface. One instance
// overlays the HUD minimap, another the full world-map screen (created in code by
// each host and parented over its map surface). Projects each marker's world XZ
// to panel pixels with the SAME framing the minimap shader renders with (center
// world XZ + view radius), so icons sit on the terrain beneath them.
//
// Both hosts draw every charted marker (SimState.EnumerateMarkers); the world
// map's icons additionally fade in with their ground while a chart-reveal sweep
// is showing (FadeWithChartReveal). Sensed markers draw
// a shared "?" (UnknownIcon); Identified markers draw the record's own icon. Until
// art is wired both fall back to a drawn placeholder ("?" glyph / filled dot) so
// the system is visible immediately.
[GlobalClass]
public partial class MapMarkerOverlay : Control
{
    // Shared "?" icon for Sensed (existence-known-but-unidentified) markers. Set
    // by the host from its own [Export]; null falls back to a drawn "?" glyph.
    public Texture2D UnknownIcon;
    // Drawn icon size in panel pixels (square).
    public float IconSize = 24f;
    // True for the world map: icons follow the chart-reveal sweep's ground alpha.
    // The minimap never sweeps.
    public bool FadeWithChartReveal;
    // HUD minimap: icons fade out as they near the edge of the ellipse inscribed in
    // the panel (the map's own torn edge), so none poke past it. Off for the world map.
    public bool EllipseMask;
    // The whole-world map: draw the world's single LIT campfire and nothing else,
    // so it stays legible. Every other static marker and every live marker is
    // skipped; a region's map draws the full set.
    public bool ActiveCampfireOnly;

    private GameClient _gameClient;
    // Framing pushed by the host each frame before the redraw.
    private Vector2 _centerWorldXZ;
    private float _viewRadiusMeters;
    // Matches the map shader's map_rotation: the world sampling spin that puts
    // game-north (world map) or the camera's forward (HUD minimap) up. Applied to
    // each icon's world offset so icons track the rotated terrain and stay upright.
    private float _mapRotation;
    // Ground per panel pixel up the panel over ground per pixel across it.
    private float _viewStretch = 1f;
    private bool _framed;
    // World Y above which each of the map's two states is cut away, and how far the
    // map has crossfaded from A to B.
    private float _cutYA;
    private float _cutYB;
    private float _cutBlend;
    // A marker stands exactly on its ground, which may be the cut's own top surface.
    private const float CutTolerance = 0.5f;

    public static MapMarkerOverlay Create(GameClient gameClient, Texture2D unknownIcon, float iconSize, bool fadeWithChartReveal, bool ellipseMask)
    {
        var overlay = new MapMarkerOverlay
        {
            _gameClient = gameClient,
            UnknownIcon = unknownIcon,
            IconSize = iconSize,
            FadeWithChartReveal = fadeWithChartReveal,
            EllipseMask = ellipseMask,
            MouseFilter = MouseFilterEnum.Ignore,
            ClipContents = true,
        };
        overlay.SetAnchorsPreset(LayoutPreset.FullRect);
        return overlay;
    }

    // Host pushes the current framing each frame, then the overlay redraws.
    // center = world XZ at panel center; viewRadiusMeters = half the world extent
    // the panel's HEIGHT covers (a wide panel shows more side to side); mapRotation
    // matches the shader's map_rotation; viewStretch its view_stretch.
    public void SetFraming(Vector2 centerWorldXZ, float viewRadiusMeters, float mapRotation = 0f, float viewStretch = 1f)
    {
        _viewStretch = viewStretch;
        _centerWorldXZ = centerWorldXZ;
        _viewRadiusMeters = viewRadiusMeters;
        _mapRotation = mapRotation;
        _framed = true;
        QueueRedraw();
    }

    // Hide what stands above the map's cut, fading with the map. The same two states
    // and blend the map's material is given. Call it each frame, beside SetFraming.
    public void SetCut(Minimap minimap, in Minimap.StateSnapshot a, in Minimap.StateSnapshot b, float blend)
    {
        _cutYA = a.CutHeight + minimap.HeightBias;
        _cutYB = b.CutHeight + minimap.HeightBias;
        _cutBlend = blend;
    }

    private float CutFade(Vector3 worldPosition)
    {
        float shownA = worldPosition.Y <= _cutYA + CutTolerance ? 1f : 0f;
        float shownB = worldPosition.Y <= _cutYB + CutTolerance ? 1f : 0f;
        return Mathf.Lerp(shownA, shownB, _cutBlend);
    }

    public override void _Draw()
    {
        if (!_framed || _viewRadiusMeters <= 0f)
        {
            return;
        }
        SimState sim = _gameClient?.Sim?.WorldState?.SimState;
        if (sim == null)
        {
            return;
        }
        Vector2 panel = Size;
        if (panel.X <= 0f || panel.Y <= 0f)
        {
            return;
        }
        // Resolved once: the lit campfire is world-unique, so the filter is a
        // key comparison rather than a per-marker lookup.
        Vector3I litCampfireKey = default;
        if (ActiveCampfireOnly)
        {
            CampfireSimState lit = sim.LitCampfire;
            if (lit == null)
            {
                return;
            }
            litCampfireKey = MapMarkerRecord.KeyFor(lit.WorldPosition);
        }
        Vector2 center = panel * 0.5f;
        Minimap minimap = FadeWithChartReveal ? _gameClient?.Sim?.Minimap : null;
        foreach (MapMarkerRecord record in sim.EnumerateMarkers())
        {
            if (record == null || record.Level < EMapMarkerLevel.Sensed)
            {
                continue;
            }
            if (ActiveCampfireOnly && MapMarkerRecord.KeyFor(record.WorldPosition) != litCampfireKey)
            {
                continue;
            }
            Vector2 px = Project(record.WorldPosition, center, panel);
            if (!IsOnPanel(px, panel))
            {
                continue;
            }
            float revealAlpha = minimap?.ChartRevealAlphaAt(record.WorldPosition) ?? 1f;
            float edgeFade = EllipseEdgeFade(px, panel) * CutFade(record.WorldPosition);
            if (edgeFade <= 0f)
            {
                continue;
            }
            revealAlpha *= edgeFade;
            DrawSetTransform(px, 0f, Vector2.One);
            DrawMarker(record, sim, revealAlpha);
        }
        if (!ActiveCampfireOnly)
        {
            DrawLiveMarkers(center, panel);
        }
        DrawSetTransform(Vector2.Zero, 0f, Vector2.One);
    }

    // World position → panel px. Rotates by -mapRotation to invert the shader's
    // world sampling spin (screen offset → world offset) so the icon lands on the
    // same terrain the shader draws under it.
    private Vector2 Project(Vector3 worldPosition, Vector2 center, Vector2 panel)
    {
        Vector2 worldOffset = new Vector2(worldPosition.X - _centerWorldXZ.X, worldPosition.Z - _centerWorldXZ.Y);
        Vector2 onMap = worldOffset.Rotated(-_mapRotation) * (panel.Y / (_viewRadiusMeters * 2f));
        return center + new Vector2(onMap.X * _viewStretch, onMap.Y);
    }

    // Whether any of an icon centered at px falls on the panel.
    private bool IsOnPanel(Vector2 px, Vector2 panel)
    {
        return new Rect2(Vector2.Zero, panel).Grow(IconSize).HasPoint(px);
    }

    // Ellipse edge fade for an icon centered at px (panel pixels): 1 in the
    // interior, ramping to 0 as the icon's outer edge reaches the ellipse inscribed
    // in the panel. 1 without EllipseMask (the world map). The inward distance is
    // the same estimate as the shaders' ellipse_inward_pixels.
    private float EllipseEdgeFade(Vector2 px, Vector2 panel)
    {
        if (!EllipseMask)
        {
            return 1f;
        }
        Vector2 semi = (panel * 0.5f).Max(Vector2.One);
        Vector2 p = px - semi;
        float gradient = (p / (semi * semi)).Length();
        float inward = Mathf.Min(semi.X, semi.Y);
        if (gradient > 1e-6f)
        {
            float k = (p / semi).Length();
            inward = (1f - k) * k / gradient;
        }
        float half = IconSize * 0.5f;
        return Mathf.Clamp((inward - half) / Mathf.Max(half, 1f), 0f, 1f);
    }

    // Live markers (talkable NPCs, death sacks): drawn at each one's CURRENT
    // position every redraw, always visible — no fog-reveal gate, so they show on
    // both the minimap and world map the instant they exist. Sourced from the live
    // Sim rather than the party's chart the static markers above come from.
    private void DrawLiveMarkers(Vector2 center, Vector2 panel)
    {
        Sim sim = _gameClient?.Sim;
        if (sim == null)
        {
            return;
        }
        System.Collections.Generic.IReadOnlyList<LiveMapMarker> markers = sim.LiveMapMarkers;
        for (int i = 0; i < markers.Count; i++)
        {
            LiveMapMarker marker = markers[i];
            if (marker == null || !marker.IsActive)
            {
                continue;
            }
            DrawLiveIcon(marker.Icon, marker.Modulate, marker.WorldPosition, center, panel);
        }
        // A sack is rarely resident while the map is open, so its grave is drawn
        // from the sim's index rather than a node-registered LiveMapMarker.
        Texture2D graveIcon = sim.SimData?.deathSackMarkerIcon;
        if (graveIcon != null)
        {
            Color graveTint = sim.SimData.deathSackMarkerTint;
            System.Collections.Generic.IReadOnlyList<DeathSackSimState> sacks = sim.DeathSacks;
            for (int i = 0; i < sacks.Count; i++)
            {
                DrawLiveIcon(graveIcon, graveTint, sacks[i].WorldPosition, center, panel);
            }
        }
    }

    private void DrawLiveIcon(Texture2D tex, Color modulate, Vector3 wp, Vector2 center, Vector2 panel)
    {
        if (tex == null)
        {
            return;
        }
        Vector2 px = Project(wp, center, panel);
        if (!IsOnPanel(px, panel))
        {
            return;
        }
        float edgeFade = EllipseEdgeFade(px, panel) * CutFade(wp);
        if (edgeFade <= 0f)
        {
            return;
        }
        modulate.A *= edgeFade;
        float half = IconSize * 0.5f;
        DrawSetTransform(px, 0f, Vector2.One);
        DrawTextureRect(tex, new Rect2(-half, -half, IconSize, IconSize), false, modulate);
    }

    // Draws one marker centered at the current canvas origin (set via
    // DrawSetTransform). Gates on Level, not on whether an icon was stored, so a
    // Sensed marker always reads as "?" even though its real icon is already known.
    // For two-state markers (campfire) the Identified icon is tinted by the LIVE
    // active state (lit/unlit), read from `sim` each draw.
    // revealAlpha (0..1) fades the icon in with its ground during the camp reveal
    // sweep — 1 outside the animation, so normal display is unaffected.
    private void DrawMarker(MapMarkerRecord record, SimState sim, float revealAlpha)
    {
        if (revealAlpha <= 0f)
        {
            return;
        }
        bool identified = record.Level >= EMapMarkerLevel.Identified;
        Texture2D tex = identified ? record.Icon : UnknownIcon;
        float half = IconSize * 0.5f;
        Color modulate = Colors.White;
        if (identified)
        {
            modulate = (record.HasActiveState && sim.IsMarkerActive(record.WorldPosition))
                ? record.ActiveModulate
                : record.IconModulate;
        }
        modulate.A *= revealAlpha;

        // Forge markers: swap in the icon for the forge's fixed slot (derived from its
        // position, identical to the in-world floating model, so map and world agree)
        // and stamp its level. Resolvable while the chunk is unloaded — the slot is a
        // pure function of position and the level rides the always-resident forge cache.
        bool isForge = false;
        int forgeLevel = 0;
        if (identified && sim.TryGetForgeMarker(record.WorldPosition, out ForgeMarkerInfo forge))
        {
            isForge = true;
            forgeLevel = forge.Level;
            SimData simData = Sim.Current?.SimData;
            if (simData != null)
            {
                Texture2D slotIcon = simData.GetForgeSlotIcon(forge.Slot);
                if (slotIcon != null)
                {
                    tex = slotIcon;
                }
            }
        }

        if (tex != null)
        {
            DrawTextureRect(tex, new Rect2(-half, -half, IconSize, IconSize), false, modulate);
            // 1-based display so the badge number matches the star counts on the
            // interact HUD and forge screen (tier 0-4 → 1-5).
            if (isForge)
            {
                DrawLevelBadge(forgeLevel + 1, half, revealAlpha);
            }
            return;
        }
        // Placeholder until art is wired.
        if (identified)
        {
            DrawCircle(Vector2.Zero, half * 0.55f, new Color(0.95f, 0.85f, 0.4f, revealAlpha));
            return;
        }
        Font font = GetThemeDefaultFont();
        if (font != null)
        {
            int fs = Mathf.RoundToInt(IconSize);
            Vector2 sz = font.GetStringSize("?", HorizontalAlignment.Left, -1, fs);
            DrawString(font, new Vector2(-sz.X * 0.5f, sz.Y * 0.35f), "?",
                HorizontalAlignment.Left, -1, fs, new Color(0.9f, 0.9f, 0.9f, revealAlpha));
        }
    }

    // Stamp a small level number at the icon's bottom-right corner, with a dark
    // drop-shadow for legibility over any map ground. Used by forge markers.
    private void DrawLevelBadge(int level, float half, float alpha)
    {
        Font font = GetThemeDefaultFont();
        if (font == null)
        {
            return;
        }
        int fs = Mathf.Max(8, Mathf.RoundToInt(IconSize * 0.6f));
        string txt = level.ToString();
        Vector2 sz = font.GetStringSize(txt, HorizontalAlignment.Left, -1, fs);
        Vector2 pos = new Vector2(half - sz.X + 1f, half + sz.Y * 0.15f);
        DrawString(font, pos + new Vector2(1f, 1f), txt, HorizontalAlignment.Left, -1, fs, new Color(0f, 0f, 0f, alpha));
        DrawString(font, pos, txt, HorizontalAlignment.Left, -1, fs, new Color(1f, 1f, 1f, alpha));
    }
}
