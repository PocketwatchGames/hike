using System.Collections.Generic;
using Godot;

// Area3D that warms the players inside it and helps them dry. It adds to ordinary
// drying, so it does nothing against water or soaking rain. Authored on heat
// sources (campfire, cookpot, torch) and toggled by the source's lifecycle.
//
// Tracks every overlapping Player regardless of the active flag so a fire
// that lights while a soggy player is already standing nearby can still dry
// them, and a doused fire can release a player who's still inside the zone
// without waiting for them to walk out and back in.
[GlobalClass]
public partial class WarmthZone : Area3D
{
	// Degrees F this zone adds to the player's sampled environmental
	// temperature while they're inside. Summed across every overlapping
	// active warmth zone in Player.ComposeWarmth.
	[Export] public float warmingTemperature = 20f;
	// Seconds this heat alone takes to dry a soaked player or garment; added to
	// ordinary drying. 0 = dries nothing.
	[Export(PropertyHint.Range, "0,600,1,or_greater")] public float drySeconds = 10f;

	public static float DryRate(float drySeconds) => drySeconds > 0f ? 1f / drySeconds : 0f;

	private bool _active = true;
	private readonly List<Player> _overlapping = new();

	public override void _Ready()
	{
		CollisionLayer = 0;
		CollisionMask = (uint)ECollisionLayer.Player;
		BodyEntered += OnBodyEntered;
		BodyExited += OnBodyExited;
		if (_active)
		{
			Sim.Current?.HeatField?.RegisterZone(this);
		}
	}

	public override void _ExitTree()
	{
		Sim.Current?.HeatField?.UnregisterZone(this);
	}

	public void SetActive(bool active)
	{
		if (_active == active)
		{
			return;
		}
		_active = active;
		HeatField hf = Sim.Current?.HeatField;
		if (_active)
		{
			hf?.RegisterZone(this);
		}
		else
		{
			hf?.UnregisterZone(this);
		}
		for (int i = 0; i < _overlapping.Count; i++)
		{
			Player p = _overlapping[i];
			if (p == null)
			{
				continue;
			}
			if (_active)
			{
				p.EnterWarmthZone(this);
			}
			else
			{
				p.ExitWarmthZone(this);
			}
		}
	}

	private void OnBodyEntered(Node3D body)
	{
		if (body is not Player p)
		{
			return;
		}
		_overlapping.Add(p);
		if (_active)
		{
			p.EnterWarmthZone(this);
		}
	}

	private void OnBodyExited(Node3D body)
	{
		if (body is not Player p)
		{
			return;
		}
		_overlapping.Remove(p);
		if (_active)
		{
			p.ExitWarmthZone(this);
		}
	}
}
