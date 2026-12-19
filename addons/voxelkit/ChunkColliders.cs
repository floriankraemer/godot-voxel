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
        /// <summary>Triangles in chunk-local metres.</summary>
        public Vector3[] Faces;
    }

    private readonly Dictionary<Int3, Entry> _chunks = new();
    private readonly Dictionary<Int3, Vector3[]> _pending = new();
    private const int SortThreshold = 64;
    private Int3[] _orderKeys = new Int3[256];
    private float[] _orderDist = new float[256];
    private int _orderCount;
    private int _orderCursor;
    private bool _orderDirty = true;
    private Vector3 _orderCamera;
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

    /// <summary>Queues new collision for a chunk (chunk-local triangles; an empty array removes the collider).
    /// Replaces any earlier queued data for the chunk. Takes ownership of the array.</summary>
    /// <returns>True when the chunk needed no build (empty collision, removed at once).</returns>
    public bool Queue(Int3 chunk, Vector3[] faces)
    {
        if (faces.Length == 0)
        {
            _pending.Remove(chunk);
            Remove(chunk);
            return true;
        }
        if (!_pending.ContainsKey(chunk)) _orderDirty = true; // a new key is not in the sorted order yet
        _pending[chunk] = faces;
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
            if (_orderDirty || _orderCursor >= _orderCount || _orderCamera != cameraChunk) BuildOrder(cameraChunk);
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
            Build(best, faces, worldXf);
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
        _orderCamera = cam;
        _orderDirty = false;
    }

    private void Build(Int3 chunk, Vector3[] faces, Transform3D worldXf)
    {
        var data = new Godot.Collections.Dictionary
        {
            { "faces", Variant.From(faces) },
            { "backface_collision", true },
        };

        if (!_chunks.TryGetValue(chunk, out var e))
        {
            e.Shape = PhysicsServer3D.ConcavePolygonShapeCreate();
            e.Body = PhysicsServer3D.BodyCreate();
            PhysicsServer3D.BodySetMode(e.Body, PhysicsServer3D.BodyMode.Static);
            PhysicsServer3D.BodySetSpace(e.Body, _space);
            PhysicsServer3D.BodySetCollisionLayer(e.Body, _layer);
            PhysicsServer3D.BodySetCollisionMask(e.Body, 0);
            PhysicsServer3D.BodyAttachObjectInstanceId(e.Body, _objectId);
            PhysicsServer3D.ShapeSetData(e.Shape, data);
            PhysicsServer3D.BodyAddShape(e.Body, e.Shape);
        }
        else
        {
            PhysicsServer3D.ShapeSetData(e.Shape, data);
        }
        PhysicsServer3D.BodySetState(e.Body, PhysicsServer3D.BodyState.Transform,
            Variant.From(ChunkRenderer.ChunkTransform(chunk, worldXf, _voxelSize)));
        _xf = worldXf;

        e.Faces = faces;
        _chunks[chunk] = e;
    }

    private void Remove(Int3 chunk)
    {
        if (!_chunks.Remove(chunk, out var e)) return;
        PhysicsServer3D.FreeRid(e.Body);
        PhysicsServer3D.FreeRid(e.Shape);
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
            for (int i = 0; i < f.Length; i++) output.Add(xf * f[i]);
        }
    }

    /// <summary>Frees every server object.</summary>
    public void Dispose()
    {
        foreach (var e in _chunks.Values)
        {
            PhysicsServer3D.FreeRid(e.Body);
            PhysicsServer3D.FreeRid(e.Shape);
        }
        _chunks.Clear();
        _pending.Clear();
        _orderCount = 0;
        _orderCursor = 0;
        _orderDirty = true;
    }
}
