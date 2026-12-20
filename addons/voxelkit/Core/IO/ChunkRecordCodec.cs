using System.Buffers.Binary;
using System.IO.Compression;

namespace VoxelKit;

/// <summary>
/// Encoding of one 32 x 32 x 32 chunk for <see cref="ChunkRegionStore"/>. Tags: 0 uniform (1 id byte), 1 run-length
/// (ushort run count, then per run ushort length and id), 2 raw (32768 bytes), 3 palette (byte count n in 2..16, n
/// ids, then 1, 2 or 4 bits per voxel, same packing as <see cref="PackedChunk"/>). Bit 0x80 on the tag means the
/// payload is Deflate-compressed. Encoding picks the smallest of run-length, palette and raw, then keeps the Deflate
/// form when it is at least 10% smaller.
/// </summary>
internal static class ChunkRecordCodec
{
    public const byte TagUniform = 0, TagRle = 1, TagRaw = 2, TagPalette = 3, FlagDeflate = 0x80;
    private const int Volume = VoxelVolume.ChunkVolume;
    /// <summary>Largest payload an encoded chunk can have (raw, or an RLE form still smaller than raw).</summary>
    public const int MaxPayload = Volume + 64;

    [ThreadStatic] private static byte[]? _rle;
    [ThreadStatic] private static byte[]? _inflate;

    public static byte[] Encode(ReadOnlySpan<byte> src, bool deflate, out byte tag)
    {
        if (src.Length != Volume) throw new ArgumentException("chunk data must be 32768 bytes", nameof(src));
        byte first = src[0];
        if (src.IndexOfAnyExcept(first) < 0)
        {
            tag = TagUniform;
            return [first];
        }

        // Run-length candidate; abandoned once it is not smaller than raw.
        byte[] rle = _rle ??= new byte[3 * Volume + 8];
        int pos = 2, runs = 0, i = 0;
        while (i < Volume)
        {
            byte b = src[i];
            int j = i + 1;
            while (j < Volume && src[j] == b) j++;
            int len = j - i;
            rle[pos] = (byte)len; rle[pos + 1] = (byte)(len >> 8); rle[pos + 2] = b;
            pos += 3; runs++; i = j;
            if (pos >= Volume) break;
        }
        int rleSize = i >= Volume && pos < Volume ? pos : int.MaxValue;

        // Palette candidate.
        Span<byte> map = stackalloc byte[256];
        map.Fill(255);
        Span<byte> pal = stackalloc byte[16];
        int n = 0;
        bool palOk = true;
        for (int k = 0; k < Volume; k++)
        {
            byte v = src[k];
            if (map[v] != 255) continue;
            if (n == 16) { palOk = false; break; }
            map[v] = (byte)n; pal[n++] = v;
        }
        int bits = n <= 2 ? 1 : n <= 4 ? 2 : 4;
        int palSize = palOk ? 1 + n + Volume * bits / 8 : int.MaxValue;

        byte[] payload;
        if (palSize < rleSize && palSize < Volume)
        {
            payload = new byte[palSize];
            payload[0] = (byte)n;
            pal.Slice(0, n).CopyTo(payload.AsSpan(1));
            PackBits(src, map, bits, payload.AsSpan(1 + n));
            tag = TagPalette;
        }
        else if (rleSize < Volume)
        {
            payload = new byte[rleSize];
            rle[0] = (byte)runs; rle[1] = (byte)(runs >> 8);
            Buffer.BlockCopy(rle, 0, payload, 0, rleSize);
            tag = TagRle;
        }
        else
        {
            payload = src.ToArray();
            tag = TagRaw;
        }

        if (deflate && payload.Length >= 128)
        {
            var ms = new MemoryStream(payload.Length);
            using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true)) ds.Write(payload);
            if (ms.Length * 10 < payload.Length * 9L)
            {
                tag |= FlagDeflate;
                return ms.ToArray();
            }
        }
        return payload;
    }

    /// <summary>Decodes into <paramref name="dst"/> (32768 bytes). False when the payload is malformed.</summary>
    public static bool Decode(byte tag, ReadOnlySpan<byte> payload, Span<byte> dst)
    {
        try
        {
            if ((tag & FlagDeflate) != 0)
            {
                byte[] buf = _inflate ??= new byte[MaxPayload * 4];
                int total = 0;
                using (var ds = new DeflateStream(new MemoryStream(payload.ToArray()), CompressionMode.Decompress))
                {
                    int r;
                    while (total < buf.Length && (r = ds.Read(buf, total, buf.Length - total)) > 0) total += r;
                }
                return DecodePlain((byte)(tag & ~FlagDeflate), buf.AsSpan(0, total), dst);
            }
            return DecodePlain(tag, payload, dst);
        }
        catch (InvalidDataException) { return false; }
    }

    private static bool DecodePlain(byte tag, ReadOnlySpan<byte> p, Span<byte> dst)
    {
        switch (tag)
        {
            case TagUniform:
                if (p.Length != 1) return false;
                dst.Slice(0, Volume).Fill(p[0]);
                return true;
            case TagRaw:
                if (p.Length != Volume) return false;
                p.CopyTo(dst);
                return true;
            case TagRle:
            {
                if (p.Length < 2) return false;
                int runs = BinaryPrimitives.ReadUInt16LittleEndian(p);
                if (runs < 1 || p.Length != 2 + runs * 3) return false;
                int at = 0;
                for (int r = 0; r < runs; r++)
                {
                    int len = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(2 + r * 3));
                    if (len < 1 || len > Volume - at) return false;
                    dst.Slice(at, len).Fill(p[4 + r * 3]);
                    at += len;
                }
                return at == Volume;
            }
            case TagPalette:
            {
                if (p.Length < 1) return false;
                int n = p[0];
                if (n < 2 || n > 16) return false;
                int bits = n <= 2 ? 1 : n <= 4 ? 2 : 4;
                if (p.Length != 1 + n + Volume * bits / 8) return false;
                ReadOnlySpan<byte> pal = p.Slice(1, n);
                ReadOnlySpan<byte> d = p.Slice(1 + n);
                int mask = (1 << bits) - 1;
                int per = 8 / bits;
                Span<byte> full = stackalloc byte[16];
                pal.CopyTo(full);
                for (int k = 0; k < d.Length; k++)
                {
                    int b = d[k], o = k * per;
                    for (int s = 0; s < per; s++) dst[o + s] = full[(b >> (s * bits)) & mask];
                }
                return true;
            }
            default: return false;
        }
    }

    private static void PackBits(ReadOnlySpan<byte> src, ReadOnlySpan<byte> map, int bits, Span<byte> data)
    {
        int per = 8 / bits;
        for (int k = 0; k < data.Length; k++)
        {
            int o = k * per, b = 0;
            for (int s = 0; s < per; s++) b |= map[src[o + s]] << (s * bits);
            data[k] = (byte)b;
        }
    }
}

internal static class Crc32
{
    private static readonly uint[] Table = Build();

    private static uint[] Build()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        uint c = ~crc;
        var t = Table;
        foreach (byte b in data) c = t[(c ^ b) & 0xFF] ^ (c >> 8);
        return ~c;
    }
}
