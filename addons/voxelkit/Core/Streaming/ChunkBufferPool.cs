namespace VoxelKit;

/// <summary>
/// Recycles the big arrays of a streamed world's chunk store: the 32 KB decoded arrays and the <see cref="PackedChunk"/>
/// payloads (4, 8 or 16 KB), so a steady stream of chunks allocates nothing on any thread (every collection stops all of
/// them). Shared by the per-level <see cref="SparseVolume"/>s of one <see cref="ResidencyManager"/>.
///
/// <para><b>Reclaim rule.</b> A buffer that the writer unlinked from the store may still be held by a reader that fetched
/// it just before. It is therefore only <see cref="Retire"/>d (stamped with the current epoch), and reused after
/// <see cref="Reclaim"/> sees that every reader that could have held it has finished: readers that hold buffers across
/// several reads (mesher jobs) announce themselves with <see cref="Enter"/> / <see cref="Exit"/> in a slot of their own;
/// a retired buffer is reused when every announced reader started in a later epoch. Single-read callers (<c>Get</c>,
/// <c>ReadChunk</c>) re-validate after reading instead. The epoch advances once per <see cref="Reclaim"/> (one per Update).
/// Buffers never published to a store (<see cref="ReleaseUnpublished"/>) go straight back.</para>
/// </summary>
internal sealed class ChunkBufferPool
{
    private const int Stride = 8;                       // longs per slot: one cache line each
    private const int MaxFree32K = 2048, MaxFreePacked = 4096;

    private readonly object _lock = new();
    private readonly Stack<byte[]> _free32 = new();
    private readonly Stack<PackedChunk>[] _freePacked = [new(), new(), new(), new(), new()];   // index = bits (1, 2, 4)
    private readonly List<Stack<SparseVolume.Slot>> _freeSlots = [];      // per volume: a stale dirty-stack entry must never name another volume's slot
    private const int MaxFreeSlots = 1 << 17;
    private readonly Stack<SparseVolume.Payload> _freePayloads = new();
    private readonly Stack<SparseVolume.PreparedChunk> _freePrepared = new();
    private readonly Stack<SparseVolume.Table>?[] _freeTables = new Stack<SparseVolume.Table>?[32];       // by log2 of the capacity
    private readonly long[] _slots;
    private long _epoch = 1;
    private object?[] _retObj = new object?[256];       // writer thread only
    private long[] _retStamp = new long[256];
    private int _retCount;
    private long _created32, _createdPacked, _reused32, _reusedPacked;

    public ChunkBufferPool(int readerSlots)
    {
        ReaderSlots = Math.Max(0, readerSlots);
        _slots = new long[Math.Max(1, ReaderSlots) * Stride];
        for (int i = 0; i < _slots.Length; i++) _slots[i] = long.MaxValue;
    }

    /// <summary>Number of reader slots (mesher workers) this pool protects.</summary>
    public int ReaderSlots { get; }

    /// <summary>Buffers retired and not yet reusable.</summary>
    public int RetiredCount => _retCount;
    /// <summary>Counters for tests and diagnostics: buffers allocated and buffers served from the pool.</summary>
    public (long Created32K, long CreatedPacked, long Reused32K, long ReusedPacked) Counters =>
        (Volatile.Read(ref _created32), Volatile.Read(ref _createdPacked), Volatile.Read(ref _reused32), Volatile.Read(ref _reusedPacked));

    /// <summary>A 32768-byte array with undefined contents.</summary>
    public byte[] Rent32K()
    {
        lock (_lock)
        {
            if (_free32.TryPop(out byte[]? a)) { _reused32++; return a; }
            _created32++;
        }
        return GC.AllocateUninitializedArray<byte>(VoxelVolume.ChunkVolume);
    }

    /// <summary>A packed chunk of <paramref name="bits"/> (1, 2 or 4) whose palette is undefined (the caller fills it).</summary>
    public PackedChunk? RentPacked(int bits)
    {
        lock (_lock)
        {
            if (_freePacked[bits].TryPop(out PackedChunk? p)) { _reusedPacked++; return p; }
            _createdPacked++;
        }
        return null;
    }

    /// <summary>A cleared lookup table of exactly <paramref name="capacity"/> (a power of two) entries.</summary>
    public SparseVolume.Table RentTable(int capacity)
    {
        SparseVolume.Table? t = null;
        lock (_lock) _freeTables[System.Numerics.BitOperations.Log2((uint)capacity)]?.TryPop(out t);
        if (t == null) return new SparseVolume.Table(capacity);
        Array.Clear(t.B);
        return t;
    }

    /// <summary>A reset payload object.</summary>
    public SparseVolume.Payload RentPayload()
    {
        SparseVolume.Payload? p;
        lock (_lock) _freePayloads.TryPop(out p);
        if (p == null) return new SparseVolume.Payload();
        p.Reset();
        return p;
    }

