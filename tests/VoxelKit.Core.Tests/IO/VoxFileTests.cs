using System.Buffers.Binary;
using System.Text;

namespace VoxelKit.Core.Tests;

public class VoxFileTests
{
    private static VoxelPalette ColourPalette()
    {
        var p = new VoxelPalette();
        for (int i = 1; i <= 8; i++)
            p.Set((byte)i, new VoxelMaterial(VoxelMaterial.Pack((byte)(i * 20), (byte)(255 - i * 10), (byte)(i * 7), (byte)(200 + i)), 0.3f, 1f, 2f, MatClass.Metal, 77));
        return p;
    }

    private static byte[] Write(VoxelGrid g, VoxelPalette p)
    {
        using var ms = new MemoryStream();
        VoxFile.Write(ms, g, p);
        return ms.ToArray();
    }

    private static List<(VoxelGrid Grid, VoxelPalette Palette)> Read(byte[] data)
    {
        using var ms = new MemoryStream(data);
        return VoxFile.Read(ms);
    }

    // ---- hand-made files -------------------------------------------------------------------------------------------

    private static byte[] Chunk(string tag, byte[] content, byte[]? children = null)
    {
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes(tag));
        ms.Write(BitConverter.GetBytes(content.Length));
        ms.Write(BitConverter.GetBytes(children?.Length ?? 0));
        ms.Write(content);
        if (children != null) ms.Write(children);
        return ms.ToArray();
    }

    private static byte[] Ints(params int[] values)
    {
        var b = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(i * 4), values[i]);
        return b;
    }

    private static byte[] Xyzi(params (byte x, byte y, byte z, byte i)[] voxels)
    {
        var b = new byte[4 + voxels.Length * 4];
        BinaryPrimitives.WriteInt32LittleEndian(b, voxels.Length);
        for (int k = 0; k < voxels.Length; k++)
        {
            b[4 + k * 4] = voxels[k].x; b[5 + k * 4] = voxels[k].y; b[6 + k * 4] = voxels[k].z; b[7 + k * 4] = voxels[k].i;
        }
        return b;
    }

    private static byte[] VoxBytes(params byte[][] children)
    {
        byte[] body = children.SelectMany(c => c).ToArray();
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("VOX "));
        ms.Write(BitConverter.GetBytes(150));
        ms.Write(Chunk("MAIN", Array.Empty<byte>(), body));
        return ms.ToArray();
    }

    // ---- tests -------------------------------------------------------------------------------------------------------

    [Fact]
    public void WriteThenRead_RoundTripsGridAndPaletteColours()
    {
        var pal = ColourPalette();
        var g = TestData.Random(20, 15, 12, 4, 0.5, 8);
        var models = Read(Write(g, pal));

        var (grid, palette) = Assert.Single(models);
        Assert.Equal(g.Size, grid.Size);
        Assert.True(g.Data.SequenceEqual(grid.Data));
        Assert.Equal(g.SolidCount, grid.SolidCount);
        for (int i = 1; i <= 255; i++)
            Assert.Equal(pal.IsDefined((byte)i) ? pal[(byte)i].Rgba : 0u, palette[(byte)i].Rgba); // undefined ids are written as 0
    }

    [Fact]
    public void Read_GivesImportedMaterialsTheDocumentedDefaults()
    {
        var (_, palette) = Assert.Single(Read(Write(TestData.Solid(2, 2, 2, 3), ColourPalette())));
        var m = palette[3];
        Assert.Equal(0.8f, m.Roughness);
        Assert.Equal(0f, m.Metallic);
        Assert.Equal(0f, m.Emission);
        Assert.Equal(MatClass.Stone, m.Class);
        Assert.Equal(100, m.Hardness);
        Assert.Equal(256, palette.Count);
    }

    [Fact]
    public void Write_UsesTheDocumentedFileLayout_WithYAndZSwapped()
    {
        var g = new VoxelGrid(3, 4, 5);
        g.Set(1, 2, 3, 9);
        byte[] f = Write(g, ColourPalette());

        Assert.Equal("VOX ", Encoding.ASCII.GetString(f, 0, 4));
        Assert.Equal(150, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(4)));
        Assert.Equal("MAIN", Encoding.ASCII.GetString(f, 8, 4));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(12)));
        Assert.Equal(f.Length - 20, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(16)));   // children = everything after MAIN's header
        Assert.Equal("SIZE", Encoding.ASCII.GetString(f, 20, 4));
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(32)));
        Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(36)));               // file Y is the grid's Z
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(40)));               // file Z is the grid's Y
        Assert.Equal("XYZI", Encoding.ASCII.GetString(f, 44, 4));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(56)));
        Assert.Equal(new byte[] { 1, 3, 2, 9 }, f.AsSpan(60, 4).ToArray());                  // (x, z, y, id)
        Assert.Equal("RGBA", Encoding.ASCII.GetString(f, 64, 4));
        Assert.Equal(1024, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(68)));
        Assert.Equal(64 + 12 + 1024, f.Length);
    }

    [Fact]
    public void Write_StoresPaletteColoursAsRgbaBytes()
    {
        var pal = ColourPalette();
        byte[] f = Write(new VoxelGrid(1, 1, 1), pal);
        int rgba = f.Length - 1024;
        // entry for id 2 is at (2 - 1) * 4
        var m = pal[2];
        Assert.Equal(new byte[] { m.R, m.G, m.B, m.A }, f.AsSpan(rgba + 4, 4).ToArray());
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, f.AsSpan(rgba + 4 * 100, 4).ToArray());   // undefined id
    }

    [Fact]
    public void RoundTrip_EmptyGridAndSingleVoxel()
    {
        var empty = new VoxelGrid(4, 4, 4);
        var (e, _) = Assert.Single(Read(Write(empty, ColourPalette())));
        Assert.Equal(new Int3(4, 4, 4), e.Size);
        Assert.Equal(0, e.SolidCount);

        var one = new VoxelGrid(1, 1, 1);
        one.Set(0, 0, 0, 255);
        var (o, _) = Assert.Single(Read(Write(one, ColourPalette())));
        Assert.Equal(255, o.Get(0, 0, 0));
    }

    [Fact]
    public void RoundTrip_LargestAllowedDimension()
    {
        var g = new VoxelGrid(256, 2, 3);
        g.Set(255, 1, 2, 7);
        g.Set(0, 0, 0, 8);
        var (r, _) = Assert.Single(Read(Write(g, ColourPalette())));
        Assert.Equal(new Int3(256, 2, 3), r.Size);
        Assert.Equal(7, r.Get(255, 1, 2));
        Assert.Equal(8, r.Get(0, 0, 0));
        Assert.Equal(2, r.SolidCount);

        var tall = new VoxelGrid(2, 256, 2);
        tall.Set(1, 255, 1, 4);
        var (t, _) = Assert.Single(Read(Write(tall, ColourPalette())));
        Assert.Equal(4, t.Get(1, 255, 1));
    }

    [Theory]
    [InlineData(257, 1, 1)]
    [InlineData(1, 257, 1)]
    [InlineData(1, 1, 257)]
    [InlineData(300, 300, 300)]
    public void Write_RejectsADimensionOver256(int x, int y, int z)
    {
        var g = new VoxelGrid(x, y, z);
        using var ms = new MemoryStream();
        Assert.Throws<ArgumentException>(() => VoxFile.Write(ms, g, ColourPalette()));
        Assert.Equal(0, ms.Length);   // nothing half-written
    }

    [Fact]
    public void Read_ReturnsEveryModel_SharingOnePalette_AndSkipsUnknownChunksAndInvalidVoxels()
    {
        var rgba = new byte[1024];
        rgba[0] = 10; rgba[1] = 20; rgba[2] = 30; rgba[3] = 255;      // colour of id 1
        byte[] file = VoxBytes(
            Chunk("PACK", Ints(2)),
            Chunk("SIZE", Ints(4, 5, 6)),
            Chunk("XYZI", Xyzi((1, 2, 3, 1), (0, 0, 0, 0), (9, 9, 9, 5))),  // colour 0 and an out-of-range voxel are dropped
            Chunk("nTRN", new byte[16]),
            Chunk("SIZE", Ints(2, 2, 2)),
            Chunk("XYZI", Xyzi((1, 1, 1, 2))),
            Chunk("RGBA", rgba));
        var models = Read(file);

        Assert.Equal(2, models.Count);
        Assert.Same(models[0].Palette, models[1].Palette);
        var a = models[0].Grid;
        Assert.Equal(new Int3(4, 6, 5), a.Size);                 // file (x, y, z) = (4, 5, 6) becomes grid (x, z, y)
        Assert.Equal(1, a.SolidCount);
        Assert.Equal(1, a.Get(1, 3, 2));                         // file (1, 2, 3) becomes grid (1, 3, 2)
        Assert.Equal(2, models[1].Grid.Get(1, 1, 1));
        Assert.Equal(VoxelMaterial.Pack(10, 20, 30, 255), models[0].Palette[1].Rgba);
    }

    [Fact]
    public void Read_FileWithoutRgbaChunk_UsesMidGrey()
    {
        var models = Read(VoxBytes(Chunk("SIZE", Ints(1, 1, 1)), Chunk("XYZI", Xyzi((0, 0, 0, 3)))));
        var (g, p) = Assert.Single(models);
        Assert.Equal(3, g.Get(0, 0, 0));
        Assert.Equal(0x808080FFu, p[3].Rgba);
        Assert.Equal(0x808080FFu, p[255].Rgba);
    }

    [Fact]
    public void Read_RejectsBadInput_WithInvalidDataException()
    {
        Assert.Throws<InvalidDataException>(() => Read(Array.Empty<byte>()));
        Assert.Throws<InvalidDataException>(() => Read(new byte[] { (byte)'V', (byte)'O', (byte)'X' }));
        Assert.Throws<InvalidDataException>(() => Read(Encoding.ASCII.GetBytes("NOPE\0\0\0\0\0\0\0\0\0\0\0\0")));

        // XYZI before any SIZE
        Assert.Throws<InvalidDataException>(() => Read(VoxBytes(Chunk("XYZI", Xyzi((0, 0, 0, 1))))));
        // oversized model
        Assert.Throws<InvalidDataException>(() => Read(VoxBytes(Chunk("SIZE", Ints(300, 1, 1)))));
        Assert.Throws<InvalidDataException>(() => Read(VoxBytes(Chunk("SIZE", Ints(0, 1, 1)))));
        // voxel count larger than the chunk
        var lying = Xyzi((0, 0, 0, 1));
        BinaryPrimitives.WriteInt32LittleEndian(lying, 50);
        Assert.Throws<InvalidDataException>(() => Read(VoxBytes(Chunk("SIZE", Ints(2, 2, 2)), Chunk("XYZI", lying))));
        // chunk length beyond the end of the data
        byte[] good = VoxBytes(Chunk("SIZE", Ints(2, 2, 2)), Chunk("XYZI", Xyzi((0, 0, 0, 1))));
        byte[] cut = good.AsSpan(0, good.Length - 6).ToArray();
        Assert.Throws<InvalidDataException>(() => Read(cut));
        // short RGBA chunk
        Assert.Throws<InvalidDataException>(() => Read(VoxBytes(Chunk("RGBA", new byte[100]))));
    }

    [Fact]
    public void Write_LeavesTheStreamOpenAndAppendsNothingElse()
    {
        using var ms = new MemoryStream();
        VoxFile.Write(ms, TestData.Solid(2, 2, 2, 1), ColourPalette());
        Assert.True(ms.CanWrite);
        long len = ms.Length;
        Assert.Equal(8 + 12 + 24 + (12 + 4 + 4 * 8) + (12 + 1024), len);
    }
}
