// Dissolves the world map into the parchment along a rough, torn-looking edge.
//
// Goes on a control with clip_children = Only: the engine draws its children
// into the back buffer, and this composites that buffer through the mask. Being
// on the parent, it takes the labels and marker icons with the terrain.
shader_type canvas_item;

#include "res://shaders/rough_noise.gdshaderinc"

uniform sampler2D children_texture : hint_screen_texture, repeat_disable, filter_nearest;

// Size of the control in its own pixels, pushed by WorldMapScreen.
uniform vec2 panel_size = vec2(1.0);
// Distance from the control's edge at which the map is always whole. Nothing is
// left of it at the edge itself.
uniform float fade_pixels : hint_range(1.0, 400.0) = 100.0;
// Size of the largest lumps in the edge.
uniform float noise_pixels : hint_range(2.0, 200.0) = 48.0;
// Share of the fade each point takes to go from whole to gone. 1 is a plain
// gradient with no roughness, near 0 a hard ragged cut.
uniform float softness : hint_range(0.01, 1.0) = 0.35;
// The mask is sampled on blocks this big, to match the parchment's pixel art.
uniform float block_pixels : hint_range(1.0, 16.0) = 4.0;

varying vec2 local_pos;

void vertex() {
	local_pos = VERTEX;
}

void fragment() {
	vec4 map = textureLod(children_texture, SCREEN_UV, 0.0);
	// The buffer is premultiplied; canvas blending wants straight alpha.
	map.rgb /= max(map.a, 0.0001);

	vec2 pos = (floor(local_pos / block_pixels) + 0.5) * block_pixels;
	vec2 to_edge = min(pos, panel_size - pos);
	float inward = clamp(min(to_edge.x, to_edge.y) / fade_pixels, 0.0, 1.0);
	float rough = rough_noise(pos / noise_pixels) * (1.0 - softness);
	float mask = smoothstep(0.0, softness, inward - rough);

	COLOR = vec4(map.rgb, map.a * mask * COLOR.a);
}
