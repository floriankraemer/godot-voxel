using System.Runtime.CompilerServices;

namespace VoxelKit;

/// <summary>
/// The world: a large box of voxels stored in chunks of <see cref="ChunkSize"/> cubed. A chunk that holds one id
/// everywhere costs no array ("uniform"); the first differing write expands it to a 32 KB array.
///
/// Coordinates: voxel coordinates run from 0 to <see cref="Size"/> - 1. Chunk coordinates run from 0 to
/// <see cref="SizeInChunks"/> - 1; chunk c covers voxels c * 32 to c * 32 + 31.
///
/// Threading: all writes come from one thread at a time (the world builder before the volume is shown, the main thread
/// afterwards). <see cref="Get"/>, <see cref="IsSolid"/> and <see cref="ChunkVersion"/> may be called from any thread
/// while the writer writes; such a read returns the value from before or after a concurrent write, never garbage.
/// Everything else is writer-thread only.
///
/// How mesher threads read without locks (a sequence lock per chunk): every write that changes a voxel raises the
/// <see cref="ChunkVersion"/> of each chunk whose mesh depends on that voxel to an odd value before the data changes
/// and to the next even value afterwards. A reader notes the version, copies what it needs, and reads the version
/// again: when the first value was even and the second is equal, the copy is a consistent picture of the chunk and its
/// 1-voxel border. The writer never waits for a reader and takes no lock.
/// </summary>
public sealed class VoxelVolume : IVoxelAccess, IChunkSource, IVoxelBounds
{
    /// <summary>Voxels per chunk edge.</summary>
    public const int ChunkSize = 32;
    /// <summary>Bytes in one expanded chunk.</summary>
    public const int ChunkVolume = ChunkSize * ChunkSize * ChunkSize;

    private const int Shift = 5;
    private const int LocalMask = ChunkSize - 1;
    private const int MaxChunks = 1 << 24;

    private readonly int _ncx, _ncy, _ncz;
    private readonly int _sx, _sy, _sz;

    // Per chunk, index = cx + _ncx * (cy + _ncy * cz).
    private readonly byte[]?[] _chunks;   // null = uniform; else 32768 voxels, index = x | y << 5 | z << 10
    private readonly byte[] _uniform;     // id of a uniform chunk (meaningless while the array exists)
    private readonly int[] _solid;        // non-empty voxels of an expanded chunk (meaningless while uniform)
    private readonly uint[] _version;     // sequence lock counter, odd while a write is in progress
    private readonly bool[] _dirty;
    private readonly int[] _dirtyStack;
    private int _dirtyCount;
    private int _expanded;

    /// <summary>Creates an empty volume. Each component must be at least 1.</summary>
    public VoxelVolume(Int3 sizeInChunks)
    {
        if (sizeInChunks.X < 1 || sizeInChunks.Y < 1 || sizeInChunks.Z < 1)
            throw new ArgumentOutOfRangeException(nameof(sizeInChunks), "Each component must be at least 1.");
        if (sizeInChunks.Volume > MaxChunks || sizeInChunks.X > MaxChunks || sizeInChunks.Y > MaxChunks || sizeInChunks.Z > MaxChunks)
            throw new ArgumentOutOfRangeException(nameof(sizeInChunks), "Too many chunks.");

        SizeInChunks = sizeInChunks;
        Size = sizeInChunks * ChunkSize;
        _ncx = sizeInChunks.X;
        _ncy = sizeInChunks.Y;
        _ncz = sizeInChunks.Z;
        _sx = Size.X;
        _sy = Size.Y;
        _sz = Size.Z;

        int n = _ncx * _ncy * _ncz;
        _chunks = new byte[n][];
        _uniform = new byte[n];
        _solid = new int[n];
        _version = new uint[n];
        _dirty = new bool[n];
        _dirtyStack = new int[n];
    }

    /// <summary>Size in chunks.</summary>
    public Int3 SizeInChunks { get; }

    /// <inheritdoc/>
    public Int3 Size { get; }
    Int3 IVoxelBounds.Min => Int3.Zero;
    Int3 IVoxelBounds.MaxExclusive => Size;

    /// <summary>Number of chunks that currently hold a 32 KB array (the volume's memory is about this times 32 KB).</summary>
    public int ExpandedChunkCount => _expanded;

    // ---------------------------------------------------------------- single voxels

