using System.Runtime.InteropServices;
using Godot;

namespace VoxelKit.Engine;

/// <summary>
/// Internal helper of <see cref="VoxelWorld"/>: owns one PhysicsServer3D static body with a concave polygon shape per
/// non-empty chunk, rebuilds at most a fixed number per frame, and keeps each chunk's triangle list so
/// <see cref="VoxelWorld.GetCollisionFaces"/> can return it. No nodes.
/// </summary>
internal sealed class ChunkColliders
{
    private struct Entry
    {
        public Rid Body;
        public Rid Shape;
        /// <summary>Triangles in chunk-local metres; only the first <see cref="Count"/> entries are valid (pooled buffer).</summary>
        public Vector3[] Faces;
        public int Count;
        /// <summary>Opt-in sub-cell split: per-cell shapes (invalid Rid = none yet), exclusive end offset of each cell's run in Faces,
        /// bit c of Active = shape c is enabled on the body. Null when the chunk uses one shape.</summary>
        public Rid[]? Cells;
        public int[]? Ends;
        public ulong Active;
        public int[]? Idx;
        public int NextIdx;
    }

    private struct Pend
    {
        public Vector3[] Faces;
        public int Count;
        public int[]? Ends;
    }

    private readonly Dictionary<Int3, Entry> _chunks = new();
    private readonly Dictionary<Int3, Pend> _pending = new();
    // Face buffers are pooled: a buffer is rented for a mesh result, lives in _pending, then in _chunks, and returns to the pool
    // when replaced or removed. Buffers may be longer than their Count.
    private int _maxPooled = 32;
    /// <summary>Face buffers kept for reuse (default 32). A streaming world turns over hundreds of colliders per second, so it raises this.</summary>
    public int PoolCapacity { get => _maxPooled; set => _maxPooled = Math.Max(0, value); }
    private readonly List<Vector3[]> _pool = new();
    // One reused dictionary for PhysicsServer3D.ShapeSetData; only the "faces" entry is replaced per build.
    private readonly Godot.Collections.Dictionary _shapeData = new() { { "faces", new Variant() }, { "backface_collision", true } };
    private (int X, int Y, int Z) _orderCell;
    private const int SortThreshold = 64;
    private Int3[] _orderKeys = new Int3[256];
    private float[] _orderDist = new float[256];
    private int _orderCount;
    private int _orderCursor;
    private bool _orderDirty = true;
    private readonly Rid _space;
    private readonly uint _layer;
    private readonly ulong _objectId;
    private readonly float _voxelSize;

    public ChunkColliders(Rid space, uint layer, ulong objectId, float voxelSize)
    {
        _space = space;
        _layer = layer;
        _objectId = objectId;
        _voxelSize = voxelSize;
    }

    /// <summary>Chunks waiting for their collider to be (re)built or removed.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>Chunks that currently have a body.</summary>
    public int Count => _chunks.Count;

    /// <summary>Rents a face buffer with room for at least <paramref name="count"/> vertices (empty array for 0).
    /// Hand it to <see cref="Queue"/>, which takes ownership.</summary>
    public Vector3[] Rent(int count)
    {
        if (count == 0) return Array.Empty<Vector3>();
        // the newest buffers first, a few of them: the first one that is long enough (swap-remove)
        for (int i = _pool.Count - 1, tries = 0; i >= 0 && tries < 16; i--, tries++)
        {
            var b = _pool[i];
            if (b.Length < count) continue;
            _pool[i] = _pool[^1];
            _pool.RemoveAt(_pool.Count - 1);
            return b;
        }
        return new Vector3[Math.Max(count + count / 4, 256)];
    }

    private void Return(Vector3[] b)
    {
        if (b.Length != 0 && _pool.Count < _maxPooled) _pool.Add(b);
    }

    /// <summary>Queues new collision for a chunk (chunk-local triangles in the first <paramref name="count"/> entries of a buffer
    /// from <see cref="Rent"/>; count 0 removes the collider). Replaces any earlier queued data for the chunk.</summary>
    /// <returns>True when the chunk needed no build (empty collision, removed at once).</returns>
    public bool Queue(Int3 chunk, Vector3[] faces, int count, int[]? cellEnds = null)
    {
        if (count == 0)
        {
            if (_pending.Remove(chunk, out var old)) Return(old.Faces);
            Remove(chunk);
            return true;
        }
        // Collision identical to what the body already has (a neighbour was re-meshed only for border AO/occupancy):
        // drop it, and any older queued rebuild it supersedes. Triangle bytes are compared exactly, so the shape is the same.
        if (_chunks.TryGetValue(chunk, out var cur) && cur.Count == count
            && (cellEnds == null ? cur.Ends == null : cur.Ends != null && cur.Ends.AsSpan().SequenceEqual(cellEnds))
            && MemoryMarshal.AsBytes(cur.Faces.AsSpan(0, count)).SequenceEqual(MemoryMarshal.AsBytes(faces.AsSpan(0, count))))
        {
            if (_pending.Remove(chunk, out var stale)) Return(stale.Faces);
            Return(faces);
            if (VoxelKitStats.Enabled) VoxelKitStats.ColliderSkipped++;
            return true;
        }
        if (_pending.TryGetValue(chunk, out var prev)) Return(prev.Faces);
        else _orderDirty = true; // a new key is not in the sorted order yet
        _pending[chunk] = new Pend { Faces = faces, Count = count, Ends = cellEnds };
        return false;
    }

