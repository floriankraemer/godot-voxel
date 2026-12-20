// World chunks with VoxelWorld.CompactVertices and shader AO: voxel_shader_ao_array.gdshader with the compact vertex
// streams of voxel_compact.gdshader. See voxel.gdshaderinc (VOXEL_COMPACT, VOXEL_SHADER_AO_ARRAY).
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

#define VOXEL_COMPACT
#define VOXEL_SHADER_AO_ARRAY
#include "res://addons/voxelkit/shaders/voxel.gdshaderinc"
