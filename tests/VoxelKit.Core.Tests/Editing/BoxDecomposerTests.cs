namespace VoxelKit.Core.Tests;

public class BoxDecomposerTests
{
    /// <summary>Counts, per voxel, how many boxes cover it.</summary>
    private static int[] Coverage(VoxelGrid g, List<(Int3 Min, Int3 Size)> boxes)
    {
        var cover = new int[g.Size.X * g.Size.Y * g.Size.Z];
        foreach (var (min, size) in boxes)
            for (int z = min.Z; z < min.Z + size.Z; z++)
                for (int y = min.Y; y < min.Y + size.Y; y++)
                    for (int x = min.X; x < min.X + size.X; x++)
                        cover[g.Index(x, y, z)]++;
        return cover;
    }

    [Fact]
    public void EmptyGrid_GivesNoBoxes()
    {
        Assert.Empty(BoxDecomposer.Decompose(new VoxelGrid(5, 5, 5), 8));
        Assert.Empty(BoxDecomposer.Decompose(new VoxelGrid(5, 5, 5), 1));
    }

    [Fact]
    public void FullGrid_IsOneBox()
    {
        var g = TestData.Solid(5, 4, 3);
        var boxes = BoxDecomposer.Decompose(g, 16);
        var b = Assert.Single(boxes);
        Assert.Equal(Int3.Zero, b.Min);
        Assert.Equal(new Int3(5, 4, 3), b.Size);
    }

    [Fact]
    public void SingleVoxel_IsAOneByOneBoxAtItsPosition()
    {
        var g = new VoxelGrid(6, 6, 6);
        g.Set(2, 3, 4, 1);
        var b = Assert.Single(BoxDecomposer.Decompose(g, 4));
        Assert.Equal(new Int3(2, 3, 4), b.Min);
        Assert.Equal(Int3.One, b.Size);
    }

    [Theory]
    [InlineData(1, 0.3)]
    [InlineData(2, 0.5)]
    [InlineData(3, 0.7)]
    [InlineData(4, 0.9)]
    public void UnderTheCap_EverySolidVoxelIsCoveredExactlyOnce_AndNothingElse(int seed, double density)
    {
        var g = TestData.Random(12, 10, 11, seed, density);
        var boxes = BoxDecomposer.Decompose(g, 100000);
        var cover = Coverage(g, boxes);
        for (int i = 0; i < cover.Length; i++)
            Assert.Equal(g.Data[i] != 0 ? 1 : 0, cover[i]);

        // largest first
        for (int i = 1; i < boxes.Count; i++)
            Assert.True(boxes[i - 1].Size.Volume >= boxes[i].Size.Volume);
        Assert.All(boxes, b => Assert.True(b.Size.X >= 1 && b.Size.Y >= 1 && b.Size.Z >= 1));
    }

    [Fact]
    public void BoxesStayInsideTheGrid()
    {
        var g = TestData.Random(9, 9, 9, 5, 0.6);
        foreach (var (min, size) in BoxDecomposer.Decompose(g, 1000))
        {
            Assert.True(min.X >= 0 && min.Y >= 0 && min.Z >= 0);
            Assert.True(min.X + size.X <= 9 && min.Y + size.Y <= 9 && min.Z + size.Z <= 9);
        }
    }

    [Fact]
    public void LShape_UsesTwoBoxesLargestFirst()
    {
        var g = new VoxelGrid(6, 6, 1);
        for (int x = 0; x < 6; x++) g.Set(x, 0, 0, 1);       // bottom bar 6x1
        for (int y = 1; y < 4; y++) g.Set(0, y, 0, 1);       // upright 1x3
        var boxes = BoxDecomposer.Decompose(g, 10);
        Assert.Equal(2, boxes.Count);
        Assert.Equal(6, boxes[0].Size.Volume);
        Assert.Equal(3, boxes[1].Size.Volume);
        Assert.True(Coverage(g, boxes).All(c => c <= 1));
    }

