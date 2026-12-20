using Godot;
using VoxelKit;

namespace VoxelKitDemo;

/// <summary>Shared by the terrain demo and the stream harness: a hilly <see cref="HeightmapGenerator"/> world, its palette, and a ground height probe.</summary>
public static class TerrainWorld
{
    public const float VoxelSize = Constants.WorldVoxelSize; // 8 cm

    /// <summary>Hills about 130 m high with a 1.3 km wavelength and detail down to a few metres.</summary>
    public static HeightmapGenerator CreateGenerator() => new()
    {
        BaseHeight = 1500f,       // voxels: 120 m
        Amplitude = 1200f,        // +-96 m
        Frequency = 1f / 16000f,  // wavelength 1280 m
        Octaves = 7,
    };

    public static VoxelPalette CreatePalette()
    {
        var p = new VoxelPalette(); // ids match HeightmapGenerator: 1 bedrock, 2 stone, 3 dirt, 4 grass
        p.Add(new VoxelMaterial(0x26262BFF, 1.0f, 0f, 0f, MatClass.Bedrock, Constants.Indestructible));
        p.Add(new VoxelMaterial(0x7D7A75FF, 0.85f, 0f, 0f, MatClass.Stone, 90));
        p.Add(new VoxelMaterial(0x6B4F36FF, 0.95f, 0f, 0f, MatClass.Stone, 20));
        p.Add(new VoxelMaterial(0x4E8A35FF, 0.9f, 0f, 0f, MatClass.Plant, 10));
        return p;
    }

    /// <summary>World y (metres) of the top of the terrain at (x, z) metres, found by bisection on the generator's own function.</summary>
    public static float GroundY(HeightmapGenerator g, float xMetres, float zMetres)
    {
        int wx = (int)MathF.Floor(xMetres / VoxelSize), wz = (int)MathF.Floor(zMetres / VoxelSize);
        int lo = 0, hi = 8192;   // solid at lo, air at hi
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (g.IdAt(wx, mid, wz) != 0) lo = mid; else hi = mid;
        }
        return hi * VoxelSize;
    }
}
