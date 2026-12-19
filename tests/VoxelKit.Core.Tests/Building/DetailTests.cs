namespace VoxelKit.Core.Tests;

public class DetailTests
{
    private const byte S = TestData.Soft;

    /// <summary>A solid wall 24 x 12 x 4 at (4,4,4) inside a 40 x 20 x 12 grid.</summary>
    private static VoxelGrid Wall()
    {
        var g = new VoxelGrid(40, 20, 12);
        Stamps.Box(g, new Int3(4, 4, 4), new Int3(28, 16, 8), S);
        return g;
    }

    private static readonly Int3 WallMin = new(4, 4, 4);
    private static readonly Int3 WallMax = new(28, 16, 8);

    private static bool Open(VoxelGrid g, int x, int y, int z) => g.InBounds(x, y, z) && g.Get(x, y, z) == 0;

    private static bool IsSurface(VoxelGrid g, int x, int y, int z) =>
        g.Get(x, y, z) != 0 && (Open(g, x - 1, y, z) || Open(g, x + 1, y, z) || Open(g, x, y - 1, z) || Open(g, x, y + 1, z)
                                || Open(g, x, y, z - 1) || Open(g, x, y, z + 1));

    private static int ExposedAxes(VoxelGrid g, int x, int y, int z) =>
        ((Open(g, x - 1, y, z) || Open(g, x + 1, y, z)) ? 1 : 0)
        + ((Open(g, x, y - 1, z) || Open(g, x, y + 1, z)) ? 1 : 0)
        + ((Open(g, x, y, z - 1) || Open(g, x, y, z + 1)) ? 1 : 0);

    private static void AssertOutsideUnchanged(VoxelGrid before, VoxelGrid after, Int3 min, Int3 max)
    {
        for (int z = 0; z < before.Size.Z; z++)
            for (int y = 0; y < before.Size.Y; y++)
                for (int x = 0; x < before.Size.X; x++)
                {
                    bool inside = x >= min.X && x < max.X && y >= min.Y && y < max.Y && z >= min.Z && z < max.Z;
                    if (!inside) Assert.Equal(before.Get(x, y, z), after.Get(x, y, z));
                }
    }

    // ---- bricks ------------------------------------------------------------------------------------------------------

    [Fact]
    public void Bricks_PaintMortarJointsAndShadedBricks_WithoutChangingTheShape()
    {
        var g = Wall();
        g.Set(10, 5, 5, 9);                       // a different material inside the box: not the target
        var before = g.Clone();
        ReadOnlySpan<byte> shades = [2, 3, 5];
        Detail.Bricks(g, WallMin, WallMax, S, shades, 7, 6, 4, 1);

        Assert.Equal(before.SolidCount, g.SolidCount);
        Assert.Equal(9, g.Get(10, 5, 5));
        AssertOutsideUnchanged(before, g, WallMin, WallMax);

        var seen = new HashSet<byte>();
        for (int z = 4; z < 8; z++)
            for (int y = 4; y < 16; y++)
                for (int x = 4; x < 28; x++)
                {
                    byte id = g.Get(x, y, z);
                    if (id == 9) continue;
                    Assert.Contains(id, new byte[] { 2, 3, 5, 7 });
                    seen.Add(id);
                    // every course's last row (y % 4 == 3) is a continuous bed joint
                    if (y % 4 == 3) Assert.Equal(7, id);
                }
        Assert.Contains((byte)7, seen);
        Assert.True(seen.Count(i => i != 7) >= 2, "expected at least two brick shades");
        // between the joints there are bricks
        Assert.Contains(Enumerable.Range(4, 24).Select(x => g.Get(x, 5, 5)), id => id != 7);
    }

    [Fact]
    public void Bricks_AreDeterministicPerSeed_AndDifferBetweenSeeds()
    {
        ReadOnlySpan<byte> shades = [2, 3, 5];
        var a = Wall(); Detail.Bricks(a, WallMin, WallMax, S, shades, 7, 6, 4, 11);
        var b = Wall(); Detail.Bricks(b, WallMin, WallMax, S, shades, 7, 6, 4, 11);
        var c = Wall(); Detail.Bricks(c, WallMin, WallMax, S, shades, 7, 6, 4, 12);
        Assert.True(a.Data.SequenceEqual(b.Data));
        Assert.False(a.Data.SequenceEqual(c.Data));
    }

