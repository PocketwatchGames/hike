// Cheap procedural noise for the maps' parchment look: the torn edges
// (map_edge_fade, minimap_view, minimap_parchment) and the patchy half-charted
// ground (minimap).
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

// rough_noise stretched back over 0..1: summed octaves bunch around the middle.
float edge_noise(vec2 p) {
	return smoothstep(0.25, 0.75, rough_noise(p));
}

// The one edge every map draws. `coverage` ramps from 1 (whole) to 0 (gone)
// across the edge's width; `noise` is this spot's threshold, 0..1. The spot fades
// in over `softness` either side of where coverage passes it, as a share of the
// ramp, so coverage 1 is always whole and 0 always gone. Softness 0.5 is a plain
// gradient.
float noisy_edge(float coverage, float noise, float softness) {
	float soft = clamp(softness, 0.001, 0.5);
	float threshold = mix(soft, 1.0 - soft, noise);
	return smoothstep(threshold - soft, threshold + soft, coverage);
}

// Pixels inward from the edge of the ellipse inscribed in a box of `size`, at `pos`
// in the box's pixels; negative outside. A first-order estimate, exact on the axes.
float ellipse_inward_pixels(vec2 pos, vec2 size) {
	vec2 semi = max(size * 0.5, vec2(1.0));
	vec2 p = pos - semi;
	float gradient = length(p / (semi * semi));
	if (gradient < 1e-6) {
		return min(semi.x, semi.y);
	}
	float k = length(p / semi);
	return (1.0 - k) * k / gradient;
}

#endif
