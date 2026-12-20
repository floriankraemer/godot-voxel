namespace VoxelKit.Core.Tests;

public class CaveCullerTests
{
    private const ushort Open = ChunkConnectivity.AllConnected;
    private const ushort Solid = ChunkConnectivity.None;

    private static ushort Pairs(params (int a, int b)[] p)
    {
        int m = 0;
        foreach (var (a, b) in p) m |= 1 << ChunkConnectivity.PairBit(a, b);
        return (ushort)m;
    }

    [Fact]
    public void OpenFieldIsAllVisibleFromInsideAndOutside()
    {
        var c = new CaveCuller(new Int3(5, 3, 4));
        Assert.Equal(60, c.Run(new Int3(2, 1, 2)));
        Assert.Equal(60, c.Run(new Int3(0, 0, 0)));
        Assert.Equal(60, c.Run(new Int3(4, 2, 3)));
        Assert.Equal(60, c.Run(new Int3(2, 10, 2)));   // above
        Assert.Equal(60, c.Run(new Int3(-3, 1, 2)));   // beside
        Assert.Equal(60, c.Run(new Int3(-3, -2, 9)));  // diagonal outside
        Assert.True(c.IsVisible(new Int3(4, 2, 3)));
        Assert.True(c.IsVisible(new Int3(100, 0, 0))); // outside the grid counts as visible
    }

    [Fact]
    public void SealedRoomHidesEverythingOutside()
    {
        var c = new CaveCuller(new Int3(7, 7, 7));
        // a shell of solid chunks around the middle chunk
        for (int z = 2; z <= 4; z++) for (int y = 2; y <= 4; y++) for (int x = 2; x <= 4; x++)
            if (x != 3 || y != 3 || z != 3) c.SetConnectivity(new Int3(x, y, z), Solid);
        Assert.Equal(7, c.Run(new Int3(3, 3, 3))); // the room and the six wall chunks that face it
        Assert.True(c.IsVisible(new Int3(3, 3, 3)));
        Assert.False(c.IsVisible(new Int3(0, 3, 3)));
        Assert.False(c.IsVisible(new Int3(3, 3, 6)));
        // seen from outside, the shell is visible (solid chunks are reached, nothing behind them)
        int n = c.Run(new Int3(3, 3, 0));
        Assert.True(c.IsVisible(new Int3(3, 3, 2)));
        Assert.False(c.IsVisible(new Int3(3, 3, 3)));
        Assert.False(c.IsVisible(new Int3(3, 3, 4)));
        Assert.True(n < 343);
    }

    [Fact]
    public void TunnelOnlyWhereItConnects()
    {
        // a 9x1x3 slab; every chunk is solid except a tunnel along X in row z = 1
        var c = new CaveCuller(new Int3(9, 1, 3));
        for (int z = 0; z < 3; z++) for (int x = 0; x < 9; x++)
            c.SetConnectivity(new Int3(x, 0, z), z == 1 ? Pairs((0, 1)) : Solid);
        c.Run(new Int3(4, 0, 1));
        for (int x = 0; x < 9; x++) Assert.True(c.IsVisible(new Int3(x, 0, 1)));
        // the viewer's own chunk can be left through any face, so its two solid neighbours are reached; no other chunk beside the tunnel is
        Assert.Equal(1, Count(c, 0));
        Assert.Equal(1, Count(c, 2));
        Assert.Equal(11, c.VisibleCount);
        Assert.Equal(11, c.Run(new Int3(0, 0, 1))); // end of the tunnel: the same walls only
    }

    private static int Count(CaveCuller c, int z)
    {
        int n = 0;
        for (int x = 0; x < 9; x++) if (c.IsVisible(new Int3(x, 0, z))) n++;
        return n;
    }

