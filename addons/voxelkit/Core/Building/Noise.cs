namespace VoxelKit;

/// <summary>
/// Deterministic hash and value noise. Pure functions: the same inputs always give the same output, on any thread.
/// </summary>
public static class Noise
{
    /// <summary>Well-mixed 32-bit hash of an integer lattice point and a seed.</summary>
    public static uint Hash(int x, int y, int z, int seed)
    {
        uint h = (uint)seed * 0x9E3779B1u + 0x7F4A7C15u;
        h ^= (uint)x * 0x85EBCA6Bu;
        h = ((h << 13) | (h >> 19)) * 0xC2B2AE35u;
        h ^= (uint)y * 0x27D4EB2Fu;
        h = ((h << 15) | (h >> 17)) * 0x165667B1u;
        h ^= (uint)z * 0xD3A2646Cu;
        h = ((h << 11) | (h >> 21)) * 0x85EBCA77u;
        h ^= h >> 16;
        h *= 0x85EBCA6Bu;
        h ^= h >> 13;
        h *= 0xC2B2AE35u;
        h ^= h >> 16;
        return h;
    }

    /// <summary><see cref="Hash"/> mapped to [0, 1).</summary>
    public static float Hash01(int x, int y, int z, int seed) => (Hash(x, y, z, seed) >> 8) * (1f / 16777216f);

    /// <summary>Smooth 3D value noise in [0, 1], with lattice spacing 1 (divide the inputs by a wavelength).</summary>
    public static float Value(float x, float y, float z, int seed)
    {
        float fx = MathF.Floor(x), fy = MathF.Floor(y), fz = MathF.Floor(z);
        int ix = (int)fx, iy = (int)fy, iz = (int)fz;
        float tx = x - fx, ty = y - fy, tz = z - fz;
        tx = tx * tx * (3f - 2f * tx);
        ty = ty * ty * (3f - 2f * ty);
        tz = tz * tz * (3f - 2f * tz);
        float c000 = Hash01(ix, iy, iz, seed), c100 = Hash01(ix + 1, iy, iz, seed);
        float c010 = Hash01(ix, iy + 1, iz, seed), c110 = Hash01(ix + 1, iy + 1, iz, seed);
        float c001 = Hash01(ix, iy, iz + 1, seed), c101 = Hash01(ix + 1, iy, iz + 1, seed);
        float c011 = Hash01(ix, iy + 1, iz + 1, seed), c111 = Hash01(ix + 1, iy + 1, iz + 1, seed);
        float a = c000 + (c100 - c000) * tx, b = c010 + (c110 - c010) * tx;
        float c = c001 + (c101 - c001) * tx, d = c011 + (c111 - c011) * tx;
        float e = a + (b - a) * ty, f = c + (d - c) * ty;
        return e + (f - e) * tz;
    }

    /// <summary>Fractal sum of <see cref="Value"/> over <paramref name="octaves"/> octaves (lacunarity 2, gain 0.5),
    /// normalised to [0, 1].</summary>
    public static float Fbm(float x, float y, float z, int octaves, int seed)
    {
        if (octaves < 1) octaves = 1;
        float sum = 0, amp = 1, total = 0, freq = 1;
        for (int i = 0; i < octaves; i++)
        {
            sum += amp * Value(x * freq, y * freq, z * freq, seed + i * 1013);
            total += amp;
            amp *= 0.5f;
            freq *= 2f;
        }
        return sum / total;
    }
}
