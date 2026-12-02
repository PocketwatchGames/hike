// Minimap fragment shader: the HUD minimap and the world map.
//
// The map is the SURFACE, optionally cut open. A state is one cut height; below
// it the surface shows as it is, and a column standing above it is the poche (the
// flat fill the camera's cutaway uses) with whatever the party has seen inside
// carved out of it. An uncut state's cut height is above everything.
//
// Only charted data decides what is drawn. Voxels nobody has seen are not in any
// texture here, so a hidden tunnel is the same black as the rock round it.
//
// Two states crossfade by `state_transition` (A = old, B = live), so toggling the
// cutaway or crossing a level glides.
//
// Surface texture channel layout (RGBA8):
//   R = height low byte    \  combined: world Y of top face,
//   G = height high byte   /            range 0..65535
//   B = resolved tile id   (0..63, indexes tile_lut by id+0.5)
//   A = collidable-prop stamp (0 = none; non-zero paints the Prop colour)
shader_type canvas_item;

#include "res://shaders/rough_noise.gdshaderinc"

// Top face of every column, and how well the party has charted it.
uniform sampler2D surface_texture : filter_nearest;
uniform sampler2D exploration_texture : filter_nearest;
uniform vec2 world_origin_xz = vec2(0.0);
// Height the elevation shading is relative to, in the textures' biased space.
uniform float reference_elevation = 0.0;

// What has been seen inside at each state's cut level (MinimapCutaway). Same
// layout as the surface texture; height 0 = solid.
uniform sampler2D cut_texture_a : filter_nearest, hint_default_black;
uniform sampler2D cut_exploration_a : filter_nearest, hint_default_black;
uniform sampler2D cut_texture_b : filter_nearest, hint_default_black;
uniform sampler2D cut_exploration_b : filter_nearest, hint_default_black;
// Highest surface still below the cut, biased.
uniform float cut_height_a = 1000000.0;
uniform float cut_height_b = 1000000.0;

// Linear, pushed by GameCamera.
global uniform vec3 poche_color;

// 0 = pure A, 1 = pure B. Lerps to 1 each frame; resets to 0 on mode /
// slice change so changes fade in.
uniform float state_transition : hint_range(0.0, 1.0) = 1.0;

// Shared between states.
uniform sampler2D tile_lut : filter_nearest;
uniform vec2 player_world_xz = vec2(0.0);
// Runtime-driven by Hud each frame from Minimap.ActiveViewRadiusMeters
// (= player vision × multiplier, scaled by indoor-zoom in indoor mode).
// Don't author in the .tres — any value set there gets clobbered.
uniform float view_radius_meters = 32.0;
// Width / height of the surface drawn on. view_radius_meters is the VERTICAL
// half-extent; a wide surface shows proportionally more world side to side.
uniform float view_aspect = 1.0;

// Rotates the world sampling around player_world_xz so a chosen world
// direction lands "up" on screen. 0 = world +X right / +Z down (the HUD
// minimap, which instead rotates its whole TextureRect to the camera yaw).
// The world map sets −π/4 so game-north (−X,−Z) points to the top — see
// WorldMapScreen. Off-map corners fall out of bounds and read as void.
uniform float map_rotation = 0.0;


// Elevation shading. The signed delta from the player's own elevation, in
// metres, normalised to `range` and curved by `gamma` — gamma BELOW 1
// emphasises the small deltas a player can actually act on. `above` / `below`
// are the brightness multipliers the curve reaches at the full range.
uniform float elevation_shade_range : hint_range(1.0, 64.0) = 12.0;
uniform float elevation_shade_gamma : hint_range(0.1, 2.0) = 0.5;
uniform float elevation_shade_above : hint_range(1.0, 2.0) = 1.35;
uniform float elevation_shade_below : hint_range(0.0, 1.0) = 0.6;

