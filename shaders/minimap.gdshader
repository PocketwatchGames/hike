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
//   B = category in the low 4 bits (indexes tile_lut), climbable sides in the
//       high 4: 1 = +X, 2 = -X, 4 = +Z, 8 = -Z (MinimapData.PackTile)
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
// Ground per output pixel up the surface over ground per pixel across it. The HUD
// minimap squashes the ground the way the camera's tilt does; 1 is top-down.
uniform float view_stretch = 1.0;

// Rotates the world sampling around player_world_xz so a chosen world
// direction lands "up" on screen. 0 = world +X right / +Z down. The HUD minimap
// follows the camera yaw; the world map uses -PI/4, game-north up (WorldMapScreen).
// Turning the sampling is what keeps the output pixels square to the screen.
uniform float map_rotation = 0.0;


// Lowest and highest land this map covers, biased. With a span, brightness runs
// from `below` at the bottom of it to `above` at the top, the same wherever the
// player stands. (0, 0) = shade relative to reference_elevation instead.
uniform vec2 elevation_span = vec2(0.0);

// Relative elevation shading. The signed delta from reference_elevation, in
// metres, normalised to `range` and curved by `gamma` — gamma BELOW 1
// emphasises the small deltas a player can actually act on. `above` / `below`
// are the brightness multipliers the curve reaches at the full range.
uniform float elevation_shade_range : hint_range(1.0, 64.0) = 12.0;
uniform float elevation_shade_gamma : hint_range(0.1, 2.0) = 0.5;
uniform float elevation_shade_above : hint_range(1.0, 2.0) = 1.35;
uniform float elevation_shade_below : hint_range(0.0, 1.0) = 0.6;

// ---- walls ----
// A step of WALL_STEP or more between neighbouring voxels, the least a body can
// neither walk nor mantle up. Two inks: one for a wall with something to climb on
// this side, one for a wall without. Lower steps get no ink, only the shading.
// Measured on stand_height, not the drawn surface. Alpha rides in the colour.
uniform vec4 wall_ink : source_color = vec4(0.0, 0.0, 0.0, 1.0);
uniform vec4 climb_ink : source_color = vec4(0.85, 0.18, 0.1, 1.0);
// The rim, drawn INTO the higher cell. Thickness in OUTPUT pixels, capped as a
// fraction of a cell (1 = may fill it).
uniform float wall_line_pixels : hint_range(0.5, 8.0) = 2.0;
uniform float wall_line_max_fraction : hint_range(0.05, 1.0) = 0.34;
// The face of a wall that looks down the screen, drawn as a band BELOW its edge
// in place of the rim: metres of map per metre of wall, up to the cap, and never
// under one output pixel. 0 = rims on every side. Rotate the map
// with map_rotation, never by rotating the control, or this points the wrong way.
uniform float wall_face_scale : hint_range(0.0, 1.0, 0.01) = 0.0;
uniform float wall_face_max_meters : hint_range(1.0, 8.0) = 3.0;
// Walls fade out between these many world metres per output pixel: past that a
// map is nothing but ink.
uniform float wall_fade_start_mpp : hint_range(0.1, 16.0) = 0.6;
uniform float wall_fade_end_mpp : hint_range(0.1, 16.0) = 1.2;

// Off = ground only: no walls and no props, for a map too wide to find a way with.
uniform bool draw_blockers = true;

// What shows where the map has nothing to draw: void_color where there is no
// content (off the world), fog_color over terrain the
// party has not charted. Alpha 0 leaves that area transparent.
uniform vec4 fog_color : source_color = vec4(0.0, 0.0, 0.0, 1.0);
uniform vec4 void_color : source_color = vec4(0.04, 0.04, 0.06, 1.0);
uniform float mask_radius : hint_range(0.0, 0.7071) = 0.5;
uniform float mask_softness : hint_range(0.0, 0.1) = 0.015;

// EVERY EDGE IS ONE MODEL (noisy_edge, rough_noise.gdshaderinc): a coverage
// ramp from 1 (whole) to 0 (gone) across the edge's width, cut where it passes
// each spot's noise threshold, fading over reveal_noise_softness either side of
// it. Charted ground, a treasure map's disc, a region's border and the fade
// between maps all MULTIPLY into one coverage first, so where two edges meet
// they make one edge rather than two cuts.

