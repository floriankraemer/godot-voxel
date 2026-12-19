using System.Buffers.Binary;

namespace VoxelKit;

/// <summary>
/// MagicaVoxel <c>.vox</c> import and export. Useful for debugging and inspection, and for bringing models in from a voxel editor.
///
/// Axes: .vox is Z-up. Both directions swap Y and Z, so a grid's +Y is the file's +Z.
/// Palette: a file colour index i (1 to 255) maps to material id i. On read, each material gets the file's colour,
/// roughness 0.8, metallic 0, emission 0, <see cref="MatClass.Stone"/> and hardness 100. On write, the palette's
/// colours go to the <c>RGBA</c> chunk (file byte order is R, G, B, A; see <see cref="VoxelMaterial.R"/> and friends).
/// </summary>
public static class VoxFile
{
    private const int Version = 150;
    private const int MaxDim = 256;
    private const uint DefaultGrey = 0x808080FF;

    /// <summary>Reads every model in the file (chunks <c>SIZE</c>, <c>XYZI</c>, <c>RGBA</c>; other chunks are skipped).
    /// All models share the file's one palette; each tuple carries the same palette instance. When the file has no
    /// <c>RGBA</c> chunk, the palette is filled with mid-grey. Throws <see cref="InvalidDataException"/> on a bad header.</summary>
    public static List<(VoxelGrid Grid, VoxelPalette Palette)> Read(Stream s)
    {
        using var copy = new MemoryStream();
        s.CopyTo(copy);
        byte[] data = copy.ToArray();

        if (data.Length < 8 || data[0] != (byte)'V' || data[1] != (byte)'O' || data[2] != (byte)'X' || data[3] != (byte)' ')
            throw new InvalidDataException("Not a MagicaVoxel file (bad magic).");

        var grids = new List<VoxelGrid>();
        uint[]? colours = null;
        Int3 pendingSize = default;
        bool havePending = false;

        int pos = 8;
        while (pos + 12 <= data.Length)
        {
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
            int content = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4));
            int children = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 8));
            pos += 12;
            if (content < 0 || children < 0 || content > data.Length - pos)
                throw new InvalidDataException("Corrupt .vox chunk length.");
            var body = data.AsSpan(pos, content);

            if (id == Tag("MAIN"))
            {
                // Children follow directly; parse them in this same loop.
                pos += content;
                continue;
            }

            if (id == Tag("SIZE"))
            {
                if (content < 12) throw new InvalidDataException("SIZE chunk too short.");
                int x = BinaryPrimitives.ReadInt32LittleEndian(body);
                int y = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(4));
                int z = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(8));
                if (x < 1 || y < 1 || z < 1 || x > MaxDim || y > MaxDim || z > MaxDim)
                    throw new InvalidDataException("Unsupported model size " + x + "x" + y + "x" + z + ".");
                pendingSize = new Int3(x, y, z);
                havePending = true;
            }
            else if (id == Tag("XYZI"))
            {
                if (!havePending) throw new InvalidDataException("XYZI chunk without a preceding SIZE chunk.");
                if (content < 4) throw new InvalidDataException("XYZI chunk too short.");
                int n = BinaryPrimitives.ReadInt32LittleEndian(body);
                if (n < 0 || (long)n * 4 > content - 4) throw new InvalidDataException("XYZI voxel count exceeds chunk.");
                // File (x, y, z) with z up becomes grid (x, z, y).
                var g = new VoxelGrid(pendingSize.X, pendingSize.Z, pendingSize.Y);
                var gd = g.Data;
                int sx = g.Size.X, sy = g.Size.Y;
                for (int i = 0; i < n; i++)
                {
                    int o = 4 + i * 4;
                    int fx = body[o], fy = body[o + 1], fz = body[o + 2];
                    byte ci = body[o + 3];
                    if (ci == 0) continue;
                    if (fx >= pendingSize.X || fy >= pendingSize.Y || fz >= pendingSize.Z) continue;
                    gd[fx + sx * (fz + sy * fy)] = ci;
                }
                g.RecountSolid();
                grids.Add(g);
                havePending = false;
            }
            else if (id == Tag("RGBA"))
            {
                if (content < 1024) throw new InvalidDataException("RGBA chunk too short.");
                colours = new uint[255];
                for (int i = 0; i < 255; i++)
                    colours[i] = VoxelMaterial.Pack(body[i * 4], body[i * 4 + 1], body[i * 4 + 2], body[i * 4 + 3]);
            }

            pos += content;
            // Unknown chunks and any children of leaf chunks are skipped by length.
            if (children > data.Length - pos) throw new InvalidDataException("Corrupt .vox chunk length.");
            pos += children;
        }

        var palette = new VoxelPalette();
        for (int i = 1; i <= 255; i++)
        {
            uint rgba = colours != null ? colours[i - 1] : DefaultGrey;
            palette.Set((byte)i, new VoxelMaterial(rgba, 0.8f, 0f, 0f, MatClass.Stone, 100));
        }

        var result = new List<(VoxelGrid, VoxelPalette)>(grids.Count);
        foreach (var g in grids) result.Add((g, palette));
        return result;
    }

    /// <summary>Writes one model. Each dimension must be at most 256 (the format's limit).</summary>
    public static void Write(Stream s, VoxelGrid g, VoxelPalette p)
    {
        if (g.Size.X > MaxDim || g.Size.Y > MaxDim || g.Size.Z > MaxDim)
            throw new ArgumentException(
                $"Grid {g.Size} is too large for .vox: each dimension must be at most {MaxDim}.", nameof(g));

        var src = g.Data;
        int n = 0;
        for (int i = 0; i < src.Length; i++)
            if (src[i] != 0) n++;

        int xyziContent = 4 + 4 * n;
        int children = (12 + 12) + (12 + xyziContent) + (12 + 1024);
        byte[] buf = new byte[8 + 12 + children];
        var w = buf.AsSpan();
        int pos = 0;
        buf[0] = (byte)'V'; buf[1] = (byte)'O'; buf[2] = (byte)'X'; buf[3] = (byte)' ';
        BinaryPrimitives.WriteInt32LittleEndian(w.Slice(4), Version);
        pos = 8;
        pos = Header(w, pos, "MAIN", 0, children);
        pos = Header(w, pos, "SIZE", 12, 0);
        // File size is (x, z, y): the grid's Y is the file's Z.
        BinaryPrimitives.WriteInt32LittleEndian(w.Slice(pos), g.Size.X);
        BinaryPrimitives.WriteInt32LittleEndian(w.Slice(pos + 4), g.Size.Z);
        BinaryPrimitives.WriteInt32LittleEndian(w.Slice(pos + 8), g.Size.Y);
        pos += 12;
        pos = Header(w, pos, "XYZI", xyziContent, 0);
        BinaryPrimitives.WriteInt32LittleEndian(w.Slice(pos), n);
        pos += 4;
        int sx = g.Size.X, sy = g.Size.Y, sz = g.Size.Z;
        int idx = 0;
        for (int z = 0; z < sz; z++)
        for (int y = 0; y < sy; y++)
        for (int x = 0; x < sx; x++, idx++)
        {
            byte id = src[idx];
            if (id == 0) continue;
            buf[pos] = (byte)x;
            buf[pos + 1] = (byte)z;
            buf[pos + 2] = (byte)y;
            buf[pos + 3] = id;
            pos += 4;
        }
        pos = Header(w, pos, "RGBA", 1024, 0);
        for (int i = 1; i <= 255; i++)
        {
            if (!p.IsDefined((byte)i)) continue; // undefined ids stay zero in the file
            ref readonly VoxelMaterial m = ref p[(byte)i];
            int o = pos + (i - 1) * 4;
            buf[o] = m.R; buf[o + 1] = m.G; buf[o + 2] = m.B; buf[o + 3] = m.A;
        }
        // The 256th entry is unused by the format; left zero.
        pos += 1024;
        s.Write(buf, 0, pos);
    }

    private static uint Tag(string t) => (uint)(t[0] | (t[1] << 8) | (t[2] << 16) | (t[3] << 24));

    private static int Header(Span<byte> w, int pos, string tag, int content, int children)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(w.Slice(pos), Tag(tag));
        BinaryPrimitives.WriteInt32LittleEndian(w.Slice(pos + 4), content);
        BinaryPrimitives.WriteInt32LittleEndian(w.Slice(pos + 8), children);
        return pos + 12;
    }
}
