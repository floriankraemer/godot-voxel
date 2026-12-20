using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace VoxelKit;

/// <summary>Options for <see cref="ChunkRegionStore"/>.</summary>
public sealed class ChunkRegionStoreOptions
{
    /// <summary>Edge of a region in chunks (1..32). A region file holds up to RegionSize cubed chunks. Default 16.</summary>
    public int RegionSize { get; init; } = 16;
    /// <summary>Region files kept open at once (their indexes stay in memory). Default 16.</summary>
    public int MaxOpenRegions { get; init; } = 16;
    /// <summary>Deflate chunk payloads when that makes them at least 10% smaller. Default true.</summary>
    public bool Deflate { get; init; } = true;
    /// <summary>A region is compacted when more than half of its file is superseded data and that is at least this many bytes. Default 64 KiB.</summary>
    public long CompactMinGarbageBytes { get; init; } = 64 * 1024;
    /// <summary>Called with a message for recoverable problems (corrupt record, torn tail, bad file). May be called from any thread, under the store lock.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// Persistent store for EDITED chunks of a streaming world. Chunks that were never edited are regenerated and never
/// saved. Coordinates are LOD-0 chunk coordinates (signed).
///
/// Files: one per region of RegionSize cubed chunks, <c>r.{x}.{y}.{z}.vkr</c> in the given directory (region = floor
/// division of the chunk coordinate). A file is a 16 byte header (magic "VKR1", int format version, int region size, int
/// reserved) followed by an append-only log of records: 16 byte record header (magic, ushort local chunk index, byte
/// tag, byte 0, uint payload length, uint CRC-32 of the first 12 header bytes plus the payload) and the payload
/// (see <see cref="ChunkRecordCodec"/>). A later record for the same chunk supersedes an earlier one; tag 0xFF is a
/// tombstone (delete). The index is rebuilt at open by walking record headers, so there is no index to keep in sync.
///
/// Thread contract: every public member is safe to call from any thread; one internal lock serialises file access,
/// while encoding, decoding and CRC checks of chunk data run outside it. Save and TryLoad of the same chunk from
/// different threads see either the old or the new data, never a mix.
///
/// Durability: a record is appended with a single positional write, so a crash can only tear the last record of a
/// file; it fails its length or CRC check at the next open and is dropped, all earlier records stay readable.
/// Compaction writes a complete new file as <c>.tmp</c>, flushes it, then atomically replaces the original, so a crash
/// leaves either the old or the new file. <see cref="Flush"/> forces data to disk (fsync); without it data survives a
/// process crash but not necessarily a power loss. A record that fails its CRC on load counts as missing (logged).
/// </summary>
public sealed class ChunkRegionStore : IDisposable
{
    /// <summary>Bumped when the file layout changes.</summary>
    public const int FormatVersion = 1;

    private const uint FileMagic = 0x31524B56;   // "VKR1"
    private const uint RecMagic = 0x4B435256;    // "VRCK"
    private const int FileHeader = 16;
    private const int RecHeader = 16;
    private const byte Tombstone = 0xFF;

    private sealed class Region
    {
        public Int3 Key;
        public string Path = "";
        public SafeFileHandle Handle = null!;
        public long[] Off = null!;      // record start, -1 absent
        public int[] Len = null!;       // payload length
        public long End;                // logical end of the log
        public long Live;               // bytes of live records
        public int LiveCount;
        public long Tick;
    }

    private readonly object _gate = new();
    private readonly string _dir;
    private readonly int _size, _cellCount, _maxOpen;
    private readonly bool _deflate;
    private readonly long _minGarbage;
    private readonly Action<string>? _log;
    private readonly Dictionary<Int3, Region> _open = new();
    private long _tick;
    private bool _disposed;

    /// <summary>Number of compactions performed so far (for tests and diagnostics).</summary>
    public int CompactionCount { get; private set; }

