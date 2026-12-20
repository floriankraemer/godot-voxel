using System.Runtime.CompilerServices;

namespace VoxelKit;

/// <summary>What <see cref="SparseVolume"/> reports for a chunk that is not resident when a mesh reads across a border.</summary>
public enum MissingNeighbor
{
    /// <summary>Empty, like the outside of a <see cref="VoxelVolume"/>. A chunk next to an unloaded one gets border faces
    /// toward it (visible walls at the streaming boundary, rebuilt when the neighbour arrives).</summary>
    Air,
    /// <summary>One solid id. A chunk next to an unloaded one gets no border faces toward it: no wasted geometry at the
    /// streaming boundary. Install uniform-air chunks for sky, or the top of the terrain loses its top faces.</summary>
    Solid,
}

/// <summary>Counts and memory of a <see cref="SparseVolume"/>, from <see cref="SparseVolume.GetStats"/>.</summary>
public readonly record struct SparseVolumeStats(int Resident, int Uniform, int PackedOnly, int Decoded, long PayloadBytes);

/// <summary>
/// One level of a streamed world: an unbounded, sparse set of 32³ chunks addressed by signed chunk coordinates.
/// Chunks come and go through <see cref="InstallChunk"/>, <see cref="InstallUniform"/> and <see cref="EvictChunk"/>;
/// a chunk that is not resident reads as empty (or solid, see <see cref="MissingNeighbor"/>). A later streaming layer
/// creates one per level of detail. Implements <see cref="IChunkSource"/>, so <see cref="MeshScheduler"/> meshes it.
///
/// <para><b>Threading.</b> One writer thread (the main thread) calls everything that changes the volume
/// (<c>Install*</c>, <c>EvictChunk</c>, <see cref="Set"/>, <see cref="TryDequeueDirty"/>, <see cref="TrimDecoded"/>, the
/// enumerations and counts). Any thread may call <see cref="Get"/>, <see cref="ChunkRaw"/>, <see cref="ChunkVersion"/>,
/// <see cref="ChunkInBounds"/> and <see cref="IsResident"/> while the writer writes, without a lock; a read returns the
/// value from before or after a concurrent write, never garbage.</para>
///
/// <para><b>Concurrency design.</b>
/// (1) Lookup: open addressing in a table of <c>Slot</c> references (one per resident chunk; the slot holds the
/// coordinate, so a probe is one pointer read and three integer compares, nothing is boxed). Bucket writes are
/// single reference stores (<see cref="Volatile"/>). Eviction leaves a tombstone or null. When the table grows, the
/// writer builds a new table, fills it, and publishes it with one volatile store; the old table is never touched
/// again, so a reader that holds it sees a consistent, slightly old picture. The picture can lack a chunk installed
/// in the meantime, or still contain a chunk evicted in the meantime; both are caught by (3).
/// (2) Slots are never reused. A slot's data is one immutable-shape <c>Payload</c> object replaced as a whole
/// (uniform id, packed form, or 32 KB array); only the voxels of an array (edits) and the solid count change in place.
/// A decoded array, created by a reader or the writer from the packed form, is published with a compare-exchange into
/// the payload, so all threads end up with one array.
/// (3) Sequence lock, same protocol as <see cref="VoxelVolume"/>: every write raises the version of each resident chunk
/// whose mesh depends on it to an odd value before and the next even value after, and a reader that sees the same even
/// version before and after its copy has a consistent picture. Install and evict write the 3x3x3 neighbourhood; the
/// table change (insert, remove, resize) happens inside that window, so a stale table can never pass the check.
/// (4) Versions are per coordinate and monotonic across evict and reinstall: an evicted chunk's last version is kept in
/// a side table (writer only, capped at <see cref="MaxEvictedVersions"/> entries, beyond which it is cleared and a
/// floor above every dropped version is kept), and a reinstalled slot starts above it. A non-resident chunk reads
/// version 0 (also never equal to the version of a job that started while it was resident, which is at least 2).
/// A mesh result for a chunk that was evicted meanwhile may still be delivered (version 0 before and after); the
/// streaming layer must drop results for non-resident chunks.</para>
///
/// <para><b>Payload.</b> At rest a chunk is a uniform id (no array), or palette + 1/2/4-bit indices
/// (<see cref="PackedChunk"/>, 4 to 16 KB), or, with more than 16 distinct ids, the plain 32 KB array (8 bits).
/// <see cref="ChunkRaw"/> must return a 32 KB array, so a packed chunk is decoded on first read (about 15 to 60 us,
/// see docs/streaming.md) and the array is kept with the chunk; <see cref="TrimDecoded"/> drops arrays that were not
/// read for a while. An edit decodes the chunk and keeps the array until trimmed (the packed form is rebuilt then).
/// Constructed with <c>packed: false</c> everything stays a plain array.</para>
///
/// <para><b>Coordinates.</b> Voxel coordinates are absolute and signed: chunk <c>c</c> covers voxels <c>c * 32</c> to
/// <c>c * 32 + 31</c>, negative included. <see cref="Size"/> is <c>int.MaxValue</c> per axis (the box is unbounded);
/// <see cref="Stamps"/> and <see cref="VoxelEdit"/> clip to the box of the resident chunks (<see cref="IVoxelBounds"/>), negative coordinates included; writes into non-resident chunks are no-ops.
/// The bounds cost one pass over the chunk table per edit call.
/// <see cref="Set"/> on a non-resident chunk does nothing: terrain chunks come from the generator through
/// <c>Install*</c>. <see cref="ResidentBounds"/> gives the box of resident chunks.</para>
/// </summary>
public sealed class SparseVolume : IVoxelAccess, IChunkSource, IReadEpochSource, IVoxelBounds
{
    private const int Shift = 5;
    private const int LocalMask = 31;
    private const int Volume = VoxelVolume.ChunkVolume;