// ---- elevation step lines ----
// A line is drawn on any voxel edge where the surface steps, INTO the higher
// cell (so it reads as the rim of its plateau, not a fence between two cells) —
// the same rule the world-map painter's outline pass uses. Bucketed by the size
// of the step: 1 m, 2 m, 3 m-or-more — a traversal legend (walk up / mantle /
// wall), which is why they measure stand_height and not the drawn surface.
// Alpha rides in the colour.
uniform vec4 step_ink_1m : source_color = vec4(0.0, 0.0, 0.0, 0.25);
uniform vec4 step_ink_2m : source_color = vec4(0.0, 0.0, 0.0, 0.75);
uniform vec4 step_ink_3m : source_color = vec4(1.0, 1.0, 1.0, 0.75);
// Line thickness in OUTPUT PIXELS, not in cells. A cell fraction cannot serve
// both consumers: a voxel is ~3 px on the HUD minimap and 12 px on the zoomed-in
// world map, so one fraction is a hairline on one and a slab on the other.
// Capped as a fraction of a cell so a line can never swallow the cell it edges.
uniform float step_line_pixels : hint_range(0.5, 8.0) = 2.0;
uniform float step_edge_max_fraction : hint_range(0.05, 0.5) = 0.34;
// Lines fade out once an output pixel covers more than this many world metres —
// past that there is no cell left to draw an edge inside. So the whole-world
// overview (5 m/texel) gets none of this and the detail view and HUD minimap
// get all of it, decided per fragment with no help from the C# side.
uniform float step_fade_start_mpp : hint_range(0.1, 8.0) = 0.6;
uniform float step_fade_end_mpp : hint_range(0.1, 8.0) = 1.2;

// What shows where the map has nothing to draw: void_color where there is no
// content (off the world), fog_color over terrain the
// party has not charted. Alpha 0 leaves that area transparent.
uniform vec4 fog_color : source_color = vec4(0.0, 0.0, 0.0, 1.0);
uniform vec4 void_color : source_color = vec4(0.04, 0.04, 0.06, 1.0);
uniform float mask_radius : hint_range(0.0, 0.7071) = 0.5;
uniform float mask_softness : hint_range(0.0, 0.1) = 0.015;

// Floor on the exploration (fog-of-war) reveal. 0 = normal fog (unexplored
// terrain shows fog_color). 1 = terrain always fully shown regardless of what the
// party has charted — a treasure map depicts land the player may never have
// visited (WorldMapScreen sets this in treasure-map mode).
uniform float min_reveal : hint_range(0.0, 1.0) = 0.0;

// Breaks up PARTLY charted ground with noise fixed to the world. Fully charted
// ground is never touched, and uncharted ground stays uncharted. 0 = off.
uniform float reveal_noise_strength : hint_range(0.0, 1.0) = 0.0;
// Size in metres of the largest patches; the finest are single voxels.
uniform float reveal_noise_meters : hint_range(1.0, 32.0) = 4.0;
// How far up the reveal the noise reaches: 1 fades it out evenly, higher keeps
// it strong until ground is nearly fully charted.
uniform float reveal_noise_reach : hint_range(1.0, 8.0) = 3.0;

// The noise scalar for a spot in the world, 0..1. Constant across a voxel.
float reveal_grain(vec2 world_xz) {
    if (reveal_noise_strength <= 0.0) {
        return 1.0;
    }
    // Summed octaves bunch around the middle; stretch them back over 0..1.
    float n = smoothstep(0.25, 0.75, rough_noise(floor(world_xz) / reveal_noise_meters));
    return mix(1.0, n, reveal_noise_strength);
}

float apply_reveal(float charted, float grain) {
    float reveal = max(charted, min_reveal);
    return reveal * mix(grain, 1.0, pow(reveal, reveal_noise_reach));
}

