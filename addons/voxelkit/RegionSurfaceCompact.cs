using System.Runtime.InteropServices;
using Godot;
using GVector3 = Godot.Vector3;

namespace VoxelKit.Engine;

/// <summary>
/// Compact vertex mode (<see cref="VoxelWorld.CompactVertices"/>): the region surface with 16 bytes per vertex instead of
/// 36. A vertex is its position (3 floats, in the position stream) and one RGBA8 unorm custom channel CUSTOM0 (in the
/// attribute stream): r = palette id, g = baked ambient occlusion, b = face axis (0..5 = +X, -X, +Y, -Y, +Z, -Z), a = 0.
/// There is no normal stream: the <c>voxel_compact*.gdshader</c> shaders rebuild the normal from the axis and read the
/// material parameters from the palette texture (<see cref="CompactPalette"/>). Same approach as <see cref="RegionSurface"/>:
/// <see cref="Calibrate"/> uploads a test mesh through the array path, derives the byte layout from the server's own
/// bytes and checks that the direct encoding is byte-identical; if anything differs <see cref="FastPath"/> stays false
/// and the renderer uses <see cref="BuildArrays"/>. Main thread only.
/// </summary>
internal static class RegionSurfaceCompact
{
    public static bool Calibrated { get; private set; }
    public static bool FastPath { get; private set; }

    private static Godot.Collections.Dictionary? _template;
    private static int _posStride, _attrStride, _customOff, _index16Max;
    private static int _verifyLeft = 3;
    internal static bool VerifyAlways;

    /// <summary>CUSTOM0 as four unorm bytes: ARRAY_FORMAT_CUSTOM0 channel format RGBA8_UNORM.</summary>
    private static readonly RenderingServer.ArrayFormat CompressFormat = (RenderingServer.ArrayFormat)((ulong)RenderingServer.ArrayCustomFormat.Rgba8Unorm << (int)RenderingServer.ArrayFormat.FormatCustom0Shift);

    /// <summary>Godot surface arrays of a region (vertex, CUSTOM0 bytes, index) and the format flags to add them with.</summary>
    public static Godot.Collections.Array BuildArrays(List<ChunkMeshCopy> chunks, int vc, int ic, float vs)
    {
        var verts = new GVector3[vc];
        var custom = new byte[vc * 4];
        var idx = new int[ic];
        int bv = 0, bi = 0;
        foreach (var c in chunks)
        {
            int n = c.VertexCount;
            for (int i = 0; i < n; i++)
            {
                uint p = c.PosNrm[i];
                verts[bv + i] = new GVector3((float)((int)(p & 255) + c.Ox) * vs, (float)((int)((p >> 8) & 255) + c.Oy) * vs,
                    (float)((int)((p >> 16) & 255) + c.Oz) * vs);
                int o = (bv + i) * 4;
                custom[o] = c.MatId[i];
                custom[o + 1] = (byte)(c.Colors[i] >> 24);
                custom[o + 2] = (byte)(p >> 24);
            }
            for (int i = 0; i < c.IndexCount; i++) idx[bi + i] = c.Indices[i] + bv;
            bv += n;
            bi += c.IndexCount;
        }
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = Variant.From(verts);
        arrays[(int)Mesh.ArrayType.Custom0] = Variant.From(custom);
        arrays[(int)Mesh.ArrayType.Index] = Variant.From(idx);
        return arrays;
    }

    /// <summary>Adds the array-path surface of a region to <paramref name="mesh"/> (fallback and reference).</summary>
    public static void AddFromArrays(Rid mesh, List<ChunkMeshCopy> chunks, int vc, int ic, float vs)
        => RenderingServer.MeshAddSurfaceFromArrays(mesh, RenderingServer.PrimitiveType.Triangles, BuildArrays(chunks, vc, ic, vs), null, null, CompressFormat);

    private sealed class EncodeJob
    {
        public byte[] Vb = [], Ab = [], Ib = [];
        public bool Wide;
    }

