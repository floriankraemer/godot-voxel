namespace VoxelKit;

/// <summary>
/// Cave / visibility culling over a grid of chunks (Tommaso Checchi, "The Advanced Cave Culling Algorithm", 2014): finds
/// the chunks a viewer in a given chunk can possibly see, from each chunk's face-to-face connectivity
/// (<see cref="ChunkConnectivity"/>), by a breadth-first search away from the viewer's chunk.
///
/// Rule: the search steps from a chunk through one of its faces to the neighbour only if (a) it never moves back toward
/// the viewer along an axis (a chunk at offset o from the viewer's chunk may step +1 on that axis only when o >= 0, and
/// -1 only when o &lt;= 0), and (b) one of the faces the chunk was entered through is connected to the exit face. A ray
/// from the viewer moves the same way along each axis for its whole length and can only cross a chunk between connected
/// faces, so every chunk a ray can reach is visited: the result is conservative (it may include chunks that are hidden,
/// never leaves out one that is visible), and it is valid for a viewer anywhere inside the start chunk, so it does not
/// depend on the view direction and needs no recomputation while the camera turns. The entry faces of a chunk are the
/// union over all neighbours that reach it; the search runs level by level (distance in chunks), so all of them are
/// known when the chunk is expanded.
///
/// Conservative defaults: a chunk nothing is known about (never <see cref="SetConnectivity"/>, or a mesh not built yet)
/// is <see cref="ChunkConnectivity.AllConnected"/>. The viewer's own chunk can be left through any face. A viewer
/// outside the grid starts from the chunks of the faces of the grid it looks at, as if empty space continued outside.
///
/// Not thread safe. Allocates its arrays once; <see cref="Run"/> allocates nothing after the first call.
/// </summary>
public sealed class CaveCuller
{
    private const byte StartBit = 0x40; // "entered from inside": every face counts as an entry face

    private readonly int _nx, _ny, _nz;
    private readonly ushort[] _conn;
    private readonly ulong[] _visible;
    private readonly byte[] _incoming;
    private readonly int[] _stamp;
    private readonly int[] _next;
    private int[] _bucketHead = new int[64];
    private int _stampValue;
    private bool _dirty = true;

    /// <summary>Size of the grid in chunks.</summary>
    public Int3 SizeInChunks => new(_nx, _ny, _nz);

    /// <summary>True when a connectivity value changed since the last <see cref="Run"/> (or none ran yet): the visible set may be out of date.</summary>
    public bool Dirty => _dirty;

    /// <summary>Chunks the last <see cref="Run"/> reached.</summary>
    public int VisibleCount { get; private set; }

    /// <summary>The chunk the last <see cref="Run"/> started from (may lie outside the grid); (int.MinValue, 0, 0) before the first run.</summary>
    public Int3 LastViewerChunk { get; private set; } = new(int.MinValue, 0, 0);

    /// <summary>Number of chunks in the grid.</summary>
    public int ChunkCount => _nx * _ny * _nz;

    public CaveCuller(Int3 sizeInChunks)
    {
        if (sizeInChunks.X <= 0 || sizeInChunks.Y <= 0 || sizeInChunks.Z <= 0) throw new ArgumentOutOfRangeException(nameof(sizeInChunks));
        _nx = sizeInChunks.X; _ny = sizeInChunks.Y; _nz = sizeInChunks.Z;
        int n = checked(_nx * _ny * _nz);
        _conn = new ushort[n];
        Array.Fill(_conn, ChunkConnectivity.AllConnected);
        _visible = new ulong[(n + 63) >> 6];
        _incoming = new byte[n];
        _stamp = new int[n];
        _next = new int[n];
        SetAllVisible();
    }

    /// <summary>Index of a chunk (x + nx * (y + ny * z)); -1 when outside the grid.</summary>
    public int IndexOf(Int3 chunk) =>
        (uint)chunk.X < (uint)_nx && (uint)chunk.Y < (uint)_ny && (uint)chunk.Z < (uint)_nz ? chunk.X + _nx * (chunk.Y + _ny * chunk.Z) : -1;

