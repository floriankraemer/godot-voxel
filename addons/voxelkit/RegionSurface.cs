using System.Runtime.InteropServices;
using Godot;
using GVector3 = Godot.Vector3;
using NVector3 = System.Numerics.Vector3;

namespace VoxelKit.Engine;

/// <summary>
/// Compact CPU copy of one chunk's render mesh, kept so that the region it belongs to can be re-uploaded without
/// meshing again. About 11 bytes per vertex (a world with 1.9 M render vertices keeps about 21 MB).
/// Positions are whole voxels (the greedy mesher only emits voxel corners), normals are one of the six axes, and the
/// three material parameters per vertex come from a small per-chunk table.
/// </summary>
internal sealed class ChunkMeshCopy
{
    /// <summary>Low corner of the chunk in voxels, relative to the low corner of its region.</summary>
    public int Ox, Oy, Oz;
    public int VertexCount, IndexCount;
    /// <summary>x | y &lt;&lt; 8 | z &lt;&lt; 16 | axis &lt;&lt; 24; x, y, z in voxels (0..32); axis 0..5 = +X, -X, +Y, -Y, +Z, -Z.</summary>
    public uint[] PosNrm = [];
    /// <summary>As <see cref="MeshData.Colors"/>: bytes R, G, B, AO.</summary>
    public uint[] Colors = [];
    /// <summary>Index into <see cref="MatTable"/> per vertex.</summary>
    public ushort[] Mat = [];
    /// <summary>Compact vertex mode only (<see cref="CompactPalette"/>): palette id per vertex; empty otherwise.</summary>
    public byte[] MatId = [];
    /// <summary>(emission, roughness, metallic) per distinct material of the chunk.</summary>
    public NVector3[] MatTable = new NVector3[4];
    public int MatCount;
    /// <summary>Chunk-local triangle indices.</summary>
    public int[] Indices = [];
    /// <summary>Bounds of the vertices in voxels, chunk-local.</summary>
    public int MinX, MinY, MinZ, MaxX, MaxY, MaxZ;
    /// <summary>Shader-AO mode: the chunk's padded solidity (<see cref="MeshData.Occupancy"/>); null otherwise.</summary>
    public byte[]? Occupancy;
    private byte[]? _occBuf;
    /// <summary>Hash of the drawn geometry this copy was made from (<see cref="MeshData.GeometryHash"/>); valid when <see cref="HasGeomHash"/>.</summary>
    public ulong GeomHash;
    public bool HasGeomHash;

    private static bool _warned;

    /// <summary>Array length for n items: the next power of two (at least 1024), so a pooled copy rarely has to grow again.</summary>
    private static int Cap(int n) => (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(n, 1024));

    /// <summary>Makes <paramref name="a"/> hold at least n elements: the old array goes back to the size-class pool, a fitting one comes out of it.</summary>
    private static void Grow<T>(ref T[] a, int n)
    {
        if (a.Length >= n) return;
        SizeClassPool<T>.Return(a);
        a = SizeClassPool<T>.Rent(n);
    }

    /// <summary>Gives every array back to the size-class pool (the copy is no longer shown); the next <see cref="CopyFrom"/> rents what it needs.</summary>
    public void Release()
    {
        SizeClassPool<uint>.Return(PosNrm); SizeClassPool<uint>.Return(Colors);
        SizeClassPool<ushort>.Return(Mat); SizeClassPool<byte>.Return(MatId); SizeClassPool<int>.Return(Indices);
        PosNrm = []; Colors = []; Mat = []; MatId = []; Indices = [];
        VertexCount = IndexCount = 0;
    }

    public ChunkMeshCopy(int ox, int oy, int oz) { Ox = ox; Oy = oy; Oz = oz; }

    /// <summary>Makes a pooled copy ready for a chunk at another place: the arrays are kept, the content is replaced by the next <see cref="CopyFrom"/>.</summary>
    public void Reset(int ox, int oy, int oz)
    {
        Ox = ox; Oy = oy; Oz = oz;
        VertexCount = IndexCount = MatCount = 0;
        Occupancy = null;
        HasGeomHash = false;
    }

    /// <summary>Test hook: compare every packed result with the per-vertex computation done here (the pre-packing
    /// path). Slow. A mismatch is reported once and the computed values are used.</summary>
    internal static bool VerifyPacked;
    private static int _verifyPackedLeft = 8;

