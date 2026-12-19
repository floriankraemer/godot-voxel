using System.Numerics;

namespace VoxelKit.Core.Tests;

public class VoxelEditTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    private sealed record Reference(int Count, Int3 Min, Int3 Max, HashSet<Int3> Set);

    private static Reference Brute(VoxelGrid g, Func<double, double, double, bool> inside, byte power)
    {
        var set = new HashSet<Int3>();
        int mnx = int.MaxValue, mny = int.MaxValue, mnz = int.MaxValue, mxx = int.MinValue, mxy = int.MinValue, mxz = int.MinValue;
        for (int z = 0; z < g.Size.Z; z++)
            for (int y = 0; y < g.Size.Y; y++)
                for (int x = 0; x < g.Size.X; x++)
                {
                    if (!Pal.CanCarve(g.Get(x, y, z), power)) continue;
                    if (!inside(x + 0.5, y + 0.5, z + 0.5)) continue;
                    set.Add(new Int3(x, y, z));
                    mnx = Math.Min(mnx, x); mny = Math.Min(mny, y); mnz = Math.Min(mnz, z);
                    mxx = Math.Max(mxx, x); mxy = Math.Max(mxy, y); mxz = Math.Max(mxz, z);
                }
        return new Reference(set.Count, new Int3(mnx, mny, mnz), new Int3(mxx, mxy, mxz), set);
    }

    private static Func<double, double, double, bool> SphereTest(Vector3 c, float r) =>
        (x, y, z) => (x - c.X) * (x - c.X) + (y - c.Y) * (y - c.Y) + (z - c.Z) * (z - c.Z) <= (double)r * r;

    private static Func<double, double, double, bool> CapsuleTest(Vector3 a, Vector3 b, float r) => (px, py, pz) =>
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
        double l2 = dx * dx + dy * dy + dz * dz;
        double t = ((px - a.X) * dx + (py - a.Y) * dy + (pz - a.Z) * dz) / l2;
        t = Math.Clamp(t, 0, 1);
        double ex = px - (a.X + t * dx), ey = py - (a.Y + t * dy), ez = pz - (a.Z + t * dz);
        return ex * ex + ey * ey + ez * ez <= (double)r * r;
    };

    private static void AssertMatches(Reference exp, EditResult res, VoxelGrid before, VoxelGrid after)
    {
        Assert.Equal(exp.Count, res.Removed);
        Assert.Equal(exp.Count > 0, res.Any);
        if (exp.Count > 0)
        {
            Assert.Equal(exp.Min, res.Min);
            Assert.Equal(exp.Max, res.Max);
        }
        for (int z = 0; z < before.Size.Z; z++)
            for (int y = 0; y < before.Size.Y; y++)
                for (int x = 0; x < before.Size.X; x++)
                {
                    byte want = exp.Set.Contains(new Int3(x, y, z)) ? (byte)0 : before.Get(x, y, z);
                    Assert.Equal(want, after.Get(x, y, z));
                }
        Assert.Equal(before.SolidCount - exp.Count, after.SolidCount);
    }

    /// <summary>x 0-3 soft (hardness 10), 4-7 hard (200), 8-11 bedrock (255), 12-15 zero hardness.</summary>
    private static VoxelGrid Slabs()
    {
        var g = new VoxelGrid(16, 16, 16);
        for (int z = 0; z < 16; z++)
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                    g.Set(x, y, z, x < 4 ? TestData.Soft : x < 8 ? TestData.Hard : x < 12 ? TestData.Rock : TestData.Zero);
        return g;
    }

    [Fact]
    public void Carve_LeavesIndestructibleVoxels()
    {
        // power 255 takes everything except hardness 255
        var g = Slabs();
        var res = VoxelEdit.CarveSphere(g, Pal, new Vector3(8, 8, 8), 30f, 255);
        Assert.Equal(16 * 16 * 16 - 4 * 16 * 16, res.Removed);
        Assert.Equal(new Int3(0, 0, 0), res.Min);
        Assert.Equal(new Int3(15, 15, 15), res.Max);
        Assert.Equal(4 * 16 * 16, g.SolidCount);
        Assert.Equal(4 * 16 * 16, TestData.CountId(g, TestData.Rock));
        Assert.Equal(0, TestData.CountId(g, TestData.Hard));
        for (int x = 8; x < 12; x++) Assert.Equal(TestData.Rock, g.Get(x, 5, 5));

        // power below the hardness leaves the voxel: 100 takes soft (10) and zero (0), not hard (200) or bedrock
        g = Slabs();
        res = VoxelEdit.CarveSphere(g, Pal, new Vector3(8, 8, 8), 30f, 100);
        Assert.Equal(8 * 16 * 16, res.Removed);
        Assert.Equal(4 * 16 * 16, TestData.CountId(g, TestData.Hard));
        Assert.Equal(4 * 16 * 16, TestData.CountId(g, TestData.Rock));
        Assert.Equal(0, TestData.CountId(g, TestData.Soft));
        Assert.Equal(0, TestData.CountId(g, TestData.Zero));

        // power 9 is below hardness 10 but not below 0
        g = Slabs();
        res = VoxelEdit.CarveSphere(g, Pal, new Vector3(8, 8, 8), 30f, 9);
        Assert.Equal(4 * 16 * 16, res.Removed);
        Assert.Equal(4 * 16 * 16, TestData.CountId(g, TestData.Soft));

        // power exactly equal to the hardness removes the voxel
        g = Slabs();
        res = VoxelEdit.CarveSphere(g, Pal, new Vector3(8, 8, 8), 30f, 200);
        Assert.Equal(12 * 16 * 16, res.Removed);

        // power 0 only removes hardness 0
        g = Slabs();
        res = VoxelEdit.CarveSphere(g, Pal, new Vector3(8, 8, 8), 30f, 0);
        Assert.Equal(4 * 16 * 16, res.Removed);
        Assert.Equal(0, TestData.CountId(g, TestData.Zero));
    }

    [Fact]
    public void Carve_LeavesIndestructibleVoxels_InAVolume_AndOnlyDirtiesWhatChanged()
    {
        var v = new VoxelVolume(new Int3(2, 1, 1));
        v.FillBox(new Int3(0, 0, 0), new Int3(64, 4, 32), TestData.Rock);       // bedrock floor
        v.FillBox(new Int3(0, 4, 0), new Int3(64, 12, 32), TestData.Soft);      // soft material on top
        v.ClearDirty();

        var res = VoxelEdit.CarveSphere(v, Pal, new Vector3(32, 4, 16), 10f, 255);   // reaches deep into the floor
        Assert.True(res.Removed > 0);
        for (int x = 0; x < 64; x++)
            for (int z = 0; z < 32; z++)
                for (int y = 0; y < 4; y++)
                    Assert.Equal(TestData.Rock, v.Get(x, y, z));
        Assert.True(res.Min.Y >= 4);
        Assert.True(v.DirtyCount > 0);

        TestData.DrainDirty(v);
        var none = VoxelEdit.CarveSphere(v, Pal, new Vector3(32, 1, 16), 3f, 255);    // entirely inside bedrock
        Assert.Equal(0, none.Removed);
        Assert.False(none.Any);
        Assert.Empty(none.Samples);
        Assert.Equal(0, v.DirtyCount);
    }

    [Fact]
    public void CarveSphere_MatchesBruteForce_BoundsAndCount()
    {
        var g = TestData.Random(20, 20, 20, 7, 0.8, 6);
        var before = g.Clone();
        var c = new Vector3(7.3f, 8.1f, 9.6f);
        float r = 6.3f;
        var res = VoxelEdit.CarveSphere(g, Pal, c, r, 60);
        AssertMatches(Brute(before, SphereTest(c, r), 60), res, before, g);
    }

    [Theory]
    [InlineData(-1.0f, 4.0f, 4.0f, 3.3f)]     // centre outside on the low side
    [InlineData(9.5f, 8.2f, 3.1f, 4.4f)]      // clipped by the high side
    [InlineData(4.0f, 4.0f, 4.0f, 0.4f)]      // smaller than a voxel: nothing or one voxel, never an error
    [InlineData(4.0f, 4.0f, 4.0f, 40f)]       // swallows the grid
    public void CarveSphere_ClipsToTheTarget_AndMatchesBruteForce(float cx, float cy, float cz, float r)
    {
        var g = TestData.Random(8, 8, 8, 21, 0.9, 6);
        var before = g.Clone();
        var c = new Vector3(cx, cy, cz);
        var res = VoxelEdit.CarveSphere(g, Pal, c, r, 255);
        AssertMatches(Brute(before, SphereTest(c, r), 255), res, before, g);
    }

    [Fact]
    public void CarveSphere_FullyOutsideRemovesNothing()
    {
        var g = TestData.Solid(8, 8, 8);
        var res = VoxelEdit.CarveSphere(g, Pal, new Vector3(100, 100, 100), 5f, 255);
        Assert.Equal(0, res.Removed);
        Assert.Equal(512, g.SolidCount);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-2f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void CarveSphere_InvalidRadiusDoesNothing(float r)
    {
        var g = TestData.Solid(8, 8, 8);
        var res = VoxelEdit.CarveSphere(g, Pal, new Vector3(4, 4, 4), r, 255);
        Assert.Equal(0, res.Removed);
        Assert.Equal(512, g.SolidCount);
    }

    [Fact]
    public void CarveSphere_NonFiniteCentreDoesNothing()
    {
        var g = TestData.Solid(8, 8, 8);
        Assert.Equal(0, VoxelEdit.CarveSphere(g, Pal, new Vector3(float.NaN, 4, 4), 3f, 255).Removed);
        Assert.Equal(0, VoxelEdit.CarveSphere(g, Pal, new Vector3(4, float.PositiveInfinity, 4), 3f, 255).Removed);
        Assert.Equal(512, g.SolidCount);
    }

    [Fact]
    public void CarveSphere_RejectsNullArguments()
    {
        var g = TestData.Solid(2, 2, 2);
        Assert.Throws<ArgumentNullException>(() => VoxelEdit.CarveSphere(null!, Pal, Vector3.Zero, 1f, 1));
        Assert.Throws<ArgumentNullException>(() => VoxelEdit.CarveSphere(g, null!, Vector3.Zero, 1f, 1));
    }

    [Fact]
    public void CarveSphere_RemovedCountOfASmallSphereIsExact()
    {
        // centre on a voxel corner, radius 1.0: the 8 voxels around the corner (centres at distance sqrt(0.75) = 0.866)
        var g = TestData.Solid(6, 6, 6);
        var res = VoxelEdit.CarveSphere(g, Pal, new Vector3(3, 3, 3), 1.0f, 255);
        Assert.Equal(8, res.Removed);
        Assert.Equal(new Int3(2, 2, 2), res.Min);
        Assert.Equal(new Int3(3, 3, 3), res.Max);
        Assert.Equal(8, res.Samples.Count);
    }

    // ---- capsule -------------------------------------------------------------------------------------------------

    [Fact]
    public void CarveCapsule_MatchesBruteForce()
    {
        var g = TestData.Random(24, 24, 24, 5, 0.85, 6);
        var before = g.Clone();
        var a = new Vector3(4.3f, 5.2f, 6.1f);
        var b = new Vector3(17.7f, 12.4f, 9.9f);
        float r = 2.35f;
        var res = VoxelEdit.CarveCapsule(g, Pal, a, b, r, 100);
        var exp = Brute(before, CapsuleTest(a, b, r), 100);
        Assert.True(exp.Count > 50);
        AssertMatches(exp, res, before, g);
    }

    [Theory]
    [InlineData(2.2f, 6.4f, 7.3f, 20.6f, 6.4f, 7.3f)]     // along x
    [InlineData(5.5f, 1.3f, 5.5f, 5.5f, 19.7f, 5.5f)]     // along y
    [InlineData(8.1f, 8.2f, -3.0f, 8.1f, 8.2f, 30.0f)]    // along z, running out of the grid at both ends
    [InlineData(-4.0f, -4.0f, -4.0f, 25.0f, 25.0f, 25.0f)] // diagonal through the whole grid
    public void CarveCapsule_AxisAndDiagonalCases_MatchBruteForce(float ax, float ay, float az, float bx, float by, float bz)
    {
        var g = TestData.Solid(20, 20, 20, TestData.Soft);
        var before = g.Clone();
        var a = new Vector3(ax, ay, az);
        var b = new Vector3(bx, by, bz);
        var res = VoxelEdit.CarveCapsule(g, Pal, a, b, 3.15f, 255);
        AssertMatches(Brute(before, CapsuleTest(a, b, 3.15f), 255), res, before, g);
    }

    [Fact]
    public void CarveCapsule_ZeroLengthEqualsASphere()
    {
        var g1 = TestData.Solid(14, 14, 14);
        var g2 = TestData.Solid(14, 14, 14);
        var p = new Vector3(6.2f, 7.7f, 6.9f);
        var r1 = VoxelEdit.CarveCapsule(g1, Pal, p, p, 4.1f, 255);
        var r2 = VoxelEdit.CarveSphere(g2, Pal, p, 4.1f, 255);
        Assert.Equal(r2.Removed, r1.Removed);
        Assert.True(g1.Data.SequenceEqual(g2.Data));
    }

    [Fact]
    public void CarveCapsule_HonoursHardness_AndInvalidInput()
    {
        var g = Slabs();
        var res = VoxelEdit.CarveCapsule(g, Pal, new Vector3(-5, 8, 8), new Vector3(30, 8, 8), 20f, 255);
        Assert.True(res.Removed > 0);
        Assert.Equal(4 * 16 * 16, TestData.CountId(g, TestData.Rock));

        var s = TestData.Solid(6, 6, 6);
        Assert.Equal(0, VoxelEdit.CarveCapsule(s, Pal, new Vector3(1, 1, 1), new Vector3(4, 4, 4), 0f, 255).Removed);
        Assert.Equal(0, VoxelEdit.CarveCapsule(s, Pal, new Vector3(float.NaN, 1, 1), new Vector3(4, 4, 4), 1f, 255).Removed);
        Assert.Equal(0, VoxelEdit.CarveCapsule(s, Pal, new Vector3(1, 1, 1), new Vector3(4, float.PositiveInfinity, 4), 1f, 255).Removed);
        Assert.Equal(216, s.SolidCount);
    }

    // ---- samples ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Samples_AreCappedSpreadAndAccurate()
    {
        var g = TestData.Solid(24, 24, 24, TestData.Brick);
        var res = VoxelEdit.CarveSphere(g, Pal, new Vector3(12, 12, 12), 11.9f, 255);
        Assert.True(res.Removed > 4000);
        Assert.Equal(EditResult.MaxSamples, res.Samples.Count);
        Assert.Equal(256, EditResult.MaxSamples);

        var positions = res.Samples.Select(s => s.Pos).ToList();
        Assert.Equal(positions.Count, positions.Distinct().Count());
        Assert.All(res.Samples, s =>
        {
            Assert.Equal(TestData.Brick, s.Material);
            Assert.Equal(0, g.Get(s.Pos.X, s.Pos.Y, s.Pos.Z));                   // really removed
            Assert.InRange(s.Pos.X, res.Min.X, res.Max.X);
            Assert.InRange(s.Pos.Y, res.Min.Y, res.Max.Y);
            Assert.InRange(s.Pos.Z, res.Min.Z, res.Max.Z);
        });

        // spread: samples reach across the whole removed region on every axis, in both halves
        int extentX = res.Max.X - res.Min.X;
        Assert.True(positions.Max(p => p.X) - positions.Min(p => p.X) >= extentX * 3 / 4);
        Assert.True(positions.Max(p => p.Y) - positions.Min(p => p.Y) >= (res.Max.Y - res.Min.Y) * 3 / 4);
        Assert.True(positions.Max(p => p.Z) - positions.Min(p => p.Z) >= (res.Max.Z - res.Min.Z) * 3 / 4);
        int midX = (res.Min.X + res.Max.X) / 2;
        int lowHalf = positions.Count(p => p.X <= midX);
        Assert.InRange(lowHalf, 64, 192);
    }

    [Fact]
    public void Samples_ListEveryRemovedVoxelWhenThereAreFewerThanTheCap()
    {
        var g = TestData.Random(12, 12, 12, 2, 0.9, 6);
        var before = g.Clone();
        var c = new Vector3(6.2f, 6.1f, 6.4f);
        var exp = Brute(before, SphereTest(c, 3.3f), 255);
        Assert.InRange(exp.Count, 1, 256);
        var res = VoxelEdit.CarveSphere(g, Pal, c, 3.3f, 255);
        Assert.Equal(exp.Count, res.Samples.Count);
        Assert.Equal(exp.Set, res.Samples.Select(s => s.Pos).ToHashSet());
        Assert.All(res.Samples, s => Assert.Equal(before.Get(s.Pos.X, s.Pos.Y, s.Pos.Z), s.Material));
    }

    [Fact]
    public void Samples_AreDeterministicForTheSameEditOnTheSameData()
    {
        var a = TestData.Solid(24, 24, 24);
        var b = TestData.Solid(24, 24, 24);
        var ra = VoxelEdit.CarveSphere(a, Pal, new Vector3(12, 12, 12), 11f, 255);
        var rb = VoxelEdit.CarveSphere(b, Pal, new Vector3(12, 12, 12), 11f, 255);
        Assert.Equal(ra.Samples, rb.Samples);
    }

    [Fact]
    public void EveryCall_ReturnsAFreshResult()
    {
        var g = TestData.Solid(8, 8, 8);
        var r1 = VoxelEdit.CarveSphere(g, Pal, new Vector3(4, 4, 4), 2f, 255);
        var r2 = VoxelEdit.CarveSphere(g, Pal, new Vector3(4, 4, 4), 2f, 255);   // already empty there
        Assert.NotSame(r1, r2);
        Assert.NotSame(r1.Samples, r2.Samples);
        Assert.True(r1.Removed > 0);
        Assert.Equal(0, r2.Removed);
    }

    [Fact]
    public void Carving_AVolume_MarksChunksDirty()
    {
        var v = new VoxelVolume(new Int3(2, 1, 1));
        v.FillBox(Int3.Zero, new Int3(64, 32, 32), TestData.Soft);
        v.ClearDirty();
        var res = VoxelEdit.CarveSphere(v, Pal, new Vector3(31.5f, 16, 16), 3f, 255);
        Assert.True(res.Removed > 0);
        var d = TestData.DirtySet(v);
        Assert.Contains(new Int3(0, 0, 0), d);
        Assert.Contains(new Int3(1, 0, 0), d);
        Assert.Equal(0, v.Get(31, 16, 16));
        Assert.Equal(0, v.Get(32, 16, 16));
    }
}
