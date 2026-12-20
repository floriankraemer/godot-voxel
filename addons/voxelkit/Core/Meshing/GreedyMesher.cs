using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace VoxelKit;

/// <summary>
/// Turns a box of voxels into merged quads with baked ambient occlusion.
///
/// Ambient occlusion: each face corner gets a level 0 to 3 from the three voxels that touch it in the layer in front
/// of the face (two sides and the diagonal; both sides solid gives 0). The level is stored in the alpha byte of
/// <see cref="MeshData.Colors"/> as 102, 153, 204 or 255 (see <see cref="AoLevelToByte"/>), so alpha / 255 is the
/// factor to multiply the albedo with.
///
/// How it works: the box is cut into tiles of at most 32 cubed. Per tile the mesher keeps a private copy of the ids
/// and one 64-bit solidity mask per row of voxels along x, including a 1-voxel border. Faces are found with bit
/// operations on those masks, grouped into 2D bit planes per direction and layer, and each plane is merged greedily.
/// Quads do not merge across tile boundaries.
/// </summary>
public static class GreedyMesher
{
    [ThreadStatic] private static MesherContext? t_context;

    /// <summary>The <see cref="MeshData.Colors"/> alpha byte for an ambient occlusion level (0 = darkest corner,
    /// 3 = open).</summary>
    public static byte AoLevelToByte(int level) => MesherContext.AoBytes[level & 3];

    /// <summary>
    /// Meshes the voxels in [min, min + size) of <paramref name="src"/>.
    ///
    /// Faces are emitted between a solid voxel and an empty one. Voxels just outside the box are read through
    /// <paramref name="src"/> (a 1-voxel border, for face culling and AO); anything outside <paramref name="src"/>
    /// itself counts as empty, so a grid's outer shell is always meshed.
    /// Render quads merge only when material and all four corner AO values match; the quad diagonal is flipped by AO to
    /// avoid the anisotropy artefact. With <paramref name="withCollision"/> a second merge that ignores material and AO
    /// fills <see cref="MeshData.CollisionTris"/>.
    ///
    /// <paramref name="output"/> is cleared first, then filled; see <see cref="MeshData"/> for space, winding and
    /// packing. No allocation happens beyond growing the output arrays (and one scratch block per thread, on that
    /// thread's first call).
    /// Threading: safe to call from several threads at once as long as each call has its own <paramref name="output"/>.
    /// For a <see cref="VoxelGrid"/> the caller must not write to the grid during the call. A <see cref="VoxelVolume"/>
    /// may be written by its writer thread during the call; the result may then mix old and new voxels (the
    /// <see cref="MeshScheduler"/> detects that and meshes again; a direct caller has to do the same).
    /// </summary>
    /// <param name="src">Voxel source.</param>
    /// <param name="min">Low corner of the box to mesh, in voxels.</param>
    /// <param name="size">Extent of the box in voxels (32 cubed for a chunk; a whole grid's Size for a model part).</param>
    /// <param name="pal">Palette used for colour, emission, roughness and metallic.</param>
    /// <param name="voxelSize">Voxel edge in metres.</param>
    /// <param name="output">Receives the mesh.</param>
    /// <param name="withCollision">Also build collision triangles.</param>
    /// <param name="bakeAo">True (default): bake ambient occlusion into the vertex colours and merge only faces with
    /// equal AO. False: every vertex gets AO 255 (open) and faces merge by material alone, which gives fewer quads; the
    /// renderer then has to compute AO itself (the shader-AO mode, see <see cref="MeshScheduler"/>).</param>
    /// <param name="collisionSplit">1 (default) = one collision triangle list. 2 or 4: collision quads are merged within cells of 32/n voxels of a 32-voxel box (use size 32 per axis) and each quad records its cell in <see cref="MeshData.CollisionQuadCells"/>; see <see cref="MeshData.CopyCollisionGrouped"/>.</param>
    public static void Build(IVoxelAccess src, Int3 min, Int3 size, VoxelPalette pal, float voxelSize, MeshData output, bool withCollision,
        bool bakeAo = true, int collisionSplit = 1)
        => BuildCore(src, min, size, pal, voxelSize, output, withCollision, BoxFaces.None, bakeAo, collisionSplit);

    /// <summary>
    /// As <see cref="Build(IVoxelAccess, Int3, Int3, VoxelPalette, float, MeshData, bool, bool, int)"/>, but with a
    /// separate cull context and AO context at the box boundary.
    ///
    /// For every face in <paramref name="closedFaces"/>, voxels just outside that side of the box count as empty for
    /// <b>face culling</b>: solid voxels on the box edge get a closing wall toward the outside, so the box mesh is closed there.
    /// <b>Ambient occlusion</b> (baked) keeps reading the real voxels of <paramref name="src"/> outside the box, so a wall
    /// face (and its neighbours) get the AO a seamless larger mesh would give. Faces not in the mask behave exactly as in
    /// the plain overload. With <see cref="BoxFaces.None"/> the output is byte-identical to the plain overload.
    /// Boundary walls are included in <see cref="MeshData.CollisionTris"/> (collision follows the culling context).
    /// A side of the box that lies outside <paramref name="src"/> is empty anyway and meshed as always.
    /// This method does not produce <see cref="MeshData.Occupancy"/> (only <see cref="MeshScheduler"/> does; there the
    /// equivalent is <see cref="IChunkSource.OpenFacesAoSplit"/>, where the occupancy follows the AO context).
    /// Cost: only tiles touching a closed side pay (one copy of the 34 x 34 solidity masks); thread-safety as the plain overload.
    /// </summary>
    /// <param name="closedFaces">Box sides that get closing walls (flags; <see cref="BoxFaces.All"/> for a closed box).</param>
    public static void Build(IVoxelAccess src, Int3 min, Int3 size, VoxelPalette pal, float voxelSize, MeshData output, bool withCollision,
        BoxFaces closedFaces, bool bakeAo = true, int collisionSplit = 1)
        => BuildCore(src, min, size, pal, voxelSize, output, withCollision, closedFaces, bakeAo, collisionSplit);

