namespace VoxelKit;

/// <summary>
/// Finds pieces of the volume that an edit has cut loose, removes them from the volume and returns them so they can fall
/// as debris.
/// </summary>
/// <remarks>
/// Search: a depth-first fill that tries the voxel below first, so in solid ground it dives straight to the anchor
/// layer instead of exploring a ball. Visited voxels are remembered for the whole call (with the id of the fill that
/// reached them), so a later fill that touches a voxel of an earlier, anchored fill stops at once. A fill stops as soon
/// as its component is known to be anchored (anchor layer, anchor material, earlier anchored fill, or more than
/// <c>maxVoxels</c> visited), so each fill costs at most <c>maxVoxels + 1</c> visits.
/// Memory: visited set, stack and component buffer are per-thread scratch reused across calls (a generation counter
/// clears the visited set in O(1)). The only allocations per call are the returned list and the islands' grids.
/// </remarks>
public static class Islands
{
    /// <summary>
    /// Flood-fills (6-connected) from every solid voxel that touches the edit box [editMin, editMax] (inclusive, as in
    /// <see cref="EditResult.Min"/>/<see cref="EditResult.Max"/>; the search starts from the box expanded by one voxel).
    /// A connected component is anchored when it reaches a voxel with <c>y &lt;= anchorY</c>, or when the fill visits
    /// more than <paramref name="maxVoxels"/> voxels (too big to simulate, so it stays).
    /// Every component that is fully enumerated without being anchored is cleared from the volume (raw writes, which
    /// mark chunks dirty) and returned with a tight grid. Main thread only.
    ///
    /// This overload knows no palette and so cannot see <see cref="MatClass.Bedrock"/>; prefer the overload below.
    /// </summary>
    public static List<VoxelIsland> DetachFloating(VoxelVolume v, Int3 editMin, Int3 editMax, int maxVoxels = 20000, int anchorY = 2)
    {
        ArgumentNullException.ThrowIfNull(v);
        Span<bool> anchorMat = stackalloc bool[256];
        anchorMat.Clear();
        return Run(v, anchorMat, editMin, editMax, maxVoxels, anchorY);
    }

    /// <summary>
    /// As above, and a component is also anchored when it contains a voxel whose material is
    /// <see cref="MatClass.Bedrock"/> or has hardness 255 (boundary walls hold up whatever is attached to them).
    /// This is the overload <c>VoxelWorld.Carve</c> uses.
    /// </summary>
    public static List<VoxelIsland> DetachFloating(VoxelVolume v, VoxelPalette pal, Int3 editMin, Int3 editMax, int maxVoxels = 20000, int anchorY = 2)
    {
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(pal);
        Span<bool> anchorMat = stackalloc bool[256];
        anchorMat[0] = false;
        for (int i = 1; i < 256; i++)
        {
            ref readonly VoxelMaterial m = ref pal[(byte)i];
            anchorMat[i] = m.Class == MatClass.Bedrock || m.Hardness == Constants.Indestructible;
        }
        return Run(v, anchorMat, editMin, editMax, maxVoxels, anchorY);
    }

    // ---------------------------------------------------------------------------------------------------------------

    [ThreadStatic] private static Scratch? t_scratch;

    private const int CoordBits = 21;
    private const long CoordMask = (1L << CoordBits) - 1;

    private static long Pack(int x, int y, int z) => (long)x | ((long)y << CoordBits) | ((long)z << (2 * CoordBits));

