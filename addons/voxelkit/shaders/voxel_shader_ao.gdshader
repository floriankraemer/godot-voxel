// World chunks in shader-AO mode (VoxelWorld.ShaderAo): as voxel.gdshader, but ambient occlusion is computed per
// fragment from the region's occupancy texture instead of read from COLOR.a. Body in voxel.gdshaderinc.
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

#define VOXEL_SHADER_AO
#include "res://addons/voxelkit/shaders/voxel.gdshaderinc"
