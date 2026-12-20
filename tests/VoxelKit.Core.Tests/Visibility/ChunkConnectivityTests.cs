namespace VoxelKit.Core.Tests;

public class ChunkConnectivityTests
{
    private const int N = VoxelVolume.ChunkSize;

    /// <summary>Straightforward reference: flood fill with a stack over the 32768 ids, one voxel at a time.</summary>
    private static ushort Reference(byte[] ids)
    {
        var seen = new bool[ids.Length];
        int result = 0;
        var stack = new Stack<int>();
        for (int start = 0; start < ids.Length; start++)
        {
            if (ids[start] != 0 || seen[start]) continue;
            int faces = 0;
            seen[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                int i = stack.Pop();
                int x = i & 31, y = (i >> 5) & 31, z = i >> 10;
                if (x == 31) faces |= 1 << 0;
                if (x == 0) faces |= 1 << 1;
                if (y == 31) faces |= 1 << 2;
                if (y == 0) faces |= 1 << 3;
                if (z == 31) faces |= 1 << 4;
                if (z == 0) faces |= 1 << 5;
                void Visit(int j) { if (ids[j] == 0 && !seen[j]) { seen[j] = true; stack.Push(j); } }
                if (x > 0) Visit(i - 1);
                if (x < 31) Visit(i + 1);
                if (y > 0) Visit(i - 32);
                if (y < 31) Visit(i + 32);
                if (z > 0) Visit(i - 1024);
                if (z < 31) Visit(i + 1024);
            }
            for (int a = 0; a < 6; a++)
                for (int b = a + 1; b < 6; b++)
                    if (((faces >> a) & 1) != 0 && ((faces >> b) & 1) != 0) result |= 1 << ChunkConnectivity.PairBit(a, b);
        }
        return (ushort)result;
    }

    [Fact]
    public void PairBitsAreADenseBijection()
    {
        var seen = new HashSet<int>();
        for (int a = 0; a < 6; a++)
            for (int b = a + 1; b < 6; b++)
            {
                int bit = ChunkConnectivity.PairBit(a, b);
                Assert.Equal(bit, ChunkConnectivity.PairBit(b, a));
                Assert.InRange(bit, 0, 14);
                Assert.True(seen.Add(bit));
            }
        Assert.Equal(15, seen.Count);
    }

    [Fact]
    public void UniformChunks()
    {
        var ids = new byte[VoxelVolume.ChunkVolume];
        Assert.Equal(ChunkConnectivity.AllConnected, ChunkConnectivity.Compute(ids));
        Array.Fill(ids, (byte)3);
        Assert.Equal(ChunkConnectivity.None, ChunkConnectivity.Compute(ids));
    }

    [Fact]
    public void StraightTunnelConnectsOnlyItsEnds()
    {
        var ids = new byte[VoxelVolume.ChunkVolume];
        Array.Fill(ids, (byte)1);
        for (int x = 0; x < N; x++) ids[x | (10 << 5) | (10 << 10)] = 0;
        ushort m = ChunkConnectivity.Compute(ids);
        Assert.Equal(1 << ChunkConnectivity.PairBit(0, 1), m);
        Assert.True(ChunkConnectivity.Connected(m, 0, 1));
        Assert.False(ChunkConnectivity.Connected(m, 0, 2));
    }

    [Fact]
    public void ElbowAndPocket()
    {
        var ids = new byte[VoxelVolume.ChunkVolume];
        Array.Fill(ids, (byte)1);
        for (int x = 0; x < 10; x++) ids[x | (5 << 5) | (5 << 10)] = 0;      // from the -X face to x = 9
        for (int y = 5; y < N; y++) ids[9 | (y << 5) | (5 << 10)] = 0;       // up to the +Y face
        ids[20 | (20 << 5) | (20 << 10)] = 0;                                  // a sealed pocket
        Assert.Equal(1 << ChunkConnectivity.PairBit(1, 2), ChunkConnectivity.Compute(ids));
    }

    [Fact]
    public void DiagonalTouchDoesNotConnect()
    {
        // two empty voxels sharing only an edge are not connected (6-connectivity)
        var ids = new byte[VoxelVolume.ChunkVolume];
        Array.Fill(ids, (byte)1);
        ids[0 | (3 << 5) | (3 << 10)] = 0;   // touches -X
        ids[1 | (4 << 5) | (3 << 10)] = 0;   // diagonal neighbour in x/y
        Assert.Equal(ChunkConnectivity.None, ChunkConnectivity.Compute(ids));
    }

    [Theory]
    [InlineData(1, 0.98)]
    [InlineData(2, 0.90)]
    [InlineData(3, 0.75)]
    [InlineData(4, 0.60)]
    [InlineData(5, 0.45)]
    [InlineData(6, 0.30)]
    [InlineData(7, 0.15)]
    public void MatchesReferenceOnRandomChunks(int seed, double solidDensity)
    {
        var rng = new Random(seed);
        var ids = new byte[VoxelVolume.ChunkVolume];
        for (int rep = 0; rep < 12; rep++)
        {
            for (int i = 0; i < ids.Length; i++) ids[i] = rng.NextDouble() < solidDensity ? (byte)1 : (byte)0;
            Assert.Equal(Reference(ids), ChunkConnectivity.Compute(ids));
        }
    }