    private static List<VoxelIsland> Run(VoxelVolume v, ReadOnlySpan<bool> anchorMat, Int3 editMin, Int3 editMax, int maxVoxels, int anchorY)
    {
        var result = new List<VoxelIsland>();
        if (maxVoxels <= 0) return result;               // every component would hit the cap: all anchored

        Int3 size = v.Size;
        Int3 lo = Int3.Min(editMin, editMax) - Int3.One;
        Int3 hi = Int3.Max(editMin, editMax) + Int3.One;
        int x0 = Math.Max(lo.X, 0), y0 = Math.Max(lo.Y, 0), z0 = Math.Max(lo.Z, 0);
        int x1 = Math.Min(hi.X, size.X - 1), y1 = Math.Min(hi.Y, size.Y - 1), z1 = Math.Min(hi.Z, size.Z - 1);
        if (x0 > x1 || y0 > y1 || z0 > z1) return result;

        var s = t_scratch ??= new Scratch();
        s.BeginCall();
        int fillId = 0;

        for (int z = z0; z <= z1; z++)
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            byte id = v.Get(x, y, z);
            if (id == 0) continue;
            long key = Pack(x, y, z);
            if (s.Contains(key)) continue;

            fillId++;
            bool anchored = Fill(v, s, anchorMat, key, id, fillId, maxVoxels, anchorY, size);
            if (!anchored) result.Add(Extract(v, s));
        }
        return result;
    }

    /// <summary>Fills from one unvisited solid seed. Returns true when the component is anchored (fill may be partial).
    /// When false, <see cref="Scratch.Comp"/> holds every voxel of the component.</summary>
    private static bool Fill(VoxelVolume v, Scratch s, ReadOnlySpan<bool> anchorMat, long seed, byte seedId, int fillId,
        int maxVoxels, int anchorY, Int3 size)
    {
        s.CompCount = 0;
        s.StackCount = 0;
        s.Add(seed, fillId);
        s.PushComp(seed);
        int seedY = (int)((seed >> CoordBits) & CoordMask);
        if (seedY <= anchorY || anchorMat[seedId]) return true;
        if (s.CompCount > maxVoxels) return true;
        s.Push(seed);

        while (s.StackCount > 0)
        {
            long key = s.Pop();
            int x = (int)(key & CoordMask);
            int y = (int)((key >> CoordBits) & CoordMask);
            int z = (int)((key >> (2 * CoordBits)) & CoordMask);

            // Pushed last is popped first: down is tried first, up last.
            for (int n = 0; n < 6; n++)
            {
                int nx = x, ny = y, nz = z;
                switch (n)
                {
                    case 0: ny = y + 1; if (ny >= size.Y) continue; break;
                    case 1: nx = x + 1; if (nx >= size.X) continue; break;
                    case 2: nx = x - 1; if (nx < 0) continue; break;
                    case 3: nz = z + 1; if (nz >= size.Z) continue; break;
                    case 4: nz = z - 1; if (nz < 0) continue; break;
                    default: ny = y - 1; if (ny < 0) continue; break;
                }
                byte id = v.Get(nx, ny, nz);
                if (id == 0) continue;
                long nk = Pack(nx, ny, nz);
                int owner = s.GetOrAdd(nk, fillId);
                if (owner >= 0)
                {
                    // Already visited. Another fill's voxel connected to ours: that fill was anchored (a floating fill is
                    // closed and cannot be reached), so we are too.
                    if (owner != fillId) return true;
                    continue;
                }
                s.PushComp(nk);
                if (s.CompCount > maxVoxels) return true;
                if (ny <= anchorY || anchorMat[id]) return true;
                s.Push(nk);
            }
        }
        return false;
    }

    /// <summary>Copies the current component into a tight grid and clears it from the volume.</summary>
    private static VoxelIsland Extract(VoxelVolume v, Scratch s)
    {
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        long[] comp = s.Comp;
        int count = s.CompCount;
        for (int i = 0; i < count; i++)
        {
            long k = comp[i];
            int x = (int)(k & CoordMask), y = (int)((k >> CoordBits) & CoordMask), z = (int)((k >> (2 * CoordBits)) & CoordMask);
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
            if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
        }

        var grid = new VoxelGrid(maxX - minX + 1, maxY - minY + 1, maxZ - minZ + 1);
        Span<byte> data = grid.Data;
        int sx = grid.Size.X, sy = grid.Size.Y;
        for (int i = 0; i < count; i++)
        {
            long k = comp[i];
            int x = (int)(k & CoordMask), y = (int)((k >> CoordBits) & CoordMask), z = (int)((k >> (2 * CoordBits)) & CoordMask);
            data[(x - minX) + sx * ((y - minY) + sy * (z - minZ))] = v.Get(x, y, z);
            v.Set(x, y, z, 0);
        }
        grid.RecountSolid();
        return new VoxelIsland(grid, new Int3(minX, minY, minZ));
    }

    /// <summary>Per-thread reusable buffers: an open-addressing visited map (packed key to fill id) cleared by
    /// generation, the DFS stack and the current component's voxel list.</summary>
    private sealed class Scratch
    {
        private long[] _keys = new long[1 << 15];
        private int[] _vals = new int[1 << 15];
        private int[] _stamp = new int[1 << 15];
        private int _gen;
        private int _count;
        private int _mask = (1 << 15) - 1;
        private int _shift = 64 - 15;

        private long[] _stack = new long[4096];
        public int StackCount;
        public long[] Comp = new long[4096];
        public int CompCount;

        public void BeginCall()
        {
            _count = 0;
            if (++_gen == int.MaxValue)
            {
                Array.Clear(_stamp);
                _gen = 1;
            }
        }

        private int Slot(long key) => (int)(((ulong)key * 0x9E3779B97F4A7C15UL) >> _shift);

        public bool Contains(long key)
        {
            int i = Slot(key);
            while (_stamp[i] == _gen)
            {
                if (_keys[i] == key) return true;
                i = (i + 1) & _mask;
            }
            return false;
        }

        /// <summary>Returns the stored value when the key exists, otherwise inserts it with <paramref name="val"/> and returns -1.</summary>
        public int GetOrAdd(long key, int val)
        {
            int i = Slot(key);
            while (_stamp[i] == _gen)
            {
                if (_keys[i] == key) return _vals[i];
                i = (i + 1) & _mask;
            }
            _stamp[i] = _gen;
            _keys[i] = key;
            _vals[i] = val;
            if (++_count * 2 > _keys.Length) Grow();
            return -1;
        }

        public void Add(long key, int val) => GetOrAdd(key, val);

        private void Grow()
        {
            long[] oldKeys = _keys;
            int[] oldVals = _vals, oldStamp = _stamp;
            int oldGen = _gen;
            int cap = oldKeys.Length * 2;
            _keys = new long[cap];
            _vals = new int[cap];
            _stamp = new int[cap];
            _mask = cap - 1;
            _shift--;
            _gen = 1;
            for (int j = 0; j < oldKeys.Length; j++)
            {
                if (oldStamp[j] != oldGen) continue;
                int i = Slot(oldKeys[j]);
                while (_stamp[i] == _gen) i = (i + 1) & _mask;
                _stamp[i] = _gen;
                _keys[i] = oldKeys[j];
                _vals[i] = oldVals[j];
            }
        }

        public void Push(long key)
        {
            if (StackCount == _stack.Length) Array.Resize(ref _stack, _stack.Length * 2);
            _stack[StackCount++] = key;
        }

        public long Pop() => _stack[--StackCount];

        public void PushComp(long key)
        {
            if (CompCount == Comp.Length) Array.Resize(ref Comp, Comp.Length * 2);
            Comp[CompCount++] = key;
        }
    }
}
