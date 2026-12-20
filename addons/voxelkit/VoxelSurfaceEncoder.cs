using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Godot;
using GVector3 = Godot.Vector3;
using NVector3 = System.Numerics.Vector3;

namespace VoxelKit.Engine;

/// <summary>What an <see cref="EncodedSurface"/> is going to be added to.</summary>
public enum SurfaceTarget
{
    /// <summary>A <c>Rid</c> mesh of the RenderingServer (<see cref="EncodedSurface.AddTo(Rid, Rid)"/>). Uses the engine's own
    /// vertex bytes when the direct encoding is available, which makes the main-thread part a few memory copies.</summary>
    Rid,
    /// <summary>An <see cref="ArrayMesh"/> (<see cref="EncodedSurface.AddTo(ArrayMesh, Material?)"/>). Godot offers no way to
    /// add a prebuilt surface to an ArrayMesh, so this prepares exact-size managed arrays on the worker; the main thread
    /// wraps them and the engine converts them (the same work <see cref="Conversions.FillMesh(ArrayMesh, MeshData, GVector3, float)"/> does, minus the managed fill).</summary>
    ArrayMesh,
}

/// <summary>
/// A <see cref="MeshData"/> render mesh converted to what the main thread needs to add it as a surface. Made by
/// <see cref="VoxelSurfaceEncoder.Encode(MeshData, GVector3, float, SurfaceTarget, EncodedSurface?)"/> on any thread
/// (it holds only managed buffers), applied on the main thread with <c>AddTo</c>. Instances can be reused for the next
/// encode (<c>reuse</c> parameter) to avoid garbage; an instance must not be encoded into or applied from two threads at once.
/// </summary>
public sealed class EncodedSurface
{
    internal enum Kind { Empty, Direct, Arrays }
    internal Kind Mode;
    internal int VertexCount, IndexCount;
    internal Aabb Bounds;
    // Direct: grow-only byte buffers, longer than the data.
    internal byte[] Vb = [], Ab = [], Ib = [];
    internal int VbLen, AbLen, IbLen;
    // Arrays: exact-size (the engine requires it).
    internal GVector3[]? Verts, Normals;
    internal Color[]? Colors;
    internal Vector2[]? Uv, Uv2;
    internal int[]? Idx;

    /// <summary>True when the data holds no surface (the source <see cref="MeshData"/> was empty); adding it does nothing.</summary>
    public bool IsEmpty => Mode == Kind.Empty;
    /// <summary>True when the engine's own vertex bytes were written (the fast path); false when managed arrays were prepared (fallback).</summary>
    public bool IsDirect => Mode == Kind.Direct;
    /// <summary>Number of vertices.</summary>
    public int Vertices => VertexCount;
    /// <summary>Number of indices.</summary>
    public int Indices => IndexCount;
    /// <summary>Bounds of the vertices (with the offset applied).</summary>
    public Aabb Aabb => Bounds;

    /// <summary>Main thread. Adds the surface to <paramref name="mesh"/> (a RenderingServer mesh <c>Rid</c>) and, when
    /// <paramref name="material"/> is valid, assigns it to the new surface. Does nothing for an empty surface.
    /// Works for both encodings; the surface is the same as <see cref="Conversions.FillMesh(ArrayMesh, MeshData, GVector3, float)"/> makes.</summary>
    public void AddTo(Rid mesh, Rid material = default)
    {
        if (Mode == Kind.Empty) return;
        if (Mode == Kind.Direct)
        {
            var d = RegionSurface.NewSurfaceDict();
            using (var v = Variant.CreateFrom(Vb.AsSpan(0, VbLen))) d["vertex_data"] = v;
            using (var v = Variant.CreateFrom(Ab.AsSpan(0, AbLen))) d["attribute_data"] = v;
            using (var v = Variant.CreateFrom(Ib.AsSpan(0, IbLen))) d["index_data"] = v;
            d["vertex_count"] = VertexCount;
            d["index_count"] = IndexCount;
            d["aabb"] = Bounds;
            RenderingServer.MeshAddSurface(mesh, d);
        }
        else
        {
            RenderingServer.MeshAddSurfaceFromArrays(mesh, RenderingServer.PrimitiveType.Triangles, ToArrays());
        }
        if (material.IsValid) RenderingServer.MeshSurfaceSetMaterial(mesh, RenderingServer.MeshGetSurfaceCount(mesh) - 1, material);
    }