    /// <summary>The stored connectivity of a chunk (<see cref="ChunkConnectivity.AllConnected"/> outside the grid).</summary>
    public ushort GetConnectivity(Int3 chunk)
    {
        int i = IndexOf(chunk);
        return i < 0 ? ChunkConnectivity.AllConnected : _conn[i];
    }

    /// <summary>Stores a chunk's connectivity. Returns true (and marks the culler <see cref="Dirty"/>) when it changed.</summary>
    public bool SetConnectivity(Int3 chunk, ushort mask)
    {
        int i = IndexOf(chunk);
        if (i < 0) return false;
        mask &= ChunkConnectivity.AllConnected;
        if (_conn[i] == mask) return false;
        _conn[i] = mask;
        _dirty = true;
        return true;
    }

    /// <summary>True when the chunk was reached by the last <see cref="Run"/>. Chunks outside the grid report true.</summary>
    public bool IsVisible(Int3 chunk)
    {
        int i = IndexOf(chunk);
        return i < 0 || IsVisible(i);
    }

    /// <summary>As <see cref="IsVisible(Int3)"/> for a chunk index (see <see cref="IndexOf"/>).</summary>
    public bool IsVisible(int index) => (_visible[index >> 6] >> (index & 63) & 1UL) != 0;

    /// <summary>Marks every chunk visible (what a run does when it cannot do better).</summary>
    public void SetAllVisible()
    {
        Array.Fill(_visible, ulong.MaxValue);
        VisibleCount = ChunkCount;
    }

    /// <summary>
    /// Finds the chunks visible from <paramref name="viewerChunk"/> (the chunk that holds the camera; it may lie outside the
    /// grid) and stores them for <see cref="IsVisible(Int3)"/>. Returns the number of visible chunks.
    /// </summary>
    public int Run(Int3 viewerChunk)
    {
        _dirty = false;
        LastViewerChunk = viewerChunk;
        int cx = viewerChunk.X, cy = viewerChunk.Y, cz = viewerChunk.Z;

        // Deepest level: the farthest corner of the grid from the viewer, in chunk steps.
        long maxDepth = Math.Max(Math.Abs((long)cx), Math.Abs((long)cx - (_nx - 1)))
                      + Math.Max(Math.Abs((long)cy), Math.Abs((long)cy - (_ny - 1)))
                      + Math.Max(Math.Abs((long)cz), Math.Abs((long)cz - (_nz - 1)));
        if (maxDepth > (1 << 20))
        {
            SetAllVisible(); // the viewer is absurdly far away: nothing to gain
            return VisibleCount;
        }
        int levels = (int)maxDepth + 2;
        if (_bucketHead.Length < levels) _bucketHead = new int[Math.Max(levels, _bucketHead.Length * 2)];
        Array.Fill(_bucketHead, -1, 0, levels);
        Array.Clear(_visible);

        if (++_stampValue == int.MaxValue)
        {
            Array.Clear(_stamp);
            _stampValue = 1;
        }
        int stamp = _stampValue;

        // Seeds.
        bool inside = (uint)cx < (uint)_nx && (uint)cy < (uint)_ny && (uint)cz < (uint)_nz;
        if (inside)
        {
            Seed(cx, cy, cz, StartBit, stamp, cx, cy, cz);
        }
        else
        {
            // Outside: every chunk of a grid face the viewer is beyond is entered through that face. Space outside the grid
            // is empty, so a ray can reach any such chunk without crossing the grid first.
            if (cx < 0) SeedLayer(0, 0, ChunkConnectivity.NegX, stamp, cx, cy, cz);
            else if (cx >= _nx) SeedLayer(0, _nx - 1, ChunkConnectivity.PosX, stamp, cx, cy, cz);
            if (cy < 0) SeedLayer(1, 0, ChunkConnectivity.NegY, stamp, cx, cy, cz);
            else if (cy >= _ny) SeedLayer(1, _ny - 1, ChunkConnectivity.PosY, stamp, cx, cy, cz);
            if (cz < 0) SeedLayer(2, 0, ChunkConnectivity.NegZ, stamp, cx, cy, cz);
            else if (cz >= _nz) SeedLayer(2, _nz - 1, ChunkConnectivity.PosZ, stamp, cx, cy, cz);
        }

        int visible = 0;
        for (int depth = 0; depth < levels; depth++)
        {
            for (int ci = _bucketHead[depth]; ci >= 0; ci = _next[ci])
            {
                visible++;
                _visible[ci >> 6] |= 1UL << (ci & 63);
                int x = ci % _nx;
                int rest = ci / _nx;
                int y = rest % _ny, z = rest / _ny;

                int inc = _incoming[ci];
                ushort mask = _conn[ci];
                int ox = x - cx, oy = y - cy, oz = z - cz;
                // +X, -X, +Y, -Y, +Z, -Z
                if (ox >= 0 && x + 1 < _nx && CanExit(inc, mask, 0)) Reach(ci + 1, 1, stamp, depth + 1);
                if (ox <= 0 && x > 0 && CanExit(inc, mask, 1)) Reach(ci - 1, 0, stamp, depth + 1);
                if (oy >= 0 && y + 1 < _ny && CanExit(inc, mask, 2)) Reach(ci + _nx, 3, stamp, depth + 1);
                if (oy <= 0 && y > 0 && CanExit(inc, mask, 3)) Reach(ci - _nx, 2, stamp, depth + 1);
                if (oz >= 0 && z + 1 < _nz && CanExit(inc, mask, 4)) Reach(ci + _nx * _ny, 5, stamp, depth + 1);
                if (oz <= 0 && z > 0 && CanExit(inc, mask, 5)) Reach(ci - _nx * _ny, 4, stamp, depth + 1);
            }
        }
        VisibleCount = visible;
        return visible;
    }