// Height as stored in the surface texture: R low byte + G high byte, in metres
// above the world's biased floor. 0 is the no-content sentinel.
// Category indices written into the tile channel by MinimapData — must match
// EMinimapCategory. Only these two are named here; the rest arrive in the
// texture and are never compared against.
const float PROP_CATEGORY = 4.0;
const float WATER_CATEGORY = 2.0;
// Metres a body sits below a water surface; mirrors ClimbLedgeMarker
// .WaterStandDrop and WorldMapState.WaterStandDrop.
const float WATER_STAND_DROP = 1.0;

// Layers are composited with premultiplied alpha, so a transparent fog or void
// never bleeds its rgb into the terrain beside it.
vec4 premultiply(vec4 c) {
    return vec4(c.rgb * c.a, c.a);
}

vec3 fetch_category_color(float category) {
    return texture(tile_lut, vec2((category + 0.5) / 64.0, 0.5)).rgb;
}

float decode_height(vec4 texel) {
    return texel.r * 255.0 + texel.g * 255.0 * 256.0;
}

// The height a BODY meets, which is what the step lines are a legend for. Water
// is stored at its free surface, but a body stands or floats one metre into it —
// the convention WalkabilityGrid uses and the mantle is measured against. It
// holds at any depth, because wading and swimming differ in how a body is held
// up, not in where the surface holding it sits. Without the drop a bank one
// voxel proud of a lake — a real mantle — inks as a walk-up. Guarded so a column
// at the very floor of the biased range cannot decay into the 0 no-content
// sentinel.
float stand_height(vec4 texel) {
    float h = decode_height(texel);
    float category = texel.b * 255.0;
    float wet = step(WATER_CATEGORY - 0.5, category) * step(category, WATER_CATEGORY + 0.5);
    return max(h - wet * WATER_STAND_DROP, min(h, 1.0));
}

// How far THIS cell stands above the neighbour, in metres, or 0 if it does not
// (or if either side has no content, which is the world edge — a step against
// nothing is not a cliff).
float step_drop(float h_here, float h_there) {
    float both = step(0.5, h_here) * step(0.5, h_there);
    return max(h_here - h_there, 0.0) * both;
}

// Resolve ONE already-fetched source texel all the way to its lit colour:
// category, prop override, elevation shade. Split out so a minifying fragment
// can average several of them — see render_state.
vec3 resolve_texel(vec4 t) {
    vec3 c = fetch_category_color(t.b * 255.0);
    // A collidable prop REPLACES the ground's category colour rather than
    // darkening it: the map draws five categories and a prop is one of them, so
    // "there is a tree here" must not come out as a shade of the soil under it.
    c = mix(c, fetch_category_color(PROP_CATEGORY), step(0.5, t.a * 255.0));

    // Elevation shading, CONTINUOUS and relative to the player. Not banded: the
    // old form compared floor(h / plateau_height) against the player's band, so
    // the boundaries sat at absolute multiples of 4 m in WORLD space. And not
    // linear in the delta, because the deltas that matter are the small ones —
    // the metre step you can walk up versus the cliff you cannot. Gamma below 1
    // is what emphasises them; past the range it clamps so a distant mountain
    // does not run away to white.
    float d = clamp((decode_height(t) - reference_elevation) / max(elevation_shade_range, 0.001), -1.0, 1.0);
    float shaped = sign(d) * pow(abs(d), max(elevation_shade_gamma, 0.001));
    float shade = shaped >= 0.0
        ? mix(1.0, elevation_shade_above, shaped)
        : mix(1.0, elevation_shade_below, -shaped);
    return c * shade;
}

// The poche global is linear and canvas shaders work in sRGB.
vec4 poche_fill() {
    vec3 c = max(poche_color, vec3(0.0));
    return vec4(mix(c * 12.92, 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055, step(0.0031308, c)), 1.0);
}