    /// <inheritdoc/>
    public byte Get(int x, int y, int z)
    {
        if ((uint)x >= (uint)_sx || (uint)y >= (uint)_sy || (uint)z >= (uint)_sz) return 0;
        int ci = (x >> Shift) + _ncx * ((y >> Shift) + _ncy * (z >> Shift));
        byte[]? arr = _chunks[ci];
        return arr != null
            ? arr[(x & LocalMask) | ((y & LocalMask) << 5) | ((z & LocalMask) << 10)]
            : _uniform[ci];
    }

    /// <summary>Raw write. Marks the containing chunk dirty, plus each face, edge or corner neighbour chunk whose
    /// 1-voxel mesh border contains the voxel. Does nothing when the id is unchanged or the coordinate is out of range.</summary>
    public void Set(int x, int y, int z, byte id)
    {
        if ((uint)x >= (uint)_sx || (uint)y >= (uint)_sy || (uint)z >= (uint)_sz) return;
        int ci = (x >> Shift) + _ncx * ((y >> Shift) + _ncy * (z >> Shift));
        int li = (x & LocalMask) | ((y & LocalMask) << 5) | ((z & LocalMask) << 10);
        byte[]? arr = _chunks[ci];
        byte old = arr != null ? arr[li] : _uniform[ci];
        if (old == id) return;

        // Expanding changes no voxel, so it happens outside the write window (and an allocation failure cannot
        // leave a version odd).
        arr ??= Expand(ci);

        // (c + 1) & 30 is zero exactly for local coordinates 0 and 31, the two layers that a neighbour's border sees.
        if ((((x + 1) & 30) != 0) && (((y + 1) & 30) != 0) && (((z + 1) & 30) != 0))
        {
            ref uint ver = ref _version[ci];
            Volatile.Write(ref ver, ver + 1);
            Volatile.Write(ref arr[li], id);
            if (old == 0) _solid[ci]++;
            else if (id == 0) _solid[ci]--;
            Volatile.Write(ref ver, ver + 1);
            if (!_dirty[ci]) PushDirty(ci);
        }
        else
        {
            SetOnBorder(x, y, z, ci, arr, li, old, id);
        }
    }

    private void SetOnBorder(int x, int y, int z, int ci, byte[] arr, int li, byte old, byte id)
    {
        int cx0 = Math.Max((x - 1) >> Shift, 0), cx1 = Math.Min((x + 1) >> Shift, _ncx - 1);
        int cy0 = Math.Max((y - 1) >> Shift, 0), cy1 = Math.Min((y + 1) >> Shift, _ncy - 1);
        int cz0 = Math.Max((z - 1) >> Shift, 0), cz1 = Math.Min((z + 1) >> Shift, _ncz - 1);
        BumpRange(cx0, cy0, cz0, cx1, cy1, cz1);
        Volatile.Write(ref arr[li], id);
        if (old == 0) _solid[ci]++;
        else if (id == 0) _solid[ci]--;
        BumpRange(cx0, cy0, cz0, cx1, cy1, cz1);
        DirtyRange(cx0, cy0, cz0, cx1, cy1, cz1);
    }

    /// <summary>True when the voxel is inside the volume and not empty.</summary>
    public bool IsSolid(int x, int y, int z) => Get(x, y, z) != 0;

    // ---------------------------------------------------------------- bulk writes

