using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

[assembly: InternalsVisibleTo("VoxelKit.Core.Tests")]

namespace VoxelKit;

/// <summary>
/// Sample <see cref="IVoxelGenerator"/>: 2D fractal value-noise heightmap with bedrock, stone, dirt and grass layers.
/// <para>The world function is <c>id(wx, wy, wz)</c> from the surface height <c>S(wx, wz) = floor(BaseHeight +
/// (2 fbm - 1) * Amplitude)</c> (voxel units): below <see cref="BedrockLayers"/> bedrock, above S air, S grass, the
/// next <see cref="DirtDepth"/> voxels dirt, stone below. LOD cells sample this function at their sample point (see
/// <see cref="IVoxelGenerator"/>), so a LOD-L cell is exactly the LOD-0 voxel at that point.</para>
/// <para>Heights use <see cref="Vector256{T}"/> (8 columns at a time) when hardware accelerated, with a scalar path
/// that gives bit-identical results. Thread-safe: immutable after construction.</para>
/// </summary>
public sealed class HeightmapGenerator : IVoxelGenerator
{
    /// <summary>Noise seed.</summary>
    public int Seed { get; init; } = 1337;
    /// <summary>Mean surface height in voxels (world Y).</summary>
    public float BaseHeight { get; init; } = 64f;
    /// <summary>Surface varies within BaseHeight ± Amplitude, in voxels.</summary>
    public float Amplitude { get; init; } = 48f;
    /// <summary>fBm octaves (1..16), lacunarity 2, gain 0.5.</summary>
    public int Octaves { get; init; } = 5;
    /// <summary>Base frequency in noise cycles per voxel (wavelength = 1 / Frequency voxels).</summary>
    public float Frequency { get; init; } = 1f / 256f;
    /// <summary>World voxels with y below this are bedrock.</summary>
    public int BedrockLayers { get; init; } = 2;
    /// <summary>Number of dirt voxels under the grass layer.</summary>
    public int DirtDepth { get; init; } = 3;
    public byte Bedrock { get; init; } = 1;
    public byte Stone { get; init; } = 2;
    public byte Dirt { get; init; } = 3;
    public byte Grass { get; init; } = 4;

    /// <summary>Test hook: use the scalar height path even when SIMD is available.</summary>
    internal bool ForceScalar { get; set; }

    private const int N = VoxelVolume.ChunkSize;

    /// <inheritdoc/>
    public bool TryGetUniform(Int3 chunk, int lod, out byte id)
    {
        id = 0;
        if ((uint)lod > 24) return false;
        GetYRange(chunk.Y, lod, out long ymin, out long ymax);
        long maxS = (long)Math.Floor((double)BaseHeight + Amplitude) + 1;
        long minS = (long)Math.Floor((double)BaseHeight - Amplitude) - 1;
        if (ymax < BedrockLayers) { id = Bedrock; return true; }
        if (ymin < BedrockLayers) return false;
        if (ymin > maxS) { id = 0; return true; }
        if (ymax <= minS - DirtDepth - 1) { id = Stone; return true; }
        return false;
    }