    /// <summary>A wrapper for a prepared chunk, or null (the caller allocates).</summary>
    public SparseVolume.PreparedChunk? RentPrepared()
    {
        lock (_lock) { _freePrepared.TryPop(out SparseVolume.PreparedChunk? pc); return pc; }
    }

    public void ReturnPrepared(SparseVolume.PreparedChunk pc)
    {
        lock (_lock) if (_freePrepared.Count < 4096) _freePrepared.Push(pc);
    }

    /// <summary>Registers a volume that recycles slots; returns its owner id.</summary>
    public int RegisterVolume() { lock (_lock) { _freeSlots.Add(new Stack<SparseVolume.Slot>()); return _freeSlots.Count - 1; } }

    /// <summary>A table slot for a chunk (recycled when one is free; a recycled slot is re-initialised).</summary>
    public SparseVolume.Slot RentSlot(int owner, int x, int y, int z, uint version, SparseVolume.Payload payload)
    {
        SparseVolume.Slot? s;
        lock (_lock) _freeSlots[owner].TryPop(out s);
        if (s == null) return new SparseVolume.Slot(x, y, z, version, payload) { Owner = owner };
        s.Reinit(x, y, z, version, payload);
        return s;
    }

    /// <summary>Gives back a buffer that no reader can hold (it was never published).</summary>
    public void ReleaseUnpublished(object? o)
    {
        if (o == null) return;
        lock (_lock)
        {
            if (o is byte[] a) { if (_free32.Count < MaxFree32K) _free32.Push(a); }
            else if (o is PackedChunk pk) { Stack<PackedChunk> st = _freePacked[pk.Bits]; if (st.Count < MaxFreePacked) st.Push(pk); }
            else if (o is SparseVolume.Payload pl) { if (_freePayloads.Count < 1 << 16) _freePayloads.Push(pl); }
        }
    }

    /// <summary>Writer thread: the buffer was unlinked from the store; reuse it once no earlier reader remains.</summary>
    public void Retire(object? o)
    {
        if (o == null) return;
        if (_retCount == _retObj.Length)
        {
            Array.Resize(ref _retObj, _retCount * 2);
            Array.Resize(ref _retStamp, _retCount * 2);
        }
        _retObj[_retCount] = o;
        _retStamp[_retCount++] = Volatile.Read(ref _epoch);
    }

    /// <summary>A reader (slot 0 to ReaderSlots-1) starts reading buffers of the store.</summary>
    public void Enter(int slot)
    {
        Volatile.Write(ref _slots[slot * Stride], Volatile.Read(ref _epoch));
        Interlocked.MemoryBarrier();          // the slot is visible before the first buffer is fetched
    }

    /// <summary>The reader is done with every buffer it fetched since <see cref="Enter"/>.</summary>
    public void Exit(int slot) => Volatile.Write(ref _slots[slot * Stride], long.MaxValue);

    /// <summary>Writer thread: frees retired buffers that no reader can hold, then advances the epoch.</summary>
    public void Reclaim()
    {
        if (_retCount > 0)
        {
            Interlocked.MemoryBarrier();      // unlinks happen before the slots are read
            long min = long.MaxValue;
            for (int i = 0; i < ReaderSlots; i++) min = Math.Min(min, Volatile.Read(ref _slots[i * Stride]));
            int keep = 0;
            lock (_lock)
            {
                for (int i = 0; i < _retCount; i++)
                {
                    object o = _retObj[i]!;
                    if (_retStamp[i] >= min) { _retObj[keep] = o; _retStamp[keep++] = _retStamp[i]; continue; }
                    if (o is byte[] a) { if (_free32.Count < MaxFree32K) _free32.Push(a); }
                    else if (o is SparseVolume.Payload pl) { if (_freePayloads.Count < 1 << 16) _freePayloads.Push(pl); }
                    else if (o is SparseVolume.Table tb)
                    {
                        ref Stack<SparseVolume.Table>? ts = ref _freeTables[System.Numerics.BitOperations.Log2((uint)tb.B.Length)];
                        ts ??= new Stack<SparseVolume.Table>();
                        if (ts.Count < 4) ts.Push(tb);
                    }
                    else if (o is SparseVolume.Slot sl) { Stack<SparseVolume.Slot> fs = _freeSlots[sl.Owner]; if (fs.Count < MaxFreeSlots) fs.Push(sl); }
                    else { var pk = (PackedChunk)o; Stack<PackedChunk> st = _freePacked[pk.Bits]; if (st.Count < MaxFreePacked) st.Push(pk); }
                }
            }
            Array.Clear(_retObj, keep, _retCount - keep);
            _retCount = keep;
        }
        Interlocked.Increment(ref _epoch);
    }
}

/// <summary>Chunk sources whose buffers are recycled hand mesher workers a slot each: see <see cref="ChunkBufferPool"/>.</summary>
internal interface IReadEpochSource
{
    /// <summary>Slots available; 0 when nothing is recycled.</summary>
    int ReadSlots { get; }
    void EnterRead(int slot);
    void ExitRead(int slot);
}
