// World chunks in shader-AO mode, shared-material variant (used by ChunkRenderer since the shared AO material change):
// the same look as voxel_shader_ao.gdshader, but the occupancy of every render region lives in one Texture2DArray
// layer and each instance names its layer through the instance uniform region_layer. All regions of a page draw with
// one material, and changes to variation / ao_albedo reach all of them at once. voxel_shader_ao.gdshader is unchanged
// for projects that use it directly. Vertex streams as in voxel.gdshaderinc.
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

uniform float variation : hint_range(0.0, 0.3) = 0.06;
uniform float ao_albedo : hint_range(0.0, 1.0) = 0.25;

// Padded solidity (34 cubed, 1-voxel border) of every chunk of every render region of the page, one bit per voxel.
// Layer region_layer holds the region's texture: for R chunks per region edge it is 5R * 34R wide and 34R high; chunk
// slot (sx, sy, sz), padded voxel (px, py, pz) is bit px % 8 of texel ((sz * 34 + pz) * 5R + sx * 5 + px / 8, sy * 34 + py).
uniform sampler2DArray ao_occupancy : filter_nearest;
instance uniform int region_layer = 0;

varying vec3 v_albedo;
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

int occ_at(ivec3 slot, ivec3 q, int row_texels, int layer) {
	q = clamp(q, ivec3(0), ivec3(33));
	ivec2 tc = ivec2((slot.z * 34 + q.z) * row_texels + slot.x * 5 + (q.x >> 3), slot.y * 34 + q.y);
	int b = int(texelFetch(ao_occupancy, ivec3(tc, layer), 0).r * 255.0 + 0.5);
	return (b >> (q.x & 7)) & 1;
}

float corner_ao(int s1, int s2, int c) {
	return (s1 & s2) != 0 ? 0.4 : 1.0 - 0.2 * float(s1 + s2 + c);
}

float shader_ao(vec3 pos, vec3 nrm, float vs, int layer) {
	int chunks = max(textureSize(ao_occupancy, 0).y / 34, 1);
	int row_texels = 5 * chunks;
	vec3 g = pos / vs;
	ivec3 n = ivec3(round(nrm));
	ivec3 cell = clamp(ivec3(floor(g - nrm * 0.5)), ivec3(0), ivec3(32 * chunks - 1));
	ivec3 slot = cell / 32;
	ivec3 front = cell - slot * 32 + ivec3(1) + n;
	ivec3 t;
	ivec3 b;
	vec2 f;
	if (n.x != 0) { t = ivec3(0, 1, 0); b = ivec3(0, 0, 1); f = g.yz - vec2(cell.yz); }
	else if (n.y != 0) { t = ivec3(1, 0, 0); b = ivec3(0, 0, 1); f = g.xz - vec2(cell.xz); }
	else { t = ivec3(1, 0, 0); b = ivec3(0, 1, 0); f = g.xy - vec2(cell.xy); }
	f = clamp(f, vec2(0.0), vec2(1.0));

	int um = occ_at(slot, front - t, row_texels, layer);
	int up = occ_at(slot, front + t, row_texels, layer);
	int vm = occ_at(slot, front - b, row_texels, layer);
	int vp = occ_at(slot, front + b, row_texels, layer);
	float a00 = corner_ao(um, vm, occ_at(slot, front - t - b, row_texels, layer));
	float a10 = corner_ao(up, vm, occ_at(slot, front + t - b, row_texels, layer));
	float a01 = corner_ao(um, vp, occ_at(slot, front - t + b, row_texels, layer));
	float a11 = corner_ao(up, vp, occ_at(slot, front + t + b, row_texels, layer));
	return mix(mix(a00, a10, f.x), mix(a01, a11, f.x), f.y);
}

void vertex() {
	v_albedo = srgb_to_linear(COLOR.rgb);
	v_pos = VERTEX;
	v_nrm = NORMAL;
	v_mat = vec3(UV.x, UV.y, UV2.x);
	v_vs = max(UV2.y, 0.001);
}

void fragment() {
	vec3 cell = floor((v_pos - v_nrm * (v_vs * 0.5)) / v_vs);
	float h = hash13(cell);
	float shade = 1.0 + (h - 0.5) * variation;
	float tint = (hash13(cell + vec3(17.0, 3.0, 29.0)) - 0.5) * variation * 0.5;
	vec3 albedo = v_albedo * shade * vec3(1.0 + tint, 1.0, 1.0 - tint);
	float ao = shader_ao(v_pos, v_nrm, v_vs, region_layer);
	albedo *= mix(1.0, mix(0.6, 1.0, ao), ao_albedo);

	ALBEDO = albedo;
	ROUGHNESS = clamp(v_mat.y, 0.04, 1.0);
	METALLIC = clamp(v_mat.z, 0.0, 1.0);
	SPECULAR = 0.5;
	EMISSION = v_albedo * v_mat.x;
	AO = ao;
	AO_LIGHT_AFFECT = 0.4;
}