    private static readonly EncodeJob Job = new();
    private static Godot.Collections.Dictionary? _surface;
    private static readonly Variant KVertexData = "vertex_data", KAttributeData = "attribute_data", KIndexData = "index_data",
        KVertexCount = "vertex_count", KIndexCount = "index_count", KAabb = "aabb";

    private static void Ensure(ref byte[] b, int n)
    {
        if (b.Length < n || (b.Length > (8 << 20) && b.Length > n * 4)) b = new byte[n + n / 4];
    }

    /// <summary>The surface dictionary of a region for <c>RenderingServer.MeshAddSurface</c>; same contract as
    /// <see cref="RegionSurface.Encode"/> (one reused dictionary, valid until the next call, then <see cref="ReleaseSurface"/>).</summary>
    public static Godot.Collections.Dictionary Encode(List<ChunkMeshCopy> chunks, int vc, int ic, float vs)
    {
        var job = Job;
        int vbytes = vc * _posStride, abytes = vc * _attrStride;
        Ensure(ref job.Vb, vbytes);
        Ensure(ref job.Ab, abytes);
        job.Vb.AsSpan(0, vbytes).Clear();
        job.Ab.AsSpan(0, abytes).Clear();
        job.Wide = vc > _index16Max;
        int ibytes = ic * (job.Wide ? 4 : 2);
        Ensure(ref job.Ib, ibytes);

        var vf = MemoryMarshal.Cast<byte, float>(job.Vb.AsSpan());
        var au = MemoryMarshal.Cast<byte, uint>(job.Ab.AsSpan());
        int pw = _posStride / 4, aw = _attrStride / 4, co = _customOff / 4;
        int bv = 0, bi = 0;
        foreach (var c in chunks)
        {
            int n = c.VertexCount;
            var pn = c.PosNrm;
            var cols = c.Colors;
            var ids = c.MatId;
            int ox = c.Ox, oy = c.Oy, oz = c.Oz;
            int pi = bv * pw, ai = bv * aw + co;
            for (int i = 0; i < n; i++, pi += pw, ai += aw)
            {
                uint p = pn[i];
                vf[pi] = (float)((int)(p & 255) + ox) * vs;
                vf[pi + 1] = (float)((int)((p >> 8) & 255) + oy) * vs;
                vf[pi + 2] = (float)((int)((p >> 16) & 255) + oz) * vs;
                au[ai] = ids[i] | (cols[i] >> 24) << 8 | (p >> 24) << 16;
            }
            int ci = c.IndexCount;
            var src = c.Indices;
            if (job.Wide)
            {
                var dst = MemoryMarshal.Cast<byte, int>(job.Ib.AsSpan());
                for (int i = 0; i < ci; i++) dst[bi + i] = src[i] + bv;
            }
            else
            {
                var dst = MemoryMarshal.Cast<byte, ushort>(job.Ib.AsSpan());
                for (int i = 0; i < ci; i++) dst[bi + i] = (ushort)(src[i] + bv);
            }
            bv += n;
            bi += ci;
        }

        if (_surface == null)
        {
            _surface = _template!.Duplicate();
            _surface.Remove(KVertexData);
            _surface.Remove(KAttributeData);
            _surface.Remove(KIndexData);
        }
        var d = _surface;
        using (var v = Variant.CreateFrom(job.Vb.AsSpan(0, vbytes))) d[KVertexData] = v;
        using (var v = Variant.CreateFrom(job.Ab.AsSpan(0, abytes))) d[KAttributeData] = v;
        using (var v = Variant.CreateFrom(job.Ib.AsSpan(0, ibytes))) d[KIndexData] = v;
        d[KVertexCount] = vc;
        d[KIndexCount] = ic;
        d[KAabb] = RegionSurface.Bounds(chunks, vs);
        return d;
    }

