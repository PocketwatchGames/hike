using Godot;
using System;
using System.Collections.Generic;

public partial class Hud : Control
{
	// Single active HUD per running game. Set in _Ready / cleared in
	// _ExitTree so callers outside the scene tree (LightningStrike's
	// proximity screen flash, etc.) can reach it without an explicit
	// reference chain.
	public static Hud Current { get; private set; }

	[Export] public GameClient gameClient;
	// Scene used for the persistent strip above the health bar — full
	// StatusEffectHud with icon + stack count badge + per-instance progress bar.
	[Export] PackedScene _statusEffectHudScene;
	// Scene used for the transient over-the-player notification — bare icon
	// only, no count, no progress bar. See StatusEffectIcon for the animation.
	[Export] PackedScene _statusEffectIconScene;
	// The weapon each attack button swings — the equipped one, or the unarmed
	// fallback in the left hand — with that attack's button hint.
	[Export] WeaponHud _weaponLeftSlot;
	[Export] WeaponHud _weaponRightSlot;
	[Export] ButtonHint _weaponLeftHint;
	[Export] ButtonHint _weaponRightHint;
	// The guard the sneak crouch raises — the equipped shield, or the bare-handed
	// fallback — with the Sneak button hint.
	[Export] WeaponHud _shieldSlot;
	[Export] ButtonHint _shieldHint;
	// The armor slot, also show button hint for dashing
	[Export] WeaponHud _armorSlot;
	[Export] ButtonHint _dashHint;
	// The hotbar strip, in display order: widget i shows belt slot i, empty or
	// not, and widgets past the hotbar's size are hidden, so wire as many as the
	// largest belt a member can have (PlayerData.beltCapacity + EStat.BeltSlots
	// from armor, traits and effects).
	[Export] Godot.Collections.Array<WeaponHud> _hotbarSlots = new();
	// Optional cycle hints beside the strip, shown on the pad only.
	[Export] ButtonHint _hotbarCycleLeftHint;
	[Export] ButtonHint _hotbarCycleRightHint;
	// One per hotbar widget, same order. Over the selected entry it is the
	// UseItem hint, filled while its action charges; over the others it is the
	// direct-select key (SelectItem1..N) on keyboard, and hidden on the pad.
	[Export] Godot.Collections.Array<ButtonHint> _hotbarUseHints = new();
	// Persistent strip parent — usually an HBoxContainer above the health bar.
	[Export] Control _statusEffectContainer;
	// Effects that last until dawn or longer (StatusEffectData.LastsUntilDawn).
	[Export] Control _boonContainer;
	// Health / armor / guard / oil / stamina / needs, shared with the inventory screens.
	[Export] PlayerVitalsHud _vitals;
	// Screen-space anchor for the transient over-the-player notification.
	// Positioned each frame from _player.HudAnchor projected to screen so the
	// icon floats above the character's head. Children (queued
	// StatusEffectIcons) inherit the position automatically.
	[Export] Control _statusEffectNotificationAnchor;
	// Details of the loot pile the player has highlighted. Hidden with the
	// gameplay widgets.
	[Export] ItemInfoPanel _lootInfoPanel;
	ItemState _lootInfoItem;
	[Export] HudEventLog _eventLog;
	// Lives on the AnnouncementCanvas beside the event log (above the camp screen).
	[Export] HudAnnouncementBanner _announcementBanner;
	[Export] Control _questContainer;
	[Export] PackedScene _questItemScene;
	[Export] ConversationController _dialoguePanel;
	// A knowledge source read as a page (a book) rather than a bubble.
	[Export] BookPage _bookPage;
	// The text box a conversation opens to name the player (NamePlayerAction).
	[Export] NamePrompt _namePrompt;
	// Where every speech bubble is spawned. Outside _gameplayWidgets.
	[Export] SpeechBubbles _speechBubbles;
	// The gameplay widgets (vitals, hotbar, minimap, quests, effects), hidden
	// while a conversation is open. The dialogue panel must sit outside it.
	[Export] Control _gameplayWidgets;
	[Export] HudRegionBanner _regionBanner;
	// The minimap's whole panel: the parchment fills it, the map sits inset inside
	// it. Its width is set each frame from its height and the camera's tilt.
	[Export] Control _minimapFrame;
	// Scrolling, torn-edged parchment behind the map (minimap_parchment.gdshader).
	[Export] TextureRect _minimapParchment;
	// Shows _minimapViewport through minimap_view.gdshader.
	[Export] TextureRect _minimapTexture;
	[Export] SubViewport _minimapViewport;
	// Full-rect ColorRect inside _minimapViewport carrying the minimap material.
	[Export] ColorRect _minimapSurface;
	// The "N", placed on an ellipse inside the map toward game-north, top pointing out.
	[Export] Control _minimapNorth;
	// Share of the map's half-size, from its centre, at which the "N" sits.
	[Export(PropertyHint.Range, "0,1,0.01")] float _minimapNorthRadius = 0.8f;
	// How far the map is squashed up the screen the way the camera's tilt squashes
	// the ground: 0 = straight down, 1 = as the camera sees it. The panel widens to
	// match, so a circle of ground fills it either way.
	[Export(PropertyHint.Range, "0,1,0.05")] float _minimapForeshortening = 1f;
	// Screen pixels per minimap pixel.
	[Export(PropertyHint.Range, "1,8,1")] int _minimapChunkPixels = 4;
	// The zoom holds still until its target has moved this far, metres. Any change of
	// scale redraws every chunky pixel, and the target drifts all day with the light.
	[Export(PropertyHint.Range, "0,16,0.5")] float _minimapZoomStepMeters = 4f;
	// Shared "?" icon drawn for Sensed (unidentified) map markers. Optional —
	// null falls back to a drawn "?" glyph. Identified markers use their own icon.
	[Export] Texture2D _unknownMarkerIcon;
	[Export(PropertyHint.Range, "8,64,1")] int _markerIconSize = 24;
	[Export] ButtonHint _buttonHintTurnLeft;
	[Export] ButtonHint _buttonHintTurnRight;
	[Export] ButtonHint _buttonHintIndoors;
	[Export] ButtonHint _buttonHintMap;
	[Export] TextureRect _weatherDay;
	[Export] TextureRect _weatherNight;
	// Covers _minimapFrame; the icons orbit its edge.
	[Export] Control _weatherContainer;
	// How far outside the parchment's edge the icons' centres travel, pixels.
	[Export] float _weatherOrbitOutsetPixels = 12f;
	// Height above the player's feet to sample sunlight for the cave-fade.
	// The feet voxel straddles the solid ground, so a sub-voxel bob while
	// moving flips it between lit air and dark ground and flickers the icon;
	// sampling a voxel up reads stable open-air sunlight.
	[Export] float _weatherSunSampleHeight = 1f;
	// Seconds for the cave-fade to traverse its full 0..1 range. Fading out
	// (descending underground) is slow so brief shadow dips don't blink the
	// icon away; fading back in is quick so it reappears promptly in the open.
	[Export] float _weatherCaveFadeOutSeconds = 10f;
	[Export] float _weatherCaveFadeInSeconds = 1f;
	// Full-screen white overlay flashed by TriggerLightningFlash. Sits
	// on top of every other HUD layer; mouse_filter = Ignore so it
	// never eats clicks. Alpha is driven each frame by _lightningFlashAlpha;
	// authored alpha in the scene should be 0 so the overlay is
	// invisible at boot.
	[Export] ColorRect _lightningFlashOverlay;
	// Current alpha of the lightning flash overlay (0 = invisible,
	// 1 = solid white). Decays at _lightningFlashFadeRate each second
	// back to 0.
	float _lightningFlashAlpha;
	float _lightningFlashFadeRate;
	Player _player;
	Inventory _inventory;
	// Managed mirror of _hotbarSlots (read per frame) and the current packing.
	WeaponHud[] _hotbarSlotsFlat = System.Array.Empty<WeaponHud>();
	ButtonHint[] _hotbarUseHintsFlat = System.Array.Empty<ButtonHint>();
	// Widget position of the selected entry, -1 when none is shown.
	int _hotbarSelectedWidget = -1;
	// Quest surfacing (view only — the quest lifecycle is sim-driven in World).
	// Bound to SimState.QuestLog on player spawn; one QuestItem widget per
	// active quest, refreshed each frame so counters / countdowns stay live.
	readonly Dictionary<QuestState, QuestItem> _questWidgets = new();
	QuestLog _questLog;
	// FIFO of pending region banners. Chained region crossings can fire in a
	// row; we serialize them so each gets its full visible window, dispatched
	// from _Process by TickRegionBanner. Discoveries queue on the announcement
	// banner instead, and everything else goes straight to the event log.
	readonly List<Announcement> _announcementQueue = new();
	// A region banner just appeared — the moment the score plays the region's
	// cue. Fires again if a banner pulled for UI is replayed.
	public Action<RegionData> onRegionBannerShown;
	Announcement _announcementInFlight;
	// A region banner waits until no other UI (loading, story card, screens,
	// conversations, pause, console, bird's-eye) has been up for this long, so
	// one never lands the instant a load or a screen clears.
	[Export(PropertyHint.Range, "0,10,0.1")] float _regionBannerSettleSeconds = 1.5f;
	// Seconds since some other UI was last up; reset to 0 while one is.
	float _regionBannerClearSeconds;
	// Discoveries made while a speech bubble is up (or while a readable is
	// composing its text) wait here until it is dismissed, so the banner never
	// lands on top of the text that taught them.
	readonly Queue<Announcement> _heldDiscoveries = new();
	bool _composingReadable;
	// The controlled member remarking on hunger, thirst and fatigue
	// (PlayerData.needRemarks): when a need rises past a remark's threshold the
	// line types out in a bubble over their head and dismisses itself. Remarks
	// wait while the party is in combat or other UI is up, and one whose need
	// has since been eased below its threshold is dropped. Levels are seeded
	// silently on bind, so a spawn, load or party switch never remarks on a
	// need that was already past its threshold.
	const int NeedCount = 3;
	// Seconds combat and other UI must have been clear before a remark starts.
	[Export(PropertyHint.Range, "0,10,0.1")] float _needRemarkSettleSeconds = 1.5f;
	// The member's remarks per need, ascending by atStages.
	readonly List<NeedRemarkData>[] _remarksByNeed = { new(), new(), new() };
	// Per need, how many of its remarks the value is currently past.
	readonly int[] _remarkLevels = new int[NeedCount];
	// At most one per need — the most severe crossed — oldest first.
	readonly List<NeedRemarkData> _pendingRemarks = new();
	NeedRemarkData _showingRemark;
	SpeechBubble _remarkBubble;
	float _remarkClearSeconds;
	// Persistent strip above the health bar — one StatusEffectHud entry per
	// distinct StatusEffectData with a stack-count badge and the per-instance
	// progress bar from the closest-to-expiry instance. Mirrors the original
	// pre-notification behavior.
	readonly Dictionary<StatusEffectData, StatusEffectHud> _statusEffectHuds = new();
	readonly Dictionary<StatusEffectData, int> _statusEffectCounts = new();
	// Smallest remaining-lifetime fraction [0,1] across the live instances of each
	// data — the instance closest to expiring, used to drive the strip's timer bar.
	readonly Dictionary<StatusEffectData, float> _statusEffectMinProgress = new();
	// Per-effect buildup meters in [0, 1+]. Refilled each tick from the
	// player's controller via FillStatusEffectBuildups. Entries here drive
	// (a) the buildup progress bar on each strip widget and (b) the
	// strip-entry visibility when an effect has buildup but no active stack
	// yet (e.g. partial poison from a gas cloud before the first stack lands).
	readonly Dictionary<StatusEffectData, float> _statusEffectBuildups = new();
	readonly List<StatusEffectData> _statusEffectsToRemove = new();
	// Transient over-the-player notification queue. Each newly-added effect data
	// pops a single icon that fades+shrinks in over 0.2s (3x → 1x), holds for
	// 1s, then fades out. Subsequent additions wait until the active icon
	// finishes so notifications don't overlap. `_seenStatusEffects` is the
	// per-tick diff baseline — anything in the player's current list that
	// wasn't there last tick is treated as new and enqueued.
	readonly HashSet<StatusEffectData> _seenStatusEffects = new();
	readonly HashSet<StatusEffectData> _statusEffectsThisTick = new();
	readonly Queue<StatusEffectData> _statusEffectQueue = new();
	StatusEffectIcon _activeStatusEffectIcon;
	// Marker icon overlay, lazily created as a child of _minimapTexture so it
	// shares the map's rect.
	MapMarkerOverlay _markerOverlay;
	// Lerped minimap view radius (meters) — the adaptive zoom. Follows the
	// player's current charting distance (Minimap.ComputeVisibleRevealRadiusMeters:
	// time-of-day light + night vision + vision stats). Damps toward the target so
	// day/night, gear, and mode changes glide instead of snapping.
	float _minimapViewRadius;
	float _minimapTargetRadius;
	const float MinimapViewRadiusLerpRate = 10f;
	// Close enough to the target to stop gliding, metres.
	const float MinimapViewRadiusSnap = 0.05f;
	// Below this sine of the camera's pitch the foreshortening stops growing; a
	// near-level camera would otherwise stretch the map without bound.
	const float MinimapMinPitchSine = 0.25f;
	// The player's travel in world XZ, in screen pixels across at the zoom of the
	// moment, accumulated so turning or zooming never slides what is drawn on the
	// ground (the parchment, the tears' lumps).
	Vector2 _groundScroll;
	Vector2 _groundLastCenter;
	bool _groundHasLastCenter;
	// Last-pushed texture references per state slot, so we only call
	// SetShaderParameter when a binding actually changes (mode toggle, slice
	// crossing, or new chunk loaded into the active layer). Per-state scalar
	// uniforms still push every frame — they're cheap and can drift.
	readonly MinimapMaterialBinding _minimapBinding = new();

