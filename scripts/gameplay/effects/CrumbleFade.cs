using Godot;

// A vanish visual (IVanishFade) that collapses its children into the ground:
// the node itself squashes, spreads and sinks as the fade runs out. Sits as a
// pivot between a mob's mesh container and its model, so the model's own
// transform (PixelSnap, ModelAnimator) is left alone. The dust and debris are
// the mob's death Fx; this is only the body going down.
[GlobalClass]
public partial class CrumbleFade : Node3D, IVanishFade
{
    // Metres the pivot drops by the end of the crumble.
    [Export] private float _sinkDepth = 1.0f;
    // Height scale at the end (1 = unchanged).
    [Export(PropertyHint.Range, "0,1,0.01")] private float _endHeightScale = 0.15f;
    // Width scale at the end — slumping outward as it falls.
    [Export(PropertyHint.Range, "1,2,0.01")] private float _endSpread = 1.25f;
    // Ease exponent on the collapse; >1 holds a moment, then gives way.
    [Export(PropertyHint.Range, "0.25,4,0.05")] private float _easeExponent = 1.8f;

    private bool _captured;
    private Vector3 _basePosition;
    private Vector3 _baseScale;

    public void SetFade(float visible01)
    {
        if (!_captured)
        {
            _captured = true;
            _basePosition = Position;
            _baseScale = Scale;
        }
        float t = Mathf.Pow(Mathf.Clamp(1f - visible01, 0f, 1f), _easeExponent);
        float spread = Mathf.Lerp(1f, _endSpread, t);
        Scale = _baseScale * new Vector3(spread, Mathf.Lerp(1f, _endHeightScale, t), spread);
        Position = _basePosition + Vector3.Down * (_sinkDepth * t);
    }
}
