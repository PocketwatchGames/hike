// Shows the HUD minimap's small render target: whole chunky pixels, slid by whole
// screen pixels and masked to a torn ellipse that sits inside the parchment. The
// slide is what lets the target stay locked to a world grid (Hud.UpdateMinimap) and
// still scroll smoothly; the mask is here, not in minimap.gdshader, so it does not
// slide with it. The tear's lumps are on the ground, so they turn and scroll with
// the map while the ellipse stays put.
shader_type canvas_item;

#include "res://shaders/rough_noise.gdshaderinc"
#include "res://shaders/minimap_frame.gdshaderinc"

// Distance inside the ellipse's edge at which the map is always whole.
uniform float fade_pixels : hint_range(1.0, 200.0) = 28.0;
// Size of the largest lumps in the edge.
uniform float noise_pixels : hint_range(2.0, 200.0) = 24.0;
// Half-width of each point's fade, as a share of fade_pixels (noisy_edge).
uniform float softness : hint_range(0.005, 0.5, 0.005) = 0.12;

void fragment() {
	ivec2 size = textureSize(TEXTURE, 0);
	vec2 from_center = floor((UV - 0.5) * panel_size) + 0.5 + slide_pixels;
	ivec2 texel = ivec2(floor(vec2(size) * 0.5 + from_center / chunk_pixels));
	vec4 map = texelFetch(TEXTURE, clamp(texel, ivec2(0), size - 1), 0);

	vec2 pixel = map_pixel_center((UV - 0.5) * panel_size);
	float coverage = clamp(ellipse_inward_pixels(pixel + panel_size * 0.5, panel_size) / fade_pixels, 0.0, 1.0);
	float mask = noisy_edge(coverage, edge_noise(ground_pixels(pixel) / noise_pixels), softness);
	COLOR = vec4(map.rgb, map.a * mask);
}
