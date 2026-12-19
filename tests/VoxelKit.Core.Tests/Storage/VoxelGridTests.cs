namespace VoxelKit.Core.Tests;

public class VoxelGridTests
{
    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 1, 0)]
    [InlineData(-3, 4, 4)]
    public void Constructor_RejectsNonPositiveDimensions(int x, int y, int z)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoxelGrid(x, y, z));
    }

    [Fact]
    public void NewGrid_IsEmptyWithRequestedSize()
    {
        var g = new VoxelGrid(3, 4, 5);
        Assert.Equal(new Int3(3, 4, 5), g.Size);
        Assert.Equal(60, g.Data.Length);
        Assert.Equal(0, g.SolidCount);
    }

    [Fact]
    public void SetGet_RoundTripsAndUsesDocumentedIndexLayout()
    {
        var g = new VoxelGrid(3, 4, 5);
        g.Set(2, 3, 4, 9);
        Assert.Equal(9, g.Get(2, 3, 4));
        Assert.Equal(2 + 3 * (3 + 4 * 4), g.Index(2, 3, 4));
        Assert.Equal(9, g.Data[g.Index(2, 3, 4)]);
        Assert.Equal(1, g.SolidCount);
    }

    [Fact]
    public void OutOfRange_GetReturnsZeroAndSetIsIgnored()
    {
        var g = new VoxelGrid(2, 2, 2);
        g.Set(-1, 0, 0, 5);
        g.Set(0, 2, 0, 5);
        g.Set(0, 0, 100, 5);
        Assert.Equal(0, g.SolidCount);
        Assert.Equal(0, g.Get(-1, 0, 0));
        Assert.Equal(0, g.Get(2, 0, 0));
        Assert.Equal(0, g.Get(0, -7, 0));
        Assert.False(g.InBounds(2, 0, 0));
        Assert.True(g.InBounds(1, 1, 1));
    }

    [Fact]
    public void SolidCount_TracksOverwriteAndClear()
    {
        var g = new VoxelGrid(4, 4, 4);
        g.Set(1, 1, 1, 3);
        g.Set(1, 1, 1, 7);      // overwrite keeps the count
        Assert.Equal(1, g.SolidCount);
        g.Set(2, 2, 2, 7);
        Assert.Equal(2, g.SolidCount);
        g.Set(1, 1, 1, 0);
        Assert.Equal(1, g.SolidCount);
        g.Set(1, 1, 1, 0);      // clearing an empty voxel changes nothing
        Assert.Equal(1, g.SolidCount);
    }

    [Fact]
    public void RecountSolid_FixesCountAfterDirectDataWrites()
    {
        var g = new VoxelGrid(4, 4, 4);
        g.Data[0] = 1;
        g.Data[10] = 2;
        Assert.Equal(0, g.SolidCount);
        g.RecountSolid();
        Assert.Equal(2, g.SolidCount);
    }

    [Fact]
    public void Clone_IsDeepAndKeepsCount()
    {
        var g = TestData.Random(5, 5, 5, 1, 0.4);
        var c = g.Clone();
        Assert.Equal(g.Size, c.Size);
        Assert.Equal(g.SolidCount, c.SolidCount);
        Assert.True(g.Data.SequenceEqual(c.Data));
        c.Set(0, 0, 0, g.Get(0, 0, 0) == 0 ? (byte)8 : (byte)0);
        Assert.False(g.Data.SequenceEqual(c.Data));
    }
}