	// Weather widget — clock-face container holds a day icon and a night
	// icon that crossfade across sunrise/sunset, with the container itself
	// rotating once per game-day so the icons sweep around like a celestial
	// dial. The 3×5 texture grid keys on temperature class (cold/normal/hot
	// against the player's authored thresholds) and weather class
	// (clear/cloudy/overcast/rainy/thunder). The weather-class axis is a
	// priority chain — thunder beats rainy beats cloud cover — so a
	// forecast with light rain AND an electric storm reads as thunder, not
	// rain.
	Texture2D[,] _weatherDayTextures;
	Texture2D[,] _weatherNightTextures;
	Texture2D _boundWeatherDayTexture;
	Texture2D _boundWeatherNightTexture;
	// Temporally smoothed cave-fade; eased toward the sampled target each
	// frame at asymmetric rates so the icon doesn't pop. Seeded to 1 (open).
	float _weatherCaveFade = 1f;
	// Working WeatherData / ZoneData reused each frame for the day/night
	// plateau forecast. Allocated lazily on first valid frame so HUD
	// construction order stays cheap.
	WeatherData _forecastEnvelope;
	WeatherData _forecastDayPeak;
	WeatherData _forecastNightTrough;
	ZoneData _forecastZone;
	// Cloud cover thresholds for the icon's three-stop cloud classification.
	// Authored deserts run near 0, overcast biomes push past 0.7 — splitting
	// the [0, 1] range into rough thirds reads as "few clouds / scattered /
	// blanketed" without flickering between classes on a quiet day.
	const float CloudCloudyThreshold = 0.33f;
	const float CloudOvercastThreshold = 0.66f;
	// Rain / lightning promotion thresholds. Both intentionally low —
	// they're "is the player perceiving rain / thunder right now" gates,
	// not "is this a heavy storm." simRain values around 0.1 already
	// produce audible drizzle (rain_light fades in from RainIntensity
	// 0.03 ≈ simRain 0.06) and faintly-visible particles, so the icon
	// should flip at the same point the player can hear / see it
	// rather than only when the storm is in full swing.
	const float RainyThreshold = 0.05f;
	const float ThunderThreshold = 0.05f;
	// Weather-class enum encoded as int index into the icon grid's
	// second axis. Kept as named consts rather than an enum to avoid
	// a cast at every Texture2D[,] lookup.
	const int WeatherClassClear = 0;
	const int WeatherClassCloudy = 1;
	const int WeatherClassOvercast = 2;
	const int WeatherClassRainy = 3;
	const int WeatherClassThunder = 4;
	const int WeatherClassCount = 5;
	// Cave fade: sunlight BFS at the player's voxel, smoothstepped to drive
	// the icons to zero alpha when the player descends below the sun's reach.
	// 0.25 of MAX_LIGHT is a soft threshold — a few voxels under an overhang
	// still shows weather; a proper cave drops it cleanly.
	const float CaveFadeSunlightFloor = 0.0f;
	const float CaveFadeSunlightFull = 0.25f;
	public override void _Ready()
	{
		Current = this;
		if (_minimapTexture != null && _minimapViewport != null)
		{
			_minimapTexture.Texture = _minimapViewport.GetTexture();
		}
		gameClient.onPlayerSpawned += OnPlayerSpawned;
		gameClient.onAnnouncement += OnAnnouncement;
		if (_dialoguePanel != null)
		{
			_dialoguePanel.gameClient = gameClient;
			_dialoguePanel.VisibilityChanged += OnConversationVisibilityChanged;
		}
		if (_bookPage != null)
		{
			_bookPage.gameClient = gameClient;
			_bookPage.VisibilityChanged += OnConversationVisibilityChanged;
		}
		if (_namePrompt != null)
		{
			_namePrompt.gameClient = gameClient;
		}
		_weaponLeftHint?.SetHint("AttackContextSensitive", "AttackMelee", string.Empty, string.Empty);
		_weaponRightHint?.SetHint("AttackContextSensitive", "AttackRanged", "Aim", string.Empty);
		_shieldHint?.SetHint("Sneak", string.Empty);
		_dashHint?.SetHint("Dash", string.Empty);
		_hotbarCycleLeftHint?.SetHint("ConsumableCycleLeft", string.Empty);
		_hotbarCycleRightHint?.SetHint("ConsumableCycleRight", string.Empty);
		_hotbarSlotsFlat = new WeaponHud[_hotbarSlots.Count];
		_hotbarSlots.CopyTo(_hotbarSlotsFlat, 0);
		_hotbarUseHintsFlat = new ButtonHint[_hotbarUseHints.Count];
		_hotbarUseHints.CopyTo(_hotbarUseHintsFlat, 0);
		InputDevice.OnChanged += OnInputDeviceChanged;
		_buttonHintTurnLeft.SetHint("CameraLeft", string.Empty);
		_buttonHintTurnRight.SetHint("CameraRight", string.Empty);
		_buttonHintIndoors.SetHint("CameraDown", string.Empty);
		_buttonHintMap.SetHint("Map", string.Empty);
		LoadWeatherTextures();
	}