    private static void BuildCore(IVoxelAccess src, Int3 min, Int3 size, VoxelPalette pal, float voxelSize, MeshData output, bool withCollision,
        BoxFaces closedFaces, bool bakeAo, int collisionSplit)
    {
        uint closed = (uint)closedFaces & 63u;
        ArgumentNullException.ThrowIfNull(src);
        ArgumentNullException.ThrowIfNull(pal);
        ArgumentNullException.ThrowIfNull(output);
        output.Clear();

        // Only the part of the box that lies inside the source can hold voxels.
        Int3 srcSize = src.Size;
        int x0 = Math.Max(min.X, 0), y0 = Math.Max(min.Y, 0), z0 = Math.Max(min.Z, 0);
        int x1 = (int)Math.Min((long)min.X + size.X, srcSize.X);
        int y1 = (int)Math.Min((long)min.Y + size.Y, srcSize.Y);
        int z1 = (int)Math.Min((long)min.Z + size.Z, srcSize.Z);
        if (x0 >= x1 || y0 >= y1 || z0 >= z1) return;

        MesherContext ctx = t_context ??= new MesherContext();
        VoxelGrid? grid = src as VoxelGrid;
        VoxelVolume? volume = src as VoxelVolume;
        const int T = MesherContext.Tile;
        bool chunkAligned = volume != null && ((x0 | y0 | z0) & (T - 1)) == 0;

        for (int tz = z0; tz < z1; tz += T)
        {
            int sz = Math.Min(T, z1 - tz);
            for (int ty = y0; ty < y1; ty += T)
            {
                int sy = Math.Min(T, y1 - ty);
                for (int tx = x0; tx < x1; tx += T)
                {
                    int sx = Math.Min(T, x1 - tx);
                    uint open = 0;
                    if (closed != 0)
                    {
                        if (tx + sx == x1) open |= closed & 1;
                        if (tx == x0) open |= closed & 2;
                        if (ty + sy == y1) open |= closed & 4;
                        if (ty == y0) open |= closed & 8;
                        if (tz + sz == z1) open |= closed & 16;
                        if (tz == z0) open |= closed & 32;
                    }
                    bool anySolid;
                    if (grid != null)
                    {
                        anySolid = ctx.LoadGrid(grid, tx, ty, tz, sx, sy, sz);
                        if (open != 0 && anySolid) ctx.CloseBorder(open);
                    }
                    else if (chunkAligned && sx == T && sy == T && sz == T)
                        anySolid = ctx.LoadChunk(new VolumeChunkSource(volume!, open == 0 ? 0u : open | IChunkSource.OpenFacesAoSplit), new Int3(tx >> 5, ty >> 5, tz >> 5));
                    else
                    {
                        anySolid = ctx.LoadGeneric(src, tx, ty, tz, sx, sy, sz);
                        if (open != 0 && anySolid) ctx.CloseBorder(open);
                    }

                    if (anySolid && ctx.BuildFaces())
                        ctx.Emit(pal, voxelSize, output, withCollision, tx - min.X, ty - min.Y, tz - min.Z, bakeAo, collisionSplit);
                }
            }
        }
    }
}

/// <summary>
/// Scratch memory and the three steps of meshing one tile of at most 32 cubed voxels: load (private copy of ids and
/// padded solidity masks), <see cref="BuildFaces"/> (face bit planes), <see cref="Emit"/> (greedy merge and output).
/// One instance per thread; about 70 KB, allocated once on the pinned heap.
/// Everything after a load works on the private copy only, so the result is a pure function of what was loaded.
/// </summary>
internal sealed unsafe class MesherContext
{
    internal const int Tile = 32;
    private const int Pad = Tile + 2;              // padded rows per axis
    private const int PlaneWords = Tile * Tile;    // one uint per row, 32 rows per layer, 32 layers
    private const ulong AllInner = 0x1_FFFF_FFFEUL; // bits 1..32
    private const int MaxRowQuads = Tile;          // a row of 32 faces yields at most 32 quads

    /// <summary>Alpha byte per AO level 0..3.</summary>
    internal static ReadOnlySpan<byte> AoBytes => [102, 153, 204, 255];

    // Pinned arrays, addressed through the raw pointers below. The array fields keep them alive.
    private readonly byte[] _idsArray;
    private readonly ulong[] _solidArray, _solidAoArray;
    private readonly uint[] _facesArray;
    private readonly ushort[] _keysArray;
    private readonly byte[] _aoLutArray;

    /// <summary>Material ids of the tile, index = x | y &lt;&lt; 5 | z &lt;&lt; 10. Only rows that hold a solid voxel are valid.</summary>
    private readonly byte* _ids;
    /// <summary>Solidity per row along x: index = (y + 1) + 34 * (z + 1), bit (x + 1), for x, y, z from -1 to size.</summary>
    private readonly ulong* _solid;
    /// <summary>Solidity as AO and the occupancy copy see it: the same array as <see cref="_solid"/>, or a copy with another border (<see cref="IChunkSource.OpenFacesAoSplit"/>).</summary>
    private ulong* _aoSolid;
    private readonly ulong* _solidAo;
    /// <summary>Face bit planes, six directions (+X, -X, +Y, -Y, +Z, -Z) of 32 layers of 32 rows.
    /// X: [x][z] bits y. Y: [y][z] bits x. Z: [z][y] bits x.</summary>
    private readonly uint* _faces;
    /// <summary>Merge key per face of the layer being merged: material | packed AO &lt;&lt; 8, index = u + 32 * v.</summary>
    private readonly ushort* _keys;
    /// <summary>9-bit neighbourhood (bit = (du + 1) + 3 * (dv + 1)) to four packed 2-bit AO levels (corner i at bits 2i).</summary>
    private readonly byte* _aoLut;

    private int _sx, _sy, _sz;

    /// <summary>Solid voxel count of the centre chunk as <see cref="LoadChunk"/> saw it (for <see cref="ComputeConnectivity"/>).</summary>
    internal int LastCentreSolid;
    private uint _layers0, _layers1, _layers2, _layers3, _layers4, _layers5; // layers with faces, per direction
    private bool _facesDirty;

