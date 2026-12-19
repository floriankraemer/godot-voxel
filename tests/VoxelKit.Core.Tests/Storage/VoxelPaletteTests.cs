namespace VoxelKit.Core.Tests;

public class VoxelPaletteTests
{
    [Fact]
    public void Add_ReturnsConsecutiveIdsFromOne()
    {
        var p = new VoxelPalette();
        Assert.Equal(1, p.Count);
        var m = new VoxelMaterial(0xFF0000FF, 0.5f, 0, 0, MatClass.Stone, 10);
        Assert.Equal(1, p.Add(m));
        Assert.Equal(2, p.Add(m));
        Assert.Equal(3, p.Count);
        Assert.Equal(m, p[1]);
    }

    [Fact]
    public void Add_ThrowsWhenAll255IdsAreUsed()
    {
        var p = new VoxelPalette();
        var m = new VoxelMaterial(0, 0, 0, 0, MatClass.Stone, 1);
        for (int i = 0; i < 255; i++) p.Add(m);
        Assert.Equal(256, p.Count);
        Assert.Throws<InvalidOperationException>(() => p.Add(m));
    }

    [Fact]
    public void Set_IdZeroIsRejectedAndHigherIdExtendsCount()
    {
        var p = new VoxelPalette();
        var m = new VoxelMaterial(0, 0, 0, 0, MatClass.Metal, 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Set(0, m));
        p.Set(40, m);
        Assert.Equal(41, p.Count);
        Assert.Equal(MatClass.Metal, p[40].Class);
    }

    [Fact]
    public void Id0IsEmpty_AndUndefinedIdsAreVisible()
    {
        var p = TestData.Palette();
        Assert.Equal(default(VoxelMaterial), p[0]);
        Assert.Equal(VoxelPalette.Undefined, p[200]);
        Assert.Equal(256, p.Materials.Length);
        Assert.True(p.IsDefined(0));
        Assert.True(p.IsDefined(1));
        Assert.False(p.IsDefined(200));
        p.Set(200, new VoxelMaterial(0x102030FF, 1f, 0f, 0f, MatClass.Stone, 5));
        Assert.True(p.IsDefined(200));
    }

    [Fact]
    public void Pack_PutsRedInTheHighestByte()
    {
        uint c = VoxelMaterial.Pack(0x11, 0x22, 0x33, 0x44);
        Assert.Equal(0x11223344u, c);
        var m = new VoxelMaterial(c, 0, 0, 0, MatClass.Stone, 0);
        Assert.Equal((byte)0x11, m.R);
        Assert.Equal((byte)0x22, m.G);
        Assert.Equal((byte)0x33, m.B);
        Assert.Equal((byte)0x44, m.A);
        Assert.Equal(0xFFu, VoxelMaterial.Pack(0, 0, 0) & 0xFF);
    }

    [Fact]
    public void CanCarve_FollowsTheDestructionRule()
    {
        var p = TestData.Palette();
        // empty is never carvable
        Assert.False(p.CanCarve(0, 255));
        // hardness 10: needs power >= 10
        Assert.False(p.CanCarve(TestData.Soft, 9));
        Assert.True(p.CanCarve(TestData.Soft, 10));
        Assert.True(p.CanCarve(TestData.Soft, 255));
        // hardness 200
        Assert.False(p.CanCarve(TestData.Hard, 199));
        Assert.True(p.CanCarve(TestData.Hard, 200));
        // hardness 0 yields to power 0
        Assert.True(p.CanCarve(TestData.Zero, 0));
        // hardness 255 is indestructible even at power 255
        Assert.False(p.CanCarve(TestData.Rock, 255));
        Assert.False(p.CanCarve(TestData.Rock, 0));
    }
}
