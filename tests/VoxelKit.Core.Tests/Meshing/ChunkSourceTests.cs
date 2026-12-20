namespace VoxelKit.Core.Tests;

/// <summary>A VoxelVolume shifted by a chunk offset and unbounded: an IChunkSource with negative and huge chunk coordinates.</summary>
internal sealed class ShiftedSource : IChunkSource
{
    private readonly VoxelVolume _v;
    private readonly Int3 _off;
    public ShiftedSource(VoxelVolume v, Int3 off) { _v = v; _off = off; }
    public bool ChunkInBounds(Int3 chunk) => true;
    public byte[]? ChunkRaw(Int3 chunk, out byte uniform, out int solid) => _v.ChunkRaw(chunk - _off, out uniform, out solid);
    public uint ChunkVersion(Int3 chunk) => _v.ChunkVersion(chunk - _off);
}

public class ChunkSourceTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    private static VoxelVolume RandomVolume()
    {
        var v = new VoxelVolume(new Int3(2, 2, 2));
        var rng = new System.Random(11);
        for (int i = 0; i < 6000; i++) v.Set(rng.Next(64), rng.Next(64), rng.Next(64), (byte)(1 + rng.Next(3)));
        v.FillBox(new Int3(0, 0, 0), new Int3(32, 32, 32), TestData.Soft); // a solid chunk, exercises the walled-in early exit
        v.ClearDirty();
        return v;
    }

    private static Dictionary<Int3, MeshData> Collect(MeshScheduler s, Int3 off, IEnumerable<Int3> chunks)
    {
        foreach (var c in chunks) s.Request(c + off, 0);
        var got = new Dictionary<Int3, MeshData>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (s.Pending > 0 || got.Count < 0)
        {
            if (s.TryTakeResult(out var c, out var d)) got[c - off] = d;
            else if (sw.ElapsedMilliseconds > 15000) Assert.Fail("did not drain");
            else Thread.Sleep(1);
        }
        return got;
    }

    [Theory]
    [InlineData(-7, -3, -100)]
    [InlineData(1_000_000, 70_000_000, -60_000_000)]
    [InlineData(int.MinValue / 2, 5, int.MaxValue / 2 - 10)]
    public void UnboundedSource_GivesTheSameMeshesAsTheVolume(int ox, int oy, int oz)
    {
        var v = RandomVolume();
        var off = new Int3(ox, oy, oz);
        var chunks = new List<Int3>();
        for (int z = -1; z <= 2; z++) for (int y = -1; y <= 2; y++) for (int x = -1; x <= 2; x++) chunks.Add(new Int3(x, y, z));

        using var a = new MeshScheduler(v, Pal, 0.08f, 2);
        using var b = new MeshScheduler(new ShiftedSource(v, off), Pal, 0.08f, 2);
        var expected = Collect(a, Int3.Zero, chunks.Where(c => v.ChunkInBounds(c)));
        var actual = Collect(b, off, chunks);

        Assert.Equal(chunks.Count, actual.Count);                 // out-of-volume chunks still deliver (empty) results
        foreach (var (c, d) in actual)
        {
            if (expected.TryGetValue(c, out var e)) Assert.True(MeshCheck.SameMesh(e, d), $"chunk {c} differs");
            else Assert.True(d.IsEmpty, $"chunk {c} should be empty");
        }
    }

    [Fact]
    public void UnboundedSource_EditedChunkIsRemeshed_AndPriorityOrderWorksForNegativeChunks()
    {
        var v = RandomVolume();
        var off = new Int3(-50, -9, -4000);
        using var s = new MeshScheduler(new ShiftedSource(v, off), Pal, 0.08f, 1);
        var c0 = new Int3(0, 0, 0) + off;
        s.Request(c0, 5);
        s.Request(c0, 1); // re-request while queued or done: one result
        var sw = System.Diagnostics.Stopwatch.StartNew();
        MeshData? d;
        Int3 got;
        while (!s.TryTakeResult(out got, out d!)) { Assert.True(sw.ElapsedMilliseconds < 15000); Thread.Sleep(1); }
        Assert.Equal(c0, got);
        s.Return(d);

        v.Set(5, 5, 5, 0);
        s.Request(c0, 0);
        while (!s.TryTakeResult(out got, out d!)) { Assert.True(sw.ElapsedMilliseconds < 15000); Thread.Sleep(1); }
        Assert.Equal(c0, got);
        var direct = MeshCheck.Build(v, Pal, 0.08f, true, Int3.Zero, new Int3(32, 32, 32));
        Assert.True(MeshCheck.SameMesh(direct, d));
        s.Return(d);
        Assert.Equal(0, s.Pending);
        Assert.False(s.TryTakeResult(out _, out _));
    }

    [Fact]
    public void Reprioritize_WorksForNegativeChunkCoordinates()
    {
        var v = new VoxelVolume(new Int3(1, 1, 1));
        v.Set(3, 3, 3, TestData.Soft);
        var off = new Int3(-1000, -1000, -1000);
        using var s = new MeshScheduler(new ShiftedSource(v, off), Pal, 0.08f, 1);
        // Many chunks are queued; reprioritize towards one of them must not throw or lose jobs.
        for (int i = 0; i < 200; i++) s.Request(new Int3(-2000 + i, -5, 40), 100 + i);
        s.Reprioritize(new System.Numerics.Vector3(-1900f, -5f, 40f));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int n = 0;
        while (s.Pending > 0 || n < 200)
        {
            if (s.TryTakeResult(out _, out var d)) { s.Return(d); n++; }
            else { Assert.True(sw.ElapsedMilliseconds < 15000); Thread.Sleep(1); }
        }
        Assert.Equal(200, n);
    }
}