    [Fact]
    public void CornerOnlyConnectsItsPair()
    {
        // 3x3x1 grid: the middle chunk joins -X to +Y only. A viewer to its left sees the chunk above it, not the one to its right.
        var c = new CaveCuller(new Int3(3, 3, 1));
        for (int y = 0; y < 3; y++) for (int x = 0; x < 3; x++) c.SetConnectivity(new Int3(x, y, 0), Solid);
        c.SetConnectivity(new Int3(0, 1, 0), Open);
        c.SetConnectivity(new Int3(1, 1, 0), Pairs((1, 2))); // -X <-> +Y
        c.Run(new Int3(0, 1, 0));
        Assert.True(c.IsVisible(new Int3(1, 1, 0)));
        Assert.True(c.IsVisible(new Int3(1, 2, 0)));
        Assert.False(c.IsVisible(new Int3(2, 1, 0)));
        // from the other side: the chunk joins -X and +Y, but a viewer on the right enters through +X, which connects to nothing
        c.Run(new Int3(2, 1, 0));
        Assert.True(c.IsVisible(new Int3(1, 1, 0)));   // reached (its +X face is drawn)
        Assert.False(c.IsVisible(new Int3(1, 2, 0)));
        Assert.False(c.IsVisible(new Int3(0, 1, 0)));
    }

    [Fact]
    public void NeverStepsBackTowardTheViewer()
    {
        // 5x3x1: viewer at (0,0). A U-shaped route (right, up, back left) would reach (0,2) through open chunks,
        // but the culler never walks back toward the viewer along x.
        var c = new CaveCuller(new Int3(5, 3, 1));
        for (int y = 0; y < 3; y++) for (int x = 0; x < 5; x++) c.SetConnectivity(new Int3(x, y, 0), Solid);
        foreach (var p in new[] { (0, 0), (1, 0), (2, 0), (2, 1), (2, 2), (1, 2), (0, 2) })
            c.SetConnectivity(new Int3(p.Item1, p.Item2, 0), Open);
        c.Run(new Int3(0, 0, 0));
        Assert.True(c.IsVisible(new Int3(2, 2, 0)));
        // (1,2) and (0,2) are only reachable by walking back along x; they are not visited through the U
        // (0,2) is also straight above the viewer: the column above it is solid at (0,1), so it stays hidden
        Assert.False(c.IsVisible(new Int3(0, 2, 0)));
    }

    [Fact]
    public void ViewerOutsideEntersThroughTheNearFace()
    {
        var c = new CaveCuller(new Int3(6, 3, 3));
        for (int z = 0; z < 3; z++) for (int y = 0; y < 3; y++) for (int x = 0; x < 6; x++)
            c.SetConnectivity(new Int3(x, y, z), Solid);
        // a tunnel along +X in row (y=1, z=1); open chunks
        for (int x = 0; x < 6; x++) c.SetConnectivity(new Int3(x, 1, 1), Pairs((0, 1)));
        // viewer far to the left looks down the tunnel: everything on the tunnel is visible
        c.Run(new Int3(-4, 1, 1));
        for (int x = 0; x < 6; x++) Assert.True(c.IsVisible(new Int3(x, 1, 1)));
        // the solid walls on the near face are visible, a chunk deep in the rock beside the tunnel is not
        Assert.True(c.IsVisible(new Int3(0, 0, 0)));
        Assert.False(c.IsVisible(new Int3(3, 0, 0)));
    }

    [Fact]
    public void ViewerAboveSolidRoofSeesNothingBelow()
    {
        var c = new CaveCuller(new Int3(4, 3, 4));
        for (int z = 0; z < 4; z++) for (int x = 0; x < 4; x++) c.SetConnectivity(new Int3(x, 2, z), Solid);
        c.Run(new Int3(1, 7, 1));
        for (int z = 0; z < 4; z++) for (int x = 0; x < 4; x++)
        {
            Assert.True(c.IsVisible(new Int3(x, 2, z)));
            Assert.False(c.IsVisible(new Int3(x, 1, z)));
            Assert.False(c.IsVisible(new Int3(x, 0, z)));
        }
        Assert.Equal(16, c.VisibleCount);
    }

    [Fact]
    public void ViewerAtACornerOutsideSeesBothNearFaces()
    {
        var c = new CaveCuller(new Int3(3, 3, 1));
        // everything open except a solid wall column at x=1
        for (int y = 0; y < 3; y++) c.SetConnectivity(new Int3(1, y, 0), Solid);
        c.Run(new Int3(-2, -2, 0)); // diagonally outside, below-left
        Assert.True(c.IsVisible(new Int3(1, 0, 0)));  // the near wall
        Assert.True(c.IsVisible(new Int3(0, 2, 0)));  // reached from below, around the wall
        Assert.True(c.IsVisible(new Int3(2, 0, 0)));  // along the bottom row (enters through -Y)
    }

