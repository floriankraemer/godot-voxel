using System.Numerics;

namespace VoxelKit.Bench;

/// <summary>
/// The procedural scene the bench measures: a noise terrain on a bedrock floor with buildings, towers, arches,
/// pipes and boulders on it, so the mesher sees flat walls, curved surfaces and many material changes. Deterministic:
/// the same seed always builds the same voxels.
/// </summary>
internal static class BenchScene
{
    public const float VoxelSize = 0.08f;
    public const int BedrockLayers = 2;
    /// <summary>Edit power the carve rows use to pick sample points: a point must be carvable at this power.</summary>
    public const byte CarvePower = 160;

    public const byte Bedrock = 1, Dirt = 2, Grass = 3, Rock = 4, ConcreteA = 5, ConcreteB = 6, Brick = 7, Metal = 8, Glass = 9;

    /// <summary>Size in chunks: 12 × 4 × 12 chunks = 384 × 128 × 384 voxels (30.7 × 10.2 × 30.7 m at 8 cm).</summary>
    public static readonly Int3 SizeInChunks = new(12, 4, 12);

    private const int Seed = 1977;
    /// <summary>Bump when <see cref="Build"/> changes, so cached volumes are rejected.</summary>
    private const int Version = 1;

    public static VoxelPalette CreatePalette()
    {
        var p = new VoxelPalette();
        p.Add(new VoxelMaterial(0x1E1E22FF, 1.0f, 0f, 0f, MatClass.Bedrock, Constants.Indestructible));
        p.Add(new VoxelMaterial(0x6B4F36FF, 0.95f, 0f, 0f, MatClass.Stone, 20));
        p.Add(new VoxelMaterial(0x4E7A35FF, 0.9f, 0f, 0f, MatClass.Plant, 10));
        p.Add(new VoxelMaterial(0x7D7A75FF, 0.85f, 0f, 0f, MatClass.Stone, 90));
        p.Add(new VoxelMaterial(0xA8A49CFF, 0.8f, 0f, 0f, MatClass.Concrete, 60));
        p.Add(new VoxelMaterial(0x8E8A82FF, 0.8f, 0f, 0f, MatClass.Concrete, 60));
        p.Add(new VoxelMaterial(0x9C4A32FF, 0.85f, 0f, 0f, MatClass.Concrete, 40));
        p.Add(new VoxelMaterial(0x6E7884FF, 0.35f, 1f, 0f, MatClass.Metal, 120));
        p.Add(new VoxelMaterial(0xA8D0E0FF, 0.1f, 0f, 0f, MatClass.Glass, 5));
        return p;
    }

    public static VoxelVolume CreateVolume() => new(SizeInChunks);

    /// <summary>Content key for <see cref="VolumeCache"/>: changes whenever the scene would build differently.</summary>
    public static ulong ContentHash() => ((ulong)Version << 32) | (uint)Seed;

    public static void Build(VoxelVolume v)
    {
        var size = v.Size;
        v.FillBox(Int3.Zero, new Int3(size.X, BedrockLayers, size.Z), Bedrock);

        // Terrain: rolling height field, dirt with a grass skin and rock outcrops.
        var height = new int[size.X * size.Z];
        for (int z = 0; z < size.Z; z++)
        for (int x = 0; x < size.X; x++)
        {
            float n = Noise.Fbm(x * 0.012f, 0f, z * 0.012f, 4, Seed);
            int h = BedrockLayers + 8 + (int)(n * 28f);
            height[z * size.X + x] = h;
            bool rock = Noise.Fbm(x * 0.05f, 3.7f, z * 0.05f, 2, Seed + 1) > 0.62f;
            for (int y = BedrockLayers; y < h; y++)
                v.Set(x, y, z, rock ? Rock : y == h - 1 ? Grass : Dirt);
        }

        var rng = new Random(Seed);
        int Ground(int x, int z) => height[Math.Clamp(z, 0, size.Z - 1) * size.X + Math.Clamp(x, 0, size.X - 1)];

        // Buildings: hollow concrete or brick shells with window bands and a metal roof rim.
        for (int i = 0; i < 14; i++)
        {
            int w = rng.Next(24, 56), d = rng.Next(24, 56), h = rng.Next(28, 70);
            int x0 = rng.Next(8, size.X - w - 8), z0 = rng.Next(8, size.Z - d - 8);
            int y0 = Ground(x0 + w / 2, z0 + d / 2) - 2;
            if (y0 + h >= size.Y - 2) h = size.Y - 3 - y0;
            if (h < 12) continue;
            byte wall = (i % 3) switch { 0 => ConcreteA, 1 => ConcreteB, _ => Brick };
            Stamps.HollowBox(v, new Int3(x0, y0, z0), new Int3(x0 + w, y0 + h, z0 + d), 3, wall);
            for (int wy = y0 + 8; wy + 6 < y0 + h - 3; wy += 12)
            {
                Stamps.Box(v, new Int3(x0 + 4, wy, z0), new Int3(x0 + w - 4, wy + 5, z0 + 1), Glass);
                Stamps.Box(v, new Int3(x0 + 4, wy, z0 + d - 1), new Int3(x0 + w - 4, wy + 5, z0 + d), Glass);
            }
            Stamps.Box(v, new Int3(x0 - 1, y0 + h - 2, z0 - 1), new Int3(x0 + w + 1, y0 + h, z0 + d + 1), Metal);
            Stamps.Arch(v, new Int3(x0 + w / 2 - 6, y0, z0), new Int3(x0 + w / 2 + 6, y0 + 18, z0 + 3), Axis.Z, 2, wall);
        }

        // Towers and pipes between them.
        var tops = new List<Vector3>();
        for (int i = 0; i < 10; i++)
        {
            int x = rng.Next(20, size.X - 20), z = rng.Next(20, size.Z - 20);
            int y = Ground(x, z) - 2;
            int len = Math.Min(rng.Next(40, 100), size.Y - 4 - y);
            float r = rng.Next(5, 11);
            Stamps.Cylinder(v, new Vector3(x + 0.5f, y, z + 0.5f), r, len, Axis.Y, i % 2 == 0 ? Metal : ConcreteB);
            tops.Add(new Vector3(x + 0.5f, y + len - 6, z + 0.5f));
        }
        for (int i = 0; i + 1 < tops.Count; i += 2)
            Stamps.Pipe(v, tops[i], tops[i + 1], 3.5f, 2f, Metal);

        // Boulders.
        for (int i = 0; i < 40; i++)
        {
            int x = rng.Next(0, size.X), z = rng.Next(0, size.Z);
            var c = new Vector3(x, Ground(x, z), z);
            var radii = new Vector3(rng.Next(4, 12), rng.Next(3, 8), rng.Next(4, 12));
            Stamps.Ellipsoid(v, c, radii, Rock);
        }
    }
}