    /// <param name="directory">Absolute path of the directory for region files; created if missing.</param>
    public ChunkRegionStore(string directory, ChunkRegionStoreOptions? options = null)
    {
        options ??= new ChunkRegionStoreOptions();
        if (options.RegionSize < 1 || options.RegionSize > 32) throw new ArgumentOutOfRangeException(nameof(options), "RegionSize must be 1..32");
        if (options.MaxOpenRegions < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxOpenRegions must be >= 1");
        _dir = directory;
        _size = options.RegionSize;
        _cellCount = _size * _size * _size;
        _maxOpen = options.MaxOpenRegions;
        _deflate = options.Deflate;
        _minGarbage = options.CompactMinGarbageBytes;
        _log = options.Log;
        Directory.CreateDirectory(directory);
    }

    /// <summary>Loads the saved chunk into <paramref name="dst"/> (32768 bytes). False when the chunk was never saved,
    /// was deleted, or its record is corrupt (then logged); dst is untouched in that case. Never throws for bad data.</summary>
    public bool TryLoad(Int3 chunk, Span<byte> dst)
    {
        if (dst.Length < VoxelVolume.ChunkVolume) throw new ArgumentException("dst must hold 32768 bytes", nameof(dst));
        byte[] rec;
        int len;
        lock (_gate)
        {
            ThrowIfDisposed();
            var (key, idx) = Locate(chunk);
            Region? r = GetRegion(key, create: false);
            if (r == null || r.Off[idx] < 0) return false;
            len = r.Len[idx];
            rec = new byte[RecHeader + len];
            try
            {
                if (RandomAccess.Read(r.Handle, rec, r.Off[idx]) != rec.Length) { Warn($"{r.Path}: short read for chunk {chunk}"); return false; }
            }
            catch (IOException ex) { Warn($"{r.Path}: read failed for chunk {chunk}: {ex.Message}"); return false; }
        }
        uint crc = Crc32.Update(Crc32.Update(0, rec.AsSpan(0, 12)), rec.AsSpan(RecHeader));
        if (crc != BinaryPrimitives.ReadUInt32LittleEndian(rec.AsSpan(12)))
        {
            Warn($"chunk {chunk}: record CRC mismatch, treated as missing");
            return false;
        }
        Span<byte> tmp = dst.Length == VoxelVolume.ChunkVolume ? dst : dst.Slice(0, VoxelVolume.ChunkVolume);
        if (!ChunkRecordCodec.Decode(rec[6], rec.AsSpan(RecHeader), tmp))
        {
            Warn($"chunk {chunk}: undecodable record, treated as missing");
            return false;
        }
        return true;
    }

    /// <summary>True when a record for the chunk is indexed (its CRC is only checked by <see cref="TryLoad"/>).</summary>
    public bool Contains(Int3 chunk)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var (key, idx) = Locate(chunk);
            Region? r = GetRegion(key, create: false);
            return r != null && r.Off[idx] >= 0;
        }
    }

    /// <summary>Stores the chunk (32768 bytes), replacing any earlier version. Throws IOException when the disk write fails.</summary>
    public void Save(Int3 chunk, ReadOnlySpan<byte> data)
    {
        byte[] payload = ChunkRecordCodec.Encode(data, _deflate, out byte tag);
        var (key, idx) = Locate(chunk);
        byte[] rec = MakeRecord(idx, tag, payload);
        lock (_gate)
        {
            ThrowIfDisposed();
            Region r = GetRegion(key, create: true)!;
            Append(r, idx, rec, payload.Length);
            MaybeCompact(r);
        }
    }

    /// <summary>Removes the chunk (for example an edit that restored the generated state). No-op when absent.</summary>
    public void Delete(Int3 chunk)
    {
        var (key, idx) = Locate(chunk);
        lock (_gate)
        {
            ThrowIfDisposed();
            Region? r = GetRegion(key, create: false);
            if (r == null || r.Off[idx] < 0) return;
            if (r.LiveCount == 1)
            {
                Close(r);
                _open.Remove(key);
                try { File.Delete(r.Path); } catch (IOException ex) { Warn($"{r.Path}: delete failed: {ex.Message}"); }
                return;
            }
            Append(r, idx, MakeRecord(idx, Tombstone, []), 0, tombstone: true);
            MaybeCompact(r);
        }
    }

