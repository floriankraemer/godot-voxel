namespace VoxelKit.Core.Tests;

public class MeshDataTests
{
    [Fact]
    public void NewInstance_IsEmpty()
    {
        var m = new MeshData();
        Assert.True(m.IsEmpty);
        Assert.Equal(0, m.VertexCount);
        Assert.Equal(0, m.CollisionVertexCount);
    }

    [Fact]
    public void EnsureCapacity_GrowsAllPerVertexArraysAndKeepsContents()
    {
        var m = new MeshData();
        m.EnsureVertexCapacity(10);
        m.Positions[0] = new System.Numerics.Vector3(1, 2, 3);
        m.Colors[0] = 77;
        m.EnsureVertexCapacity(1000);
        Assert.True(m.Positions.Length >= 1000);
        Assert.True(m.Normals.Length >= 1000);
        Assert.True(m.Colors.Length >= 1000);
        Assert.True(m.Params.Length >= 1000);
        Assert.True(m.Metallic.Length >= 1000);
        Assert.Equal(new System.Numerics.Vector3(1, 2, 3), m.Positions[0]);
        Assert.Equal(77u, m.Colors[0]);
        int len = m.Positions.Length;
        m.EnsureVertexCapacity(5);          // never shrinks
        Assert.Equal(len, m.Positions.Length);

        m.EnsureIndexCapacity(500);
        Assert.True(m.Indices.Length >= 500);
        m.EnsureCollisionCapacity(700);
        Assert.True(m.CollisionTris.Length >= 700);
    }

    [Fact]
    public void Clear_ZeroesCountsButKeepsArrays()
    {
        var m = new MeshData();
        m.EnsureVertexCapacity(100);
        m.VertexCount = 8;
        m.IndexCount = 12;
        m.CollisionVertexCount = 6;
        int len = m.Positions.Length;
        Assert.False(m.IsEmpty);
        m.Clear();
        Assert.True(m.IsEmpty);
        Assert.Equal(0, m.VertexCount);
        Assert.Equal(0, m.CollisionVertexCount);
        Assert.Equal(len, m.Positions.Length);
    }
}