    /// <summary>
    /// Builds up to <paramref name="max"/> queued colliders, nearest to <paramref name="cameraChunk"/> (the camera in
    /// chunk units) first. Chunks finished are appended to <paramref name="done"/>.
    /// </summary>
    public void Apply(int max, Vector3 cameraChunk, Transform3D worldXf, List<Int3> done)
        => Apply(max, 0, cameraChunk, worldXf, done);

    /// <summary>
    /// As the count-limited overload, plus an optional time limit: when <paramref name="deadlineTimestamp"/> is not 0
    /// (a <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/> value), building stops once that moment has passed.
    /// At least one collider is built per call when any is pending.
    /// </summary>
    public void Apply(int max, long deadlineTimestamp, Vector3 cameraChunk, Transform3D worldXf, List<Int3> done)
    {
        // Large pending sets (the initial pass): sort once by distance, then walk the order. Small sets: plain scan.
        bool sorted = _pending.Count > SortThreshold;
        if (sorted)
        {
            var cell = ((int)MathF.Floor(cameraChunk.X), (int)MathF.Floor(cameraChunk.Y), (int)MathF.Floor(cameraChunk.Z));
            // Re-sort only when the camera moved to another chunk (or the order ran out / gained keys).
            if (_orderDirty || _orderCursor >= _orderCount || cell != _orderCell) { BuildOrder(cameraChunk); _orderCell = cell; }
        }

        for (int n = 0; n < max && _pending.Count > 0; n++)
        {
            long statT0 = VoxelKitStats.Now(); // stats (0 when disabled)
            Int3 best = default;
            bool found = false;
            if (sorted)
            {
                while (_orderCursor < _orderCount)
                {
                    var key = _orderKeys[_orderCursor++];
                    if (_pending.ContainsKey(key)) { best = key; found = true; break; }
                }
            }
            if (!found)
            {
                float bestD = float.MaxValue;
                foreach (var key in _pending.Keys)
                {
                    float dx = key.X + 0.5f - cameraChunk.X, dy = key.Y + 0.5f - cameraChunk.Y, dz = key.Z + 0.5f - cameraChunk.Z;
                    float d = dx * dx + dy * dy + dz * dz;
                    if (d < bestD) { bestD = d; best = key; }
                }
            }

            var faces = _pending[best];
            _pending.Remove(best);
            long statT1 = VoxelKitStats.Now();
            Build(best, faces.Faces, faces.Count, faces.Ends, worldXf);
            if (statT0 != 0)
            {
                VoxelKitStats.ColliderPickTicks += statT1 - statT0;
                VoxelKitStats.ColliderTicks += VoxelKitStats.Since(statT1);
                VoxelKitStats.Colliders++;
            }
            done.Add(best);
            if (deadlineTimestamp != 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= deadlineTimestamp) break;
        }
    }

    private void BuildOrder(Vector3 cam)
    {
        int count = _pending.Count;
        if (_orderKeys.Length < count)
        {
            int size = Math.Max(count, _orderKeys.Length * 2);
            _orderKeys = new Int3[size];
            _orderDist = new float[size];
        }
        int i = 0;
        foreach (var key in _pending.Keys)
        {
            float dx = key.X + 0.5f - cam.X, dy = key.Y + 0.5f - cam.Y, dz = key.Z + 0.5f - cam.Z;
            _orderKeys[i] = key;
            _orderDist[i] = dx * dx + dy * dy + dz * dz;
            i++;
        }
        Array.Sort(_orderDist, _orderKeys, 0, i);
        _orderCount = i;
        _orderCursor = 0;
        _orderDirty = false;
    }

    /// <summary>Experiment switch (docs/streaming-rootcause.md): a new body is put into the space last, with its shape and transform already set.</summary>
    internal static bool DebugSpaceLast;

