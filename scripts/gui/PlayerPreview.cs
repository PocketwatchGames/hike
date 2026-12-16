using Godot;

// A full-body preview of a party member idling, with their name under it — the
// member's own model package in a SubViewport with its own world, dressed by
// Player.DressModel, so it wears what the live model wears. Placed at the
// player's world position: the model shader lights itself from the world's
// light map there, so it reads as the player does right now.
//
// Displays a look and never edits it; a screen that edits one (AppearanceScreen)
// writes the member and calls Redress / Rebuild.
[GlobalClass]
public partial class PlayerPreview : MarginContainer
{
	// Parent of the preview model, in the SubViewport's world; the preview camera
	// and key light are its children, so they follow it.
	[Export] Node3D _previewRoot;
	[Export] Label _nameLabel;

	Player _player;
	PlayerState _look;
	PlayerModelPackage _model;

	// How many hair styles the current rig offers.
	public int HairStyleCount => _model?.animator?.hairStyleMeshNames?.Length ?? 0;

	// Show `player` wearing `look` (its body type, skin, hair) and its equipped
	// armor. Null clears the preview and frees the model.
	public void Bind(Player player, PlayerState look)
	{
		_player = player;
		_look = look;
		if (_player == null || _look == null)
		{
			_player = null;
			_look = null;
			FreeModel();
			return;
		}
		if (_nameLabel != null)
		{
			_nameLabel.Text = _player.PlayerName;
		}
		if (_previewRoot != null)
		{
			_previewRoot.GlobalPosition = _player.GlobalPosition;
		}
		Rebuild();
	}

	// Re-instance the model for the look's body type — the rig differs per gender.
	public void Rebuild()
	{
		FreeModel();
		PackedScene package = _player?.ResolveGenderPackage(_look.gender);
		if (package == null || _previewRoot == null)
		{
			return;
		}
		_model = package.Instantiate<PlayerModelPackage>();
		_previewRoot.AddChild(_model);
		ModelAnimator animator = _model.animator;
		if (animator == null)
		{
			return;
		}
		animator.SetActive(true);
		animator.Play(_player.data.GetAnimationName(EAnimation.Idle));
		_player.DressModel(animator, _look);
	}

	// Re-dress the current model after the look or the equipped armor changed.
	public void Redress()
	{
		_player?.DressModel(_model?.animator, _look);
	}

	void FreeModel()
	{
		if (_model == null)
		{
			return;
		}
		_model.GetParent()?.RemoveChild(_model);
		_model.QueueFree();
		_model = null;
	}

	public override void _ExitTree()
	{
		FreeModel();
	}
}
