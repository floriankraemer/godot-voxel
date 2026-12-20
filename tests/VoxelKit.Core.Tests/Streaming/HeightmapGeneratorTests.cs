using System.Runtime.Intrinsics;

namespace VoxelKit.Tests;

public class HeightmapGeneratorTests
{
    private static HeightmapGenerator Gen(bool scalar = false) => new() { Seed = 7, BaseHeight = 40, Amplitude = 60, Frequency = 1f / 90f, ForceScalar = scalar };

    private static byte[] Run(HeightmapGenerator g, Int3 c, int lod)
    {
        var a = new byte[VoxelVolume.ChunkVolume];
        g.Generate(c, lod, a);
        return a;
    }

    [Fact]
    public void DeterministicAcrossCallsAndThreads()
    {
        var g = Gen();
        var chunks = new List<Int3>();
        for (int x = -3; x < 3; x++) for (int y = -1; y < 4; y++) for (int z = -3; z < 3; z++) chunks.Add(new Int3(x, y, z));
        var first = chunks.Select(c => Run(g, c, 1)).ToArray();
        var second = new byte[chunks.Count][];
        Parallel.For(0, chunks.Count, i => second[i] = Run(g, chunks[i], 1));
        for (int i = 0; i < chunks.Count; i++) Assert.True(first[i].AsSpan().SequenceEqual(second[i]));
    }

    [Fact]
    public void SimdMatchesScalar()
    {
        var s = Gen(false);
        var sc = Gen(true);
        for (int lod = 0; lod <= 3; lod++)
            for (int x = -2; x < 2; x++) for (int y = -1; y < 4; y++) for (int z = -2; z < 2; z++)
                Assert.True(Run(s, new Int3(x, y, z), lod).AsSpan().SequenceEqual(Run(sc, new Int3(x, y, z), lod)), $"{x},{y},{z} lod{lod} simd={Vector256.IsHardwareAccelerated}");
    }

    [Fact]
    public void CoarseCellEqualsFineVoxelAtSamplePoint()
    {
        var g = Gen();
        for (int lod = 1; lod <= 3; lod++)
        {
            int step = 1 << lod, half = step >> 1;
            foreach (var c in new[] { new Int3(0, 0, 0), new Int3(-1, 1, -2), new Int3(2, 0, -1), new Int3(-3, 2, 1) })
            {
                var d = Run(g, c, lod);
                for (int z = 0; z < 32; z += 3) for (int y = 0; y < 32; y += 2) for (int x = 0; x < 32; x += 3)
                {
                    int wx = (c.X * 32 + x) * step + half, wy = (c.Y * 32 + y) * step + half, wz = (c.Z * 32 + z) * step + half;
                    Assert.Equal(g.IdAt(wx, wy, wz), d[x | y << 5 | z << 10]);
                }
            }
        }
        // LOD 0 equals the world function exactly.
        var d0 = Run(g, new Int3(-1, 1, -1), 0);
        for (int i = 0; i < 32768; i += 7)
            Assert.Equal(g.IdAt(-32 + (i & 31), 32 + (i >> 5 & 31), -32 + (i >> 10)), d0[i]);
    }

    [Fact]
    public void UniformNeverContradictsGenerate()
    {
        var g = Gen();
        var rng = new Random(5);
        int uniform = 0;
        for (int i = 0; i < 600; i++)
        {
            var c = new Int3(rng.Next(-20, 20), rng.Next(-3, 8), rng.Next(-20, 20));
            int lod = rng.Next(0, 5);
            if (!g.TryGetUniform(c, lod, out byte id)) continue;
            uniform++;
            Assert.All(Run(g, c, lod), b => Assert.Equal(id, b));
        }
        Assert.True(uniform > 50);
    }

    [Fact]
    public void NegativeChunksProduceSurface()
    {
        var g = Gen();
        var d = Run(g, new Int3(-5, 1, -7), 0);
        Assert.Contains(d, b => b == g.Grass);
        Assert.Contains(d, b => b == 0);
    }
}
