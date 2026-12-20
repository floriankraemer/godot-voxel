namespace VoxelKit;

/// <summary>
/// <see cref="IIslandWorld"/> over a <see cref="SparseVolume"/> (a streamed world): valid voxels are the box of the resident
/// chunks, coordinates may be negative and far from the origin. Main thread (writer) only.
/// </summary>
public readonly struct SparseIslandWorld : IIslandWorld
{
    private readonly SparseVolume _v;
    private readonly Int3 _min, _max;

    /// <summary>Wraps a volume; the bounds are read now (resident chunks that arrive later are not part of this world).</summary>
    public SparseIslandWorld(SparseVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        _v = volume;
        if (volume.ResidentBounds(out Int3 lo, out Int3 hi)) { _min = lo * Constants.ChunkSize; _max = (hi + Int3.One) * Constants.ChunkSize; }
        else { _min = Int3.Zero; _max = Int3.Zero; }
    }

    /// <inheritdoc/>
    public Int3 Min => _min;
    /// <inheritdoc/>
    public Int3 MaxExclusive => _max;
    /// <inheritdoc/>
    public byte Get(int x, int y, int z) => _v.Get(x, y, z);
    /// <inheritdoc/>
    public void Set(int x, int y, int z, byte id) => _v.Set(x, y, z, id);

    /// <summary>True when the voxel is on a chunk face whose neighbouring chunk is not resident: what lies beyond is unknown.</summary>
    public bool TouchesUnloaded(int x, int y, int z)
    {
        int lx = x & 31, ly = y & 31, lz = z & 31;
        int cx = x >> 5, cy = y >> 5, cz = z >> 5;
        if (lx == 0 && !_v.IsResident(new Int3(cx - 1, cy, cz))) return true;
        if (lx == 31 && !_v.IsResident(new Int3(cx + 1, cy, cz))) return true;
        if (ly == 0 && !_v.IsResident(new Int3(cx, cy - 1, cz))) return true;
        if (ly == 31 && !_v.IsResident(new Int3(cx, cy + 1, cz))) return true;
        if (lz == 0 && !_v.IsResident(new Int3(cx, cy, cz - 1))) return true;
        if (lz == 31 && !_v.IsResident(new Int3(cx, cy, cz + 1))) return true;
        return false;
    }
}