    /// <summary>Main thread. Adds the surface to <paramref name="mesh"/> with <paramref name="material"/>
    /// (default: <see cref="Conversions.SharedMaterial"/>). Does nothing for an empty surface. Throws
    /// <see cref="InvalidOperationException"/> when the data was encoded for <see cref="SurfaceTarget.Rid"/> in direct
    /// form: Godot cannot add a prebuilt surface to an ArrayMesh (encode with <see cref="SurfaceTarget.ArrayMesh"/>).</summary>
    public void AddTo(ArrayMesh mesh, Material? material = null)
    {
        if (Mode == Kind.Empty) return;
        if (Mode == Kind.Direct)
            throw new InvalidOperationException("This surface was encoded in the engine's byte format for SurfaceTarget.Rid; encode with SurfaceTarget.ArrayMesh to add it to an ArrayMesh.");
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, ToArrays());
        mesh.SurfaceSetMaterial(mesh.GetSurfaceCount() - 1, material ?? Conversions.SharedMaterial);
    }

    /// <summary>Main thread. Replaces the contents of <paramref name="mesh"/> exactly like
    /// <see cref="Conversions.FillMesh(ArrayMesh, MeshData, GVector3, float)"/>: clears the surfaces, adds this one with the shared material.</summary>
    public void FillMesh(ArrayMesh mesh)
    {
        mesh.ClearSurfaces();
        AddTo(mesh);
    }

    private Godot.Collections.Array ToArrays()
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = Variant.From(Verts!);
        arrays[(int)Mesh.ArrayType.Normal] = Variant.From(Normals!);
        arrays[(int)Mesh.ArrayType.Color] = Variant.From(Colors!);
        arrays[(int)Mesh.ArrayType.TexUV] = Variant.From(Uv!);
        arrays[(int)Mesh.ArrayType.TexUV2] = Variant.From(Uv2!);
        arrays[(int)Mesh.ArrayType.Index] = Variant.From(Idx!);
        return arrays;
    }
}

/// <summary>
/// Worker-thread-safe encoder from <see cref="MeshData"/> to a surface, so a game that meshes off the main thread
/// (<c>GreedyMesher.Build</c>) can also do the format conversion there and leave the main thread only the cheap
/// <see cref="EncodedSurface.AddTo(Rid, Rid)"/>.
/// <para><b>Contract.</b> The result is the surface <see cref="Conversions.FillMesh(ArrayMesh, MeshData, GVector3, float)"/> would add
/// (same vertex data, indices, material parameters, bounds), in both encodings.</para>
/// <para><b>Threads.</b> <see cref="Initialize"/> (and <see cref="EncodedSurface"/> <c>AddTo</c>) are main-thread only.
/// <see cref="Encode"/> may run on any thread, concurrently, and creates no Godot objects and makes no RenderingServer call.
/// Call <see cref="Initialize"/> once on the main thread before starting workers: it calibrates the engine's surface format.
/// An <c>Encode</c> on a worker before that (or when calibration found the format unsupported) is still correct: it prepares
/// managed arrays instead (<see cref="EncodedSurface.IsDirect"/> is false) and <c>AddTo</c> takes the array path.</para>
/// <para><b>Fallback.</b> Also used for <see cref="SurfaceTarget.ArrayMesh"/> and for a mesh whose normals are not the six axes
/// (a hand-made <see cref="MeshData"/>); the output is always identical to FillMesh.</para>
/// </summary>
public static class VoxelSurfaceEncoder
{
    /// <summary>Main thread. Calibrates the direct encoding against the engine (uploads one tiny test mesh; idempotent, a
    /// few milliseconds the first time). Returns true when the direct encoding is available.</summary>
    public static bool Initialize()
    {
        RegionSurface.Calibrate(VoxelKit.Constants.WorldVoxelSize);
        return RegionSurface.Ready && RegionSurface.FastPath;
    }

    /// <summary>True when <see cref="Encode"/> can currently write the engine's own bytes for <see cref="SurfaceTarget.Rid"/> (calibration done and successful).</summary>
    public static bool DirectAvailable => RegionSurface.Ready && RegionSurface.FastPath;