    /// <inheritdoc/>
    public void Generate(Int3 chunk, int lod, Span<byte> dst)
    {
        if (dst.Length < VoxelVolume.ChunkVolume) throw new ArgumentException("dst must hold 32768 ids", nameof(dst));
        if ((uint)lod > 24) throw new ArgumentOutOfRangeException(nameof(lod));
        dst = dst[..VoxelVolume.ChunkVolume];
        if (TryGetUniform(chunk, lod, out byte u)) { dst.Fill(u); return; }

        Span<int> surf = stackalloc int[N * N]; // index x | z << 5
        ComputeHeights(chunk, lod, surf);
        GetYRange(chunk.Y, lod, out long ymin, out _);
        long step = 1L << lod;

        for (int z = 0; z < N; z++)
        {
            ReadOnlySpan<int> row = surf.Slice(z * N, N);
            int rmin = int.MaxValue, rmax = int.MinValue;
            foreach (int s in row) { if (s < rmin) rmin = s; if (s > rmax) rmax = s; }
            for (int y = 0; y < N; y++)
            {
                long wy = ymin + y * step;
                Span<byte> o = dst.Slice(y << 5 | z << 10, N);
                if (wy < BedrockLayers) o.Fill(Bedrock);
                else if (wy > rmax) o.Clear();
                else if (wy < (long)rmin - DirtDepth) o.Fill(Stone);
                else
                    for (int x = 0; x < N; x++)
                    {
                        long depth = row[x] - wy;
                        o[x] = depth < 0 ? (byte)0 : depth == 0 ? Grass : depth <= DirtDepth ? Dirt : Stone;
                    }
            }
        }
    }

    /// <summary>World voxel id at one voxel (the LOD-0 world function). For tests and tools.</summary>
    public byte IdAt(int wx, int wy, int wz)
    {
        int s = Surface(wx, wz);
        if (wy < BedrockLayers) return Bedrock;
        long depth = (long)s - wy;
        return depth < 0 ? (byte)0 : depth == 0 ? Grass : depth <= DirtDepth ? Dirt : Stone;
    }

    private void GetYRange(int cy, int lod, out long ymin, out long ymax)
    {
        long step = 1L << lod, half = lod > 0 ? step >> 1 : 0;
        ymin = (long)cy * N * step + half;
        ymax = ymin + (N - 1) * step;
    }

    // ---- heights ----

    private int OctaveCount => Math.Clamp(Octaves, 1, 16);

    private int Surface(int wx, int wz)
    {
        float h = Height(wx, wz);
        return (int)MathF.Floor(h);
    }

    private float Height(float x, float z)
    {
        int oct = OctaveCount;
        float sum = 0, amp = 1, total = 0, freq = Frequency;
        for (int i = 0; i < oct; i++)
        {
            sum += amp * Value2(x * freq, z * freq, Seed + i * 1013);
            total += amp;
            amp *= 0.5f;
            freq *= 2f;
        }
        float n = sum / total;
        return BaseHeight + (n * 2f - 1f) * Amplitude;
    }

    private void ComputeHeights(Int3 chunk, int lod, Span<int> surf)
    {
        int step = 1 << lod, half = lod > 0 ? step >> 1 : 0;
        int x0 = chunk.X * N * step + half, z0 = chunk.Z * N * step + half;
        bool simd = !ForceScalar && Vector256.IsHardwareAccelerated;
        Span<float> lane = stackalloc float[8];
        for (int z = 0; z < N; z++)
        {
            float wz = z0 + z * step;
            int x = 0;
            if (simd)
                for (; x < N; x += 8)
                {
                    for (int l = 0; l < 8; l++) lane[l] = x0 + (x + l) * step;
                    var h = HeightV(Vector256.Create<float>(lane), Vector256.Create(wz));
                    Vector256.ConvertToInt32(Vector256.Floor(h)).CopyTo(surf.Slice(z * N + x, 8));
                }
            for (; x < N; x++) surf[z * N + x] = (int)MathF.Floor(Height(x0 + x * step, wz));
        }
    }

    private Vector256<float> HeightV(Vector256<float> x, Vector256<float> z)
    {
        int oct = OctaveCount;
        var sum = Vector256<float>.Zero;
        float amp = 1, total = 0, freq = Frequency;
        for (int i = 0; i < oct; i++)
        {
            sum += Vector256.Create(amp) * Value2V(x * Vector256.Create(freq), z * Vector256.Create(freq), Seed + i * 1013);
            total += amp;
            amp *= 0.5f;
            freq *= 2f;
        }
        var n = sum / Vector256.Create(total);
        return Vector256.Create(BaseHeight) + (n * Vector256.Create(2f) - Vector256.Create(1f)) * Vector256.Create(Amplitude);
    }