// One voxel column's colour in a state, premultiplied.
vec4 shade_column(ivec2 cell, sampler2D cut_tex, sampler2D cut_expl, float cut_height, float grain) {
    vec4 top = texelFetch(surface_texture, cell, 0);
    float height = decode_height(top);
    if (height < 0.5) {
        return premultiply(void_color);
    }
    vec4 fog = premultiply(fog_color);
    float charted = apply_reveal(texelFetch(exploration_texture, cell, 0).r, grain);
    if (height <= cut_height + 0.5) {
        return mix(fog, vec4(resolve_texel(top), 1.0), charted);
    }
    vec4 poche = poche_fill();
    vec4 inside = texelFetch(cut_tex, cell, 0);
    vec4 inside_color = decode_height(inside) < 0.5 ? poche : vec4(resolve_texel(inside), 1.0);
    float seen = apply_reveal(texelFetch(cut_expl, cell, 0).r, grain);
    return mix(mix(fog, poche, charted), inside_color, seen);
}

// The height a step line may measure in a state: what is DRAWN there, so a line
// can never trace a floor nobody has seen. 0 = nothing to step against. Also
// returns how far the cell is revealed.
float drawn_height(ivec2 cell, sampler2D cut_tex, sampler2D cut_expl, float cut_height, out float reveal) {
    vec4 top = texelFetch(surface_texture, cell, 0);
    if (decode_height(top) <= cut_height + 0.5) {
        reveal = texelFetch(exploration_texture, cell, 0).r;
        return stand_height(top);
    }
    reveal = texelFetch(cut_expl, cell, 0).r;
    return reveal > 0.0 ? stand_height(texelFetch(cut_tex, cell, 0)) : 0.0;
}

// MAGNIFYING fragments take ONE column and stay pixel-crisp. MINIFYING ones
// box-average the columns they actually cover, and they have to: a single tap
// keeps one voxel and discards the rest, and because map_rotation spins the sample
// grid 45° against the axis-aligned voxel grid, that is a moiré that crawls as you
// pan. The aliasing would be baked INTO the render target, so no care at display
// time could remove it.
//
// The average is over RESOLVED COLOURS, never over the texture, which is packed
// INDEX data: averaging category 1 (Stone) and 3 (Road) yields 2, which is Water.
//
// Tap count follows the real footprint, so it is exactly 1 wherever the map is
// magnifying — the detail layer and the HUD minimap pay nothing for this.
const int MAX_MINIFY_TAPS = 4;