    [Fact]
    public void Bricks_WithTargetZeroPaintAnySolidVoxel()
    {
        var g = Wall();
        g.Set(10, 5, 5, 9);
        ReadOnlySpan<byte> shades = [2];
        Detail.Bricks(g, WallMin, WallMax, 0, shades, 7, 6, 4, 1);
        Assert.NotEqual(9, g.Get(10, 5, 5));
    }

    // ---- seams, rivets -----------------------------------------------------------------------------------------------

    [Fact]
    public void PanelSeams_OnlyTouchSurfaceVoxels_AndAreDeterministic()
    {
        var g = Wall();
        var before = g.Clone();
        Detail.PanelSeams(g, WallMin, WallMax, S, 8, 6, 5, 3);
        Assert.Equal(before.SolidCount, g.SolidCount);
        int seams = 0;
        for (int z = 0; z < 12; z++)
            for (int y = 0; y < 20; y++)
                for (int x = 0; x < 40; x++)
                    if (g.Get(x, y, z) != before.Get(x, y, z))
                    {
                        seams++;
                        Assert.Equal(8, g.Get(x, y, z));
                        Assert.True(IsSurface(before, x, y, z), $"seam written inside the material at ({x},{y},{z})");
                    }
        Assert.True(seams > 20);
        AssertOutsideUnchanged(before, g, WallMin, WallMax);

        var again = Wall();
        Detail.PanelSeams(again, WallMin, WallMax, S, 8, 6, 5, 3);
        Assert.True(again.Data.SequenceEqual(g.Data));
    }

    [Fact]
    public void Rivets_OnlyReplaceSurfaceVoxelsOfTheTarget()
    {
        var g = Wall();
        var before = g.Clone();
        Detail.Rivets(g, WallMin, WallMax, S, 8, 4, 2);
        Assert.Equal(before.SolidCount, g.SolidCount);
        int rivets = 0;
        for (int z = 0; z < 12; z++)
            for (int y = 0; y < 20; y++)
                for (int x = 0; x < 40; x++)
                    if (g.Get(x, y, z) != before.Get(x, y, z))
                    {
                        rivets++;
                        Assert.Equal(8, g.Get(x, y, z));
                        Assert.True(IsSurface(before, x, y, z));
                    }
        Assert.True(rivets > 10);
        AssertOutsideUnchanged(before, g, WallMin, WallMax);
    }

    [Fact]
    public void SurfaceTests_TreatCellsOutsideTheVolumeAsSolid()
    {
        // the whole grid is solid: with the outside counted as solid there is no surface at all
        var g = TestData.Solid(16, 16, 16);
        var before = g.Clone();
        Detail.PanelSeams(g, Int3.Zero, new Int3(16, 16, 16), S, 8, 4, 4, 1);
        Detail.Rivets(g, Int3.Zero, new Int3(16, 16, 16), S, 8, 3, 1);
        Detail.Weather(g, Int3.Zero, new Int3(16, 16, 16), S, 1f, 1);
        Assert.True(g.Data.SequenceEqual(before.Data), "boundary voxels were treated as exposed");

        // the same holds on a volume
        var v = new VoxelVolume(new Int3(1, 1, 1));
        v.FillBox(Int3.Zero, new Int3(32, 32, 32), S);
        Detail.Weather(v, Int3.Zero, new Int3(32, 32, 32), S, 1f, 5);
        Detail.Rivets(v, Int3.Zero, new Int3(32, 32, 32), S, 8, 3, 1);
        Assert.Equal(32768, TestData.CountId(v, S));
    }

    // ---- weather and rubble ------------------------------------------------------------------------------------------

    private static VoxelGrid Block()
    {
        var g = new VoxelGrid(28, 28, 28);
        Stamps.Box(g, new Int3(4, 4, 4), new Int3(24, 24, 24), S);
        return g;
    }

    [Fact]
    public void Weather_OnlyRemovesConvexEdgeAndCornerVoxels()
    {
        var g = Block();
        var before = g.Clone();
        Detail.Weather(g, Int3.Zero, new Int3(28, 28, 28), S, 1f, 3);

        Assert.True(g.SolidCount < before.SolidCount, "expected some chipping");
        for (int z = 0; z < 28; z++)
            for (int y = 0; y < 28; y++)
                for (int x = 0; x < 28; x++)
                {
                    byte b = before.Get(x, y, z), a = g.Get(x, y, z);
                    if (a == b) continue;
                    Assert.Equal(0, a);                                              // only removes
                    Assert.True(ExposedAxes(before, x, y, z) >= 2, $"flat face or interior voxel removed at ({x},{y},{z})");
                }
        Assert.Equal(S, g.Get(14, 4, 14));      // middle of the bottom face
        Assert.Equal(S, g.Get(14, 14, 14));     // interior
    }

