using Godot;

// Slowly turns and bobs `_target` in place: the item floating over a forge or a
// mend stone. Presentational, so wall clock.
[GlobalClass]
public partial class HoverSpin : Node
{
    [Export] private Node3D _target;
    [Export(PropertyHint.Range, "0,1,0.01")] private float _bobAmplitude = 0.12f;
    // Bobs per second.
    [Export(PropertyHint.Range, "0,3,0.05")] private float _bobHz = 0.4f;
    [Export(PropertyHint.Range, "-360,360,1")] private float _spinDegreesPerSecond = 45f;

    private Transform3D _base;
    private float _time;

    public override void _Ready()
    {
        if (_target == null)
        {
            SetProcess(false);
            return;
        }
        _base = _target.Transform;
    }

    public override void _Process(double delta)
    {
        _time += (float)delta;
        var spin = new Basis(Vector3.Up, Mathf.DegToRad(_spinDegreesPerSecond) * _time);
        Vector3 bob = Vector3.Up * (Mathf.Sin(_time * Mathf.Tau * _bobHz) * _bobAmplitude);
        _target.Transform = new Transform3D(spin * _base.Basis, _base.Origin + bob);
    }
}