	// 30 weather-icon textures keyed by phase × temp × weather class.
	// Loaded once here so per-frame icon swaps are dictionary-free index
	// lookups.
	void LoadWeatherTextures()
	{
		_weatherDayTextures = new Texture2D[3, WeatherClassCount];
		_weatherNightTextures = new Texture2D[3, WeatherClassCount];
		string[] tempLabels = { "cold", "normal", "hot" };
		string[] classLabels = { "clear", "cloudy", "overcast", "rainy", "thunder" };
		for (int t = 0; t < 3; t++)
		{
			for (int c = 0; c < WeatherClassCount; c++)
			{
				_weatherDayTextures[t, c] = GD.Load<Texture2D>(
					$"res://assets/textures/weather/day_{tempLabels[t]}_{classLabels[c]}.png");
				_weatherNightTextures[t, c] = GD.Load<Texture2D>(
					$"res://assets/textures/weather/night_{tempLabels[t]}_{classLabels[c]}.png");
			}
		}
	}

	// Types an inscription out in a speech bubble over `source`. `render`
	// returns the BBCode (LanguageText.RenderBbcode) and may teach first — a
	// stone teaching its own tongue must render legibly — so anything it
	// teaches is announced only once the text is dismissed.
	public void ShowReadable(Func<string> render, IInteractive source)
	{
		_composingReadable = true;
		string bbcode;
		try
		{
			bbcode = render();
		}
		finally
		{
			_composingReadable = false;
		}
		_dialoguePanel?.ShowReadable(bbcode, source);
		if (!IsTextPanelOpen)
		{
			ReleaseHeldDiscoveries();
		}
	}

	// Opens `raw` (in `language`) on the book page, headed by `title` (same
	// language; empty = none). `teach` grants what the read
	// teaches; when that includes a lesson of `taught`, the page shows the meter
	// rising from the amount held before to the amount after and the prose
	// translating with it — so that language's discovery banner is dropped, the
	// page is that banner. Anything else taught is announced once it closes.
	public void ShowPage(Action teach, string title, string raw, LanguageData language, LanguageData taught, Player player)
	{
		if (taught != null && player == null)
		{
			taught = null;
		}
		float from = taught == null ? 0f : player.ComputeLanguageLearned(taught);
		_composingReadable = true;
		try
		{
			teach?.Invoke();
		}
		finally
		{
			_composingReadable = false;
		}
		float to = taught == null ? 0f : player.ComputeLanguageLearned(taught);
		DropHeldDiscovery(EAnnouncementType.LanguageLearned, taught);
		_bookPage?.Open(title, raw, language, taught, player, from, to);
		if (!IsTextPanelOpen)
		{
			ReleaseHeldDiscoveries();
		}
	}

	void DropHeldDiscovery(EAnnouncementType type, Resource subject)
	{
		if (subject == null || _heldDiscoveries.Count == 0)
		{
			return;
		}
		int count = _heldDiscoveries.Count;
		for (int i = 0; i < count; i++)
		{
			Announcement a = _heldDiscoveries.Dequeue();
			if (a.type != type || a.subject != subject)
			{
				_heldDiscoveries.Enqueue(a);
			}
		}
	}

	void ReleaseHeldDiscoveries()
	{
		while (_heldDiscoveries.Count > 0)
		{
			_announcementBanner?.Enqueue(_heldDiscoveries.Dequeue());
		}
	}

	// Opens the name box on `initial`; `onConfirm` gets the trimmed, non-blank name.
	public void ShowNamePrompt(string initial, Action<string> onConfirm)
	{
		if (_namePrompt == null)
		{
			GD.PushError("Hud: no NamePrompt wired; keeping the current name");
			onConfirm?.Invoke(initial);
			return;
		}
		_namePrompt.Open(initial, onConfirm);
	}

	// A conversation, an inscription's bubble or a book page owns the screen.
	public bool IsTextPanelOpen => (_dialoguePanel != null && _dialoguePanel.IsOpen)
		|| (_bookPage != null && _bookPage.IsOpen);

	// The conversation panel. For checks (ConversationCheck).
	public ConversationController Conversations => _dialoguePanel;

	public void ShowConversation(ConversationData conversation, ConversationContext ctx, System.Action onClose = null)
	{
		_dialoguePanel?.Show(conversation, ctx, onClose);
	}

	public void CloseConversation()
	{
		_dialoguePanel?.Close();
	}

	// VisibilityChanged covers every way a conversation or page opens or
	// closes, including an action (open_shop) closing it from inside the
	// controller.
	void OnConversationVisibilityChanged()
	{
		RefreshGameplayWidgets();
		if (!IsTextPanelOpen)
		{
			ReleaseHeldDiscoveries();
		}
	}

	// A world script's hold on the gameplay widgets (WorldScriptApi.HideHud),
	// on top of the text panel's. Speech bubbles and the dialogue panel stay up.
	bool _scriptHidden;

	public void SetScriptHidden(bool hidden)
	{
		_scriptHidden = hidden;
		RefreshGameplayWidgets();
	}

	void RefreshGameplayWidgets()
	{
		bool hidden = IsTextPanelOpen || _scriptHidden;
		if (_gameplayWidgets != null)
		{
			_gameplayWidgets.Visible = !hidden;
		}
		if (hidden && _statusEffectNotificationAnchor != null)
		{
			_statusEffectNotificationAnchor.Visible = false;
		}
		RefreshLootInfo();
	}

	// Null hides the panel.
	public void ShowLootInfo(ItemState item)
	{
		_lootInfoItem = item;
		RefreshLootInfo();
	}

	void RefreshLootInfo()
	{
		if (_lootInfoPanel == null)
		{
			return;
		}
		bool hidden = IsTextPanelOpen || _scriptHidden;
		// SetItem shows the panel for any item and hides it for null.
		_lootInfoPanel.SetItem(hidden ? null : _lootInfoItem, count: _lootInfoItem?.stackCount ?? 0);
	}

	public override void _ExitTree()
	{
		if (Current == this) { Current = null; }
		InputDevice.OnChanged -= OnInputDeviceChanged;
		if (_dialoguePanel != null)
		{
			_dialoguePanel.VisibilityChanged -= OnConversationVisibilityChanged;
		}
		if (_bookPage != null)
		{
			_bookPage.VisibilityChanged -= OnConversationVisibilityChanged;
		}
		if (gameClient != null)
		{
			gameClient.onPlayerSpawned -= OnPlayerSpawned;
			gameClient.onAnnouncement -= OnAnnouncement;
		}
		if (_inventory != null)
		{
			_inventory.onChanged -= RefreshHotbar;
		}
		UnbindQuests();
	}

	// Per-frame decay of the lightning flash overlay's alpha. Runs
	// unconditionally (no player-alive gate) so the overlay still
	// fades out cleanly across a death / respawn boundary.
	void UpdateLightningFlash(float delta)
	{
		if (_lightningFlashOverlay == null) { return; }
		if (_lightningFlashAlpha > 0f && _lightningFlashFadeRate > 0f)
		{
			_lightningFlashAlpha -= _lightningFlashFadeRate * delta;
			if (_lightningFlashAlpha <= 0f)
			{
				_lightningFlashAlpha = 0f;
				_lightningFlashFadeRate = 0f;
			}
		}
		Color c = _lightningFlashOverlay.Color;
		if (Mathf.Abs(c.A - _lightningFlashAlpha) > 0.001f)
		{
			c.A = _lightningFlashAlpha;
			_lightningFlashOverlay.Color = c;
		}
	}

	// White full-screen flash for a lightning strike near the player.
	// `intensity` (0..1) is the peak overlay alpha (LightningStrike
	// computes this from the player's distance to the strike point).
	// `fadeSeconds` is how long the overlay takes to decay back to
	// transparent — short, so the flash reads as a stroke not a wash.
	// Multiple overlapping strikes take the MAX peak (a brighter
	// strike during a fading dim one shouldn't dim back down).
	public void TriggerLightningFlash(float intensity, float fadeSeconds)
	{
		if (intensity <= 0f) { return; }
		if (intensity > 1f) { intensity = 1f; }
		if (intensity > _lightningFlashAlpha) { _lightningFlashAlpha = intensity; }
		// Fade rate computed per strike from THIS strike's intensity
		// and fadeSeconds, not from the current alpha — keeps the
		// per-strike decay shape consistent regardless of overlap.
		if (fadeSeconds > 0f)
		{
			float rate = intensity / fadeSeconds;
			if (rate > _lightningFlashFadeRate) { _lightningFlashFadeRate = rate; }
		}
	}

	void OnAnnouncement(Announcement a)
	{
		if (a == null) { return; }
		// Region keeps its dedicated full-width banner, serialized through the
		// queue so chained crossings each get their full window. Something newly
		// learned queues on the announcement banner; everything else is a fading
		// line in the event log.
		if (a.type == EAnnouncementType.Region)
		{
			_announcementQueue.Add(a);
			return;
		}
		if (_announcementBanner != null && IsDiscovery(a.type))
		{
			if (_composingReadable || IsTextPanelOpen)
			{
				_heldDiscoveries.Enqueue(a);
				return;
			}
			_announcementBanner.Enqueue(a);
			return;
		}
		_eventLog?.Push(FormatEventLine(a));
	}

