using System.Buffers.Binary;
using System.IO.Compression;

namespace VoxelKit;

/// <summary>
/// Binary cache of a built <see cref="VoxelVolume"/>, so a world is generated once and loaded from disk afterwards.
/// Format: header (magic, <see cref="FormatVersion"/>, content hash, size in chunks, chunk count) followed by a Deflate
/// stream holding, per chunk, either a uniform id or run-length-encoded voxels. Uses
/// <see cref="VoxelVolume.IsChunkUniform"/>, <see cref="VoxelVolume.ReadChunk"/>, <see cref="VoxelVolume.WriteChunk"/>
/// and <see cref="VoxelVolume.FillChunk"/>; it needs no other access to the volume's internals.
///
/// Layout (little endian). Header, 32 bytes, uncompressed: magic "VXVC", int version, ulong hash, int sizeX, sizeY,
/// sizeZ (in chunks), int chunkCount. Then the Deflate stream. Chunks follow in x-fastest, then y, then z order. Each
/// starts with a tag byte: 0 = uniform (1 byte id follows), 1 = RLE (ushort run count, then per run ushort length and
/// byte id), 2 = raw (32768 bytes; used when RLE would not be smaller).
/// </summary>
public static class VolumeCache
{
    /// <summary>Bumped whenever the file layout changes. Part of the header; a mismatch makes <see cref="Load"/> return null.</summary>
    public const int FormatVersion = 1;

    private const uint Magic = 0x43565856; // "VXVC" little endian
    private const int HeaderSize = 32;
    private const int MaxChunkAxis = 1024;
    private const long MaxChunkCount = 1 << 22;
    private const byte TagUniform = 0, TagRle = 1, TagRaw = 2;
    private const int ChunkVolume = VoxelVolume.ChunkVolume;

    /// <summary>Writes the volume. <paramref name="contentHash"/> identifies the generator inputs (the caller computes
    /// it; the caller provides one, for example a hash of the generator inputs). The stream is left open.</summary>
    public static void Save(Stream s, VoxelVolume v, ulong contentHash)
    {
        Int3 sc = v.SizeInChunks;
        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4), FormatVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(8), contentHash);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16), sc.X);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(20), sc.Y);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24), sc.Z);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28), sc.X * sc.Y * sc.Z);
        s.Write(header);

        byte[] voxels = new byte[ChunkVolume];
        byte[] rle = new byte[3 * ChunkVolume + 4];
        using var deflate = new DeflateStream(s, CompressionLevel.Fastest, leaveOpen: true);
        using var output = new BufferedStream(deflate, 1 << 16);
        Span<byte> small = stackalloc byte[4];

        for (int z = 0; z < sc.Z; z++)
        for (int y = 0; y < sc.Y; y++)
        for (int x = 0; x < sc.X; x++)
        {
            var c = new Int3(x, y, z);
            if (v.IsChunkUniform(c, out byte id))
            {
                small[0] = TagUniform;
                small[1] = id;
                output.Write(small.Slice(0, 2));
                continue;
            }

            v.ReadChunk(c, voxels);
            int runs = 0;
            int pos = 3;
            int i = 0;
            while (i < ChunkVolume)
            {
                byte b = voxels[i];
                int j = i + 1;
                while (j < ChunkVolume && voxels[j] == b) j++;
                int len = j - i;
                rle[pos] = (byte)len;
                rle[pos + 1] = (byte)(len >> 8);
                rle[pos + 2] = b;
                pos += 3;
                runs++;
                i = j;
                if (pos >= ChunkVolume + 3) break; // not smaller than raw; give up
            }

            if (i >= ChunkVolume && pos < ChunkVolume + 3)
            {
                rle[0] = TagRle;
                rle[1] = (byte)runs;
                rle[2] = (byte)(runs >> 8);
                output.Write(rle, 0, pos);
            }
            else
            {
                output.WriteByte(TagRaw);
                output.Write(voxels, 0, ChunkVolume);
            }
        }

        output.Flush();
        deflate.Flush();
    }

    /// <summary>Reads a volume. Returns null, and never throws, when the magic, version or hash does not match or the
    /// data is truncated or corrupt; the caller then rebuilds. The returned volume has an empty dirty set.
    /// The stream is left open.</summary>
    public static VoxelVolume? Load(Stream s, ulong expectedHash)
    {
        try
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            s.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic) return null;
            if (BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4)) != FormatVersion) return null;
            if (BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(8)) != expectedHash) return null;
            int sx = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(16));
            int sy = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(20));
            int sz = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(24));
            int count = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(28));
            if (sx < 1 || sy < 1 || sz < 1 || sx > MaxChunkAxis || sy > MaxChunkAxis || sz > MaxChunkAxis) return null;
            long total = (long)sx * sy * sz;
            if (total > MaxChunkCount || total != count) return null;

            var volume = new VoxelVolume(new Int3(sx, sy, sz));
            byte[] voxels = new byte[ChunkVolume];
            byte[] runBuf = new byte[3 * ChunkVolume];
            using var deflate = new DeflateStream(s, CompressionMode.Decompress, leaveOpen: true);
            using var input = new BufferedStream(deflate, 1 << 16);
            Span<byte> small = stackalloc byte[2];

            for (int z = 0; z < sz; z++)
            for (int y = 0; y < sy; y++)
            for (int x = 0; x < sx; x++)
            {
                var c = new Int3(x, y, z);
                int tag = input.ReadByte();
                if (tag == TagUniform)
                {
                    int id = input.ReadByte();
                    if (id < 0) return null;
                    if (id != 0) volume.FillChunk(c, (byte)id);
                }
                else if (tag == TagRle)
                {
                    input.ReadExactly(small);
                    int runs = small[0] | (small[1] << 8);
                    if (runs < 1 || runs > ChunkVolume) return null;
                    input.ReadExactly(runBuf, 0, runs * 3);
                    int pos = 0;
                    for (int r = 0; r < runs; r++)
                    {
                        int len = runBuf[r * 3] | (runBuf[r * 3 + 1] << 8);
                        if (len < 1 || len > ChunkVolume - pos) return null;
                        voxels.AsSpan(pos, len).Fill(runBuf[r * 3 + 2]);
                        pos += len;
                    }
                    if (pos != ChunkVolume) return null;
                    volume.WriteChunk(c, voxels);
                }
                else if (tag == TagRaw)
                {
                    input.ReadExactly(voxels, 0, ChunkVolume);
                    volume.WriteChunk(c, voxels);
                }
                else
                {
                    return null;
                }
            }

            volume.ClearDirty();
            return volume;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