    /// <summary>Forces everything written so far to disk.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            foreach (var r in _open.Values) RandomAccess.FlushToDisk(r.Handle);
        }
    }

    /// <summary>Flushes and closes all files. Further calls throw <see cref="ObjectDisposedException"/>.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var r in _open.Values)
            {
                try { RandomAccess.FlushToDisk(r.Handle); } catch (IOException) { }
                Close(r);
            }
            _open.Clear();
            _disposed = true;
        }
    }

    // ---- internals (all under _gate) ----

    private void ThrowIfDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(ChunkRegionStore)); }
    private void Warn(string m) => _log?.Invoke(m);

    private (Int3 key, int idx) Locate(Int3 c)
    {
        int s = _size;
        int rx = FloorDiv(c.X, s), ry = FloorDiv(c.Y, s), rz = FloorDiv(c.Z, s);
        int lx = c.X - rx * s, ly = c.Y - ry * s, lz = c.Z - rz * s;
        return (new Int3(rx, ry, rz), lx + s * (ly + s * lz));
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    private static byte[] MakeRecord(int idx, byte tag, byte[] payload)
    {
        byte[] rec = new byte[RecHeader + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(rec, RecMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(4), (ushort)idx);
        rec[6] = tag;
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(8), (uint)payload.Length);
        payload.CopyTo(rec, RecHeader);
        uint crc = Crc32.Update(Crc32.Update(0, rec.AsSpan(0, 12)), payload);
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(12), crc);
        return rec;
    }

    private string PathFor(Int3 k) => System.IO.Path.Combine(_dir, $"r.{k.X}.{k.Y}.{k.Z}.vkr");

    private readonly HashSet<Int3> _absent = [];      // regions known to have no file (under _gate); only this store writes the directory

    private Region? GetRegion(Int3 key, bool create)
    {
        if (_open.TryGetValue(key, out var r)) { r.Tick = ++_tick; return r; }
        string path = PathFor(key);
        if (!create)
        {
            if (_absent.Contains(key)) return null;      // lookups of unsaved chunks must not hit the file system every time
            if (!File.Exists(path)) { _absent.Add(key); return null; }
        }
        else _absent.Remove(key);
        r = OpenRegion(key, path, create);
        if (r == null) return null;
        r.Tick = ++_tick;
        _open[key] = r;
        while (_open.Count > _maxOpen)
        {
            Region? lru = null;
            foreach (var o in _open.Values) if (o != r && (lru == null || o.Tick < lru.Tick)) lru = o;
            if (lru == null) break;
            Close(lru);
            _open.Remove(lru.Key);
        }
        return r;
    }

    private static void Close(Region r) { r.Handle?.Dispose(); }

    private Region? OpenRegion(Int3 key, string path, bool create)
    {
        TryDelete(path + ".tmp"); // leftover of an interrupted compaction; the original is intact
        SafeFileHandle h;
        try { h = File.OpenHandle(path, create ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.Read); }
        catch (IOException ex) { Warn($"{path}: cannot open: {ex.Message}"); if (create) throw; return null; }
        long length = RandomAccess.GetLength(h);
        Span<byte> hdr = stackalloc byte[FileHeader];
        bool ok = length >= FileHeader && RandomAccess.Read(h, hdr, 0) == FileHeader
                  && BinaryPrimitives.ReadUInt32LittleEndian(hdr) == FileMagic
                  && BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(4)) == FormatVersion
                  && BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(8)) == _size;
        if (!ok && length > 0)
        {
            Warn($"{path}: bad or incompatible header, file moved aside as .corrupt");
            h.Dispose();
            try { File.Move(path, path + ".corrupt", overwrite: true); } catch (IOException) { TryDelete(path); }
            if (!create) return null;
            h = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            length = 0;
        }
        var r = new Region { Key = key, Path = path, Handle = h, Off = new long[_cellCount], Len = new int[_cellCount] };
        Array.Fill(r.Off, -1L);
        if (length == 0)
        {
            if (!create) { h.Dispose(); return null; }
            WriteHeader(h);
            r.End = FileHeader;
            return r;
        }
        Scan(r, length);
        return r;
    }

    private void WriteHeader(SafeFileHandle h)
    {
        byte[] hdr = new byte[FileHeader];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr, FileMagic);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4), FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(8), _size);
        RandomAccess.Write(h, hdr, 0);
    }

    private bool HeaderValid(ReadOnlySpan<byte> h, long pos, long length, out int len)
    {
        len = 0;
        if (BinaryPrimitives.ReadUInt32LittleEndian(h) != RecMagic) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(4)) >= _cellCount) return false;
        byte tag = h[6];
        uint l = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(8));
        if (tag == Tombstone ? l != 0 : l == 0 || l > ChunkRecordCodec.MaxPayload * 2u) return false;
        if (pos + RecHeader + l > length) return false;
        len = (int)l;
        return true;
    }

    /// <summary>Rebuilds the index by walking record headers. A bad header triggers a CRC-validated resync; whatever
    /// cannot be resynced, and a last record failing its CRC, is dropped as a torn tail.</summary>
    private void Scan(Region r, long length)
    {
        Span<byte> h = stackalloc byte[RecHeader];
        long pos = FileHeader;
        long lastStart = -1;
        while (pos + RecHeader <= length)
        {
            if (RandomAccess.Read(r.Handle, h, pos) != RecHeader) break;
            if (!HeaderValid(h, pos, length, out int len))
            {
                long next = Resync(r, pos + 1, length);
                if (next < 0) { Warn($"{r.Path}: {length - pos} unreadable trailing bytes dropped"); break; }
                Warn($"{r.Path}: skipped {next - pos} corrupt bytes at {pos}");
                pos = next;
                continue;
            }
            Apply(r, BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(4)), pos, len, h[6] == Tombstone);
            lastStart = pos;
            pos += RecHeader + len;
        }
        r.End = pos;
        // The last record may be torn in a way the length check cannot see (zero-filled tail): verify its CRC.
        if (lastStart >= 0 && !RecordCrcOk(r, lastStart))
        {
            Warn($"{r.Path}: last record failed CRC, dropped");
            RebuildUpTo(r, lastStart);
            pos = lastStart;
            r.End = pos;
        }
        if (r.End < length)
        {
            try { RandomAccess.SetLength(r.Handle, r.End); } catch (IOException ex) { Warn($"{r.Path}: truncate failed: {ex.Message}"); }
        }
    }

    private bool RecordCrcOk(Region r, long pos)
    {
        byte[] hb = new byte[RecHeader];
        if (RandomAccess.Read(r.Handle, hb, pos) != RecHeader) return false;
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(hb.AsSpan(8));
        byte[] rec = new byte[RecHeader + len];
        if (RandomAccess.Read(r.Handle, rec, pos) != rec.Length) return false;
        return Crc32.Update(Crc32.Update(0, rec.AsSpan(0, 12)), rec.AsSpan(RecHeader)) == BinaryPrimitives.ReadUInt32LittleEndian(rec.AsSpan(12));
    }

    private void RebuildUpTo(Region r, long limit)
    {
        Array.Fill(r.Off, -1L);
        r.Live = 0; r.LiveCount = 0;
        Span<byte> h = stackalloc byte[RecHeader];
        long pos = FileHeader;
        while (pos < limit)
        {
            if (RandomAccess.Read(r.Handle, h, pos) != RecHeader || !HeaderValid(h, pos, limit, out int len))
            {
                long next = Resync(r, pos + 1, limit);
                if (next < 0) break;
                pos = next;
                continue;
            }
            Apply(r, BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(4)), pos, len, h[6] == Tombstone);
            pos += RecHeader + len;
        }
    }

    private long Resync(Region r, long from, long length)
    {
        if (from >= length) return -1;
        byte[] buf = new byte[length - from];
        int got = RandomAccess.Read(r.Handle, buf, from);
        Span<byte> magic = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(magic, RecMagic);
        int at = 0;
        while (at + RecHeader <= got)
        {
            int f = buf.AsSpan(at, got - at).IndexOf(magic);
            if (f < 0) return -1;
            at += f;
            if (at + RecHeader > got) return -1;
            long pos = from + at;
            if (HeaderValid(buf.AsSpan(at, RecHeader), pos, length, out int len))
            {
                var rec = buf.AsSpan(at, RecHeader + len);
                if (Crc32.Update(Crc32.Update(0, rec.Slice(0, 12)), rec.Slice(RecHeader)) == BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(12)))
                    return pos;
            }
            at++;
        }
        return -1;
    }

    private static void Apply(Region r, int idx, long pos, int len, bool tombstone)
    {
        if (r.Off[idx] >= 0) { r.Live -= RecHeader + r.Len[idx]; r.LiveCount--; r.Off[idx] = -1; }
        if (tombstone) return;
        r.Off[idx] = pos; r.Len[idx] = len;
        r.Live += RecHeader + len; r.LiveCount++;
    }

    private void Append(Region r, int idx, byte[] rec, int payloadLen, bool tombstone = false)
    {
        try
        {
            RandomAccess.Write(r.Handle, rec, r.End);
        }
        catch (IOException)
        {
            // State of the file tail is unknown: drop the cached region so the next access rescans it.
            Close(r);
            _open.Remove(r.Key);
            throw;
        }
        Apply(r, idx, r.End, payloadLen, tombstone);
        r.End += rec.Length;
    }

    private void MaybeCompact(Region r)
    {
        long garbage = r.End - FileHeader - r.Live;
        if (garbage <= _minGarbage || garbage * 2 <= r.End - FileHeader) return;
        string tmp = r.Path + ".tmp";
        try
        {
            using (var th = File.OpenHandle(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                WriteHeader(th);
                long at = FileHeader;
                var newOff = new long[_cellCount];
                Array.Fill(newOff, -1L);
                byte[] buf = new byte[RecHeader + ChunkRecordCodec.MaxPayload * 2];
                for (int i = 0; i < _cellCount; i++)
                {
                    if (r.Off[i] < 0) continue;
                    int n = RecHeader + r.Len[i];
                    if (RandomAccess.Read(r.Handle, buf.AsSpan(0, n), r.Off[i]) != n) throw new IOException("short read during compaction");
                    RandomAccess.Write(th, buf.AsSpan(0, n), at);
                    newOff[i] = at;
                    at += n;
                }
                RandomAccess.FlushToDisk(th);
                Close(r);
                r.Handle = null!;
                th.Dispose();
                File.Move(tmp, r.Path, overwrite: true);
                r.Off = newOff;
                r.End = at;
            }
            r.Handle = File.OpenHandle(r.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            CompactionCount++;
        }
        catch (IOException ex)
        {
            Warn($"{r.Path}: compaction failed: {ex.Message}");
            TryDelete(tmp);
            _open.Remove(r.Key);
            if (r.Handle != null) Close(r);
        }
    }

    private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch (IOException) { } }
}