    /// <summary>
    /// Any thread. Encodes the render part of <paramref name="data"/> (as <see cref="Conversions.FillMesh(ArrayMesh, MeshData, GVector3, float)"/>:
    /// <paramref name="offsetMeters"/> is added to every vertex, <paramref name="voxelSize"/> goes to the shader).
    /// Pass a previous <see cref="EncodedSurface"/> as <paramref name="reuse"/> to recycle its buffers once its
    /// <c>AddTo</c> has run (or when it is no longer needed). Does not keep a reference to <paramref name="data"/>.
    /// </summary>
    public static EncodedSurface Encode(MeshData data, GVector3 offsetMeters, float voxelSize, SurfaceTarget target = SurfaceTarget.Rid, EncodedSurface? reuse = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var e = reuse ?? new EncodedSurface();
        if (data.IsEmpty) { e.Mode = EncodedSurface.Kind.Empty; e.VertexCount = e.IndexCount = 0; return e; }
        e.VertexCount = data.VertexCount;
        e.IndexCount = data.IndexCount;
        if (target == SurfaceTarget.Rid && RegionSurface.Ready && RegionSurface.FastPath && EncodeDirect(data, offsetMeters, voxelSize, e))
        {
            e.Mode = EncodedSurface.Kind.Direct;
            return e;
        }
        EncodeArrays(data, offsetMeters, voxelSize, e);
        e.Mode = EncodedSurface.Kind.Arrays;
        return e;
    }

    /// <summary>As <see cref="Encode(MeshData, GVector3, float, SurfaceTarget, EncodedSurface?)"/> with the voxel size of the data (or <see cref="VoxelKit.Constants.WorldVoxelSize"/>), like <c>FillMesh(mesh, data, offset)</c>.</summary>
    public static EncodedSurface Encode(MeshData data, GVector3 offsetMeters = default, SurfaceTarget target = SurfaceTarget.Rid)
        => Encode(data, offsetMeters, data.VoxelSize > 0f ? data.VoxelSize : VoxelKit.Constants.WorldVoxelSize, target);

    private static void Ensure(ref byte[] b, int n)
    {
        if (b.Length < n || (b.Length > (8 << 20) && b.Length > n * 4)) b = new byte[n + n / 4];
    }

    private static Aabb MakeAabb(float x0, float y0, float z0, float x1, float y1, float z1)
        => new(new GVector3(x0, y0, z0), new GVector3(x1 - x0, y1 - y0, z1 - z0));

    // Hot per-vertex loop: optimised even in the Debug build Godot makes.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool EncodeDirect(MeshData d, GVector3 off, float vs, EncodedSurface e)
    {
        int n = d.VertexCount, ic = d.IndexCount;
        int posStride = RegionSurface._posStride, nrmStride = RegionSurface._nrmStride, attrStride = RegionSurface._attrStride;
        long nrmOff = RegionSurface._nrmOffA * n + RegionSurface._nrmOffB;
        int vbytes = (int)Math.Max(nrmOff + (long)n * nrmStride, (long)n * posStride);
        int abytes = n * attrStride;
        bool wide = n > RegionSurface._index16Max;
        int ibytes = ic * (wide ? 4 : 2);
        Ensure(ref e.Vb, vbytes);
        Ensure(ref e.Ab, abytes);
        Ensure(ref e.Ib, ibytes);
        e.Vb.AsSpan(0, vbytes).Clear();   // padding bytes, if the format has any, are 0 as in a fresh array
        e.Ab.AsSpan(0, abytes).Clear();
        var vf = MemoryMarshal.Cast<byte, float>(e.Vb.AsSpan());
        var vu = MemoryMarshal.Cast<byte, uint>(e.Vb.AsSpan());
        var af = MemoryMarshal.Cast<byte, float>(e.Ab.AsSpan());
        var au = MemoryMarshal.Cast<byte, uint>(e.Ab.AsSpan());
        int pw = posStride / 4, nw = nrmStride / 4, aw = attrStride / 4;
        int cOff = RegionSurface._colOff / 4, uOff = RegionSurface._uvOff / 4, u2Off = RegionSurface._uv2Off / 4;
        int nBase = (int)(nrmOff / 4);
        var codes = RegionSurface.NormalCodes;
        int words = RegionSurface._nrmWords;
        var lut = RegionSurface.ColorLut;
        bool ident = RegionSurface._colorIdentity;
        var pos = d.Positions; var nrm = d.Normals; var cols = d.Colors; var prm = d.Params; var met = d.Metallic;
        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
        int pi = 0, ni = nBase, ai = 0;
        for (int i = 0; i < n; i++, pi += pw, ni += nw, ai += aw)
        {
            NVector3 nv = nrm[i];
            int a;
            if (nv.Y == 0f && nv.Z == 0f && nv.X == 1f) a = 0;
            else if (nv.Y == 0f && nv.Z == 0f && nv.X == -1f) a = 1;
            else if (nv.X == 0f && nv.Z == 0f && nv.Y == 1f) a = 2;
            else if (nv.X == 0f && nv.Z == 0f && nv.Y == -1f) a = 3;
            else if (nv.X == 0f && nv.Y == 0f && nv.Z == 1f) a = 4;
            else if (nv.X == 0f && nv.Y == 0f && nv.Z == -1f) a = 5;
            else return false;   // not an axis normal: the engine's octahedral encoding is only known for the six
            NVector3 p = pos[i];
            float x = p.X + off.X, y = p.Y + off.Y, z = p.Z + off.Z;
            vf[pi] = x; vf[pi + 1] = y; vf[pi + 2] = z;
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
            if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
            a *= 2;
            vu[ni] = codes[a];
            if (words == 2) vu[ni + 1] = codes[a + 1];
            uint col = cols[i];
            au[ai + cOff] = ident ? col : lut[col & 255] | lut[(col >> 8) & 255] << 8 | lut[(col >> 16) & 255] << 16 | lut[col >> 24] << 24;
            var pr = prm[i];
            af[ai + uOff] = pr.X; af[ai + uOff + 1] = pr.Y;
            af[ai + u2Off] = met[i]; af[ai + u2Off + 1] = vs;
        }
        var src = d.Indices;
        if (wide) src.AsSpan(0, ic).CopyTo(MemoryMarshal.Cast<byte, int>(e.Ib.AsSpan()));
        else
        {
            var dst = MemoryMarshal.Cast<byte, ushort>(e.Ib.AsSpan());
            for (int i = 0; i < ic; i++) dst[i] = (ushort)src[i];
        }
        e.VbLen = vbytes; e.AbLen = abytes; e.IbLen = ibytes;
        e.Bounds = MakeAabb(minX, minY, minZ, maxX, maxY, maxZ);
        return true;
    }