// One state, premultiplied. The surface texture is one texel per voxel column, so
// the texel grid IS the voxel grid.
vec4 render_state(vec2 frag_uv, sampler2D cut_tex, sampler2D cut_expl, float cut_height) {
    vec2 uv_centered = (frag_uv - vec2(0.5)) * vec2(view_aspect, 1.0);
    // Rotate the screen offset into world space so map_rotation radians of
    // spin put the desired world direction at the top of the panel.
    float map_cos = cos(map_rotation);
    float map_sin = sin(map_rotation);
    vec2 rot_centered = vec2(
        uv_centered.x * map_cos - uv_centered.y * map_sin,
        uv_centered.x * map_sin + uv_centered.y * map_cos);
    vec2 world_xz = player_world_xz + rot_centered * (view_radius_meters * 2.0);
    vec2 pos = world_xz - world_origin_xz;
    ivec2 size = textureSize(surface_texture, 0);
    ivec2 last = size - 1;

    // Metres (= columns) per output pixel. Must be outside any branch.
    vec2 deriv = vec2(fwidth(pos.x), fwidth(pos.y));
    float mpp = max(deriv.x, deriv.y);
    if (any(lessThan(pos, vec2(0.0))) || any(greaterThan(pos, vec2(size)))) {
        return premultiply(void_color);
    }

    float grain = reveal_grain(world_xz);
    ivec2 cell = clamp(ivec2(floor(pos)), ivec2(0), last);
    int taps = clamp(int(ceil(mpp)), 1, MAX_MINIFY_TAPS);
    vec4 composed;
    if (taps <= 1) {
        composed = shade_column(cell, cut_tex, cut_expl, cut_height, grain);
    } else {
        vec4 sum = vec4(0.0);
        float inv = 1.0 / float(taps);
        for (int j = 0; j < MAX_MINIFY_TAPS; j++) {
            if (j >= taps) { break; }
            for (int i = 0; i < MAX_MINIFY_TAPS; i++) {
                if (i >= taps) { break; }
                vec2 off = ((vec2(float(i), float(j)) + 0.5) * inv - 0.5) * mpp;
                ivec2 tap = clamp(ivec2(floor(pos + off)), ivec2(0), last);
                sum += shade_column(tap, cut_tex, cut_expl, cut_height, grain);
            }
        }
        composed = sum * inv * inv;
    }

    // ---- elevation step lines ----
    // A fragment's fractional position inside its texel is its position inside the
    // metre cell, which is what lets a line be a third of a cell wide. Each edge is
    // tested from the perspective of THIS cell, and only when it is the higher of
    // the pair, so the line lands on the rim of the plateau. A corner takes the
    // largest step of the edges that apply.
    //
    // Past ~1 metre per output pixel there is no cell left to draw an edge inside,
    // so the whole-world overview fades them out on its own.
    float line_fade = 1.0 - smoothstep(step_fade_start_mpp, step_fade_end_mpp, mpp);
    if (line_fade <= 0.0) {
        return composed;
    }
    vec2 cell_frac = fract(pos);
    float reveal_here;
    float unused;
    float h_here = drawn_height(cell, cut_tex, cut_expl, cut_height, reveal_here);
    float h_negx = drawn_height(clamp(cell + ivec2(-1, 0), ivec2(0), last), cut_tex, cut_expl, cut_height, unused);
    float h_posx = drawn_height(clamp(cell + ivec2( 1, 0), ivec2(0), last), cut_tex, cut_expl, cut_height, unused);
    float h_negy = drawn_height(clamp(cell + ivec2(0, -1), ivec2(0), last), cut_tex, cut_expl, cut_height, unused);
    float h_posy = drawn_height(clamp(cell + ivec2(0,  1), ivec2(0), last), cut_tex, cut_expl, cut_height, unused);

    float w = min(step_line_pixels * mpp, step_edge_max_fraction);
    float drop = 0.0;
    drop = max(drop, step_drop(h_here, h_negx) * step(cell_frac.x, w));
    drop = max(drop, step_drop(h_here, h_posx) * step(1.0 - w, cell_frac.x));
    drop = max(drop, step_drop(h_here, h_negy) * step(cell_frac.y, w));
    drop = max(drop, step_drop(h_here, h_posy) * step(1.0 - w, cell_frac.y));

    vec4 step_ink = drop >= 2.5 ? step_ink_3m : (drop >= 1.5 ? step_ink_2m : step_ink_1m);
    // Gated on reveal like the ground under it — a contour in unexplored fog
    // would chart terrain the party has never seen.
    float line_on = step(0.5, drop) * line_fade * apply_reveal(reveal_here, grain);
    return mix(composed, vec4(step_ink.rgb, 1.0), step_ink.a * line_on);
}

void fragment() {
    vec4 color_a = render_state(UV, cut_texture_a, cut_exploration_a, cut_height_a);
    vec4 color_b = render_state(UV, cut_texture_b, cut_exploration_b, cut_height_b);

    // Crossfade between states, then back to the straight alpha canvas_item
    // blending expects.
    vec4 composed = mix(color_a, color_b, state_transition);
    vec4 rgb_out = vec4(composed.rgb / max(composed.a, 0.0001), composed.a);

    // Circular alpha mask — fades to transparent past mask_radius so the
    // square TextureRect reads as a round minimap.
    float dist = length(UV - vec2(0.5));
    float alpha = 1.0 - smoothstep(mask_radius - mask_softness, mask_radius, dist);
    rgb_out.a *= alpha;

    COLOR = rgb_out;
}
