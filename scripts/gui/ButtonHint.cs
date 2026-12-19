using Godot;

[Tool]
[GlobalClass]
public partial class ButtonHint : BoxContainer
{
	[Export] Label _buttonText;
	[Export] Control _label;
	[Export] Label _labelText;
	[Export] ProgressBar _progressBar;
	// Drawn behind the glyph and pulsed while SetGlowing(true) — draws the eye to
	// a hint the player hasn't acted on yet.
	[Export] Control _glow;
	[Export(PropertyHint.Range, "0.1,5,0.05")] public float glowPulseSeconds = 1.2f;
	[Export(PropertyHint.Range, "0,1,0.01")] public float glowMinAlpha = 0.2f;

	bool _glowing;
	double _glowTime;

	string _actionName = string.Empty;
	[Export]
	public string ActionName
	{
		get => _actionName;
		set
		{
			_actionName = value ?? string.Empty;
			ApplyActionName();
		}
	}

	// Input action whose first matching key/button glyph drives the button
	// label. Resolved from InputMap so rebinding takes effect without code.
	// Used for both devices unless InputActionGamepad is set.
	string _inputAction = string.Empty;
	[Export]
	public string InputAction
	{
		get => _inputAction;
		set
		{
			_inputAction = value ?? string.Empty;
			UpdateButtonText();
		}
	}

	// Optional gamepad-specific action. When set, takes precedence over
	// InputAction on gamepad. Use when the K&M and gamepad bindings live on
	// different actions (e.g. weapon attacks: AttackContextSensitive on K&M,
	// AttackMelee/AttackRanged on gamepad).
	string _inputActionGamepad = string.Empty;
	[Export]
	public string InputActionGamepad
	{
		get => _inputActionGamepad;
		set
		{
			_inputActionGamepad = value ?? string.Empty;
			UpdateButtonText();
		}
	}

	// Optional K&M-only modifier action whose glyph is prepended (joined with
	// "+") to InputAction's glyph. Use for chorded inputs like Aim+LMB. Not
	// applied on gamepad — gamepad uses InputActionGamepad as the full glyph.
	string _inputActionModifier = string.Empty;
	[Export]
	public string InputActionModifier
	{
		get => _inputActionModifier;
		set
		{
			_inputActionModifier = value ?? string.Empty;
			UpdateButtonText();
		}
	}

	// Optional literal glyph shown on keyboard/mouse instead of resolving
	// InputAction. Use when the K&M control is a RANGE of keys that no single
	// action glyph expresses — e.g. the consumable hotbar's "1-4". Ignored on
	// gamepad, which still resolves its own glyph from the input action.
	string _glyphOverrideKeyboard = string.Empty;
	[Export]
	public string GlyphOverrideKeyboard
	{
		get => _glyphOverrideKeyboard;
		set
		{
			_glyphOverrideKeyboard = value ?? string.Empty;
			UpdateButtonText();
		}
	}

	// The gamepad twin, for a whole stick rather than one direction of it ("RS").
	// Wins over both input actions.
	string _glyphOverrideGamepad = string.Empty;
	[Export]
	public string GlyphOverrideGamepad
	{
		get => _glyphOverrideGamepad;
		set
		{
			_glyphOverrideGamepad = value ?? string.Empty;
			UpdateButtonText();
		}
	}

	// The control must be held: the glyph reads "X (Hold)". Kept across SetHint.
	bool _hold;
	[Export]
	public bool Hold
	{
		get => _hold;
		set
		{
			_hold = value;
			UpdateButtonText();
		}
	}

	public override void _Ready()
	{
		ApplyActionName();
		SetProcess(false);
		if (Engine.IsEditorHint())
		{
			return;
		}
		InputDevice.OnChanged += OnInputDeviceChanged;
		UpdateButtonText();
	}

	public override void _ExitTree()
	{
		if (Engine.IsEditorHint())
		{
			return;
		}
		InputDevice.OnChanged -= OnInputDeviceChanged;
	}

