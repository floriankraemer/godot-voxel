using System.Numerics;

namespace VoxelKit.Core.Tests;

/// <summary>Shared fixtures and helpers. Not a test class.</summary>
internal static class TestData
{
    public const byte Soft = 1;    // hardness 10
    public const byte Brick = 2;   // hardness 20
    public const byte Hard = 3;    // hardness 200
    public const byte Rock = 4;    // bedrock, hardness 255
    public const byte Metal = 5;   // hardness 50
    public const byte Zero = 6;    // hardness 0

    public static VoxelPalette Palette()
    {
        var p = new VoxelPalette();
        p.Add(new VoxelMaterial(VoxelMaterial.Pack(200, 180, 160), 0.9f, 0f, 0f, MatClass.Stone, 10));
        p.Add(new VoxelMaterial(VoxelMaterial.Pack(170, 70, 50), 0.8f, 0f, 0f, MatClass.Concrete, 20));
        p.Add(new VoxelMaterial(VoxelMaterial.Pack(90, 90, 100), 0.5f, 0f, 0f, MatClass.Stone, 200));
        p.Add(new VoxelMaterial(VoxelMaterial.Pack(30, 30, 30), 1f, 0f, 0f, MatClass.Bedrock, 255));
        p.Add(new VoxelMaterial(VoxelMaterial.Pack(120, 130, 140), 0.3f, 1f, 0f, MatClass.Metal, 50));
        p.Add(new VoxelMaterial(VoxelMaterial.Pack(10, 200, 10), 0.3f, 0f, 2f, MatClass.Plant, 0));
        return p;
    }

    public static void Fill(VoxelGrid g, byte id)
    {
        g.Data.Fill(id);
        g.RecountSolid();
    }

    public static VoxelGrid Solid(int sx, int sy, int sz, byte id = Soft)
    {
        var g = new VoxelGrid(sx, sy, sz);
        Fill(g, id);
        return g;
    }

    public static VoxelGrid Random(int sx, int sy, int sz, int seed, double density, int materials = 3)
    {
        var rng = new System.Random(seed);
        var g = new VoxelGrid(sx, sy, sz);
        for (int z = 0; z < sz; z++)
            for (int y = 0; y < sy; y++)
                for (int x = 0; x < sx; x++)
                    if (rng.NextDouble() < density) g.Set(x, y, z, (byte)(1 + rng.Next(materials)));
        return g;
    }

    public static byte[] Snapshot(VoxelGrid g) => g.Data.ToArray();

    public static int CountSolid(IVoxelAccess a)
    {
        int n = 0;
        var s = a.Size;
        for (int z = 0; z < s.Z; z++)
            for (int y = 0; y < s.Y; y++)
                for (int x = 0; x < s.X; x++)
                    if (a.Get(x, y, z) != 0) n++;
        return n;
    }

    public static int CountId(IVoxelAccess a, byte id)
    {
        int n = 0;
        var s = a.Size;
        for (int z = 0; z < s.Z; z++)
            for (int y = 0; y < s.Y; y++)
                for (int x = 0; x < s.X; x++)
                    if (a.Get(x, y, z) == id) n++;
        return n;
    }

    public static byte[] Dump(IVoxelAccess a)
    {
        var s = a.Size;
        var r = new byte[s.X * s.Y * s.Z];
        int i = 0;
        for (int z = 0; z < s.Z; z++)
            for (int y = 0; y < s.Y; y++)
                for (int x = 0; x < s.X; x++)
                    r[i++] = a.Get(x, y, z);
        return r;
    }

    public static byte[] ChunkBytes(VoxelVolume v, Int3 chunk)
    {
        var b = new byte[VoxelVolume.ChunkVolume];
        v.ReadChunk(chunk, b);
        return b;
    }

    public static void DrainDirty(VoxelVolume v)
    {
        while (v.TryDequeueDirty(out _)) { }
    }

    public static HashSet<Int3> DirtySet(VoxelVolume v)
    {
        var set = new HashSet<Int3>();
        while (v.TryDequeueDirty(out var c)) Assert.True(set.Add(c), "chunk dequeued twice");
        return set;
    }

    /// <summary>Polls until the condition holds; fails the test after the timeout instead of hanging.</summary>
    public static void WaitUntil(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) Assert.Fail("Timed out waiting for: " + what);
            Thread.Sleep(1);
        }
    }
}