    internal MesherContext()
    {
        _idsArray = GC.AllocateUninitializedArray<byte>(Tile * Tile * Tile, pinned: true);
        _solidArray = GC.AllocateArray<ulong>(Pad * Pad, pinned: true);
        _solidAoArray = GC.AllocateArray<ulong>(Pad * Pad, pinned: true);
        _facesArray = GC.AllocateArray<uint>(6 * PlaneWords, pinned: true);
        _keysArray = GC.AllocateArray<ushort>(Tile * Tile, pinned: true);
        _aoLutArray = GC.AllocateArray<byte>(512, pinned: true);
        _ids = (byte*)Unsafe.AsPointer(ref _idsArray[0]);
        _solid = (ulong*)Unsafe.AsPointer(ref _solidArray[0]);
        _solidAo = (ulong*)Unsafe.AsPointer(ref _solidAoArray[0]);
        _aoSolid = _solid;
        _faces = (uint*)Unsafe.AsPointer(ref _facesArray[0]);
        _keys = (ushort*)Unsafe.AsPointer(ref _keysArray[0]);
        _aoLut = (byte*)Unsafe.AsPointer(ref _aoLutArray[0]);

        // Corner order: c0 = (u0, v0), c1 = (u1, v0), c2 = (u1, v1), c3 = (u0, v1).
        ReadOnlySpan<int> cu = [-1, 1, 1, -1];
        ReadOnlySpan<int> cv = [-1, -1, 1, 1];
        for (int p = 0; p < 512; p++)
        {
            int packed = 0;
            for (int c = 0; c < 4; c++)
            {
                int side1 = (p >> ((cu[c] + 1) + 3)) & 1;
                int side2 = (p >> (1 + 3 * (cv[c] + 1))) & 1;
                int corner = (p >> ((cu[c] + 1) + 3 * (cv[c] + 1))) & 1;
                int level = (side1 & side2) != 0 ? 0 : 3 - (side1 + side2 + corner);
                packed |= level << (2 * c);
            }
            _aoLut[p] = (byte)packed;
        }
    }

    // ================================================================ connectivity

    /// <summary>
    /// Face-to-face connectivity (see <see cref="ChunkConnectivity"/>) of the chunk last loaded with
    /// <see cref="LoadChunk"/>, from the same private copy the mesh is built from. Valid whatever LoadChunk returned.
    /// </summary>
    internal ushort ComputeConnectivity()
    {
        if (LastCentreSolid == 0) return ChunkConnectivity.AllConnected;
        if (LastCentreSolid == VoxelVolume.ChunkVolume) return ChunkConnectivity.None;
        var sc = ChunkConnectivity.RentScratch();
        var open = sc.Open;
        for (int z = 0; z < Tile; z++)
        {
            ulong* row = _solid + (z + 1) * Pad + 1;
            for (int y = 0; y < Tile; y++)
                open[y | (z << 5)] = ~(uint)(row[y] >> 1);
        }
        return sc.Run();
    }

    // ================================================================ load

    /// <summary>
    /// Loads one whole chunk of a chunk source with its border. Returns false when the chunk cannot produce a face (no
    /// solid voxel, or completely solid and walled in by solid voxels on all six sides); nothing is copied then and
    /// the scratch state is undefined.
    /// Reads the live volume without a lock: the caller brackets the call with the chunk's version (see
    /// <see cref="VoxelVolume"/>) when the writer may be active. Never reads outside an array, whatever the writer does.
    ///
    /// The early exits use solid counts, which the writer updates just after the voxel itself. For the centre chunk
    /// that moment lies inside the write window of its own version. For a neighbour, a count that still says "full"
    /// while one of its voxels is already cleared is wrong for us only if that voxel is in our border, and then our
    /// version is in a write window as well. So a caller that checks the version never acts on a stale count.
    /// </summary>
    internal bool LoadChunk<TSrc>(TSrc vol, Int3 chunk) where TSrc : IChunkSource
    {
        int cx = chunk.X, cy = chunk.Y, cz = chunk.Z;
        _sx = _sy = _sz = Tile;
        byte[]? centre = vol.ChunkRaw(chunk, out byte centreId, out int centreSolid);
        LastCentreSolid = centreSolid;
        if (centreSolid == 0) return false;
        uint openAll = vol.OpenFaces(chunk);
        uint open = openAll & 63;
        if (centreSolid == VoxelVolume.ChunkVolume && open == 0 &&
            FacingLayerSolid(vol, new Int3(cx - 1, cy, cz), 0, Tile - 1) && FacingLayerSolid(vol, new Int3(cx + 1, cy, cz), 0, 0) &&
            FacingLayerSolid(vol, new Int3(cx, cy - 1, cz), 1, Tile - 1) && FacingLayerSolid(vol, new Int3(cx, cy + 1, cz), 1, 0) &&
            FacingLayerSolid(vol, new Int3(cx, cy, cz - 1), 2, Tile - 1) && FacingLayerSolid(vol, new Int3(cx, cy, cz + 1), 2, 0))
            return false;

        if (centre == null) new Span<byte>(_ids, Tile * Tile * Tile).Fill(centreId);
        else centre.AsSpan(0, Tile * Tile * Tile).CopyTo(new Span<byte>(_ids, Tile * Tile * Tile));

        for (int dz = -1; dz <= 1; dz++)
        for (int dy = -1; dy <= 1; dy++)
        {
            byte[]? left = vol.ChunkRaw(new Int3(cx - 1, cy + dy, cz + dz), out byte leftId, out _);
            byte[]? right = vol.ChunkRaw(new Int3(cx + 1, cy + dy, cz + dz), out byte rightId, out _);
            if (dy == 0 && dz == 0)
            {
                // The centre rows come from the private copy, so masks and ids always agree.
                LoadRows(_ids, 1, left, leftId, right, rightId, 0, 0);
            }
            else
            {
                byte[]? mid = vol.ChunkRaw(new Int3(cx, cy + dy, cz + dz), out byte midId, out _);
                fixed (byte* pm = mid)
                    LoadRows(pm, midId, left, leftId, right, rightId, dy, dz);
            }
        }
        _aoSolid = _solid;
        if ((openAll & IChunkSource.OpenFacesAoSplit) != 0)
        {
            // walls and AO read different borders: AO and occupancy keep the real neighbours except on the faces in bits 8..13
            uint aoOpen = (openAll >> 8) & 63;
            if (aoOpen != open)
            {
                new ReadOnlySpan<ulong>(_solid, Pad * Pad).CopyTo(new Span<ulong>(_solidAo, Pad * Pad));
                if (aoOpen != 0) ClearBorder(_solidAo, aoOpen);
                _aoSolid = _solidAo;
                if (open != 0) ClearBorder(_solid, open);
                return true;
            }
        }
        if (open != 0) ClearBorder(_solid, open);
        return true;
    }

