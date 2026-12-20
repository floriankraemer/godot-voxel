namespace VoxelKit;

/// <summary>Advanced. A voxel world for <see cref="Islands"/> whose valid coordinates form the box
/// [<see cref="Min"/>, <see cref="MaxExclusive"/>) and may be negative (for example a streamed world). Get outside the box
/// must return 0.</summary>
public interface IIslandWorld
{
    /// <summary>Lowest valid voxel coordinate, inclusive. Any int: keys are relative to the search box, so far-away coordinates work.</summary>
    Int3 Min { get; }
    /// <summary>One past the highest valid voxel coordinate, exclusive. Keep it below int.MaxValue - 2 (the search steps one voxel past the edit box).</summary>
    Int3 MaxExclusive { get; }
    /// <summary>Material id at a voxel (0 = empty).</summary>
    byte Get(int x, int y, int z);
    /// <summary>Writes a material id (a raw write, like <see cref="IVoxelAccess.Set"/>).</summary>
    void Set(int x, int y, int z, byte id);
}

/// <summary>Replaces the height test of <see cref="Islands"/>: true when the voxel at (x, y, z) holds a component up (it
/// is anchored). The material anchors (bedrock, indestructible) still apply.</summary>
public delegate bool IslandAnchorRule(int x, int y, int z);