    /// <summary>Replaces the copy with the render part of <paramref name="d"/>. Reuses the arrays when they are big enough.
    /// When the worker already packed the mesh (<see cref="MeshData.HasPacked"/>, same voxel size) the packed position
    /// and material arrays are swapped in (<paramref name="d"/> gets this copy's old arrays, and loses its packed
    /// state); otherwise the per-vertex work is done here.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void CopyFrom(MeshData d, float voxelSize, CompactPalette? compact = null)
    {
        int n = d.VertexCount, ni = d.IndexCount;
        Grow(ref Colors, n);
        Grow(ref Indices, ni);
        VertexCount = n;
        IndexCount = ni;

        bool packed = d.HasPacked && d.PackedVoxelSize == voxelSize && d.PackedPosNrm != null && d.PackedMat != null
            && d.PackedPosNrm.Length >= n && d.PackedMat.Length >= n;
        bool bad;
        if (packed && (VerifyPacked || _verifyPackedLeft > 0)) packed = VerifyAgainstPacked(d, voxelSize);
        if (packed)
        {
            // copied, not swapped: swapping moved arrays between pooled mesh buffers of different size classes and the copies, which
            // kept both sides reallocating (streaming churns thousands of chunks per second)
            Grow(ref PosNrm, n);
            Grow(ref Mat, n);
            d.PackedPosNrm.AsSpan(0, n).CopyTo(PosNrm);
            d.PackedMat.AsSpan(0, n).CopyTo(Mat);
            int mc = d.PackedMatCount;
            if (MatTable.Length < mc) MatTable = new NVector3[Math.Max(mc, MatTable.Length * 2)];
            d.PackedMatTable.AsSpan(0, mc).CopyTo(MatTable);
            MatCount = mc;
            MinX = d.PackedMinX; MinY = d.PackedMinY; MinZ = d.PackedMinZ; MaxX = d.PackedMaxX; MaxY = d.PackedMaxY; MaxZ = d.PackedMaxZ;
            bad = d.PackedOffGrid;
            d.HasPacked = false;
        }
        else
        {
            Grow(ref PosNrm, n);
            Grow(ref Mat, n);
            bad = ComputePacked(d, voxelSize);
        }
        d.Colors.AsSpan(0, n).CopyTo(Colors);
        if (compact != null)
        {
            Grow(ref MatId, n);
            compact.Fill(Colors, Mat, MatTable, n, MatId);
        }
        d.Indices.AsSpan(0, ni).CopyTo(Indices);
        if (d.HasOccupancy && d.Occupancy != null)
        {
            Occupancy = _occBuf ??= new byte[MeshData.OccupancyBytes];
            d.Occupancy.AsSpan(0, MeshData.OccupancyBytes).CopyTo(Occupancy);
        }
        else Occupancy = null;
        GeomHash = d.GeometryHash;
        HasGeomHash = d.HasGeometryHash;
        if (bad && !_warned)
        {
            _warned = true;
            GD.PushWarning("ChunkRenderer: a chunk mesh has vertices off the voxel grid; they were snapped to it.");
        }
    }

    /// <summary>True when <paramref name="d"/> draws exactly the geometry this copy holds (same hash and counts; needs <see cref="MeshData.GeometryHash"/>).</summary>
    public bool SameGeometry(MeshData d)
        => HasGeomHash && d.HasGeometryHash && GeomHash == d.GeometryHash && VertexCount == d.VertexCount && IndexCount == d.IndexCount;

    /// <summary>Takes the occupancy of <paramref name="d"/> (shader AO). Returns whether it differed from the held one.</summary>
    public bool UpdateOccupancy(MeshData d)
    {
        if (!(d.HasOccupancy && d.Occupancy != null))
        {
            bool had = Occupancy != null;
            Occupancy = null;
            return had;
        }
        var src = d.Occupancy.AsSpan(0, MeshData.OccupancyBytes);
        if (Occupancy != null && src.SequenceEqual(Occupancy.AsSpan(0, MeshData.OccupancyBytes))) return false;
        Occupancy = _occBuf ??= new byte[MeshData.OccupancyBytes];
        src.CopyTo(Occupancy);
        return true;
    }

    /// <summary>Computes the packed form of <paramref name="d"/> here into this copy's arrays (the arrays must be
    /// long enough). Returns true when a vertex was off the voxel grid.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool ComputePacked(MeshData d, float voxelSize)
    {
        int n = d.VertexCount;
        MatCount = 0;
        float inv = 1f / voxelSize;
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        var pos = d.Positions;
        var nrm = d.Normals;
        var par = d.Params;
        var met = d.Metallic;
        var pn = PosNrm;
        var mat = Mat;
        float lastE = float.NaN, lastR = float.NaN, lastM = float.NaN;
        int lastIdx = 0;
        bool bad = false;
        for (int i = 0; i < n; i++)
        {
            NVector3 p = pos[i];
            int x = (int)MathF.Round(p.X * inv), y = (int)MathF.Round(p.Y * inv), z = (int)MathF.Round(p.Z * inv);
            if ((uint)x > 255 || (uint)y > 255 || (uint)z > 255 || MathF.Abs(x * voxelSize - p.X) > 1e-4f
                || MathF.Abs(y * voxelSize - p.Y) > 1e-4f || MathF.Abs(z * voxelSize - p.Z) > 1e-4f)
            {
                bad = true;
                x = Math.Clamp(x, 0, 255); y = Math.Clamp(y, 0, 255); z = Math.Clamp(z, 0, 255);
            }
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;

            NVector3 q = nrm[i];
            uint axis = q.X > 0.5f ? 0u : q.X < -0.5f ? 1u : q.Y > 0.5f ? 2u : q.Y < -0.5f ? 3u : q.Z > 0.5f ? 4u : 5u;
            pn[i] = (uint)x | (uint)y << 8 | (uint)z << 16 | axis << 24;

            float e = par[i].X, r = par[i].Y, m = met[i];
            if (e != lastE || r != lastR || m != lastM)
            {
                lastIdx = FindOrAdd(e, r, m);
                lastE = e; lastR = r; lastM = m;
            }
            mat[i] = (ushort)lastIdx;
        }
        MinX = minX; MinY = minY; MinZ = minZ; MaxX = maxX; MaxY = maxY; MaxZ = maxZ;
        return bad;
    }

