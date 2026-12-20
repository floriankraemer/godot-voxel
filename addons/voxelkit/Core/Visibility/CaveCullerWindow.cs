namespace VoxelKit;

/// <summary>
/// <see cref="CaveCuller"/> for an unbounded (streamed) world: the same search over a fixed-size window of chunks that follows the
/// viewer, with the connectivity of each chunk asked from a provider instead of stored in a grid for the whole world.
///
/// <see cref="Run"/> centres the window on the viewer's chunk (or on an origin you give), asks the provider for every chunk of the
/// window, and runs <see cref="CaveCuller.Run"/> on that grid: the visibility rules are those of the fixed grid, applied to the
/// window, so on the same data and the same window the result is identical. Chunks outside the window are reported visible.
/// Chunk coordinates are absolute and signed (the window may lie anywhere).
///
/// The provider returns <see cref="ChunkConnectivity.AllConnected"/> for chunks it knows nothing about (not resident, not meshed yet),
/// which keeps the result conservative. Typical provider: <c>residency.Connectivity</c> (see
/// <see cref="ResidencyOptions.Connectivity"/>; rerun when <see cref="ResidencyManager.ConnectivityRevision"/> changes or the viewer
/// changes chunk). Not thread safe. After the first run nothing is allocated, except that a provider made from an
/// <see cref="IChunkSource"/> keeps a cache of computed connectivities.
/// </summary>
public sealed class CaveCullerWindow
{
    private readonly CaveCuller _grid;
    private readonly Func<Int3, ushort> _provider;
    private Int3 _origin;
    private bool _ran;

    /// <summary>Size of the window in chunks.</summary>
    public Int3 SizeInChunks => _grid.SizeInChunks;
    /// <summary>Chunk coordinate of the window's lowest corner at the last <see cref="Run"/>.</summary>
    public Int3 Origin => _origin;
    /// <summary>Chunks the last run reached (inside the window).</summary>
    public int VisibleCount => _grid.VisibleCount;
    /// <summary>The chunk the last run started from.</summary>
    public Int3 LastViewerChunk { get; private set; } = new(int.MinValue, 0, 0);

    /// <param name="sizeInChunks">Window size, for example 17 x 9 x 17 for the LOD-0 box of a default clipmap.</param>
    /// <param name="connectivity">Connectivity of a chunk by absolute chunk coordinate (see <see cref="ChunkConnectivity"/>).</param>
    public CaveCullerWindow(Int3 sizeInChunks, Func<Int3, ushort> connectivity)
    {
        ArgumentNullException.ThrowIfNull(connectivity);
        _grid = new CaveCuller(sizeInChunks);
        _provider = connectivity;
    }

    /// <summary>A window over any chunk source (a <see cref="SparseVolume"/>, a <see cref="VoxelVolume"/>): connectivity is computed from the
    /// voxels with <see cref="ChunkConnectivity.Compute(ReadOnlySpan{byte})"/> and cached per chunk until its version changes.
    /// A chunk the source does not hold counts as <see cref="ChunkConnectivity.AllConnected"/>.</summary>
    public CaveCullerWindow(Int3 sizeInChunks, IChunkSource source) : this(sizeInChunks, new SourceProvider(source).Get) { }

    /// <summary>Runs with the window centred on <paramref name="viewerChunk"/>. Returns the number of visible chunks in the window.</summary>
    public int Run(Int3 viewerChunk)
    {
        Int3 s = _grid.SizeInChunks;
        return Run(viewerChunk, new Int3(viewerChunk.X - s.X / 2, viewerChunk.Y - s.Y / 2, viewerChunk.Z - s.Z / 2));
    }

    /// <summary>Runs with the window's lowest corner at <paramref name="windowOrigin"/> (chunk coordinates).</summary>
    public int Run(Int3 viewerChunk, Int3 windowOrigin)
    {
        _origin = windowOrigin;
        _ran = true;
        LastViewerChunk = viewerChunk;
        Int3 s = _grid.SizeInChunks;
        for (int z = 0; z < s.Z; z++)
            for (int y = 0; y < s.Y; y++)
                for (int x = 0; x < s.X; x++)
                    _grid.SetConnectivity(new Int3(x, y, z), _provider(new Int3(windowOrigin.X + x, windowOrigin.Y + y, windowOrigin.Z + z)));
        return _grid.Run(viewerChunk - windowOrigin);
    }

    /// <summary>True when the chunk was reached by the last <see cref="Run"/>. Chunks outside the window (and before any run) report true.</summary>
    public bool IsVisible(Int3 chunk)
    {
        if (!_ran) return true;
        return _grid.IsVisible(chunk - _origin);
    }

    private sealed class SourceProvider
    {
        private readonly IChunkSource _src;
        private readonly Dictionary<Int3, (uint Version, ushort Conn)> _cache = [];

        public SourceProvider(IChunkSource src) { ArgumentNullException.ThrowIfNull(src); _src = src; }

        public ushort Get(Int3 c)
        {
            uint ver = _src.ChunkVersion(c);
            if (ver == 0) { _cache.Remove(c); return ChunkConnectivity.AllConnected; }
            if ((ver & 1) == 0 && _cache.TryGetValue(c, out var hit) && hit.Version == ver) return hit.Conn;
            byte[]? ids = _src.ChunkRaw(c, out byte uniform, out _);
            ushort conn;
            if (ids == null) conn = uniform == 0 ? ChunkConnectivity.AllConnected : ChunkConnectivity.None;
            else conn = ChunkConnectivity.Compute(ids);
            if ((ver & 1) == 0 && _src.ChunkVersion(c) == ver) _cache[c] = (ver, conn);
            if (_cache.Count > 20000) _cache.Clear();
            return conn;
        }
    }
}
