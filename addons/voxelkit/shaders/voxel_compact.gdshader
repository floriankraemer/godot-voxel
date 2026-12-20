// World chunks with VoxelWorld.CompactVertices and baked AO: the look of voxel.gdshader, but the vertex carries only its
// position and one packed CUSTOM0 value; material parameters come from the palette texture. See voxel.gdshaderinc
// (VOXEL_COMPACT) for the vertex streams. Used by ChunkRenderer, not meant for other meshes.
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;

#define VOXEL_COMPACT
#include "res://addons/voxelkit/shaders/voxel.gdshaderinc"