    // ---- 2D value noise (scalar and Vector256 versions must stay operation-for-operation identical) ----

    private const uint C1 = 0x85EBCA6Bu, C2 = 0xC2B2AE35u, C3 = 0x27D4EB2Fu, C4 = 0x165667B1u;
    private const uint C0 = 0x9E3779B1u, C0b = 0x7F4A7C15u;

    private static uint Hash(int x, int z, int seed)
    {
        uint h = (uint)seed * C0 + C0b;
        h ^= (uint)x * C1;
        h = ((h << 13) | (h >> 19)) * C2;
        h ^= (uint)z * C3;
        h = ((h << 15) | (h >> 17)) * C4;
        h ^= h >> 16;
        h *= C1;
        h ^= h >> 13;
        h *= C2;
        h ^= h >> 16;
        return h;
    }

    private static float Hash01(int x, int z, int seed) => (int)(Hash(x, z, seed) >> 8) * (1f / 16777216f);

    private static float Value2(float x, float z, int seed)
    {
        float fx = MathF.Floor(x), fz = MathF.Floor(z);
        int ix = (int)fx, iz = (int)fz;
        float tx = x - fx, tz = z - fz;
        tx = tx * tx * (3f - 2f * tx);
        tz = tz * tz * (3f - 2f * tz);
        float c00 = Hash01(ix, iz, seed), c10 = Hash01(ix + 1, iz, seed);
        float c01 = Hash01(ix, iz + 1, seed), c11 = Hash01(ix + 1, iz + 1, seed);
        float a = c00 + (c10 - c00) * tx, b = c01 + (c11 - c01) * tx;
        return a + (b - a) * tz;
    }

    private static Vector256<uint> HashV(Vector256<int> x, Vector256<int> z, int seed)
    {
        var h = Vector256.Create((uint)seed * C0 + C0b);
        h ^= x.AsUInt32() * Vector256.Create(C1);
        h = (Vector256.ShiftLeft(h, 13) | Vector256.ShiftRightLogical(h, 19)) * Vector256.Create(C2);
        h ^= z.AsUInt32() * Vector256.Create(C3);
        h = (Vector256.ShiftLeft(h, 15) | Vector256.ShiftRightLogical(h, 17)) * Vector256.Create(C4);
        h ^= Vector256.ShiftRightLogical(h, 16);
        h *= Vector256.Create(C1);
        h ^= Vector256.ShiftRightLogical(h, 13);
        h *= Vector256.Create(C2);
        h ^= Vector256.ShiftRightLogical(h, 16);
        return h;
    }

    private static Vector256<float> Hash01V(Vector256<int> x, Vector256<int> z, int seed) =>
        Vector256.ConvertToSingle(Vector256.ShiftRightLogical(HashV(x, z, seed), 8).AsInt32()) * Vector256.Create(1f / 16777216f);

    private static Vector256<float> Value2V(Vector256<float> x, Vector256<float> z, int seed)
    {
        var fx = Vector256.Floor(x);
        var fz = Vector256.Floor(z);
        var ix = Vector256.ConvertToInt32(fx);
        var iz = Vector256.ConvertToInt32(fz);
        var one = Vector256<int>.One;
        var three = Vector256.Create(3f);
        var two = Vector256.Create(2f);
        var tx = x - fx;
        var tz = z - fz;
        tx = tx * tx * (three - two * tx);
        tz = tz * tz * (three - two * tz);
        var c00 = Hash01V(ix, iz, seed);
        var c10 = Hash01V(ix + one, iz, seed);
        var c01 = Hash01V(ix, iz + one, seed);
        var c11 = Hash01V(ix + one, iz + one, seed);
        var a = c00 + (c10 - c00) * tx;
        var b = c01 + (c11 - c01) * tx;
        return a + (b - a) * tz;
    }
}
