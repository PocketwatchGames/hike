using Godot;

// Draws the "dig here" X at its own origin — the mark on a treasure map. A
// dedicated overlay control rather than WorldMapScreen._Draw, because a parent's
// _Draw is painted over by its child TextureRect (the map): this sits above the
// map as a sibling of the region-label / marker overlays. WorldMapScreen sets its
// Position to the dig spot's pixel (the view center), and the icon is drawn
// centered on that origin at its native size.
[GlobalClass]
public partial class TreasureXMarker : Control
{
    [Export] public Texture2D icon;

    public override void _Draw()
    {
        if (icon == null)
        {
            return;
        }
        DrawTexture(icon, -icon.GetSize() * 0.5f);
    }
}