	public void SetHint(string inputAction, string hint)
	{
		_inputAction = inputAction ?? string.Empty;
		_inputActionGamepad = string.Empty;
		_inputActionModifier = string.Empty;
		_glyphOverrideKeyboard = string.Empty;
		_glyphOverrideGamepad = string.Empty;
		ActionName = hint;
		UpdateButtonText();
	}

	public void SetHint(string inputAction, string inputActionGamepad, string inputActionModifier, string hint)
	{
		_inputAction = inputAction ?? string.Empty;
		_inputActionGamepad = inputActionGamepad ?? string.Empty;
		_inputActionModifier = inputActionModifier ?? string.Empty;
		_glyphOverrideKeyboard = string.Empty;
		_glyphOverrideGamepad = string.Empty;
		ActionName = hint;
		UpdateButtonText();
	}

	// Show the hint for `label`, or hide it when there is none.
	public void ShowHint(string inputAction, string label)
	{
		Visible = label != null;
		if (label != null)
		{
			SetHint(inputAction, label);
		}
	}

	public void SetGlowing(bool glowing)
	{
		if (glowing == _glowing)
		{
			return;
		}
		_glowing = glowing;
		_glowTime = 0.0;
		if (_glow != null)
		{
			_glow.Visible = glowing;
		}
		SetProcess(glowing && !Engine.IsEditorHint());
	}

	// Presentational, so wall clock.
	public override void _Process(double delta)
	{
		if (_glow == null)
		{
			return;
		}
		_glowTime += delta;
		float phase = (float)(_glowTime / Mathf.Max(0.1f, glowPulseSeconds)) * Mathf.Tau;
		float t = 0.5f - 0.5f * Mathf.Cos(phase);
		_glow.Modulate = new Color(1f, 1f, 1f, Mathf.Lerp(glowMinAlpha, 1f, t));
	}

	public void SetProgress(float value)
	{
		if (_progressBar == null)
		{
			return;
		}
		float clamped = Mathf.Clamp(value, 0f, 1f);
		_progressBar.MinValue = 0;
		_progressBar.MaxValue = 1;
		_progressBar.Value = clamped;
		_progressBar.Visible = clamped > 0f;
	}

	void ApplyActionName()
	{
		if (_labelText == null || _label == null)
		{
			return;
		}
		bool hasHint = !string.IsNullOrEmpty(_actionName);
		_labelText.Text = hasHint ? _actionName : string.Empty;
		_label.Visible = hasHint;
	}

	void OnInputDeviceChanged(InputDevice.EDevice device)
	{
		UpdateButtonText();
	}

	void UpdateButtonText()
	{
		if (_buttonText == null)
		{
			return;
		}
		string glyph = ResolveGlyph(InputDevice.Current);
		// The editor loads no strings.
		_buttonText.Text = _hold && !Engine.IsEditorHint() ? Loc.Format(Loc.Keys.button_hint_hold, glyph) : glyph;
	}

	string ResolveGlyph(InputDevice.EDevice device)
	{
		if (device == InputDevice.EDevice.KeyboardMouse && !string.IsNullOrEmpty(_glyphOverrideKeyboard))
		{
			return _glyphOverrideKeyboard;
		}
		if (device == InputDevice.EDevice.Gamepad && !string.IsNullOrEmpty(_glyphOverrideGamepad))
		{
			return _glyphOverrideGamepad;
		}
		if (device == InputDevice.EDevice.Gamepad && !string.IsNullOrEmpty(_inputActionGamepad))
		{
			return InputGlyph.Resolve(_inputActionGamepad, device);
		}
		string main = InputGlyph.Resolve(_inputAction, device);
		if (device == InputDevice.EDevice.KeyboardMouse && !string.IsNullOrEmpty(_inputActionModifier))
		{
			string mod = InputGlyph.Resolve(_inputActionModifier, device);
			if (!string.IsNullOrEmpty(mod))
			{
				return mod + "+" + main;
			}
		}
		return main;
	}
}
