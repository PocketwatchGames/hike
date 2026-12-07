using Godot;

// One choice on the appearance screen: a toggle button showing either a colour
// swatch (skin tone, hair colour) or a label (body type, hair style). Pressed
// marks the member's current pick. The screen duplicates one hidden template
// per choice, so the look of a choice is authored once, in the scene.
[GlobalClass]
public partial class AppearanceOption : Button
{
	[Export] ColorRect _swatch;

	public void SetLabel(string label)
	{
		Text = label;
		if (_swatch != null)
		{
			_swatch.Visible = false;
		}
	}

	public void SetSwatch(Color color)
	{
		Text = string.Empty;
		if (_swatch != null)
		{
			_swatch.Visible = true;
			_swatch.Color = color;
		}
	}
}