    internal sealed class Payload
    {
        public byte Uniform;            // the id when Decoded and Packed are both null
        public int Solid;               // non-empty voxels (a uniform chunk: 0 or 32768)
        public byte[]? Decoded;         // plain 32 KB array, CAS-published; the truth while non-null
        public PackedChunk? Packed;     // immutable; stale when !PackedValid and Decoded != null
        public bool PackedValid;        // writer only
        public int Touch;               // tick of the last read that used Decoded (benign race)
        public bool Shared;             // a static payload (uniform ids, the evicted marker): never changed, never recycled

        /// <summary>Back to a fresh payload (a recycled one, after no reader can hold it).</summary>
        public void Reset() { Uniform = 0; Solid = 0; Decoded = null; Packed = null; PackedValid = false; Touch = 0; }
    }

    internal sealed class Slot
    {
        public int Owner;               // pooled volumes: which volume's free list the slot returns to
        public int X, Y, Z;             // fixed for the slot's life unless the volume recycles slots through a pool
        public uint Version;            // sequence lock, accessed with Volatile
        public Payload Payload;         // replaced with Volatile.Write
        public bool Dirty;              // writer only
        public byte Why;                // writer only, diagnostics: DirtyWhy bits collected since the chunk was last dequeued
        public bool Dead;               // writer only
        public uint Open;               // IChunkSource.OpenFaces: written by the writer inside a version window, read with Volatile
        public Slot(int x, int y, int z, uint version, Payload payload) { X = x; Y = y; Z = z; Version = version; Payload = payload; }

        /// <summary>Writer thread, pooled volumes: a slot that left the table and passed the reclaim grace starts a new life.</summary>
        public void Reinit(int x, int y, int z, uint version, Payload payload)
        {
            X = x; Y = y; Z = z; Version = version; Payload = payload; Dirty = false; Why = 0; Dead = false; Open = 0;
        }
    }

    private static readonly Payload[] UniformPayloads = new Payload[256];

    /// <summary>The shared payload of a chunk of one id. Never mutated: a write expands to a payload of its own.</summary>
    private static Payload UniformPayload(byte id)
    {
        Payload? p = Volatile.Read(ref UniformPayloads[id]);
        if (p != null) return p;
        var np = new Payload { Uniform = id, Solid = id != 0 ? Volume : 0, Shared = true };
        return Interlocked.CompareExchange(ref UniformPayloads[id], np, null) ?? np;
    }

    internal sealed class Table
    {
        public readonly Slot?[] B;
        public readonly int Mask;
        public Table(int capacity) { B = new Slot?[capacity]; Mask = capacity - 1; }
    }

    private static readonly Slot Tomb = new(int.MinValue, int.MinValue, int.MinValue, 0, new Payload { Shared = true });
    private static readonly Payload EmptyPayload = new() { Shared = true };

    private readonly MissingNeighbor _missing;
    private readonly byte _missingId;
    private readonly bool _packed;
    private readonly int _poolId;
    private readonly ChunkBufferPool? _pool;          // recycled decoded arrays and packed payloads (a ResidencyManager's volumes); null: plain allocation
    private Table _table = new(64);
    private int _count, _tombs;                       // writer only
    private Int3 _bMin, _bMax;                        // writer only: cached inclusive chunk box of the resident chunks, valid when _bValid
    private bool _bValid;
    private int _tick;                                // read by readers (Touch), written by the writer
    private readonly Slot?[] _hood = new Slot?[27];   // writer scratch
    private int _hoodN;

    private readonly Dictionary<Int3, uint> _evicted = new();
    private uint _versionFloor;                       // above every version dropped from _evicted
    private uint _maxVersionSeen;

    private readonly List<Slot> _dirtyStack = new();
    private int _dirtyCount;

    /// <summary>Creates an empty volume.</summary>
    /// <param name="missing">What a read of a non-resident chunk returns (see <see cref="MissingNeighbor"/>).</param>
    /// <param name="packed">True (default): chunks at rest are palette + bit-packed; false: plain arrays only.</param>
    /// <param name="missingSolidId">The id of a non-resident chunk when <paramref name="missing"/> is Solid (non-zero).</param>
    public SparseVolume(MissingNeighbor missing = MissingNeighbor.Air, bool packed = true, byte missingSolidId = 1)
    {
        if (missing == MissingNeighbor.Solid && missingSolidId == 0) throw new ArgumentOutOfRangeException(nameof(missingSolidId));
        _missing = missing;
        _missingId = missing == MissingNeighbor.Solid ? missingSolidId : (byte)0;
        _packed = packed;
    }

