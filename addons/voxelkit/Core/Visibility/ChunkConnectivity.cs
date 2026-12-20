using System.Buffers.Binary;

namespace VoxelKit;

/// <summary>
/// Face-to-face connectivity of one chunk, the input of <see cref="CaveCuller"/> (Checchi's "Advanced Cave Culling").
///
/// A chunk has six faces, numbered 0 to 5 as +X, -X, +Y, -Y, +Z, -Z (the same order as the face axes of the mesh). Two
/// faces are connected when a path of face-adjacent empty voxels (id 0) leads from a voxel on one face to a voxel on
/// the other. The 15 unordered pairs of faces are 15 bits of a <see cref="ushort"/> (see <see cref="PairBit"/>); the
/// value <see cref="AllConnected"/> (0x7FFF) means a view ray can enter through any face and leave through any other.
/// Only voxel id 0 is see-through: the mesher draws every other id, glass included, as an opaque surface, so every
/// non-zero voxel blocks.
///
/// An all-empty chunk is <see cref="AllConnected"/>, an all-solid one is 0, and a chunk whose empty voxels are split into
/// pockets connects only the faces each pocket touches.
/// </summary>
public static class ChunkConnectivity
{
    /// <summary>All 15 face pairs connected: an empty chunk, or one nothing is known about (the conservative default).</summary>
    public const ushort AllConnected = 0x7FFF;
    /// <summary>No pair connected: a chunk that is solid through and through, or sealed on every face.</summary>
    public const ushort None = 0;

    /// <summary>Face index of +X, -X, +Y, -Y, +Z, -Z.</summary>
    public const int PosX = 0, NegX = 1, PosY = 2, NegY = 3, PosZ = 4, NegZ = 5;

    /// <summary>The face opposite <paramref name="face"/>.</summary>
    public static int Opposite(int face) => face ^ 1;

    /// <summary>Bit (0 to 14) of the unordered pair of two different faces.</summary>
    public static int PairBit(int a, int b)
    {
        if (a > b) (a, b) = (b, a);
        return 5 * a - a * (a - 1) / 2 + (b - a - 1);
    }

    /// <summary>True when faces <paramref name="a"/> and <paramref name="b"/> (different) are connected in <paramref name="mask"/>.</summary>
    public static bool Connected(ushort mask, int a, int b) => a != b && ((mask >> PairBit(a, b)) & 1) != 0;

    // Per set of faces (6 bits): the mask of all pairs inside the set.
    private static readonly ushort[] PairsOfSet = BuildPairsOfSet();

    private static ushort[] BuildPairsOfSet()
    {
        var t = new ushort[64];
        for (int s = 0; s < 64; s++)
        {
            int m = 0;
            for (int a = 0; a < 6; a++)
                for (int b = a + 1; b < 6; b++)
                    if (((s >> a) & 1) != 0 && ((s >> b) & 1) != 0) m |= 1 << PairBit(a, b);
            t[s] = (ushort)m;
        }
        return t;
    }

    [ThreadStatic] private static Scratch? t_scratch;

    /// <summary>
    /// Connectivity of one chunk of a volume, read from its current voxels (an empty chunk gives <see cref="AllConnected"/>).
    /// Mainly for tests and tools: <see cref="MeshScheduler"/> computes it for you (see <see cref="MeshScheduler.Connectivity"/>).
    /// Not safe against a writer on another thread.
    /// </summary>
    public static ushort Compute(VoxelVolume volume, Int3 chunk)
    {
        ArgumentNullException.ThrowIfNull(volume);
        int solid = volume.ChunkSolidCount(chunk);
        if (solid == 0) return AllConnected;
        if (solid == VoxelVolume.ChunkVolume) return None;
        var sc = t_scratch ??= new Scratch();
        sc.Ids ??= new byte[VoxelVolume.ChunkVolume];
        volume.ReadChunk(chunk, sc.Ids);
        return Compute(sc.Ids);
    }

    /// <summary>Connectivity of 32 x 32 x 32 voxel ids, index = x | y &lt;&lt; 5 | z &lt;&lt; 10 (the layout of <see cref="VoxelVolume.ReadChunk"/>).</summary>
    public static ushort Compute(ReadOnlySpan<byte> ids)
    {
        if (ids.Length < VoxelVolume.ChunkVolume) throw new ArgumentException("Needs 32768 ids.", nameof(ids));
        var sc = t_scratch ??= new Scratch();
        var open = sc.Open;
        for (int row = 0; row < 1024; row++)
        {
            uint m = 0;
            var r = ids.Slice(row << 5, 32);
            for (int x = 0; x < 32; x++)
                if (r[x] == 0) m |= 1u << x;
            open[row] = m;
        }
        return sc.Run();
    }

