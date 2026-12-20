namespace VoxelKit;

/// <summary>
/// A chunk at rest: a palette of at most 16 ids and one 1-, 2- or 4-bit index per voxel, stored in whole bytes (the
/// widths divide 8, so an index never straddles a byte). 4096, 8192 or 16384 bytes instead of 32768. Immutable once built.
/// A chunk with more than 16 distinct ids (8 bits per voxel would be the plain array) and a chunk with one id (0 bits,
/// "uniform") are not stored as a <see cref="PackedChunk"/>; <see cref="SparseVolume"/> keeps those as a plain array or
/// as one id.
/// </summary>
internal sealed class PackedChunk
{
    private const int Volume = VoxelVolume.ChunkVolume;

    /// <summary>Bits per voxel index: 1, 2 or 4.</summary>
    public readonly int Bits;
    /// <summary>Palette, padded to 16 entries (unused entries are 0).</summary>
    public readonly byte[] Palette;
    /// <summary>Packed indices, least significant bits first, voxel order x | y &lt;&lt; 5 | z &lt;&lt; 10.</summary>
    public readonly byte[] Data;

    internal PackedChunk(int bits, byte[] palette, byte[] data)
    {
        Bits = bits;
        Palette = palette;
        Data = data;
    }

    /// <summary>Bytes held by the payload (palette and indices, not the object header).</summary>
    public int ByteSize => Palette.Length + Data.Length;

    /// <summary>Packs 32768 ids. Returns null when the chunk has fewer than 2 or more than 16 distinct ids.</summary>
    public static PackedChunk? TryEncode(ReadOnlySpan<byte> src) => TryEncode(src, null);

    /// <summary>As above; the result's arrays come from <paramref name="pool"/> when it has some (a null pool allocates).</summary>
    public static PackedChunk? TryEncode(ReadOnlySpan<byte> src, ChunkBufferPool? pool)
    {
        Span<byte> map = stackalloc byte[256];
        map.Fill(255);
        Span<byte> pal = stackalloc byte[16];
        pal.Clear();
        int n = 0;
        for (int i = 0; i < Volume; i++)
        {
            byte v = src[i];
            if (map[v] != 255) continue;
            if (n == 16) return null;
            map[v] = (byte)n;
            pal[n++] = v;
        }
        if (n < 2) return null;

        int bits = n <= 2 ? 1 : n <= 4 ? 2 : 4;
        PackedChunk result = pool?.RentPacked(bits) ?? new PackedChunk(bits, new byte[16], GC.AllocateUninitializedArray<byte>(Volume * bits / 8));
        pal.CopyTo(result.Palette);
        byte[] data = result.Data;
        if (bits == 4)
        {
            for (int i = 0; i < data.Length; i++)
                data[i] = (byte)(map[src[2 * i]] | (map[src[2 * i + 1]] << 4));
        }
        else if (bits == 2)
        {
            for (int i = 0; i < data.Length; i++)
            {
                int j = 4 * i;
                data[i] = (byte)(map[src[j]] | (map[src[j + 1]] << 2) | (map[src[j + 2]] << 4) | (map[src[j + 3]] << 6));
            }
        }
        else
        {
            for (int i = 0; i < data.Length; i++)
            {
                int j = 8 * i;
                data[i] = (byte)(map[src[j]] | (map[src[j + 1]] << 1) | (map[src[j + 2]] << 2) | (map[src[j + 3]] << 3)
                               | (map[src[j + 4]] << 4) | (map[src[j + 5]] << 5) | (map[src[j + 6]] << 6) | (map[src[j + 7]] << 7));
            }
        }
        return result;
    }

    /// <summary>Unpacks all 32768 ids.</summary>
    public void Decode(Span<byte> dst)
    {
        byte[] p = Palette;
        byte[] d = Data;
        if (Bits == 4)
        {
            for (int i = 0; i < d.Length; i++)
            {
                int b = d[i];
                dst[2 * i] = p[b & 15];
                dst[2 * i + 1] = p[b >> 4];
            }
        }
        else if (Bits == 2)
        {
            for (int i = 0; i < d.Length; i++)
            {
                int b = d[i], j = 4 * i;
                dst[j] = p[b & 3];
                dst[j + 1] = p[(b >> 2) & 3];
                dst[j + 2] = p[(b >> 4) & 3];
                dst[j + 3] = p[b >> 6];
            }
        }
        else
        {
            for (int i = 0; i < d.Length; i++)
            {
                int b = d[i], j = 8 * i;
                dst[j] = p[b & 1];
                dst[j + 1] = p[(b >> 1) & 1];
                dst[j + 2] = p[(b >> 2) & 1];
                dst[j + 3] = p[(b >> 3) & 1];
                dst[j + 4] = p[(b >> 4) & 1];
                dst[j + 5] = p[(b >> 5) & 1];
                dst[j + 6] = p[(b >> 6) & 1];
                dst[j + 7] = p[b >> 7];
            }
        }
    }

    /// <summary>One voxel, without unpacking the chunk.</summary>
    public byte Get(int index)
    {
        int bit = index * Bits;
        return Palette[(Data[bit >> 3] >> (bit & 7)) & ((1 << Bits) - 1)];
    }
}
