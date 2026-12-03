// The HUD minimap's parchment: the texture laid on the ground without end, so it
// turns and scrolls with the map, drawn on the map's own chunky pixels and torn to
// an ellipse at its edge. The texture's burnt border is skipped and the inside is
// mirror-tiled, so the tiling has no seams.
shader_type canvas_item;

#include "res://shaders/rough_noise.gdshaderinc"
#include "res://shaders/minimap_frame.gdshaderinc"

// Ground pixels per parchment texel.
uniform float texel_pixels : hint_range(1.0, 16.0, 1.0) = 4.0;
// Texels of the texture's own border left out of the tiling.
uniform int border_texels : hint_range(0, 64) = 14;
// Distance inside the ellipse's edge at which the parchment is always whole.
uniform float fade_pixels : hint_range(1.0, 200.0) = 36.0;
// Size of the largest lumps in the edge.
uniform float noise_pixels : hint_range(2.0, 200.0) = 32.0;
// Half-width of each point's fade, as a share of fade_pixels (noisy_edge).
uniform float softness : hint_range(0.005, 0.5, 0.005) = 0.12;

varying vec2 local_pos;

void vertex() {
	local_pos = VERTEX;
}

// Mirror-repeats t over 0..n-1: 0,1,..,n-1,n-1,..,1,0,0,1,..
int mirror_repeat(int t, int n) {
	int period = 2 * n;
	int m = ((t % period) + period) % period;
	return m < n ? m : period - 1 - m;
}

void fragment() {
	vec2 pixel = map_pixel_center(local_pos - panel_size * 0.5);
	vec2 ground = ground_pixels(pixel);

	ivec2 size = textureSize(TEXTURE, 0);
	ivec2 inner = max(size - 2 * border_texels, ivec2(1));
	ivec2 t = ivec2(floor(ground / texel_pixels));
	ivec2 texel = ivec2(mirror_repeat(t.x, inner.x), mirror_repeat(t.y, inner.y)) + border_texels;
	vec4 parchment = texelFetch(TEXTURE, texel, 0);

	float coverage = clamp(ellipse_inward_pixels(pixel + panel_size * 0.5, panel_size) / fade_pixels, 0.0, 1.0);
	float mask = noisy_edge(coverage, edge_noise(ground / noise_pixels), softness);
	COLOR = vec4(parchment.rgb, parchment.a * mask) * COLOR;
}
