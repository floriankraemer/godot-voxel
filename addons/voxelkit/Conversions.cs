using System.Runtime.InteropServices;
using Godot;
using GVector3 = Godot.Vector3;
using NVector3 = System.Numerics.Vector3;

namespace VoxelKit.Engine;

/// <summary>
/// The bridge between the pure core (System.Numerics, <see cref="MeshData"/>) and Godot types, and the one place that
/// knows how a voxel mesh is laid out for the voxel shader. Everything that shows voxels (world chunks, voxel bodies,
/// characters, held items, props) gets its mesh and material from here, so they all look alike.
/// Main thread only.
/// </summary>
public static class Conversions
{
    /// <summary>System.Numerics to Godot. Both are right-handed with +Y up, so components copy across.</summary>
    public static GVector3 ToGodot(this NVector3 v) => new(v.X, v.Y, v.Z);

    /// <summary>Godot to System.Numerics.</summary>
    public static NVector3 ToNumerics(this GVector3 v) => new(v.X, v.Y, v.Z);

    /// <summary>System.Numerics quaternion to Godot (same convention, components copy across).</summary>
    public static Godot.Quaternion ToGodot(this System.Numerics.Quaternion q) => new(q.X, q.Y, q.Z, q.W);

    /// <summary>Integer coordinate to a float vector (not scaled by voxel size).</summary>
    public static GVector3 ToGodot(this Int3 v) => new(v.X, v.Y, v.Z);

    /// <summary>Integer coordinate to Godot's integer vector.</summary>
    public static Vector3I ToGodotI(this Int3 v) => new(v.X, v.Y, v.Z);

    /// <summary>Godot's integer vector to an integer coordinate.</summary>
    public static Int3 ToInt3(this Vector3I v) => new(v.X, v.Y, v.Z);

    /// <summary>A palette colour (0xRRGGBBAA, sRGB) as a Godot colour.</summary>
    public static Color ToColor(uint rgba) =>
        new((byte)(rgba >> 24) / 255f, (byte)(rgba >> 16) / 255f, (byte)(rgba >> 8) / 255f, (byte)rgba / 255f);

    /// <summary>The albedo of a palette material as a Godot colour (for particles, lights and UI swatches).</summary>
    public static Color ColorOf(VoxelPalette palette, byte id) => ToColor(palette[id].Rgba | 0xFFu);

    /// <summary>A linear RGB triple (0 to 1) as a Godot colour.</summary>
    public static Color ToColor(NVector3 rgb) => new(rgb.X, rgb.Y, rgb.Z);

    /// <summary>
    /// The one material every voxel mesh uses (the voxel shader with per-vertex colour, AO, emission, roughness and
    /// metallic). Created on first use and shared; do not modify it. A mesh built by this class already has it as its
    /// surface material, so callers normally never touch this.
    /// </summary>
    public static ShaderMaterial SharedMaterial
    {
        get
        {
            if (_shared != null && GodotObject.IsInstanceValid(_shared)) return _shared;
            var shader = GD.Load<Shader>(ShaderPath);
            _shared = new ShaderMaterial { Shader = shader, ResourceName = "VoxelKitShared" };
            return _shared;
        }
    }

    private const string ShaderPath = "res://addons/voxelkit/shaders/voxel.gdshader";
    private static ShaderMaterial? _shared;
    private static readonly float[] ByteToUnit = MakeByteTable();

