// The HUD minimap's frame, shared by minimap_view (the map) and minimap_parchment
// (the paper under it) so both draw on the same chunky pixels and anything tied to
// the ground turns and scrolls with the map. All pushed by Hud.UpdateMinimap.
#ifndef MINIMAP_FRAME_GDSHADERINC
#define MINIMAP_FRAME_GDSHADERINC

// Screen pixels per map pixel.
uniform float chunk_pixels = 4.0;
// Size of the control, screen pixels. The two controls are concentric.
uniform vec2 panel_size = vec2(250.0);
// How far the view has moved past the map target's center, screen pixels.
uniform vec2 slide_pixels = vec2(0.0);
// The player's travel, in ground pixels (below), accumulated so a turn or a zoom
// never slides what is drawn on the ground.
uniform vec2 ground_scroll_pixels = vec2(0.0);
// minimap.gdshader's map_rotation and view_stretch.
uniform float map_rotation = 0.0;
uniform float view_stretch = 1.0;

// The centre of the map pixel a screen offset from the panel's centre falls in,
// as a screen offset. Map pixels slide with the map, so sampling at their centres
// moves with it without twinkling.
vec2 map_pixel_center(vec2 from_center) {
	vec2 slid = floor(from_center) + 0.5 + slide_pixels;
	return (floor(slid / chunk_pixels) + 0.5) * chunk_pixels - slide_pixels;
}

// A screen offset from the panel's centre → the ground under it, anchored to the
// world and turned with the map, in screen pixels across at the current zoom.
vec2 ground_pixels(vec2 from_center) {
	vec2 ground = vec2(from_center.x, from_center.y * view_stretch);
	float c = cos(map_rotation);
	float s = sin(map_rotation);
	return vec2(ground.x * c - ground.y * s, ground.x * s + ground.y * c) + ground_scroll_pixels;
}

#endif