    private static readonly float[] ByteToUnit = MakeByteTable();
    private static float[] MakeByteTable()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++) t[i] = i / 255f;
        return t;
    }

    // Same arrays as Conversions.MakeSurfaceArrays, without the Variant wrapping.
    private static void EncodeArrays(MeshData d, GVector3 offset, float voxelSize, EncodedSurface e)
    {
        int n = d.VertexCount;
        var verts = e.Verts is { } v0 && v0.Length == n ? v0 : new GVector3[n];
        var normals = e.Normals is { } n0 && n0.Length == n ? n0 : new GVector3[n];
        var colors = e.Colors is { } c0 && c0.Length == n ? c0 : new Color[n];
        var uv = e.Uv is { } u0 && u0.Length == n ? u0 : new Vector2[n];
        var uv2 = e.Uv2 is { } w0 && w0.Length == n ? w0 : new Vector2[n];
        var idx = e.Idx is { } i0 && i0.Length == d.IndexCount ? i0 : new int[d.IndexCount];
        MemoryMarshal.Cast<NVector3, GVector3>(d.Positions.AsSpan(0, n)).CopyTo(verts);
        MemoryMarshal.Cast<NVector3, GVector3>(d.Normals.AsSpan(0, n)).CopyTo(normals);
        MemoryMarshal.Cast<System.Numerics.Vector2, Vector2>(d.Params.AsSpan(0, n)).CopyTo(uv);
        d.Indices.AsSpan(0, d.IndexCount).CopyTo(idx);
        if (offset != GVector3.Zero)
            for (int i = 0; i < n; i++) verts[i] += offset;
        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
        var lut = ByteToUnit; var src = d.Colors; var met = d.Metallic;
        for (int i = 0; i < n; i++)
        {
            uint c = src[i];
            colors[i] = new Color(lut[c & 255], lut[(c >> 8) & 255], lut[(c >> 16) & 255], lut[c >> 24]);
            uv2[i] = new Vector2(met[i], voxelSize);
            var p = verts[i];
            if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
            if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
        }
        e.Verts = verts; e.Normals = normals; e.Colors = colors; e.Uv = uv; e.Uv2 = uv2; e.Idx = idx;
        e.Bounds = MakeAabb(minX, minY, minZ, maxX, maxY, maxZ);
    }
}