    [Fact]
    public void MatchesReferenceOnWindingTunnels()
    {
        var rng = new Random(99);
        var ids = new byte[VoxelVolume.ChunkVolume];
        for (int rep = 0; rep < 40; rep++)
        {
            Array.Fill(ids, (byte)1);
            for (int w = 0; w < 4; w++)
            {
                int x = rng.Next(N), y = rng.Next(N), z = rng.Next(N);
                for (int s = 0; s < 150; s++)
                {
                    ids[x | (y << 5) | (z << 10)] = 0;
                    switch (rng.Next(6))
                    {
                        case 0: x = Math.Min(N - 1, x + 1); break;
                        case 1: x = Math.Max(0, x - 1); break;
                        case 2: y = Math.Min(N - 1, y + 1); break;
                        case 3: y = Math.Max(0, y - 1); break;
                        case 4: z = Math.Min(N - 1, z + 1); break;
                        default: z = Math.Max(0, z - 1); break;
                    }
                }
            }
            Assert.Equal(Reference(ids), ChunkConnectivity.Compute(ids));
        }
    }

    [Fact]
    public void VolumeOverloadAndSchedulerAgree()
    {
        var vol = new VoxelVolume(new Int3(3, 2, 3));
        var rng = new Random(5);
        // carve winding tunnels into solid rock
        vol.FillBox(Int3.Zero, vol.Size, 1);
        for (int w = 0; w < 6; w++)
        {
            int x = rng.Next(vol.Size.X), y = rng.Next(vol.Size.Y), z = rng.Next(vol.Size.Z);
            for (int s = 0; s < 400; s++)
            {
                for (int dx = 0; dx < 2; dx++) for (int dy = 0; dy < 2; dy++) vol.Set(Math.Min(x + dx, vol.Size.X - 1), Math.Min(y + dy, vol.Size.Y - 1), z, 0);
                switch (rng.Next(6))
                {
                    case 0: x = Math.Min(vol.Size.X - 1, x + 1); break;
                    case 1: x = Math.Max(0, x - 1); break;
                    case 2: y = Math.Min(vol.Size.Y - 1, y + 1); break;
                    case 3: y = Math.Max(0, y - 1); break;
                    case 4: z = Math.Min(vol.Size.Z - 1, z + 1); break;
                    default: z = Math.Max(0, z - 1); break;
                }
            }
        }
        var pal = TestData.Palette();
        using var sched = new MeshScheduler(vol, pal, 0.1f, 2) { Connectivity = true };
        var chunks = new List<Int3>();
        for (int cz = 0; cz < 3; cz++) for (int cy = 0; cy < 2; cy++) for (int cx = 0; cx < 3; cx++) chunks.Add(new Int3(cx, cy, cz));
        foreach (var c in chunks) sched.Request(c, 0);
        int got = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (got < chunks.Count)
        {
            Assert.True(sw.Elapsed.TotalSeconds < 30, "timeout");
            if (!sched.TryTakeResult(out var c, out var data)) { Thread.Sleep(1); continue; }
            Assert.True(data.HasConnectivity);
            Assert.Equal(ChunkConnectivity.Compute(vol, c), data.Connectivity);
            sched.Return(data);
            got++;
        }
    }

    [Fact]
    public void SchedulerLeavesConnectivityOffByDefault()
    {
        var vol = new VoxelVolume(new Int3(1, 1, 1));
        vol.FillBox(Int3.Zero, new Int3(10, 10, 10), 1);
        using var sched = new MeshScheduler(vol, TestData.Palette(), 0.1f, 1);
        sched.Request(new Int3(0, 0, 0), 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        MeshData? d;
        while (!sched.TryTakeResult(out _, out d)) { Assert.True(sw.Elapsed.TotalSeconds < 30); Thread.Sleep(1); }
        Assert.False(d!.HasConnectivity);
    }

    [Fact]
    public void EnclosedSolidAndEmptyChunksGetResultsWithConnectivity()
    {
        // a 3x3x3 block of chunks: the middle one is solid and walled in (no mesh), the corner ones are empty
        var vol = new VoxelVolume(new Int3(3, 3, 3));
        vol.FillBox(Int3.Zero, vol.Size, 2);
        vol.FillBox(new Int3(0, 0, 0), new Int3(32, 32, 32), 0);
        using var sched = new MeshScheduler(vol, TestData.Palette(), 0.1f, 1) { Connectivity = true };
        sched.Request(new Int3(1, 1, 1), 0);
        sched.Request(new Int3(0, 0, 0), 0);
        var seen = new Dictionary<Int3, ushort>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (seen.Count < 2)
        {
            Assert.True(sw.Elapsed.TotalSeconds < 30);
            if (!sched.TryTakeResult(out var c, out var d)) { Thread.Sleep(1); continue; }
            Assert.True(d.HasConnectivity);
            seen[c] = d.Connectivity;
            sched.Return(d);
        }
        Assert.Equal(ChunkConnectivity.None, seen[new Int3(1, 1, 1)]);
        Assert.Equal(ChunkConnectivity.AllConnected, seen[new Int3(0, 0, 0)]);
    }
}
