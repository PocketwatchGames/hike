using Godot;

// Project-global score director (Godot autoload, autoloads/music_manager.tscn)
// so the single instance outlives the menu <-> game scene swaps. Mirrors
// MaterialRegistry's singleton shape (static Instance set in _EnterTree; NOT
// [Tool], so Instance is null in the editor).
//
// The SCORE only — music nobody in the world is playing. Everything else a
// player hears is diegetic: a MusicEmitter on a music source or the camp, heard
// by how far it carries through the world. The score has five pieces:
//
//   * Menu    — the title screen, carried through the loading screen; fades
//               out as loading finishes, before any intro story card.
//   * Region  — RegionData.music, every time that region's banner shows
//               (Hud.onRegionBannerShown) — the first shortly after spawn.
//   * Sunrise / Sunset — once as the clock enters each window, and on every
//               wake (camp sleep, respawn) in one.
//   * Death   — interrupts everything, cannot be interrupted; loops until respawn.
//
// Region and time-of-day cues are one-shots that interrupt each other — the
// latest moment wins — then fall to silence. The score ducks under diegetic
// music (diegeticDuckDb at the loudest source's full volume) so a cue never
// talks over a band the player is standing beside.
//
// Event wiring: a GameClient is created/destroyed per session, so the manager
// holds no permanent reference. Main calls BindGame on the fresh client;
// BindGame hooks onQuitToMenu to auto-detach.
[GlobalClass]
public partial class MusicManager : Node
{
    public static MusicManager Instance { get; private set; }

    public enum EMusicPiece
    {
        Silent,
        Menu,
        Region,
        Death,
        Sunrise,
        Sunset,
    }

    [ExportGroup("Tracks")]
    [Export] public MusicTrackData menuTrack;
    [Export] public MusicTrackData deathTrack;
    [Export] public MusicTrackData sunriseTrack;
    [Export] public MusicTrackData sunsetTrack;

    [Export(PropertyHint.Range, "0.1,8,0.1")] public float crossfadeSeconds = 2.0f;

    // Master music level, stacked on top of each track's own volumeDb.
    [Export(PropertyHint.Range, "-40,6,0.5")] public float masterVolumeDb = 0f;

    // Score attenuation while diegetic music is audible, scaled by the loudest
    // source's gain.
    [Export(PropertyHint.Range, "-60,0,0.5")] public float diegeticDuckDb = -24f;

    // Time-of-day (0 = sunrise, 0.25 = noon, 0.5 = sunset, 0.75 = midnight,
    // 1 = the next sunrise) windows: [sunrise, sunriseEnd) plays the Sunrise
    // cue on entry, [sunset, sunsetEnd) the Sunset cue. Outside both, a phase
    // change plays nothing and lets the last cue ring out.
    [ExportGroup("Time Of Day Windows")]
    [Export(PropertyHint.Range, "0,1,0.01")] public float sunriseTimeOfDay = 0.0f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float sunriseEndTimeOfDay = 0.09f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float sunsetTimeOfDay = 0.5f;
    [Export(PropertyHint.Range, "0,1,0.01")] public float sunsetEndTimeOfDay = 0.5625f;

    private const string MUSIC_BUS = "Music";
    private const float DB_FLOOR = -80f;
    private const float SILENCE_AMP = 0.001f;

    // Two players crossfade between pieces: _active fades in, _idle fades out.
    private AudioStreamPlayer _active;
    private AudioStreamPlayer _idle;
    private MusicTrackData _activeTrack;
    private MusicTrackData _idleTrack;
    private float _fade = 1f;

    private GameClient _game;
    private bool _revealed;
    private bool _playerDead;
    private bool _inEditor;

    private EMusicPiece _currentPiece = EMusicPiece.Silent;
    // Previous-frame time-of-day for window-entry detection; NaN until first
    // sampled so a fresh bind doesn't fire on the initial reading.
    private double _prevTimeOfDay = double.NaN;

    public override void _EnterTree()
    {
        Instance = this;
    }

    public override void _ExitTree()
    {
        if (Instance == this) { Instance = null; }
    }

    public override void _Ready()
    {
        // Keep music and crossfades running while the game is paused.
        ProcessMode = ProcessModeEnum.Always;
        _active = NewPlayer("MusicA");
        _idle = NewPlayer("MusicB");
        Play(EMusicPiece.Menu, menuTrack);
    }

