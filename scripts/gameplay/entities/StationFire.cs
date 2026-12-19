using System.Collections.Generic;
using Godot;

// The fire of a CampStation, lit once and never out: its light, its warmth, the
// glowing fuel and the flames, and where wired its burn and its safety. The
// flame and ignition effects play at this node's origin, so place it where the
// fire burns. Whether it IS lit belongs to the station's sim state.
[GlobalClass]
public partial class StationFire : Node3D
{
    [Export] private StationaryLight _light;
    // Warms and dries players nearby while the fire is lit.
    [Export] private WarmthZone _warmthZone;
    // Burns whatever stands in the fire. Optional.
    [Export] private DamageZone _damageZone;
    // Aggressive mobs break off from a player standing in it. Optional.
    [Export] private SafetyZone _safetyZone;
    // Sub-model swapped between the lit and doused materials — point it at just
    // the part that glows (the logs), so the rest keeps its imported material.
    [Export] private Node3D _glowModel;
    [Export] private Material _litMaterial;
    [Export] private Material _dousedMaterial;
    [Export] private PackedScene _igniteEffectScene;
    [Export] private PackedScene _loopEffectScene;

    private Fx _loopEffect;
    private readonly List<MeshInstance3D> _glowMeshes = new();

    // Call once the station is in the tree. Snaps to the spawned state — a
    // station streaming in lit shouldn't fade up. `worldPosition` is the
    // station's, whose voxel the light floods from.
    public void Initialize(Sim sim, Vector3 worldPosition, bool lit)
    {
        _light?.Initialize(sim.WorldState, sim, new Vector3I(
            Mathf.FloorToInt(worldPosition.X),
            Mathf.FloorToInt(worldPosition.Y),
            Mathf.FloorToInt(worldPosition.Z)));
        if (_glowModel != null)
        {
            CollectGlowMeshes(_glowModel);
        }
        Apply(lit, fade: false);
    }

    // The player lights it: the ignition effect, then the fire fading up.
    public void Ignite()
    {
        if (_igniteEffectScene != null)
        {
            Fx.Create(_igniteEffectScene, this, Vector3.Zero);
        }
        Apply(lit: true, fade: true);
    }

    private void Apply(bool lit, bool fade)
    {
        _light?.SetActive(lit, fade);
        _warmthZone?.SetActive(lit);
        _damageZone?.SetActive(lit);
        _safetyZone?.SetActive(lit);
        Material mat = lit ? _litMaterial : _dousedMaterial;
        if (mat != null)
        {
            foreach (MeshInstance3D mesh in _glowMeshes)
            {
                mesh.SetSurfaceOverrideMaterial(0, mat);
            }
        }
        if (lit && _loopEffect == null && _loopEffectScene != null)
        {
            _loopEffect = Fx.Create(_loopEffectScene, this, Vector3.Zero);
        }
    }

    private void CollectGlowMeshes(Node node)
    {
        foreach (Node child in node.GetChildren())
        {
            if (child is MeshInstance3D mesh)
            {
                _glowMeshes.Add(mesh);
            }
            CollectGlowMeshes(child);
        }
    }
}
