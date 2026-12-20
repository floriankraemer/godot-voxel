// World chunks in shader-AO mode, shared-material variant (used by ChunkRenderer since the shared AO material change):
// the same look as voxel_shader_ao.gdshader, but the occupancy of every render region lives in one Texture2DArray
// layer and each instance names its layer through the instance uniform region_layer. All regions of a page draw with
// one material, and changes to variation / ao_albedo reach all of them at once. voxel_shader_ao.gdshader is unchanged
// for projects that use it directly. Vertex streams as in voxel.gdshaderinc.
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

#define VOXEL_SHADER_AO_ARRAY
#include "res://addons/voxelkit/shaders/voxel.gdshaderinc"
