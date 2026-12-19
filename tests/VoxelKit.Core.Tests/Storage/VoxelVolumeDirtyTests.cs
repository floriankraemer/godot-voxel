namespace VoxelKit.Core.Tests;

public class VoxelVolumeDirtyTests
{
    private static VoxelVolume Vol(int x = 2, int y = 1, int z = 1) => new(new Int3(x, y, z));

    [Fact]
    public void InteriorWrite_DirtiesOnlyItsChunk()
    {
        var v = Vol();
        v.Set(10, 10, 10, 1);
        var d = TestData.DirtySet(v);
        Assert.Equal(new HashSet<Int3> { new(0, 0, 0) }, d);
    }

    [Fact]
    public void WriteOnBorder_DirtiesTheNeighbourToo()
    {
        var v = Vol();
        v.Set(31, 10, 10, 1);   // last layer of chunk 0: chunk 1's border sees it
        Assert.Equal(new HashSet<Int3> { new(0, 0, 0), new(1, 0, 0) }, TestData.DirtySet(v));

        v.Set(32, 10, 10, 1);   // first layer of chunk 1: chunk 0's border sees it
        Assert.Equal(new HashSet<Int3> { new(0, 0, 0), new(1, 0, 0) }, TestData.DirtySet(v));
    }

    [Fact]
    public void WriteOnVolumeEdge_DoesNotInventChunks()
    {
        var v = Vol();
        v.Set(0, 0, 0, 1);
        Assert.Equal(new HashSet<Int3> { new(0, 0, 0) }, TestData.DirtySet(v));
        v.Set(63, 31, 31, 1);
        Assert.Equal(new HashSet<Int3> { new(1, 0, 0) }, TestData.DirtySet(v));
    }

    [Fact]
    public void WriteOnCorner_DirtiesAllEightChunks()
    {
        var v = Vol(2, 2, 2);
        v.Set(31, 31, 31, 1);
        Assert.Equal(8, TestData.DirtySet(v).Count);
    }

    [Fact]
    public void RepeatedWrites_CoalesceIntoOneEntryPerChunk()
    {
        var v = Vol();
        for (int i = 0; i < 20; i++) v.Set(5 + i, 5, 5, (byte)(1 + i % 3));
        v.Set(31, 1, 1, 4);
        v.Set(31, 2, 1, 4);
        Assert.Equal(2, v.DirtyCount);
        var d = TestData.DirtySet(v);   // fails if a chunk is dequeued twice
        Assert.Equal(2, d.Count);
        Assert.Equal(0, v.DirtyCount);
    }

    [Fact]
    public void WritingTheSameIdAgain_MarksNothingAndKeepsTheVersion()
    {
        var v = Vol();
        v.Set(4, 4, 4, 2);
        TestData.DrainDirty(v);
        uint ver = v.ChunkVersion(Int3.Zero);
        v.Set(4, 4, 4, 2);
        v.Set(5, 5, 5, 0);   // already empty
        Assert.Equal(0, v.DirtyCount);
        Assert.Equal(ver, v.ChunkVersion(Int3.Zero));
    }

    [Fact]
    public void Dequeue_ReturnsFalseWhenEmptyAndAllowsRedirtying()
    {
        var v = Vol();
        Assert.False(v.TryDequeueDirty(out _));
        v.Set(1, 1, 1, 1);
        Assert.True(v.TryDequeueDirty(out var c));
        Assert.Equal(Int3.Zero, c);
        Assert.False(v.TryDequeueDirty(out _));
        v.Set(1, 1, 2, 1);
        Assert.Equal(1, v.DirtyCount);
    }

    [Fact]
    public void ClearDirty_EmptiesTheSetWithoutReportingIt()
    {
        var v = Vol();
        v.Set(31, 1, 1, 1);
        Assert.Equal(2, v.DirtyCount);
        v.ClearDirty();
        Assert.Equal(0, v.DirtyCount);
        Assert.False(v.TryDequeueDirty(out _));
        v.Set(31, 1, 2, 1);          // still dirties again afterwards
        Assert.Equal(2, v.DirtyCount);
    }

    [Fact]
    public void ChunkVersion_IsEvenAndGrowsByTwoPerWrite_AndNeighbourSeesBorderWrites()
    {
        var v = Vol();
        Assert.Equal(0u, v.ChunkVersion(Int3.Zero));
        v.Set(10, 10, 10, 1);
        uint v1 = v.ChunkVersion(Int3.Zero);
        Assert.Equal(2u, v1);
        v.Set(11, 10, 10, 1);
        Assert.Equal(4u, v.ChunkVersion(Int3.Zero));
        Assert.Equal(0u, v.ChunkVersion(new Int3(1, 0, 0)));   // interior write does not touch the neighbour

        v.Set(31, 10, 10, 1);                                  // border write
        Assert.Equal(6u, v.ChunkVersion(Int3.Zero));
        Assert.Equal(2u, v.ChunkVersion(new Int3(1, 0, 0)));
        Assert.Equal(0u, v.ChunkVersion(Int3.Zero) % 2);
    }

    [Fact]
    public void FillBox_DirtiesChunksWhoseBorderReachesTheFill_AndNothingWhenNothingChanges()
    {
        var v = Vol(3, 1, 1);
        v.FillBox(new Int3(40, 5, 5), new Int3(50, 9, 9), 1);   // interior of chunk 1
        Assert.Equal(new HashSet<Int3> { new(1, 0, 0) }, TestData.DirtySet(v));

        v.FillBox(new Int3(40, 5, 5), new Int3(50, 9, 9), 1);   // no change
        Assert.Equal(0, v.DirtyCount);

        v.FillBox(new Int3(0, 0, 0), new Int3(10, 10, 10), 0);  // clearing empty space: no change
        Assert.Equal(0, v.DirtyCount);

        v.FillBox(new Int3(30, 5, 5), new Int3(34, 9, 9), 2);   // crosses chunks 0 and 1
        var d = TestData.DirtySet(v);
        Assert.Contains(new Int3(0, 0, 0), d);
        Assert.Contains(new Int3(1, 0, 0), d);
        Assert.DoesNotContain(new Int3(2, 0, 0), d);
    }

    [Fact]
    public void FillBox_RaisesVersionsOfDirtiedChunks()
    {
        var v = Vol();
        v.FillBox(new Int3(2, 2, 2), new Int3(5, 5, 5), 1);
        Assert.True(v.ChunkVersion(Int3.Zero) >= 2);
        Assert.Equal(0u, v.ChunkVersion(Int3.Zero) % 2);
    }
}