    /// <summary>Fills the box [min, maxExclusive) with one id (0 clears). Clamped to the volume. Whole chunks stay or
    /// become uniform, so filling large boxes is cheap. Marks dirty like <see cref="Set"/>.
    /// The rule is applied per chunk: a chunk in which the fill changes nothing marks nothing; otherwise every chunk
    /// whose 1-voxel mesh border reaches the filled part of that chunk is marked.</summary>
    public void FillBox(Int3 min, Int3 maxExclusive, byte id)
    {
        int x0 = Math.Max(min.X, 0), y0 = Math.Max(min.Y, 0), z0 = Math.Max(min.Z, 0);
        int x1 = Math.Min(maxExclusive.X, _sx), y1 = Math.Min(maxExclusive.Y, _sy), z1 = Math.Min(maxExclusive.Z, _sz);
        if (x0 >= x1 || y0 >= y1 || z0 >= z1) return;

        int cx0 = x0 >> Shift, cx1 = (x1 - 1) >> Shift;
        int cy0 = y0 >> Shift, cy1 = (y1 - 1) >> Shift;
        int cz0 = z0 >> Shift, cz1 = (z1 - 1) >> Shift;
        for (int cz = cz0; cz <= cz1; cz++)
        {
            // The part of the box inside this chunk, in voxel coordinates (exclusive upper bounds).
            int pz0 = Math.Max(z0, cz << Shift), pz1 = Math.Min(z1, (cz + 1) << Shift);
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int py0 = Math.Max(y0, cy << Shift), py1 = Math.Min(y1, (cy + 1) << Shift);
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    int px0 = Math.Max(x0, cx << Shift), px1 = Math.Min(x1, (cx + 1) << Shift);
                    int ci = cx + _ncx * (cy + _ncy * cz);
                    int lx0 = px0 & LocalMask, ly0 = py0 & LocalMask, lz0 = pz0 & LocalMask;
                    int lx1 = lx0 + (px1 - px0), ly1 = ly0 + (py1 - py0), lz1 = lz0 + (pz1 - pz0);
                    if (!FillChanges(ci, lx0, ly0, lz0, lx1, ly1, lz1, id)) continue;

                    // One write window per chunk. It covers every chunk whose mesh sees this part: the part grown
                    // by one voxel.
                    int ex0 = Math.Max((px0 - 1) >> Shift, 0), ex1 = Math.Min(px1 >> Shift, _ncx - 1);
                    int ey0 = Math.Max((py0 - 1) >> Shift, 0), ey1 = Math.Min(py1 >> Shift, _ncy - 1);
                    int ez0 = Math.Max((pz0 - 1) >> Shift, 0), ez1 = Math.Min(pz1 >> Shift, _ncz - 1);
                    BumpRange(ex0, ey0, ez0, ex1, ey1, ez1);
                    Thread.MemoryBarrier(); // the plain stores below must not become visible before the odd versions
                    FillPart(ci, lx0, ly0, lz0, lx1, ly1, lz1, id);
                    BumpRange(ex0, ey0, ez0, ex1, ey1, ez1);
                    DirtyRange(ex0, ey0, ez0, ex1, ey1, ez1);
                }
            }
        }
    }

    /// <summary>True when filling the local box of a chunk with <paramref name="id"/> would change a voxel.</summary>
    private bool FillChanges(int ci, int lx0, int ly0, int lz0, int lx1, int ly1, int lz1, byte id)
    {
        byte[]? arr = _chunks[ci];
        if (arr == null) return _uniform[ci] != id;
        if (id == 0 && _solid[ci] == 0) return false;
        int w = lx1 - lx0;
        if (w == ChunkSize && ly1 - ly0 == ChunkSize && lz1 - lz0 == ChunkSize)
            return arr.AsSpan().IndexOfAnyExcept(id) >= 0;
        for (int z = lz0; z < lz1; z++)
        for (int y = ly0; y < ly1; y++)
            if (arr.AsSpan(lx0 | (y << 5) | (z << 10), w).IndexOfAnyExcept(id) >= 0) return true;
        return false;
    }

    private void FillPart(int ci, int lx0, int ly0, int lz0, int lx1, int ly1, int lz1, byte id)
    {
        int w = lx1 - lx0;
        if (w == ChunkSize && ly1 - ly0 == ChunkSize && lz1 - lz0 == ChunkSize)
        {
            MakeUniform(ci, id);
            return;
        }

        byte[] arr = _chunks[ci] ?? Expand(ci);
        int delta = 0;
        int add = id != 0 ? w : 0;
        for (int z = lz0; z < lz1; z++)
        {
            for (int y = ly0; y < ly1; y++)
            {
                Span<byte> row = arr.AsSpan(lx0 | (y << 5) | (z << 10), w);
                delta += add - (w - row.Count((byte)0));
                row.Fill(id);
            }
        }
        _solid[ci] += delta;
    }

    // ---------------------------------------------------------------- dirty set

    /// <summary>Takes one chunk out of the dirty set. A chunk written many times since the last dequeue appears once.
    /// Order is unspecified. Returns false when the set is empty.</summary>
    public bool TryDequeueDirty(out Int3 chunk)
    {
        if (_dirtyCount == 0)
        {
            chunk = default;
            return false;
        }
        int ci = _dirtyStack[--_dirtyCount];
        _dirty[ci] = false;
        chunk = ChunkCoord(ci);
        return true;
    }

    /// <summary>Number of chunks waiting in the dirty set.</summary>
    public int DirtyCount => _dirtyCount;

    /// <summary>Empties the dirty set without reporting it. Called after a world build or cache load, before the first
    /// full mesh pass, which walks <see cref="NonEmptyChunks"/> instead.
    /// Also releases the array of every chunk in the set that turned out to hold a single id (see
    /// <see cref="Compact"/>), so a volume built voxel by voxel ends up as small as one built from boxes.</summary>
    public void ClearDirty()
    {
        for (int i = 0; i < _dirtyCount; i++)
        {
            int ci = _dirtyStack[i];
            _dirty[ci] = false;
            TryCollapse(ci);
        }
        _dirtyCount = 0;
    }

    /// <summary>Every chunk that holds at least one non-empty voxel (uniform solid chunks included).</summary>
    public IEnumerable<Int3> NonEmptyChunks()
    {
        int n = _chunks.Length;
        for (int ci = 0; ci < n; ci++)
        {
            bool any = _chunks[ci] != null ? _solid[ci] > 0 : _uniform[ci] != 0;
            if (any) yield return ChunkCoord(ci);
        }
    }

    // ---------------------------------------------------------------- chunks

    /// <summary>True when the chunk coordinate lies inside the volume.</summary>
    public bool ChunkInBounds(Int3 chunk) =>
        (uint)chunk.X < (uint)SizeInChunks.X && (uint)chunk.Y < (uint)SizeInChunks.Y && (uint)chunk.Z < (uint)SizeInChunks.Z;

    /// <summary>A counter that grows by at least one each time any voxel of the chunk, or of its 1-voxel border in a
    /// neighbour chunk, changes. The mesh scheduler stamps results with it to drop stale meshes. Safe from any thread.
    /// The value is odd while such a write is in progress and even otherwise (see the class remarks); it grows by two
    /// per write. A bulk write may also raise it for a chunk it left unchanged. 0 for a chunk outside the volume.</summary>
    public uint ChunkVersion(Int3 chunk) => ChunkInBounds(chunk) ? Volatile.Read(ref _version[IndexOf(chunk)]) : 0u;

    /// <summary>True when the chunk has no array and holds <paramref name="id"/> everywhere (0 for an empty chunk).
    /// A chunk outside the volume counts as uniform empty.</summary>
    public bool IsChunkUniform(Int3 chunk, out byte id)
    {
        id = 0;
        if (!ChunkInBounds(chunk)) return true;
        int ci = IndexOf(chunk);
        if (_chunks[ci] != null) return false;
        id = _uniform[ci];
        return true;
    }

    /// <summary>Number of non-empty voxels in the chunk (0 to 32768). 0 for a chunk outside the volume.</summary>
    public int ChunkSolidCount(Int3 chunk)
    {
        if (!ChunkInBounds(chunk)) return 0;
        int ci = IndexOf(chunk);
        return _chunks[ci] != null ? _solid[ci] : (_uniform[ci] != 0 ? ChunkVolume : 0);
    }

    /// <summary>Copies the chunk's 32768 voxels into <paramref name="destination"/>, index = x + 32 * (y + 32 * z) with
    /// chunk-local coordinates (the same order as <see cref="VoxelGrid.Data"/>). Works for uniform chunks too. Used by cache I/O.</summary>
    public void ReadChunk(Int3 chunk, Span<byte> destination)
    {
        if (!ChunkInBounds(chunk)) throw new ArgumentOutOfRangeException(nameof(chunk));
        if (destination.Length < ChunkVolume) throw new ArgumentException("Destination needs 32768 bytes.", nameof(destination));
        int ci = IndexOf(chunk);
        byte[]? arr = _chunks[ci];
        if (arr != null) arr.AsSpan().CopyTo(destination);
        else destination.Slice(0, ChunkVolume).Fill(_uniform[ci]);
    }

    /// <summary>Replaces the chunk's voxels from a 32768-byte span in the <see cref="ReadChunk"/> order. Collapses to
    /// uniform when all bytes are equal. Marks the chunk and its neighbours dirty. Used by cache I/O.</summary>
    public void WriteChunk(Int3 chunk, ReadOnlySpan<byte> source)
    {
        if (!ChunkInBounds(chunk)) throw new ArgumentOutOfRangeException(nameof(chunk));
        if (source.Length < ChunkVolume) throw new ArgumentException("Source needs 32768 bytes.", nameof(source));
        source = source.Slice(0, ChunkVolume);
        int ci = IndexOf(chunk);
        bool uniform = source.IndexOfAnyExcept(source[0]) < 0;

        NeighbourRange(chunk, out int cx0, out int cy0, out int cz0, out int cx1, out int cy1, out int cz1);
        BumpRange(cx0, cy0, cz0, cx1, cy1, cz1);
        Thread.MemoryBarrier();
        if (uniform)
        {
            MakeUniform(ci, source[0]);
        }
        else
        {
            byte[]? arr = _chunks[ci];
            if (arr != null)
            {
                source.CopyTo(arr);
                _solid[ci] = ChunkVolume - source.Count((byte)0);
            }
            else
            {
                arr = GC.AllocateUninitializedArray<byte>(ChunkVolume);
                source.CopyTo(arr);
                _solid[ci] = ChunkVolume - source.Count((byte)0);
                _expanded++;
                Volatile.Write(ref _chunks[ci], arr);
            }
        }
        BumpRange(cx0, cy0, cz0, cx1, cy1, cz1);
        DirtyRange(cx0, cy0, cz0, cx1, cy1, cz1);
    }

    /// <summary>Makes the chunk uniform with one id. Marks the chunk and its neighbours dirty. Used by cache I/O.</summary>
    public void FillChunk(Int3 chunk, byte id)
    {
        if (!ChunkInBounds(chunk)) throw new ArgumentOutOfRangeException(nameof(chunk));
        int ci = IndexOf(chunk);
        NeighbourRange(chunk, out int cx0, out int cy0, out int cz0, out int cx1, out int cy1, out int cz1);
        BumpRange(cx0, cy0, cz0, cx1, cy1, cz1);
        Thread.MemoryBarrier();
        MakeUniform(ci, id);
        BumpRange(cx0, cy0, cz0, cx1, cy1, cz1);
        DirtyRange(cx0, cy0, cz0, cx1, cy1, cz1);
    }

    /// <summary>
    /// Releases the array of every chunk whose voxels are all equal (all air after carving, or all one material after
    /// a voxel-by-voxel build) and returns how many were released. Changes no voxel, no version and no dirty flag, and
    /// is safe while mesher threads read. Costs a scan of the candidate chunks; call it after building, not per frame.
    /// </summary>
    public int Compact()
    {
        int released = 0;
        for (int ci = 0; ci < _chunks.Length; ci++)
            if (TryCollapse(ci)) released++;
        return released;
    }

    // ---------------------------------------------------------------- internals

    private bool TryCollapse(int ci)
    {
        byte[]? arr = _chunks[ci];
        if (arr == null) return false;
        int solid = _solid[ci];
        if (solid != 0 && solid != ChunkVolume) return false;
        byte first = arr[0];
        if (arr.AsSpan().IndexOfAnyExcept(first) >= 0) return false;
        MakeUniform(ci, first);
        return true;
    }

    /// <summary>Uniform id first, then the array reference: a concurrent reader that still sees the array reads the
    /// old voxels, one that sees null reads the new id.</summary>
    private void MakeUniform(int ci, byte id)
    {
        _uniform[ci] = id;
        if (_chunks[ci] != null)
        {
            _expanded--;
            Volatile.Write(ref _chunks[ci], null);
        }
    }

    /// <summary>Gives a uniform chunk an array with the same contents. The array is complete before it is published.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte[] Expand(int ci)
    {
        byte u = _uniform[ci];
        byte[] arr;
        if (u == 0)
        {
            arr = new byte[ChunkVolume];
            _solid[ci] = 0;
        }
        else
        {
            arr = GC.AllocateUninitializedArray<byte>(ChunkVolume);
            arr.AsSpan().Fill(u);
            _solid[ci] = ChunkVolume;
        }
        _expanded++;
        Volatile.Write(ref _chunks[ci], arr);
        return arr;
    }

    private void NeighbourRange(Int3 c, out int cx0, out int cy0, out int cz0, out int cx1, out int cy1, out int cz1)
    {
        cx0 = Math.Max(c.X - 1, 0); cx1 = Math.Min(c.X + 1, _ncx - 1);
        cy0 = Math.Max(c.Y - 1, 0); cy1 = Math.Min(c.Y + 1, _ncy - 1);
        cz0 = Math.Max(c.Z - 1, 0); cz1 = Math.Min(c.Z + 1, _ncz - 1);
    }

    /// <summary>Adds one to the version of every chunk in the inclusive range (called in pairs around a write).</summary>
    private void BumpRange(int cx0, int cy0, int cz0, int cx1, int cy1, int cz1)
    {
        for (int cz = cz0; cz <= cz1; cz++)
        for (int cy = cy0; cy <= cy1; cy++)
        {
            int row = _ncx * (cy + _ncy * cz);
            for (int cx = cx0; cx <= cx1; cx++)
            {
                ref uint ver = ref _version[row + cx];
                Volatile.Write(ref ver, ver + 1);
            }
        }
    }

    private void DirtyRange(int cx0, int cy0, int cz0, int cx1, int cy1, int cz1)
    {
        for (int cz = cz0; cz <= cz1; cz++)
        for (int cy = cy0; cy <= cy1; cy++)
        {
            int row = _ncx * (cy + _ncy * cz);
            for (int cx = cx0; cx <= cx1; cx++)
                if (!_dirty[row + cx]) PushDirty(row + cx);
        }
    }

    private void PushDirty(int ci)
    {
        _dirty[ci] = true;
        _dirtyStack[_dirtyCount++] = ci;
    }

    private int IndexOf(Int3 c) => c.X + _ncx * (c.Y + _ncy * c.Z);

    private Int3 ChunkCoord(int ci)
    {
        int cx = ci % _ncx;
        int rest = ci / _ncx;
        return new Int3(cx, rest % _ncy, rest / _ncy);
    }

    // ---- lock-free read access for the mesher (same assembly) ----

    /// <summary>Chunk index for in-range chunk coordinates.</summary>
    internal int ChunkIndex(int cx, int cy, int cz) => cx + _ncx * (cy + _ncy * cz);

    /// <summary>Sequence lock counter of a chunk: odd while a write that affects its mesh is in progress.</summary>
    internal uint VersionRaw(int ci) => Volatile.Read(ref _version[ci]);

    /// <summary>Reads a chunk as it is right now: its array, or null and its uniform id. For a chunk outside the
    /// volume: null and 0. The array reference must be read before the id (see <see cref="MakeUniform"/>).</summary>
    internal byte[]? ChunkRaw(int cx, int cy, int cz, out byte uniform)
    {
        if ((uint)cx >= (uint)_ncx || (uint)cy >= (uint)_ncy || (uint)cz >= (uint)_ncz)
        {
            uniform = 0;
            return null;
        }
        int ci = cx + _ncx * (cy + _ncy * cz);
        byte[]? arr = Volatile.Read(ref _chunks[ci]);
        uniform = _uniform[ci];
        return arr;
    }

    /// <summary>As <see cref="ChunkRaw(int, int, int, out byte)"/>, plus the number of non-empty voxels (0 outside
    /// the volume). From another thread the count of an expanded chunk is a hint: it may lag one voxel behind the
    /// array while a write is in progress. A reader that brackets its work with the version of every chunk it
    /// depends on never acts on a wrong count; see <see cref="MesherContext.LoadChunk"/> for why a neighbour's count
    /// is safe too.</summary>
    internal byte[]? ChunkRaw(int cx, int cy, int cz, out byte uniform, out int solid)
    {
        if ((uint)cx >= (uint)_ncx || (uint)cy >= (uint)_ncy || (uint)cz >= (uint)_ncz)
        {
            uniform = 0;
            solid = 0;
            return null;
        }
        int ci = cx + _ncx * (cy + _ncy * cz);
        byte[]? arr = Volatile.Read(ref _chunks[ci]);
        uniform = _uniform[ci];
        solid = arr != null ? _solid[ci] : (uniform != 0 ? ChunkVolume : 0);
        return arr;
    }

    /// <summary><see cref="IChunkSource"/>: a chunk as it is right now. Out of bounds: null, 0, 0.</summary>
    public byte[]? ChunkRaw(Int3 chunk, out byte uniform, out int solid) => ChunkRaw(chunk.X, chunk.Y, chunk.Z, out uniform, out solid);
}