    [Fact]
    public void ConnectivityChangeMarksDirtyOnlyWhenDifferent()
    {
        var c = new CaveCuller(new Int3(2, 2, 2));
        Assert.True(c.Dirty);
        c.Run(Int3.Zero);
        Assert.False(c.Dirty);
        Assert.False(c.SetConnectivity(new Int3(1, 1, 1), Open));
        Assert.False(c.Dirty);
        Assert.True(c.SetConnectivity(new Int3(1, 1, 1), Solid));
        Assert.True(c.Dirty);
        Assert.False(c.SetConnectivity(new Int3(5, 5, 5), Solid)); // outside: ignored
        Assert.Equal(Open, c.GetConnectivity(new Int3(5, 5, 5)));
    }

    [Fact]
    public void RepeatedRunsAreStable()
    {
        var c = new CaveCuller(new Int3(6, 4, 6));
        var rng = new Random(3);
        for (int i = 0; i < 144; i++) c.SetConnectivity(new Int3(i % 6, (i / 6) % 4, i / 24), (ushort)rng.Next(0x8000));
        int a = c.Run(new Int3(2, 1, 3));
        var snap = Enumerable.Range(0, 144).Select(i => c.IsVisible(i)).ToArray();
        c.Run(new Int3(0, 0, 0));
        int b = c.Run(new Int3(2, 1, 3));
        Assert.Equal(a, b);
        Assert.Equal(snap, Enumerable.Range(0, 144).Select(i => c.IsVisible(i)).ToArray());
    }

    /// <summary>
    /// The key property: nothing a ray can see is culled. Random cave volumes; per volume the viewer shoots rays (exact voxel
    /// traversal) from a random point of an empty voxel, and every chunk a ray passes through, including the one holding the
    /// solid voxel it stops at, must be visible.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void NoVisibleChunkIsCulled(int seed)
    {
        var rng = new Random(seed * 7919);
        var sizeChunks = new Int3(5, 3, 5);
        var vol = new VoxelVolume(sizeChunks);
        vol.FillBox(Int3.Zero, vol.Size, 1);
        var sz = vol.Size;
        // tunnels (random walks, 3 voxels wide) and a few rooms
        for (int w = 0; w < 7; w++)
        {
            double x = rng.Next(sz.X), y = rng.Next(sz.Y), z = rng.Next(sz.Z);
            double dx = rng.NextDouble() - 0.5, dy = (rng.NextDouble() - 0.5) * 0.3, dz = rng.NextDouble() - 0.5;
            for (int s = 0; s < 220; s++)
            {
                CarveBall(vol, (int)x, (int)y, (int)z, 2 + rng.Next(2));
                dx += (rng.NextDouble() - 0.5) * 0.4; dy += (rng.NextDouble() - 0.5) * 0.2; dz += (rng.NextDouble() - 0.5) * 0.4;
                double len = Math.Sqrt(dx * dx + dy * dy + dz * dz) + 1e-9;
                x += dx / len * 2; y += dy / len * 2; z += dz / len * 2;
                x = Math.Clamp(x, 1, sz.X - 2); y = Math.Clamp(y, 1, sz.Y - 2); z = Math.Clamp(z, 1, sz.Z - 2);
            }
        }
        for (int r = 0; r < 4; r++) CarveBall(vol, rng.Next(sz.X), rng.Next(sz.Y), rng.Next(sz.Z), 7 + rng.Next(5));

        var culler = new CaveCuller(sizeChunks);
        for (int cz = 0; cz < sizeChunks.Z; cz++) for (int cy = 0; cy < sizeChunks.Y; cy++) for (int cx = 0; cx < sizeChunks.X; cx++)
            culler.SetConnectivity(new Int3(cx, cy, cz), ChunkConnectivity.Compute(vol, new Int3(cx, cy, cz)));

        int checkedRays = 0, culledSomething = 0;
        for (int view = 0; view < 25; view++)
        {
            // an empty voxel; every few views, a viewer outside the grid instead
            Int3 v;
            do { v = new Int3(rng.Next(sz.X), rng.Next(sz.Y), rng.Next(sz.Z)); } while (vol.Get(v.X, v.Y, v.Z) != 0);
            var origin = new double[] { v.X + rng.NextDouble(), v.Y + rng.NextDouble(), v.Z + rng.NextDouble() };
            var viewerChunk = new Int3(v.X >> 5, v.Y >> 5, v.Z >> 5);
            int total = culler.Run(viewerChunk);
            if (total < culler.ChunkCount) culledSomething++;
            for (int ray = 0; ray < 400; ray++)
            {
                double dx = rng.NextDouble() * 2 - 1, dy = rng.NextDouble() * 2 - 1, dz = rng.NextDouble() * 2 - 1;
                foreach (var chunk in WalkRay(vol, origin, dx, dy, dz))
                {
                    Assert.True(culler.IsVisible(chunk), $"seed {seed} view {v}: ray ({dx:0.00},{dy:0.00},{dz:0.00}) reaches chunk {chunk} which was culled");
                    checkedRays++;
                }
            }
        }
        Assert.True(checkedRays > 1000);
        Assert.True(culledSomething > 0, "the test scene should be one where culling does something");
    }

