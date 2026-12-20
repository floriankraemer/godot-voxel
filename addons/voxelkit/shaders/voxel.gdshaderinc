// Body of the voxel shaders (voxel.gdshader and voxel_shader_ao.gdshader). Vertex streams (see Conversions.MakeSurfaceArrays):
//   COLOR  rgb = albedo (sRGB, 0..1), a = baked ambient occlusion (1 = open)
//   UV     x = emission strength, y = roughness
//   UV2    x = metallic, y = voxel edge in metres (model space)
// With VOXEL_SHADER_AO defined, AO comes from ao_occupancy instead of COLOR.a (world chunks in shader-AO mode,
// see ChunkRenderer). VOXEL_SHADER_AO_ARRAY (implies VOXEL_SHADER_AO) reads it from one layer of a Texture2DArray,
// chosen by the instance uniform region_layer, so many regions can share one material (voxel_shader_ao_array.gdshader).
//
// VOXEL_COMPACT (VoxelWorld.CompactVertices, opt-in; voxel_compact.gdshader and voxel_compact_shader_ao_array.gdshader): the
// vertex carries no material data. Streams instead (see RegionSurfaceCompact):
//   VERTEX  region-local metres, on the voxel grid
//   CUSTOM0 RGBA8 unorm (value * 255): r = palette id, g = baked ambient occlusion (255 = open), b = face axis
//           (0..5 = +X, -X, +Y, -Y, +Z, -Z, the normal), a = 0
// Albedo, emission, roughness and metallic come from the uniform voxel_palette (256 x 2, RGBA32F: texel (id, 0) = albedo
// rgb as sRGB 0..1 and emission, texel (id, 1) = roughness and metallic); the voxel edge from the uniform voxel_size.
// Without the define nothing below changes.

#ifdef VOXEL_SHADER_AO_ARRAY
#ifndef VOXEL_SHADER_AO
#define VOXEL_SHADER_AO
#endif
#endif

// Strength of the per-voxel brightness variation (0.05 = plus or minus 2.5 percent).
uniform float variation : hint_range(0.0, 0.3) = 0.06;
// How much of the baked AO also darkens the albedo (the rest goes through the AO channel, which only affects ambient light).
uniform float ao_albedo : hint_range(0.0, 1.0) = 0.25;

varying vec3 v_albedo;
varying float v_ao;
varying vec3 v_pos;
varying vec3 v_nrm;
varying vec3 v_mat;
varying float v_vs;

vec3 srgb_to_linear(vec3 c) {
	return mix(pow((c + vec3(0.055)) / vec3(1.055), vec3(2.4)), c / vec3(12.92), vec3(lessThan(c, vec3(0.04045))));
}

float hash13(vec3 p) {
	p = fract(p * 0.1031);
	p += dot(p, p.zyx + 31.32);
	return fract((p.x + p.y) * p.z);
}

#ifdef VOXEL_SHADER_AO
// Padded solidity (34 cubed, 1-voxel border) of every chunk of the render region, one bit per voxel. For R chunks per
// region edge the texture is 5R * 34R wide and 34R high; chunk slot (sx, sy, sz), padded voxel (px, py, pz) is bit
// px % 8 of texel ((sz * 34 + pz) * 5R + sx * 5 + px / 8, sy * 34 + py). Filled by ChunkRenderer.UpdateAo.
#ifdef VOXEL_SHADER_AO_ARRAY
uniform sampler2DArray ao_occupancy : filter_nearest;
instance uniform int region_layer = 0;
#define VOXEL_OCC_FETCH(tc) texelFetch(ao_occupancy, ivec3(tc, region_layer), 0)
#else
uniform sampler2D ao_occupancy : filter_nearest;
#define VOXEL_OCC_FETCH(tc) texelFetch(ao_occupancy, tc, 0)
#endif

int occ_at(ivec3 slot, ivec3 q, int row_texels) {
	q = clamp(q, ivec3(0), ivec3(33));
	ivec2 tc = ivec2((slot.z * 34 + q.z) * row_texels + slot.x * 5 + (q.x >> 3), slot.y * 34 + q.y);
	int b = int(VOXEL_OCC_FETCH(tc).r * 255.0 + 0.5);
	return (b >> (q.x & 7)) & 1;
}

// Same rule as the mesher's baked AO: both sides solid gives the darkest level, else 3 minus the solid count.
// Level l maps to (102 + 51 l) / 255 = 0.4 + 0.2 l.
float corner_ao(int s1, int s2, int c) {
	return (s1 & s2) != 0 ? 0.4 : 1.0 - 0.2 * float(s1 + s2 + c);
}