	static bool IsDiscovery(EAnnouncementType type)
	{
		return type == EAnnouncementType.Recipe
			|| type == EAnnouncementType.LanguageLearned
			|| type == EAnnouncementType.ItemIdentified
			|| type == EAnnouncementType.RuneLearned
			|| type == EAnnouncementType.TraitGained;
	}

	// Compose a one-line event-log entry from an announcement's title/subtitle.
	// Title is bolded; a notice with no subtitle is just its title text.
	static string FormatEventLine(Announcement a)
	{
		string title = a.title ?? string.Empty;
		string subtitle = a.subtitle ?? string.Empty;
		if (string.IsNullOrEmpty(title))
		{
			return subtitle;
		}
		if (string.IsNullOrEmpty(subtitle))
		{
			return $"[b]{title}[/b]";
		}
		return $"[b]{title}[/b] {subtitle}";
	}

	bool IsOtherUiUp()
	{
		return gameClient == null
			|| gameClient.InputSuppressed
			|| gameClient.paused
			|| IsTextPanelOpen
			|| ConsoleUI.IsOpen
			|| (_player != null && _player.IsBirdsEye);
	}

	// The world script's gate (WorldScriptData.regionBannersAfterVariable). Held
	// counts as UI up, so the settle delay runs from the moment it opens.
	bool AreRegionBannersHeld()
	{
		WorldState ws = gameClient?.Sim?.WorldState;
		StringName gate = ws?.ScriptData?.regionBannersAfterVariable;
		if (gate is null || gate.IsEmpty)
		{
			return false;
		}
		return !(ws.SimState?.ScriptVars?.GetBool(gate) ?? false);
	}

	// Wall clock: the settle delay is presentational.
	void TickRegionBanner(float delta)
	{
		if (IsOtherUiUp() || AreRegionBannersHeld())
		{
			_regionBannerClearSeconds = 0f;
			if (_announcementInFlight != null)
			{
				// Pulled, not dropped: it replays once the UI has cleared.
				_announcementQueue.Insert(0, _announcementInFlight);
				_announcementInFlight = null;
				_regionBanner?.Cancel();
			}
			return;
		}
		_regionBannerClearSeconds += delta;
		if (_announcementInFlight != null || _announcementQueue.Count == 0
			|| _regionBannerClearSeconds < _regionBannerSettleSeconds)
		{
			return;
		}
		Announcement next = _announcementQueue[0];
		_announcementQueue.RemoveAt(0);
		if (_regionBanner == null)
		{
			return;
		}
		_announcementInFlight = next;
		_regionBanner.Show(next.region, OnRegionBannerDone);
		onRegionBannerShown?.Invoke(next.region);
	}

	void OnRegionBannerDone()
	{
		_announcementInFlight = null;
	}

	void BindNeedRemarks(Player player)
	{
		StopRemark();
		_pendingRemarks.Clear();
		foreach (List<NeedRemarkData> list in _remarksByNeed)
		{
			list.Clear();
		}
		Godot.Collections.Array<NeedRemarkData> remarks = player?.data?.needRemarks;
		if (remarks != null)
		{
			foreach (NeedRemarkData remark in remarks)
			{
				if (remark != null && (int)remark.need >= 0 && (int)remark.need < NeedCount)
				{
					_remarksByNeed[(int)remark.need].Add(remark);
				}
			}
		}
		for (int i = 0; i < NeedCount; i++)
		{
			_remarksByNeed[i].Sort((a, b) => a.atStages.CompareTo(b.atStages));
			_remarkLevels[i] = player != null ? RemarkLevelOf(player, (ENeed)i) : 0;
		}
	}

	// Wall clock: the bubble is presentational. Other UI pulls a showing remark
	// back into the queue; combat only holds new ones back.
	void TickNeedRemarks(float delta)
	{
		if (!IsInstanceValid(_player))
		{
			return;
		}
		UpdateRemarkLevels();

		if (IsOtherUiUp() || _player.IsDead)
		{
			_remarkClearSeconds = 0f;
			if (_showingRemark != null)
			{
				_pendingRemarks.Insert(0, _showingRemark);
				StopRemark();
			}
			return;
		}
		if (_showingRemark != null)
		{
			if (!SpeechBubble.IsShowing(_remarkBubble))
			{
				_showingRemark = null;
				_remarkBubble = null;
			}
			return;
		}
		if (gameClient.InCombat)
		{
			_remarkClearSeconds = 0f;
			return;
		}
		_remarkClearSeconds += delta;
		if (_pendingRemarks.Count > 0 && _remarkClearSeconds >= _needRemarkSettleSeconds)
		{
			NeedRemarkData next = _pendingRemarks[0];
			_pendingRemarks.RemoveAt(0);
			ShowRemark(next);
		}
	}

	void UpdateRemarkLevels()
	{
		for (int i = 0; i < NeedCount; i++)
		{
			ENeed need = (ENeed)i;
			int level = RemarkLevelOf(_player, need);
			if (level == _remarkLevels[i])
			{
				continue;
			}
			if (level > _remarkLevels[i])
			{
				_pendingRemarks.RemoveAll(r => r.need == need);
				_pendingRemarks.Add(_remarksByNeed[i][level - 1]);
			}
			else
			{
				float stages = _player.GetNeedStages(need);
				_pendingRemarks.RemoveAll(r => r.need == need && r.atStages > stages);
			}
			_remarkLevels[i] = level;
		}
	}

	int RemarkLevelOf(Player player, ENeed need)
	{
		float stages = player.GetNeedStages(need);
		List<NeedRemarkData> list = _remarksByNeed[(int)need];
		int level = 0;
		while (level < list.Count && stages >= list[level].atStages)
		{
			level++;
		}
		return level;
	}

	void ShowRemark(NeedRemarkData remark)
	{
		if (_speechBubbles == null || remark.textLocKey is null || remark.textLocKey.IsEmpty)
		{
			return;
		}
		_remarkBubble = _speechBubbles.Spawn(_player, inscribed: false);
		if (_remarkBubble == null)
		{
			return;
		}
		_showingRemark = remark;
		_remarkBubble.BeginAutoDismiss(Loc.Get(remark.textLocKey));
	}

	// A world script's standing line over a mob (WorldScriptApi.Say): a branch
	// of its conversation typed out like any spoken line, but with no continue
	// prompt — each paragraph holds for SpeechBubble.holdSeconds once typed and
	// gives way to the next, and the last stays until replaced, hushed, or its
	// speaker leaves the world (the bubble closes itself when its anchor dies).
	// One per speaker.
	sealed class StandingLine
	{
		public SpeechBubble Bubble;
		public string Key;
		public List<StandingParagraph> Lines;
		public int Index;
		public float HoldLeft = -1f;
		public Fx Voice;
	}

	// `Vocalize`: the speaker's talk clip plays as this paragraph starts typing
	// (a `vocalize` in its `on start` cell).
	public readonly record struct StandingParagraph(string Bbcode, bool Vocalize);

	readonly Dictionary<Mob, StandingLine> _standingLines = new();
	readonly List<Mob> _standingScratch = new();

	public void ShowStandingLine(Mob speaker, string key, List<StandingParagraph> lines, string speakerName)
	{
		if (_speechBubbles == null || speaker == null || lines == null || lines.Count == 0)
		{
			return;
		}
		// Already saying this one: leave it be rather than retype it.
		if (key != null && _standingLines.TryGetValue(speaker, out StandingLine current)
			&& current.Key == key && SpeechBubble.IsShowing(current.Bubble))
		{
			return;
		}
		HideStandingLine(speaker);
		SpeechBubble bubble = _speechBubbles.Spawn(speaker, inscribed: false);
		if (bubble == null)
		{
			return;
		}
		bubble.AwaitingContinue = false;
		bubble.SetSpeakerName(speakerName);
		var line = new StandingLine { Bubble = bubble, Key = key, Lines = lines };
		_standingLines[speaker] = line;
		BeginStandingParagraph(speaker, line);
	}

	// Types the current paragraph, cutting off a talk clip still playing.
	static void BeginStandingParagraph(Mob speaker, StandingLine line)
	{
		StandingParagraph paragraph = line.Lines[line.Index];
		line.Bubble.Begin(paragraph.Bbcode);
		if (!paragraph.Vocalize)
		{
			return;
		}
		if (line.Voice != null && IsInstanceValid(line.Voice))
		{
			line.Voice.Stop();
		}
		line.Voice = speaker.Vocalize();
	}

	// `key` non-null: only if the speaker is still saying that branch.
	public void HideStandingLine(Mob speaker, string key = null)
	{
		if (speaker == null || !_standingLines.TryGetValue(speaker, out StandingLine line)
			|| (key != null && line.Key != key))
		{
			return;
		}
		_standingLines.Remove(speaker);
		if (SpeechBubble.IsShowing(line.Bubble))
		{
			line.Bubble.Close();
		}
	}

