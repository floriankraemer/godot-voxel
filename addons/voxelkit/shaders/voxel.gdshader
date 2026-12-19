// Shared shader of every voxel mesh (world chunks, bodies, debris, models), with baked AO from COLOR.a.
// The body, vertex streams included, is in voxel.gdshaderinc.
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

#include "res://addons/voxelkit/shaders/voxel.gdshaderinc"
