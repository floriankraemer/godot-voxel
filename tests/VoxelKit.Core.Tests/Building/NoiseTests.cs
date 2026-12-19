namespace VoxelKit.Core.Tests;

public class NoiseTests
{
    [Fact]
    public void Hash_IsDeterministicAndDependsOnEveryInput()
    {
        Assert.Equal(Noise.Hash(3, 4, 5, 6), Noise.Hash(3, 4, 5, 6));
        var seen = new HashSet<uint>
        {
            Noise.Hash(3, 4, 5, 6), Noise.Hash(4, 4, 5, 6), Noise.Hash(3, 5, 5, 6), Noise.Hash(3, 4, 6, 6), Noise.Hash(3, 4, 5, 7),
        };
        Assert.Equal(5, seen.Count);
        Assert.NotEqual(Noise.Hash(1, 2, 3, 0), Noise.Hash(3, 2, 1, 0));   // not symmetric in the coordinates
        Assert.NotEqual(Noise.Hash(-1, 0, 0, 0), Noise.Hash(1, 0, 0, 0));
    }

    [Fact]
    public void Hash_SpreadsOverTheWholeRange()
    {
        int lowBitSet = 0, highBitSet = 0;
        for (int i = 0; i < 4096; i++)
        {
            uint h = Noise.Hash(i, i * 3, -i, 17);
            if ((h & 1) != 0) lowBitSet++;
            if ((h & 0x80000000u) != 0) highBitSet++;
        }
        Assert.InRange(lowBitSet, 1800, 2300);
        Assert.InRange(highBitSet, 1800, 2300);
    }

    [Fact]
    public void Hash01_StaysInTheHalfOpenUnitInterval_WithRoughlyUniformMean()
    {
        double sum = 0;
        const int n = 20000;
        for (int i = 0; i < n; i++)
        {
            float f = Noise.Hash01(i, i ^ 5, i % 7, 3);
            Assert.True(f >= 0f && f < 1f);
            sum += f;
        }
        Assert.InRange(sum / n, 0.48, 0.52);
    }

    [Fact]
    public void Value_IsContinuous_InRange_AndEqualsTheLatticeHashOnLatticePoints()
    {
        Assert.Equal(Noise.Hash01(2, 3, 4, 9), Noise.Value(2f, 3f, 4f, 9));
        Assert.Equal(Noise.Hash01(-2, 0, 7, 9), Noise.Value(-2f, 0f, 7f, 9));
        float prev = Noise.Value(0f, 0.5f, 0.25f, 4);
        for (int i = 1; i <= 2000; i++)
        {
            float x = i * 0.01f;
            float v = Noise.Value(x, 0.5f, 0.25f, 4);
            Assert.InRange(v, 0f, 1f);
            Assert.True(MathF.Abs(v - prev) < 0.06f, "value noise jumped between neighbouring samples");
            prev = v;
        }
    }

    [Fact]
    public void Fbm_IsInRange_Deterministic_AndSeedDependent()
    {
        double diff = 0;
        for (int i = 0; i < 500; i++)
        {
            float x = i * 0.37f, y = i * 0.11f, z = i * 0.23f;
            float a = Noise.Fbm(x, y, z, 4, 1);
            Assert.InRange(a, 0f, 1f);
            Assert.Equal(a, Noise.Fbm(x, y, z, 4, 1));
            diff += MathF.Abs(a - Noise.Fbm(x, y, z, 4, 2));
        }
        Assert.True(diff > 5, "different seeds should give different fields");
        Assert.Equal(Noise.Fbm(1.5f, 2.5f, 3.5f, 1, 7), Noise.Fbm(1.5f, 2.5f, 3.5f, 0, 7));   // octaves below 1 act as 1
        Assert.Equal(Noise.Value(1.5f, 2.5f, 3.5f, 7), Noise.Fbm(1.5f, 2.5f, 3.5f, 1, 7));
    }
}
