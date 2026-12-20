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

    /// <summary>Scratch only (opt-in collision split): per collision quad (6 vertices) the index of its sub-cell.</summary>
    public byte[] CollisionQuadCells = [];
    /// <summary>Sub-cells per chunk edge the collision triangles were grouped for; 1 = not split (default). When above 1,
    /// <see cref="CollisionTris"/> is ordered by sub-cell (index x + n*(y + n*z)), <see cref="CollisionCellEnds"/> holds the
    /// exclusive end (in vertices) of each cell's run, and no collision quad crosses a cell boundary.</summary>
    public int CollisionSplit = 1;
    /// <summary>With <see cref="CollisionSplit"/> above 1: exclusive end of each cell's vertex run (length split^3).</summary>
    public int[] CollisionCellEnds = [];

    /// <summary>Grows <see cref="CollisionQuadCells"/> to hold at least <paramref name="quads"/> entries, keeping contents.</summary>
    public void EnsureCollisionCellCapacity(int quads)
    {
        if (CollisionQuadCells.Length >= quads) return;
        Array.Resize(ref CollisionQuadCells, Math.Max(quads, Math.Max(64, CollisionQuadCells.Length * 2)));
    }

    /// <summary>Copies the collision vertices of a build made with a collision split of <paramref name="split"/> into
    /// <paramref name="dest"/>, grouped by sub-cell (stable within a cell), and fills its <see cref="CollisionCellEnds"/>
    /// and <see cref="CollisionSplit"/>.</summary>
    public void CopyCollisionGrouped(MeshData dest, int split)
    {
        int cells = split * split * split;
        if (dest.CollisionCellEnds.Length != cells) dest.CollisionCellEnds = new int[cells];
        var ends = dest.CollisionCellEnds;
        Array.Clear(ends);
        int quads = CollisionVertexCount / 6;
        for (int q = 0; q < quads; q++) ends[CollisionQuadCells[q]] += 6;
        int sum = 0;
        for (int c = 0; c < cells; c++) { int k = ends[c]; ends[c] = sum; sum += k; } // run starts for now
        for (int q = 0; q < quads; q++)
        {
            int c = CollisionQuadCells[q];
            CollisionTris.AsSpan(q * 6, 6).CopyTo(dest.CollisionTris.AsSpan(ends[c], 6));
            ends[c] += 6; // ends up as the run end
        }
        dest.CollisionSplit = split;
    }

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

    /// <summary>Opt-in (<see cref="MeshScheduler.GeometryHash"/>): 64-bit hash of everything that is drawn except the occupancy (vertex data and indices); two results with the same hash draw the same geometry. Valid when <see cref="HasGeometryHash"/>.</summary>
    public ulong GeometryHash;
    /// <summary>True when <see cref="GeometryHash"/> belongs to this result.</summary>
    public bool HasGeometryHash;

    /// <summary>Computes <see cref="GeometryHash"/> over the vertex arrays and indices (about 0.1 ns per byte).</summary>
    public void ComputeGeometryHash()
    {
        int n = VertexCount, ni = IndexCount;
        ulong h = 0x9E3779B97F4A7C15UL ^ ((ulong)n << 32 | (uint)ni);
        h = HashBytes(h, System.Runtime.InteropServices.MemoryMarshal.AsBytes(Positions.AsSpan(0, n)));
        h = HashBytes(h, System.Runtime.InteropServices.MemoryMarshal.AsBytes(Colors.AsSpan(0, n)));
        h = HashBytes(h, System.Runtime.InteropServices.MemoryMarshal.AsBytes(Params.AsSpan(0, n)));
        h = HashBytes(h, System.Runtime.InteropServices.MemoryMarshal.AsBytes(Metallic.AsSpan(0, n)));
        h = HashBytes(h, System.Runtime.InteropServices.MemoryMarshal.AsBytes(Indices.AsSpan(0, ni)));
        GeometryHash = h;
        HasGeometryHash = true;
    }

    private static ulong HashBytes(ulong h, ReadOnlySpan<byte> b)
    {
        var w = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(b);
        for (int i = 0; i < w.Length; i++) h = (h ^ w[i]) * 0xFF51AFD7ED558CCDUL + (h >> 29);
        for (int i = w.Length * 8; i < b.Length; i++) h = (h ^ b[i]) * 0x100000001B3UL;
        return h ^ (h >> 32);
    }

    // ---- Packed render form (opt-in, see MeshScheduler.PackRender). Everything below is filled by PackRender and
    // ignored by every other consumer; the arrays above are filled as always.

    /// <summary>True when the packed fields below belong to this result (<see cref="PackRender"/> ran for it).</summary>
    public bool HasPacked;
    /// <summary>Voxel edge the packed form was computed with.</summary>
    public float PackedVoxelSize;
    /// <summary>Per vertex: x | y &lt;&lt; 8 | z &lt;&lt; 16 | axis &lt;&lt; 24; x, y, z are whole voxels (0..255) and
    /// axis 0..5 = +X, -X, +Y, -Y, +Z, -Z. Longer than <see cref="VertexCount"/> is possible; use the count.</summary>
    public uint[]? PackedPosNrm;
    /// <summary>Per vertex: index into <see cref="PackedMatTable"/>.</summary>
    public ushort[]? PackedMat;
    /// <summary>Distinct (emission, roughness, metallic) triples of the result, in first-use order.</summary>
    public Vector3[] PackedMatTable = new Vector3[4];
    /// <summary>Valid entries in <see cref="PackedMatTable"/>.</summary>
    public int PackedMatCount;
    /// <summary>Bounds of the vertices in whole voxels, relative to the min corner of the meshed box.</summary>
    public int PackedMinX, PackedMinY, PackedMinZ, PackedMaxX, PackedMaxY, PackedMaxZ;
    /// <summary>True when a vertex was not on the voxel grid (or outside 0..255) and was snapped.</summary>
    public bool PackedOffGrid;

    /// <summary>
    /// Opt-in (see <see cref="MeshScheduler.Connectivity"/>): the chunk's face-to-face connectivity, 15 bits, see
    /// <see cref="ChunkConnectivity"/>. Valid only when <see cref="HasConnectivity"/> is true; it is filled for empty results too
    /// (a chunk with no visible faces can still be solid or open).
    /// </summary>
    public ushort Connectivity = ChunkConnectivity.AllConnected;
    /// <summary>True when <see cref="Connectivity"/> belongs to this result.</summary>
    public bool HasConnectivity;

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
        CollisionSplit = 1;
        HasOccupancy = false;
        HasGeometryHash = false;
        HasPacked = false;
        HasConnectivity = false;
        Connectivity = ChunkConnectivity.AllConnected;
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

    /// <summary>
    /// Fills the packed render form (<see cref="PackedPosNrm"/> and the other Packed fields) from the vertex arrays:
    /// positions rounded to whole voxels, the normal reduced to one of six axes, material parameters deduplicated
    /// into a small table, and the vertex bounds. Reuses the packed arrays when they fit (not more than about twice
    /// as big as needed), otherwise allocates new ones. Safe on any thread that owns this instance.
    /// </summary>
    /// <param name="voxelSize">Voxel edge in metres, the value the mesh was built with.</param>
    public void PackRender(float voxelSize)
    {
        int n = VertexCount;
        if (PackedPosNrm == null || PackedPosNrm.Length < n || PackedPosNrm.Length > 2 * n + 256)
            PackedPosNrm = new uint[n + (n >> 3) + 16];
        if (PackedMat == null || PackedMat.Length < n || PackedMat.Length > 2 * n + 256)
            PackedMat = new ushort[n + (n >> 3) + 16];
        PackedMatCount = 0;
        PackedVoxelSize = voxelSize;

        float inv = 1f / voxelSize;
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        var pos = Positions;
        var nrm = Normals;
        var par = Params;
        var met = Metallic;
        var pn = PackedPosNrm;
        var mat = PackedMat;
        float lastE = float.NaN, lastR = float.NaN, lastM = float.NaN;
        int lastIdx = 0;
        bool bad = false;
        for (int i = 0; i < n; i++)
        {
            Vector3 p = pos[i];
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

            Vector3 q = nrm[i];
            uint axis = q.X > 0.5f ? 0u : q.X < -0.5f ? 1u : q.Y > 0.5f ? 2u : q.Y < -0.5f ? 3u : q.Z > 0.5f ? 4u : 5u;
            pn[i] = (uint)x | (uint)y << 8 | (uint)z << 16 | axis << 24;

            float e = par[i].X, r = par[i].Y, m = met[i];
            if (e != lastE || r != lastR || m != lastM)
            {
                lastIdx = FindOrAddMaterial(e, r, m);
                lastE = e; lastR = r; lastM = m;
            }
            mat[i] = (ushort)lastIdx;
        }
        PackedMinX = minX; PackedMinY = minY; PackedMinZ = minZ; PackedMaxX = maxX; PackedMaxY = maxY; PackedMaxZ = maxZ;
        PackedOffGrid = bad;
        HasPacked = true;
    }

    private int FindOrAddMaterial(float e, float r, float m)
    {
        var t = PackedMatTable;
        for (int i = 0; i < PackedMatCount; i++)
            if (t[i].X == e && t[i].Y == r && t[i].Z == m) return i;
        if (PackedMatCount == t.Length) Array.Resize(ref PackedMatTable, t.Length * 2);
        PackedMatTable[PackedMatCount] = new Vector3(e, r, m);
        return PackedMatCount++;
    }
}
