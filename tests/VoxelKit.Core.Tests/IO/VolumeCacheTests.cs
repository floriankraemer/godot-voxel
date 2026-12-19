using System.Buffers.Binary;

namespace VoxelKit.Core.Tests;

public class VolumeCacheTests
{
    private const ulong Hash = 0xDEADBEEFCAFEBABEUL;

    /// <summary>3 x 2 x 2 chunks with every chunk kind: uniform solid, uniform empty, uniform 255, sparse (run-length),
    /// and two incompressible ones (raw). The last chunk is the incompressible one, so cutting the tail loses data.</summary>
    private static VoxelVolume Sample()
    {
        var v = new VoxelVolume(new Int3(3, 2, 2));
        v.FillBox(new Int3(0, 0, 0), new Int3(32, 32, 32), 5);                // (0,0,0) uniform 5
        // (1,0,0) stays uniform empty
        Stamps.Box(v, new Int3(70, 3, 3), new Int3(80, 9, 9), 2);              // (2,0,0) sparse box
        v.Set(75, 5, 5, 0);
        v.FillBox(new Int3(0, 32, 0), new Int3(32, 64, 32), 255);              // (0,1,0) uniform 255
        v.FillBox(new Int3(32, 32, 0), new Int3(64, 40, 32), 7);               // (1,1,0) half-filled slab
        WriteNoise(v, new Int3(2, 1, 0), 1);                                   // raw
        v.FillBox(new Int3(0, 0, 32), new Int3(20, 20, 52), 9);                // (0,0,1) one corner filled
        WriteNoise(v, new Int3(2, 1, 1), 2);                                   // raw, last chunk in file order
        v.ClearDirty();
        return v;
    }

    private static void WriteNoise(VoxelVolume v, Int3 chunk, int seed)
    {
        var data = new byte[VoxelVolume.ChunkVolume];
        var rng = new System.Random(seed);
        rng.NextBytes(data);
        v.WriteChunk(chunk, data);
    }

    private static byte[] Save(VoxelVolume v, ulong hash = Hash)
    {
        using var ms = new MemoryStream();
        VolumeCache.Save(ms, v, hash);
        return ms.ToArray();
    }

    private static VoxelVolume? Load(byte[] bytes, ulong hash = Hash)
    {
        using var ms = new MemoryStream(bytes);
        return VolumeCache.Load(ms, hash);
    }

    private static void AssertSameVoxels(VoxelVolume expected, VoxelVolume actual)
    {
        Assert.Equal(expected.SizeInChunks, actual.SizeInChunks);
        for (int z = 0; z < expected.SizeInChunks.Z; z++)
            for (int y = 0; y < expected.SizeInChunks.Y; y++)
                for (int x = 0; x < expected.SizeInChunks.X; x++)
                {
                    var c = new Int3(x, y, z);
                    Assert.True(TestData.ChunkBytes(expected, c).AsSpan().SequenceEqual(TestData.ChunkBytes(actual, c)), $"chunk {c} differs");
                    Assert.Equal(expected.ChunkSolidCount(c), actual.ChunkSolidCount(c));
                }
    }

    [Fact]
    public void SaveThenLoad_RoundTripsAVolumeWithUniformAndMixedChunks()
    {
        var v = Sample();
        var loaded = Load(Save(v));
        Assert.NotNull(loaded);
        AssertSameVoxels(v, loaded!);

        // the loaded volume is ready to use: no dirty chunks, uniform chunks stay cheap
        Assert.Equal(0, loaded.DirtyCount);
        Assert.True(loaded.IsChunkUniform(new Int3(0, 0, 0), out byte id));
        Assert.Equal(5, id);
        Assert.True(loaded.IsChunkUniform(new Int3(1, 0, 0), out id));
        Assert.Equal(0, id);
        Assert.True(loaded.IsChunkUniform(new Int3(0, 1, 0), out id));
        Assert.Equal(255, id);
        Assert.False(loaded.IsChunkUniform(new Int3(2, 1, 1), out _));
        Assert.Equal(v.NonEmptyChunks().OrderBy(c => c.X + 10 * c.Y + 100 * c.Z).ToList(),
                     loaded.NonEmptyChunks().OrderBy(c => c.X + 10 * c.Y + 100 * c.Z).ToList());
    }

    [Fact]
    public void SaveThenLoad_KeepsSingleVoxelsAndBorders()
    {
        var v = new VoxelVolume(new Int3(2, 2, 2));
        v.Set(0, 0, 0, 1);
        v.Set(31, 31, 31, 2);
        v.Set(32, 32, 32, 3);
        v.Set(63, 63, 63, 4);
        var loaded = Load(Save(v));
        Assert.NotNull(loaded);
        Assert.Equal(1, loaded!.Get(0, 0, 0));
        Assert.Equal(2, loaded.Get(31, 31, 31));
        Assert.Equal(3, loaded.Get(32, 32, 32));
        Assert.Equal(4, loaded.Get(63, 63, 63));
        Assert.Equal(4, TestData.CountSolid(loaded));
    }

    [Fact]
    public void SaveThenLoad_EmptyAndFullVolumesStayTiny()
    {
        var empty = new VoxelVolume(new Int3(2, 2, 2));
        byte[] e = Save(empty);
        Assert.True(e.Length < 200);
        var le = Load(e);
        Assert.NotNull(le);
        Assert.Empty(le!.NonEmptyChunks());

        var full = new VoxelVolume(new Int3(2, 2, 2));
        full.FillBox(Int3.Zero, new Int3(64, 64, 64), 3);
        byte[] f = Save(full);
        Assert.True(f.Length < 200);
        var lf = Load(f);
        Assert.NotNull(lf);
        Assert.Equal(3, lf!.Get(63, 63, 63));
        Assert.Equal(0, lf.ExpandedChunkCount);
    }