    [Fact]
    public void ResultIsDeterministic_AndTheGridIsNotModified()
    {
        var g = TestData.Random(10, 10, 10, 8, 0.5);
        var snap = TestData.Snapshot(g);
        var a = BoxDecomposer.Decompose(g, 50);
        var b = BoxDecomposer.Decompose(g, 50);
        Assert.Equal(a, b);
        Assert.Equal(snap, TestData.Snapshot(g));
    }

    [Fact]
    public void AtTheCap_TheLastBoxIsTheBoundingBoxOfTheRemainder_AndEverySolidVoxelStaysCovered()
    {
        // 3D checkerboard: every solid voxel is isolated, so the exact cover has one box per voxel
        var g = new VoxelGrid(4, 4, 4);
        for (int z = 0; z < 4; z++)
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                    if (((x + y + z) & 1) == 0) g.Set(x, y, z, 1);
        Assert.Equal(32, BoxDecomposer.Decompose(g, 1000).Count);

        var boxes = BoxDecomposer.Decompose(g, 5);
        Assert.Equal(5, boxes.Count);
        var cover = Coverage(g, boxes);
        for (int i = 0; i < cover.Length; i++)
            if (g.Data[i] != 0) Assert.True(cover[i] >= 1, "solid voxel lost by the fallback");

        // the first four are exact single voxels, the fifth spans everything that was left
        var exact = BoxDecomposer.Decompose(g, 1000);
        for (int i = 0; i < 4; i++) Assert.Equal(exact[i], boxes[i]);
        var last = boxes[4];
        Assert.True(last.Size.Volume > 1);
        // the bounding box covers every voxel of the dropped boxes
        for (int i = 4; i < exact.Count; i++)
        {
            var (m, s) = exact[i];
            Assert.True(m.X >= last.Min.X && m.Y >= last.Min.Y && m.Z >= last.Min.Z);
            Assert.True(m.X + s.X <= last.Min.X + last.Size.X);
            Assert.True(m.Y + s.Y <= last.Min.Y + last.Size.Y);
            Assert.True(m.Z + s.Z <= last.Min.Z + last.Size.Z);
        }
    }

    [Fact]
    public void ExactlyAtTheCap_NoFallbackIsNeeded()
    {
        var g = new VoxelGrid(5, 1, 1);
        g.Set(0, 0, 0, 1);
        g.Set(2, 0, 0, 1);
        g.Set(4, 0, 0, 1);
        var boxes = BoxDecomposer.Decompose(g, 3);
        Assert.Equal(3, boxes.Count);
        Assert.All(boxes, b => Assert.Equal(1, b.Size.Volume));

        var capped = BoxDecomposer.Decompose(g, 2);
        Assert.Equal(2, capped.Count);
        Assert.Equal(new Int3(2, 0, 0), capped[1].Min);          // bounding box of voxels 2 and 4
        Assert.Equal(new Int3(3, 1, 1), capped[1].Size);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-5)]
    public void CapBelowTwo_GivesOneBoundingBoxOfTheSolidContent(int cap)
    {
        var g = new VoxelGrid(8, 8, 8);
        g.Set(1, 2, 3, 1);
        g.Set(5, 6, 4, 1);
        var b = Assert.Single(BoxDecomposer.Decompose(g, cap));
        Assert.Equal(new Int3(1, 2, 3), b.Min);
        Assert.Equal(new Int3(5, 5, 2), b.Size);
    }

    [Fact]
    public void NullGrid_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => BoxDecomposer.Decompose(null!, 4));
    }

    [Fact]
    public void ScratchReuse_DoesNotLeakClaimsBetweenCalls()
    {
        var big = TestData.Solid(10, 10, 10);
        Assert.Single(BoxDecomposer.Decompose(big, 4));
        var small = TestData.Solid(3, 3, 3);
        var b = Assert.Single(BoxDecomposer.Decompose(small, 4));
        Assert.Equal(new Int3(3, 3, 3), b.Size);
    }
}
