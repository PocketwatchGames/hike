// Cheap procedural noise for the world map's parchment look: the torn edge
// (map_edge_fade) and the patchy half-charted ground (minimap).
#ifndef ROUGH_NOISE_GDSHADERINC
#define ROUGH_NOISE_GDSHADERINC

#include "res://shaders/dither.gdshaderinc"

float value_noise(vec2 p) {
	ivec2 cell = ivec2(floor(p));
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	return mix(
		mix(dither_hash(cell), dither_hash(cell + ivec2(1, 0)), f.x),
		mix(dither_hash(cell + ivec2(0, 1)), dither_hash(cell + ivec2(1, 1)), f.x),
		f.y);
}

// Four octaves, 0..1.
float rough_noise(vec2 p) {
	float sum = 0.0;
	float weight = 0.5;
	float total = 0.0;
	for (int i = 0; i < 4; i++) {
		sum += value_noise(p) * weight;
		total += weight;
		p = p * 2.0 + vec2(17.0, 31.0);
		weight *= 0.5;
	}
	return sum / total;
}

#endif
