using System;
using System.Collections.Generic;
using Godot;

// Edits the controlled member's look — body type, skin tone, hair colour and
// hair style — beside a full-body preview of them idling with their name under
// it. Opened by a conversation (ChangeAppearanceAction), which waits on it.
// Every pick writes straight to the member and redresses the preview; Done
// redresses the live model (Player.RefreshModel), ui_cancel puts the look back.
//
// The preview is the member's own model package in a SubViewport with its own
// world, dressed by Player.DressModel, so it wears the same armor the same way.
// It is placed at the player's world position: the model shader lights itself
// from the world's light map there, so it reads as the player does right now.
[GlobalClass]
public partial class AppearanceScreen : Control
{
	[Export] public GameClient gameClient;
	// Parent of the preview model, in the preview SubViewport's world; the
	// preview camera and key light are its children, so they follow it.
	[Export] Node3D _previewRoot;
	[Export] Label _nameLabel;
	[Export] Label _genderTitle;
	[Export] Label _skinToneTitle;
	[Export] Label _hairColorTitle;
	[Export] Label _hairStyleTitle;
	[Export] Container _genderOptions;
	[Export] Container _skinToneOptions;
	[Export] Container _hairColorOptions;
	[Export] Container _hairStyleOptions;
	// Hidden; duplicated once per choice.
	[Export] AppearanceOption _optionTemplate;
	[Export] Button _doneButton;

	static readonly EGender[] Genders = Enum.GetValues<EGender>();

	Player _player;
	PlayerState _member;
	Action _onClose;
	PlayerModelPackage _previewModel;
	// The look as it was on Open, restored by a cancel.
	EGender _originalGender;
	int _originalSkinTone;
	int _originalHairColor;
	int _originalHairStyle;
	// Whether this screen raised InputSuppressed, so it only lowers what it
	// raised: inside a conversation the conversation owns the gate.
	bool _suppressedInput;
	Input.MouseModeEnum _mouseModeOnOpen;

	public bool IsOpen => Visible;

	public override void _Ready()
	{
		Visible = false;
		if (_optionTemplate != null)
		{
			_optionTemplate.Visible = false;
		}
		if (_doneButton != null)
		{
			_doneButton.Pressed += Confirm;
		}
		Loc.OnLanguageChanged += ApplyText;
		ApplyText();
	}

	public override void _ExitTree()
	{
		Loc.OnLanguageChanged -= ApplyText;
		if (_doneButton != null)
		{
			_doneButton.Pressed -= Confirm;
		}
	}

	void ApplyText()
	{
		SetText(_genderTitle, Loc.Keys.appearance_gender);
		SetText(_skinToneTitle, Loc.Keys.appearance_skin_tone);
		SetText(_hairColorTitle, Loc.Keys.appearance_hair_color);
		SetText(_hairStyleTitle, Loc.Keys.appearance_hair_style);
		if (_doneButton != null)
		{
			_doneButton.Text = Loc.Get(Loc.Keys.appearance_done);
		}
		if (Visible)
		{
			BuildGenderRow();
			UpdateSelection();
		}
	}

	static void SetText(Label label, Loc.Keys key)
	{
		if (label != null)
		{
			label.Text = Loc.Get(key);
		}
	}

	// `onClose` runs once the screen closes, whether by Done or a cancel.
	public void Open(Player player, Action onClose)
	{
		_player = player;
		_member = player?.Member;
		_onClose = onClose;
		if (_member == null || _player.data == null)
		{
			GD.PushError("AppearanceScreen: no controlled party member to edit");
			Finish();
			return;
		}
		_originalGender = _member.gender;
		_originalSkinTone = _member.skinTone;
		_originalHairColor = _member.hairColor;
		_originalHairStyle = _member.hairStyle;

		if (gameClient != null && !gameClient.InputSuppressed)
		{
			gameClient.InputSuppressed = true;
			_suppressedInput = true;
		}
		_mouseModeOnOpen = Input.MouseMode;
		Input.MouseMode = Input.MouseModeEnum.Visible;

		if (_nameLabel != null)
		{
			_nameLabel.Text = _player.PlayerName;
		}
		if (_previewRoot != null)
		{
			_previewRoot.GlobalPosition = _player.GlobalPosition;
		}
		Visible = true;
		RebuildPreviewModel();
		BuildGenderRow();
		BuildSwatchRow(_skinToneOptions, _player.data.skinTones, PickSkinTone);
		BuildSwatchRow(_hairColorOptions, _player.data.hairColors, PickHairColor);
		BuildHairStyleRow();
		UpdateSelection();
		// Deferred: the press that fired the opening action is still being
		// dispatched, and focus must land after the screen is visible.
		Callable.From(FocusCurrentGender).CallDeferred();
	}

	// ---- Rows --------------------------------------------------------------

	void BuildGenderRow()
	{
		var labels = new string[Genders.Length];
		for (int i = 0; i < Genders.Length; i++)
		{
			labels[i] = GenderLabel(Genders[i]);
		}
		BuildLabelRow(_genderOptions, labels, i => PickGender(Genders[i]));
	}

	static string GenderLabel(EGender gender) => gender switch
	{
		EGender.Female => Loc.Get(Loc.Keys.appearance_female),
		EGender.Male => Loc.Get(Loc.Keys.appearance_male),
		_ => gender.ToString(),
	};