/// <summary>Mesh inspection helpers.</summary>
internal static class MeshCheck
{
    public static MeshData Build(IVoxelAccess src, VoxelPalette pal, float voxelSize = 1f, bool collision = true, Int3? min = null, Int3? size = null)
    {
        var m = new MeshData();
        GreedyMesher.Build(src, min ?? Int3.Zero, size ?? src.Size, pal, voxelSize, m, collision);
        return m;
    }

    public static int Triangles(MeshData m) => m.IndexCount / 3;
    public static int CollisionTriangles(MeshData m) => m.CollisionVertexCount / 3;

    public static void AssertConsistent(MeshData m)
    {
        Assert.Equal(0, m.IndexCount % 3);
        Assert.Equal(0, m.VertexCount % 4);
        Assert.Equal(m.VertexCount / 4 * 6, m.IndexCount);
        Assert.Equal(0, m.CollisionVertexCount % 3);
        Assert.True(m.Positions.Length >= m.VertexCount);
        Assert.True(m.Normals.Length >= m.VertexCount);
        Assert.True(m.Colors.Length >= m.VertexCount);
        Assert.True(m.Params.Length >= m.VertexCount);
        Assert.True(m.Metallic.Length >= m.VertexCount);
        Assert.True(m.Indices.Length >= m.IndexCount);
        Assert.True(m.CollisionTris.Length >= m.CollisionVertexCount);
        for (int i = 0; i < m.IndexCount; i++)
            Assert.InRange(m.Indices[i], 0, m.VertexCount - 1);
        for (int i = 0; i < m.VertexCount; i++)
            Assert.InRange(m.Normals[i].Length(), 0.999f, 1.001f);
    }

    public static float SurfaceArea(MeshData m)
    {
        double a = 0;
        for (int i = 0; i < m.IndexCount; i += 3)
        {
            var p0 = m.Positions[m.Indices[i]];
            var p1 = m.Positions[m.Indices[i + 1]];
            var p2 = m.Positions[m.Indices[i + 2]];
            a += Vector3.Cross(p1 - p0, p2 - p0).Length() * 0.5;
        }
        return (float)a;
    }

    public static float CollisionArea(MeshData m)
    {
        double a = 0;
        for (int i = 0; i < m.CollisionVertexCount; i += 3)
        {
            var p0 = m.CollisionTris[i];
            a += Vector3.Cross(m.CollisionTris[i + 1] - p0, m.CollisionTris[i + 2] - p0).Length() * 0.5;
        }
        return (float)a;
    }

    /// <summary>Number of faces between a solid voxel and an empty one (outside the source counts as empty).</summary>
    public static int ExposedFaces(IVoxelAccess a)
    {
        var s = a.Size;
        int n = 0;
        for (int z = 0; z < s.Z; z++)
            for (int y = 0; y < s.Y; y++)
                for (int x = 0; x < s.X; x++)
                {
                    if (a.Get(x, y, z) == 0) continue;
                    if (a.Get(x + 1, y, z) == 0) n++;
                    if (a.Get(x - 1, y, z) == 0) n++;
                    if (a.Get(x, y + 1, z) == 0) n++;
                    if (a.Get(x, y - 1, z) == 0) n++;
                    if (a.Get(x, y, z + 1) == 0) n++;
                    if (a.Get(x, y, z - 1) == 0) n++;
                }
        return n;
    }

    public static int QuadsWithNormal(MeshData m, Vector3 normal)
    {
        int n = 0;
        for (int i = 0; i < m.VertexCount; i++)
            if (m.Normals[i] == normal) n++;
        return n / 4;
    }

    public static bool SameMesh(MeshData a, MeshData b)
    {
        return a.VertexCount == b.VertexCount && a.IndexCount == b.IndexCount && a.CollisionVertexCount == b.CollisionVertexCount
            && a.Positions.AsSpan(0, a.VertexCount).SequenceEqual(b.Positions.AsSpan(0, b.VertexCount))
            && a.Normals.AsSpan(0, a.VertexCount).SequenceEqual(b.Normals.AsSpan(0, b.VertexCount))
            && a.Colors.AsSpan(0, a.VertexCount).SequenceEqual(b.Colors.AsSpan(0, b.VertexCount))
            && a.Indices.AsSpan(0, a.IndexCount).SequenceEqual(b.Indices.AsSpan(0, b.IndexCount))
            && a.CollisionTris.AsSpan(0, a.CollisionVertexCount).SequenceEqual(b.CollisionTris.AsSpan(0, b.CollisionVertexCount));
    }
}