    /// <summary>Volume whose arrays are recycled through a pool shared with the other levels (see <see cref="ChunkBufferPool"/>).
    /// Arrays returned by <see cref="ChunkRaw"/> are then only valid until the reader's <see cref="IReadEpochSource.ExitRead"/>.</summary>
    internal SparseVolume(MissingNeighbor missing, bool packed, byte missingSolidId, ChunkBufferPool pool) : this(missing, packed, missingSolidId)
    {
        _pool = pool;
        _poolId = pool.RegisterVolume();
        // a growing dictionary of this size lands on the large object heap and starts a full collection: size it once, small enough not to
        MaxEvictedVersions = 3000;
        _evicted.EnsureCapacity(3000);
    }

    int IReadEpochSource.ReadSlots => _pool?.ReaderSlots ?? 0;
    void IReadEpochSource.EnterRead(int slot) => _pool?.Enter(slot);
    void IReadEpochSource.ExitRead(int slot) => _pool?.Exit(slot);

    private byte[] Rent32K() => _pool != null ? _pool.Rent32K() : GC.AllocateUninitializedArray<byte>(Volume);

    /// <summary>Writer thread: the payload was unlinked from the store; its arrays go back to the pool once no reader holds them.</summary>
    private void RetirePayload(Payload p)
    {
        if (_pool == null) return;
        _pool.Retire(p.Decoded);
        _pool.Retire(p.Packed);
        if (!p.Shared) _pool.Retire(p);
    }

    /// <summary>Largest number of evicted coordinates whose last version is remembered individually.</summary>
    public int MaxEvictedVersions { get; set; } = 1 << 16;

    /// <summary>Unbounded: <c>int.MaxValue</c> on each axis. Valid voxel coordinates are all signed ints (see the class remarks).</summary>
    public Int3 Size => new(int.MaxValue, int.MaxValue, int.MaxValue);

    /// <summary>Lowest voxel of the box of resident chunks (writer thread). With no resident chunk the box is empty.</summary>
    Int3 IVoxelBounds.Min => ResidentBounds(out Int3 lo, out _) ? lo * Constants.ChunkSize : Int3.Zero;
    /// <summary>One past the highest voxel of the box of resident chunks (writer thread).</summary>
    Int3 IVoxelBounds.MaxExclusive => ResidentBounds(out _, out Int3 hi) ? (hi + Int3.One) * Constants.ChunkSize : Int3.Zero;

    /// <summary>The value of a non-resident chunk when meshing.</summary>
    public MissingNeighbor Missing => _missing;

    /// <summary>Number of resident chunks (writer thread).</summary>
    public int ResidentCount => _count;