    private static float[] MakeByteTable()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++) t[i] = i / 255f;
        return t;
    }

    /// <summary>
    /// Meshes a whole grid on the calling (main) thread and returns a ready-to-use mesh with
    /// <see cref="SharedMaterial"/> assigned. Vertices are in metres; the grid point <paramref name="originVoxels"/>
    /// (in voxels, may be fractional) ends up at the mesh origin. Pass a model part's pivot to get a mesh that rotates
    /// about its joint; pass the default to put the grid's low corner at the origin.
    /// Returns an empty mesh (no surfaces) for a grid without solid voxels. Costs about a millisecond for a part of a
    /// few thousand voxels: fine when something is hit, not for every frame.
    /// </summary>
    public static ArrayMesh BuildMesh(VoxelGrid grid, VoxelPalette palette, float voxelSize, GVector3 originVoxels = default)
    {
        var mesh = new ArrayMesh();
        RebuildMesh(mesh, grid, palette, voxelSize, originVoxels);
        return mesh;
    }

    /// <summary>
    /// Replaces the contents of an existing mesh with a new build of the grid (same parameters as
    /// <see cref="BuildMesh"/>). Use this to refresh a part after it was carved: MeshInstance3D nodes that show the
    /// mesh update without being touched.
    /// </summary>
    public static void RebuildMesh(ArrayMesh mesh, VoxelGrid grid, VoxelPalette palette, float voxelSize, GVector3 originVoxels = default)
    {
        var data = new MeshData();
        GreedyMesher.Build(grid, Int3.Zero, grid.Size, palette, voxelSize, data, false);
        FillMesh(mesh, data, -originVoxels * voxelSize, voxelSize);
    }

    /// <summary>
    /// Replaces the contents of <paramref name="mesh"/> with the render part of a <see cref="MeshData"/> (one surface
    /// with <see cref="SharedMaterial"/>, or no surface when the data is empty). <paramref name="offsetMeters"/> is
    /// added to every vertex. The shader's voxel edge is <see cref="MeshData.VoxelSize"/> (set by the mesher), or
    /// <see cref="VoxelKit.Constants.WorldVoxelSize"/> when the data does not carry one. Does not keep a reference to
    /// <paramref name="data"/>.
    /// </summary>
    public static void FillMesh(ArrayMesh mesh, MeshData data, GVector3 offsetMeters = default)
        => FillMesh(mesh, data, offsetMeters, data.VoxelSize > 0f ? data.VoxelSize : VoxelKit.Constants.WorldVoxelSize);

    /// <summary>
    /// As <see cref="FillMesh(ArrayMesh, MeshData, GVector3)"/>, and tells the shader the voxel edge of the data so the
    /// per-voxel brightness variation follows the voxel grid (0.04 m for character parts).
    /// </summary>
    public static void FillMesh(ArrayMesh mesh, MeshData data, GVector3 offsetMeters, float voxelSize)
    {
        mesh.ClearSurfaces();
        if (data.IsEmpty) return;
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, MakeSurfaceArrays(data, offsetMeters, voxelSize));
        mesh.SurfaceSetMaterial(0, SharedMaterial);
    }

    /// <summary>
    /// Builds the Godot surface arrays of a <see cref="MeshData"/>: Vertex, Normal, Color (albedo, AO), TexUV
    /// (emission, roughness), TexUV2 (metallic, voxel edge) and Index. Arrays are sized exactly because the engine
    /// requires it; most copies are straight memory copies.
    /// </summary>
    internal static Godot.Collections.Array MakeSurfaceArrays(MeshData d, GVector3 offset, float voxelSize)
    {
        int n = d.VertexCount;
        var verts = new GVector3[n];
        var normals = new GVector3[n];
        var colors = new Color[n];
        var uv = new Vector2[n];
        var uv2 = new Vector2[n];
        var idx = new int[d.IndexCount];

        MemoryMarshal.Cast<NVector3, GVector3>(d.Positions.AsSpan(0, n)).CopyTo(verts);
        MemoryMarshal.Cast<NVector3, GVector3>(d.Normals.AsSpan(0, n)).CopyTo(normals);
        MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(d.Params.AsSpan(0, n)).CopyTo(uv);
        d.Indices.AsSpan(0, d.IndexCount).CopyTo(idx);

        if (offset != GVector3.Zero)
            for (int i = 0; i < n; i++) verts[i] += offset;

        var lut = ByteToUnit;
        var src = d.Colors;
        var met = d.Metallic;
        for (int i = 0; i < n; i++)
        {
            uint c = src[i];
            colors[i] = new Color(lut[c & 255], lut[(c >> 8) & 255], lut[(c >> 16) & 255], lut[c >> 24]);
            uv2[i] = new Vector2(met[i], voxelSize);
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = Variant.From(verts);
        arrays[(int)Mesh.ArrayType.Normal] = Variant.From(normals);
        arrays[(int)Mesh.ArrayType.Color] = Variant.From(colors);
        arrays[(int)Mesh.ArrayType.TexUV] = Variant.From(uv);
        arrays[(int)Mesh.ArrayType.TexUV2] = Variant.From(uv2);
        arrays[(int)Mesh.ArrayType.Index] = Variant.From(idx);
        return arrays;
    }

    /// <summary>Copies the collision triangles of a build into a Godot array (empty static array when there are none).</summary>
    internal static GVector3[] CopyCollisionFaces(MeshData d)
    {
        int n = d.CollisionVertexCount;
        if (n == 0) return Array.Empty<GVector3>();
        var faces = new GVector3[n];
        MemoryMarshal.Cast<NVector3, GVector3>(d.CollisionTris.AsSpan(0, n)).CopyTo(faces);
        return faces;
    }

    /// <summary>Copies the collision triangles of a build into the first <see cref="MeshData.CollisionVertexCount"/> entries of
    /// <paramref name="dest"/> (must be at least that long), without allocating.</summary>
    internal static void CopyCollisionFaces(MeshData d, GVector3[] dest)
    {
        int n = d.CollisionVertexCount;
        if (n == 0) return;
        MemoryMarshal.Cast<NVector3, GVector3>(d.CollisionTris.AsSpan(0, n)).CopyTo(dest);
    }
}