    /// <summary>Debug check: the worker's packed form must equal what <see cref="ComputePacked"/> gives. Returns true
    /// when it does (the packed data may be used); on a mismatch warns once and returns false.</summary>
    private bool VerifyAgainstPacked(MeshData d, float voxelSize)
    {
        _verifyPackedLeft--;
        int n = d.VertexCount;
        var refPn = new uint[n];
        var refMat = new ushort[n];
        var probe = new ChunkMeshCopy(0, 0, 0) { PosNrm = refPn, Mat = refMat };
        probe.ComputePacked(d, voxelSize);
        bool ok = d.PackedMatCount == probe.MatCount && probe.MinX == d.PackedMinX && probe.MinY == d.PackedMinY
            && probe.MinZ == d.PackedMinZ && probe.MaxX == d.PackedMaxX && probe.MaxY == d.PackedMaxY && probe.MaxZ == d.PackedMaxZ;
        for (int i = 0; ok && i < probe.MatCount; i++) ok = probe.MatTable[i] == d.PackedMatTable[i];
        for (int i = 0; ok && i < n; i++) ok = refPn[i] == d.PackedPosNrm![i] && refMat[i] == d.PackedMat![i];
        if (!ok) GD.PushWarning("ChunkRenderer: the worker-packed mesh differs from the per-vertex computation; using the latter.");
        return ok;
    }

    private int FindOrAdd(float e, float r, float m)
    {
        var t = MatTable;
        for (int i = 0; i < MatCount; i++)
            if (t[i].X == e && t[i].Y == r && t[i].Z == m) return i;
        if (MatCount == t.Length) Array.Resize(ref MatTable, t.Length * 2);
        MatTable[MatCount] = new NVector3(e, r, m);
        return MatCount++;
    }
}

/// <summary>
/// Writes the vertex, attribute and index buffers of a region straight in the rendering server's own surface format
/// (what <c>RenderingServer.mesh_add_surface</c> takes), so a region re-upload costs one pass over its vertices and
/// no format conversion in the engine. The format is not hard-coded: <see cref="Calibrate"/> uploads a test mesh through
/// the normal array path once, reads the server's bytes back and derives strides, offsets, the six normal codes and
/// the colour byte mapping from them, then checks that its own encoding of the test mesh is byte-identical. If anything
/// differs, <see cref="FastPath"/> stays false and the renderer uses the array path (<see cref="BuildArrays"/>), which
/// is what the chunk renderer always did. Main thread only.
/// </summary>
internal static class RegionSurface
{
    public static bool Calibrated { get; private set; }
    public static bool FastPath { get; private set; }

    private static Godot.Collections.Dictionary? _template;
    private static RenderingServer.ArrayFormat _format;
    private static int _posStride, _nrmStride, _attrStride, _colOff, _uvOff, _uv2Off;
    private static long _nrmOffA, _nrmOffB; // normal stream offset = A * vertexCount + B
    private static int _index16Max;          // largest vertex count that still gets 16-bit indices
    private static readonly uint[] NormalCodes = new uint[6 * 2];
    private static int _nrmWords;
    private static readonly uint[] ColorLut = new uint[256];
    private static bool _colorIdentity;
    private static int _verifyLeft = 3;
    /// <summary>Test hook: verify every rebuild against the engine's own encoding, not only the first few. Slow.</summary>
    internal static bool VerifyAlways;

    private static readonly float[] ByteToUnit = MakeByteTable();