    /// <summary>After a grid/generic load of the current tile: makes the walls' border empty on the sides in <paramref name="open"/>
    /// (bit 0 +X, 1 -X, 2 +Y, 3 -Y, 4 +Z, 5 -Z) while AO keeps the loaded border (private copy in <c>_solidAo</c>).</summary>
    internal void CloseBorder(uint open)
    {
        new ReadOnlySpan<ulong>(_solid, Pad * Pad).CopyTo(new Span<ulong>(_solidAo, Pad * Pad));
        _aoSolid = _solidAo;
        if ((open & 3) != 0)
        {
            ulong keep = ~(((open & 1) != 0 ? 1UL << (_sx + 1) : 0UL) | ((open & 2) != 0 ? 1UL : 0UL));
            for (int i = 0; i < Pad * Pad; i++) _solid[i] &= keep;
        }
        for (int pz = 0; pz < Pad; pz++)
        {
            if ((open & 4) != 0) _solid[pz * Pad + _sy + 1] = 0;
            if ((open & 8) != 0) _solid[pz * Pad] = 0;
        }
        if ((open & 16) != 0) new Span<ulong>(_solid + (_sz + 1) * Pad, Pad).Clear();
        if ((open & 32) != 0) new Span<ulong>(_solid, Pad).Clear();
    }

    /// <summary>Makes the 1-voxel border on the faces in <paramref name="open"/> (<see cref="IChunkSource.OpenFaces"/>) empty, so the
    /// chunk's own voxels there get faces toward it.</summary>
    private static void ClearBorder(ulong* solid, uint open)
    {
        if ((open & 3) != 0)
        {
            ulong keep = ~(((open & 1) != 0 ? 1UL << (Tile + 1) : 0UL) | ((open & 2) != 0 ? 1UL : 0UL));
            for (int i = 0; i < Pad * Pad; i++) solid[i] &= keep;
        }
        for (int pz = 0; pz < Pad; pz++)
        {
            if ((open & 4) != 0) solid[pz * Pad + Pad - 1] = 0;
            if ((open & 8) != 0) solid[pz * Pad] = 0;
        }
        if ((open & 16) != 0) new Span<ulong>(solid + (Pad - 1) * Pad, Pad).Clear();
        if ((open & 32) != 0) new Span<ulong>(solid, Pad).Clear();
    }

    /// <summary>True when the chunk exists and its 32 x 32 layer at local coordinate <paramref name="layer"/> on
    /// <paramref name="axis"/> holds no empty voxel.</summary>
    private static bool FacingLayerSolid<TSrc>(TSrc vol, Int3 chunk, int axis, int layer) where TSrc : IChunkSource
    {
        byte[]? arr = vol.ChunkRaw(chunk, out byte id, out int solid);
        if (arr == null) return id != 0; // uniform, or outside the volume (empty)
        if (solid == VoxelVolume.ChunkVolume) return true;
        if (solid < Tile * Tile) return false;
        fixed (byte* p = arr)
        {
            if (axis == 2)
                return new ReadOnlySpan<byte>(p + (layer << 10), Tile * Tile).IndexOf((byte)0) < 0;
            if (axis == 1)
            {
                for (int z = 0; z < Tile; z++)
                    if (Mask32(p + ((layer << 5) | (z << 10))) != 0xFFFFFFFFu) return false;
                return true;
            }
            for (int row = 0; row < Tile * Tile; row++)
                if (p[layer | (row << 5)] == 0) return false;
            return true;
        }
    }

    /// <summary>Fills the padded rows that come from the chunk column (dy, dz): 32 x 32 rows for the centre, 32 for a
    /// face neighbour, 1 for an edge neighbour. Each row takes 32 bits from the middle chunk and one bit each from the
    /// chunks to its left and right.</summary>
    private void LoadRows(byte* mid, byte midId, byte[]? left, byte leftId, byte[]? right, byte rightId, int dy, int dz)
    {
        int py0 = dy < 0 ? 0 : dy > 0 ? Pad - 1 : 1, py1 = dy < 0 ? 0 : dy > 0 ? Pad - 1 : Tile;
        int pz0 = dz < 0 ? 0 : dz > 0 ? Pad - 1 : 1, pz1 = dz < 0 ? 0 : dz > 0 ? Pad - 1 : Tile;
        ulong constant = 0;
        if (mid == null && midId != 0) constant |= AllInner;
        if (left == null && leftId != 0) constant |= 1UL;
        if (right == null && rightId != 0) constant |= 1UL << (Tile + 1);

        fixed (byte* pl = left, pr = right)
        {
            for (int pz = pz0; pz <= pz1; pz++)
            {
                int lz = (pz - 1) & 31;
                ulong* srow = _solid + pz * Pad;
                for (int py = py0; py <= py1; py++)
                {
                    int rowStart = (((py - 1) & 31) << 5) | (lz << 10);
                    ulong m = constant;
                    if (mid != null) m |= (ulong)Mask32(mid + rowStart) << 1;
                    if (pl != null && pl[rowStart + 31] != 0) m |= 1UL;
                    if (pr != null && pr[rowStart] != 0) m |= 1UL << (Tile + 1);
                    srow[py] = m;
                }
            }
        }
    }

    /// <summary>Loads the tile [x0, x0 + sx) x ... of a grid with its border. Returns false when the tile holds no
    /// solid voxel.</summary>
    internal bool LoadGrid(VoxelGrid g, int x0, int y0, int z0, int sx, int sy, int sz)
    {
        _sx = sx; _sy = sy; _sz = sz;
        _aoSolid = _solid;
        Int3 gs = g.Size;
        int gx = gs.X, gy = gs.Y, gz = gs.Z;
        int rx0 = Math.Max(x0 - 1, 0), rx1 = Math.Min(x0 + sx + 1, gx);
        int count = rx1 - rx0;
        int shift = rx0 - (x0 - 1);
        ulong inner = ((1UL << sx) - 1) << 1;
        ulong any = 0;

        fixed (byte* data = g.Data)
        {
            byte* end = data + g.Data.Length;
            for (int pz = 0; pz <= sz + 1; pz++)
            {
                int z = z0 + pz - 1;
                ulong* srow = _solid + pz * Pad;
                if ((uint)z >= (uint)gz)
                {
                    for (int py = 0; py <= sy + 1; py++) srow[py] = 0;
                    continue;
                }
                bool zInner = pz >= 1 && pz <= sz;
                for (int py = 0; py <= sy + 1; py++)
                {
                    int y = y0 + py - 1;
                    if ((uint)y >= (uint)gy)
                    {
                        srow[py] = 0;
                        continue;
                    }
                    byte* row = data + (gx * (y + gy * z));
                    ulong m = MaskN(row + rx0, count, end - (row + rx0)) << shift;
                    srow[py] = m;
                    if (zInner && py >= 1 && py <= sy && (m & inner) != 0)
                    {
                        any = 1;
                        byte* dst = _ids + (((py - 1) << 5) | ((pz - 1) << 10));
                        // A row of the private copy always has 32 bytes, so a full-width copy is fine when the
                        // source has that many left; the bytes past sx are never looked at.
                        if (Vector256.IsHardwareAccelerated && end - (row + x0) >= 32) Vector256.Load(row + x0).Store(dst);
                        else Unsafe.CopyBlockUnaligned(dst, row + x0, (uint)sx);
                    }
                }
            }
        }
        return any != 0;
    }