internal readonly struct VolumeIslandWorld : IIslandWorld
{
    private readonly VoxelVolume _v;
    public VolumeIslandWorld(VoxelVolume v) => _v = v;
    public Int3 Min => Int3.Zero;
    public Int3 MaxExclusive => _v.Size;
    public byte Get(int x, int y, int z) => _v.Get(x, y, z);
    public void Set(int x, int y, int z, byte id) => _v.Set(x, y, z, id);
}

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
        return Run(new VolumeIslandWorld(v), anchorMat, editMin, editMax, maxVoxels, anchorY, null);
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
        return Run(new VolumeIslandWorld(v), anchorMat, editMin, editMax, maxVoxels, anchorY, null);
    }

    /// <summary>
    /// As the palette overload, with the height test pluggable: <paramref name="anchorRule"/> decides which voxels anchor a
    /// component (default rule: <c>y &lt;= anchorY</c>). <paramref name="anchorY"/> is ignored when a rule is given.
    /// </summary>
    public static List<VoxelIsland> DetachFloating(VoxelVolume v, VoxelPalette pal, Int3 editMin, Int3 editMax, int maxVoxels,
        int anchorY, IslandAnchorRule? anchorRule)
    {
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(pal);
        Span<bool> anchorMat = stackalloc bool[256];
        FillAnchorMat(anchorMat, pal);
        return Run(new VolumeIslandWorld(v), anchorMat, editMin, editMax, maxVoxels, anchorY, anchorRule);
    }

    /// <summary>
    /// The same search over any <see cref="IIslandWorld"/>, whose coordinates may be negative. <paramref name="pal"/> may be
    /// null (no material anchors). <paramref name="anchorRule"/> null means the default <c>y &lt;= anchorY</c>.
    /// Returned islands carry their origin in world coordinates.
    /// </summary>
    public static List<VoxelIsland> DetachFloatingWorld(IIslandWorld world, VoxelPalette? pal, Int3 editMin, Int3 editMax,
        int maxVoxels = 20000, int anchorY = 2, IslandAnchorRule? anchorRule = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        Span<bool> anchorMat = stackalloc bool[256];
        if (pal != null) FillAnchorMat(anchorMat, pal); else anchorMat.Clear();
        return Run(world, anchorMat, editMin, editMax, maxVoxels, anchorY, anchorRule);
    }

    /// <summary>
    /// The island search for a streamed world (<see cref="SparseVolume"/>, any signed coordinates). A component is anchored when
    /// it reaches a voxel on a face of a resident chunk whose neighbour chunk is not resident (the unloaded part may hold the
    /// ground, so terrain is never cut loose because its surroundings are not loaded yet), or when the usual rules say so:
    /// <paramref name="anchorRule"/> (default: <c>y &lt;= anchorY</c>, and the default <paramref name="anchorY"/> is
    /// <see cref="int.MinValue"/>, so no height anchors), a bedrock or indestructible material (needs <paramref name="pal"/>),
    /// or more than <paramref name="maxVoxels"/> voxels. Islands are cut out of the volume and returned with world coordinates.
    /// Main thread; resident chunks only.
    /// </summary>
    public static List<VoxelIsland> DetachFloatingSparse(SparseVolume v, VoxelPalette? pal, Int3 editMin, Int3 editMax,
        int maxVoxels = 20000, int anchorY = int.MinValue, IslandAnchorRule? anchorRule = null)
    {
        ArgumentNullException.ThrowIfNull(v);
        var world = new SparseIslandWorld(v);
        IslandAnchorRule rule = (x, y, z) =>
            world.TouchesUnloaded(x, y, z) || (anchorRule != null ? anchorRule(x, y, z) : y <= anchorY);
        return DetachFloatingWorld(world, pal, editMin, editMax, maxVoxels, anchorY, rule);
    }

    private static void FillAnchorMat(Span<bool> anchorMat, VoxelPalette pal)
    {
        anchorMat[0] = false;
        for (int i = 1; i < 256; i++)
        {
            ref readonly VoxelMaterial m = ref pal[(byte)i];
            anchorMat[i] = m.Class == MatClass.Bedrock || m.Hardness == Constants.Indestructible;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------

    [ThreadStatic] private static Scratch? t_scratch;

    // Keys hold three 21-bit fields, each the offset from the search box origin plus a bias, so the coordinates may be anything (far from the origin, negative)
    // as long as the component stays within about 2^20 voxels of the box: the voxel cap is lowered to fit (see Run).
    private const int CoordBits = 21;
    private const long CoordMask = (1L << CoordBits) - 1;
    private const int Bias = 1 << (CoordBits - 1);


    private static List<VoxelIsland> Run<TWorld>(TWorld v, ReadOnlySpan<bool> anchorMat, Int3 editMin, Int3 editMax, int maxVoxels,
        int anchorY, IslandAnchorRule? rule) where TWorld : IIslandWorld
    {
        var result = new List<VoxelIsland>();
        if (maxVoxels <= 0) return result;               // every component would hit the cap: all anchored

        Int3 wmin = v.Min, wmax = v.MaxExclusive;
        Int3 lo = Int3.Min(editMin, editMax) - Int3.One;
        Int3 hi = Int3.Max(editMin, editMax) + Int3.One;
        int x0 = Math.Max(lo.X, wmin.X), y0 = Math.Max(lo.Y, wmin.Y), z0 = Math.Max(lo.Z, wmin.Z);
        int x1 = Math.Min(hi.X, wmax.X - 1), y1 = Math.Min(hi.Y, wmax.Y - 1), z1 = Math.Min(hi.Z, wmax.Z - 1);
        if (x0 > x1 || y0 > y1 || z0 > z1) return result;

        // keys are offsets from the search box corner: a component stays within maxVoxels of its seed, so cap that to fit the field
        long extent = Math.Max((long)x1 - x0, Math.Max((long)y1 - y0, (long)z1 - z0));
        long room = Bias - 2 - extent;
        if (room < 1) return result;
        if (maxVoxels > room) maxVoxels = (int)room;

        var s = t_scratch ??= new Scratch();
        s.BeginCall(x0, y0, z0);
        int fillId = 0;

        for (int z = z0; z <= z1; z++)
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            byte id = v.Get(x, y, z);
            if (id == 0) continue;
            long key = s.Pack(x, y, z);
            if (s.Contains(key)) continue;

            fillId++;
            bool anchored = Fill(v, s, anchorMat, key, id, fillId, maxVoxels, anchorY, rule, wmin, wmax);
            if (!anchored) result.Add(Extract(v, s));
        }
        return result;
    }

    /// <summary>Fills from one unvisited solid seed. Returns true when the component is anchored (fill may be partial).
    /// When false, <see cref="Scratch.Comp"/> holds every voxel of the component.</summary>
    private static bool Fill<TWorld>(TWorld v, Scratch s, ReadOnlySpan<bool> anchorMat, long seed, byte seedId, int fillId,
        int maxVoxels, int anchorY, IslandAnchorRule? rule, Int3 wmin, Int3 wmax) where TWorld : IIslandWorld
    {
        s.CompCount = 0;
        s.StackCount = 0;
        s.Add(seed, fillId);
        s.PushComp(seed);
        if ((rule == null ? s.UnY(seed) <= anchorY : rule(s.UnX(seed), s.UnY(seed), s.UnZ(seed))) || anchorMat[seedId]) return true;
        if (s.CompCount > maxVoxels) return true;
        s.Push(seed);

        while (s.StackCount > 0)
        {
            long key = s.Pop();
            int x = s.UnX(key), y = s.UnY(key), z = s.UnZ(key);

            // Pushed last is popped first: down is tried first, up last.
            for (int n = 0; n < 6; n++)
            {
                int nx = x, ny = y, nz = z;
                switch (n)
                {
                    case 0: ny = y + 1; if (ny >= wmax.Y) continue; break;
                    case 1: nx = x + 1; if (nx >= wmax.X) continue; break;
                    case 2: nx = x - 1; if (nx < wmin.X) continue; break;
                    case 3: nz = z + 1; if (nz >= wmax.Z) continue; break;
                    case 4: nz = z - 1; if (nz < wmin.Z) continue; break;
                    default: ny = y - 1; if (ny < wmin.Y) continue; break;
                }
                byte id = v.Get(nx, ny, nz);
                if (id == 0) continue;
                long nk = s.Pack(nx, ny, nz);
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
                if ((rule == null ? ny <= anchorY : rule(nx, ny, nz)) || anchorMat[id]) return true;
                s.Push(nk);
            }
        }
        return false;
    }

    /// <summary>Copies the current component into a tight grid and clears it from the volume.</summary>
    private static VoxelIsland Extract<TWorld>(TWorld v, Scratch s) where TWorld : IIslandWorld
    {
        long[] comp = s.Comp;
        int count = s.CompCount;   // a component holds at least its seed voxel
        int minX = s.UnX(comp[0]), minY = s.UnY(comp[0]), minZ = s.UnZ(comp[0]);
        int maxX = minX, maxY = minY, maxZ = minZ;
        for (int i = 1; i < count; i++)
        {
            long k = comp[i];
            int x = s.UnX(k), y = s.UnY(k), z = s.UnZ(k);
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
            int x = s.UnX(k), y = s.UnY(k), z = s.UnZ(k);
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

        private int _bx, _by, _bz;

        public long Pack(int x, int y, int z) =>
            (long)((long)x - _bx + Bias) | ((long)((long)y - _by + Bias) << CoordBits) | ((long)((long)z - _bz + Bias) << (2 * CoordBits));
        public int UnX(long k) => (int)((k & CoordMask) - Bias + _bx);
        public int UnY(long k) => (int)(((k >> CoordBits) & CoordMask) - Bias + _by);
        public int UnZ(long k) => (int)(((k >> (2 * CoordBits)) & CoordMask) - Bias + _bz);

        public void BeginCall(int bx, int by, int bz)
        {
            _bx = bx; _by = by; _bz = bz;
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
