using Godot;
using System.Collections.Generic;

public partial class Fx : Node3D
{
	// When false (default), the node frees itself once every child particle
	// system has stopped emitting AND every child audio player has stopped —
	// the canonical fire-and-forget puff. When true, audio re-plays on each
	// Finished signal so the wrapped AudioStreamRandomizer keeps picking new
	// variants, and particles run continuously; the node only frees after
	// Stop() is called and the trailing audio + particles wind down.
	[Export] private bool _loop;

	// Fires the instant Stop() is called — BEFORE the trailing-particle
	// wind-down keeps the node alive. Used by sibling-effect nodes whose
	// "active" semantic should match the loop's owner (e.g. ContinuousCameraShake
	// stops rumbling immediately when the trap finishes, not when the last
	// smoke puff fades 2 seconds later).
	public event System.Action OnStopping;

	// Shared voice budget this event's audio draws from (see
	// AudioVoiceGroupData). Null = unlimited.
	[Export] private AudioVoiceGroupData _voiceGroup;

	readonly List<GpuParticles3D> _particles = new();
	readonly List<AudioStreamPlayer3D> _audio = new();
	bool _stopping;
	bool _suspended;

	// Live voices per group, oldest first, and when each group last accepted
	// one. Wall clock: limiting is presentational, so slow-mo must not stretch
	// the retrigger window.
	private static readonly Dictionary<AudioVoiceGroupData, List<Fx>> _voices = new();
	private static readonly Dictionary<AudioVoiceGroupData, ulong> _lastVoiceMs = new();
	private bool _holdsVoice;

	// Live counts of Fx, AudioStreamPlayer3D, and GpuParticles3D currently in
	// the world. Surfaced as Godot custom monitors below ("hike/fx/active",
	// "hike/fx/active_audio", "hike/fx/active_particles") for the F3 overlay
	// and the editor's Monitors tab.
	private static int _activeFx;
	private static int _activeAudio;
	private static int _activeParticles;
	private static bool _monitorsRegistered;
	public static int ActiveCount => _activeFx;
	public static int ActiveAudioCount => _activeAudio;
	public static int ActiveParticlesCount => _activeParticles;
	// Per-scene active count, keyed by SceneFilePath. Surfaced by the
	// `debug_fx_dump` console action so an unexpectedly large per-scene total
	// can be spotted at a glance — leaks present as a single scene's
	// count climbing without bound, expected steady states (one anim
	// loop per mob, one torch loop per chaser) read as round numbers.
	private static readonly Dictionary<string, int> _activeByScene = new();
	private string _trackedSceneKey;
	// Wall-clock time at which Stop() was called, used to defer free until the
	// longest particle Lifetime has elapsed. Existing particles continue to
	// render after Emitting flips false, and Godot exposes no "any particles
	// still alive" query for continuous emitters, so we gate on lifetime.
	ulong _stopTimeMs;

	// Multiplier folded into every child AudioStreamPlayer3D's pitch_scale in
	// _Ready (before Play), so a caller can re-voice a shared clip set — e.g. a
	// VoiceData.pitchShift that turns one recording into several characters.
	// 1 = play as authored. Set via the Create overload, applied once.
	float _pitchScale = 1f;
	// Pushed onto every child particle system's `tint` instance uniform in
	// _Ready (particle_lit.gdshader), so one scene can be re-coloured per use —
	// the blood of every creature from one splatter. Null = as authored.
	Color? _tint;
	private static readonly StringName TintParam = "tint";

	public static Fx Create(PackedScene scene, Node parent, Vector3 position, float pitch = 1f)
	{
		return Create(scene, parent, new Transform3D(Basis.Identity, position), null, pitch);
	}

	// Oriented + tinted spawn. The transform is applied before the node enters
	// the tree, so particles emitted on the first frame already face the way
	// the caller asked (a blood splatter thrown along a hit).
	public static Fx Create(PackedScene scene, Node parent, Transform3D transform, Color? tint, float pitch = 1f)
	{
		using var _prof = Profiler.Sample("Fx.Create");
		Fx effect = scene.Instantiate<Fx>();
		effect.Transform = transform;
		effect._pitchScale = pitch;
		effect._tint = tint;
		parent.AddChild(effect);
		// Godot rejects AddChild when the parent is mid-setup (data.blocked > 0)
		// — this happens when an Fx is spawned from a sibling's _Ready while
		// the common ancestor's add_child is still on the stack (e.g.
		// MovingLight._Ready firing while Mob.Initialize is adding the mob
		// to the world). The native call prints an error and silently no-ops,
		// so we detect the failure via GetParent() and retry on the next idle
		// frame. Particles / audio stay dormant until the deferred AddChild
		// fires _Ready.
		if (effect.GetParent() == null)
		{
			parent.CallDeferred(Node.MethodName.AddChild, effect);
		}
		return effect;
	}