	// Hair styles belong to the rig, so the row is rebuilt with the body type.
	void BuildHairStyleRow()
	{
		int count = _previewModel?.animator?.hairStyleMeshNames?.Length ?? 0;
		var labels = new string[count];
		for (int i = 0; i < count; i++)
		{
			labels[i] = (i + 1).ToString();
		}
		BuildLabelRow(_hairStyleOptions, labels, PickHairStyle);
	}

	void BuildLabelRow(Container row, string[] labels, Action<int> onPick)
	{
		List<AppearanceOption> options = ResetRow(row, labels.Length, onPick);
		for (int i = 0; i < options.Count; i++)
		{
			options[i].SetLabel(labels[i]);
		}
	}

	void BuildSwatchRow(Container row, Color[] colors, Action<int> onPick)
	{
		List<AppearanceOption> options = ResetRow(row, colors?.Length ?? 0, onPick);
		for (int i = 0; i < options.Count; i++)
		{
			options[i].SetSwatch(colors[i]);
		}
	}

	List<AppearanceOption> ResetRow(Container row, int count, Action<int> onPick)
	{
		var options = new List<AppearanceOption>(count);
		if (row == null || _optionTemplate == null)
		{
			return options;
		}
		foreach (Node child in row.GetChildren())
		{
			row.RemoveChild(child);
			child.QueueFree();
		}
		for (int i = 0; i < count; i++)
		{
			var option = (AppearanceOption)_optionTemplate.Duplicate();
			option.Visible = true;
			int index = i;
			option.Pressed += () => onPick(index);
			row.AddChild(option);
			options.Add(option);
		}
		return options;
	}

	// Marks the member's current pick in every row.
	void UpdateSelection()
	{
		MarkSelected(_genderOptions, Array.IndexOf(Genders, _member.gender));
		MarkSelected(_skinToneOptions, _member.skinTone);
		MarkSelected(_hairColorOptions, _member.hairColor);
		MarkSelected(_hairStyleOptions, _member.hairStyle);
	}

	static void MarkSelected(Container row, int selected)
	{
		if (row == null)
		{
			return;
		}
		int i = 0;
		foreach (Node child in row.GetChildren())
		{
			if (child is AppearanceOption option && !option.IsQueuedForDeletion())
			{
				option.SetPressedNoSignal(i == selected);
				i++;
			}
		}
	}

	void FocusCurrentGender()
	{
		if (!Visible || _genderOptions == null)
		{
			return;
		}
		int selected = Array.IndexOf(Genders, _member.gender);
		int i = 0;
		foreach (Node child in _genderOptions.GetChildren())
		{
			if (child is AppearanceOption option && !option.IsQueuedForDeletion())
			{
				if (i == selected)
				{
					option.GrabFocus();
					return;
				}
				i++;
			}
		}
	}

	// ---- Picks -------------------------------------------------------------

	void PickGender(EGender gender)
	{
		if (gender != _member.gender)
		{
			_member.gender = gender;
			RebuildPreviewModel();
			BuildHairStyleRow();
		}
		UpdateSelection();
	}

	void PickSkinTone(int index)
	{
		_member.skinTone = index;
		RedressPreview();
	}

	void PickHairColor(int index)
	{
		_member.hairColor = index;
		RedressPreview();
	}

	void PickHairStyle(int index)
	{
		_member.hairStyle = index;
		RedressPreview();
	}

	// ---- Preview -----------------------------------------------------------

	void RebuildPreviewModel()
	{
		FreePreviewModel();
		PackedScene package = _player?.ResolveGenderPackage(_member.gender);
		if (package == null || _previewRoot == null)
		{
			return;
		}
		_previewModel = package.Instantiate<PlayerModelPackage>();
		_previewRoot.AddChild(_previewModel);
		ModelAnimator animator = _previewModel.animator;
		if (animator == null)
		{
			return;
		}
		// The new rig may offer fewer styles than the old one did.
		int styles = animator.hairStyleMeshNames?.Length ?? 0;
		_member.hairStyle = styles > 0 ? Mathf.Clamp(_member.hairStyle, 0, styles - 1) : 0;
		animator.SetActive(true);
		animator.Play(_player.data.GetAnimationName(EAnimation.Idle));
		_player.DressModel(animator, _member);
	}

	void RedressPreview()
	{
		_player?.DressModel(_previewModel?.animator, _member);
		UpdateSelection();
	}

	void FreePreviewModel()
	{
		if (_previewModel == null)
		{
			return;
		}
		_previewModel.GetParent()?.RemoveChild(_previewModel);
		_previewModel.QueueFree();
		_previewModel = null;
	}

	// ---- Close -------------------------------------------------------------

	void Confirm()
	{
		if (!Visible)
		{
			return;
		}
		_player?.RefreshModel();
		Finish();
	}

	void Cancel()
	{
		if (_member != null)
		{
			_member.gender = _originalGender;
			_member.skinTone = _originalSkinTone;
			_member.hairColor = _originalHairColor;
			_member.hairStyle = _originalHairStyle;
		}
		Finish();
	}

	void Finish()
	{
		Visible = false;
		FreePreviewModel();
		if (_suppressedInput && gameClient != null)
		{
			gameClient.InputSuppressed = false;
			Input.MouseMode = _mouseModeOnOpen;
		}
		_suppressedInput = false;
		_player = null;
		_member = null;
		Action cb = _onClose;
		_onClose = null;
		cb?.Invoke();
	}

	public override void _UnhandledInput(InputEvent e)
	{
		if (!Visible)
		{
			return;
		}
		// Escape must not reach the pause menu or the conversation underneath.
		if (e.IsActionPressed("ui_cancel"))
		{
			GetViewport().SetInputAsHandled();
			Cancel();
		}
	}
}