    private void Build(Int3 chunk, Vector3[] faces, int count, int[]? cellEnds, Transform3D worldXf)
    {
        if (cellEnds != null) { BuildSplit(chunk, faces, count, cellEnds, worldXf); return; }
        // CreateFrom(Span) copies exactly [0,count) into a PackedVector3Array, so the pooled buffer may be oversized.
        // That packed array is the one unavoidable per-collider allocation (native, not GC).
        long t0 = VoxelKitStats.Now();
        using (var packed = Variant.CreateFrom(faces.AsSpan(0, count)))
            _shapeData["faces"] = packed;
        var data = _shapeData;
        long t1 = VoxelKitStats.Now();
        long shapeTicks = 0;

        if (!_chunks.TryGetValue(chunk, out var e))
        {
            e.Shape = PhysicsServer3D.ConcavePolygonShapeCreate();
            e.Body = PhysicsServer3D.BodyCreate();
            PhysicsServer3D.BodySetMode(e.Body, PhysicsServer3D.BodyMode.Static);
            if (!DebugSpaceLast) PhysicsServer3D.BodySetSpace(e.Body, _space);
            PhysicsServer3D.BodySetCollisionLayer(e.Body, _layer);
            PhysicsServer3D.BodySetCollisionMask(e.Body, 0);
            PhysicsServer3D.BodyAttachObjectInstanceId(e.Body, _objectId);
            long a = VoxelKitStats.Now();
            PhysicsServer3D.ShapeSetData(e.Shape, data);
            shapeTicks += VoxelKitStats.Since(a);
            long b0 = VoxelKitStats.Now();
            PhysicsServer3D.BodyAddShape(e.Body, e.Shape);
            if (DebugSpaceLast)
            {
                // experiment: the body enters the space once, complete (transform set first), instead of entering empty and being rebuilt
                PhysicsServer3D.BodySetState(e.Body, PhysicsServer3D.BodyState.Transform, Variant.From(ChunkRenderer.ChunkTransform(chunk, worldXf, _voxelSize)));
                PhysicsServer3D.BodySetSpace(e.Body, _space);
            }
            if (b0 != 0) VoxelKitStats.ColliderAddTicks += VoxelKitStats.Since(b0);
        }
        else
        {
            long a = VoxelKitStats.Now();
            PhysicsServer3D.ShapeSetData(e.Shape, data);
            shapeTicks += VoxelKitStats.Since(a);
        }
        long t2 = VoxelKitStats.Now();
        PhysicsServer3D.BodySetState(e.Body, PhysicsServer3D.BodyState.Transform,
            Variant.From(ChunkRenderer.ChunkTransform(chunk, worldXf, _voxelSize)));
        _xf = worldXf;
        if (t0 != 0)
        {
            long t3 = VoxelKitStats.Now();
            VoxelKitStats.ColliderVariantTicks += t1 - t0;
            VoxelKitStats.ColliderShapeTicks += shapeTicks;
            VoxelKitStats.ColliderBodyTicks += (t2 - t1 - shapeTicks) + (t3 - t2);
        }

        if (e.Faces != null) Return(e.Faces);
        e.Faces = faces;
        e.Count = count;
        _chunks[chunk] = e;
    }