	void TickStandingLines(float delta)
	{
		if (_standingLines.Count == 0)
		{
			return;
		}
		_standingScratch.Clear();
		foreach ((Mob speaker, StandingLine line) in _standingLines)
		{
			if (!SpeechBubble.IsShowing(line.Bubble))
			{
				_standingScratch.Add(speaker);
				continue;
			}
			if (line.Index >= line.Lines.Count - 1 || !line.Bubble.IsFullyRevealed)
			{
				continue;
			}
			if (line.HoldLeft < 0f)
			{
				line.HoldLeft = line.Bubble.holdSeconds;
			}
			line.HoldLeft -= delta;
			if (line.HoldLeft <= 0f)
			{
				line.Index++;
				line.HoldLeft = -1f;
				BeginStandingParagraph(speaker, line);
			}
		}
		foreach (Mob gone in _standingScratch)
		{
			_standingLines.Remove(gone);
		}
	}

	void StopRemark()
	{
		_showingRemark = null;
		if (SpeechBubble.IsShowing(_remarkBubble))
		{
			_remarkBubble.Close();
		}
		_remarkBubble = null;
	}

	// Rebind the HUD to a different party member when control switches (camp
	// Select-Character). Drops the old member's inventory subscriptions first so
	// they don't leak, then binds the new member exactly as a fresh spawn would.
	public void RebindPlayer(Player player)
	{
		if (_inventory != null)
		{
			_inventory.onChanged -= RefreshHotbar;
		}
		OnPlayerSpawned(player);
	}

	void OnPlayerSpawned(Player player)
	{
		_player = player;
		_vitals?.Bind(player);
		BindNeedRemarks(player);
		_inventory = player.Inventory;
		_inventory.onChanged += RefreshHotbar;
		RefreshHotbar();
		// Seed the diff baseline so persistent effects already on the player
		// at spawn (saved game restore, scripted intro state) don't all fire
		// notifications on the first tick after spawn.
		_seenStatusEffects.Clear();
		IReadOnlyList<StatusEffectState> effects = _player.StatusEffects;
		for (int i = 0; i < effects.Count; i++)
		{
			StatusEffectData data = effects[i]?.data;
			if (data != null && data.icon != null)
			{
				_seenStatusEffects.Add(data);
			}
		}

		BindQuests();
	}

	// (Re)bind to the world's quest log and rebuild widgets. Called on spawn and
	// on every party-switch rebind — the log is world-scope (same instance across
	// members), so we rebuild from its current contents and re-subscribe. Handles
	// quests seeded before this bind (rebuilt from Quests) as well as later
	// add/remove.
	void BindQuests()
	{
		UnbindQuests();
		_questLog = gameClient?.Sim?.WorldState?.SimState?.QuestLog;
		if (_questLog == null)
		{
			return;
		}
		foreach (QuestState quest in _questLog.Quests)
		{
			AddQuestWidget(quest);
		}
		_questLog.onQuestAdded += AddQuestWidget;
		_questLog.onQuestRemoved += RemoveQuestWidget;
	}

	void UnbindQuests()
	{
		if (_questLog != null)
		{
			_questLog.onQuestAdded -= AddQuestWidget;
			_questLog.onQuestRemoved -= RemoveQuestWidget;
			_questLog = null;
		}
		foreach (QuestItem item in _questWidgets.Values)
		{
			item.QueueFree();
		}
		_questWidgets.Clear();
	}

	void AddQuestWidget(QuestState quest)
	{
		if (quest == null || _questContainer == null || _questItemScene == null
			|| _questWidgets.ContainsKey(quest))
		{
			return;
		}
		QuestItem item = _questItemScene.Instantiate<QuestItem>();
		_questContainer.AddChild(item);
		item.Bind(quest);
		_questWidgets[quest] = item;
	}

	void RemoveQuestWidget(QuestState quest)
	{
		if (quest != null && _questWidgets.TryGetValue(quest, out QuestItem item))
		{
			item.QueueFree();
			_questWidgets.Remove(quest);
		}
	}

	static void SetVisible(CanvasItem item, bool visible)
	{
		if (item != null)
		{
			item.Visible = visible;
		}
	}

	// Repaint the hotbar widgets and the weapon slots. Runs on every inventory change (which includes a selection
	// move), not per frame.
	void RefreshHotbar()
	{
		RefreshWeaponSlot(_weaponLeftSlot, _weaponLeftHint, EInventorySlot.WeaponLeft);
		RefreshWeaponSlot(_weaponRightSlot, _weaponRightHint, EInventorySlot.WeaponRight);
		RefreshShieldSlot();
		RefreshArmorSlot();
		int hotbarSize = _inventory?.HotbarSize ?? 0;
		int selected = _inventory?.SelectedHotbarIndex ?? -1;
		bool keyboard = InputDevice.Current == InputDevice.EDevice.KeyboardMouse;
		_hotbarSelectedWidget = -1;
		int filledCount = 0;
		for (int i = 0; i < _hotbarSlotsFlat.Length; i++)
		{
			bool shown = i < hotbarSize;
			ItemState item = shown ? _inventory.HotbarItemAt(i) : null;
			bool filled = item != null;
			bool isSelected = filled && i == selected;
			if (filled)
			{
				filledCount++;
			}
			if (isSelected)
			{
				_hotbarSelectedWidget = i;
			}
			if (i < _hotbarUseHintsFlat.Length)
			{
				RefreshHotbarHint(_hotbarUseHintsFlat[i], i, filled, isSelected, keyboard);
			}
			WeaponHud widget = _hotbarSlotsFlat[i];
			if (widget == null)
			{
				continue;
			}
			widget.Visible = shown;
			widget.SetItem(item);
			widget.SetHotbarState(isSelected, _inventory.IsLit(item));
		}
		if (hotbarSize > _hotbarSlotsFlat.Length)
		{
			GD.PushError($"Hud: {hotbarSize} hotbar slots but only {_hotbarSlotsFlat.Length} hotbar widgets wired — the rest are not shown.");
		}
		SetVisible(_hotbarCycleLeftHint, filledCount > 1 && !keyboard);
		SetVisible(_hotbarCycleRightHint, filledCount > 1 && !keyboard);
	}

	static void RefreshHotbarHint(ButtonHint hint, int entry, bool filled, bool isSelected, bool keyboard)
	{
		if (hint == null)
		{
			return;
		}
		hint.Visible = isSelected || (filled && keyboard);
		hint.SetProgress(0f);
		if (hint.Visible)
		{
			hint.SetHint(isSelected ? "UseItem" : Player.HotbarSelectAction(entry), string.Empty);
		}
	}

	// A slot with nothing to swing — the right hand empty — shows empty, and only
	// its hint hides. The hotbar's selected / active overlays never apply to a
	// weapon slot. A broken weapon still shows, broken, though bare hands swing in
	// its place.
	void RefreshWeaponSlot(WeaponHud widget, ButtonHint hint, EInventorySlot slot)
	{
		WeaponState weapon = _inventory?.GetWeapon(slot) ?? _player?.GetMeleeWeaponOrUnarmed(slot);
		SetVisible(hint, weapon != null);
		widget?.SetItem(weapon, _inventory);
		widget?.SetHotbarState(selected: false, active: false);
	}

	void RefreshShieldSlot()
	{
		ShieldState shield = _player?.GetShieldOrUnarmed();
		SetVisible(_shieldHint, shield != null);
		_shieldSlot?.SetItem(shield);
		_shieldSlot?.SetHotbarState(selected: false, active: false);
	}

	// The worn body armor, sitting over the dash hint. With no armor on, the slot
	// stays up and draws its empty icon (the dash), since dashing needs no gear.
	void RefreshArmorSlot()
	{
		ArmorState armor = _inventory?.GetEquipped(EInventorySlot.Armor) as ArmorState;
		_armorSlot?.SetItem(armor);
		_armorSlot?.SetHotbarState(selected: false, active: false);
	}

	void OnInputDeviceChanged(InputDevice.EDevice device)
	{
		RefreshHotbar();
	}

	public override void _Process(double delta)
	{
		using var _prof = Profiler.Sample("Hud.Process");

		UpdateLightningFlash((float)delta);
		TickRegionBanner((float)delta);

		if (_player == null)
		{
			return;
		}

		TickNeedRemarks((float)delta);
		TickStandingLines((float)delta);

		ulong now = gameClient.Sim?.GameTimeMs ?? 0;
		TickWeaponSlot(_weaponLeftSlot, _weaponLeftHint, EInventorySlot.WeaponLeft, now);
		TickWeaponSlot(_weaponRightSlot, _weaponRightHint, EInventorySlot.WeaponRight, now);
		float durabilityWarning = _player.Sim.SimData.durabilityWarningFraction;
		// Ticked for their durability overlays; shields and armor have no cooldown or charge.
		_shieldSlot?.Tick(now, false, durabilityWarning);
		_armorSlot?.Tick(now, false, durabilityWarning);
		int hotbarSize = _inventory?.HotbarSize ?? 0;
		for (int i = 0; i < _hotbarSlotsFlat.Length && i < hotbarSize; i++)
		{
			_hotbarSlotsFlat[i]?.Tick(now, IsCharging(_inventory.HotbarItemAt(i)), durabilityWarning);
		}

		UpdateStatusEffects(now);

		if (_hotbarSelectedWidget >= 0 && _hotbarSelectedWidget < _hotbarUseHintsFlat.Length)
		{
			_hotbarUseHintsFlat[_hotbarSelectedWidget]?.SetProgress(GetChargeProgress(_inventory?.SelectedHotbarItem, now));
		}

		UpdateMinimap();
		UpdateWeatherWidget(delta);

		// Keep quest rows current (live counters / countdowns). The sim owns
		// add/remove; here we just re-render each active quest's display.
		foreach (KeyValuePair<QuestState, QuestItem> kv in _questWidgets)
		{
			kv.Value.Refresh(kv.Key.GetDisplay(now));
		}
	}

