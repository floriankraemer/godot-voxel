namespace VoxelKit.Core.Tests;

/// <summary>Opt-in scheduler options used by the streaming terrain: per-chunk collision (<see cref="MeshScheduler.CollisionFilter"/>,
/// <see cref="ResidencyOptions.MaxCollisionLevel"/>) and the geometry hash (<see cref="MeshScheduler.GeometryHash"/>).</summary>
public class StreamingMeshOptionsTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    private static VoxelVolume Terrain(int seed)
    {
        var v = new VoxelVolume(new Int3(1, 1, 1));
        var rng = new System.Random(seed);
        for (int i = 0; i < 3000; i++) v.Set(rng.Next(32), rng.Next(32), rng.Next(32), (byte)(1 + rng.Next(3)));
        v.ClearDirty();
        return v;
    }

    private static MeshData Mesh(MeshScheduler s)
    {
        s.Request(new Int3(0, 0, 0), 0);
        MeshData? got = null;
        TestData.WaitUntil(() => s.TryTakeResult(out _, out got), "result", 15000);
        return got!;
    }

    [Fact]
    public void CollisionFilter_False_SkipsCollisionOnly()
    {
        var v = Terrain(3);
        using var plain = new MeshScheduler(v, Pal, 0.08f, 1);
        using var filtered = new MeshScheduler(v, Pal, 0.08f, 1) { CollisionFilter = _ => false };
        var a = Mesh(plain);
        var b = Mesh(filtered);
        Assert.True(a.CollisionVertexCount > 0);
        Assert.Equal(0, b.CollisionVertexCount);
        Assert.Equal(a.VertexCount, b.VertexCount);
        Assert.Equal(a.IndexCount, b.IndexCount);
        Assert.True(a.Positions.AsSpan(0, a.VertexCount).SequenceEqual(b.Positions.AsSpan(0, b.VertexCount)));
    }

    [Fact]
    public void CollisionFilter_True_KeepsCollision()
    {
        var v = Terrain(4);
        using var plain = new MeshScheduler(v, Pal, 0.08f, 1);
        using var filtered = new MeshScheduler(v, Pal, 0.08f, 1) { CollisionFilter = _ => true };
        var a = Mesh(plain);
        var b = Mesh(filtered);
        Assert.Equal(a.CollisionVertexCount, b.CollisionVertexCount);
    }

    [Fact]
    public void GeometryHash_IsOptIn_AndTellsMeshesApart()
    {
        var v1 = Terrain(5);
        var v2 = Terrain(6);
        using var off = new MeshScheduler(v1, Pal, 0.08f, 1);
        Assert.False(off.GeometryHash);
        Assert.False(Mesh(off).HasGeometryHash);

        using var s1 = new MeshScheduler(v1, Pal, 0.08f, 1) { GeometryHash = true };
        using var s1b = new MeshScheduler(v1, Pal, 0.08f, 2) { GeometryHash = true };
        using var s2 = new MeshScheduler(v2, Pal, 0.08f, 1) { GeometryHash = true };
        var a = Mesh(s1);
        var a2 = Mesh(s1b);
        var b = Mesh(s2);
        Assert.True(a.HasGeometryHash && a2.HasGeometryHash && b.HasGeometryHash);
        Assert.Equal(a.GeometryHash, a2.GeometryHash);      // same voxels: same hash, whichever worker built it
        Assert.NotEqual(a.GeometryHash, b.GeometryHash);
    }

    [Fact]
    public void Residency_MaxCollisionLevel_LimitsCollisionToThoseLevels()
    {
        foreach (int maxLevel in new[] { 0, int.MaxValue })
        {
            var o = new ResidencyOptions
            {
                Clipmap = new ClipmapOptions { Levels = 3, RadiusH = 4, RadiusV = 4 },
                VoxelSize = 0.08f,
                MeshWorkers = 2,
                MaxGeneratorJobs = 64,
                MaxCollisionLevel = maxLevel,
            };
            using var m = new ResidencyManager(new HeightmapGenerator { Seed = 5, BaseHeight = 64, Amplitude = 40, Frequency = 1f / 128f }, Pal, o);
            var focus = new System.Numerics.Vector3(500 * 0.08f, 70 * 0.08f, 900 * 0.08f);
            int[] shows = new int[3], withCollision = new int[3];
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!(m.Settled && m.Layout.Initialised))
            {
                Assert.True(sw.Elapsed.TotalSeconds < 20, "did not settle");
                m.Update(focus, default, 0.016f);
                foreach (var e in m.Events)
                    if (e.Show && e.Mesh != null) { shows[e.Lod]++; if (e.Mesh.CollisionVertexCount > 0) withCollision[e.Lod]++; }
                Thread.Sleep(1);
            }
            Assert.True(withCollision[0] > 0);
            for (int lod = 1; lod < 3; lod++)
            {
                Assert.True(shows[lod] > 0);
                if (maxLevel == 0) Assert.Equal(0, withCollision[lod]);
                else Assert.True(withCollision[lod] > 0);
            }
        }
    }
}