    /// <summary>Opt-in split path: one body, one shape per non-empty sub-cell (all at the body's identity shape transform,
    /// because the faces stay in chunk-local space). A cell whose triangle bytes did not change keeps its shape untouched.</summary>
    private void BuildSplit(Int3 chunk, Vector3[] faces, int count, int[] ends, Transform3D worldXf)
    {
        long t0 = VoxelKitStats.Now();
        long shapeTicks = 0, variantTicks = 0;
        bool exists = _chunks.TryGetValue(chunk, out var e);
        if (!exists || e.Cells == null || e.Cells.Length != ends.Length)
        {
            if (exists) Remove(chunk);
            e = default;
            e.Cells = new Rid[ends.Length];
            e.Idx = new int[ends.Length];
            e.Body = PhysicsServer3D.BodyCreate();
            PhysicsServer3D.BodySetMode(e.Body, PhysicsServer3D.BodyMode.Static);
            PhysicsServer3D.BodySetSpace(e.Body, _space);
            PhysicsServer3D.BodySetCollisionLayer(e.Body, _layer);
            PhysicsServer3D.BodySetCollisionMask(e.Body, 0);
            PhysicsServer3D.BodyAttachObjectInstanceId(e.Body, _objectId);
        }
        for (int c = 0; c < ends.Length; c++)
        {
            int s = c == 0 ? 0 : ends[c - 1], len = ends[c] - s;
            ulong bit = 1UL << c;
            bool active = (e.Active & bit) != 0;
            if (len == 0)
            {
                if (active) { PhysicsServer3D.BodySetShapeDisabled(e.Body, e.Idx![c], true); e.Active &= ~bit; }
                continue;
            }
            if (active && e.Ends != null)
            {
                int os = c == 0 ? 0 : e.Ends[c - 1];
                if (e.Ends[c] - os == len
                    && MemoryMarshal.AsBytes(e.Faces.AsSpan(os, len)).SequenceEqual(MemoryMarshal.AsBytes(faces.AsSpan(s, len))))
                {
                    if (VoxelKitStats.Enabled) VoxelKitStats.ColliderSkipped++;
                    continue;
                }
            }
            long a = VoxelKitStats.Now();
            using (var packed = Variant.CreateFrom(faces.AsSpan(s, len)))
                _shapeData["faces"] = packed;
            long b = VoxelKitStats.Now();
            if (!e.Cells[c].IsValid)
            {
                e.Cells[c] = PhysicsServer3D.ConcavePolygonShapeCreate();
                PhysicsServer3D.ShapeSetData(e.Cells[c], _shapeData);
                PhysicsServer3D.BodyAddShape(e.Body, e.Cells[c]);
                e.Idx![c] = e.NextIdx++; // Idx is allocated with Cells above
            }
            else
            {
                PhysicsServer3D.ShapeSetData(e.Cells[c], _shapeData);
                if (!active) PhysicsServer3D.BodySetShapeDisabled(e.Body, e.Idx![c], false);
            }
            e.Active |= bit;
            if (a != 0) { variantTicks += b - a; shapeTicks += VoxelKitStats.Since(b); }
        }
        long t1 = VoxelKitStats.Now();
        PhysicsServer3D.BodySetState(e.Body, PhysicsServer3D.BodyState.Transform,
            Variant.From(ChunkRenderer.ChunkTransform(chunk, worldXf, _voxelSize)));
        _xf = worldXf;
        if (t0 != 0)
        {
            VoxelKitStats.ColliderVariantTicks += variantTicks;
            VoxelKitStats.ColliderShapeTicks += shapeTicks;
            VoxelKitStats.ColliderBodyTicks += (t1 - t0 - variantTicks - shapeTicks) + VoxelKitStats.Since(t1);
        }
        if (e.Faces != null) Return(e.Faces);
        e.Faces = faces;
        e.Count = count;
        e.Ends = ends;
        _chunks[chunk] = e;
    }

    private static void FreeShapes(in Entry e)
    {
        if (e.Cells == null) { PhysicsServer3D.FreeRid(e.Shape); return; }
        foreach (var r in e.Cells) if (r.IsValid) PhysicsServer3D.FreeRid(r);
    }

    private void Remove(Int3 chunk)
    {
        if (!_chunks.Remove(chunk, out var e)) return;
        PhysicsServer3D.FreeRid(e.Body);
        FreeShapes(e);
        if (e.Faces != null) Return(e.Faces);
    }

    /// <summary>
    /// Appends the world-space triangles of every chunk whose bounds intersect <paramref name="worldBounds"/>.
    /// </summary>
    /// <summary>Moves every chunk body to follow the owning node. Cheap when the transform did not change.</summary>
    public void SetWorldTransform(Transform3D worldXf)
    {
        if (worldXf == _xf) return;
        _xf = worldXf;
        foreach (var (chunk, e) in _chunks)
            PhysicsServer3D.BodySetState(e.Body, PhysicsServer3D.BodyState.Transform,
                Variant.From(ChunkRenderer.ChunkTransform(chunk, worldXf, _voxelSize)));
    }

    private Transform3D _xf = Transform3D.Identity;

    public void CollectFaces(Aabb worldBounds, Transform3D worldXf, List<Vector3> output)
    {
        float edge = VoxelVolume.ChunkSize * _voxelSize;
        foreach (var (chunk, e) in _chunks)
        {
            var local = new Transform3D(Basis.Identity, new Vector3(chunk.X * edge, chunk.Y * edge, chunk.Z * edge));
            var xf = worldXf * local;
            var bounds = worldXf * new Aabb(local.Origin, new Vector3(edge, edge, edge));
            if (!bounds.Intersects(worldBounds)) continue;
            var f = e.Faces;
            for (int i = 0, n = e.Count; i < n; i++) output.Add(xf * f[i]);
        }
    }

    /// <summary>Frees every server object.</summary>
    public void Dispose()
    {
        foreach (var e in _chunks.Values)
        {
            PhysicsServer3D.FreeRid(e.Body);
            FreeShapes(e);
        }
        _chunks.Clear();
        _pending.Clear();
        _pool.Clear();
        _orderCount = 0;
        _orderCursor = 0;
        _orderDirty = true;
    }
}
