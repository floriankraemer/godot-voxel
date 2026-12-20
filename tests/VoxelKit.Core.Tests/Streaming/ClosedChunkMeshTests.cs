namespace VoxelKit.Core.Tests;

/// <summary>Closed chunk meshes (<see cref="ResidencyOptions.ClosedChunks"/>): walls on all six faces, AO and occupancy as for the open mesh
/// (<see cref="IChunkSource.OpenFacesAoSplit"/>).</summary>
public class ClosedChunkMeshTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    private sealed class Src(SparseVolume v, uint open) : IChunkSource
    {
        public bool ChunkInBounds(Int3 c) => v.ChunkInBounds(c);
        public byte[]? ChunkRaw(Int3 c, out byte u, out int s) => v.ChunkRaw(c, out u, out s);
        public uint ChunkVersion(Int3 c) => v.ChunkVersion(c);
        public uint OpenFaces(Int3 c) => c == new Int3(0, 0, 0) ? open : 0;
    }

    /// <summary>A bumpy surface through chunk (0,0,0) with solid ground below and air above, neighbours on all sides.</summary>
    private static SparseVolume Terrain()
    {
        var v = new SparseVolume(MissingNeighbor.Solid);
        var rng = new System.Random(4);
        var data = new byte[VoxelVolume.ChunkVolume];
        for (int cz = -1; cz <= 1; cz++)
        for (int cx = -1; cx <= 1; cx++)
        {
            for (int z = 0; z < 32; z++)
            for (int x = 0; x < 32; x++)
            {
                int wx = cx * 32 + x, wz = cz * 32 + z;
                int h = 14 + (int)(6 * Math.Sin(wx * 0.31) * Math.Cos(wz * 0.27)) + ((wx * 7 + wz * 13) % 3);
                for (int y = 0; y < 32; y++) data[x | y << 5 | z << 10] = (byte)(y < h ? 1 + (wx + wz) % 3 : 0);
            }
            v.InstallChunk(new Int3(cx, 0, cz), data);
        }
        v.InstallUniform(new Int3(0, 1, 0), 0);
        v.InstallUniform(new Int3(0, -1, 0), 2);
        v.InstallUniform(new Int3(1, 0, 1), 2);
        _ = rng;
        return v;
    }

    private static MeshData Mesh(IChunkSource src, bool shaderAo)
    {
        using var s = new MeshScheduler(src, Pal, 0.08f, 1, shaderAo);
        s.Request(new Int3(0, 0, 0), 0);
        MeshData? got = null;
        TestData.WaitUntil(() => s.TryTakeResult(out _, out got), "result", 15000);
        var copy = new MeshData();
        copy.EnsureVertexCapacity(got!.VertexCount); copy.EnsureIndexCapacity(got.IndexCount);
        got.Positions.AsSpan(0, got.VertexCount).CopyTo(copy.Positions);
        got.Colors.AsSpan(0, got.VertexCount).CopyTo(copy.Colors);
        got.Normals.AsSpan(0, got.VertexCount).CopyTo(copy.Normals);
        copy.VertexCount = got.VertexCount; copy.IndexCount = got.IndexCount;
        if (got.HasOccupancy) { copy.Occupancy = (byte[])got.Occupancy!.Clone(); copy.HasOccupancy = true; }
        return copy;
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(2u | 16u)]
    public void SplitAoBorder_KeepsTheOccupancyOfTheOpenMesh_AndOnlyAddsWalls(uint seam)
    {
        var v = Terrain();
        var open = Mesh(new Src(v, seam), shaderAo: true);
        var closed = Mesh(new Src(v, 63 | IChunkSource.OpenFacesAoSplit | (seam << 8)), shaderAo: true);
        Assert.True(open.HasOccupancy && closed.HasOccupancy);
        Assert.Equal(open.Occupancy!.AsSpan(0, MeshData.OccupancyBytes).ToArray(), closed.Occupancy!.AsSpan(0, MeshData.OccupancyBytes).ToArray());
        Assert.True(closed.VertexCount > open.VertexCount, "walls toward solid neighbours were added");
        Assert.Equal(InteriorQuads(open), InteriorQuads(closed));
    }

    /// <summary>The quads that touch no chunk border plane, as sorted strings of corner, normal and colour (walls only merge with faces in the border planes).</summary>
    private static List<string> InteriorQuads(MeshData m)
    {
        const float edge = 32 * 0.08f, eps = 1e-3f;
        var list = new List<string>();
        for (int q = 0; q + 3 < m.VertexCount; q += 4)
        {
            bool border = false;
            for (int k = 0; k < 4 && !border; k++)
            {
                var p = m.Positions[q + k];
                border = Math.Abs(p.X) < eps || Math.Abs(p.Y) < eps || Math.Abs(p.Z) < eps || Math.Abs(p.X - edge) < eps || Math.Abs(p.Y - edge) < eps || Math.Abs(p.Z - edge) < eps;
            }
            if (border) continue;
            list.Add(string.Join("|", Enumerable.Range(q, 4).Select(i => $"{m.Positions[i].X:0.0000},{m.Positions[i].Y:0.0000},{m.Positions[i].Z:0.0000},{m.Normals[i].X:0},{m.Normals[i].Y:0},{m.Normals[i].Z:0},{m.Colors[i]}")));
        }
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    [Fact]
    public void WithoutTheSplit_AClosedMeshReadsAnEmptyBorder()
    {
        var v = Terrain();
        var open = Mesh(new Src(v, 0), shaderAo: true);
        var noSplit = Mesh(new Src(v, 63), shaderAo: true);
        Assert.NotEqual(open.Occupancy!.AsSpan(0, MeshData.OccupancyBytes).ToArray(), noSplit.Occupancy!.AsSpan(0, MeshData.OccupancyBytes).ToArray());
    }

    [Fact]
    public void BakedAo_OfTheBoundaryFacesIsTheSame_WithTheSplit()
    {
        var v = Terrain();
        var open = Mesh(new Src(v, 0), shaderAo: false);
        var closed = Mesh(new Src(v, 63 | IChunkSource.OpenFacesAoSplit), shaderAo: false);
        Assert.Equal(InteriorQuads(open), InteriorQuads(closed));
        Assert.NotEmpty(InteriorQuads(open));
    }
}