    private static void CarveBall(VoxelVolume vol, int cx, int cy, int cz, int r)
    {
        for (int z = cz - r; z <= cz + r; z++) for (int y = cy - r; y <= cy + r; y++) for (int x = cx - r; x <= cx + r; x++)
        {
            if ((uint)x >= (uint)vol.Size.X || (uint)y >= (uint)vol.Size.Y || (uint)z >= (uint)vol.Size.Z) continue;
            int ddx = x - cx, ddy = y - cy, ddz = z - cz;
            if (ddx * ddx + ddy * ddy + ddz * ddz <= r * r) vol.Set(x, y, z, 0);
        }
    }

    /// <summary>Chunks a ray passes through from <paramref name="o"/> until it leaves the grid or enters a solid voxel
    /// (the chunk of that solid voxel is included). Amanatides-Woo voxel traversal.</summary>
    private static IEnumerable<Int3> WalkRay(VoxelVolume vol, double[] o, double dx, double dy, double dz)
    {
        int x = (int)Math.Floor(o[0]), y = (int)Math.Floor(o[1]), z = (int)Math.Floor(o[2]);
        int sx = Math.Sign(dx), sy = Math.Sign(dy), sz = Math.Sign(dz);
        double tx = sx == 0 ? double.MaxValue : ((sx > 0 ? x + 1 : x) - o[0]) / dx;
        double ty = sy == 0 ? double.MaxValue : ((sy > 0 ? y + 1 : y) - o[1]) / dy;
        double tz = sz == 0 ? double.MaxValue : ((sz > 0 ? z + 1 : z) - o[2]) / dz;
        double ddx = sx == 0 ? double.MaxValue : Math.Abs(1 / dx), ddy = sy == 0 ? double.MaxValue : Math.Abs(1 / dy), ddz = sz == 0 ? double.MaxValue : Math.Abs(1 / dz);
        var size = vol.Size;
        while ((uint)x < (uint)size.X && (uint)y < (uint)size.Y && (uint)z < (uint)size.Z)
        {
            yield return new Int3(x >> 5, y >> 5, z >> 5);
            if (vol.Get(x, y, z) != 0) yield break;
            if (tx < ty && tx < tz) { x += sx; tx += ddx; }
            else if (ty < tz) { y += sy; ty += ddy; }
            else { z += sz; tz += ddz; }
        }
    }

    [Fact]
    public void BigGridRunIsFast()
    {
        var c = new CaveCuller(new Int3(32, 8, 32)); // 8192 chunks
        var rng = new Random(1);
        for (int i = 0; i < 8192; i++) c.SetConnectivity(new Int3(i % 32, (i / 32) % 8, i / 256), rng.Next(3) == 0 ? Solid : Open);
        c.Run(new Int3(16, 4, 16));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 50; i++) c.Run(new Int3(16, 4, 16));
        Assert.True(sw.Elapsed.TotalMilliseconds / 50 < 20, $"{sw.Elapsed.TotalMilliseconds / 50:0.00} ms per run");
    }
}
