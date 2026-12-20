using System.Numerics;

namespace VoxelKit.Core.Tests;

/// <summary>Opt-in collision split: same surface as the undivided collision, no quad across a cell boundary, grouped by cell.</summary>
public class CollisionSplitTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();
    private const float Vs = 1f; // voxel units, so coordinates are whole numbers

    private static MeshData Mesh(int seed, int split)
    {
        var d = new MeshData();
        GreedyMesher.Build(TestData.Random(32, 32, 32, seed, 0.35, 5), Int3.Zero, new Int3(32, 32, 32), Pal, Vs, d, true, true, split);
        return d;
    }

    /// <summary>Unit faces covered by the triangles: key = (axis-plane position, cell, winding sign), counted.</summary>
    private static Dictionary<(int, int, int, int, int), int> Rasterize(MeshData d)
    {
        var set = new Dictionary<(int, int, int, int, int), int>();
        for (int t = 0; t < d.CollisionVertexCount; t += 3)
        {
            Vector3 a = d.CollisionTris[t], b = d.CollisionTris[t + 1], c = d.CollisionTris[t + 2];
            Vector3 n = Vector3.Cross(b - a, c - a);
            int axis = MathF.Abs(n.X) > 0 ? 0 : MathF.Abs(n.Y) > 0 ? 1 : 2;
            int sign = n[axis] > 0 ? 1 : -1;
            // a right triangle of a rectangle: its bounding box is the rectangle; add half-weights per unit cell via centroid sampling
            var min = Vector3.Min(a, Vector3.Min(b, c)); var max = Vector3.Max(a, Vector3.Max(b, c));
            int plane = (int)MathF.Round(a[axis]);
            int u = (axis + 1) % 3, v = (axis + 2) % 3;
            for (int i = (int)min[u]; i < (int)max[u]; i++)
                for (int j = (int)min[v]; j < (int)max[v]; j++)
                {
                    var key = (axis, plane, i, j, sign);
                    set[key] = set.GetValueOrDefault(key) + 1; // each unit cell is touched by 1 or 2 triangles; compared as a multiset-of-touches
                }
        }
        return set;
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    public void Split_CoversSameSurface_AsUndivided(int seed, int split)
    {
        var whole = Mesh(seed, 1);
        var part = Mesh(seed, split);
        Assert.Equal(1, whole.CollisionSplit);
        // Same unit faces covered (as a set; a unit cell cut diagonally is touched by 1 or 2 triangles depending on the merge).
        Assert.Equal(Rasterize(whole).Keys.OrderBy(k => k).ToList(), Rasterize(part).Keys.OrderBy(k => k).ToList());
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(4, 4)]
    public void Split_NoQuadCrossesCell_AndGroupingIsContiguous(int seed, int split)
    {
        var part = Mesh(seed, split);
        var grouped = new MeshData { CollisionTris = new Vector3[part.CollisionVertexCount] };
        part.CopyCollisionGrouped(grouped, split);
        int cs = 32 / split, cells = split * split * split;
        Assert.Equal(cells, grouped.CollisionCellEnds.Length);
        Assert.Equal(part.CollisionVertexCount, grouped.CollisionCellEnds[^1]);
        int start = 0;
        for (int c = 0; c < cells; c++)
        {
            int end = grouped.CollisionCellEnds[c];
            Assert.True(end >= start && (end - start) % 6 == 0);
            int cx = c % split, cy = c / split % split, cz = c / (split * split);
            for (int i = start; i < end; i++)
            {
                var p = grouped.CollisionTris[i];
                // the quad lies inside the cell box (faces on the cell's high side sit on its boundary)
                Assert.InRange(p.X, cx * cs, (cx + 1) * cs);
                Assert.InRange(p.Y, cy * cs, (cy + 1) * cs);
                Assert.InRange(p.Z, cz * cs, (cz + 1) * cs);
            }
            start = end;
        }
    }

    [Fact]
    public void Split_Off_IsIdenticalToDefault()
    {
        var a = new MeshData();
        GreedyMesher.Build(TestData.Random(32, 32, 32, 9, 0.35, 5), Int3.Zero, new Int3(32, 32, 32), Pal, 0.08f, a, true);
        var b = new MeshData();
        GreedyMesher.Build(TestData.Random(32, 32, 32, 9, 0.35, 5), Int3.Zero, new Int3(32, 32, 32), Pal, 0.08f, b, true, true, 1);
        Assert.Equal(a.CollisionVertexCount, b.CollisionVertexCount);
        Assert.True(a.CollisionTris.AsSpan(0, a.CollisionVertexCount).SequenceEqual(b.CollisionTris.AsSpan(0, b.CollisionVertexCount)));
    }
}