	// Drive the clock-face weather widget: container rotation, the day/night icon
	// crossfades at sunset and dawn, icon selection from the pre-rolled weather
	// slots, and an alpha-fade when the player is buried far enough underground
	// that no sunlight reaches their voxel.
	//
	// Rotation: 135° at sunrise (tod 0) → -135° at midnight (tod 0.75) → back to
	//   135° at the next sunrise — one full turn, 15°/hour.
	//
	// The icons crossfade over the same windows the weather itself does
	// (WeatherSimulation.ResolveSlots): day → night across sunset, night → day
	// across dawn. The dawn window straddles the wrap, so near it each icon shows
	// the slot it is fading toward or away from — tomorrow's DAY before the wrap,
	// last night's NIGHT after it.
	void UpdateWeatherWidget(double delta)
	{
		if (_weatherContainer == null || _weatherDay == null || _weatherNight == null)
		{
			return;
		}
		WorldState ws = gameClient?.Sim?.WorldState;
		SimData simData = ws?.SimData;
		if (ws == null || simData == null)
		{
			return;
		}

		float tod = (float)ws.TimeOfDay01;
		float halfWidth = Mathf.Max(simData.varianceCrossfadeHalfWidth01, 1e-4f);
		float sunset = (float)WorldState.SunsetTimeOfDay01;

		// Celestial dial: the icons go round the parchment's ellipse with the sun,
		// one turn a day — the day icon at the right at sunrise and the top at noon,
		// the night icon opposite.
		float sunAngle = -Mathf.Tau * tod;
		Vector2 orbit = _weatherContainer.Size * 0.5f + Vector2.One * _weatherOrbitOutsetPixels;
		PlaceOnOrbit(_weatherDay, _weatherContainer.Size * 0.5f, orbit, sunAngle);
		PlaceOnOrbit(_weatherNight, _weatherContainer.Size * 0.5f, orbit, sunAngle + Mathf.Pi);
		// Crossfade progress through each window: 0 before it, 1 after. The dawn
		// window is measured from the nearest sunrise, so it runs continuously
		// across the wrap.
		bool morning = tod < sunset;
		float fromDawn = morning ? tod : tod - 1f;
		float dawnT = Mathf.Clamp((fromDawn + halfWidth) / (2f * halfWidth), 0f, 1f);
		float sunsetT = Mathf.Clamp((tod - (sunset - halfWidth)) / (2f * halfWidth), 0f, 1f);
		float dayAlpha = morning ? Mathf.Min(dawnT, 1f - sunsetT) : Mathf.Max(1f - sunsetT, dawnT);
		float nightAlpha = morning ? Mathf.Max(1f - dawnT, sunsetT) : Mathf.Min(sunsetT, 1f - dawnT);
		WeatherSlot daySlot = tod >= 1f - halfWidth ? ws.NextDaySlot : ws.DaySlot;
		WeatherSlot nightSlot = tod < halfWidth ? ws.PrevNightSlot : ws.NightSlot;

		Vector3 pos = _player?.GlobalPosition ?? Vector3.Zero;
		int sunBfs = ws.GetSunlightWorld(
			Mathf.FloorToInt(pos.X), Mathf.FloorToInt(pos.Y + _weatherSunSampleHeight), Mathf.FloorToInt(pos.Z));
		float sunMask = Mathf.Clamp((float)sunBfs / LightEngine.MAX_LIGHT, 0f, 1f);
		float caveFadeTarget = Mathf.SmoothStep(CaveFadeSunlightFloor, CaveFadeSunlightFull, sunMask);
		float fadeSeconds = caveFadeTarget < _weatherCaveFade
			? _weatherCaveFadeOutSeconds : _weatherCaveFadeInSeconds;
		float caveFadeStep = fadeSeconds > 0f ? (float)delta / fadeSeconds : 1f;
		_weatherCaveFade = Mathf.MoveToward(_weatherCaveFade, caveFadeTarget, caveFadeStep);

		_weatherDay.Modulate = new Color(1f, 1f, 1f, dayAlpha * _weatherCaveFade);
		_weatherNight.Modulate = new Color(1f, 1f, 1f, nightAlpha * _weatherCaveFade);

		// Plateau-based forecast. Day icon shows the day plateau's weather,
		// night icon shows the night plateau's. Computed by re-blending
		// the zone envelope at the player's current XZ (so zone crossings
		// update the icons) and running WeatherSimulation.ApplyAtDiurnal
		// at diurnal=1 (day peak) and diurnal=0 (night trough). The icon
		// is steady across the diurnal ramps — it only updates when the
		// player's zone blend shifts or the variance handover settles.
		if (_forecastEnvelope == null)
		{
			_forecastEnvelope = new WeatherData();
			_forecastDayPeak = new WeatherData();
			_forecastNightTrough = new WeatherData();
			_forecastZone = new ZoneData();
		}
		ZoneBlend.Sample(pos, ws, _forecastZone, _forecastEnvelope, out _, out float elevation);
		CopyWeather(_forecastEnvelope, _forecastDayPeak);
		CopyWeather(_forecastEnvelope, _forecastNightTrough);

		// Forecast source per icon: the day icon shows its DAY slot at the day
		// plateau, the night icon its NIGHT slot at the night trough (slots chosen
		// above). Every slot is rolled at dawn (WorldState.RollDailyWeather), so
		// the whole day — and tonight — is known up front. Slope 0: the icon shows
		// the steady-state plateau.
		WeatherSimulation.ApplyAtDiurnal(_forecastDayPeak, _forecastZone, elevation, simData,
			diurnal: 1f, daySlot.Weather, 0f, daySlot.Humidity, daySlot.Cloud, daySlot.Lightning);
		WeatherSimulation.ApplyAtDiurnal(_forecastNightTrough, _forecastZone, elevation, simData,
			diurnal: 0f, nightSlot.Weather, 0f, nightSlot.Humidity, nightSlot.Cloud, nightSlot.Lightning);

		PlayerData pd = _player?.data;
		int dayTemp = ClassifyTemp(_forecastDayPeak, pd, includeSun: true);
		int dayClass = ClassifyWeather(_forecastDayPeak);
		int nightTemp = ClassifyTemp(_forecastNightTrough, pd, includeSun: false);
		int nightClass = ClassifyWeather(_forecastNightTrough);

		Texture2D dayTex = _weatherDayTextures[dayTemp, dayClass];
		Texture2D nightTex = _weatherNightTextures[nightTemp, nightClass];
		if (dayTex != _boundWeatherDayTexture) { _weatherDay.Texture = dayTex; _boundWeatherDayTexture = dayTex; }
		if (nightTex != _boundWeatherNightTexture) { _weatherNight.Texture = nightTex; _boundWeatherNightTexture = nightTex; }
	}

	// Centres a control on an ellipse of semi-axes `orbit` around `center`, at
	// `angle` (radians, clockwise on screen from the right).
	static void PlaceOnOrbit(Control control, Vector2 center, Vector2 orbit, float angle)
	{
		Vector2 onOrbit = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * orbit;
		control.Position = center + onOrbit - control.Size * 0.5f;
	}

	// Classify forecast weather the same way Player.TickBodyTemperature
	// triggers cold/hot status, so the icon flips at the same moment the
	// status effect would. Wind chill shifts BOTH thresholds upward
	// (matching `coldThreshold = data.coldTemperature + windEffect`), and
	// the day icon adds the sun's radiant contribution under cloud
	// attenuation because the player's acclimated body temp at peak
	// includes that bake. Resistances aren't applied — the icon answers
	// "would an unprotected player feel cold/hot in this weather?", which
	// is what the player can plan around. Fog (a derived value) is left
	// out of the sky transmission term for simplicity.
	static int ClassifyTemp(WeatherData forecast, PlayerData pd, bool includeSun)
	{
		float coldT = pd?.coldTemperature ?? 50f;
		float hotT = pd?.hotTemperature ?? 90f;
		float windRed = pd?.windTemperatureReduction ?? 0.5f;
		float windEffect = forecast.windSpeed * windRed;
		float perceived = forecast.airTemperature;
		if (includeSun)
		{
			float skyTransmission = 1f - Mathf.Clamp(forecast.cloudCover, 0f, 1f);
			perceived += forecast.sunTemperature * skyTransmission;
		}
		if (perceived < coldT + windEffect) { return 0; }
		if (perceived >= hotT + windEffect) { return 2; }
		return 1;
	}

	// Picks one slot from {clear, cloudy, overcast, rainy, thunder} for
	// the icon's weather-class axis. Priority order: thunder beats rainy
	// beats cloud cover, so a forecast with light rain AND an electric
	// storm reads as the more dramatic of the two — players plan around
	// the worst hazard present, not the average. Cloud classification
	// stays as the fallback for non-precipitating weather.
	static int ClassifyWeather(WeatherData forecast)
	{
		if (forecast.lightningAmount >= ThunderThreshold) { return WeatherClassThunder; }
		if (forecast.rainAmount >= RainyThreshold) { return WeatherClassRainy; }
		if (forecast.cloudCover >= CloudOvercastThreshold) { return WeatherClassOvercast; }
		if (forecast.cloudCover >= CloudCloudyThreshold) { return WeatherClassCloudy; }
		return WeatherClassClear;
	}

