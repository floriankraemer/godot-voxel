using System.Numerics;

namespace VoxelKit.Core.Tests;

/// <summary>GreedyMesher.Build with BoxFaces: closing walls (cull context) with AO from the real neighbours.</summary>
public class ClosedBoxTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    private sealed class Wrap(VoxelGrid g) : IVoxelAccess
    {
        public Int3 Size => g.Size;
        public byte Get(int x, int y, int z) => g.Get(x, y, z);
        public void Set(int x, int y, int z, byte id) => g.Set(x, y, z, id);
    }

    private static VoxelGrid Noise(int n, int seed)
    {
        var g = new VoxelGrid(n, n, n);
        var r = new Random(seed);
        for (int z = 0; z < n; z++) for (int y = 0; y < n; y++) for (int x = 0; x < n; x++)
            if (r.Next(100) < 55) g.Set(x, y, z, (byte)(1 + r.Next(2)));
        return g;
    }

    private static MeshData Mesh(IVoxelAccess s, Int3 min, Int3 size, BoxFaces? f, bool collision = true, bool ao = true)
    {
        var m = new MeshData();
        if (f == null) GreedyMesher.Build(s, min, size, Pal, 1f, m, collision, ao);
        else GreedyMesher.Build(s, min, size, Pal, 1f, m, collision, f.Value, ao);
        return m;
    }

    private static void AssertSame(MeshData a, MeshData b)
    {
        Assert.Equal(a.VertexCount, b.VertexCount);
        Assert.Equal(a.IndexCount, b.IndexCount);
        Assert.Equal(a.CollisionVertexCount, b.CollisionVertexCount);
        Assert.True(a.Positions.AsSpan(0, a.VertexCount).SequenceEqual(b.Positions.AsSpan(0, b.VertexCount)));
        Assert.True(a.Normals.AsSpan(0, a.VertexCount).SequenceEqual(b.Normals.AsSpan(0, b.VertexCount)));
        Assert.True(a.Colors.AsSpan(0, a.VertexCount).SequenceEqual(b.Colors.AsSpan(0, b.VertexCount)));
        Assert.True(a.Indices.AsSpan(0, a.IndexCount).SequenceEqual(b.Indices.AsSpan(0, b.IndexCount)));
        Assert.True(a.CollisionTris.AsSpan(0, a.CollisionVertexCount).SequenceEqual(b.CollisionTris.AsSpan(0, b.CollisionVertexCount)));
    }

    [Fact]
    public void NoneIsByteIdenticalToPlainOverload()
    {
        var g = Noise(40, 1);
        foreach (var (min, size) in new[] { (Int3.Zero, g.Size), (new Int3(3, 5, 7), new Int3(20, 18, 9)), (new Int3(-4, -4, -4), new Int3(30, 30, 30)) })
            AssertSame(Mesh(g, min, size, null), Mesh(g, min, size, BoxFaces.None));
    }

    [Fact]
    public void ClosedBox_HasWallsOnAllSixSides()
    {
        var g = TestData.Solid(10, 10, 10);
        var min = new Int3(2, 2, 2); var size = new Int3(6, 6, 6);
        Assert.True(Mesh(g, min, size, null).IsEmpty);
        var m = Mesh(g, min, size, BoxFaces.All);
        MeshCheck.AssertConsistent(m);
        Assert.Equal(12, MeshCheck.Triangles(m));
        Assert.Equal(6 * 36f, MeshCheck.SurfaceArea(m), 3);
        Assert.Equal(12, MeshCheck.CollisionTriangles(m)); // collision follows the walls
        foreach (var n in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ })
            Assert.Equal(1, MeshCheck.QuadsWithNormal(m, n));
    }

    [Fact]
    public void PerFaceMask_OnlySelectedSidesGetWalls()
    {
        var g = TestData.Solid(10, 10, 10);
        var m = Mesh(g, new Int3(2, 2, 2), new Int3(6, 6, 6), BoxFaces.PosX | BoxFaces.NegZ);
        Assert.Equal(2, m.VertexCount / 4);
        Assert.Equal(1, MeshCheck.QuadsWithNormal(m, Vector3.UnitX));
        Assert.Equal(1, MeshCheck.QuadsWithNormal(m, -Vector3.UnitZ));
    }

    [Fact]
    public void WallFacesGetAoOfASeamlessMesh()
    {
        var g = Noise(48, 7);
        var min = new Int3(5, 6, 7); var size = new Int3(34, 20, 33); // spans several tiles
        var seamless = Mesh(g, Int3.Zero, g.Size, null);
        var closed = Mesh(g, min, size, BoxFaces.All);
        var plain = Mesh(g, min, size, null);
        Assert.True(closed.VertexCount > plain.VertexCount, "walls expected");

        var off = new Vector3(min.X, min.Y, min.Z);
        var big = Cells(seamless, Vector3.Zero);
        int shared = 0, boundary = 0;
        foreach (var (key, val) in Cells(closed, off))
        {
            if (!big.TryGetValue(key, out var v)) continue;
            shared++;
            Assert.Equal(v, val);
            var c = key.cell - off;
            if (c.X <= 0 || c.X >= size.X - 1 || c.Z <= 0 || c.Z >= size.Z - 1) boundary++;
        }
        Assert.True(shared > 100 && boundary > 20, $"shared {shared} boundary {boundary}");
    }

    /// <summary>Per unit face cell (normal, low corner): the four corner AO bytes. Merged quads have equal AO per cell.</summary>
    private static Dictionary<(Vector3 n, Vector3 cell), (uint, uint, uint, uint)> Cells(MeshData m, Vector3 off)
    {
        var d = new Dictionary<(Vector3, Vector3), (uint, uint, uint, uint)>();
        for (int q = 0; q < m.VertexCount; q += 4)
        {
            var lo = Vector3.Min(Vector3.Min(m.Positions[q], m.Positions[q + 1]), Vector3.Min(m.Positions[q + 2], m.Positions[q + 3])) + off;
            var hi = Vector3.Max(Vector3.Max(m.Positions[q], m.Positions[q + 1]), Vector3.Max(m.Positions[q + 2], m.Positions[q + 3])) + off;
            var val = (m.Colors[q] >> 24, m.Colors[q + 1] >> 24, m.Colors[q + 2] >> 24, m.Colors[q + 3] >> 24);
            for (float x = lo.X; x < Math.Max(hi.X, lo.X + 0.5f); x++)
            for (float y = lo.Y; y < Math.Max(hi.Y, lo.Y + 0.5f); y++)
            for (float z = lo.Z; z < Math.Max(hi.Z, lo.Z + 0.5f); z++)
                d[(m.Normals[q], new Vector3(x, y, z))] = val;
        }
        return d;
    }

    [Fact]
    public void GridAndGenericPathsAgree()
    {
        var g = Noise(70, 3);
        foreach (var f in new[] { BoxFaces.All, BoxFaces.NegY | BoxFaces.PosZ, BoxFaces.PosX })
        {
            var min = new Int3(1, 2, 3); var size = new Int3(65, 40, 50);
            AssertSame(Mesh(g, min, size, f), Mesh(new Wrap(g), min, size, f));
        }
    }

    [Fact]
    public void VolumeChunkPathAgreesWithGrid()
    {
        var g = Noise(64, 5);
        var vol = new VoxelVolume(new Int3(2, 2, 2));
        for (int z = 0; z < 64; z++) for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) vol.Set(x, y, z, g.Get(x, y, z));
        foreach (var f in new[] { BoxFaces.All, BoxFaces.NegX | BoxFaces.PosY })
            AssertSame(Mesh(g, new Int3(32, 0, 32), new Int3(32, 32, 32), f), Mesh(vol, new Int3(32, 0, 32), new Int3(32, 32, 32), f));
    }
}
