using Godot;

// Feeds one material running minimap.gdshader its map data. Textures are
// change-detected, so an unchanged frame crosses to native only for the scalars.
// One per material: each holds its uniforms independently.
public class MinimapMaterialBinding
{
    private Texture2D _tileLut;
    private Texture2D _surface;
    private Texture2D _exploration;
    private Texture2D _cutA;
    private Texture2D _cutExplorationA;
    private Texture2D _cutB;
    private Texture2D _cutExplorationB;

    // `exploration` is the surface chart to show: the live one, or the world map's
    // chart-reveal variant. `referenceElevation` is in the textures' biased height
    // space (Minimap.HeightBias).
    public void Push(ShaderMaterial mat, Minimap minimap, Texture2D exploration, float referenceElevation,
        in Minimap.StateSnapshot a, in Minimap.StateSnapshot b)
    {
        Bind(mat, "tile_lut", minimap.TileLutTexture, ref _tileLut);
        Bind(mat, "surface_texture", minimap.SurfaceTexture, ref _surface);
        Bind(mat, "exploration_texture", exploration, ref _exploration);
        Bind(mat, "cut_texture_a", a.CutTexture, ref _cutA);
        Bind(mat, "cut_exploration_a", a.CutExploration, ref _cutExplorationA);
        Bind(mat, "cut_texture_b", b.CutTexture, ref _cutB);
        Bind(mat, "cut_exploration_b", b.CutExploration, ref _cutExplorationB);
        mat.SetShaderParameter("cut_height_a", a.CutHeight);
        mat.SetShaderParameter("cut_height_b", b.CutHeight);
        mat.SetShaderParameter("world_origin_xz", (Vector2)minimap.WorldOriginXZ);
        mat.SetShaderParameter("reference_elevation", referenceElevation);
    }

    // Null leaves the last texture bound: an uncut state never samples its cut.
    private static void Bind(ShaderMaterial mat, StringName uniform, Texture2D texture, ref Texture2D bound)
    {
        if (texture != null && texture != bound)
        {
            mat.SetShaderParameter(uniform, texture);
            bound = texture;
        }
    }
}