	static void CopyWeather(WeatherData src, WeatherData dst)
	{
		dst.cloudCover = src.cloudCover;
		dst.windSpeed = src.windSpeed;
		dst.airTemperature = src.airTemperature;
		dst.sunTemperature = src.sunTemperature;
		dst.humidity = src.humidity;
		dst.rainAmount = src.rainAmount;
		dst.lightningAmount = src.lightningAmount;
		dst.dustAmount = src.dustAmount;
	}

	// Pushes the minimap's two-state crossfade snapshot into the shader
	// material each frame. State A is the previous mode/cut level (decaying);
	// state B is the live one. `state_transition` lerps 0 → 1 so the shader
	// can mix(render(A), render(B), t) for a smooth fade across mode toggles
	// and level crossings.
	void UpdateMinimap()
	{
		Minimap minimap = gameClient.Sim?.Minimap;
		if (minimap == null || _minimapTexture == null || _minimapViewport == null)
		{
			return;
		}
		if (_minimapSurface?.Material is not ShaderMaterial mat
			|| _minimapTexture.Material is not ShaderMaterial view)
		{
			return;
		}
		if (minimap.SurfaceTexture == null)
		{
			return;
		}

		_minimapBinding.Push(mat, minimap, minimap.ExplorationTexture, minimap.ActiveReferenceElevationY,
			minimap.StateA, minimap.StateB);

		Vector3 pos = _player?.GlobalPosition ?? Vector3.Zero;
		Vector2 center = new Vector2(pos.X, pos.Z);
		float viewRadius = UpdateMinimapViewRadius(minimap);
		// Turns the world under the map so the camera's forward is up.
		float yaw = gameClient.camera.Rotation.Y;
		float stretch = MinimapStretch();
		FitMinimapFrame(stretch);
		Vector2 panel = _minimapTexture.Size;
		if (panel.X < 1f || panel.Y < 1f)
		{
			return;
		}

		// The target is centered on a grid of its own pixels fixed to the world, so
		// walking never changes which column a pixel samples; the view shader slides
		// the result by what is left over. The spare pixels are what it slides into.
		// Even sizes put the target's centre on a pixel corner, which is where
		// minimap_frame.gdshaderinc's map_pixel_center expects the pixel edges.
		Vector2I pixels = new(
			EvenCeil(panel.X / _minimapChunkPixels + 2f),
			EvenCeil(panel.Y / _minimapChunkPixels + 2f));
		if (_minimapViewport.Size != pixels)
		{
			_minimapViewport.Size = pixels;
		}
		// Map pixels are square on screen but cover `stretch` times more ground up the
		// screen than across it, and the panel's height spans the view's diameter.
		float metersAcross = viewRadius * 2f / (panel.Y * stretch) * _minimapChunkPixels;
		Vector2 metersPerPixel = new(metersAcross, metersAcross * stretch);
		Vector2 centerOnMap = center.Rotated(yaw) / metersPerPixel;
		Vector2 gridCenter = centerOnMap.Round();
		Vector2 slide = ((centerOnMap - gridCenter) * _minimapChunkPixels).Round();

		mat.SetShaderParameter("player_world_xz", (gridCenter * metersPerPixel).Rotated(-yaw));
		mat.SetShaderParameter("view_radius_meters", pixels.Y * metersAcross * 0.5f);
		mat.SetShaderParameter("view_aspect", pixels.X / (float)pixels.Y);
		mat.SetShaderParameter("view_stretch", stretch);
		mat.SetShaderParameter("map_rotation", -yaw);
		mat.SetShaderParameter("state_transition", minimap.StateTransition);

		if (_groundHasLastCenter)
		{
			_groundScroll += (center - _groundLastCenter) / metersAcross * _minimapChunkPixels;
		}
		_groundLastCenter = center;
		_groundHasLastCenter = true;
		PushMinimapFrame(view, panel, slide, yaw, stretch);
		if (_minimapParchment?.Material is ShaderMaterial parchment)
		{
			PushMinimapFrame(parchment, _minimapParchment.Size, slide, yaw, stretch);
		}
		PlaceMinimapNorth(yaw, stretch, panel);

		// Marker overlay tracks the framing the map is seen with.
		if (_markerOverlay == null)
		{
			// Minimap shows party ∪ active markers (the controlled player's field
			// discoveries appear immediately), matching its fog-of-war. Icons fade
			// before the map's torn ellipse so none poke past it.
			_markerOverlay = MapMarkerOverlay.Create(gameClient, _unknownMarkerIcon, _markerIconSize, fadeWithChartReveal: false, ellipseMask: true);
			_minimapTexture.AddChild(_markerOverlay);
		}
		_markerOverlay.SetFraming(center, viewRadius, -yaw, stretch);
		_markerOverlay.SetCut(minimap, minimap.StateA, minimap.StateB, minimap.StateTransition);
	}

	// Pushes minimap_frame.gdshaderinc's uniforms to one of the minimap's controls.
	void PushMinimapFrame(ShaderMaterial material, Vector2 panel, Vector2 slide, float yaw, float stretch)
	{
		material.SetShaderParameter("chunk_pixels", (float)_minimapChunkPixels);
		material.SetShaderParameter("panel_size", panel);
		material.SetShaderParameter("slide_pixels", slide);
		material.SetShaderParameter("ground_scroll_pixels", _groundScroll);
		material.SetShaderParameter("map_rotation", -yaw);
		material.SetShaderParameter("view_stretch", stretch);
	}

	static int EvenCeil(float value)
	{
		return Mathf.CeilToInt(value * 0.5f) * 2;
	}

	// How many times more ground a minimap pixel covers up the screen than across:
	// the camera's resting tilt squashes the ground by the sine of its pitch.
	float MinimapStretch()
	{
		float pitchSine = Mathf.Abs(Mathf.Sin(Mathf.DegToRad(gameClient.camera.pitchDegrees)));
		float seen = 1f / Mathf.Max(pitchSine, MinimapMinPitchSine);
		return Mathf.Lerp(1f, seen, _minimapForeshortening);
	}

	// Widens the frame so the map inside it is `stretch` times as wide as it is
	// tall: the same ground across as up the screen. The margin around the map is
	// the scene's.
	void FitMinimapFrame(float stretch)
	{
		if (_minimapFrame == null)
		{
			return;
		}
		// From the authored height and insets, not the live sizes, which are zero
		// until the first layout.
		Vector2 margin = new(
			_minimapTexture.OffsetLeft - _minimapTexture.OffsetRight,
			_minimapTexture.OffsetTop - _minimapTexture.OffsetBottom);
		float mapHeight = _minimapFrame.CustomMinimumSize.Y - margin.Y;
		float width = Mathf.Round(mapHeight * stretch + margin.X);
		if (!Mathf.IsEqualApprox(_minimapFrame.CustomMinimumSize.X, width))
		{
			_minimapFrame.CustomMinimumSize = new Vector2(width, _minimapFrame.CustomMinimumSize.Y);
		}
	}

	// Puts the "N" on an ellipse inside the map, toward game-north as the map draws
	// it, with its top pointing out.
	void PlaceMinimapNorth(float yaw, float stretch, Vector2 panel)
	{
		if (_minimapNorth == null)
		{
			return;
		}
		Vector2 north = Vector2.Up.Rotated(yaw + WorldMapScreen.NorthMapRotation);
		north.Y /= stretch;
		Vector2 orbit = panel * 0.5f * _minimapNorthRadius;
		Vector2 onOrbit = north / Mathf.Max((north / orbit).Length(), 1e-6f);
		Vector2 size = _minimapNorth.Size;
		_minimapNorth.PivotOffset = size * 0.5f;
		_minimapNorth.Position = _minimapTexture.Position + panel * 0.5f + onOrbit - size * 0.5f;
		_minimapNorth.Rotation = Mathf.Atan2(north.X, -north.Y);
	}

	// Computes the visible half-extent (meters) for the minimap shader — the
	// adaptive zoom. Target = the player's current charting distance
	// (Minimap.ComputeVisibleRevealRadiusMeters, dimmed by time-of-day light +
	// night vision and scaled by vision stats) × viewRevealMargin, so the view
	// sits just inside what's charted and zooms in as night falls / out with a
	// vision buff. The margined view radius is then floored at minViewRadiusMeters
	// (the true on-screen radius floor — so max zoom-in matches the screen edge)
	// before indoor mode divides by indoorZoom to let corridors read closer.
	// Damp-lerps toward the target so the transitions glide.
	float UpdateMinimapViewRadius(Minimap minimap)
	{
		float target = minimap.ComputeVisibleRevealRadiusMeters() * minimap.viewRevealMargin;
		target = Mathf.Max(target, minimap.minViewRadiusMeters);
		if (minimap.Mode == Minimap.EMinimapMode.Indoor && minimap.indoorZoom > 0f)
		{
			target /= minimap.indoorZoom;
		}
		if (_minimapTargetRadius <= 0f || Mathf.Abs(target - _minimapTargetRadius) >= _minimapZoomStepMeters)
		{
			_minimapTargetRadius = target;
		}
		if (_minimapViewRadius <= 0f || Mathf.Abs(_minimapTargetRadius - _minimapViewRadius) < MinimapViewRadiusSnap)
		{
			_minimapViewRadius = _minimapTargetRadius;
		}
		else
		{
			float t = 1f - Mathf.Exp(-MinimapViewRadiusLerpRate * (float)GetProcessDeltaTime());
			_minimapViewRadius = Mathf.Lerp(_minimapViewRadius, _minimapTargetRadius, t);
		}
		return _minimapViewRadius;
	}