// A treasure map's drawing: above 0, the map shows this disc round
// reveal_center_xz — charted or not — in place of the party's chart. Its ramp
// runs from radius - margin to radius + margin. Set by WorldMapScreen; 0
// everywhere else.
uniform vec2 reveal_center_xz = vec2(0.0);
uniform float reveal_radius_meters = 0.0;
uniform float reveal_margin_meters = 0.0;
// A region's map: its ramp runs from the region's own chunk columns to
// region_fade_meters past them. One texel per chunk column from
// world_origin_xz, non-zero = in the region. Set by WorldMapScreen; 0 = none.
uniform sampler2D region_mask : filter_nearest, hint_default_white;
uniform float region_chunk_meters = 16.0;
uniform float region_fade_meters = 0.0;

// Scales the whole map's coverage: 0 = nothing shown. Fading a map through this
// breaks it up with the same noise as every other edge.
uniform float map_reveal : hint_range(0.0, 1.0) = 1.0;

// How much of the noise threshold applies. 0 = every edge is a plain fade along
// its ramp (the HUD minimap).
uniform float reveal_noise_strength : hint_range(0.0, 1.0) = 0.0;
// Size in metres of the largest noise patches. Sampled per output pixel.
uniform float reveal_noise_meters : hint_range(1.0, 32.0) = 4.0;
// Half-width of the alpha fade either side of a spot's threshold, as a share of
// the edge's ramp. Near 0 is a hard pixel edge; 0.5 a plain gradient.
uniform float reveal_noise_softness : hint_range(0.0, 0.5, 0.01) = 0.08;

// The noise threshold for a spot in the world, 0..1.
float reveal_grain(vec2 world_xz) {
    if (reveal_noise_strength <= 0.0) {
        return 0.5;
    }
    return edge_noise(world_xz / reveal_noise_meters);
}

bool drawing_disc() {
    return reveal_radius_meters > 0.0;
}

// The treasure-map disc's coverage ramp at a spot.
float disc_coverage(vec2 world_xz) {
    float d = length(world_xz - reveal_center_xz) - reveal_radius_meters;
    if (reveal_margin_meters <= 0.0) {
        return d <= 0.0 ? 1.0 : 0.0;
    }
    return clamp(0.5 - d / (2.0 * reveal_margin_meters), 0.0, 1.0);
}

