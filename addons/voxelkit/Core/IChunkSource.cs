namespace VoxelKit;

/// <summary>
/// Advanced. Chunk-coordinate reads the mesher and <see cref="MeshScheduler"/> need, so they can run on something other
/// than a fixed <see cref="VoxelVolume"/> (for example a sparse, streamed chunk store with unbounded and negative chunk
/// coordinates). <see cref="VoxelVolume"/> implements it over its flat arrays.
/// Readers may call it from worker threads while the owner writes: implementations must follow the sequence-lock
/// protocol of <see cref="VoxelVolume"/> (see docs/meshing-core.md): <see cref="ChunkVersion"/> of a chunk is odd while a
/// write that affects its mesh (the chunk or its 1-voxel border) is in progress and changes after every such write.
/// </summary>
public interface IChunkSource
{
    /// <summary>False for chunk coordinates the source never holds; <see cref="MeshScheduler.Request"/> ignores them.
    /// A source with no bounds returns true always.</summary>
    bool ChunkInBounds(Int3 chunk);

    /// <summary>
    /// Reads a chunk as it is right now without locking. Returns its 32 x 32 x 32 id array (index x + 32 * (y + 32 * z)),
    /// or null when the chunk is uniform: then <paramref name="uniform"/> is its id. A chunk the source does not hold is
    /// null and 0 (empty). <paramref name="solid"/> is the number of non-empty voxels (a hint while a write is in progress;
    /// 0 for an empty chunk, 32768 for a chunk of one non-zero id). The array reference must be read before the id.
    /// </summary>
    byte[]? ChunkRaw(Int3 chunk, out byte uniform, out int solid);

    /// <summary>Sequence-lock counter of a chunk (volatile read). 0 for a chunk the source does not hold.</summary>
    uint ChunkVersion(Int3 chunk);

    /// <summary>
    /// Faces of a chunk whose neighbour the mesher must treat as empty whatever the source holds there: bit 0 +X, 1 -X, 2 +Y,
    /// 3 -Y, 4 +Z, 5 -Z. The chunk then gets border walls on those sides (LOD seams, see docs/streaming.md). Part of the
    /// chunk's mesh input: a change must bump <see cref="ChunkVersion"/> like a voxel write. Default 0 (none).
    /// <para>Bit 6 (<see cref="OpenFacesAoSplit"/>) switches the ambient occlusion (baked, and the shader-AO occupancy) to its own border: the
    /// walls stay as given by bits 0 to 5, but AO and occupancy read the real voxels of the neighbours, except on the faces in bits 8 to 13
    /// (same layout as bits 0 to 5), whose border they treat as empty. This lets a chunk be meshed closed (walls on every face) without
    /// changing the AO at its borders.</para>
    /// </summary>
    uint OpenFaces(Int3 chunk) => 0;

    /// <summary>Flag in <see cref="OpenFaces"/>: the AO border mask is in bits 8 to 13 (see there).</summary>
    public const uint OpenFacesAoSplit = 1u << 6;
}
