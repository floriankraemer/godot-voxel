using System.Numerics;

namespace VoxelKit;

/// <summary>
/// Output buffers of one mesh build. Pooled and reused: the arrays are usually longer than the data, so always use the
/// count fields, never <c>Length</c>.
///
/// Space: positions are in metres relative to the min corner of the meshed box, i.e. voxel (min + v) has its low corner
/// at <c>v * voxelSize</c>.
/// Winding: triangles are wound clockwise when seen from outside (Godot's front face).
/// Ownership: an instance taken from <see cref="MeshScheduler.TryTakeResult"/> belongs to the caller until it is given
/// back with <see cref="MeshScheduler.Return"/>. An instance you create yourself is yours.
/// </summary>
public sealed class MeshData
{
    /// <summary>Vertex positions, metres. Layout-compatible with Godot's float Vector3 (three floats).</summary>
    public Vector3[] Positions = [];
    /// <summary>Unit face normals, one per vertex.</summary>
    public Vector3[] Normals = [];
    /// <summary>Per-vertex colour: albedo and baked ambient occlusion. Packed so that the bytes in memory are
    /// R, G, B, AO (value = R | G &lt;&lt; 8 | B &lt;&lt; 16 | AO &lt;&lt; 24), which can be uploaded as an RGBA8 stream.
    /// AO 255 = fully open, lower = darker. Note this differs from <see cref="VoxelMaterial.Rgba"/> (0xRRGGBBAA).</summary>
    public uint[] Colors = [];
    /// <summary>Per-vertex material parameters: X = emission strength, Y = roughness.</summary>
    public Vector2[] Params = [];
    /// <summary>Per-vertex metallic, 0 to 1.</summary>
    public float[] Metallic = [];
    /// <summary>Triangle list into the vertex arrays.</summary>
    public int[] Indices = [];
    /// <summary>Collision triangles as a plain vertex list (three per triangle), merged without regard to material.
    /// Same space and winding as the render mesh. Filled only when the build asked for collision.</summary>
    public Vector3[] CollisionTris = [];

    /// <summary>Bytes of <see cref="Occupancy"/>: 34 x 34 rows of 5 bytes.</summary>
    public const int OccupancyBytes = OccupancyPad * OccupancyPad * OccupancyRowBytes;
    /// <summary>Padded edge of the occupancy box: a 32-voxel chunk plus a 1-voxel border on each side.</summary>
    public const int OccupancyPad = 34;
    /// <summary>Bytes per occupancy row (34 bits, padded to 40).</summary>
    public const int OccupancyRowBytes = 5;

    /// <summary>
    /// Shader-AO mode only (see <see cref="MeshScheduler"/>'s <c>shaderAo</c>): solidity of the chunk and its 1-voxel
    /// border, from the same snapshot as the mesh, so the shader can compute ambient occlusion per fragment. Padded
    /// coordinates p = local + 1 (0 to 33 per axis); the bit of (px, py, pz) is bit (px &amp; 7) of byte
    /// (pz * 34 + py) * 5 + (px &gt;&gt; 3). Null or stale when <see cref="HasOccupancy"/> is false.
    /// </summary>
    public byte[]? Occupancy;
    /// <summary>True when <see cref="Occupancy"/> belongs to this result.</summary>
    public bool HasOccupancy;

    /// <summary>Valid entries in the per-vertex arrays.</summary>
    public int VertexCount;
    /// <summary>Valid entries in <see cref="Indices"/> (a multiple of 3).</summary>
    public int IndexCount;
    /// <summary>Valid entries in <see cref="CollisionTris"/> (a multiple of 3).</summary>
    public int CollisionVertexCount;

    /// <summary>True when the build produced no visible faces (the chunk is empty or fully enclosed).</summary>
    public bool IsEmpty => IndexCount == 0;

    /// <summary>Voxel edge in metres the data was built with (set by the mesher); 0 when unknown.</summary>
    public float VoxelSize;

    /// <summary>Sets all counts to zero and keeps the arrays.</summary>
    public void Clear()
    {
        VertexCount = 0;
        IndexCount = 0;
        CollisionVertexCount = 0;
        HasOccupancy = false;
    }

    /// <summary>Grows the per-vertex arrays to hold at least <paramref name="vertices"/> entries, keeping contents.</summary>
    public void EnsureVertexCapacity(int vertices)
    {
        if (Positions.Length >= vertices) return;
        int n = Math.Max(vertices, Math.Max(256, Positions.Length * 2));
        Array.Resize(ref Positions, n);
        Array.Resize(ref Normals, n);
        Array.Resize(ref Colors, n);
        Array.Resize(ref Params, n);
        Array.Resize(ref Metallic, n);
    }

    /// <summary>Grows <see cref="Indices"/> to hold at least <paramref name="indices"/> entries, keeping contents.</summary>
    public void EnsureIndexCapacity(int indices)
    {
        if (Indices.Length >= indices) return;
        Array.Resize(ref Indices, Math.Max(indices, Math.Max(384, Indices.Length * 2)));
    }

    /// <summary>Grows <see cref="CollisionTris"/> to hold at least <paramref name="vertices"/> entries, keeping contents.</summary>
    public void EnsureCollisionCapacity(int vertices)
    {
        if (CollisionTris.Length >= vertices) return;
        Array.Resize(ref CollisionTris, Math.Max(vertices, Math.Max(384, CollisionTris.Length * 2)));
    }
}
