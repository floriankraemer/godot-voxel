using System.Numerics;

namespace VoxelKit.Core.Tests;

/// <summary>Bounds-aware edits and stamps, islands in a streamed world, and the cave culling window.</summary>
public class StreamingEditTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    /// <summary>A volume seen through plain <see cref="IVoxelAccess"/>: no <see cref="IVoxelBounds"/>, so the 0..Size clipping applies.</summary>
    private sealed class Plain(VoxelVolume v) : IVoxelAccess
    {
        public Int3 Size => v.Size;
        public byte Get(int x, int y, int z) => v.Get(x, y, z);
        public void Set(int x, int y, int z, byte id) => v.Set(x, y, z, id);
    }

    private static VoxelVolume RandomVolume(int seed, Int3 chunks)
    {
        var v = new VoxelVolume(chunks);
        var rng = new System.Random(seed);
        Int3 s = v.Size;
        for (int z = 0; z < s.Z; z++)
            for (int y = 0; y < s.Y; y++)
                for (int x = 0; x < s.X; x++)
                    if (rng.NextDouble() < 0.7) v.Set(x, y, z, (byte)(1 + rng.Next(5)));
        return v;
    }

    private static Vector3 RandPoint(System.Random rng, Int3 s, float margin) => new(
        (float)(rng.NextDouble() * (s.X + 2 * margin) - margin), (float)(rng.NextDouble() * (s.Y + 2 * margin) - margin), (float)(rng.NextDouble() * (s.Z + 2 * margin) - margin));

    private static Int3 RandBox(System.Random rng, Int3 s, out Int3 max)
    {
        var a = new Int3(rng.Next(-10, s.X + 10), rng.Next(-10, s.Y + 10), rng.Next(-10, s.Z + 10));
        max = a + new Int3(rng.Next(1, 40), rng.Next(1, 40), rng.Next(1, 40));
        return a;
    }

    private static void RandomShape(IVoxelAccess t, System.Random rng, Int3 s)
    {
        byte id = (byte)rng.Next(0, 6);
        switch (rng.Next(9))
        {
            case 0: VoxelEdit.CarveSphere(t, Pal, RandPoint(rng, s, 8), 2 + (float)rng.NextDouble() * 12, (byte)rng.Next(256)); break;
            case 1: VoxelEdit.CarveCapsule(t, Pal, RandPoint(rng, s, 8), RandPoint(rng, s, 8), 1 + (float)rng.NextDouble() * 6, (byte)rng.Next(256)); break;
            case 2: { var a = RandBox(rng, s, out var m); Stamps.Box(t, a, m, id); break; }
            case 3: Stamps.Cylinder(t, RandPoint(rng, s, 8), 1 + (float)rng.NextDouble() * 8, rng.Next(1, 40), (Axis)rng.Next(3), id); break;
            case 4: Stamps.Sphere(t, RandPoint(rng, s, 8), 1 + (float)rng.NextDouble() * 10, id); break;
            case 5: Stamps.Ellipsoid(t, RandPoint(rng, s, 8), new Vector3(1 + (float)rng.NextDouble() * 9, 1 + (float)rng.NextDouble() * 9, 1 + (float)rng.NextDouble() * 9), id); break;
            case 6: Stamps.Pipe(t, RandPoint(rng, s, 8), RandPoint(rng, s, 8), 1 + (float)rng.NextDouble() * 4, (float)rng.NextDouble() * 1.5f, id); break;
            case 7: { var a = RandBox(rng, s, out var m); Stamps.Wedge(t, a, m, (Dir)rng.Next(4), id == 0 ? (byte)1 : id); break; }
            default: { var a = RandBox(rng, s, out var m); Stamps.Replace(t, a, m, (byte)rng.Next(1, 6), id); break; }
        }
    }

    private static void AssertSame(VoxelVolume a, VoxelVolume b)
    {
        Int3 s = a.Size;
        for (int z = 0; z < s.Z; z++)
            for (int y = 0; y < s.Y; y++)
                for (int x = 0; x < s.X; x++)
                    Assert.True(a.Get(x, y, z) == b.Get(x, y, z), $"voxel {x},{y},{z}");
    }

    [Fact]
    public void VoxelVolume_EditsAndStamps_AreIdenticalWithAndWithoutBounds()
    {
        for (int seed = 0; seed < 12; seed++)
        {
            var withBounds = RandomVolume(seed, new Int3(2, 2, 2));
            var without = RandomVolume(seed, new Int3(2, 2, 2));
            var plain = new Plain(without);
            var r1 = new System.Random(seed + 100);
            var r2 = new System.Random(seed + 100);
            for (int i = 0; i < 25; i++)
            {
                RandomShape(withBounds, r1, withBounds.Size);
                RandomShape(plain, r2, without.Size);
            }
            AssertSame(withBounds, without);
        }
    }

    [Fact]
    public void CarveResults_AreIdenticalWithAndWithoutBounds()
    {
        var a = RandomVolume(3, new Int3(2, 2, 2));
        var b = RandomVolume(3, new Int3(2, 2, 2));
        var rng = new System.Random(9);
        for (int i = 0; i < 40; i++)
        {
            Vector3 p = RandPoint(rng, a.Size, 10), q = RandPoint(rng, a.Size, 10);
            float r = 1 + (float)rng.NextDouble() * 9;
            var x = VoxelEdit.CarveCapsule(a, Pal, p, q, r, 255);
            var y = VoxelEdit.CarveCapsule(new Plain(b), Pal, p, q, r, 255);
            Assert.Equal(y.Removed, x.Removed);
            if (x.Any) { Assert.Equal(y.Min, x.Min); Assert.Equal(y.Max, x.Max); }
            Assert.Equal(y.Samples.Count, x.Samples.Count);
        }
    }

    /// <summary>A sparse volume with chunks (-2..1)^3 holding the same voxels as a 4-chunk volume shifted by -64.</summary>
    private static (SparseVolume Sparse, VoxelVolume Ref) Mirror(int seed)
    {
        var rv = RandomVolume(seed, new Int3(4, 4, 4));
        var sv = new SparseVolume(MissingNeighbor.Solid);
        var buf = new byte[32768];
        for (int z = 0; z < 4; z++) for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++)
        {
            rv.ReadChunk(new Int3(x, y, z), buf);
            sv.InstallChunk(new Int3(x - 2, y - 2, z - 2), buf);
        }
        return (sv, rv);
    }

    [Fact]
    public void SparseVolume_EditsAndStamps_WorkAtNegativeCoordinates_LikeAVolumeShiftedByItsOrigin()
    {
        var off = new Vector3(-64, -64, -64);
        for (int seed = 0; seed < 6; seed++)
        {
            var (sv, rv) = Mirror(seed);
            var r1 = new System.Random(seed + 7);
            for (int i = 0; i < 20; i++)
            {
                byte id = (byte)r1.Next(0, 6);
                Vector3 p = RandPoint(r1, rv.Size, 10), q = RandPoint(r1, rv.Size, 10);
                float rad = 1 + (float)r1.NextDouble() * 8;
                switch (i % 4)
                {
                    case 0:
                    {
                        var a = VoxelEdit.CarveSphere(rv, Pal, p, rad, 255);
                        var b = VoxelEdit.CarveSphere(sv, Pal, p + off, rad, 255);
                        Assert.Equal(a.Removed, b.Removed);
                        if (a.Any) Assert.Equal(a.Min - new Int3(64, 64, 64), b.Min);
                        break;
                    }
                    case 1:
                    {
                        var a = VoxelEdit.CarveCapsule(rv, Pal, p, q, rad, 255);
                        var b = VoxelEdit.CarveCapsule(sv, Pal, p + off, q + off, rad, 255);
                        Assert.Equal(a.Removed, b.Removed);
                        break;
                    }
                    case 2: Stamps.Sphere(rv, p, rad, id); Stamps.Sphere(sv, p + off, rad, id); break;
                    default:
                    {
                        var m = new Int3((int)p.X, (int)p.Y, (int)p.Z);
                        Stamps.Box(rv, m, m + new Int3(9, 7, 11), id);
                        Stamps.Box(sv, m - new Int3(64, 64, 64), m - new Int3(64, 64, 64) + new Int3(9, 7, 11), id);
                        break;
                    }
                }
            }
            for (int z = 0; z < 128; z++) for (int y = 0; y < 128; y++) for (int x = 0; x < 128; x++)
                Assert.True(rv.Get(x, y, z) == sv.Get(x - 64, y - 64, z - 64), $"voxel {x},{y},{z} seed {seed}");
        }
    }

    [Fact]
    public void SparseVolume_WritesToNonResidentChunks_AreNoOpsAndBoundsFollowResidentChunks()
    {
        var sv = new SparseVolume(MissingNeighbor.Solid);
        sv.InstallChunk(new Int3(-1, 0, 0), Filled(2));
        var bounds = (IVoxelBounds)sv;
        Assert.Equal(new Int3(-32, 0, 0), bounds.Min);
        Assert.Equal(new Int3(0, 32, 32), bounds.MaxExclusive);
        // a box straddling the resident chunk and empty space only changes the resident part
        Stamps.Box(sv, new Int3(-40, -5, 0), new Int3(40, 40, 32), 0);
        Assert.Equal(0, sv.Get(-1, 0, 0));
        Assert.Equal(0, sv.Get(5, 5, 5));
        Assert.False(sv.IsResident(new Int3(0, 0, 0)));
        var none = new SparseVolume();
        Assert.False(VoxelEdit.CarveSphere(none, Pal, new Vector3(0, 0, 0), 5, 255).Any);
    }

    private static byte[] Filled(byte id) { var b = new byte[32768]; Array.Fill(b, id); return b; }

    // ------------------------------------------------------------------------------------------------------ islands

    private static SparseVolume Ground(Int3 originChunk, Int3 chunks, int groundTopLocalVoxels)
    {
        var sv = new SparseVolume(MissingNeighbor.Solid);
        var buf = new byte[32768];
        for (int z = 0; z < chunks.Z; z++) for (int y = 0; y < chunks.Y; y++) for (int x = 0; x < chunks.X; x++)
        {
            Array.Clear(buf);
            if (y == 0)
                for (int zz = 0; zz < 32; zz++) for (int yy = 0; yy < groundTopLocalVoxels; yy++) for (int xx = 0; xx < 32; xx++) buf[xx | yy << 5 | zz << 10] = 1;
            sv.InstallChunk(originChunk + new Int3(x, y, z), buf);
        }
        return sv;
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(-3000, 0, -5000)]
    [InlineData(1 << 25, 0, -(1 << 25))]          // ~ +-2^30 voxels
    [InlineData(-(1 << 25) - 3, 4, (1 << 25))]
    public void FloatingBlock_DetachesAtAnyCoordinate_AndTerrainStays(int cx, int cy, int cz)
    {
        // 3x2x3 chunks; ground fills voxel y 0..7 of the lowest layer; a block floats on a pillar inside
        var origin = new Int3(cx, cy, cz);
        var sv = Ground(origin, new Int3(3, 2, 3), 8);
        int bx = (cx + 1) * 32 + 4, by = cy * 32 + 20, bz = (cz + 1) * 32 + 4;
        int gy = cy * 32;
        Stamps.Box(sv, new Int3(bx + 2, gy + 8, bz + 2), new Int3(bx + 3, by, bz + 3), 1);          // pillar from the ground
        Stamps.Box(sv, new Int3(bx, by, bz), new Int3(bx + 5, by + 5, bz + 5), 1);
        sv.Set(bx + 2, gy + 12, bz + 2, 0);                                                         // cut the pillar
        var islands = Islands.DetachFloatingSparse(sv, Pal, new Int3(bx + 2, gy + 12, bz + 2), new Int3(bx + 2, gy + 12, bz + 2));
        var island = Assert.Single(islands);
        Assert.Equal(125 + (by - (gy + 13)), island.Grid.SolidCount);
        Assert.Equal(new Int3(bx, gy + 13, bz), island.Origin);
        Assert.Equal(0, sv.Get(bx, by, bz));
        Assert.Equal(1, sv.Get(bx + 2, gy + 11, bz + 2));      // stump on the ground stays
        Assert.Equal(1, sv.Get(bx + 20, gy + 3, bz + 20));
    }

    [Fact]
    public void Terrain_TouchingAnUnloadedChunk_IsNeverDetached()
    {
        // a slab hovering in the middle of a resident chunk row, joined to the edge of the resident area
        var sv = new SparseVolume(MissingNeighbor.Solid);
        var buf = new byte[32768];
        sv.InstallChunk(new Int3(10, 5, 10), buf);       // empty chunk
        sv.InstallChunk(new Int3(11, 5, 10), buf);
        // a bar from the first chunk's middle across to x = 63 (the +x edge of the resident area, chunk 12 is missing)
        Stamps.Box(sv, new Int3(10 * 32 + 5, 5 * 32 + 10, 10 * 32 + 5), new Int3(12 * 32, 5 * 32 + 12, 10 * 32 + 8), 1);
        sv.Set(10 * 32 + 6, 5 * 32 + 10, 10 * 32 + 6, 0);
        var kept = Islands.DetachFloatingSparse(sv, Pal, new Int3(10 * 32 + 6, 5 * 32 + 10, 10 * 32 + 6), new Int3(10 * 32 + 6, 5 * 32 + 10, 10 * 32 + 6));
        Assert.Empty(kept);
        Assert.Equal(1, sv.Get(10 * 32 + 20, 5 * 32 + 11, 10 * 32 + 6));

        // the same bar fully inside: detaches (neighbour chunk present all around)
        var sv2 = new SparseVolume(MissingNeighbor.Solid);
        for (int z = 9; z <= 11; z++) for (int y = 4; y <= 6; y++) for (int x = 9; x <= 12; x++) sv2.InstallChunk(new Int3(x, y, z), buf);
        Stamps.Box(sv2, new Int3(10 * 32 + 5, 5 * 32 + 10, 10 * 32 + 5), new Int3(11 * 32 + 20, 5 * 32 + 12, 10 * 32 + 8), 1);
        var gone = Islands.DetachFloatingSparse(sv2, Pal, new Int3(10 * 32 + 6, 5 * 32 + 10, 10 * 32 + 6), new Int3(10 * 32 + 6, 5 * 32 + 10, 10 * 32 + 6));
        Assert.Single(gone);
    }

    [Fact]
    public void Islands_OnVoxelVolume_StillWork_WithRelativeKeys()
    {
        // identical outcome to the absolute-key version: a block far from the lower corner
        var v = new VoxelVolume(new Int3(4, 2, 4));
        v.FillBox(new Int3(0, 0, 0), new Int3(128, 4, 128), 1);
        v.FillBox(new Int3(100, 4, 100), new Int3(101, 10, 101), 1);
        v.FillBox(new Int3(98, 10, 98), new Int3(103, 15, 103), 1);
        v.Set(100, 5, 100, 0);
        var islands = Islands.DetachFloating(v, Pal, new Int3(100, 5, 100), new Int3(100, 5, 100));
        Assert.Single(islands);
    }

    // ------------------------------------------------------------------------------------------------------ cave window

    [Fact]
    public void CaveWindow_EqualsTheFixedGrid_OnTheSameData()
    {
        var vol = new VoxelVolume(new Int3(7, 5, 7));
        var rng = new System.Random(4);
        // random walls with holes: connectivity varies per chunk
        for (int i = 0; i < 40; i++)
        {
            var a = new Int3(rng.Next(0, 200), rng.Next(0, 130), rng.Next(0, 200));
            vol.FillBox(a, a + new Int3(rng.Next(1, 40), rng.Next(1, 30), rng.Next(1, 40)), 1);
        }
        var size = vol.SizeInChunks;
        var grid = new CaveCuller(size);
        for (int z = 0; z < size.Z; z++) for (int y = 0; y < size.Y; y++) for (int x = 0; x < size.X; x++)
            grid.SetConnectivity(new Int3(x, y, z), ChunkConnectivity.Compute(vol, new Int3(x, y, z)));

        // the sparse store holds the same chunks shifted far away; the window is the whole grid
        var shift = new Int3(100000, -77, -250000);
        var sv = new SparseVolume(MissingNeighbor.Solid);
        var buf = new byte[32768];
        for (int z = 0; z < size.Z; z++) for (int y = 0; y < size.Y; y++) for (int x = 0; x < size.X; x++)
        {
            vol.ReadChunk(new Int3(x, y, z), buf);
            sv.InstallChunk(new Int3(x, y, z) + shift, buf);
        }
        var fromSource = new CaveCullerWindow(size, sv);
        var fromFunc = new CaveCullerWindow(size, c => grid.GetConnectivity(c - shift));
        for (int t = 0; t < 30; t++)
        {
            var viewer = new Int3(rng.Next(-2, size.X + 2), rng.Next(-2, size.Y + 2), rng.Next(-2, size.Z + 2));
            int n = grid.Run(viewer);
            Assert.Equal(n, fromSource.Run(viewer + shift, shift));
            Assert.Equal(n, fromFunc.Run(viewer + shift, shift));
            for (int z = 0; z < size.Z; z++) for (int y = 0; y < size.Y; y++) for (int x = 0; x < size.X; x++)
            {
                var c = new Int3(x, y, z);
                Assert.Equal(grid.IsVisible(c), fromSource.IsVisible(c + shift));
                Assert.Equal(grid.IsVisible(c), fromFunc.IsVisible(c + shift));
            }
        }
        Assert.True(fromSource.IsVisible(new Int3(0, 0, 0)));      // outside the window: visible
    }

    [Fact]
    public void CaveWindow_CentresOnTheViewer()
    {
        var w = new CaveCullerWindow(new Int3(5, 3, 5), _ => ChunkConnectivity.AllConnected);
        Assert.Equal(25, w.Run(new Int3(-100, 40, 7)) / 3);
        Assert.Equal(new Int3(-102, 39, 5), w.Origin);
    }
}
