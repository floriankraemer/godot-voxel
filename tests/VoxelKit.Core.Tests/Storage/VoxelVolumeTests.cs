namespace VoxelKit.Core.Tests;

public class VoxelVolumeTests
{
    private static VoxelVolume Vol(int x = 2, int y = 1, int z = 1) => new(new Int3(x, y, z));

    [Fact]
    public void Constructor_SetsSizesAndRejectsBadInput()
    {
        var v = Vol(3, 2, 1);
        Assert.Equal(new Int3(3, 2, 1), v.SizeInChunks);
        Assert.Equal(new Int3(96, 64, 32), v.Size);
        Assert.Equal(0, v.ExpandedChunkCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoxelVolume(new Int3(0, 1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoxelVolume(new Int3(1, -1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoxelVolume(new Int3(1 << 10, 1 << 10, 1 << 10)));
    }

    [Fact]
    public void SetGet_WorksAcrossChunkBoundaries()
    {
        var v = Vol(2, 2, 2);
        v.Set(0, 0, 0, 1);
        v.Set(31, 31, 31, 2);
        v.Set(32, 32, 32, 3);
        v.Set(63, 63, 63, 4);
        Assert.Equal(1, v.Get(0, 0, 0));
        Assert.Equal(2, v.Get(31, 31, 31));
        Assert.Equal(3, v.Get(32, 32, 32));
        Assert.Equal(4, v.Get(63, 63, 63));
        Assert.Equal(0, v.Get(1, 0, 0));
        Assert.True(v.IsSolid(32, 32, 32));
        Assert.False(v.IsSolid(33, 32, 32));
    }

    [Fact]
    public void OutOfRange_GetIsZeroAndSetDoesNothing()
    {
        var v = Vol();
        v.Set(-1, 0, 0, 5);
        v.Set(64, 0, 0, 5);
        v.Set(0, 32, 0, 5);
        v.Set(0, 0, -1, 5);
        Assert.Equal(0, v.Get(-1, 0, 0));
        Assert.Equal(0, v.Get(64, 0, 0));
        Assert.False(v.IsSolid(0, 0, 32));
        Assert.Equal(0, v.DirtyCount);
        Assert.Equal(0, v.ExpandedChunkCount);
    }

    [Fact]
    public void Set_ExpandsAUniformChunkAndKeepsTheRest()
    {
        var v = Vol();
        v.FillBox(Int3.Zero, new Int3(32, 32, 32), 7);
        Assert.True(v.IsChunkUniform(new Int3(0, 0, 0), out byte id));
        Assert.Equal(7, id);
        Assert.Equal(0, v.ExpandedChunkCount);

        v.Set(5, 5, 5, 0);
        Assert.False(v.IsChunkUniform(new Int3(0, 0, 0), out _));
        Assert.Equal(1, v.ExpandedChunkCount);
        Assert.Equal(VoxelVolume.ChunkVolume - 1, v.ChunkSolidCount(new Int3(0, 0, 0)));
        Assert.Equal(7, v.Get(6, 5, 5));
        Assert.Equal(0, v.Get(5, 5, 5));
    }

    [Fact]
    public void FillBox_WholeChunkStaysUniformAndClearReturnsToUniformEmpty()
    {
        var v = Vol();
        v.FillBox(Int3.Zero, new Int3(32, 32, 32), 2);
        v.Set(1, 2, 3, 9);                       // expanded chunk
        Assert.Equal(1, v.ExpandedChunkCount);
        v.FillBox(Int3.Zero, new Int3(32, 32, 32), 0);
        Assert.True(v.IsChunkUniform(new Int3(0, 0, 0), out byte id));
        Assert.Equal(0, id);
        Assert.Equal(0, v.ExpandedChunkCount);
        Assert.Equal(0, v.ChunkSolidCount(new Int3(0, 0, 0)));
        Assert.Empty(v.NonEmptyChunks());
    }

    [Fact]
    public void FillBox_PartialBoxAndClamping()
    {
        var v = Vol();
        v.FillBox(new Int3(-10, -10, -10), new Int3(4, 2, 3), 5);   // clamped to [0,4) x [0,2) x [0,3)
        Assert.Equal(4 * 2 * 3, v.ChunkSolidCount(new Int3(0, 0, 0)));
        Assert.Equal(5, v.Get(3, 1, 2));
        Assert.Equal(0, v.Get(4, 0, 0));
        Assert.Equal(0, v.Get(0, 2, 0));

        v.FillBox(new Int3(50, 0, 0), new Int3(1000, 1000, 1000), 6); // clamped on the high side, spans nothing of chunk 0
        Assert.Equal(6, v.Get(63, 31, 31));
        Assert.Equal(14 * 32 * 32, v.ChunkSolidCount(new Int3(1, 0, 0)));

        v.FillBox(new Int3(5, 5, 5), new Int3(5, 9, 9), 3);          // empty box
        v.FillBox(new Int3(9, 9, 9), new Int3(2, 2, 2), 3);          // inverted box
        Assert.Equal(0, v.Get(5, 5, 5));
    }

    [Fact]
    public void FillBox_SpanningChunksCountsPerChunk()
    {
        var v = Vol(2, 2, 1);
        v.FillBox(new Int3(30, 30, 0), new Int3(34, 34, 32), 1);
        Assert.Equal(2 * 2 * 32, v.ChunkSolidCount(new Int3(0, 0, 0)));
        Assert.Equal(2 * 2 * 32, v.ChunkSolidCount(new Int3(1, 0, 0)));
        Assert.Equal(2 * 2 * 32, v.ChunkSolidCount(new Int3(0, 1, 0)));
        Assert.Equal(2 * 2 * 32, v.ChunkSolidCount(new Int3(1, 1, 0)));
    }

    [Fact]
    public void FillBox_OverwritesWithAnotherIdAndTracksSolidCount()
    {
        var v = Vol();
        v.FillBox(Int3.Zero, new Int3(10, 10, 10), 1);
        v.FillBox(new Int3(5, 0, 0), new Int3(15, 10, 10), 2);
        Assert.Equal(1500, v.ChunkSolidCount(new Int3(0, 0, 0)));
        Assert.Equal(1, v.Get(4, 0, 0));
        Assert.Equal(2, v.Get(5, 0, 0));
        v.FillBox(Int3.Zero, new Int3(15, 10, 10), 0);
        Assert.Equal(0, v.ChunkSolidCount(new Int3(0, 0, 0)));
    }

    [Fact]
    public void UniformSolidChunk_ReportsFullSolidCount()
    {
        var v = Vol();
        v.FillBox(new Int3(32, 0, 0), new Int3(64, 32, 32), 4);
        Assert.Equal(VoxelVolume.ChunkVolume, v.ChunkSolidCount(new Int3(1, 0, 0)));
        Assert.Equal(0, v.ChunkSolidCount(new Int3(0, 0, 0)));
        Assert.Single(v.NonEmptyChunks(), new Int3(1, 0, 0));
    }

    [Fact]
    public void ChunkQueries_OutsideTheVolume()
    {
        var v = Vol();
        var outside = new Int3(5, 0, 0);
        Assert.False(v.ChunkInBounds(outside));
        Assert.True(v.IsChunkUniform(outside, out byte id));
        Assert.Equal(0, id);
        Assert.Equal(0, v.ChunkSolidCount(outside));
        Assert.Equal(0u, v.ChunkVersion(outside));
        Assert.True(v.ChunkInBounds(new Int3(1, 0, 0)));
        Assert.False(v.ChunkInBounds(new Int3(-1, 0, 0)));
    }

    [Fact]
    public void Compact_ReleasesChunksThatTurnedUniform()
    {
        var v = Vol();
        v.FillBox(Int3.Zero, new Int3(32, 32, 32), 3);
        v.Set(0, 0, 0, 0);
        v.Set(0, 0, 0, 3);          // back to all 3, but the array is still there
        Assert.False(v.IsChunkUniform(Int3.Zero, out _));
        Assert.Equal(1, v.ExpandedChunkCount);

        Assert.Equal(1, v.Compact());
        Assert.True(v.IsChunkUniform(Int3.Zero, out byte id));
        Assert.Equal(3, id);
        Assert.Equal(0, v.ExpandedChunkCount);
        Assert.Equal(0, v.Compact());
        Assert.Equal(3, v.Get(0, 0, 0));
    }

    [Fact]
    public void Compact_ReleasesAnAllAirChunkAfterVoxelWiseClearing()
    {
        var v = Vol();
        v.Set(3, 3, 3, 1);
        Assert.Equal(1, v.ExpandedChunkCount);
        v.Set(3, 3, 3, 0);
        Assert.Equal(0, v.ChunkSolidCount(Int3.Zero));
        Assert.Equal(1, v.Compact());
        Assert.True(v.IsChunkUniform(Int3.Zero, out byte id));
        Assert.Equal(0, id);
    }

    [Fact]
    public void ClearDirty_CollapsesChunksBuiltVoxelByVoxel()
    {
        var v = Vol(1, 1, 1);
        for (int z = 0; z < 32; z++)
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < 32; x++)
                    v.Set(x, y, z, 8);
        Assert.Equal(1, v.ExpandedChunkCount);
        v.ClearDirty();
        Assert.Equal(0, v.DirtyCount);
        Assert.Equal(0, v.ExpandedChunkCount);
        Assert.True(v.IsChunkUniform(Int3.Zero, out byte id));
        Assert.Equal(8, id);
        Assert.Equal(8, v.Get(31, 31, 31));
    }

    [Fact]
    public void NonEmptyChunks_ListsOnlyChunksWithSolidVoxels()
    {
        var v = Vol(3, 1, 1);
        v.Set(70, 3, 3, 1);                                  // chunk 2
        v.FillBox(Int3.Zero, new Int3(32, 32, 32), 2);       // chunk 0
        v.Set(40, 3, 3, 1);
        v.Set(40, 3, 3, 0);                                  // chunk 1: expanded but empty
        var list = v.NonEmptyChunks().ToList();
        Assert.Equal(2, list.Count);
        Assert.Contains(new Int3(0, 0, 0), list);
        Assert.Contains(new Int3(2, 0, 0), list);
    }
}
