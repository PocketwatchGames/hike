using System.Collections.Generic;
using Godot;

// What a station that refills (RegrowSimState) looks like while it can be used:
// nodes shown only then (a fountain's water), and optionally a light, a
// lit/doused material swap and a loop Fx (a cauldron's fire). The host decides
// when it is ready — see Fountain and MendStone.
[GlobalClass]
public partial class ReadyLook : Node3D
{
    [Export] private Node3D[] _readyNodes = System.Array.Empty<Node3D>();
    [Export] private StationaryLight _light;
    // Voxels above the host's origin the light shines from.
    [Export(PropertyHint.Range, "0,8,1")] private int _lightHeight;
    // Wire it to keep the light out until the player has seen the station, so its
    // glow doesn't give the place away.
    [Export] private Discoverable _discoverable;
    // Sub-model swapped between the lit and doused materials — point it at just
    // the part that glows (the logs), so the rest keeps its imported material.
    [Export] private Node3D _glowModel;
    [Export] private Material _litMaterial;
    [Export] private Material _dousedMaterial;
    [Export] private PackedScene _loopEffectScene;

    private Fx _loopEffect;
    private readonly List<MeshInstance3D> _glowMeshes = new();
    private bool _ready;

    // Call once the host is in the tree. Snaps to `ready`: a station streaming in
    // shouldn't fade up.
    public void Initialize(Sim sim, Vector3 hostPosition, bool ready)
    {
        _light?.Initialize(sim.WorldState, sim, new Vector3I(
            Mathf.FloorToInt(hostPosition.X),
            Mathf.FloorToInt(hostPosition.Y) + _lightHeight,
            Mathf.FloorToInt(hostPosition.Z)));
        if (_glowModel != null)
        {
            CollectGlowMeshes(_glowModel);
        }
        if (_discoverable != null)
        {
            _discoverable.OnStateChanged += HandleDiscoveryChanged;
        }
        Apply(ready, fade: false);
    }

    public override void _ExitTree()
    {
        if (_discoverable != null)
        {
            _discoverable.OnStateChanged -= HandleDiscoveryChanged;
        }
    }

    public void SetReady(bool ready) => Apply(ready, fade: true);

    private void Apply(bool ready, bool fade)
    {
        _ready = ready;
        foreach (Node3D node in _readyNodes)
        {
            if (node != null)
            {
                node.Visible = ready;
            }
        }
        ApplyLight(fade);
        Material mat = ready ? _litMaterial : _dousedMaterial;
        if (mat != null)
        {
            foreach (MeshInstance3D mesh in _glowMeshes)
            {
                mesh.SetSurfaceOverrideMaterial(0, mat);
            }
        }
        if (ready && _loopEffect == null && _loopEffectScene != null)
        {
            _loopEffect = Fx.Create(_loopEffectScene, this, Vector3.Zero);
        }
        else if (!ready && _loopEffect != null)
        {
            _loopEffect.Stop();
            _loopEffect = null;
        }
    }

    private void ApplyLight(bool fade)
    {
        _light?.SetActive(_ready && (_discoverable == null || _discoverable.IsDiscovered), fade);
    }

    private void HandleDiscoveryChanged(EPlayerPerceptionState state) => ApplyLight(fade: true);

    private void CollectGlowMeshes(Node node)
    {
        if (node is MeshInstance3D mesh)
        {
            _glowMeshes.Add(mesh);
        }
        foreach (Node child in node.GetChildren())
        {
            CollectGlowMeshes(child);
        }
    }
}
