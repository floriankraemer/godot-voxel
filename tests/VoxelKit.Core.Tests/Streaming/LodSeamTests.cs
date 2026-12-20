using System.Numerics;

namespace VoxelKit.Core.Tests;

/// <summary>LOD seams: border walls on chunk faces that touch another level (<see cref="IChunkSource.OpenFaces"/>, <see cref="ClipmapLayout.SeamMask"/>).</summary>
public class LodSeamTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    private static MeshData Mesh(SparseVolume v, Int3 chunk)
    {
        using var s = new MeshScheduler(v, Pal, 0.08f, 1);
        s.Request(chunk, 0);
        MeshData? got = null;
        TestData.WaitUntil(() => s.TryTakeResult(out _, out got), "result", 15000);
        return got!;
    }

    private static SparseVolume SolidBlock(MissingNeighbor missing)
    {
        var v = new SparseVolume(missing);
        v.InstallUniform(new Int3(0, 0, 0), 2);
        return v;
    }

    [Fact]
    public void NoMask_IsUnchanged()
    {
        // a solid chunk walled in by its own "missing = solid" neighbours makes no mesh at all
        var v = SolidBlock(MissingNeighbor.Solid);
        Assert.Equal(0u, v.OpenFaces(new Int3(0, 0, 0)));
        Assert.Equal(0, Mesh(v, new Int3(0, 0, 0)).VertexCount);
    }

    [Theory]
    [InlineData(0u, 0)]
    [InlineData(1u, 1)]
    [InlineData(2u | 16u, 2)]
    [InlineData(63u, 6)]
    public void OpenFaces_GiveOneWallQuadPerFace(uint mask, int faces)
    {
        var v = SolidBlock(MissingNeighbor.Solid);
        Assert.True(v.SetOpenFaces(new Int3(0, 0, 0), mask) || mask == 0);
        var m = Mesh(v, new Int3(0, 0, 0));
        Assert.Equal(4 * faces, m.VertexCount);
        Assert.Equal(6 * faces, m.IndexCount);
    }

    [Fact]
    public void OpenFace_WallFacesTheOpenSide()
    {
        var v = SolidBlock(MissingNeighbor.Solid);
        v.SetOpenFaces(new Int3(0, 0, 0), 1u << 1);      // -X
        var m = Mesh(v, new Int3(0, 0, 0));
        Assert.Equal(4, m.VertexCount);
        for (int i = 0; i < m.VertexCount; i++)
        {
            Assert.Equal(0f, m.Positions[i].X, 4);          // on the chunk's -X plane
            Assert.True(m.Normals[i].X < -0.99f);
        }
    }

    [Fact]
    public void OpenFace_OverridesAResidentNeighbour()
    {
        var v = new SparseVolume(MissingNeighbor.Air);
        v.InstallUniform(new Int3(0, 0, 0), 2);
        v.InstallUniform(new Int3(1, 0, 0), 2);
        Assert.Equal(20, Mesh(v, new Int3(0, 0, 0)).VertexCount);      // five faces: the +X neighbour is solid
        v.SetOpenFaces(new Int3(0, 0, 0), 1u);           // +X, although a solid chunk is there
        var m = Mesh(v, new Int3(0, 0, 0));
        Assert.Equal(24, m.VertexCount);
        Assert.Contains(Enumerable.Range(0, m.VertexCount), i => m.Normals[i].X > 0.99f);
    }

    [Fact]
    public void SetOpenFaces_BumpsVersionAndMarksDirty_OnlyOnChange()
    {
        var v = SolidBlock(MissingNeighbor.Solid);
        var c = new Int3(0, 0, 0);
        while (v.TryDequeueDirty(out _)) { }
        uint v0 = v.ChunkVersion(c);
        Assert.True(v.SetOpenFaces(c, 5u));
        Assert.True(v.ChunkVersion(c) > v0);
        Assert.Equal(0u, v.ChunkVersion(c) & 1);
        Assert.True(v.TryDequeueDirty(out var d));
        Assert.Equal(c, d);
        uint v1 = v.ChunkVersion(c);
        Assert.False(v.SetOpenFaces(c, 5u));
        Assert.Equal(v1, v.ChunkVersion(c));
        Assert.False(v.TryDequeueDirty(out _));
        Assert.True(v.SetOpenFaces(c, 0u, markDirty: false));
        Assert.False(v.TryDequeueDirty(out _));
        Assert.False(v.SetOpenFaces(new Int3(9, 9, 9), 1u));       // not resident
    }

    [Fact]
    public void SeamMask_HasQuietInterior_CornerBits_AndOutermostLevelNoOutwardBits()
    {
        var l = new ClipmapLayout();
        l.Recentre(Vector3.Zero);
        // a shell chunk of level 3 that touches neither the footprint edge nor the hole
        l.Footprint(3, out var a, out var b);
        int zeroMasks = 0;
        for (int z = a.Z; z < b.Z; z++) for (int y = a.Y; y < b.Y; y++) for (int x = a.X; x < b.X; x++)
            if (l.IsDesired(3, new Int3(x, y, z)) && l.SeamMask(3, new Int3(x, y, z)) == 0) zeroMasks++;
        Assert.True(zeroMasks > 100);
        Assert.Equal(1u << 1 | 1u << 5, l.SeamMask(3, new Int3(a.X, (a.Y + b.Y) / 2, a.Z)) & (1u << 1 | 1u << 5));   // corner of the footprint: -X and -Z face level 4
        int top = l.Levels - 1;
        l.Footprint(top, out var ta, out _);
        Assert.Equal(0u, l.SeamMask(top, ta));                    // outer edge of the outermost level: nothing beyond
    }

    [Fact]
    public void SeamMask_MarksEveryFaceBetweenDifferentLevels_OnBothSides()
    {
        var l = new ClipmapLayout();
        var r = new System.Random(11);
        int pairs = 0;
        for (int t = 0; t < 12; t++)
        {
            l.Recentre(new Vector3((float)(r.NextDouble() - 0.5) * 20000f, (float)(r.NextDouble() - 0.5) * 4000f, (float)(r.NextDouble() - 0.5) * 20000f));
            for (int n = 0; n < l.Levels; n++)
            {
                l.Footprint(n, out var a, out var b);
                for (int z = a.Z; z < b.Z; z++) for (int y = a.Y; y < b.Y; y++) for (int x = a.X; x < b.X; x++)
                {
                    var c = new Int3(x, y, z);
                    if (!l.IsDesired(n, c)) continue;
                    uint m = l.SeamMask(n, c);
                    for (int f = 0; f < 6; f++)
                    {
                        int s = (f & 1) == 0 ? 1 : -1;
                        var nb = (f >> 1) switch { 0 => new Int3(x + s, y, z), 1 => new Int3(x, y + s, z), _ => new Int3(x, y, z + s) };
                        // which level shows the neighbour (the lod-0 voxel just across the face centre)?
                        long size = 32L << n;
                        long vx = (long)x * size + size / 2, vy = (long)y * size + size / 2, vz = (long)z * size + size / 2;
                        long off = size / 2 + 1;
                        if (f >> 1 == 0) vx += s * off; else if (f >> 1 == 1) vy += s * off; else vz += s * off;
                        int other = l.LevelAt(vx, vy, vz);
                        bool different = other >= 0 && other != n;
                        if (different) { pairs++; Assert.True((m & 1u << f) != 0, $"level {n} chunk {c} face {f} touches level {other}"); }
                        else if (other == n) Assert.True((m & 1u << f) == 0, $"level {n} chunk {c} face {f} has a same-level neighbour");
                        _ = nb;
                    }
                }
            }
        }
        Assert.True(pairs > 1000);
    }
}