    /// <summary>Fills the open rows of the calling thread's scratch for the mesher: one uint per (y, z) row, bit x set where
    /// the voxel is empty. Returns the scratch to call <see cref="Scratch.Run"/> on.</summary>
    internal static Scratch RentScratch() => t_scratch ??= new Scratch();

    /// <summary>Working memory of the flood fill: rows of 32 voxels as bit masks. One per thread.</summary>
    internal sealed class Scratch
    {
        /// <summary>Per row (index y | z &lt;&lt; 5): bit x set while the voxel is empty and not yet reached.</summary>
        public readonly uint[] Open = new uint[1024];
        private readonly uint[] _seed = new uint[1024];
        private readonly ushort[] _queue = new ushort[1024];
        public byte[]? Ids;

        /// <summary>Runs the flood fill over <see cref="Open"/> (consumed) and returns the pair mask.</summary>
        public ushort Run()
        {
            var open = Open;
            ushort result = 0;
            for (int r0 = 0; r0 < 1024; r0++)
            {
                uint m;
                while ((m = open[r0]) != 0)
                {
                    _seed[r0] = m & (uint)-(int)m; // lowest open voxel of the row starts a pocket
                    result |= PairsOfSet[Flood(r0)];
                    if (result == AllConnected) return result;
                }
            }
            return result;
        }

        /// <summary>Fills the pocket that contains the seeded row's seed and returns the set of chunk faces it touches.</summary>
        private int Flood(int start)
        {
            var open = Open;
            var seed = _seed;
            var queue = _queue;
            int head = 0, count = 1, faces = 0;
            queue[0] = (ushort)start;
            while (count > 0)
            {
                int r = queue[head];
                head = (head + 1) & 1023;
                count--;
                uint m = open[r];
                uint s = seed[r] & m;
                seed[r] = 0;
                if (s == 0) continue;
                uint fill = RunFill(m, s);
                open[r] = m & ~fill;
                int y = r & 31, z = r >> 5;
                if ((fill & 1u) != 0) faces |= 1 << NegX;
                if ((fill >> 31) != 0) faces |= 1 << PosX;
                if (y == 0) faces |= 1 << NegY; else if (y == 31) faces |= 1 << PosY;
                if (z == 0) faces |= 1 << NegZ; else if (z == 31) faces |= 1 << PosZ;
                if (y > 0) Push(r - 1, fill, ref head, ref count);
                if (y < 31) Push(r + 1, fill, ref head, ref count);
                if (z > 0) Push(r - 32, fill, ref head, ref count);
                if (z < 31) Push(r + 32, fill, ref head, ref count);
            }
            return faces;
        }

        private void Push(int row, uint fill, ref int head, ref int count)
        {
            uint nb = fill & Open[row];
            if (nb == 0) return;
            if (_seed[row] == 0)
            {
                _queue[(head + count) & 1023] = (ushort)row;
                count++;
            }
            _seed[row] |= nb;
        }

        /// <summary>Every run of set bits of <paramref name="m"/> that holds a bit of <paramref name="s"/> (a subset of m).</summary>
        private static uint RunFill(uint m, uint s)
        {
            if (m == 0xFFFFFFFFu || s == m) return m;
            // Upwards: adding the seed carries through the rest of its run of ones.
            uint up = (m & ~(m + s)) | s;
            // Downwards is needed only where the filled part has an unfilled open bit just below it.
            if ((m & ~up & (up >> 1)) == 0) return up;
            // The same on the bit-reversed words.
            uint rm = Reverse(m), rs = Reverse(s);
            return up | Reverse((rm & ~(rm + rs)) | rs);
        }

        private static uint Reverse(uint v)
        {
            v = ((v >> 1) & 0x55555555u) | ((v & 0x55555555u) << 1);
            v = ((v >> 2) & 0x33333333u) | ((v & 0x33333333u) << 2);
            v = ((v >> 4) & 0x0F0F0F0Fu) | ((v & 0x0F0F0F0Fu) << 4);
            return BinaryPrimitives.ReverseEndianness(v);
        }
    }
}