	public override void _Ready()
	{
		using var _prof = Profiler.Sample("Fx.Ready");
		EnsureMonitorsRegistered();
		bool hasAudio = false;
		foreach (var c in GetChildren())
		{
			hasAudio |= c is AudioStreamPlayer3D;
		}
		bool audioEnabled = CVars.debugFxAudio.Value && hasAudio && AcquireVoice();
		bool particlesEnabled = CVars.debugFxParticles.Value;
		foreach (var c in GetChildren())
		{
			if (c is GpuParticles3D p)
			{
				_particles.Add(p);
				_activeParticles++;
				if (_tint.HasValue)
				{
					p.SetInstanceShaderParameter(TintParam, _tint.Value);
				}
				p.Emitting = particlesEnabled;
			}
			else if (c is AudioStreamPlayer3D a)
			{
				_audio.Add(a);
				_activeAudio++;
				if (_pitchScale != 1f)
				{
					a.PitchScale *= _pitchScale;
				}
				if (_loop)
				{
					AudioStreamPlayer3D captured = a;
					a.Finished += () => OnAudioFinished(captured);
				}
				if (audioEnabled)
				{
					a.Play();
				}
				if (CVars.debugAudioLog.Value)
				{
					string streamPath = a.Stream?.ResourcePath ?? "<inline>";
					GD.Print($"[audio] t={Time.GetTicksMsec()}ms scene={Name} stream={streamPath}");
				}
			}
		}
		_activeFx++;
		_trackedSceneKey = !string.IsNullOrEmpty(SceneFilePath) ? SceneFilePath : Name;
		_activeByScene.TryGetValue(_trackedSceneKey, out int prev);
		_activeByScene[_trackedSceneKey] = prev + 1;
	}

	public override void _ExitTree()
	{
		ReleaseVoice();
		_activeFx--;
		_activeAudio -= _audio.Count;
		_activeParticles -= _particles.Count;
		if (_trackedSceneKey != null && _activeByScene.TryGetValue(_trackedSceneKey, out int prev))
		{
			int next = prev - 1;
			if (next <= 0) { _activeByScene.Remove(_trackedSceneKey); }
			else { _activeByScene[_trackedSceneKey] = next; }
		}
	}

	// Console action: prints the current per-scene active-Fx breakdown
	// sorted by count. Use this to verify the engine-monitor's `fx_active`
	// total — round numbers per scene = expected; one scene dominating or
	// climbing across invocations = a leak source.
	public static void DumpActiveByScene()
	{
		var entries = new List<KeyValuePair<string, int>>(_activeByScene);
		entries.Sort((a, b) => b.Value.CompareTo(a.Value));
		var sb = new System.Text.StringBuilder();
		sb.Append("[debug_fx_dump] total=").Append(_activeFx)
		  .Append(" audio=").Append(_activeAudio)
		  .Append(" particles=").Append(_activeParticles)
		  .Append('\n');
		for (int i = 0; i < entries.Count; i++)
		{
			sb.Append("  ").Append(entries[i].Value.ToString().PadLeft(5))
			  .Append(' ').Append(entries[i].Key).Append('\n');
		}
		GD.Print(sb.ToString());
	}

	// Lazy registration so the C# side is the source of truth for the int
	// fields — the editor polls these via the Callable each frame. Skipped
	// in shipping builds where the monitors would just churn the remote
	// debugger; the F3 overlay can still show live counts via the same
	// Performance.GetCustomMonitor lookup.
	private static void EnsureMonitorsRegistered()
	{
		if (_monitorsRegistered)
		{
			return;
		}
		_monitorsRegistered = true;
		Performance.AddCustomMonitor("hike/fx/active", Callable.From(() => (double)_activeFx));
		Performance.AddCustomMonitor("hike/fx/active_audio", Callable.From(() => (double)_activeAudio));
		Performance.AddCustomMonitor("hike/fx/active_particles", Callable.From(() => (double)_activeParticles));
	}