// How far a spot is shown. `frame` is the map's own coverage at the spot (disc
// and region, from frame_coverage); `charted` the party's, ignored under a
// drawing_disc().
float apply_reveal(float charted, float grain, float frame) {
    float coverage = (drawing_disc() ? 1.0 : charted) * frame * map_reveal;
    return mix(coverage, noisy_edge(coverage, grain, reveal_noise_softness), reveal_noise_strength);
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

// Metres; heights are whole, so this is "3 or more".
const float WALL_STEP = 2.5;
const int WALL_NONE = 0;
// The higher wins where two share a pixel: a way up is the rarer thing to find.
const int WALL_SHEER = 1;
const int WALL_CLIMB = 2;
// Cells a face march may cross: covers wall_face_max_meters at any angle.
const int MAX_FACE_CELLS = 12;

// Classes a minified pixel votes between: the categories, then these.
const int CLASS_POCHE = 5;
const int CLASS_VOID = 6;
const int CLASS_COUNT = 7;

int tile_byte(vec4 texel) {
    return int(texel.b * 255.0 + 0.5);
}

int category_of(vec4 texel) {
    return tile_byte(texel) & 15;
}

int climb_sides(vec4 texel) {
    return tile_byte(texel) >> 4;
}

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

// The height a BODY meets, which is what the walls are a legend for. Water
// is stored at its free surface, but a body stands or floats one metre into it —
// the convention WalkabilityGrid uses and the mantle is measured against. It
// holds at any depth, because wading and swimming differ in how a body is held
// up, not in where the surface holding it sits. Guarded so a column
// at the very floor of the biased range cannot decay into the 0 no-content
// sentinel.
float stand_height(vec4 texel) {
    float h = decode_height(texel);
    float wet = category_of(texel) == int(WATER_CATEGORY) ? 1.0 : 0.0;
    return max(h - wet * WATER_STAND_DROP, min(h, 1.0));
}

bool has_prop(vec4 texel) {
    return draw_blockers && texel.a > 0.0;
}

// Resolve ONE already-fetched source texel all the way to its lit colour:
// category, prop override, elevation shade.
vec3 resolve_texel(vec4 t) {
    vec3 c = fetch_category_color(float(category_of(t)));
    // A collidable prop REPLACES the ground's category colour rather than
    // darkening it: the map draws five categories and a prop is one of them, so
    // "there is a tree here" must not come out as a shade of the soil under it.
    c = has_prop(t) ? fetch_category_color(PROP_CATEGORY) : c;

    if (elevation_span.y > elevation_span.x) {
        float t01 = clamp((decode_height(t) - elevation_span.x) / (elevation_span.y - elevation_span.x), 0.0, 1.0);
        return c * mix(elevation_shade_below, elevation_shade_above, t01);
    }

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

int drawn_class(vec4 texel) {
    return has_prop(texel) ? int(PROP_CATEGORY) : category_of(texel);
}

// One voxel column's colour in a state, premultiplied, and the class it votes as.
vec4 shade_column(ivec2 cell, sampler2D cut_tex, sampler2D cut_expl, float cut_height, float grain, float frame,
        out int vote) {
    vec4 top = texelFetch(surface_texture, cell, 0);
    float height = decode_height(top);
    if (height < 0.5) {
        vote = CLASS_VOID;
        return premultiply(void_color);
    }
    vec4 fog = premultiply(fog_color);
    float charted = apply_reveal(texelFetch(exploration_texture, cell, 0).r, grain, frame);
    if (height <= cut_height + 0.5) {
        vote = drawn_class(top);
        return mix(fog, vec4(resolve_texel(top), 1.0), charted);
    }
    vec4 poche = poche_fill();
    vec4 inside = texelFetch(cut_tex, cell, 0);
    bool solid = decode_height(inside) < 0.5;
    vec4 inside_color = solid ? poche : vec4(resolve_texel(inside), 1.0);
    float seen = apply_reveal(texelFetch(cut_expl, cell, 0).r, grain, frame);
    vote = solid || seen < 0.5 ? CLASS_POCHE : drawn_class(inside);
    return mix(mix(fog, poche, charted), inside_color, seen);
}

// Whether the cell drawn here is one a prop blocks.
bool is_prop(ivec2 cell, float cut_height) {
    vec4 texel = texelFetch(surface_texture, cell, 0);
    return has_prop(texel) && decode_height(texel) > 0.5 && decode_height(texel) <= cut_height + 0.5;
}

// What a wall may be measured from in a state: the cell that is DRAWN there, so
// ink can never trace a floor nobody has seen. Returns its stand height, 0 =
// nothing to step against. A drawing_disc() map draws every surface wall, and
// apply_reveal cuts the ink to the disc.
float drawn_height(ivec2 cell, sampler2D cut_tex, sampler2D cut_expl, float cut_height,
        out float reveal, out int sides) {
    vec4 texel = texelFetch(surface_texture, cell, 0);
    if (decode_height(texel) <= cut_height + 0.5) {
        reveal = drawing_disc() ? 1.0 : texelFetch(exploration_texture, cell, 0).r;
        sides = climb_sides(texel);
        return stand_height(texel);
    }
    reveal = texelFetch(cut_expl, cell, 0).r;
    texel = texelFetch(cut_tex, cell, 0);
    sides = climb_sides(texel);
    return reveal > 0.0 ? stand_height(texel) : 0.0;
}

// The wall between a cell and a lower neighbour on its `side`. A step against no
// content is the world edge, not a wall.
int wall_kind(float high, int high_sides, float low, int side) {
    if (high < 0.5 || low < 0.5 || high - low < WALL_STEP) {
        return WALL_NONE;
    }
    return (high_sides & side) != 0 ? WALL_CLIMB : WALL_SHEER;
}

// The wall ink at one point of the map (in texels), and how far it is revealed:
// gated on the HIGHER cell's reveal, or it would chart ground nobody has seen.
int wall_at(vec2 pos, float mpp, vec2 screen_down, sampler2D cut_tex, sampler2D cut_expl, float cut_height,
        out float reveal) {
    ivec2 last = textureSize(surface_texture, 0) - 1;
    ivec2 cell = clamp(ivec2(floor(pos)), ivec2(0), last);
    vec2 inside = fract(pos);
    int sides;
    float here = drawn_height(cell, cut_tex, cut_expl, cut_height, reveal, sides);
    bool faces = wall_face_scale > 0.0;

    // Rim. Each edge is tested from THIS cell and only when it is the higher, so
    // the fragment across the boundary draws nothing.
    float width = min(wall_line_pixels * mpp, wall_line_max_fraction);
    int kind = WALL_NONE;
    for (int i = 0; i < 4; i++) {
        ivec2 dir = i < 2 ? ivec2(i == 0 ? 1 : -1, 0) : ivec2(0, i == 2 ? 1 : -1);
        float along = i < 2 ? inside.x : inside.y;
        float to_edge = (i & 1) == 0 ? 1.0 - along : along;
        if (to_edge > width || (faces && dot(vec2(dir), screen_down) > 0.01)) {
            continue;
        }
        float unused_reveal;
        int unused_sides;
        float there = drawn_height(clamp(cell + dir, ivec2(0), last), cut_tex, cut_expl, cut_height,
            unused_reveal, unused_sides);
        kind = max(kind, wall_kind(here, sides, there, 1 << i));
    }
    if (!faces || kind != WALL_NONE) {
        return kind;
    }

    // Face. March up the screen cell by cell (never across a corner, where two
    // walkable steps would add up to a wall) to the first wall standing over us.
    vec2 up = -screen_down;
    vec2 travel = vec2(abs(up.x) > 0.001 ? 1.0 / abs(up.x) : 1e6, abs(up.y) > 0.001 ? 1.0 / abs(up.y) : 1e6);
    vec2 next = travel * vec2(
        up.x > 0.0 ? 1.0 - inside.x : inside.x,
        up.y > 0.0 ? 1.0 - inside.y : inside.y);
    float reach = max(wall_face_max_meters, mpp);
    float low = here;
    for (int i = 0; i < MAX_FACE_CELLS; i++) {
        bool along_x = next.x < next.y;
        float dist = along_x ? next.x : next.y;
        if (dist > reach) {
            break;
        }
        ivec2 dir = along_x ? ivec2(up.x > 0.0 ? 1 : -1, 0) : ivec2(0, up.y > 0.0 ? 1 : -1);
        next += along_x ? vec2(travel.x, 0.0) : vec2(0.0, travel.y);
        cell += dir;
        if (any(lessThan(cell, ivec2(0))) || any(greaterThan(cell, last))) {
            break;
        }
        float high_reveal;
        float high = drawn_height(cell, cut_tex, cut_expl, cut_height, high_reveal, sides);
        // The side of the higher cell that looks back at us.
        int side = along_x ? (dir.x > 0 ? 2 : 1) : (dir.y > 0 ? 8 : 4);
        kind = wall_kind(high, sides, low, side);
        if (kind != WALL_NONE) {
            float face = max(min((high - low) * wall_face_scale, wall_face_max_meters), mpp);
            reveal = high_reveal;
            return dist <= face ? kind : WALL_NONE;
        }
        low = high;
    }
    return WALL_NONE;
}

// The strongest wall on any side of a cell that this cell is the one to draw: the
// higher cell of a rim, the lower cell under a face.
int cell_wall(ivec2 cell, vec2 screen_down, sampler2D cut_tex, sampler2D cut_expl, float cut_height,
        out float reveal) {
    ivec2 last = textureSize(surface_texture, 0) - 1;
    bool faces = wall_face_scale > 0.0;
    float here_reveal;
    int here_sides;
    float here = drawn_height(cell, cut_tex, cut_expl, cut_height, here_reveal, here_sides);
    int kind = WALL_NONE;
    reveal = 0.0;
    for (int i = 0; i < 4; i++) {
        ivec2 dir = i < 2 ? ivec2(i == 0 ? 1 : -1, 0) : ivec2(0, i == 2 ? 1 : -1);
        float there_reveal;
        int there_sides;
        float there = drawn_height(clamp(cell + dir, ivec2(0), last), cut_tex, cut_expl, cut_height,
            there_reveal, there_sides);
        float down = dot(vec2(dir), screen_down);
        int edge = WALL_NONE;
        float edge_reveal = here_reveal;
        if (!faces || down <= 0.01) {
            edge = wall_kind(here, here_sides, there, 1 << i);
        }
        if (edge == WALL_NONE && faces && down < -0.01) {
            edge = wall_kind(there, there_sides, here, 1 << (i ^ 1));
            edge_reveal = there_reveal;
        }
        if (edge != WALL_NONE && edge_reveal > 0.0 && edge >= kind) {
            reveal = edge > kind ? edge_reveal : max(reveal, edge_reveal);
            kind = edge;
        }
    }
    return kind;
}

// MAGNIFYING fragments take ONE column and stay pixel-crisp. MINIFYING ones tap the
// columns they cover and take a VOTE: the commonest class wins and only its own
// taps are averaged, so a pixel is always one of the map's colours and never a
// blend of two.
//
// BLOCKERS (walls, and props in the way) are never voted on and never left to where
// a tap lands. Every cell's centre falls in exactly one output pixel, and that pixel
// draws the cell's blocker, so none can slip between pixels.
const int MAX_MINIFY_TAPS = 4;
// Finer than this many metres per pixel, the pixel's own centre already visits every
// cell (a pixel's diagonal is under a cell's width).
const float BLOCKER_SCAN_MPP = 0.7;
// Cells out from the pixel's own that the scan may reach: covers wall_fade_end_mpp 4.
const int MAX_BLOCKER_REACH = 4;
// Metres per pixel past a whole tap count before another tap is taken, so a map
// drawn at about a voxel per pixel stays single-tap.
const float MINIFY_SLACK = 0.25;

// Chunks either way a region fade may look: covers region_fade_meters 48.
const int MAX_REGION_FADE_CHUNKS = 3;

// The region border's coverage ramp: 1 on the region's chunk columns, 0 at
// region_fade_meters past the nearest one.
float region_coverage(vec2 world_xz) {
    if (region_fade_meters <= 0.0) {
        return 1.0;
    }
    vec2 pos = (world_xz - world_origin_xz) / region_chunk_meters;
    ivec2 home = ivec2(floor(pos));
    ivec2 size = textureSize(region_mask, 0);
    int reach = min(int(ceil(region_fade_meters / region_chunk_meters)), MAX_REGION_FADE_CHUNKS);
    float nearest = region_fade_meters;
    for (int dz = -reach; dz <= reach; dz++) {
        for (int dx = -reach; dx <= reach; dx++) {
            ivec2 chunk = home + ivec2(dx, dz);
            if (any(lessThan(chunk, ivec2(0))) || any(greaterThanEqual(chunk, size))
                    || texelFetch(region_mask, chunk, 0).r <= 0.0) {
                continue;
            }
            vec2 outside = max(max(vec2(chunk) - pos, pos - vec2(chunk + 1)), vec2(0.0));
            nearest = min(nearest, length(outside) * region_chunk_meters);
        }
    }
    return 1.0 - nearest / region_fade_meters;
}

// The world point under a fragment.
vec2 frag_world_xz(vec2 frag_uv) {
    vec2 uv_centered = (frag_uv - vec2(0.5)) * vec2(view_aspect, view_stretch);
    // Rotate the screen offset into world space so map_rotation radians of
    // spin put the desired world direction at the top of the panel.
    float map_cos = cos(map_rotation);
    float map_sin = sin(map_rotation);
    vec2 rot_centered = vec2(
        uv_centered.x * map_cos - uv_centered.y * map_sin,
        uv_centered.x * map_sin + uv_centered.y * map_cos);
    return player_world_xz + rot_centered * (view_radius_meters * 2.0);
}

// One state, premultiplied. The surface texture is one texel per voxel column, so
// the texel grid IS the voxel grid.
vec4 render_state(vec2 frag_uv, sampler2D cut_tex, sampler2D cut_expl, float cut_height) {
    vec2 screen_down = vec2(-sin(map_rotation), cos(map_rotation));
    vec2 world_xz = frag_world_xz(frag_uv);
    vec2 pos = world_xz - world_origin_xz;
    vec2 size = vec2(textureSize(surface_texture, 0));

    // Metres (= columns) per output pixel. Must be outside any branch.
    vec2 pixel_x = dFdx(pos);
    vec2 pixel_y = dFdy(pos);
    float mpp = max(length(pixel_x), length(pixel_y));
    if (any(lessThan(pos, vec2(0.0))) || any(greaterThanEqual(pos, size))) {
        return premultiply(void_color);
    }

    float grain = reveal_grain(world_xz);
    float frame = (drawing_disc() ? disc_coverage(world_xz) : 1.0) * region_coverage(world_xz);
    float wall_fade = draw_blockers ? 1.0 - smoothstep(wall_fade_start_mpp, wall_fade_end_mpp, mpp) : 0.0;
    int taps = clamp(int(ceil(mpp - MINIFY_SLACK)), 1, MAX_MINIFY_TAPS);
    vec4 sums[CLASS_COUNT];
    float votes[CLASS_COUNT];
    for (int i = 0; i < CLASS_COUNT; i++) {
        sums[i] = vec4(0.0);
        votes[i] = 0.0;
    }
    float inv = 1.0 / float(taps);
    for (int j = 0; j < taps; j++) {
        for (int i = 0; i < taps; i++) {
            vec2 off = (vec2(float(i), float(j)) + 0.5) * inv - 0.5;
            vec2 tap = clamp(pos + pixel_x * off.x + pixel_y * off.y, vec2(0.0), size - 0.001);
            int vote;
            vec4 shaded = shade_column(ivec2(floor(tap)), cut_tex, cut_expl, cut_height, grain, frame, vote);
            vote = clamp(vote, 0, CLASS_COUNT - 1);
            sums[vote] += shaded;
            votes[vote] += 1.0;
        }
    }
    int winner = 0;
    for (int i = 1; i < CLASS_COUNT; i++) {
        if (votes[i] > votes[winner]) {
            winner = i;
        }
    }
    vec4 composed = sums[winner] / max(votes[winner], 1.0);
    if (wall_fade <= 0.0) {
        return composed;
    }

    ivec2 last = ivec2(size) - 1;
    ivec2 home = clamp(ivec2(floor(pos)), ivec2(0), last);
    float wall_reveal;
    int wall = wall_at(pos, mpp, screen_down, cut_tex, cut_expl, cut_height, wall_reveal);
    if (wall_reveal <= 0.0) {
        wall = WALL_NONE;
    }
    vec4 prop = vec4(0.0);
    if (mpp > BLOCKER_SCAN_MPP) {
        int reach = min(int(ceil(0.5 * (length(pixel_x) + length(pixel_y)) + 0.5)), MAX_BLOCKER_REACH);
        for (int dz = -reach; dz <= reach; dz++) {
            for (int dx = -reach; dx <= reach; dx++) {
                ivec2 cell = home + ivec2(dx, dz);
                vec2 from_center = vec2(cell) + 0.5 - pos;
                vec2 in_pixel = vec2(
                    dot(from_center, pixel_x) / dot(pixel_x, pixel_x),
                    dot(from_center, pixel_y) / dot(pixel_y, pixel_y));
                // A hair over half, so rounding can't drop a centre on the line.
                if (any(greaterThan(abs(in_pixel), vec2(0.501)))
                        || any(lessThan(cell, ivec2(0))) || any(greaterThan(cell, last))) {
                    continue;
                }
                if (is_prop(cell, cut_height)) {
                    int unused_vote;
                    vec4 shaded = shade_column(cell, cut_tex, cut_expl, cut_height, grain, frame, unused_vote);
                    prop = shaded.a > prop.a ? shaded : prop;
                }
                float reveal;
                int kind = cell_wall(cell, screen_down, cut_tex, cut_expl, cut_height, reveal);
                if (kind > wall || (kind == wall && reveal > wall_reveal)) {
                    wall = kind;
                    wall_reveal = reveal;
                }
            }
        }
    } else if (is_prop(home, cut_height)) {
        prop = composed;
    }
    // An uncharted prop's colour is only the fog.
    composed = mix(composed, prop, prop.a > 0.0 ? wall_fade * prop.a : 0.0);
    if (wall == WALL_NONE) {
        return composed;
    }
    vec4 ink = wall == WALL_CLIMB ? climb_ink : wall_ink;
    return mix(composed, vec4(ink.rgb, 1.0), ink.a * wall_fade * apply_reveal(wall_reveal, grain, frame));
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