    [Fact]
    public void Weather_AmountZeroDoesNothing_AndMoreAmountRemovesMore_AndIsDeterministic()
    {
        var none = Block();
        Detail.Weather(none, Int3.Zero, new Int3(28, 28, 28), S, 0f, 3);
        Assert.True(none.Data.SequenceEqual(Block().Data));

        var low = Block(); Detail.Weather(low, Int3.Zero, new Int3(28, 28, 28), S, 0.15f, 4);
        var high = Block(); Detail.Weather(high, Int3.Zero, new Int3(28, 28, 28), S, 0.9f, 4);
        Assert.True(high.SolidCount < low.SolidCount);
        Assert.True(low.SolidCount <= Block().SolidCount);

        var again = Block(); Detail.Weather(again, Int3.Zero, new Int3(28, 28, 28), S, 0.9f, 4);
        Assert.True(again.Data.SequenceEqual(high.Data));
    }

    private static VoxelGrid Floor()
    {
        var g = new VoxelGrid(24, 10, 24);
        Stamps.Box(g, Int3.Zero, new Int3(24, 2, 24), S);
        g.Set(6, 2, 6, TestData.Brick);          // loose pieces already lying on the floor
        g.Set(7, 2, 6, TestData.Brick);
        return g;
    }

    [Fact]
    public void Rubble_OnlyAddsVoxels_OnEmptyCells_InsideTheBox_WithTheGivenMaterials()
    {
        var g = Floor();
        var before = g.Clone();
        ReadOnlySpan<byte> mats = [5, 6];
        var min = new Int3(0, 2, 0);
        var max = new Int3(24, 8, 24);
        Detail.Rubble(g, min, max, mats, 0.1f, 3, 1);

        Assert.True(g.SolidCount > before.SolidCount + 20, "expected rubble piles");
        for (int z = 0; z < 24; z++)
            for (int y = 0; y < 10; y++)
                for (int x = 0; x < 24; x++)
                {
                    byte b = before.Get(x, y, z), a = g.Get(x, y, z);
                    if (b != 0) { Assert.Equal(b, a); continue; }               // never overwrites or removes
                    if (a == 0) continue;
                    Assert.Contains(a, new byte[] { 5, 6 });
                    Assert.True(y >= 2 && y < 8, "rubble outside the box");
                    Assert.NotEqual(0, g.Get(x, y - 1, z));                     // never floating: something below
                }
    }

    [Fact]
    public void Rubble_IsDeterministicPerSeed_AndDiffersBetweenSeeds()
    {
        ReadOnlySpan<byte> mats = [5, 6];
        var min = new Int3(0, 2, 0);
        var max = new Int3(24, 8, 24);
        var a = Floor(); Detail.Rubble(a, min, max, mats, 0.1f, 3, 5);
        var b = Floor(); Detail.Rubble(b, min, max, mats, 0.1f, 3, 5);
        var c = Floor(); Detail.Rubble(c, min, max, mats, 0.1f, 3, 6);
        Assert.True(a.Data.SequenceEqual(b.Data));
        Assert.False(a.Data.SequenceEqual(c.Data));
    }

    [Fact]
    public void Rubble_DegenerateArgumentsDoNothing()
    {
        ReadOnlySpan<byte> mats = [5];
        ReadOnlySpan<byte> noMats = [];
        var expected = Floor().Data.ToArray();
        var g = Floor();
        Detail.Rubble(g, new Int3(0, 2, 0), new Int3(24, 8, 24), mats, 0f, 3, 1);
        Detail.Rubble(g, new Int3(0, 2, 0), new Int3(24, 8, 24), mats, 0.5f, 0, 1);
        Detail.Rubble(g, new Int3(0, 2, 0), new Int3(24, 8, 24), noMats, 0.5f, 3, 1);
        Detail.Rubble(g, new Int3(30, 2, 0), new Int3(40, 8, 24), mats, 0.5f, 3, 1);   // outside the grid
        Assert.True(g.Data.SequenceEqual(expected));
    }