    private static float[] MakeByteTable()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++) t[i] = i / 255f; // same as Conversions.MakeSurfaceArrays
        return t;
    }

    private static readonly GVector3[] AxisNormals =
    [
        new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1),
    ];

    /// <summary>
    /// The six axis normals as the engine's own normal stream decodes them (octahedral, 16 bits per component, so a
    /// +X normal comes out a few 1e-5 off the axis), for the compact vertex mode, which reproduces them so that its
    /// picture is identical. Calibrates first when needed (uploads one test mesh). Null when the normal stream is not
    /// the expected octahedral format; the compact mode then uses the exact axes.
    /// </summary>
    internal static GVector3[]? DecodedAxisNormals(float vs)
    {
        if (!Calibrated) Calibrate(vs);
        if (_nrmWords != 1 && _nrmWords != 2) return null;
        var r = new GVector3[6];
        for (int a = 0; a < 6; a++)
        {
            uint w = NormalCodes[a * 2];
            float ex = (w & 0xFFFF) / 65535f * 2f - 1f, ey = (w >> 16) / 65535f * 2f - 1f;
            float vx = ex, vy = ey, vz = 1f - MathF.Abs(ex) - MathF.Abs(ey);
            float t = MathF.Max(-vz, 0f);
            vx += t * -MathF.Sign(vx);
            vy += t * -MathF.Sign(vy);
            var n = new GVector3(vx, vy, vz).Normalized();
            // sanity: must be near the axis, else the stream is not what this decode assumes
            if (n.Dot(AxisNormals[a]) < 0.999f) return null;
            r[a] = n;
        }
        return r;
    }

    // ------------------------------------------------------------------ array path (reference and fallback)

    /// <summary>Godot surface arrays of a region, laid out exactly as <c>Conversions.MakeSurfaceArrays</c> does.</summary>
    public static Godot.Collections.Array BuildArrays(List<ChunkMeshCopy> chunks, int vc, int ic, float vs)
    {
        var verts = new GVector3[vc];
        var normals = new GVector3[vc];
        var colors = new Color[vc];
        var uv = new Vector2[vc];
        var uv2 = new Vector2[vc];
        var idx = new int[ic];
        var lut = ByteToUnit;
        int bv = 0, bi = 0;
        foreach (var c in chunks)
        {
            int n = c.VertexCount;
            for (int i = 0; i < n; i++)
            {
                uint p = c.PosNrm[i];
                verts[bv + i] = new GVector3((float)((int)(p & 255) + c.Ox) * vs, (float)((int)((p >> 8) & 255) + c.Oy) * vs,
                    (float)((int)((p >> 16) & 255) + c.Oz) * vs);
                normals[bv + i] = AxisNormals[p >> 24];
                uint col = c.Colors[i];
                colors[bv + i] = new Color(lut[col & 255], lut[(col >> 8) & 255], lut[(col >> 16) & 255], lut[col >> 24]);
                NVector3 m = c.MatTable[c.Mat[i]];
                uv[bv + i] = new Vector2(m.X, m.Y);
                uv2[bv + i] = new Vector2(m.Z, vs);
            }
            for (int i = 0; i < c.IndexCount; i++) idx[bi + i] = c.Indices[i] + bv;
            bv += n;
            bi += c.IndexCount;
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

    /// <summary>Bounds of a region's vertices in region-local metres.</summary>
    public static Aabb Bounds(List<ChunkMeshCopy> chunks, float vs)
    {
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        foreach (var c in chunks)
        {
            minX = Math.Min(minX, c.MinX + c.Ox); maxX = Math.Max(maxX, c.MaxX + c.Ox);
            minY = Math.Min(minY, c.MinY + c.Oy); maxY = Math.Max(maxY, c.MaxY + c.Oy);
            minZ = Math.Min(minZ, c.MinZ + c.Oz); maxZ = Math.Max(maxZ, c.MaxZ + c.Oz);
        }
        var lo = new GVector3((float)minX * vs, (float)minY * vs, (float)minZ * vs);
        var hi = new GVector3((float)maxX * vs, (float)maxY * vs, (float)maxZ * vs);
        return new Aabb(lo, hi - lo);
    }

    // ------------------------------------------------------------------ fast path

    /// <summary>One region encoding; <see cref="Run"/> writes chunk k's slice of the three buffers.</summary>
    private sealed class EncodeJob
    {
        public List<ChunkMeshCopy> Chunks = null!;
        /// <summary>Grow-only buffers, longer than the data; only the first bytes of a rebuild are meaningful.</summary>
        public byte[] Vb = [], Ab = [], Ib = [];
        public int[] BaseV = [], BaseI = [];
        public bool Wide;
        public int NBase;
        public float Vs;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // hot per-vertex loop: optimised even in the Debug build Godot makes
        public void Run(int k)
        {
            var c = Chunks[k];
            int bv = BaseV[k], bi = BaseI[k];
            float vs = Vs;
            var vf = MemoryMarshal.Cast<byte, float>(Vb.AsSpan());
            var vu = MemoryMarshal.Cast<byte, uint>(Vb.AsSpan());
            var af = MemoryMarshal.Cast<byte, float>(Ab.AsSpan());
            var au = MemoryMarshal.Cast<byte, uint>(Ab.AsSpan());
            int pw = _posStride / 4, nw = _nrmStride / 4, aw = _attrStride / 4;
            int cOff = _colOff / 4, uOff = _uvOff / 4, u2Off = _uv2Off / 4;
            var codes = NormalCodes;
            int words = _nrmWords;
            var lut = ColorLut;
            bool ident = _colorIdentity;

            int n = c.VertexCount;
            var pn = c.PosNrm;
            var cols = c.Colors;
            var mat = c.Mat;
            var table = c.MatTable;
            int ox = c.Ox, oy = c.Oy, oz = c.Oz;
            int pi = bv * pw, ni = NBase + bv * nw, ai = bv * aw;
            for (int i = 0; i < n; i++, pi += pw, ni += nw, ai += aw)
            {
                uint p = pn[i];
                vf[pi] = (float)((int)(p & 255) + ox) * vs;
                vf[pi + 1] = (float)((int)((p >> 8) & 255) + oy) * vs;
                vf[pi + 2] = (float)((int)((p >> 16) & 255) + oz) * vs;
                int a = (int)(p >> 24) * 2;
                vu[ni] = codes[a];
                if (words == 2) vu[ni + 1] = codes[a + 1];
                uint col = cols[i];
                au[ai + cOff] = ident ? col : lut[col & 255] | lut[(col >> 8) & 255] << 8 | lut[(col >> 16) & 255] << 16 | lut[col >> 24] << 24;
                NVector3 m = table[mat[i]];
                af[ai + uOff] = m.X;
                af[ai + uOff + 1] = m.Y;
                af[ai + u2Off] = m.Z;
                af[ai + u2Off + 1] = vs;
            }
            int ci = c.IndexCount;
            var src = c.Indices;
            if (Wide)
            {
                var dst = MemoryMarshal.Cast<byte, int>(Ib.AsSpan());
                for (int i = 0; i < ci; i++) dst[bi + i] = src[i] + bv;
            }
            else
            {
                var dst = MemoryMarshal.Cast<byte, ushort>(Ib.AsSpan());
                for (int i = 0; i < ci; i++) dst[bi + i] = (ushort)(src[i] + bv);
            }
        }
    }

    private static readonly EncodeJob Job = new();
    private static Godot.Collections.Dictionary? _surface;
    // Dictionary keys made once (a string key would be marshalled to a native string on every access).
    private static readonly Variant KVertexData = "vertex_data", KAttributeData = "attribute_data", KIndexData = "index_data",
        KVertexCount = "vertex_count", KIndexCount = "index_count", KAabb = "aabb";

    /// <summary>Grow-only: a buffer is replaced when too small, or when it is far bigger than needed and large.</summary>
    private static void Ensure(ref byte[] b, int n)
    {
        if (b.Length < n || (b.Length > (8 << 20) && b.Length > n * 4)) b = new byte[n + n / 4];
    }

    private static void Ensure(ref int[] b, int n)
    {
        if (b.Length < n) b = new int[n + n / 2];
    }

    /// <summary>
    /// The surface dictionary of a region for <c>RenderingServer.MeshAddSurface</c>. Only valid when
    /// <see cref="FastPath"/> is true. The encode buffers, the job and the dictionary are reused between calls, so the
    /// returned dictionary is the same object every time and is valid until the next call: pass it to the server, then
    /// call <see cref="ReleaseSurface"/>. The only copies left are the three native byte arrays the server API takes.
    /// </summary>
    public static Godot.Collections.Dictionary Encode(List<ChunkMeshCopy> chunks, int vc, int ic, float vs)
    {
        long nrmOff = _nrmOffA * vc + _nrmOffB;
        int vbytes = (int)Math.Max(nrmOff + (long)vc * _nrmStride, (long)vc * _posStride);
        int abytes = vc * _attrStride;
        var job = Job;
        job.Chunks = chunks;
        Ensure(ref job.Vb, vbytes);
        Ensure(ref job.Ab, abytes);
        // Reused buffers hold the previous rebuild: zero the used part so that padding bytes, if the format has any,
        // are 0 as in a fresh array (one memset, a few microseconds).
        job.Vb.AsSpan(0, vbytes).Clear();
        job.Ab.AsSpan(0, abytes).Clear();
        job.Wide = vc > _index16Max;
        job.NBase = (int)(nrmOff / 4);
        job.Vs = vs;
        Ensure(ref job.BaseV, chunks.Count);
        Ensure(ref job.BaseI, chunks.Count);
        int ibytes = ic * (job.Wide ? 4 : 2);
        Ensure(ref job.Ib, ibytes);
        int bv = 0, bi = 0;
        for (int k = 0; k < chunks.Count; k++)
        {
            job.BaseV[k] = bv;
            job.BaseI[k] = bi;
            bv += chunks[k].VertexCount;
            bi += chunks[k].IndexCount;
        }
        // One pass over the vertices of every chunk (about 50 ns per vertex in the unoptimized dev build). Encoding the
        // chunks of a region in parallel was measured and was slower for single edits (thread-pool wake-up).
        for (int k = 0; k < chunks.Count; k++) job.Run(k);
        job.Chunks = null!;
        if (DebugShadowCopy)
        {
            // measurement: what assembling the same bytes from per-chunk blobs made in advance would cost (one copy per stream per chunk, and the index rebase)
            long ts = System.Diagnostics.Stopwatch.GetTimestamp();
            Ensure(ref _shadowV, vbytes); Ensure(ref _shadowA, abytes); Ensure(ref _shadowI, ibytes);
            int isz = job.Wide ? 4 : 2;
            for (int k = 0; k < chunks.Count; k++)
            {
                int bv0 = job.BaseV[k], n = chunks[k].VertexCount, bi0 = job.BaseI[k], ni = chunks[k].IndexCount;
                job.Vb.AsSpan(bv0 * _posStride, n * _posStride).CopyTo(_shadowV.AsSpan(bv0 * _posStride));
                job.Vb.AsSpan((int)nrmOff + bv0 * _nrmStride, n * _nrmStride).CopyTo(_shadowV.AsSpan((int)nrmOff + bv0 * _nrmStride));
                job.Ab.AsSpan(bv0 * _attrStride, n * _attrStride).CopyTo(_shadowA.AsSpan(bv0 * _attrStride));
                if (job.Wide)
                {
                    var src = MemoryMarshal.Cast<byte, int>(job.Ib.AsSpan(bi0 * 4, ni * 4));
                    var dst = MemoryMarshal.Cast<byte, int>(_shadowI.AsSpan(bi0 * 4, ni * 4));
                    ShadowAdd(src, bv0, dst);
                }
                else
                {
                    var src = MemoryMarshal.Cast<byte, ushort>(job.Ib.AsSpan(bi0 * 2, ni * 2));
                    var dst = MemoryMarshal.Cast<byte, ushort>(_shadowI.AsSpan(bi0 * 2, ni * 2));
                    ShadowAdd(src, (ushort)bv0, dst);
                }
            }
            VoxelKitStats.ShadowCopyTicks += System.Diagnostics.Stopwatch.GetTimestamp() - ts;
        }

        if (_surface == null)
        {
            _surface = _template!.Duplicate();
            _surface.Remove(KVertexData);
            _surface.Remove(KAttributeData);
            _surface.Remove(KIndexData);
        }
        var d = _surface;
        // Variant.CreateFrom(Span) makes the one native copy of the bytes; the temporaries are disposed so that the
        // native arrays are referenced by the dictionary only.
        long tv = VoxelKitStats.Now();
        using (var v = Variant.CreateFrom(job.Vb.AsSpan(0, vbytes))) d[KVertexData] = v;
        using (var v = Variant.CreateFrom(job.Ab.AsSpan(0, abytes))) d[KAttributeData] = v;
        using (var v = Variant.CreateFrom(job.Ib.AsSpan(0, ibytes))) d[KIndexData] = v;
        d[KVertexCount] = vc;
        d[KIndexCount] = ic;
        d[KAabb] = Bounds(chunks, vs);
        if (tv != 0) VoxelKitStats.SurfaceVariantTicks += VoxelKitStats.Since(tv);
        return d;
    }

    /// <summary>Drops the dictionary's references to the byte arrays of the last <see cref="Encode"/> (the server has
    /// its own by now), so their native memory is free before the next rebuild.</summary>
    public static void ReleaseSurface()
    {
        if (_surface == null) return;
        _surface.Remove(KVertexData);
        _surface.Remove(KAttributeData);
        _surface.Remove(KIndexData);
    }

    /// <summary>
    /// While verifications are left: uploads the region through the array path into a scratch mesh, reads it back
    /// and compares it with <paramref name="fast"/>. A mismatch switches the fast path off for good. Reading back
    /// waits for the render thread, so this runs for the first few rebuilds only.
    /// </summary>
    public static void VerifyIfDue(List<ChunkMeshCopy> chunks, int vc, int ic, float vs, Godot.Collections.Dictionary fast)
    {
        if (DebugArrayPathOnly && FastPath) { FastPath = false; return; }
        if ((_verifyLeft <= 0 && !VerifyAlways) || !FastPath) return;
        _verifyLeft--;
        var reference = ReadBack(BuildArrays(chunks, vc, ic, vs));
        string? diff = Compare(reference, fast);
        if (diff != null)
        {
            FastPath = false;
            GD.PushWarning($"ChunkRenderer: the direct region encoding differs from the engine's ({diff}); using the array path.");
        }
    }

    /// <summary>Learns the server's surface format from a test mesh. Idempotent.</summary>
    public static void Calibrate(float vs)
    {
        if (Calibrated) return;
        Calibrated = true;
        try
        {
            FastPath = TryCalibrate(vs, out string why);
            if (!FastPath) GD.PushWarning($"ChunkRenderer: direct region encoding unavailable ({why}); using the array path.");
        }
        catch (Exception ex)
        {
            FastPath = false;
            GD.PushWarning("ChunkRenderer: direct region encoding calibration failed; using the array path. " + ex.Message);
        }
    }

    private static bool TryCalibrate(float vs, out string why)
    {
        // Two test chunks of 72 vertices each (three quads per axis); the second sits one chunk further along X so
        // that the chunk offset and the index rebase are exercised. Colours run through all 256 byte values.
        var chunks = new List<ChunkMeshCopy> { MakeTestChunk(0, 0), MakeTestChunk(1, 72) };
        int vc = 144, ic = 216;
        var reference = ReadBack(BuildArrays(chunks, vc, ic, vs));

        _format = (RenderingServer.ArrayFormat)reference["format"].AsInt64();
        _posStride = (int)RenderingServer.MeshSurfaceGetFormatVertexStride(_format, vc);
        _nrmStride = (int)RenderingServer.MeshSurfaceGetFormatNormalTangentStride(_format, vc);
        _attrStride = (int)RenderingServer.MeshSurfaceGetFormatAttributeStride(_format, vc);
        long posOff = RenderingServer.MeshSurfaceGetFormatOffset(_format, vc, (int)RenderingServer.ArrayType.Vertex);
        long n1 = RenderingServer.MeshSurfaceGetFormatOffset(_format, vc, (int)RenderingServer.ArrayType.Normal);
        long n2 = RenderingServer.MeshSurfaceGetFormatOffset(_format, 1000, (int)RenderingServer.ArrayType.Normal);
        long n3 = RenderingServer.MeshSurfaceGetFormatOffset(_format, 65537, (int)RenderingServer.ArrayType.Normal);
        _colOff = (int)RenderingServer.MeshSurfaceGetFormatOffset(_format, vc, (int)RenderingServer.ArrayType.Color);
        _uvOff = (int)RenderingServer.MeshSurfaceGetFormatOffset(_format, vc, (int)RenderingServer.ArrayType.TexUV);
        _uv2Off = (int)RenderingServer.MeshSurfaceGetFormatOffset(_format, vc, (int)RenderingServer.ArrayType.TexUV2);
        _nrmOffA = (n2 - n1) / (1000 - vc);
        _nrmOffB = n1 - _nrmOffA * vc;
        if (_nrmOffA * 65537 + _nrmOffB != n3) { why = "normal stream offset is not linear in the vertex count"; return false; }
        if (posOff != 0) { why = $"position offset {posOff}"; return false; }
        if (_posStride % 4 != 0 || _nrmStride % 4 != 0 || _attrStride % 4 != 0 || _nrmOffB % 4 != 0 || _nrmOffA % 4 != 0
            || _colOff % 4 != 0 || _uvOff % 4 != 0 || _uv2Off % 4 != 0)
        { why = "unaligned layout"; return false; }
        if (_nrmStride != 4 && _nrmStride != 8) { why = $"normal stride {_nrmStride}"; return false; }
        if (_uvOff - _colOff != 4 || _uv2Off - _uvOff != 8 || _attrStride < _uv2Off + 8) { why = $"attribute layout col {_colOff} uv {_uvOff} uv2 {_uv2Off} stride {_attrStride}"; return false; }
        _nrmWords = _nrmStride / 4;

        int idx65535 = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(_format, 65535);
        int idx65536 = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(_format, 65536);
        int idx65537 = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(_format, 65537);
        int idxSmall = (int)RenderingServer.MeshSurfaceGetFormatIndexStride(_format, vc);
        if (idxSmall != 2 || idx65537 != 4) { why = $"index strides {idxSmall}/{idx65537}"; return false; }
        _index16Max = idx65536 == 2 ? 65536 : idx65535 == 2 ? 65535 : 0;
        if (_index16Max == 0) { why = "index stride rule"; return false; }

        // normal codes and the colour byte mapping, read from the engine's own bytes
        byte[] vdata = reference["vertex_data"].AsByteArray();
        byte[] adata = reference["attribute_data"].AsByteArray();
        var vu = MemoryMarshal.Cast<byte, uint>(vdata.AsSpan());
        int bv = 0;
        foreach (var c in chunks)
        {
            for (int i = 0; i < c.VertexCount; i++)
            {
                int a = (int)(c.PosNrm[i] >> 24);
                int w = (int)((_nrmOffB + _nrmOffA * vc) / 4) + (bv + i) * _nrmWords;
                NormalCodes[a * 2] = vu[w];
                if (_nrmWords == 2) NormalCodes[a * 2 + 1] = vu[w + 1];
            }
            bv += c.VertexCount;
        }
        _colorIdentity = true;
        bv = 0;
        foreach (var c in chunks)
        {
            for (int i = 0; i < c.VertexCount; i++)
            {
                uint src = c.Colors[i];
                int at = (bv + i) * _attrStride + _colOff;
                for (int k = 0; k < 4; k++)
                {
                    uint s = (src >> (8 * k)) & 255;
                    ColorLut[s] = adata[at + k];
                    if (adata[at + k] != s) _colorIdentity = false;
                }
            }
            bv += c.VertexCount;
        }

        _template = reference.Duplicate();
        FastPath = true;
        string? diff = Compare(reference, Encode(chunks, vc, ic, vs));
        ReleaseSurface();
        if (diff != null) { FastPath = false; why = diff; return false; }
        why = "";
        return true;
    }

    internal static ChunkMeshCopy MakeTestChunk(int chunkX, int colorBase)
    {
        var c = new ChunkMeshCopy(chunkX * VoxelVolume.ChunkSize, 0, 0);
        int n = 72;
        c.VertexCount = n;
        c.IndexCount = 108;
        c.PosNrm = new uint[n];
        c.Colors = new uint[n];
        c.Mat = new ushort[n];
        c.MatId = new byte[n];
        c.Indices = new int[108];
        c.MatTable = [new NVector3(0f, 0.85f, 0f), new NVector3(1.5f, 0.3f, 0.9f), new NVector3(0.25f, 0.55f, 0.1f)];
        c.MatCount = 3;
        int v = 0, k = 0;
        for (int axis = 0; axis < 6; axis++)
        {
            for (int q = 0; q < 3; q++)
            {
                int bx = 3 + q * 7 + axis, by = 2 + axis * 4, bz = 30 - q * 9;
                for (int corner = 0; corner < 4; corner++)
                {
                    int x = bx + (corner & 1) * 2, y = by + (corner >> 1), z = bz - corner;
                    c.PosNrm[v + corner] = (uint)x | (uint)y << 8 | (uint)z << 16 | (uint)axis << 24;
                    int ci = colorBase + v + corner; // colour bytes 4*ci .. 4*ci+3 (mod 256): covers all 256 values over 64 vertices
                    c.Colors[v + corner] = (uint)((4 * ci) & 255) | (uint)((4 * ci + 1) & 255) << 8 | (uint)((4 * ci + 2) & 255) << 16 | (uint)((4 * ci + 3) & 255) << 24;
                    c.Mat[v + corner] = (ushort)((q + axis) % 3);
                    c.MatId[v + corner] = (byte)(255 - (colorBase + v + corner) * 3 % 256); // covers many ids
                }
                c.Indices[k++] = v; c.Indices[k++] = v + 1; c.Indices[k++] = v + 2;
                c.Indices[k++] = v + 2; c.Indices[k++] = v + 1; c.Indices[k++] = v + 3;
                v += 4;
            }
        }
        c.MinX = 0; c.MinY = 0; c.MinZ = 0; c.MaxX = 32; c.MaxY = 32; c.MaxZ = 32;
        // exact bounds, as CopyFrom computes them
        c.MinX = c.MinY = c.MinZ = int.MaxValue; c.MaxX = c.MaxY = c.MaxZ = int.MinValue;
        for (int i = 0; i < n; i++)
        {
            int x = (int)(c.PosNrm[i] & 255), y = (int)((c.PosNrm[i] >> 8) & 255), z = (int)((c.PosNrm[i] >> 16) & 255);
            c.MinX = Math.Min(c.MinX, x); c.MaxX = Math.Max(c.MaxX, x);
            c.MinY = Math.Min(c.MinY, y); c.MaxY = Math.Max(c.MaxY, y);
            c.MinZ = Math.Min(c.MinZ, z); c.MaxZ = Math.Max(c.MaxZ, z);
        }
        return c;
    }

    /// <summary>Uploads arrays into a scratch mesh and returns the server's surface dictionary (waits for the render thread).</summary>
    internal static Godot.Collections.Dictionary ReadBack(Godot.Collections.Array arrays)
    {
        Rid mesh = RenderingServer.MeshCreate();
        try
        {
            RenderingServer.MeshAddSurfaceFromArrays(mesh, RenderingServer.PrimitiveType.Triangles, arrays);
            return RenderingServer.MeshGetSurface(mesh, 0);
        }
        finally { RenderingServer.FreeRid(mesh); }
    }

    /// <summary>Measurement hooks (docs/streaming-rootcause.md): compare bounds as before the flat-region fix (relative tolerance), and
    /// switch the direct encoding off at the first rebuild (what that bug did when one of the first verified regions was flat).</summary>
    internal static bool DebugStrictAabb, DebugArrayPathOnly, DebugShadowCopy;
    private static byte[] _shadowV = [], _shadowA = [], _shadowI = [];

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void ShadowAdd<T>(ReadOnlySpan<T> src, T add, Span<T> dst) where T : unmanaged, System.Numerics.INumber<T>
    {
        int i = 0, w = System.Numerics.Vector<T>.Count;
        var va = new System.Numerics.Vector<T>(add);
        for (; i <= src.Length - w; i += w) (new System.Numerics.Vector<T>(src.Slice(i)) + va).CopyTo(dst.Slice(i));
        for (; i < src.Length; i++) dst[i] = src[i] + add;
    }

    private static bool Near(GVector3 a, GVector3 b) => MathF.Abs(a.X - b.X) < 1e-4f && MathF.Abs(a.Y - b.Y) < 1e-4f && MathF.Abs(a.Z - b.Z) < 1e-4f;

    internal static string? Compare(Godot.Collections.Dictionary a, Godot.Collections.Dictionary b)
    {
        if (a["format"].AsInt64() != b["format"].AsInt64()) return $"format {a["format"]} vs {b["format"]}";
        if (a["vertex_count"].AsInt32() != b["vertex_count"].AsInt32()) return "vertex count";
        if (a["index_count"].AsInt32() != b["index_count"].AsInt32()) return "index count";
        foreach (string key in new[] { "vertex_data", "attribute_data", "index_data" })
        {
            byte[] x = a[key].AsByteArray(), y = b[key].AsByteArray();
            if (x.Length != y.Length) return $"{key} length {x.Length} vs {y.Length}";
            for (int i = 0; i < x.Length; i++)
                if (x[i] != y[i]) return $"{key} byte {i}: {x[i]} vs {y[i]}";
        }
        Aabb ba = a["aabb"].AsAabb(), bb = b["aabb"].AsAabb();
        // absolute tolerance: the engine pads a flat (zero-thickness) region by 1e-5, which IsEqualApprox rejects against 0
        if (DebugStrictAabb ? !ba.Position.IsEqualApprox(bb.Position) || !ba.Size.IsEqualApprox(bb.Size)
                            : !Near(ba.Position, bb.Position) || !Near(ba.Size, bb.Size)) return $"aabb {ba} vs {bb}";
        return null;
    }
}
