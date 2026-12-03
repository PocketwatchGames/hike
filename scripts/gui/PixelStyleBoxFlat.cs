using Godot;

// StyleBoxFlat rasterized on a grid of `pixelSize` screen pixels, so a rounded
// panel's corners step and its border is whole art pixels — matching a pixel font
// drawn at the same magnification. Border width and corner radius are in ART
// pixels. The drawn box covers the rect rounded UP to whole art pixels.
//
// [Tool]: drawn by the editor's scene and theme previews.
[Tool]
[GlobalClass]
public partial class PixelStyleBoxFlat : StyleBox
{
	private int _pixelSize = 2;
	private Color _bgColor = new Color(0.6f, 0.6f, 0.6f);
	private Color _borderColor = new Color(0.8f, 0.8f, 0.8f);
	private int _borderWidth;
	private int _cornerRadius;

	// Screen pixels per art pixel.
	[Export(PropertyHint.Range, "1,16,1")]
	public int pixelSize
	{
		get => _pixelSize;
		set { _pixelSize = Mathf.Max(1, value); EmitChanged(); }
	}

	[Export]
	public Color bgColor
	{
		get => _bgColor;
		set { _bgColor = value; EmitChanged(); }
	}

	[Export]
	public Color borderColor
	{
		get => _borderColor;
		set { _borderColor = value; EmitChanged(); }
	}

	// Art pixels.
	[Export(PropertyHint.Range, "0,16,1")]
	public int borderWidth
	{
		get => _borderWidth;
		set { _borderWidth = Mathf.Max(0, value); EmitChanged(); }
	}

	// Art pixels.
	[Export(PropertyHint.Range, "0,64,1")]
	public int cornerRadius
	{
		get => _cornerRadius;
		set { _cornerRadius = Mathf.Max(0, value); EmitChanged(); }
	}

	// Biases the corner's row insets toward the classic stepped pixel-art curve
	// (radius 3 → 2,1,0) rather than a rounder, boxier one.
	private const float CORNER_INSET_BIAS = 0.25f;

	// The box's size in art pixels for a control of `size` screen pixels.
	public Vector2I ArtSize(Vector2 size)
	{
		return new Vector2I(
			Mathf.Max(1, Mathf.CeilToInt(size.X / _pixelSize - 0.01f)),
			Mathf.Max(1, Mathf.CeilToInt(size.Y / _pixelSize - 0.01f)));
	}

	public override void _Draw(Rid toCanvasItem, Rect2 rect)
	{
		Vector2 origin = rect.Position.Round();
		Vector2I art = ArtSize(rect.Size);
		int border = Mathf.Min(_borderWidth, Mathf.Min(art.X, art.Y) / 2);
		if (border > 0)
		{
			DrawRounded(toCanvasItem, origin, Vector2I.Zero, art, _cornerRadius, _borderColor);
		}
		Vector2I inner = art - new Vector2I(border * 2, border * 2);
		if (inner.X > 0 && inner.Y > 0)
		{
			DrawRounded(toCanvasItem, origin, new Vector2I(border, border), inner,
				Mathf.Max(0, _cornerRadius - border), _bgColor);
		}
	}

	// How many art pixels row `row` of a `radius` corner is cut in from the side.
	public static int CornerInset(int row, int radius)
	{
		if (row >= radius)
		{
			return 0;
		}
		float dy = radius - (row + 0.5f);
		float halfChord = Mathf.Sqrt(Mathf.Max(0f, radius * radius - dy * dy));
		return Mathf.Max(0, Mathf.CeilToInt(radius - halfChord - CORNER_INSET_BIAS));
	}

	// A filled rounded rect in art pixels at `offset` from `origin`. Rows with the
	// same span are merged, so this is ~2 × radius + 1 rects whatever the height.
	private void DrawRounded(Rid canvasItem, Vector2 origin, Vector2I offset, Vector2I size, int radius, Color color)
	{
		radius = Mathf.Min(radius, Mathf.Min(size.X, size.Y) / 2);
		int runStart = 0;
		int runInset = RowInset(0, size.Y, radius);
		for (int y = 1; y <= size.Y; y++)
		{
			int inset = y < size.Y ? RowInset(y, size.Y, radius) : -1;
			if (inset == runInset)
			{
				continue;
			}
			AddArtRect(canvasItem, origin,
				new Rect2I(offset.X + runInset, offset.Y + runStart, size.X - runInset * 2, y - runStart), color);
			runStart = y;
			runInset = inset;
		}
	}

	private static int RowInset(int y, int height, int radius)
	{
		return CornerInset(Mathf.Min(y, height - 1 - y), radius);
	}

	private void AddArtRect(Rid canvasItem, Vector2 origin, Rect2I art, Color color)
	{
		if (art.Size.X <= 0 || art.Size.Y <= 0)
		{
			return;
		}
		RenderingServer.CanvasItemAddRect(canvasItem,
			new Rect2(origin + (Vector2)art.Position * _pixelSize, (Vector2)art.Size * _pixelSize), color);
	}
}
