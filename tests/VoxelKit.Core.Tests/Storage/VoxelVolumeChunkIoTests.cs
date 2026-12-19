namespace VoxelKit.Core.Tests;

public class VoxelVolumeChunkIoTests
{
    private static VoxelVolume Vol(int x = 2, int y = 1, int z = 1) => new(new Int3(x, y, z));

    [Fact]
    public void ReadChunk_UsesLocalIndexOrderAndWorksForUniformChunks()
    {
        var v = Vol();
        v.Set(3, 4, 5, 9);
        var buf = new byte[VoxelVolume.ChunkVolume];
        v.ReadChunk(Int3.Zero, buf);
        Assert.Equal(9, buf[3 + 32 * (4 + 32 * 5)]);
        Assert.Equal(1, buf.Count(b => b != 0));

        v.FillBox(new Int3(32, 0, 0), new Int3(64, 32, 32), 6);
        v.ReadChunk(new Int3(1, 0, 0), buf);
        Assert.All(buf, b => Assert.Equal(6, b));
    }

    [Fact]
    public void WriteChunk_RoundTripsMixedData_AndDirtiesNeighbours()
    {
        var v = Vol();
        var src = new byte[VoxelVolume.ChunkVolume];
        for (int i = 0; i < src.Length; i++) src[i] = (byte)(i % 7 == 0 ? 0 : 1 + i % 5);
        v.WriteChunk(new Int3(1, 0, 0), src);

        Assert.Equal(src, TestData.ChunkBytes(v, new Int3(1, 0, 0)));
        Assert.Equal(src.Count(b => b != 0), v.ChunkSolidCount(new Int3(1, 0, 0)));
        Assert.Equal(1, v.ExpandedChunkCount);
        Assert.Equal(src[0], v.Get(32, 0, 0));
        Assert.Equal(src[5 + 32 * (6 + 32 * 7)], v.Get(32 + 5, 6, 7));
        Assert.Equal(new HashSet<Int3> { new(0, 0, 0), new(1, 0, 0) }, TestData.DirtySet(v));
    }

    [Fact]
    public void WriteChunk_CollapsesUniformSourceAndOverwritesAnExpandedChunk()
    {
        var v = Vol();
        v.Set(1, 1, 1, 3);
        Assert.Equal(1, v.ExpandedChunkCount);

        var src = new byte[VoxelVolume.ChunkVolume];
        Array.Fill(src, (byte)4);
        v.WriteChunk(Int3.Zero, src);
        Assert.True(v.IsChunkUniform(Int3.Zero, out byte id));
        Assert.Equal(4, id);
        Assert.Equal(0, v.ExpandedChunkCount);
        Assert.Equal(4, v.Get(1, 1, 1));

        src[100] = 0;
        v.WriteChunk(Int3.Zero, src);
        Assert.False(v.IsChunkUniform(Int3.Zero, out _));
        v.WriteChunk(Int3.Zero, new byte[VoxelVolume.ChunkVolume]);   // overwrite an expanded chunk with zeros
        Assert.True(v.IsChunkUniform(Int3.Zero, out id));
        Assert.Equal(0, id);
    }

    [Fact]
    public void FillChunk_MakesChunkUniformAndMarksNeighboursDirty()
    {
        var v = Vol(3, 1, 1);
        v.FillChunk(new Int3(1, 0, 0), 9);
        Assert.True(v.IsChunkUniform(new Int3(1, 0, 0), out byte id));
        Assert.Equal(9, id);
        Assert.Equal(3, TestData.DirtySet(v).Count);
        Assert.Equal(9, v.Get(50, 20, 20));
    }

    [Fact]
    public void ChunkIo_RejectsBadArguments()
    {
        var v = Vol();
        var buf = new byte[VoxelVolume.ChunkVolume];
        Assert.Throws<ArgumentOutOfRangeException>(() => v.ReadChunk(new Int3(2, 0, 0), buf));
        Assert.Throws<ArgumentOutOfRangeException>(() => v.WriteChunk(new Int3(0, 1, 0), buf));
        Assert.Throws<ArgumentOutOfRangeException>(() => v.FillChunk(new Int3(-1, 0, 0), 1));
        Assert.Throws<ArgumentException>(() => v.ReadChunk(Int3.Zero, new byte[100]));
        Assert.Throws<ArgumentException>(() => v.WriteChunk(Int3.Zero, new byte[100]));
    }
}