    private AudioStreamPlayer NewPlayer(string name)
    {
        var p = new AudioStreamPlayer
        {
            Name = name,
            Bus = MUSIC_BUS,
            VolumeDb = DB_FLOOR,
        };
        AddChild(p);
        return p;
    }

    // ----- Session binding -------------------------------------------------

    public void BindGame(GameClient game)
    {
        if (game == null) { return; }
        DetachGame();
        _game = game;
        _revealed = false;
        _playerDead = false;
        _prevTimeOfDay = double.NaN;

        _game.onPlayerDied += OnPlayerDied;
        _game.onPlayerRespawned += OnPlayerRespawned;
        if (_game.hud != null)
        {
            _game.hud.onRegionBannerShown += OnRegionBannerShown;
        }
        _game.onLoadFinished += OnLoadFinished;
        _game.onGameRevealed += OnGameRevealed;
        _game.onQuitToMenu += Unbind;
        Log("bound game");
        if (_game.LoadFinished)
        {
            OnLoadFinished();
        }
        if (_game.Revealed)
        {
            OnGameRevealed();
        }
    }

    public void Unbind()
    {
        DetachGame();
        Play(EMusicPiece.Menu, menuTrack);
        Log("unbound game");
    }

    private void DetachGame()
    {
        if (_game != null)
        {
            _game.onPlayerDied -= OnPlayerDied;
            _game.onPlayerRespawned -= OnPlayerRespawned;
            if (_game.hud != null)
            {
                _game.hud.onRegionBannerShown -= OnRegionBannerShown;
            }
            _game.onLoadFinished -= OnLoadFinished;
            _game.onGameRevealed -= OnGameRevealed;
            _game.onQuitToMenu -= Unbind;
            _game = null;
        }
        _revealed = false;
        _playerDead = false;
    }

    // Pushed by Main around the loading screen. The menu piece carries straight
    // through it, so this only matters on the way BACK to the menu (a failed
    // load included), where it hands the menu piece back.
    public void SetLoading(bool loading)
    {
        if (!loading && _game == null)
        {
            Play(EMusicPiece.Menu, menuTrack);
        }
    }

    // ----- Event handlers --------------------------------------------------

    private void OnLoadFinished()
    {
        if (_currentPiece == EMusicPiece.Menu)
        {
            Play(EMusicPiece.Silent, null);
        }
    }

    private void OnGameRevealed()
    {
        _revealed = true;
    }

    private void OnRegionBannerShown(RegionData region)
    {
        if (region?.music?.stream == null) { return; }
        Play(EMusicPiece.Region, region.music);
    }

    private void OnPlayerDied(Player player)
    {
        _playerDead = true;
        Play(EMusicPiece.Death, deathTrack);
    }

    // A respawn is a sunrise wake.
    private void OnPlayerRespawned(Player player)
    {
        _playerDead = false;
        PlayCurrentWindow(orSilence: true);
    }

    // The world editor runs silent — pushed by WorldEditor.Init / _ExitTree, so
    // every entry path (menu button, autostart_editor) is covered. While set, Play
    // ignores every non-Silent piece; clearing it hands the menu piece back.
    public void SetEditor(bool inEditor)
    {
        if (inEditor == _inEditor) { return; }
        _inEditor = inEditor;
        if (inEditor)
        {
            Play(EMusicPiece.Silent, null);
        }
        else
        {
            Play(EMusicPiece.Menu, menuTrack);
        }
    }

    // The score goes quiet as the party lies down; the camp's own music is the
    // campfire's to stop.
    public void OnCampSleepStart()
    {
        Play(EMusicPiece.Silent, null);
    }

    // Waking from a camp sleep plays the cue for the window the player woke in.
    public void OnCampSleepWake()
    {
        PlayCurrentWindow(orSilence: false);
    }

    // ----- Per-frame -------------------------------------------------------

    public override void _Process(double delta)
    {
        PollTimeOfDay();
        TickCrossfade((float)delta);

        // Continuous pieces loop; one-shots fall to silence when they end.
        if (_fade >= 1f && _currentPiece != EMusicPiece.Silent && !_active.Playing)
        {
            if (IsContinuous(_currentPiece))
            {
                if (_activeTrack?.stream != null) { _active.Play(); }
            }
            else
            {
                _currentPiece = EMusicPiece.Silent;
                _activeTrack = null;
            }
        }
    }