	// Claims a slot in _voiceGroup, stealing the oldest if the group says so.
	// False means this event plays silent.
	private bool AcquireVoice()
	{
		if (_voiceGroup == null)
		{
			return true;
		}
		ulong now = Time.GetTicksMsec();
		if (_lastVoiceMs.TryGetValue(_voiceGroup, out ulong last) && now - last < (ulong)_voiceGroup.retriggerWindowMs)
		{
			return false;
		}
		if (!_voices.TryGetValue(_voiceGroup, out List<Fx> live))
		{
			live = new List<Fx>();
			_voices[_voiceGroup] = live;
		}
		if (live.Count >= _voiceGroup.maxVoices)
		{
			if (_voiceGroup.steal == EVoiceSteal.RejectNew)
			{
				return false;
			}
			Fx oldest = live[0];
			foreach (var a in oldest._audio)
			{
				a.Stop();
			}
			oldest.ReleaseVoice();
		}
		live.Add(this);
		_holdsVoice = true;
		_lastVoiceMs[_voiceGroup] = now;
		return true;
	}

	private void ReleaseVoice()
	{
		if (!_holdsVoice)
		{
			return;
		}
		_holdsVoice = false;
		if (_voices.TryGetValue(_voiceGroup, out List<Fx> live))
		{
			live.Remove(this);
		}
	}

	// Loop-mode chain: re-Play the same player so any wrapped
	// AudioStreamRandomizer rolls a fresh variant. Once Stop() has flipped
	// _stopping the chain breaks and the loop winds down.
	private void OnAudioFinished(AudioStreamPlayer3D a)
	{
		if (_stopping || !IsInsideTree())
		{
			return;
		}
		a.Play();
	}

	// The farthest any of this effect's own audio carries (its players'
	// MaxDistance): 0 with no audio of its own, infinity if one is unlimited.
	// Valid once the node has entered the tree.
	public float AudibleRange()
	{
		float range = 0f;
		foreach (var a in _audio)
		{
			if (a.MaxDistance <= 0f)
			{
				return float.PositiveInfinity;
			}
			range = Mathf.Max(range, a.MaxDistance);
		}
		return range;
	}

	// Silences a loop in place without ending it — its owner's way to stop
	// mixing a source the listener is out of earshot of. Audio is paused where it
	// stands and resumes from there.
	public void SetSuspended(bool suspended)
	{
		if (_suspended == suspended)
		{
			return;
		}
		_suspended = suspended;
		foreach (var a in _audio)
		{
			a.StreamPaused = suspended;
		}
	}


	// Owner calls this when the loop should end. Particles stop spawning new
	// puffs (existing ones fade naturally) and audio is halted immediately.
	// The hard audio stop is required because loop scenes often wrap an
	// intrinsically-looping stream (any `*_lp.wav` with loop_mode=1 in its
	// .import) — for those, Finished is never emitted and the chain handler
	// can't break naturally; without an explicit Stop() the node would sit
	// here with Playing=true forever and never free. The trade-off for
	// chain-mode loops (multi-sample randomizers) is a clipped trailing
	// sample, which is barely audible and worth the cross-cutting fix.
	public void Stop()
	{
		if (_stopping)
		{
			return;
		}
		_stopping = true;
		_stopTimeMs = Time.GetTicksMsec();
		foreach (var p in _particles)
		{
			p.Emitting = false;
		}
		foreach (var a in _audio)
		{
			a.Stop();
		}
		OnStopping?.Invoke();
	}

	public override void _Process(double delta)
	{
		using var _prof = Profiler.Sample("Fx.Process");

		// A voice ends with its audio, not with the node — trailing particles
		// must not hold a slot.
		if (_holdsVoice && _audio.TrueForAll(a => !a.Playing))
		{
			ReleaseVoice();
		}

		if (_loop)
		{
			if (!_stopping)
			{
				return;
			}
			// Wait for audio to wind down AND for the longest particle
			// Lifetime to have elapsed since Stop(). Without the lifetime
			// gate, free can fire while the trailing burst is still on
			// screen — Emitting reads false the instant we set it, but
			// already-spawned particles keep rendering for `Lifetime` more
			// seconds.
			ulong now = Time.GetTicksMsec();
			foreach (var p in _particles)
			{
				ulong needed = (ulong)(p.Lifetime * 1000.0);
				if (now - _stopTimeMs < needed)
				{
					return;
				}
			}
			if (_audio.TrueForAll(a => !a.Playing))
			{
				QueueFree();
			}
			return;
		}
		if (_particles.TrueForAll(p => !p.Emitting) && _audio.TrueForAll(a => !a.Playing))
		{
			QueueFree();
		}
	}
}