    // ---- grime ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Grime_MovesVoxelsDownTheRampOnly_AndKeepsTheShape()
    {
        var g = TestData.Solid(20, 20, 20, 1);
        g.Set(3, 3, 3, 9);          // not in the ramp
        g.Set(4, 4, 4, 4);          // already the darkest ramp entry
        ReadOnlySpan<byte> ramp = [1, 2, 3, 4];
        Detail.Grime(g, Int3.Zero, new Int3(20, 20, 20), ramp, 0.5f, 6f, 2, 5);

        Assert.Equal(8000, g.SolidCount);
        Assert.Equal(9, g.Get(3, 3, 3));
        Assert.Equal(4, g.Get(4, 4, 4));
        int darker = 0, same = 0;
        for (int z = 0; z < 20; z++)
            for (int y = 0; y < 20; y++)
                for (int x = 0; x < 20; x++)
                {
                    if ((x, y, z) == (3, 3, 3) || (x, y, z) == (4, 4, 4)) continue;
                    byte id = g.Get(x, y, z);
                    Assert.InRange(id, (byte)1, (byte)3);        // started at 1, at most maxSteps = 2 places darker
                    if (id == 1) same++; else darker++;
                }
        Assert.True(darker > 100 && same > 100, $"coverage 0.5 should change a good share: darker {darker}, same {same}");
    }

    [Fact]
    public void Grime_IsDeterministic_SeedDependent_AndIgnoresDegenerateRamps()
    {
        ReadOnlySpan<byte> ramp = [1, 2, 3, 4];
        var a = TestData.Solid(16, 16, 16, 1); Detail.Grime(a, Int3.Zero, new Int3(16, 16, 16), ramp, 0.6f, 5f, 3, 8);
        var b = TestData.Solid(16, 16, 16, 1); Detail.Grime(b, Int3.Zero, new Int3(16, 16, 16), ramp, 0.6f, 5f, 3, 8);
        var c = TestData.Solid(16, 16, 16, 1); Detail.Grime(c, Int3.Zero, new Int3(16, 16, 16), ramp, 0.6f, 5f, 3, 9);
        Assert.True(a.Data.SequenceEqual(b.Data));
        Assert.False(a.Data.SequenceEqual(c.Data));

        ReadOnlySpan<byte> single = [1];
        var d = TestData.Solid(8, 8, 8, 1);
        Detail.Grime(d, Int3.Zero, new Int3(8, 8, 8), single, 1f, 4f, 2, 1);
        Detail.Grime(d, Int3.Zero, new Int3(8, 8, 8), ramp, 0f, 4f, 2, 1);
        Detail.Grime(d, Int3.Zero, new Int3(8, 8, 8), ramp, 1f, 4f, 0, 1);
        Assert.Equal(512, TestData.CountId(d, 1));
    }

    [Fact]
    public void Grime_StaysInsideTheBox()
    {
        var g = TestData.Solid(16, 16, 16, 1);
        var before = g.Clone();
        ReadOnlySpan<byte> ramp = [1, 2, 3];
        Detail.Grime(g, new Int3(4, 4, 4), new Int3(12, 12, 12), ramp, 1f, 3f, 2, 2);
        AssertOutsideUnchanged(before, g, new Int3(4, 4, 4), new Int3(12, 12, 12));
        Assert.True(TestData.CountId(g, 1) < 4096);
    }

    [Fact]
    public void AllPasses_ClipAnOversizedBoxToTheTarget()
    {
        var g = Wall();
        ReadOnlySpan<byte> shades = [2];
        ReadOnlySpan<byte> ramp = [1, 2];
        ReadOnlySpan<byte> mats = [5];
        var lo = new Int3(-50, -50, -50);
        var hi = new Int3(500, 500, 500);
        Detail.Bricks(g, lo, hi, S, shades, 7, 6, 4, 1);
        Detail.PanelSeams(g, lo, hi, 2, 8, 4, 4, 1);
        Detail.Rivets(g, lo, hi, 2, 8, 4, 1);
        Detail.Weather(g, lo, hi, 2, 0.5f, 1);
        Detail.Grime(g, lo, hi, ramp, 0.5f, 4f, 1, 1);
        Detail.Rubble(g, lo, hi, mats, 0.05f, 2, 1);
        Assert.True(g.SolidCount > 0);
    }
}
