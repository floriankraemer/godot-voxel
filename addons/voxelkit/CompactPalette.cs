using Godot;
using NVector3 = System.Numerics.Vector3;

namespace VoxelKit.Engine;

/// <summary>
/// Compact vertex mode (<see cref="VoxelWorld.CompactVertices"/>): the palette as a 256 x 2 RGBA32F texture that the
/// <c>voxel_compact*.gdshader</c> shaders read per vertex, and the reverse lookup from a mesh vertex (colour and material
/// parameters) to the palette id that produced it. Main thread only.
/// Texel (id, 0) = albedo rgb (the palette byte divided by 255, sRGB) and emission; texel (id, 1) = roughness, metallic.
/// </summary>
internal sealed class CompactPalette : IDisposable
{
    private readonly Dictionary<(uint Rgb, uint E, uint R, uint M), byte> _ids = new();
    private bool _warned;

    /// <summary>The palette texture; freed by <see cref="Dispose"/>.</summary>
    public Rid Texture { get; private set; }

    public CompactPalette(VoxelPalette palette)
    {
        var data = new float[256 * 2 * 4];
        var all = palette.Materials;
        for (int id = 255; id >= 0; id--)
        {
            var m = all[id];
            uint rgb = m.R | (uint)m.G << 8 | (uint)m.B << 16;
            // Same division as the mesh colour streams (byte / 255), so the albedo is bit-identical to the COLOR attribute.
            data[id * 4] = m.R / 255f;
            data[id * 4 + 1] = m.G / 255f;
            data[id * 4 + 2] = m.B / 255f;
            data[id * 4 + 3] = m.Emission;
            data[(256 + id) * 4] = m.Roughness;
            data[(256 + id) * 4 + 1] = m.Metallic;
            // Equal materials are interchangeable; the lowest id wins (the loop runs downwards).
            if (id > 0) _ids[(rgb, BitConverter.SingleToUInt32Bits(m.Emission), BitConverter.SingleToUInt32Bits(m.Roughness), BitConverter.SingleToUInt32Bits(m.Metallic))] = (byte)id;
        }
        var bytes = new byte[data.Length * 4];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        var img = Image.CreateFromData(256, 2, false, Image.Format.Rgbaf, bytes);
        Texture = RenderingServer.Texture2DCreate(img);
    }

    /// <summary>Palette id of every vertex of a chunk copy, from its colour bytes and material table.
    /// A vertex whose material is not in the palette gets id 0 (warns once).</summary>
    public void Fill(uint[] colors, ushort[] mat, NVector3[] table, int n, byte[] dst)
    {
        // Direct-mapped cache of (colour, table index) to id, valid for this call only (the table is fixed during it);
        // most meshes use a handful of materials, so the dictionary is hit a few times per chunk.
        Span<uint> cacheRgb = stackalloc uint[64];
        Span<int> cacheMat = stackalloc int[64];
        Span<byte> cacheId = stackalloc byte[64];
        cacheRgb.Fill(uint.MaxValue);
        uint lastRgb = uint.MaxValue;
        int lastMat = -1;
        byte lastId = 0;
        for (int i = 0; i < n; i++)
        {
            uint rgb = colors[i] & 0xFFFFFFu;
            int m = mat[i];
            if (rgb == lastRgb && m == lastMat) { dst[i] = lastId; continue; }
            lastRgb = rgb;
            lastMat = m;
            int slot = (int)((rgb * 2654435761u + (uint)m * 40503u) >> 26);
            if (cacheRgb[slot] == rgb && cacheMat[slot] == m) { dst[i] = lastId = cacheId[slot]; continue; }
            var t = table[m];
            if (!_ids.TryGetValue((rgb, BitConverter.SingleToUInt32Bits(t.X), BitConverter.SingleToUInt32Bits(t.Y), BitConverter.SingleToUInt32Bits(t.Z)), out byte id))
            {
                id = 0;
                if (!_warned) { _warned = true; GD.PushWarning("ChunkRenderer: a mesh vertex has a material that is not in the palette (was the palette changed after Load?)."); }
            }
            cacheRgb[slot] = rgb; cacheMat[slot] = m; cacheId[slot] = id;
            dst[i] = lastId = id;
        }
    }

    public void Dispose()
    {
        if (Texture.IsValid) RenderingServer.FreeRid(Texture);
        Texture = default;
    }
}
