namespace VoxelKit;

/// <summary>
/// Game-supplied terrain source for streaming worlds. Fills one 32³ chunk at a given level of detail.
/// <para><b>Layout.</b> <c>dst</c> has <see cref="VoxelVolume.ChunkVolume"/> (32768) entries, index
/// <c>x | y &lt;&lt; 5 | z &lt;&lt; 10</c>, the same as a <see cref="VoxelVolume"/> chunk.</para>
/// <para><b>LOD and sample points.</b> At <c>lod</c> L the cell size is <c>s = 2^L</c> voxels. Cell <c>(x,y,z)</c> of
/// chunk <c>c</c> covers world voxels <c>c*32*s + (x,y,z)*s</c> up to <c>+s-1</c> on each axis. Its value is the
/// world function sampled at ONE point, never an average: the cell's min corner plus <c>s/2</c> for L &gt; 0
/// (the cell centre), and the min corner itself (= the voxel) for L = 0. So a coarse cell equals the fine voxel at
/// that sample point, and coarse terrain agrees with fine terrain there.</para>
/// <para><b>Threading.</b> Called concurrently from worker threads. Implementations must be pure and deterministic
/// for <c>(chunk, lod)</c>: no shared mutable state, same bytes every call, any thread, any order.</para>
/// </summary>
public interface IVoxelGenerator
{
    /// <summary>Fills all 32768 ids of <paramref name="chunk"/> at <paramref name="lod"/> (0 = full resolution).
    /// Negative chunk coordinates are valid.</summary>
    void Generate(Int3 chunk, int lod, Span<byte> dst);

    /// <summary>Cheap test for a chunk that is one id throughout (sky, deep rock). Must never return true when
    /// <see cref="Generate"/> would produce anything else; may return false for uniform chunks (conservative).
    /// Default: false.</summary>
    bool TryGetUniform(Int3 chunk, int lod, out byte id)
    {
        id = 0;
        return false;
    }
}