    /// <summary>As <see cref="LoadGrid"/> for any voxel source, one <see cref="IVoxelAccess.Get"/> per voxel.</summary>
    internal bool LoadGeneric(IVoxelAccess src, int x0, int y0, int z0, int sx, int sy, int sz)
    {
        _sx = sx; _sy = sy; _sz = sz;
        _aoSolid = _solid;
        bool any = false;
        for (int pz = 0; pz <= sz + 1; pz++)
        {
            int z = z0 + pz - 1;
            bool zInner = pz >= 1 && pz <= sz;
            ulong* srow = _solid + pz * Pad;
            for (int py = 0; py <= sy + 1; py++)
            {
                int y = y0 + py - 1;
                ulong m = 0;
                if (zInner && py >= 1 && py <= sy)
                {
                    byte* idRow = _ids + (((py - 1) << 5) | ((pz - 1) << 10));
                    if (src.Get(x0 - 1, y, z) != 0) m |= 1UL;
                    for (int x = 0; x < sx; x++)
                    {
                        byte id = src.Get(x0 + x, y, z);
                        idRow[x] = id;
                        if (id != 0) m |= 2UL << x;
                    }
                    if (src.Get(x0 + sx, y, z) != 0) m |= 2UL << sx;
                    if ((m & ~1UL & ~(2UL << sx)) != 0) any = true;
                }
                else
                {
                    for (int px = 0; px <= sx + 1; px++)
                        if (src.Get(x0 + px - 1, y, z) != 0) m |= 1UL << px;
                }
                srow[py] = m;
            }
        }
        return any;
    }

    /// <summary>Bit i set when byte i is not zero, for 32 bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mask32(byte* p)
    {
        if (Vector256.IsHardwareAccelerated)
            return ~Vector256.Equals(Vector256.Load(p), Vector256<byte>.Zero).ExtractMostSignificantBits();
        if (Vector128.IsHardwareAccelerated)
        {
            uint lo = Vector128.Equals(Vector128.Load(p), Vector128<byte>.Zero).ExtractMostSignificantBits();
            uint hi = Vector128.Equals(Vector128.Load(p + 16), Vector128<byte>.Zero).ExtractMostSignificantBits();
            return ~(lo | (hi << 16));
        }
        uint m = 0;
        for (int i = 0; i < 32; i++)
            if (p[i] != 0) m |= 1u << i;
        return m;
    }

    /// <summary>Bit i set when byte i is not zero, for <paramref name="n"/> bytes (1 to 34).
    /// <paramref name="readable"/> is how many bytes may be read from <paramref name="p"/> (at least n): with 32 or
    /// more, a short row is read with one wide load and the extra bits are masked off.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MaskN(byte* p, int n, long readable)
    {
        ulong m = 0;
        int i = 0;
        if (readable >= 32)
        {
            m = Mask32(p);
            if (n <= 32) return m & ((1UL << n) - 1);
            i = 32;
        }
        for (; i < n; i++)
            if (p[i] != 0) m |= 1UL << i;
        return m;
    }

    // ================================================================ faces

    /// <summary>Finds every face of the loaded tile and sorts it into the bit planes. Returns false when there is none
    /// (the tile is enclosed).</summary>
    internal bool BuildFaces()
    {
        int sy = _sy, sz = _sz;
        uint* f = _faces;
        if (_facesDirty) new Span<uint>(f, 6 * PlaneWords).Clear(); // only after an Emit that did not run to its end
        ulong inner = ((1UL << _sx) - 1) << 1;
        uint l0 = 0, l1 = 0, l2 = 0, l3 = 0, l4 = 0, l5 = 0;

        for (int z = 0; z < sz; z++)
        {
            ulong* row = _solid + (z + 1) * Pad + 1;
            for (int y = 0; y < sy; y++)
            {
                ulong c = row[y];
                ulong ci = c & inner;
                if (ci == 0) continue;

                uint px = (uint)((ci & ~(c >> 1)) >> 1);
                uint nx = (uint)((ci & ~(c << 1)) >> 1);
                uint py = (uint)((ci & ~row[y + 1]) >> 1);
                uint ny = (uint)((ci & ~row[y - 1]) >> 1);
                uint pz = (uint)((ci & ~row[y + Pad]) >> 1);
                uint nz = (uint)((ci & ~row[y - Pad]) >> 1);

                if (py != 0) { f[2 * PlaneWords + y * Tile + z] = py; l2 |= 1u << y; }
                if (ny != 0) { f[3 * PlaneWords + y * Tile + z] = ny; l3 |= 1u << y; }
                if (pz != 0) { f[4 * PlaneWords + z * Tile + y] = pz; l4 |= 1u << z; }
                if (nz != 0) { f[5 * PlaneWords + z * Tile + y] = nz; l5 |= 1u << z; }

                // X faces: one bit per x here, but their planes are indexed by x with bits along y.
                l0 |= px;
                l1 |= nx;
                uint ybit = 1u << y;
                while (px != 0)
                {
                    int x = BitOperations.TrailingZeroCount(px);
                    px &= px - 1;
                    f[x * Tile + z] |= ybit;
                }
                while (nx != 0)
                {
                    int x = BitOperations.TrailingZeroCount(nx);
                    nx &= nx - 1;
                    f[PlaneWords + x * Tile + z] |= ybit;
                }
            }
        }

        _layers0 = l0; _layers1 = l1; _layers2 = l2; _layers3 = l3; _layers4 = l4; _layers5 = l5;
        bool any = (l0 | l1 | l2 | l3 | l4 | l5) != 0;
        _facesDirty = any;
        return any;
    }