    // Plays the cue for a time-of-day window as the clock enters it. Phase
    // changes under Death are skipped, but _prevTimeOfDay is tracked every
    // frame so a respawn doesn't fire a stale change.
    private void PollTimeOfDay()
    {
        if (_game == null) { return; }
        WorldState ws = Sim.Current?.WorldState;
        if (ws == null) { return; }

        double t = ws.TimeOfDay01;
        double prev = _prevTimeOfDay;
        _prevTimeOfDay = t;
        if (double.IsNaN(prev) || !_revealed || _playerDead) { return; }

        EMusicPiece now = WindowCue(t);
        if (now != EMusicPiece.Silent && now != WindowCue(prev))
        {
            Play(now, TrackFor(now));
        }
    }

    private void PlayCurrentWindow(bool orSilence)
    {
        EMusicPiece cue = WindowCue(Sim.Current?.WorldState?.TimeOfDay01 ?? 0.0);
        if (cue != EMusicPiece.Silent || orSilence)
        {
            Play(cue, TrackFor(cue));
        }
    }

    private static bool IsContinuous(EMusicPiece p)
    {
        return p == EMusicPiece.Menu || p == EMusicPiece.Death;
    }

    private EMusicPiece WindowCue(double tod)
    {
        if (tod >= sunriseTimeOfDay && tod < sunriseEndTimeOfDay) { return EMusicPiece.Sunrise; }
        if (tod >= sunsetTimeOfDay && tod < sunsetEndTimeOfDay) { return EMusicPiece.Sunset; }
        return EMusicPiece.Silent;
    }

    private MusicTrackData TrackFor(EMusicPiece piece)
    {
        return piece switch
        {
            EMusicPiece.Menu => menuTrack,
            EMusicPiece.Death => deathTrack,
            EMusicPiece.Sunrise => sunriseTrack,
            EMusicPiece.Sunset => sunsetTrack,
            _ => null,
        };
    }

    // ----- Crossfade -------------------------------------------------------

    // Crossfade to a piece. No-op if that exact track is already current, so a
    // cue never interrupts itself. Death cannot be interrupted except by its
    // own end (a respawn sets _playerDead false first).
    private void Play(EMusicPiece piece, MusicTrackData track)
    {
        if (piece == _currentPiece && track == _activeTrack)
        {
            return;
        }
        if (_inEditor && piece != EMusicPiece.Silent)
        {
            return;
        }
        if (_playerDead && piece != EMusicPiece.Death)
        {
            return;
        }
        _currentPiece = piece;
        // Swap roles: the old _active fades out as _idle; the new track fades in.
        (_active, _idle) = (_idle, _active);
        _idleTrack = _activeTrack;
        _activeTrack = track;

        if (track?.stream != null)
        {
            _active.Stream = track.stream;
            _active.Play();
        }
        else
        {
            _active.Stop();
        }
        _fade = 0f;
        Log($"piece -> {piece} ({(track != null ? track.displayName : "(silence)")})");
    }

    private void TickCrossfade(float delta)
    {
        if (_fade < 1f)
        {
            float step = crossfadeSeconds > 0f ? delta / crossfadeSeconds : 1f;
            _fade = Mathf.Min(1f, _fade + step);
        }

        float duckDb = _game != null && _currentPiece != EMusicPiece.Death
            ? diegeticDuckDb * MusicEmitter.LoudestGain()
            : 0f;
        ApplyVolume(_active, _activeTrack, _fade, duckDb);
        ApplyVolume(_idle, _idleTrack, 1f - _fade, duckDb);

        if (_fade >= 1f && _idle.Playing)
        {
            _idle.Stop();
            _idleTrack = null;
        }
    }

    private void ApplyVolume(AudioStreamPlayer player, MusicTrackData track, float amp, float duckDb)
    {
        if (track?.stream == null || amp <= SILENCE_AMP)
        {
            player.VolumeDb = DB_FLOOR;
            return;
        }
        player.VolumeDb = Mathf.LinearToDb(amp) + track.volumeDb + masterVolumeDb + duckDb;
    }

    private static void Log(string msg)
    {
        if (CVars.debugMusic.Value) { GD.Print($"[Music] {msg}"); }
    }
}
