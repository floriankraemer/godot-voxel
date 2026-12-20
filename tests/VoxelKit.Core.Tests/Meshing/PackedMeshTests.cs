using System.Numerics;

namespace VoxelKit.Core.Tests;

/// <summary>The packed render form (MeshData.PackRender, MeshScheduler.PackRender) against the per-vertex math the renderer
/// used to do on the main thread (kept here verbatim as the reference).</summary>
public class PackedMeshTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    private sealed class Reference
    {
        public uint[] PosNrm = [];
        public ushort[] Mat = [];
        public List<Vector3> Table = new();
        public int MinX, MinY, MinZ, MaxX, MaxY, MaxZ;
        public bool Bad;
    }

    private static Reference Compute(MeshData d, float voxelSize)
    {
        int n = d.VertexCount;
        var r = new Reference { PosNrm = new uint[n], Mat = new ushort[n] };
        float inv = 1f / voxelSize;
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        for (int i = 0; i < n; i++)
        {
            Vector3 p = d.Positions[i];
            int x = (int)MathF.Round(p.X * inv), y = (int)MathF.Round(p.Y * inv), z = (int)MathF.Round(p.Z * inv);
            if ((uint)x > 255 || (uint)y > 255 || (uint)z > 255 || MathF.Abs(x * voxelSize - p.X) > 1e-4f
                || MathF.Abs(y * voxelSize - p.Y) > 1e-4f || MathF.Abs(z * voxelSize - p.Z) > 1e-4f)
            {
                r.Bad = true;
                x = Math.Clamp(x, 0, 255); y = Math.Clamp(y, 0, 255); z = Math.Clamp(z, 0, 255);
            }
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
            Vector3 q = d.Normals[i];
            uint axis = q.X > 0.5f ? 0u : q.X < -0.5f ? 1u : q.Y > 0.5f ? 2u : q.Y < -0.5f ? 3u : q.Z > 0.5f ? 4u : 5u;
            r.PosNrm[i] = (uint)x | (uint)y << 8 | (uint)z << 16 | axis << 24;
            var m = new Vector3(d.Params[i].X, d.Params[i].Y, d.Metallic[i]);
            int idx = r.Table.IndexOf(m);
            if (idx < 0) { r.Table.Add(m); idx = r.Table.Count - 1; }
            r.Mat[i] = (ushort)idx;
        }
        r.MinX = minX; r.MinY = minY; r.MinZ = minZ; r.MaxX = maxX; r.MaxY = maxY; r.MaxZ = maxZ;
        return r;
    }

    private static void AssertPacked(MeshData d, float voxelSize)
    {
        Assert.True(d.HasPacked);
        Assert.Equal(voxelSize, d.PackedVoxelSize);
        var r = Compute(d, voxelSize);
        Assert.False(d.PackedOffGrid);
        Assert.False(r.Bad);
        for (int i = 0; i < d.VertexCount; i++)
        {
            Assert.Equal(r.PosNrm[i], d.PackedPosNrm![i]);
            Assert.Equal(r.Mat[i], d.PackedMat![i]);
        }
        Assert.Equal(r.Table.Count, d.PackedMatCount);
        for (int i = 0; i < r.Table.Count; i++) Assert.Equal(r.Table[i], d.PackedMatTable[i]);
        Assert.Equal((r.MinX, r.MinY, r.MinZ, r.MaxX, r.MaxY, r.MaxZ),
            (d.PackedMinX, d.PackedMinY, d.PackedMinZ, d.PackedMaxX, d.PackedMaxY, d.PackedMaxZ));
    }

    [Theory]
    [InlineData(1, 0.08f, true)]
    [InlineData(2, 0.08f, false)]
    [InlineData(3, 0.1f, true)]
    [InlineData(4, 1f, true)]
    [InlineData(5, 0.04f, false)]
    public void PackRender_MatchesPerVertexReference_OnRandomScenes(int seed, float voxelSize, bool bakeAo)
    {
        var g = TestData.Random(32, 32, 32, seed, 0.35, 5);
        var d = new MeshData();
        GreedyMesher.Build(g, Int3.Zero, new Int3(32, 32, 32), Pal, voxelSize, d, withCollision: false, bakeAo);
        Assert.False(d.HasPacked);
        Assert.True(d.VertexCount > 0);
        d.PackRender(voxelSize);
        AssertPacked(d, voxelSize);
    }

    [Fact]
    public void PackRender_ReusesAndGrowsArrays_AndClearDropsFlag()
    {
        var d = new MeshData();
        GreedyMesher.Build(TestData.Random(32, 32, 32, 7, 0.4), Int3.Zero, new Int3(32, 32, 32), Pal, 0.08f, d, false);
        d.PackRender(0.08f);
        var first = d.PackedPosNrm;
        d.PackRender(0.08f);
        Assert.Same(first, d.PackedPosNrm);     // fits: reused
        d.Clear();
        Assert.False(d.HasPacked);

        GreedyMesher.Build(TestData.Random(32, 32, 32, 8, 0.05), Int3.Zero, new Int3(32, 32, 32), Pal, 0.08f, d, false);
        d.PackRender(0.08f);                     // far smaller mesh: the oversized array is replaced
        Assert.True(d.PackedPosNrm!.Length <= 2 * d.VertexCount + 256);
        AssertPacked(d, 0.08f);
    }

    [Fact]
    public void PackRender_FlagsOffGridVertices()
    {
        var d = new MeshData();
        d.EnsureVertexCapacity(4);
        d.Positions[0] = new Vector3(0.081f, 0, 0); // not a voxel corner at 8 cm
        for (int i = 0; i < 4; i++) { d.Normals[i] = new Vector3(0, 1, 0); d.Params[i] = new Vector2(0, 1); }
        d.VertexCount = 4;
        d.PackRender(0.08f);
        Assert.True(d.PackedOffGrid);
        Assert.Equal(2u, d.PackedPosNrm![0] >> 24);
    }

    [Fact]
    public void Scheduler_PackRenderIsOptIn_AndMatchesReference()
    {
        var v = new VoxelVolume(new Int3(2, 1, 2));
        var rng = new System.Random(11);
        for (int i = 0; i < 6000; i++) v.Set(rng.Next(64), rng.Next(32), rng.Next(64), (byte)(1 + rng.Next(4)));
        v.ClearDirty();

        foreach (bool shaderAo in new[] { false, true })
        {
            using var off = new MeshScheduler(v, Pal, 0.08f, 2, shaderAo);
            Assert.False(off.PackRender);
            using var on = new MeshScheduler(v, Pal, 0.08f, 2, shaderAo) { PackRender = true };
            foreach (var c in v.NonEmptyChunks()) { off.Request(c, 0); on.Request(c, 0); }
            TestData.WaitUntil(() => off.Pending > 0 && on.Pending > 0, "queued", 15000);
            int seen = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while ((off.Pending > 0 || on.Pending > 0) && sw.ElapsedMilliseconds < 15000)
            {
                if (off.TryTakeResult(out _, out var a)) { Assert.False(a.HasPacked); off.Return(a); }
                if (on.TryTakeResult(out _, out var b))
                {
                    if (!b.IsEmpty) { AssertPacked(b, 0.08f); seen++; }
                    on.Return(b);
                }
                else Thread.Sleep(1);
            }
            Assert.True(seen > 0);
        }
    }

    [Fact]
    public void Scheduler_PooledBuffer_DoesNotKeepStalePackedFlag()
    {
        var v = new VoxelVolume(new Int3(1, 1, 1));
        v.Set(5, 5, 5, TestData.Soft);
        v.ClearDirty();
        using var s = new MeshScheduler(v, Pal, 0.08f, 1) { PackRender = true };
        s.Request(new Int3(0, 0, 0), 0);
        MeshData? got = null;
        TestData.WaitUntil(() => s.TryTakeResult(out _, out got), "result", 15000);
        Assert.True(got!.HasPacked);
        s.Return(got);
        s.PackRender = false;
        v.Set(6, 5, 5, TestData.Soft);
        s.Request(new Int3(0, 0, 0), 0);
        TestData.WaitUntil(() => s.TryTakeResult(out _, out got), "second result", 15000);
        Assert.False(got!.HasPacked);
    }
}