    // ================================================================ emit

    /// <summary>Merges the planes built by <see cref="BuildFaces"/> and appends the quads to <paramref name="o"/>.
    /// (ox, oy, oz) is the tile's position in voxels relative to the mesh origin. Leaves the planes empty.
    /// With <paramref name="bakeAo"/> false the merge key is the material alone and every corner is open (AO 255).</summary>
    internal void Emit(VoxelPalette pal, float voxelSize, MeshData o, bool withCollision, int ox, int oy, int oz, bool bakeAo = true, int collisionSplit = 1)
    {
        uint* copy = stackalloc uint[Tile];
        o.VoxelSize = voxelSize;
        fixed (VoxelMaterial* mats = pal.Materials)
        {
            for (int d = 0; d < 6; d++)
            {
                uint layers = d switch { 0 => _layers0, 1 => _layers1, 2 => _layers2, 3 => _layers3, 4 => _layers4, _ => _layers5 };
                if (layers == 0) continue;
                int axis = d >> 1;
                int nv = axis == 2 ? _sy : _sz;
                // Offsets of the in-plane axes and of the normal axis: X planes are (y, z), Y planes (x, z), Z planes (x, y).
                int uo = axis == 0 ? oy : ox;
                int vo = axis == 2 ? oy : oz;
                int no = axis == 0 ? ox : axis == 1 ? oy : oz;

                do
                {
                    int s = BitOperations.TrailingZeroCount(layers);
                    layers &= layers - 1;
                    uint* rows = _faces + d * PlaneWords + s * Tile;

                    float plane = (s + (1 - (d & 1)) + no) * voxelSize;

                    if (withCollision)
                    {
                        for (int v = 0; v < nv; v++) copy[v] = rows[v];
                        EmitCollisionLayer(o, d, copy, nv, plane, uo, vo, voxelSize, collisionSplit, s + no);
                    }

                    if (!bakeAo) KeysFlat(axis, s, rows, nv);
                    else
                    {
                        switch (axis)
                        {
                            case 0: KeysX(d, s, rows, nv); break;
                            case 1: KeysY(d, s, rows, nv); break;
                            default: KeysZ(d, s, rows, nv); break;
                        }
                    }
                    EmitRenderLayer(o, mats, d, rows, nv, plane, uo, vo, voxelSize);
                }
                while (layers != 0);
            }
        }
        _facesDirty = false;
    }

    /// <summary>Keys without AO (material | all corners open) for one layer of any axis. Planes: X [x][z] bits y,
    /// Y [y][z] bits x, Z [z][y] bits x.</summary>
    private void KeysFlat(int axis, int s, uint* rows, int nv)
    {
        for (int r = 0; r < nv; r++)
        {
            uint m = rows[r];
            if (m == 0) continue;
            ushort* k = _keys + r * Tile;
            // Id address of bit b in row r: X (s | b << 5 | r << 10), Y (b | s << 5 | r << 10), Z (b | r << 5 | s << 10).
            byte* ids = axis switch
            {
                0 => _ids + (s | (r << 10)),
                1 => _ids + ((s << 5) | (r << 10)),
                _ => _ids + ((r << 5) | (s << 10)),
            };
            int step = axis == 0 ? Tile : 1;
            do
            {
                int b = BitOperations.TrailingZeroCount(m);
                m &= m - 1;
                k[b] = (ushort)(ids[b * step] | 0xFF00);
            }
            while (m != 0);
        }
    }

    /// <summary>Writes the solidity of the loaded tile and its 1-voxel border in the <see cref="MeshData.Occupancy"/>
    /// layout. Valid after a load of a full 32-cubed tile that returned true.</summary>
    internal void CopyOccupancy(byte[] dst)
    {
        if (dst.Length < MeshData.OccupancyBytes) throw new ArgumentException("Occupancy buffer too small.", nameof(dst));
        const int rb = MeshData.OccupancyRowBytes;
        fixed (byte* p = dst)
        {
            for (int row = 0; row < Pad * Pad; row++)
            {
                ulong m = _aoSolid[row]; // index (py) + 34 * (pz), bit px
                byte* q = p + row * rb;
                q[0] = (byte)m; q[1] = (byte)(m >> 8); q[2] = (byte)(m >> 16); q[3] = (byte)(m >> 24); q[4] = (byte)(m >> 32);
            }
        }
    }

    /// <summary>Keys for a layer of +Y or -Y faces: layer y, rows z, bits x.</summary>
    private void KeysY(int d, int y, uint* rows, int nv)
    {
        int layerY = y + 1 + (d == 2 ? 1 : -1); // padded y of the voxels in front of the faces
        byte* lut = _aoLut;
        for (int z = 0; z < nv; z++)
        {
            uint m = rows[z];
            if (m == 0) continue;
            ulong a = _aoSolid[layerY + Pad * z], b = _aoSolid[layerY + Pad * (z + 1)], c = _aoSolid[layerY + Pad * (z + 2)];
            byte* idRow = _ids + ((y << 5) | (z << 10));
            ushort* k = _keys + z * Tile;
            FillKeyRow(m, a, b, c, idRow, k, lut);
        }
    }

    /// <summary>Keys for a layer of +Z or -Z faces: layer z, rows y, bits x.</summary>
    private void KeysZ(int d, int z, uint* rows, int nv)
    {
        ulong* layer = _aoSolid + Pad * (z + 1 + (d == 4 ? 1 : -1));
        byte* lut = _aoLut;
        for (int y = 0; y < nv; y++)
        {
            uint m = rows[y];
            if (m == 0) continue;
            ulong a = layer[y], b = layer[y + 1], c = layer[y + 2];
            byte* idRow = _ids + ((y << 5) | (z << 10));
            ushort* k = _keys + y * Tile;
            FillKeyRow(m, a, b, c, idRow, k, lut);
        }
    }

