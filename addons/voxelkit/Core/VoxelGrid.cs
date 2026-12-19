namespace VoxelKit;

/// <summary>
/// A small dense box of voxels: one model part, one prop, one piece of debris.
/// Not thread-safe; use from one thread at a time.
/// </summary>
public sealed class VoxelGrid : IVoxelAccess
{
    private readonly byte[] _data;
    private int _solid;

    /// <summary>Creates an empty grid. Each dimension must be at least 1.</summary>
    public VoxelGrid(int sx, int sy, int sz)
    {
        if (sx < 1 || sy < 1 || sz < 1) throw new ArgumentOutOfRangeException(nameof(sx), "Grid dimensions must be at least 1.");
        Size = new Int3(sx, sy, sz);
        _data = new byte[sx * sy * sz];
    }

    /// <inheritdoc/>
    public Int3 Size { get; }

    /// <summary>
    /// The raw voxels. Index = x + Size.X * (y + Size.Y * z).
    /// Writing through this span bypasses <see cref="SolidCount"/>: call <see cref="RecountSolid"/> afterwards.
    /// </summary>
    public Span<byte> Data => _data;

    /// <summary>Number of non-empty voxels. Maintained by <see cref="Set"/>.</summary>
    public int SolidCount => _solid;

    /// <summary>Index into <see cref="Data"/> for an in-range coordinate (no bounds check).</summary>
    public int Index(int x, int y, int z) => x + Size.X * (y + Size.Y * z);

    /// <summary>True when the coordinate lies inside the grid.</summary>
    public bool InBounds(int x, int y, int z) =>
        (uint)x < (uint)Size.X && (uint)y < (uint)Size.Y && (uint)z < (uint)Size.Z;

    /// <inheritdoc/>
    public byte Get(int x, int y, int z) => InBounds(x, y, z) ? _data[Index(x, y, z)] : (byte)0;

    /// <inheritdoc/>
    public void Set(int x, int y, int z, byte id)
    {
        if (!InBounds(x, y, z)) return;
        int i = Index(x, y, z);
        byte old = _data[i];
        if (old == id) return;
        if (old == 0) _solid++;
        else if (id == 0) _solid--;
        _data[i] = id;
    }

    /// <summary>Recomputes <see cref="SolidCount"/> after direct writes to <see cref="Data"/>.</summary>
    public void RecountSolid()
    {
        int n = 0;
        foreach (byte b in _data)
            if (b != 0) n++;
        _solid = n;
    }

    /// <summary>A deep copy.</summary>
    public VoxelGrid Clone()
    {
        var g = new VoxelGrid(Size.X, Size.Y, Size.Z);
        _data.CopyTo(g._data, 0);
        g._solid = _solid;
        return g;
    }
}