// AO at a point of a face, interpolated bilinearly between the four corners of the voxel face it lies on.
// pos is region-local in metres, nrm the face normal, vs the voxel edge.
float shader_ao(vec3 pos, vec3 nrm, float vs) {
	int chunks = max(textureSize(ao_occupancy, 0).y / 34, 1);
	int row_texels = 5 * chunks;
	vec3 g = pos / vs;
	ivec3 n = ivec3(round(nrm));
	// The solid voxel behind the face (half a voxel inwards), kept inside the region against rounding at its edges.
	ivec3 cell = clamp(ivec3(floor(g - nrm * 0.5)), ivec3(0), ivec3(32 * chunks - 1));
	ivec3 slot = cell / 32;
	ivec3 front = cell - slot * 32 + ivec3(1) + n; // padded coordinates of the empty voxel in front of the face
	ivec3 t;
	ivec3 b;
	vec2 f;
	if (n.x != 0) { t = ivec3(0, 1, 0); b = ivec3(0, 0, 1); f = g.yz - vec2(cell.yz); }
	else if (n.y != 0) { t = ivec3(1, 0, 0); b = ivec3(0, 0, 1); f = g.xz - vec2(cell.xz); }
	else { t = ivec3(1, 0, 0); b = ivec3(0, 1, 0); f = g.xy - vec2(cell.xy); }
	f = clamp(f, vec2(0.0), vec2(1.0));

	int um = occ_at(slot, front - t, row_texels);
	int up = occ_at(slot, front + t, row_texels);
	int vm = occ_at(slot, front - b, row_texels);
	int vp = occ_at(slot, front + b, row_texels);
	float a00 = corner_ao(um, vm, occ_at(slot, front - t - b, row_texels));
	float a10 = corner_ao(up, vm, occ_at(slot, front + t - b, row_texels));
	float a01 = corner_ao(um, vp, occ_at(slot, front - t + b, row_texels));
	float a11 = corner_ao(up, vp, occ_at(slot, front + t + b, row_texels));
	return mix(mix(a00, a10, f.x), mix(a01, a11, f.x), f.y);
}
#endif

#ifdef VOXEL_COMPACT
uniform sampler2D voxel_palette : filter_nearest;
uniform float voxel_size = 0.1;

// The six face normals, in the order of the axis code. Must be set (uniforms of array type cannot have defaults):
// ChunkRenderer passes the values the engine's own normal stream decodes to, so that lighting matches the standard
// vertex format to the last bit (they are a few 1e-5 off the exact axes), or the exact axes when it cannot read them.
uniform vec3 voxel_axis_normal[6];

void vertex() {
	ivec3 code = ivec3(CUSTOM0.rgb * 255.0 + 0.5);
	vec4 p0 = texelFetch(voxel_palette, ivec2(code.x, 0), 0);
	vec4 p1 = texelFetch(voxel_palette, ivec2(code.x, 1), 0);
	vec3 n = voxel_axis_normal[clamp(code.z, 0, 5)];
	NORMAL = n;
	v_albedo = srgb_to_linear(p0.rgb);
	v_ao = CUSTOM0.g;
	v_pos = VERTEX;
	v_nrm = n;
	v_mat = vec3(p0.a, p1.r, p1.g);
	v_vs = max(voxel_size, 0.001);
}
#else
void vertex() {
	v_albedo = srgb_to_linear(COLOR.rgb);
	v_ao = COLOR.a;
	v_pos = VERTEX;
	v_nrm = NORMAL;
	v_mat = vec3(UV.x, UV.y, UV2.x);
	v_vs = max(UV2.y, 0.001);
}
#endif

void fragment() {
	// The voxel this fragment belongs to: step half a voxel inwards from the face so that fragments on a face
	// land in the solid voxel behind it, whatever the interpolation noise.
	vec3 cell = floor((v_pos - v_nrm * (v_vs * 0.5)) / v_vs);
	float h = hash13(cell);
	float shade = 1.0 + (h - 0.5) * variation;
	float tint = (hash13(cell + vec3(17.0, 3.0, 29.0)) - 0.5) * variation * 0.5;
	vec3 albedo = v_albedo * shade * vec3(1.0 + tint, 1.0, 1.0 - tint);
#ifdef VOXEL_SHADER_AO
	float ao = shader_ao(v_pos, v_nrm, v_vs);
#else
	float ao = v_ao;
#endif
	albedo *= mix(1.0, mix(0.6, 1.0, ao), ao_albedo);

	ALBEDO = albedo;
	ROUGHNESS = clamp(v_mat.y, 0.04, 1.0);
	METALLIC = clamp(v_mat.z, 0.0, 1.0);
	SPECULAR = 0.5;
	EMISSION = v_albedo * v_mat.x;
	AO = ao;
	AO_LIGHT_AFFECT = 0.4;
}