    /// <summary>Keys for one row of faces whose in-plane u axis is x. a, b, c are the solidity rows in front of the
    /// faces at v - 1, v, v + 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillKeyRow(uint m, ulong a, ulong b, ulong c, byte* idRow, ushort* k, byte* lut)
    {
        if ((a | b | c) == 0)
        {
            // Nothing in front of this row at all: every corner is open.
            do
            {
                int x = BitOperations.TrailingZeroCount(m);
                m &= m - 1;
                k[x] = (ushort)(idRow[x] | 0xFF00);
            }
            while (m != 0);
            return;
        }
        do
        {
            int x = BitOperations.TrailingZeroCount(m);
            m &= m - 1;
            // Shifting the padded row by x puts voxels x - 1, x, x + 1 into bits 0..2.
            int pattern = (int)((a >> x) & 7) | ((int)((b >> x) & 7) << 3) | ((int)((c >> x) & 7) << 6);
            k[x] = (ushort)(idRow[x] | (lut[pattern] << 8));
        }
        while (m != 0);
    }

    /// <summary>Keys for a layer of +X or -X faces: layer x, rows z, bits y.</summary>
    private void KeysX(int d, int x, uint* rows, int nv)
    {
        int bit = x + 1 + (d == 0 ? 1 : -1); // padded x of the voxels in front of the faces
        byte* lut = _aoLut;
        for (int z = 0; z < nv; z++)
        {
            uint m = rows[z];
            if (m == 0) continue;
            ulong* mid = _aoSolid + Pad * (z + 1) + 1; // indexed by y
            byte* idCol = _ids + (x | (z << 10));
            ushort* k = _keys + z * Tile;
            do
            {
                int y = BitOperations.TrailingZeroCount(m);
                m &= m - 1;
                ulong* p = mid + y;
                int pattern =
                    (int)((p[-Pad - 1] >> bit) & 1) | ((int)((p[-Pad] >> bit) & 1) << 1) | ((int)((p[-Pad + 1] >> bit) & 1) << 2) |
                    ((int)((p[-1] >> bit) & 1) << 3) | ((int)((p[1] >> bit) & 1) << 5) |
                    ((int)((p[Pad - 1] >> bit) & 1) << 6) | ((int)((p[Pad] >> bit) & 1) << 7) | ((int)((p[Pad + 1] >> bit) & 1) << 8);
                k[y] = (ushort)(idCol[y << 5] | (lut[pattern] << 8));
            }
            while (m != 0);
        }
    }