    [Fact]
    public void SaveAndLoad_LeaveTheStreamOpen()
    {
        var v = Sample();
        using var ms = new MemoryStream();
        VolumeCache.Save(ms, v, Hash);
        Assert.True(ms.CanWrite);
        ms.Position = 0;
        Assert.NotNull(VolumeCache.Load(ms, Hash));
        Assert.True(ms.CanRead);
    }

    [Fact]
    public void Header_HasTheDocumentedLayout()
    {
        byte[] f = Save(Sample());
        Assert.Equal((byte)'V', f[0]);
        Assert.Equal((byte)'X', f[1]);
        Assert.Equal((byte)'V', f[2]);
        Assert.Equal((byte)'C', f[3]);
        Assert.Equal(VolumeCache.FormatVersion, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(4)));
        Assert.Equal(Hash, BinaryPrimitives.ReadUInt64LittleEndian(f.AsSpan(8)));
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(16)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(20)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(24)));
        Assert.Equal(12, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(28)));
    }

    [Fact]
    public void Load_RejectsTruncatedAndWrongHash()
    {
        byte[] good = Save(Sample());
        Assert.NotNull(Load(good));

        // wrong hash
        Assert.Null(Load(good, Hash + 1));
        Assert.Null(Load(good, 0));

        // truncated at every interesting place: empty, inside the header, header only, early and late in the stream
        var cuts = new[] { 0, 1, 3, 4, 8, 16, 31, 32, 33, 40, 100, good.Length / 2, good.Length - 1000 };
        foreach (int cut in cuts)
        {
            byte[] part = good.AsSpan(0, cut).ToArray();
            VoxelVolume? result = null;
            var ex = Record.Exception(() => result = Load(part));
            Assert.Null(ex);
            Assert.Null(result);
        }
    }

    [Fact]
    public void Load_RejectsWrongMagic()
    {
        byte[] bad = Save(Sample());
        bad[0] = (byte)'Z';
        Assert.Null(Load(bad));

        byte[] bad2 = Save(Sample());
        bad2[3] ^= 0xFF;
        Assert.Null(Load(bad2));

        byte[] text = System.Text.Encoding.ASCII.GetBytes("this is certainly not a level cache file at all, just text");
        Assert.Null(Load(text));
    }

    [Fact]
    public void Load_RejectsWrongVersion()
    {
        byte[] bad = Save(Sample());
        BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(4), VolumeCache.FormatVersion + 1);
        Assert.Null(Load(bad));
        BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(4), 0);
        Assert.Null(Load(bad));
        BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(4), -1);
        Assert.Null(Load(bad));
    }

    [Fact]
    public void Load_RejectsInconsistentHeaders_WithoutAllocatingAbsurdVolumes()
    {
        byte[] good = Save(Sample());

        byte[] wrongCount = (byte[])good.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(wrongCount.AsSpan(28), 13);
        Assert.Null(Load(wrongCount));

        byte[] huge = (byte[])good.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(huge.AsSpan(16), int.MaxValue);
        Assert.Null(Load(huge));

        byte[] zero = (byte[])good.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(zero.AsSpan(20), 0);
        Assert.Null(Load(zero));

        byte[] negative = (byte[])good.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(negative.AsSpan(24), -4);
        Assert.Null(Load(negative));

        byte[] manyChunks = (byte[])good.Clone();      // 1000 x 1000 x 1000 chunks
        BinaryPrimitives.WriteInt32LittleEndian(manyChunks.AsSpan(16), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(manyChunks.AsSpan(20), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(manyChunks.AsSpan(24), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(manyChunks.AsSpan(28), unchecked(1000 * 1000 * 1000));
        Assert.Null(Load(manyChunks));
    }

    [Fact]
    public void Load_RejectsCorruptPayloads_WithoutThrowing()
    {
        byte[] good = Save(Sample());

        byte[] garbage = (byte[])good.Clone();
        for (int i = 32; i < garbage.Length; i++) garbage[i] = 0xFF;
        VoxelVolume? result = null;
        Assert.Null(Record.Exception(() => result = Load(garbage)));
        Assert.Null(result);

        byte[] noise = (byte[])good.Clone();
        new System.Random(3).NextBytes(noise.AsSpan(32));
        Assert.Null(Record.Exception(() => result = Load(noise)));
        Assert.Null(result);

        byte[] headerOnly = good.AsSpan(0, 32).ToArray();
        Assert.Null(Load(headerOnly));
    }

    [Fact]
    public void Load_OfAnEmptyStreamReturnsNull()
    {
        using var ms = new MemoryStream();
        VoxelVolume? result = null;
        Assert.Null(Record.Exception(() => result = VolumeCache.Load(ms, Hash)));
        Assert.Null(result);
    }

    [Fact]
    public void LoadedVolume_CanBeEditedAndSavedAgain()
    {
        var loaded = Load(Save(Sample()));
        Assert.NotNull(loaded);
        loaded!.Set(5, 5, 5, 0);
        loaded.Set(90, 3, 3, 4);
        var again = Load(Save(loaded));
        Assert.NotNull(again);
        AssertSameVoxels(loaded, again!);
        Assert.Equal(0, again.Get(5, 5, 5));
        Assert.Equal(4, again.Get(90, 3, 3));
    }
}