    // ================================================================ lookup

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Hash(int x, int y, int z)
    {
        uint h = (uint)x * 0x9E3779B1u + (uint)y * 0x85EBCA77u + (uint)z * 0xC2B2AE3Du;
        h ^= h >> 15;
        h *= 0x2C1B3C6Du;
        h ^= h >> 12;
        return (int)h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Slot? Find(Table t, int x, int y, int z)
    {
        Slot?[] b = t.B;
        int mask = t.Mask;
        int i = Hash(x, y, z) & mask;
        while (true)
        {
            Slot? s = Volatile.Read(ref b[i]);
            if (s == null) return null;
            if (s.X == x && s.Y == y && s.Z == z) return s;
            i = (i + 1) & mask;
        }
    }

    private Slot? Find(Int3 c) => Find(Volatile.Read(ref _table), c.X, c.Y, c.Z);

    // Writer only: puts a slot that is not in the table yet into it. Grows first when the table is getting full.
    private void Insert(Slot s)
    {
        Table t = _table;
        if ((_count + _tombs + 1) * 4 > t.B.Length * 3) t = Rebuild(Math.Max(64, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)((_count + 1) * 3))));
        Slot?[] b = t.B;
        int i = Hash(s.X, s.Y, s.Z) & t.Mask;
        int firstTomb = -1;
        while (true)
        {
            Slot? o = b[i];
            if (o == null) break;
            if (ReferenceEquals(o, Tomb) && firstTomb < 0) firstTomb = i;
            i = (i + 1) & t.Mask;
        }
        if (firstTomb >= 0) { i = firstTomb; _tombs--; }
        Volatile.Write(ref b[i], s);
        _count++;
        if (_count == 1) { _bMin = _bMax = new Int3(s.X, s.Y, s.Z); _bValid = true; }
        else if (_bValid) { _bMin = Int3.Min(_bMin, new Int3(s.X, s.Y, s.Z)); _bMax = Int3.Max(_bMax, new Int3(s.X, s.Y, s.Z)); }
    }

    private void Remove(Slot s)
    {
        Table t = _table;
        Slot?[] b = t.B;
        int i = Hash(s.X, s.Y, s.Z) & t.Mask;
        while (true)
        {
            Slot? o = b[i];
            if (o == null) return;
            if (ReferenceEquals(o, s)) break;
            i = (i + 1) & t.Mask;
        }
        if (b[(i + 1) & t.Mask] == null) Volatile.Write(ref b[i], null);
        else { Volatile.Write(ref b[i], Tomb); _tombs++; }
        _count--;
        // An evicted chunk on a face of the cached box may have been the last one there: recompute lazily, on the next query.
        if (_bValid && (s.X == _bMin.X || s.X == _bMax.X || s.Y == _bMin.Y || s.Y == _bMax.Y || s.Z == _bMin.Z || s.Z == _bMax.Z)) _bValid = false;
    }

    private Table Rebuild(int capacity)
    {
        Table old = _table;
        Table n = _pool?.RentTable(capacity) ?? new Table(capacity);
        foreach (Slot? s in _table.B)
        {
            if (s == null || ReferenceEquals(s, Tomb)) continue;
            int i = Hash(s.X, s.Y, s.Z) & n.Mask;
            while (n.B[i] != null) i = (i + 1) & n.Mask;
            n.B[i] = s;
        }
        _tombs = 0;
        Volatile.Write(ref _table, n);
        _pool?.Retire(old);       // readers that hold the old table finish on it; it is cleared and reused after they are gone
        return n;
    }

    // ================================================================ IChunkSource (any thread)

    /// <summary>True for a resident chunk. A non-resident chunk is never meshed (<see cref="MeshScheduler.Request"/> ignores it).</summary>
    public bool ChunkInBounds(Int3 chunk) => Find(chunk) != null;

    /// <summary>True when the chunk is resident. Any thread.</summary>
    public bool IsResident(Int3 chunk) => Find(chunk) != null;

    /// <inheritdoc/>
    public uint ChunkVersion(Int3 chunk)
    {
        Slot? s = Find(chunk);
        return s == null ? 0u : Volatile.Read(ref s.Version);
    }

    /// <inheritdoc/>
    public uint OpenFaces(Int3 chunk)
    {
        Slot? s = Find(chunk);
        return s == null ? 0u : Volatile.Read(ref s.Open);
    }

    /// <summary>Sets the faces whose neighbour the mesher treats as empty (<see cref="IChunkSource.OpenFaces"/>); writer thread.
    /// Bumps the chunk's version and, with <paramref name="markDirty"/>, marks it dirty when the mask changes; returns whether it changed.
    /// False for a chunk that is not resident.</summary>
    public bool SetOpenFaces(Int3 chunk, uint mask, bool markDirty = true)
    {
        Slot? s = Find(_table, chunk.X, chunk.Y, chunk.Z);
        if (s == null || s.Open == mask) return false;
        ref uint ver = ref s.Version;
        Volatile.Write(ref ver, ver + 1);
        Volatile.Write(ref s.Open, mask);
        Volatile.Write(ref ver, ver + 1);
        if (markDirty) MarkDirty(s, DirtyOpenFaces);
        return true;
    }

    /// <inheritdoc/>
    public byte[]? ChunkRaw(Int3 chunk, out byte uniform, out int solid)
    {
        Slot? s = Find(Volatile.Read(ref _table), chunk.X, chunk.Y, chunk.Z);
        if (s == null)
        {
            uniform = _missingId;
            solid = _missingId != 0 ? Volume : 0;
            return null;
        }
        Payload p = Volatile.Read(ref s.Payload);
        byte[]? d = Volatile.Read(ref p.Decoded);
        if (d == null)
        {
            PackedChunk? pk = Volatile.Read(ref p.Packed);
            if (pk == null)
            {
                uniform = p.Uniform;
                solid = p.Uniform != 0 ? Volume : 0;
                return null;
            }
            d = Decode(p, pk);
        }
        p.Touch = _tick;
        uniform = 0;
        solid = p.Solid;
        return d;
    }

    private byte[] Decode(Payload p, PackedChunk pk)
    {
        long a0 = StreamingAllocProbe.Begin();
        byte[] arr = Rent32K();
        pk.Decode(arr);
        StreamingAllocProbe.End(AllocKind.DecodeOnRead, a0);
        byte[]? won = Interlocked.CompareExchange(ref p.Decoded, arr, null);
        if (won == null) return arr;
        _pool?.ReleaseUnpublished(arr);       // another thread published first; ours was never visible
        return won;
    }

    // ================================================================ single voxels

    /// <summary>Material id at an absolute voxel coordinate; 0 when the chunk is not resident. Any thread.</summary>
    public byte Get(int x, int y, int z)
    {
        int cx = x >> Shift, cy = y >> Shift, cz = z >> Shift;
        int li = (x & LocalMask) | ((y & LocalMask) << 5) | ((z & LocalMask) << 10);
        while (true)
        {
            Table t = Volatile.Read(ref _table);
            Slot? s = Find(t, cx, cy, cz);
            if (s == null)
            {
                // a recycled table may be cleared for reuse: "absent" only counts if the table was still the live one
                if (_pool == null || ReferenceEquals(t, Volatile.Read(ref _table))) return 0;
                continue;
            }
            Payload p = Volatile.Read(ref s.Payload);
            byte[]? d = Volatile.Read(ref p.Decoded);
            byte v;
            PackedChunk? pk = null;
            if (d != null) v = d[li];
            else
            {
                pk = Volatile.Read(ref p.Packed);
                v = pk == null ? p.Uniform : pk.Get(li);
            }
            if (_pool == null) return v;
            // recycled objects: the value counts only if everything it came from was still linked afterwards (an object is reused only after unlinking)
            Interlocked.MemoryBarrier();
            if (ReferenceEquals(t, Volatile.Read(ref _table)) && s.X == cx && s.Y == cy && s.Z == cz &&
                ReferenceEquals(Volatile.Read(ref s.Payload), p) && ReferenceEquals(Volatile.Read(ref p.Decoded), d) &&
                (d != null || ReferenceEquals(Volatile.Read(ref p.Packed), pk))) return v;
        }
    }

    /// <summary>Raw write at an absolute voxel coordinate (writer thread). Ignored when the chunk is not resident or the id
    /// is unchanged. Bumps the versions and marks dirty the chunk and each neighbour whose 1-voxel border holds the voxel.</summary>
    public void Set(int x, int y, int z, byte id)
    {
        int cx = x >> Shift, cy = y >> Shift, cz = z >> Shift;
        Slot? s = Find(_table, cx, cy, cz);
        if (s == null) return;
        Payload p = s.Payload;
        int li = (x & LocalMask) | ((y & LocalMask) << 5) | ((z & LocalMask) << 10);
        byte old = p.Decoded != null ? p.Decoded[li] : p.Packed != null ? p.Packed.Get(li) : p.Uniform;
        if (old == id) return;

        byte[] arr = EnsureArray(s, ref p);
        if ((((x + 1) & 30) != 0) && (((y + 1) & 30) != 0) && (((z + 1) & 30) != 0))
        {
            ref uint ver = ref s.Version;
            Volatile.Write(ref ver, ver + 1);
            Volatile.Write(ref arr[li], id);
            p.PackedValid = false;
            if (old == 0) p.Solid++;
            else if (id == 0) p.Solid--;
            Volatile.Write(ref ver, ver + 1);
            MarkDirty(s, DirtyEdit);
        }
        else
        {
            GatherRange((x - 1) >> Shift, (y - 1) >> Shift, (z - 1) >> Shift, (x + 1) >> Shift, (y + 1) >> Shift, (z + 1) >> Shift);
            Bump();
            Volatile.Write(ref arr[li], id);
            p.PackedValid = false;
            if (old == 0) p.Solid++;
            else if (id == 0) p.Solid--;
            Bump();
            DirtyHood(DirtyEdit, DirtyEdit, null);
        }
    }

    /// <summary>The slot's payload with a plain array (decoding or expanding first). Changes no voxel.</summary>
    private byte[] EnsureArray(Slot s, ref Payload p)
    {
        byte[]? d = p.Decoded;
        if (d != null) return d;
        if (p.Packed != null) return Decode(p, p.Packed);
        d = Rent32K();
        d.AsSpan().Fill(p.Uniform);
        Payload np = _pool?.RentPayload() ?? new Payload();
        np.Decoded = d; np.Solid = p.Uniform != 0 ? Volume : 0; np.Touch = _tick;
        Volatile.Write(ref s.Payload, np);
        p = np;
        return d;
    }

    // ================================================================ writer API: chunks

    /// <summary>A chunk payload built off the writer thread by <see cref="Prepare"/> and installed by <see cref="InstallPrepared"/>.</summary>
    public sealed class PreparedChunk
    {
        internal Payload P = null!;
        internal bool Pooled;          // wrapper rented from a ChunkBufferPool: returned to it once installed or discarded
        /// <summary>True when the chunk holds one id throughout (then <paramref name="id"/> is that id).</summary>
        public bool IsUniform(out byte id) { id = P.Uniform; return P.Decoded == null && P.Packed == null; }
    }

    /// <summary>Builds the payload of a chunk (uniform detection, palette + bit packing) without touching any volume. Any thread.
    /// <paramref name="data"/> holds 32768 ids as for <see cref="InstallChunk"/>; it is copied or packed before the call returns.</summary>
    public static PreparedChunk Prepare(ReadOnlySpan<byte> data, bool packed = true) => Prepare(data, packed, null);

    /// <summary>As <see cref="Prepare(ReadOnlySpan{byte}, bool)"/>, taking the payload arrays from <paramref name="pool"/>.</summary>
    internal static PreparedChunk Prepare(ReadOnlySpan<byte> data, bool packed, ChunkBufferPool? pool)
    {
        if (data.Length < Volume) throw new ArgumentException("data needs 32768 ids.", nameof(data));
        PreparedChunk? pc = pool?.RentPrepared();
        if (pc == null) return new PreparedChunk { P = MakePayload(data.Slice(0, Volume), packed, pool), Pooled = pool != null };
        pc.P = MakePayload(data.Slice(0, Volume), packed, pool);
        return pc;
    }

    private static Payload MakePayload(ReadOnlySpan<byte> data, bool packed, ChunkBufferPool? pool)
    {
        byte first = data[0];
        if (data.IndexOfAnyExcept(first) < 0) return UniformPayload(first);
        Payload p = pool?.RentPayload() ?? new Payload();
        p.Solid = Volume - data.Count((byte)0);
        PackedChunk? pk = packed ? PackedChunk.TryEncode(data, pool) : null;
        if (pk != null) { p.Packed = pk; p.PackedValid = true; }
        else if (pool != null) { byte[] a = pool.Rent32K(); data.CopyTo(a); p.Decoded = a; }
        else p.Decoded = data.ToArray();
        return p;
    }

    /// <summary>Gives the arrays of a prepared chunk that was never installed back to the pool (any thread).</summary>
    internal void DiscardPrepared(PreparedChunk prepared)
    {
        if (_pool == null) return;
        Payload p = prepared.P;
        _pool.ReleaseUnpublished(p.Decoded);
        _pool.ReleaseUnpublished(p.Packed);
        if (!p.Shared) _pool.ReleaseUnpublished(p);
        if (prepared.Pooled) { prepared.P = null!; _pool.ReturnPrepared(prepared); }
    }

    /// <summary>Installs or replaces a chunk with a payload from <see cref="Prepare"/> (writer thread; the cheap half of
    /// <see cref="InstallChunk"/>). A prepared chunk is installed at most once.</summary>
    public void InstallPrepared(Int3 chunk, PreparedChunk prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        Payload p = prepared.P;
        if (p.Decoded != null || p.Packed != null) p.Touch = _tick;
        Commit(chunk, p);
        if (prepared.Pooled && _pool != null) { prepared.P = null!; _pool.ReturnPrepared(prepared); }
    }

    /// <summary>Makes the lookup table big enough for <paramref name="chunkCount"/> resident chunks now, so growth does not land
    /// on a busy frame (writer thread).</summary>
    public void Reserve(int chunkCount)
    {
        int cap = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(64, chunkCount * 4L / 3 + 1));
        if (cap > _table.B.Length) Rebuild(cap);
    }

    /// <summary>Installs or replaces a chunk (writer thread). <paramref name="data"/> holds 32768 ids, index
    /// x | y &lt;&lt; 5 | z &lt;&lt; 10, as <see cref="IVoxelGenerator.Generate"/> fills it; it is copied (or packed) before the call returns.
    /// A chunk of one id becomes uniform. Bumps the versions of the chunk and its resident neighbours and marks them dirty.</summary>
    public void InstallChunk(Int3 chunk, ReadOnlySpan<byte> data)
    {
        if (data.Length < Volume) throw new ArgumentException("data needs 32768 ids.", nameof(data));
        data = data.Slice(0, Volume);
        Payload p = MakePayload(data, _packed, _pool);
        if (p.Decoded != null || p.Packed != null) p.Touch = _tick;
        Commit(chunk, p);
    }

    /// <summary>Installs or replaces a chunk that holds one id throughout (0 = sky). Writer thread.</summary>
    public void InstallUniform(Int3 chunk, byte id) => Commit(chunk, UniformPayload(id));

    private void Commit(Int3 chunk, Payload p)
    {
        Slot? s = Find(_table, chunk.X, chunk.Y, chunk.Z);
        GatherRange(chunk.X - 1, chunk.Y - 1, chunk.Z - 1, chunk.X + 1, chunk.Y + 1, chunk.Z + 1);
        Bump();
        Thread.MemoryBarrier();
        if (s != null)
        {
            Payload old = s.Payload;
            Volatile.Write(ref s.Payload, p);
            RetirePayload(old);
        }
        else
        {
            uint v0 = StartVersion(chunk);
            s = _pool != null ? _pool.RentSlot(_poolId, chunk.X, chunk.Y, chunk.Z, v0, p) : new Slot(chunk.X, chunk.Y, chunk.Z, v0, p);
            Insert(s);
            _evicted.Remove(chunk);
            if (v0 > _maxVersionSeen) _maxVersionSeen = v0;
            _hood[_hoodN++] = s; // dirty the new chunk too (its own version is already even)
            DirtyHood(DirtySelfInstall, DirtyNeighbourInstall, s);
            Bump(_hoodN - 1);
            return;
        }
        Bump();
        DirtyHood(DirtySelfInstall, DirtyNeighbourInstall, s);
    }

    /// <summary>Removes a chunk (writer thread). Its last version is remembered so a reinstall continues above it.
    /// Resident neighbours are bumped and marked dirty (their border changed). No-op when not resident.</summary>
    public void EvictChunk(Int3 chunk)
    {
        Slot? s = Find(_table, chunk.X, chunk.Y, chunk.Z);
        if (s == null) return;
        GatherRange(chunk.X - 1, chunk.Y - 1, chunk.Z - 1, chunk.X + 1, chunk.Y + 1, chunk.Z + 1);
        Bump();
        Thread.MemoryBarrier();
        Remove(s);
        s.Dead = true;
        Payload gone = s.Payload;
        Volatile.Write(ref s.Payload, EmptyPayload);
        RetirePayload(gone);
        _pool?.Retire(s);
        if (s.Dirty) { s.Dirty = false; _dirtyCount--; }
        Bump();
        uint v = Volatile.Read(ref s.Version);
        if (v > _maxVersionSeen) _maxVersionSeen = v;
        if (_evicted.Count >= MaxEvictedVersions)
        {
            _versionFloor = Math.Max(_versionFloor, _maxVersionSeen);
            _evicted.Clear();
        }
        _evicted[chunk] = v;
        // the evicted chunk is in the hood (self); do not queue it
        for (int i = 0; i < _hoodN; i++) if (!ReferenceEquals(_hood[i], s)) MarkDirty(_hood[i]!, FaceAdjacent(_hood[i]!, s) ? DirtyNeighbourEvict : DirtyDiagonalEvict);
    }

    private uint StartVersion(Int3 chunk)
    {
        uint v = _versionFloor;
        if (_evicted.TryGetValue(chunk, out uint e) && e > v) v = e;
        return v + 2; // even, above anything a job started before can hold
    }

    // ================================================================ dirty set

    /// <summary>Takes one chunk out of the dirty set (writer thread). A chunk written many times appears once; an evicted
    /// chunk never. Order is unspecified. Returns false when empty.</summary>
    public bool TryDequeueDirty(out Int3 chunk) => TryDequeueDirty(out chunk, out _);

    /// <summary>Diagnostics: why a chunk is in the dirty set (bits, collected until it is dequeued).</summary>
    internal const byte DirtySelfInstall = 1, DirtyNeighbourInstall = 2, DirtyNeighbourEvict = 4, DirtyOpenFaces = 8, DirtyEdit = 16,
        DirtyDiagonalInstall = 32, DirtyDiagonalEvict = 64;      // Neighbour* = a face neighbour, Diagonal* = an edge or corner neighbour

    private static bool FaceAdjacent(Slot a, Slot b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) + Math.Abs(a.Z - b.Z) == 1;

    /// <summary>As <see cref="TryDequeueDirty(out Int3)"/>, also giving the reasons (Dirty* bits) the chunk was marked for.</summary>
    internal bool TryDequeueDirty(out Int3 chunk, out byte why)
    {
        while (_dirtyStack.Count > 0)
        {
            Slot s = _dirtyStack[^1];
            _dirtyStack.RemoveAt(_dirtyStack.Count - 1);
            if (s.Dead || !s.Dirty) continue;
            s.Dirty = false;
            why = s.Why;
            s.Why = 0;
            _dirtyCount--;
            chunk = new Int3(s.X, s.Y, s.Z);
            return true;
        }
        chunk = default;
        why = 0;
        return false;
    }

    /// <summary>Number of resident chunks waiting in the dirty set.</summary>
    public int DirtyCount => _dirtyCount;

    private void MarkDirty(Slot s, byte why)
    {
        if (s.Dead) return;
        s.Why |= why;
        if (s.Dirty) return;
        s.Dirty = true;
        _dirtyCount++;
        _dirtyStack.Add(s);
    }

    /// <summary>Marks the gathered neighbourhood dirty: <paramref name="self"/> (when in it) for <paramref name="whySelf"/>, the others for <paramref name="whyOthers"/>.</summary>
    private void DirtyHood(byte whySelf, byte whyOthers, Slot? self)
    {
        for (int i = 0; i < _hoodN; i++)
        {
            Slot h = _hood[i]!;
            byte why = ReferenceEquals(h, self) ? whySelf : whyOthers;
            if (why == DirtyNeighbourInstall && self != null && !FaceAdjacent(h, self)) why = DirtyDiagonalInstall;
            MarkDirty(h, why);
        }
    }

    // ================================================================ version windows (writer)

    private void GatherRange(int x0, int y0, int z0, int x1, int y1, int z1)
    {
        Table t = _table;
        int n = 0;
        for (int z = z0; z <= z1; z++)
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            Slot? s = Find(t, x, y, z);
            if (s != null) _hood[n++] = s;
        }
        _hoodN = n;
    }

    /// <summary>Adds one to the version of every gathered chunk (called in pairs around a write), or of one entry.</summary>
    private void Bump()
    {
        for (int i = 0; i < _hoodN; i++)
        {
            ref uint ver = ref _hood[i]!.Version;
            Volatile.Write(ref ver, ver + 1);
        }
    }

    private void Bump(int only)
    {
        // used for a freshly inserted slot, whose version needs no window: the neighbours (all but the last) get theirs
        for (int i = 0; i < only; i++)
        {
            ref uint ver = ref _hood[i]!.Version;
            Volatile.Write(ref ver, ver + 1);
        }
    }

    // ================================================================ memory

    /// <summary>
    /// Drops the decoded array of every chunk that was not read for more than <paramref name="maxAgeTicks"/> calls of
    /// this method (writer thread). The packed form is rebuilt first for a chunk that was edited. A chunk that turned out
    /// to be uniform becomes uniform. Safe while meshers read: a reader that holds an array keeps it. Returns the
    /// number of arrays dropped. Does nothing when constructed with <c>packed: false</c>.
    /// </summary>
    public int TrimDecoded(int maxAgeTicks)
    {
        int tick = ++_tick;
        if (!_packed) return 0;
        int dropped = 0;
        foreach (Slot? s in _table.B)
        {
            if (s == null || ReferenceEquals(s, Tomb)) continue;
            Payload p = s.Payload;
            byte[]? d = p.Decoded;
            if (d == null || tick - p.Touch <= maxAgeTicks) continue;
            if (!p.PackedValid)
            {
                if (p.Solid == 0 || p.Solid == Volume)
                {
                    if (d.AsSpan().IndexOfAnyExcept(d[0]) < 0)
                    {
                        Volatile.Write(ref s.Payload, UniformPayload(d[0]));
                        RetirePayload(p);
                        dropped++;
                        continue;
                    }
                }
                PackedChunk? pk = PackedChunk.TryEncode(d, _pool);
                if (pk == null)
                {
                    if (d.AsSpan().IndexOfAnyExcept(d[0]) < 0)
                    {
                        Volatile.Write(ref s.Payload, UniformPayload(d[0]));
                        RetirePayload(p);
                        dropped++;
                    }
                    continue; // more than 16 ids: stays a plain array
                }
                PackedChunk? stale = p.Packed;
                Volatile.Write(ref p.Packed, pk);
                p.PackedValid = true;
                _pool?.Retire(stale);
            }
            Volatile.Write(ref p.Decoded, null);
            _pool?.Retire(d);
            dropped++;
        }
        return dropped;
    }

    /// <summary>Counts and approximate payload bytes (arrays and packed data, without object headers). Writer thread.</summary>
    public SparseVolumeStats GetStats()
    {
        int uniform = 0, packedOnly = 0, decoded = 0;
        long bytes = 0;
        foreach (Slot? s in _table.B)
        {
            if (s == null || ReferenceEquals(s, Tomb)) continue;
            Payload p = s.Payload;
            if (p.Decoded != null) { decoded++; bytes += Volume; }
            else if (p.Packed != null) packedOnly++;
            else uniform++;
            if (p.Packed != null) bytes += p.Packed.ByteSize;
        }
        return new SparseVolumeStats(_count, uniform, packedOnly, decoded, bytes);
    }

    // ================================================================ queries (writer thread)

    /// <summary>Every resident chunk, in no particular order. Do not install or evict while enumerating.</summary>
    public IEnumerable<Int3> ResidentChunks()
    {
        foreach (Slot? s in _table.B)
            if (s != null && !ReferenceEquals(s, Tomb)) yield return new Int3(s.X, s.Y, s.Z);
    }

    /// <summary>Inclusive chunk-coordinate box of the resident chunks; false when there are none.</summary>
    public bool ResidentBounds(out Int3 min, out Int3 max)
    {
        if (_count == 0) { min = new Int3(int.MaxValue, int.MaxValue, int.MaxValue); max = new Int3(int.MinValue, int.MinValue, int.MinValue); return false; }
        if (!_bValid)
        {
            // One pass over the table, only after an eviction took a chunk off a face of the box (installs only grow it).
            Int3 lo = new Int3(int.MaxValue, int.MaxValue, int.MaxValue), hi = new Int3(int.MinValue, int.MinValue, int.MinValue);
            foreach (Slot? s in _table.B)
            {
                if (s == null || ReferenceEquals(s, Tomb)) continue;
                var c = new Int3(s.X, s.Y, s.Z);
                lo = Int3.Min(lo, c);
                hi = Int3.Max(hi, c);
            }
            _bMin = lo; _bMax = hi; _bValid = true;
        }
        min = _bMin; max = _bMax;
        return true;
    }

    /// <summary>True when the resident chunk holds one id throughout; <paramref name="id"/> is that id. False for a
    /// non-resident chunk or a chunk with several ids (an edited chunk that became uniform counts after <see cref="TrimDecoded"/>).</summary>
    public bool IsChunkUniform(Int3 chunk, out byte id)
    {
        id = 0;
        Slot? s = Find(chunk);
        if (s == null) return false;
        Payload p = s.Payload;
        if (p.Decoded != null || p.Packed != null) return false;
        id = p.Uniform;
        return true;
    }

    /// <summary>Number of non-empty voxels of a resident chunk; 0 when not resident.</summary>
    public int ChunkSolidCount(Int3 chunk)
    {
        Slot? s = Find(chunk);
        if (s == null) return 0;
        Payload p = s.Payload;
        return p.Decoded != null || p.Packed != null ? p.Solid : (p.Uniform != 0 ? Volume : 0);
    }

    /// <summary>Copies a resident chunk's 32768 ids (for saving). False when not resident.</summary>
    public bool ReadChunk(Int3 chunk, Span<byte> destination)
    {
        if (destination.Length < Volume) throw new ArgumentException("Destination needs 32768 bytes.", nameof(destination));
        while (true)
        {
            Table t = Volatile.Read(ref _table);
            Slot? s = Find(t, chunk.X, chunk.Y, chunk.Z);
            if (s == null)
            {
                if (_pool == null || ReferenceEquals(t, Volatile.Read(ref _table))) return false;
                continue;
            }
            Payload p = Volatile.Read(ref s.Payload);
            byte[]? d = Volatile.Read(ref p.Decoded);
            PackedChunk? pk = d == null ? Volatile.Read(ref p.Packed) : null;
            if (d != null) d.CopyTo(destination);
            else if (pk != null) pk.Decode(destination);
            else destination.Slice(0, Volume).Fill(p.Uniform);
            if (_pool == null) return true;
            // recycled objects (any thread): the copy counts only if everything it came from was still linked afterwards
            Interlocked.MemoryBarrier();
            if (ReferenceEquals(t, Volatile.Read(ref _table)) && s.X == chunk.X && s.Y == chunk.Y && s.Z == chunk.Z &&
                ReferenceEquals(Volatile.Read(ref s.Payload), p) && ReferenceEquals(Volatile.Read(ref p.Decoded), d) &&
                (d != null || pk == null || ReferenceEquals(Volatile.Read(ref p.Packed), pk))) return true;
        }
    }
}