    /// <summary>The four corners of a rectangle in a layer plane, in the order c0 = (u0, v0), c1 = (u1, v0),
    /// c2 = (u1, v1), c3 = (u0, v1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Corners(int axis, float plane, float u0, float u1, float v0, float v1,
        out Vector3 c0, out Vector3 c1, out Vector3 c2, out Vector3 c3)
    {
        if (axis == 0)
        {
            c0 = new Vector3(plane, u0, v0); c1 = new Vector3(plane, u1, v0); c2 = new Vector3(plane, u1, v1); c3 = new Vector3(plane, u0, v1);
        }
        else if (axis == 1)
        {
            c0 = new Vector3(u0, plane, v0); c1 = new Vector3(u1, plane, v0); c2 = new Vector3(u1, plane, v1); c3 = new Vector3(u0, plane, v1);
        }
        else
        {
            c0 = new Vector3(u0, v0, plane); c1 = new Vector3(u1, v0, plane); c2 = new Vector3(u1, v1, plane); c3 = new Vector3(u0, v1, plane);
        }
    }

    /// <summary>
    /// Greedy merge of one layer with material and AO. Consumes <paramref name="rows"/> (all zero afterwards).
    ///
    /// Winding: seen from outside, c0..c3 run counter-clockwise for +X, -Y and +Z (u x v = +normal for X and Z planes,
    /// -normal for Y planes) and clockwise for the other three. Triangles are emitted clockwise from outside.
    /// Diagonal: the quad is cut along c1-c3 when that pair is brighter than c0-c2, else along c0-c2, so a dark corner
    /// stays in a triangle of its own.
    /// </summary>
    private void EmitRenderLayer(MeshData o, VoxelMaterial* mats, int d, uint* rows, int nv, float plane, int uo, int vo, float vs)
    {
        int axis = d >> 1;
        bool clockwise = d == 1 || d == 2 || d == 5;
        Vector3 normal = d switch
        {
            0 => new Vector3(1, 0, 0), 1 => new Vector3(-1, 0, 0),
            2 => new Vector3(0, 1, 0), 3 => new Vector3(0, -1, 0),
            4 => new Vector3(0, 0, 1), _ => new Vector3(0, 0, -1),
        };
        ushort* keys = _keys;
        int vc = o.VertexCount, ic = o.IndexCount;
        int row = 0;

        // The arrays grow outside the pinned region, one row's worth at a time, so the output never holds much more
        // than the mesh needs. The inner loop leaves the pinned region when the next row might not fit.
        while (row < nv)
        {
            o.EnsureVertexCapacity(vc + MaxRowQuads * 4);
            o.EnsureIndexCapacity(ic + MaxRowQuads * 6);
            int vcLimit = o.Positions.Length - MaxRowQuads * 4;
            int icLimit = o.Indices.Length - MaxRowQuads * 6;

            fixed (Vector3* pos = o.Positions, nrm = o.Normals)
            fixed (uint* col = o.Colors)
            fixed (Vector2* par = o.Params)
            fixed (float* met = o.Metallic)
            fixed (int* idx = o.Indices)
            fixed (byte* aoBytes = AoBytes)
            {
                for (; row < nv && vc <= vcLimit && ic <= icLimit; row++)
                {
                    int v0 = row;
                    uint m = rows[v0];
                    if (m == 0) continue;
                    rows[v0] = 0;
                    ushort* krow = keys + v0 * Tile;
                    do
                    {
                        int u0 = BitOperations.TrailingZeroCount(m);
                        ushort key = krow[u0];
                        int u1 = u0 + 1;
                        while (u1 < Tile && ((m >> u1) & 1) != 0 && krow[u1] == key) u1++;
                        int w = u1 - u0;
                        uint run = (uint)(((1UL << w) - 1) << u0);
                        m &= ~run;

                        int v1 = v0 + 1;
                        while (v1 < nv && (rows[v1] & run) == run)
                        {
                            ushort* k2 = keys + v1 * Tile + u0;
                            int i = 0;
                            while (i < w && k2[i] == key) i++;
                            if (i < w) break;
                            rows[v1] &= ~run;
                            v1++;
                        }

                        Corners(axis, plane, (u0 + uo) * vs, (u1 + uo) * vs, (v0 + vo) * vs, (v1 + vo) * vs,
                            out pos[vc], out pos[vc + 1], out pos[vc + 2], out pos[vc + 3]);
                        nrm[vc] = normal; nrm[vc + 1] = normal; nrm[vc + 2] = normal; nrm[vc + 3] = normal;

                        VoxelMaterial* mat = mats + (key & 0xFF);
                        uint rgb = BinaryPrimitives.ReverseEndianness(mat->Rgba) & 0x00FFFFFFu; // 0xRRGGBBAA -> bytes R, G, B in memory
                        int ao = key >> 8;
                        int a0 = ao & 3, a1 = (ao >> 2) & 3, a2 = (ao >> 4) & 3, a3 = ao >> 6;
                        col[vc] = rgb | ((uint)aoBytes[a0] << 24);
                        col[vc + 1] = rgb | ((uint)aoBytes[a1] << 24);
                        col[vc + 2] = rgb | ((uint)aoBytes[a2] << 24);
                        col[vc + 3] = rgb | ((uint)aoBytes[a3] << 24);
                        var prm = new Vector2(mat->Emission, mat->Roughness);
                        par[vc] = prm; par[vc + 1] = prm; par[vc + 2] = prm; par[vc + 3] = prm;
                        float metallic = mat->Metallic;
                        met[vc] = metallic; met[vc + 1] = metallic; met[vc + 2] = metallic; met[vc + 3] = metallic;

                        int* t = idx + ic;
                        if (a1 + a3 > a0 + a2)
                        {
                            if (clockwise) { t[0] = vc; t[1] = vc + 1; t[2] = vc + 3; t[3] = vc + 1; t[4] = vc + 2; t[5] = vc + 3; }
                            else { t[0] = vc; t[1] = vc + 3; t[2] = vc + 1; t[3] = vc + 1; t[4] = vc + 3; t[5] = vc + 2; }
                        }
                        else
                        {
                            if (clockwise) { t[0] = vc; t[1] = vc + 1; t[2] = vc + 2; t[3] = vc; t[4] = vc + 2; t[5] = vc + 3; }
                            else { t[0] = vc; t[1] = vc + 2; t[2] = vc + 1; t[3] = vc; t[4] = vc + 3; t[5] = vc + 2; }
                        }
                        vc += 4;
                        ic += 6;
                    }
                    while (m != 0);
                }
            }
        }
        o.VertexCount = vc;
        o.IndexCount = ic;
    }

    /// <summary>Greedy merge of one layer by solidity alone, into <see cref="MeshData.CollisionTris"/>. Consumes
    /// <paramref name="rows"/> (a copy of the layer). Same winding as the render mesh.</summary>
    private static void EmitCollisionLayer(MeshData o, int d, uint* rows, int nv, float plane, int uo, int vo, float vs, int split, int nvox)
    {
        int cs = Tile / split;
        int cn = Math.Min(nvox / cs, split - 1);
        int axis = d >> 1;
        bool clockwise = d == 1 || d == 2 || d == 5;
        int n = o.CollisionVertexCount;
        int row = 0;

        while (row < nv)
        {
            o.EnsureCollisionCapacity(n + MaxRowQuads * 6);
            if (split > 1) o.EnsureCollisionCellCapacity(o.CollisionTris.Length / 6 + 1);
            int limit = o.CollisionTris.Length - MaxRowQuads * 6;

            fixed (Vector3* tri = o.CollisionTris)
            {
                for (; row < nv && n <= limit; row++)
                {
                    int v0 = row;
                    uint m = rows[v0];
                    while (m != 0)
                    {
                        int u0 = BitOperations.TrailingZeroCount(m);
                        int w = BitOperations.TrailingZeroCount(~(m >> u0)); // length of the run of ones
                        if (split > 1) w = Math.Min(w, cs - (u0 + uo) % cs);
                        uint run = (uint)(((1UL << w) - 1) << u0);
                        m &= ~run;
                        int v1 = v0 + 1;
                        while (v1 < nv && (rows[v1] & run) == run && (split == 1 || (v1 + vo) % cs != 0))
                        {
                            rows[v1] &= ~run;
                            v1++;
                        }

                        Corners(axis, plane, (u0 + uo) * vs, (u0 + w + uo) * vs, (v0 + vo) * vs, (v1 + vo) * vs,
                            out Vector3 c0, out Vector3 c1, out Vector3 c2, out Vector3 c3);
                        Vector3* t = tri + n;
                        if (clockwise) { t[0] = c0; t[1] = c1; t[2] = c2; t[3] = c0; t[4] = c2; t[5] = c3; }
                        else { t[0] = c0; t[1] = c2; t[2] = c1; t[3] = c0; t[4] = c3; t[5] = c2; }
                        if (split > 1)
                        {
                            int cu = Math.Min((u0 + uo) / cs, split - 1), cv = Math.Min((v0 + vo) / cs, split - 1);
                            int x = axis == 0 ? cn : cu, y = axis == 1 ? cn : axis == 0 ? cu : cv, z = axis == 2 ? cn : cv;
                            o.CollisionQuadCells[n / 6] = (byte)(x + split * (y + split * z));
                        }
                        n += 6;
                    }
                }
            }
        }
        o.CollisionVertexCount = n;
    }
}

/// <summary>Struct wrapper over a <see cref="VoxelVolume"/> so the generic mesher paths specialise and inline the flat-array
/// reads (no interface dispatch in the hot loop).</summary>
internal readonly struct VolumeChunkSource : IChunkSource
{
    private readonly VoxelVolume _v;
    private readonly uint _open;
    public VolumeChunkSource(VoxelVolume v) { _v = v; _open = 0; }
    public VolumeChunkSource(VoxelVolume v, uint open) { _v = v; _open = open; }
    public bool ChunkInBounds(Int3 chunk) => _v.ChunkInBounds(chunk);
    public byte[]? ChunkRaw(Int3 chunk, out byte uniform, out int solid) => _v.ChunkRaw(chunk.X, chunk.Y, chunk.Z, out uniform, out solid);
    public uint ChunkVersion(Int3 chunk) => _v.ChunkVersion(chunk);
    public uint OpenFaces(Int3 chunk) => _open;
}

/// <summary>Sides of a box, as flags. Used by <see cref="GreedyMesher"/> to choose which box boundaries get closing walls.</summary>
[Flags]
public enum BoxFaces : byte
{
    None = 0,
    PosX = 1, NegX = 2, PosY = 4, NegY = 8, PosZ = 16, NegZ = 32,
    All = 63,
}