    private static bool CanExit(int incoming, ushort mask, int exitFace)
    {
        if ((incoming & StartBit) != 0) return true;
        for (int e = 0; e < 6; e++)
            if (((incoming >> e) & 1) != 0 && e != exitFace && ChunkConnectivity.Connected(mask, e, exitFace)) return true;
        return false;
    }

    /// <summary>The neighbour <paramref name="ci"/> is entered through its face <paramref name="entryFace"/>.</summary>
    private void Reach(int ci, int entryFace, int stamp, int depth)
    {
        if (_stamp[ci] != stamp)
        {
            _stamp[ci] = stamp;
            _incoming[ci] = (byte)(1 << entryFace);
            _next[ci] = _bucketHead[depth];
            _bucketHead[depth] = ci;
        }
        else _incoming[ci] |= (byte)(1 << entryFace);
    }

    private void Seed(int x, int y, int z, byte incoming, int stamp, int cx, int cy, int cz)
    {
        int ci = x + _nx * (y + _ny * z);
        int depth = Math.Abs(x - cx) + Math.Abs(y - cy) + Math.Abs(z - cz);
        if (_stamp[ci] != stamp)
        {
            _stamp[ci] = stamp;
            _incoming[ci] = incoming;
            _next[ci] = _bucketHead[depth];
            _bucketHead[depth] = ci;
        }
        else _incoming[ci] |= incoming;
    }

    private void SeedLayer(int axis, int layer, int entryFace, int stamp, int cx, int cy, int cz)
    {
        byte bit = (byte)(1 << entryFace);
        if (axis == 0)
            for (int z = 0; z < _nz; z++) for (int y = 0; y < _ny; y++) Seed(layer, y, z, bit, stamp, cx, cy, cz);
        else if (axis == 1)
            for (int z = 0; z < _nz; z++) for (int x = 0; x < _nx; x++) Seed(x, layer, z, bit, stamp, cx, cy, cz);
        else
            for (int y = 0; y < _ny; y++) for (int x = 0; x < _nx; x++) Seed(x, y, layer, bit, stamp, cx, cy, cz);
    }
}