    public static void ReleaseSurface()
    {
        if (_surface == null) return;
        _surface.Remove(KVertexData);
        _surface.Remove(KAttributeData);
        _surface.Remove(KIndexData);
    }

    /// <summary>While verifications are left: compares <paramref name="fast"/> with the engine's own encoding of the same region.</summary>
    public static void VerifyIfDue(List<ChunkMeshCopy> chunks, int vc, int ic, float vs, Godot.Collections.Dictionary fast)
    {
        if ((_verifyLeft <= 0 && !VerifyAlways) || !FastPath) return;
        _verifyLeft--;
        var reference = ReadBack(chunks, vc, ic, vs);
        string? diff = RegionSurface.Compare(reference, fast);
        if (diff != null)
        {
            FastPath = false;
            GD.PushWarning($"ChunkRenderer: the compact direct region encoding differs from the engine's ({diff}); using the array path.");
        }
    }

    private static Godot.Collections.Dictionary ReadBack(List<ChunkMeshCopy> chunks, int vc, int ic, float vs)
    {
        Rid mesh = RenderingServer.MeshCreate();
        try
        {
            AddFromArrays(mesh, chunks, vc, ic, vs);
            return RenderingServer.MeshGetSurface(mesh, 0);
        }
        finally { RenderingServer.FreeRid(mesh); }
    }

    public static void Calibrate(float vs)
    {
        if (Calibrated) return;
        Calibrated = true;
        try
        {
            FastPath = TryCalibrate(vs, out string why);
            if (!FastPath) GD.PushWarning($"ChunkRenderer: compact direct region encoding unavailable ({why}); using the array path.");
        }
        catch (Exception ex)
        {
            FastPath = false;
            GD.PushWarning("ChunkRenderer: compact direct region encoding calibration failed; using the array path. " + ex.Message);
        }
    }

    private static bool TryCalibrate(float vs, out string why)
    {
        var chunks = new List<ChunkMeshCopy> { RegionSurface.MakeTestChunk(0, 0), RegionSurface.MakeTestChunk(1, 72) };
        int vc = 144, ic = 216;
        var reference = ReadBack(chunks, vc, ic, vs);
        var format = (RenderingServer.ArrayFormat)reference["format"].AsInt64();
        _posStride = (int)RenderingServer.MeshSurfaceGetFormatVertexStride(format, vc);
        int nrmStride = (int)RenderingServer.MeshSurfaceGetFormatNormalTangentStride(format, vc);
        _attrStride = (int)RenderingServer.MeshSurfaceGetFormatAttributeStride(format, vc);
        long posOff = RenderingServer.MeshSurfaceGetFormatOffset(format, vc, (int)RenderingServer.ArrayType.Vertex);
        _customOff = (int)RenderingServer.MeshSurfaceGetFormatOffset(format, vc, (int)RenderingServer.ArrayType.Custom0);
        if (posOff != 0 || _posStride != 12 || nrmStride != 0) { why = $"position stride {_posStride}, offset {posOff}, normal stride {nrmStride}"; return false; }
        if (_attrStride != 4 || _customOff != 0) { why = $"attribute stride {_attrStride}, custom offset {_customOff}"; return false; }
        int idx65535 = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(format, 65535);
        int idx65536 = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(format, 65536);
        int idx65537 = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(format, 65537);
        int idxSmall = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(format, vc);
        if (idxSmall != 2 || idx65537 != 4) { why = $"index strides {idxSmall}/{idx65537}"; return false; }
        _index16Max = idx65536 == 2 ? 65536 : idx65535 == 2 ? 65535 : 0;
        if (_index16Max == 0) { why = "index stride rule"; return false; }

        _template = reference.Duplicate();
        FastPath = true;
        string? diff = RegionSurface.Compare(reference, Encode(chunks, vc, ic, vs));
        ReleaseSurface();
        if (diff != null) { FastPath = false; why = diff; return false; }
        why = "";
        return true;
    }
}