	// Sync the persistent strip of status-effect icons against the player's
	// current list. Effects with the same data stack into one entry whose count
	// badge shows stack size; the progress bar tracks the timer of the instance
	// closest to expiry (or hides if every instance in the stack is persistent).
	// Also enqueues a transient over-the-player notification icon for every
	// newly-appearing data.
	void UpdateStatusEffects(ulong now)
	{
		_statusEffectCounts.Clear();
		_statusEffectMinProgress.Clear();
		_statusEffectsThisTick.Clear();

		IReadOnlyList<StatusEffectState> effects = _player.StatusEffects;
		for (int i = 0; i < effects.Count; i++)
		{
			StatusEffectState s = effects[i];
			if (s?.data == null || s.data.icon == null)
			{
				continue;
			}
			_statusEffectCounts.TryGetValue(s.data, out int prevCount);
			_statusEffectCounts[s.data] = prevCount + 1;
			if (s.ShowsCountdownBar)
			{
				float progress = s.RemainingProgress(now);
				if (!_statusEffectMinProgress.TryGetValue(s.data, out float prevProgress)
					|| progress < prevProgress)
				{
					_statusEffectMinProgress[s.data] = progress;
				}
			}
			// Over-head notification only fires on the active-effect edge —
			// buildups charging below the threshold don't pop the icon, only
			// the apply does. The diff is against last tick's *active* set
			// (_seenStatusEffects), so a buildup-only entry in the strip
			// doesn't poison the baseline.
			if (_statusEffectsThisTick.Add(s.data) && !_seenStatusEffects.Contains(s.data))
			{
				_statusEffectQueue.Enqueue(s.data);
			}
		}

		// Pull per-effect buildup meters; entries are folded into the strip
		// alongside active effects so an effect that only has buildup (no
		// stack yet) still gets a HUD slot with its buildup bar visible.
		_player.FillStatusEffectBuildups(_statusEffectBuildups);

		// Drop strip entries whose data no longer appears in either pool.
		_statusEffectsToRemove.Clear();
		foreach (var kv in _statusEffectHuds)
		{
			bool shownByBuildup = kv.Key.showBuildupOnHud && _statusEffectBuildups.ContainsKey(kv.Key);
			if (!_statusEffectCounts.ContainsKey(kv.Key) && !shownByBuildup)
			{
				kv.Value.QueueFree();
				_statusEffectsToRemove.Add(kv.Key);
			}
		}
		for (int i = 0; i < _statusEffectsToRemove.Count; i++)
		{
			_statusEffectHuds.Remove(_statusEffectsToRemove[i]);
		}

		// Build the union of "data to display" — active effects + any data
		// with a nonzero buildup meter. Reuse the counts dict as the union
		// driver by inserting buildup-only entries with count 0 (count
		// container is hidden below 2 so a 0-count entry reads as "just an
		// icon with a buildup bar").
		foreach (var kv in _statusEffectBuildups)
		{
			StatusEffectData data = kv.Key;
			if (data == null || data.icon == null || !data.showBuildupOnHud)
			{
				continue;
			}
			if (!_statusEffectCounts.ContainsKey(data))
			{
				_statusEffectCounts[data] = 0;
			}
		}

		// Add / refresh strip entries for everything currently held.
		foreach (var kv in _statusEffectCounts)
		{
			StatusEffectData data = kv.Key;
			int count = kv.Value;
			if (!_statusEffectHuds.TryGetValue(data, out StatusEffectHud hud))
			{
				hud = _statusEffectHudScene.Instantiate<StatusEffectHud>();
				(data.LastsUntilDawn ? _boonContainer : _statusEffectContainer).AddChild(hud);
				_statusEffectHuds[data] = hud;
			}
			bool hasTimer = _statusEffectMinProgress.TryGetValue(data, out float progress);
			// Continuous-state effects (currently wet; future thirst / hunger /
			// cold / hot) can override the timer-based progress with a player-
			// side value via Player.GetStatusEffectProgress. When non-null we
			// also force the bar visible since these effects typically have
			// their timer paused (the underlying state controls arm/disarm
			// directly).
			float? customProgress = _player.GetStatusEffectProgress(data);
			if (customProgress.HasValue)
			{
				progress = customProgress.Value;
				hasTimer = true;
			}
			_statusEffectBuildups.TryGetValue(data, out float buildup);
			// ContinuousArm effects swap which bar they use based on whether
			// the controller has armed the status. Pre-arm: the buildup bar
			// fills as the meter rises toward armThreshold (matches
			// ThresholdCross effects). Post-arm: the standard progress bar
			// takes over showing the meter as the effect's intensity (0..1)
			// and the buildup bar hides — same visual transition the player
			// sees when a ThresholdCross effect's buildup crosses and becomes
			// an active state with a duration bar.
			if (data.buildupBehavior == EBuildupBehavior.ContinuousArm && count > 0)
			{
				progress = buildup;
				hasTimer = true;
				buildup = 0f;
			}
			hud.Set(data, count, progress, hasTimer, buildup);
		}

		_seenStatusEffects.Clear();
		foreach (StatusEffectData data in _statusEffectsThisTick)
		{
			_seenStatusEffects.Add(data);
		}

		UpdateStatusEffectNotification();
	}

	// Project the player's HudAnchor (or GlobalPosition fallback) to screen
	// each frame so the queued icon floats above the character's head, and
	// advance the queue: dispatch the next data when the active icon finishes,
	// otherwise let it run its 0.2s intro / 1s hold / 0.3s outro on its own
	// _Process. The anchor stays positioned even while empty so spawning a
	// fresh icon doesn't pop in from (0,0).
	void UpdateStatusEffectNotification()
	{
		if (_statusEffectNotificationAnchor == null)
		{
			return;
		}
		Vector3 worldPos = _player.hudAnchor != null ? _player.hudAnchor.GlobalPosition : _player.GlobalPosition;
		bool behindCamera = gameClient.camera.IsPositionBehind(worldPos);
		_statusEffectNotificationAnchor.Visible = !behindCamera && !IsTextPanelOpen;
		if (!behindCamera)
		{
			_statusEffectNotificationAnchor.Position = GameClient.Current.ProjectToScreen(worldPos);
		}

		if (_activeStatusEffectIcon != null && _activeStatusEffectIcon.IsFinished)
		{
			_activeStatusEffectIcon.QueueFree();
			_activeStatusEffectIcon = null;
		}
		if (_activeStatusEffectIcon == null && _statusEffectQueue.Count > 0 && _statusEffectIconScene != null)
		{
			StatusEffectData next = _statusEffectQueue.Dequeue();
			_activeStatusEffectIcon = _statusEffectIconScene.Instantiate<StatusEffectIcon>();
			_statusEffectNotificationAnchor.AddChild(_activeStatusEffectIcon);
			// Center the 40x40 icon on the anchor's origin (which sits at the
			// projected world point).
			_activeStatusEffectIcon.Position = new Vector2(-20f, -20f);
			_activeStatusEffectIcon.Init(next, autoOutro: true);
		}
	}

	void TickWeaponSlot(WeaponHud widget, ButtonHint hint, EInventorySlot slot, ulong now)
	{
		WeaponState weapon = _player.GetMeleeWeaponOrUnarmed(slot);
		widget?.Tick(now, IsCharging(weapon), _player.Sim.SimData.durabilityWarningFraction);
		hint?.SetProgress(GetChargeProgress(weapon, now));
	}

	// Whether the player is actively charging an action driven by `item`.
	// Drives each WeaponHud's charge-gauge fill.
	bool IsCharging(ItemState item)
	{
		if (item == null || _player?.Runner == null || !_player.Runner.IsBusy)
		{
			return false;
		}
		if (_player.Runner.Phase != EActionPhase.Charging)
		{
			return false;
		}
		return _player.Runner.Current.context.primaryItem == item;
	}

	// Charge fill across the current tier's hold window. With per-tier
	// chargeTime semantics, the bar fills 0 → 1 as `chargeT` ramps within
	// the selected tier, resets when the next tier takes over, then fills
	// again. A tier with chargeTime = 0 (snap fire) reports 1 immediately.
	// Cooldown is shown by WeaponHud, not here.
	float GetChargeProgress(ItemState item, ulong nowMs)
	{
		if (item == null || _player == null || _player.Runner == null)
		{
			return 0f;
		}
		ref readonly PlayerAction action = ref _player.Runner.Current;
		if (action.phase != EActionPhase.Charging)
		{
			return 0f;
		}
		if (action.context.primaryItem != item)
		{
			return 0f;
		}
		ItemActionProfile profile = action.profile;
		if (profile == null || profile.chargedActions == null || profile.chargedActions.Count == 0)
		{
			return 0f;
		}
		ItemAction tier = action.selectedTier;
		if (tier == null || tier.chargeTime <= 0f)
		{
			return 1f;
		}
		float tierStart = ItemActionProfile.GetTierStartTime(profile, action.selectedTierIndex, tier.comboIndex);
		return Mathf.Clamp((action.ChargeElapsedSeconds(nowMs) - tierStart) / tier.chargeTime, 0f, 1f);
	}
}
