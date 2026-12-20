using System.Numerics;

namespace VoxelKit;

/// <summary>
/// Meshes chunks of a <see cref="VoxelVolume"/> (or any <see cref="IChunkSource"/>, including unbounded and negative chunk
/// coordinates) on worker threads.
///
/// Flow (all calls below are main-thread only): the owner calls <see cref="Request"/> for each dirty chunk, then polls
/// <see cref="TryTakeResult"/> every frame, uploads the mesh, and hands the buffer back with <see cref="Return"/>.
/// A chunk requested again while it is still queued is meshed once. A result whose chunk changed after meshing started
/// is dropped and the chunk is meshed again automatically, so a delivered result always matches the volume as of some
/// moment after the last <see cref="Request"/> for it. Results always include collision triangles. A chunk with no
/// visible faces still yields a result (<see cref="MeshData.IsEmpty"/>) so the owner can remove its old mesh.
///
/// Counting: one result is delivered per chunk, not per call. Requests for a chunk that is queued, being meshed, or
/// whose finished result is still waiting and still matches the volume are folded into that one result; a newer
/// result replaces an older one that was not taken yet. Use <see cref="Pending"/>, not a count of calls, to tell when
/// everything is done.
///
/// Threading scheme. Workers never lock the volume and the main thread never waits for a mesh:
/// 1. A worker reads the chunk's <see cref="VoxelVolume.ChunkVersion"/>. An odd value means a write is in progress:
///    try again.
/// 2. It copies the chunk's ids and the solidity of its 1-voxel border into private memory (about 40 KB, a few
///    microseconds) and reads the version again. A different value means the copy may be torn: back to step 1.
/// 3. It meshes from the private copy only, so an edit during meshing cannot corrupt the mesh.
/// 4. On completion the version is compared once more. If the chunk or its border changed meanwhile, the mesh is
///    thrown away and the chunk goes back into the queue with its priority.
/// The scheduler's own state (queue, results, buffer pool) sits behind one short lock; no meshing happens under it.
///
/// Buffers: a worker meshes into scratch arrays of its own and copies the result into a pooled <see cref="MeshData"/>
/// whose arrays are the next power-of-two size up, so a buffer is never much larger than its mesh and a rare heavy
/// chunk does not inflate the pool. Buffers given back with <see cref="Return"/> are kept up to
/// <see cref="PoolByteBudget"/>; once the pool has seen the sizes in use, meshing allocates nothing.
/// Back-pressure: workers pause while <see cref="ReadyMeshLimit"/> non-empty results (or <see cref="ReadyByteLimit"/>
/// bytes of them) wait to be taken, so a slow consumer bounds the memory held in results. Empty results do not count
/// and use buffers without arrays.
/// </summary>
public sealed class MeshScheduler : IDisposable
{
    /// <summary>Workers stop taking new chunks while this many non-empty results wait in <see cref="TryTakeResult"/>.</summary>
    public const int ReadyMeshLimit = 64;
    /// <summary>Workers also stop while the waiting results hold this many bytes of buffers.</summary>
    public const long ReadyByteLimit = 48L << 20;
    /// <summary>Upper bound for the bytes of idle buffers kept for reuse. Buffers returned beyond it are left to the
    /// garbage collector.</summary>
    public const long PoolByteBudget = 64L << 20;

    private const byte Idle = 0, Queued = 1, Meshing = 2;
    private const int EmptyPoolLimit = 4096;

    // Buffer size classes: class k holds 256 << k vertices, 384 << k indices and 384 << k collision vertices
    // (16 KB << k in total). Class 11 covers the worst possible chunk (a 3D checkerboard: 393216 vertices).
    private const int ClassCount = 12;
    private const int ClassVertices = 256, ClassIndices = 384, ClassCollision = 384;
    private const long ClassBytes = ClassVertices * (12 + 12 + 4 + 8 + 4) + ClassIndices * 4 + ClassCollision * 12;
    private const int ScratchTrimVertices = 1 << 17; // a worker drops scratch arrays that grew beyond this
    private const int ScratchShareVertices = 1 << 16; // cap for the scratch size that workers share (see _scratchVertices)

    private readonly IChunkSource _src;
    private readonly VoxelVolume? _volume;   // non-null when _src is a VoxelVolume: workers take the specialised flat-array path
    private readonly VoxelPalette _pal;
    private readonly float _voxelSize;
    private readonly bool _shaderAo;
    private readonly Thread[] _threads;
    private readonly IReadEpochSource? _epochSrc;   // non-null when the source recycles buffers: each worker announces its reads in a slot

    // ---- guarded by _gate ----
    // Bookkeeping is keyed by chunk coordinate (any int range, negatives included). A Job lives in _jobs while the chunk is
    // Queued or Meshing or has a result that was not taken; it is pooled afterwards, so a request allocates nothing once warm.
    private sealed class Job
    {
        public Int3 Chunk;
        public byte State;          // Idle (only while a result waits), Queued (in the heap) or Meshing (a worker has it)
        public int Priority;        // valid while Queued or Meshing
        public int HeapPos;         // position in _heap while Queued
        public MeshData? Ready;     // finished result not taken yet
        public uint ReadyVersion;   // chunk version that result was built from
    }
    private readonly object _gate = new();
    private readonly Dictionary<Int3, Job> _jobs = new();
    private readonly Stack<Job> _jobPool = new();
    private Job[] _heap = new Job[64];       // binary min-heap ordered by Priority
    private int _heapCount;
    private Job[] _readyRing = new Job[64];  // FIFO of jobs that have a result (one entry per job)
    private int _ringHead, _ringCount;
    private int _readyMeshes;                // results in the ring that are not empty
    private long _readyBytes;                // buffer bytes held by those
    private int _waiting;                    // workers blocked in Monitor.Wait
    private int _pending;
    private volatile bool _stop;

    // ---- guarded by _poolGate (taken alone or inside _gate, never the other way round) ----
    private readonly object _poolGate = new();
    private readonly Stack<MeshData>[] _pools = new Stack<MeshData>[ClassCount];
    private readonly Stack<MeshData> _emptyPool = new(256); // buffers without arrays, for empty results
    private long _pooledBytes;

    // Largest scratch arrays any worker has needed so far, capped. Every worker grows its own scratch to these sizes
    // before a job, so one pass over the world warms all workers instead of each one meeting its largest chunk alone.
    private int _scratchVertices, _scratchIndices, _scratchCollision;
    private int _faultReported;
    private volatile int _collisionSplit = 1;

    /// <summary>Opt-in: sub-cells per chunk edge for collision (1, 2 or 4; default 1 = one undivided triangle list, exactly as
    /// before). Above 1 the collision quads are merged within cells of 32/n voxels and delivered grouped by cell
    /// (<see cref="MeshData.CollisionSplit"/>, <see cref="MeshData.CollisionCellEnds"/>). Set before requesting chunks.</summary>
    public int CollisionSplit { get => _collisionSplit; set => _collisionSplit = value is 2 or 4 ? value : 1; }

    private volatile Func<Int3, bool>? _collisionFilter;

    /// <summary>Opt-in: decides per chunk key whether its result carries collision triangles (true) or none (false; the mesher then skips the
    /// collision merge and the result has <see cref="MeshData.CollisionVertexCount"/> 0). Null (default): every chunk gets them, as before.
    /// Called from worker threads, so it must be pure and fast. Set before the first <see cref="Request"/>.</summary>
    /// <summary>With shader AO on: chunks for which this returns false are meshed with baked AO and no occupancy instead (null: all use shader AO). Set before the first request.</summary>
    public Func<Int3, bool>? ShaderAoFilter { get; set; }
    public Func<Int3, bool>? CollisionFilter { get => _collisionFilter; set => _collisionFilter = value; }

    private volatile bool _geometryHash;

    /// <summary>Opt-in: workers also set <see cref="MeshData.GeometryHash"/> on every non-empty result, so a renderer can tell that a re-mesh (a neighbour arrived) left the drawn geometry unchanged. Costs about 0.1 ns per byte of vertex data. Default false. Set before the first <see cref="Request"/>.</summary>
    public bool GeometryHash { get => _geometryHash; set => _geometryHash = value; }

    private volatile bool _packRender;

    /// <summary>
    /// Opt-in. When true, workers also fill the packed render form of every non-empty result
    /// (<see cref="MeshData.PackRender"/>: <see cref="MeshData.HasPacked"/> is then true), so a renderer can take it
    /// without per-vertex work on its own thread. The existing arrays are filled as before. Set it before the first
    /// <see cref="Request"/>; changing it later only affects chunks meshed afterwards. Default false.
    /// </summary>
    public bool PackRender { get => _packRender; set => _packRender = value; }

    private volatile bool _connectivity;

    /// <summary>
    /// Opt-in. When true, workers also compute the face-to-face connectivity of every chunk they mesh
    /// (<see cref="MeshData.Connectivity"/>, <see cref="MeshData.HasConnectivity"/>), for <see cref="CaveCuller"/>. Costs one flood fill
    /// over the chunk's empty voxels per mesh; the mesh itself is unchanged. Set it before the first <see cref="Request"/>.
    /// Default false: no extra work.
    /// </summary>
    public bool Connectivity { get => _connectivity; set => _connectivity = value; }

    /// <summary>Starts <paramref name="workers"/> background threads (at least 1).</summary>
    /// <param name="shaderAo">Shader-AO mode: results carry no baked ambient occlusion (faces merge by material alone,
    /// see <see cref="GreedyMesher.Build"/>'s <c>bakeAo</c>) and every non-empty result carries
    /// <see cref="MeshData.Occupancy"/> so the renderer can compute AO per fragment. False keeps the baked AO.</param>
    public MeshScheduler(VoxelVolume volume, VoxelPalette pal, float voxelSize, int workers, bool shaderAo = false)
        : this((IChunkSource)volume, pal, voxelSize, workers, shaderAo)
    {
    }

    /// <summary>As above for any <see cref="IChunkSource"/>, for example a sparse store with unbounded chunk coordinates. A
    /// <see cref="VoxelVolume"/> given here takes the same fast path as with the other constructor.</summary>
    public MeshScheduler(IChunkSource source, VoxelPalette pal, float voxelSize, int workers, bool shaderAo = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(pal);
        _src = source;
        _volume = source as VoxelVolume;
        _pal = pal;
        _voxelSize = voxelSize;
        _shaderAo = shaderAo;
        workers = Math.Max(1, workers);
        if (source is IReadEpochSource es && es.ReadSlots > 0)
        {
            if (workers > es.ReadSlots) throw new ArgumentException($"the source recycles buffers and has {es.ReadSlots} reader slots, fewer than {workers} workers", nameof(workers));
            _epochSrc = es;
        }

        for (int k = 0; k < ClassCount; k++) _pools[k] = new Stack<MeshData>(k < 8 ? 32 : 4);

        _threads = new Thread[workers];
        for (int i = 0; i < workers; i++)
        {
            int slot = i;
            _threads[i] = new Thread(() => WorkerLoop(slot)) { IsBackground = true, Name = "VoxelKit mesher " + i, Priority = ThreadPriority.BelowNormal };
            _threads[i].Start();
        }
    }

    /// <summary>Queues a chunk. Lower <paramref name="priority"/> is meshed sooner (pass the squared chunk distance to
    /// the camera). Re-requesting a queued chunk keeps one entry and takes the lower priority.
    /// A chunk outside the volume is ignored, and so is every call after <see cref="Dispose"/>.</summary>
    public void Request(Int3 chunk, int priority)
    {
        if (!_src.ChunkInBounds(chunk)) return;
        lock (_gate)
        {
            if (_stop) return;
            RequestLocked(chunk, priority);
        }
    }

    /// <summary>Queues many chunks under one lock acquisition: <c>chunks[i]</c> with <c>priorities[i]</c>, same rules as
    /// <see cref="Request"/>. Cheaper than a call per chunk while the workers contend for the lock.</summary>
    public void RequestBatch(ReadOnlySpan<Int3> chunks, ReadOnlySpan<int> priorities)
    {
        if (priorities.Length < chunks.Length) throw new ArgumentException("one priority per chunk", nameof(priorities));
        lock (_gate)
        {
            if (_stop) return;
            for (int i = 0; i < chunks.Length; i++)
                if (_src.ChunkInBounds(chunks[i])) RequestLocked(chunks[i], priorities[i]);
        }
    }

    private void RequestLocked(Int3 chunk, int priority)
    {
        if (!_jobs.TryGetValue(chunk, out Job? job))
        {
            job = _jobPool.Count > 0 ? _jobPool.Pop() : new Job();
            job.Chunk = chunk;
            job.State = Idle;
            job.Ready = null;
            _jobs.Add(chunk, job);
        }
        byte state = job.State;
        if (state == Queued)
        {
            if (priority < job.Priority)
            {
                job.Priority = priority;
                SiftUp(job.HeapPos);
            }
            return;
        }
        if (state == Meshing)
        {
            // The worker's completion check covers any edit made since it copied the chunk: an unchanged
            // version means its mesh is current as of now, a changed one sends the chunk back to the queue.
            if (priority < job.Priority) job.Priority = priority;
            return;
        }
        // A finished result that still matches the volume answers this request as well.
        if (job.Ready != null && job.ReadyVersion == _src.ChunkVersion(chunk)) return;

        job.Priority = priority;
        job.State = Queued;
        HeapPush(job);
        _pending++;
        if (_waiting > 0) Monitor.Pulse(_gate);
    }

    /// <summary>The priority <see cref="Request"/> expects for a chunk: its squared distance (in chunk units, from the
    /// chunk centre) to <paramref name="cameraChunk"/>, scaled by 64 and clamped to 1e9.</summary>
    public static int PriorityOf(Int3 chunk, Vector3 cameraChunk)
    {
        float dx = chunk.X + 0.5f - cameraChunk.X, dy = chunk.Y + 0.5f - cameraChunk.Y, dz = chunk.Z + 0.5f - cameraChunk.Z;
        float d = (dx * dx + dy * dy + dz * dz) * 64f;
        return d >= 1e9f ? 1_000_000_000 : (int)d;
    }

    /// <summary>Recomputes the priority of every chunk that is still queued from <paramref name="cameraChunk"/> (the
    /// camera in chunk units, see <see cref="PriorityOf"/>), so chunks near the camera's new position are meshed first.
    /// Chunks already being meshed or finished are not affected, and no job is added, dropped or duplicated. O(queued)
    /// under the scheduler lock (measured about 10 us for 5000 entries). Ignored after <see cref="Dispose"/>.</summary>
    public void Reprioritize(Vector3 cameraChunk)
    {
        lock (_gate)
        {
            if (_stop || _heapCount == 0) return;
            for (int i = 0; i < _heapCount; i++)
            {
                Job j = _heap[i];
                j.Priority = PriorityOf(j.Chunk, cameraChunk);
            }
            for (int i = (_heapCount >> 1) - 1; i >= 0; i--) SiftDown(i); // Floyd heapify
        }
    }

    /// <summary>Like <see cref="Reprioritize(Vector3)"/> for sources whose chunk keys are not plain chunk coordinates (for
    /// example the keyed levels of a <c>ResidencyManager</c>): <paramref name="priorityOf"/> maps a queued job's key to its new
    /// priority (smaller runs first). Called under the scheduler lock for every queued job, so keep it cheap and non-blocking.</summary>
    public void Reprioritize(Func<Int3, int> priorityOf)
    {
        ArgumentNullException.ThrowIfNull(priorityOf);
        lock (_gate)
        {
            if (_stop || _heapCount == 0) return;
            for (int i = 0; i < _heapCount; i++)
            {
                Job j = _heap[i];
                j.Priority = priorityOf(j.Chunk);
            }
            for (int i = (_heapCount >> 1) - 1; i >= 0; i--) SiftDown(i);
        }
    }

    /// <summary>Takes one finished mesh, if any. The caller owns <paramref name="data"/> until <see cref="Return"/>.
    /// Results come in the order they were finished. When the method returns false, <paramref name="data"/> is null.</summary>
    public bool TryTakeResult(out Int3 chunk, out MeshData data)
    {
        lock (_gate)
        {
            while (_ringCount > 0)
            {
                Job job = _readyRing[_ringHead];
                _readyRing[_ringHead] = null!;
                if (++_ringHead == _readyRing.Length) _ringHead = 0;
                _ringCount--;
                MeshData d = job.Ready!;
                job.Ready = null;
                _pending--;
                bool empty = d.IsEmpty;
                if (!empty)
                {
                    _readyMeshes--;
                    _readyBytes -= BufferBytes(d);
                    if (_waiting > 0 && _heapCount > 0) Monitor.Pulse(_gate);
                }

                // Stale-result drop. Races, all decided under _gate:
                // - Edit while the chunk is being meshed: not visible here. Complete() sees the version change, requeues the
                //   chunk and never publishes that mesh; this ring entry does not exist yet.
                // - Edit after the result was queued, before it is taken, followed by Request: Request found a stale
                //   _ready and queued the chunk (state Queued/Meshing, _pending already +1 for the new mesh). The old
                //   result is dropped here: its _pending unit was released above, the new mesh owns the other unit, and
                //   it will enter the ring as a fresh entry because Ready is null now. Exactly one result is taken.
                // - Two edits in a row: state stays Queued/Meshing, Request is a no-op for the second; any stale
                //   result is dropped the same way, and Complete() requeues until the version matches.
                // - Edit without a Request: state is Idle, nothing newer is coming, so the old result is delivered
                //   (the owner never asked for another mesh; dropping it would leave the chunk with no result at all).
                // The version test is a safety net: a result built from the current version is never dropped.
                // - Dispose: results still in the ring are simply lost (documented), no drop path runs, and
                //   Return() of a dropped buffer is safe under _gate (_poolGate is only ever taken inside it).
                if (job.State != Idle && job.ReadyVersion != _src.ChunkVersion(job.Chunk))
                {
                    Return(d); // back to the pool exactly once: it is no longer referenced by Ready or the ring
                    continue;
                }

                data = d;
                chunk = job.Chunk;
                if (job.State == Idle) ReleaseJob(job); // nothing queued or running for it any more
                return true;
            }
            chunk = default;
            data = null!;
            return false;
        }
    }

    /// <summary>Gives a buffer back to the pool. Do not touch it afterwards.</summary>
    public void Return(MeshData data)
    {
        if (data == null) return;
        int k = ClassOf(data);
        lock (_poolGate)
        {
            if (k == -1)
            {
                if (_emptyPool.Count < EmptyPoolLimit) _emptyPool.Push(data);
            }
            else if (k >= 0 && _pooledBytes + (ClassBytes << k) <= PoolByteBudget)
            {
                _pools[k].Push(data);
                _pooledBytes += ClassBytes << k;
            }
            // else: not one of ours, or the pool is full; the garbage collector takes it
        }
    }

    /// <summary>Chunks queued or being meshed, plus results not yet taken. 0 means the scheduler is idle and drained.</summary>
    public int Pending => Volatile.Read(ref _pending);

    /// <summary>Stops the workers and waits for them. Safe to call twice. Results that were not taken are lost.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _stop = true;
            Monitor.PulseAll(_gate);
        }
        foreach (Thread t in _threads)
            if (t != Thread.CurrentThread) t.Join();
    }

    // ---------------------------------------------------------------- workers

    private void WorkerLoop(int slot)
    {
        var ctx = new MesherContext();
        var scratch = new MeshData();
        Job? job = null;
        MeshData? done = null;
        uint doneVersion = 0;
        while (true)
        {
            lock (_gate)
            {
                if (done != null) Complete(job!, done, doneVersion, slot);
                while (!_stop && (_heapCount == 0 || _readyMeshes >= ReadyMeshLimit || _readyBytes >= ReadyByteLimit))
                {
                    _waiting++;
                    Monitor.Wait(_gate);
                    _waiting--;
                }
                if (_stop) return;
                job = HeapPop();
                job.State = Meshing;
            }
            long a0 = StreamingAllocProbe.Begin();
            done = _volume != null
                ? MeshOne(new VolumeChunkSource(_volume), ctx, ref scratch, job.Chunk, slot, out doneVersion)
                : MeshOne(_src, ctx, ref scratch, job.Chunk, slot, out doneVersion);
            StreamingAllocProbe.End(AllocKind.Mesh, a0);
            if (done == null) return; // stopping
        }
    }

    /// <summary>Copies and meshes one chunk outside the lock. Returns null only when the scheduler is stopping.</summary>
    private MeshData? MeshOne<TSrc>(TSrc src, MesherContext ctx, ref MeshData scratch, Int3 chunk, int slot, out uint version) where TSrc : IChunkSource
    {
        var spin = new SpinWait();
        bool anySolid;
        while (true)
        {
            if (_stop)
            {
                version = 0;
                return null;
            }
            bool ok = false;
            _epochSrc?.EnterRead(slot);           // slots and buffers the source recycles stay put until ExitRead
            try
            {
                version = src.ChunkVersion(chunk);
                anySolid = false;
                if ((version & 1) == 0)
                {
                    anySolid = ctx.LoadChunk(src, chunk);
                    Thread.MemoryBarrier(); // every load of the copy happens before the version is read again
                    ok = src.ChunkVersion(chunk) == version;
                }
            }
            finally { _epochSrc?.ExitRead(slot); }
            if (ok) break;
            spin.SpinOnce(); // the writer is in the middle of an edit; edits are short
        }

        try
        {
            bool withConn = _connectivity;
            ushort conn = withConn ? ctx.ComputeConnectivity() : ChunkConnectivity.AllConnected;
            MeshData result = anySolid && ctx.BuildFaces() ? EmitAndCopy(ctx, ref scratch, chunk) : RentEmpty();
            result.HasConnectivity = withConn;
            result.Connectivity = conn;
            return result;
        }
        catch (Exception e)
        {
            // A worker must not take the process down, and the chunk must still complete or Pending never reaches 0.
            // The chunk is delivered empty (invisible) and the first failure is reported.
            if (Interlocked.Exchange(ref _faultReported, 1) == 0)
                Console.Error.WriteLine($"VoxelKit: meshing chunk ({chunk.X}, {chunk.Y}, {chunk.Z}) failed; it is shown empty. {e}");
            scratch = new MeshData();
            return RentEmpty();
        }
    }

    /// <summary>Merges the loaded chunk into the worker's scratch arrays and copies the result into a pooled buffer
    /// of the fitting size class.</summary>
    private MeshData EmitAndCopy(MesherContext ctx, ref MeshData scratch, Int3 chunk)
    {
        scratch.Clear();
        scratch.EnsureVertexCapacity(Volatile.Read(ref _scratchVertices));
        scratch.EnsureIndexCapacity(Volatile.Read(ref _scratchIndices));
        scratch.EnsureCollisionCapacity(Volatile.Read(ref _scratchCollision));
        int split = _collisionSplit;
        int lengths = scratch.Positions.Length + scratch.Indices.Length + scratch.CollisionTris.Length;
        var cf = _collisionFilter;
        bool shaderAo = _shaderAo && (ShaderAoFilter?.Invoke(chunk) ?? true);
        ctx.Emit(_pal, _voxelSize, scratch, withCollision: cf == null || cf(chunk), 0, 0, 0, bakeAo: !shaderAo, collisionSplit: split);
        if (scratch.Positions.Length + scratch.Indices.Length + scratch.CollisionTris.Length != lengths)
        {
            // This chunk was bigger than anything before: tell the other workers.
            lock (_poolGate)
            {
                _scratchVertices = Math.Max(_scratchVertices, Math.Min(scratch.Positions.Length, ScratchShareVertices));
                _scratchIndices = Math.Max(_scratchIndices, Math.Min(scratch.Indices.Length, ScratchShareVertices / 2 * 3));
                _scratchCollision = Math.Max(_scratchCollision, Math.Min(scratch.CollisionTris.Length, ScratchShareVertices / 2 * 3));
            }
        }

        int v = scratch.VertexCount, i = scratch.IndexCount, c = scratch.CollisionVertexCount;
        MeshData data = Rent(v, c);
        scratch.Positions.AsSpan(0, v).CopyTo(data.Positions);
        scratch.Normals.AsSpan(0, v).CopyTo(data.Normals);
        scratch.Colors.AsSpan(0, v).CopyTo(data.Colors);
        scratch.Params.AsSpan(0, v).CopyTo(data.Params);
        scratch.Metallic.AsSpan(0, v).CopyTo(data.Metallic);
        scratch.Indices.AsSpan(0, i).CopyTo(data.Indices);
        if (split > 1) scratch.CopyCollisionGrouped(data, split);
        else { scratch.CollisionTris.AsSpan(0, c).CopyTo(data.CollisionTris); data.CollisionSplit = 1; }
        data.VertexCount = v;
        data.IndexCount = i;
        data.CollisionVertexCount = c;
        data.HasPacked = false; // a pooled buffer may carry the previous result's packed form
        if (_packRender)
        {
            // sized to the pooled buffer's class (not to this mesh), so results of one class keep their arrays and PackRender never reallocates
            int cap = data.Positions.Length;
            if (data.PackedPosNrm == null || data.PackedPosNrm.Length < cap) data.PackedPosNrm = new uint[cap];
            if (data.PackedMat == null || data.PackedMat.Length < cap) data.PackedMat = new ushort[cap];
            data.PackRender(_voxelSize);
        }
        if (_geometryHash) data.ComputeGeometryHash();
        data.HasOccupancy = false;
        if (shaderAo)
        {
            data.Occupancy ??= new byte[MeshData.OccupancyBytes];
            ctx.CopyOccupancy(data.Occupancy);
            data.HasOccupancy = true;
        }

        if (scratch.Positions.Length > ScratchTrimVertices) scratch = new MeshData(); // do not keep a freak size forever
        return data;
    }

    /// <summary>Called under _gate when a worker has finished a chunk.</summary>
    private void Complete(Job job, MeshData data, uint version, int slot)
    {
        _epochSrc?.EnterRead(slot);
        uint now;
        try { now = _src.ChunkVersion(job.Chunk); }
        finally { _epochSrc?.ExitRead(slot); }
        if (now != version)
        {
            // Stale: the chunk or its border changed after the copy was taken.
            Return(data);
            job.State = Queued;
            HeapPush(job);
            return;
        }

        job.State = Idle;
        MeshData? old = job.Ready;
        if (old != null)
        {
            // An older result was never taken: replace it in place, it keeps its position in the ring.
            if (!old.IsEmpty)
            {
                _readyMeshes--;
                _readyBytes -= BufferBytes(old);
            }
            Return(old);
            _pending--;
        }
        else
        {
            if (_ringCount == _readyRing.Length) GrowRing();
            int tail = _ringHead + _ringCount;
            if (tail >= _readyRing.Length) tail -= _readyRing.Length;
            _readyRing[tail] = job;
            _ringCount++;
        }
        job.Ready = data;
        job.ReadyVersion = version;
        if (!data.IsEmpty)
        {
            _readyMeshes++;
            _readyBytes += BufferBytes(data);
        }
    }

    private void GrowRing()
    {
        var bigger = new Job[_readyRing.Length * 2];
        for (int i = 0; i < _ringCount; i++)
        {
            int k = _ringHead + i;
            if (k >= _readyRing.Length) k -= _readyRing.Length;
            bigger[i] = _readyRing[k];
        }
        _readyRing = bigger;
        _ringHead = 0;
    }

    /// <summary>Drops a job that has nothing queued, running or waiting, and keeps the record for reuse.</summary>
    private void ReleaseJob(Job job)
    {
        _jobs.Remove(job.Chunk);
        job.Ready = null;
        _jobPool.Push(job);
    }

    // ---------------------------------------------------------------- buffers

    /// <summary>A buffer of the smallest class that holds the given counts.</summary>
    private MeshData Rent(int vertices, int collisionVertices)
    {
        int k = 0;
        while (k < ClassCount - 1 && ((ClassVertices << k) < vertices || (ClassCollision << k) < collisionVertices)) k++;
        lock (_poolGate)
        {
            if (_pools[k].TryPop(out MeshData? pooled))
            {
                _pooledBytes -= ClassBytes << k;
                return pooled;
            }
        }
        if (StreamingAllocProbe.Enabled) StreamingAllocProbe.NoteMeshBufferMiss(k);
        var data = new MeshData();
        data.EnsureVertexCapacity(Math.Max(ClassVertices << k, vertices));
        data.EnsureIndexCapacity(Math.Max(ClassIndices << k, vertices / 4 * 6));
        data.EnsureCollisionCapacity(Math.Max(ClassCollision << k, collisionVertices));
        return data;
    }

    private MeshData RentEmpty()
    {
        lock (_poolGate)
        {
            if (_emptyPool.TryPop(out MeshData? pooled))
            {
                pooled.Clear();
                return pooled;
            }
        }
        return new MeshData();
    }

    /// <summary>Size class of a buffer: -1 when it has no arrays, -2 when its arrays are not the exact sizes of a
    /// class (a buffer that was not rented here).</summary>
    private static int ClassOf(MeshData d)
    {
        int len = d.Positions.Length;
        if (len == 0) return d.Indices.Length == 0 && d.CollisionTris.Length == 0 ? -1 : -2;
        if (len < ClassVertices || !BitOperations.IsPow2(len)) return -2;
        int k = BitOperations.Log2((uint)len) - BitOperations.Log2(ClassVertices);
        if (k >= ClassCount) return -2;
        bool exact = d.Normals.Length == len && d.Colors.Length == len && d.Params.Length == len && d.Metallic.Length == len &&
                     d.Indices.Length == ClassIndices << k && d.CollisionTris.Length == ClassCollision << k;
        return exact ? k : -2;
    }

    private static long BufferBytes(MeshData d) =>
        (long)d.Positions.Length * (12 + 12 + 4 + 8 + 4) + (long)d.Indices.Length * 4 + (long)d.CollisionTris.Length * 12;

    // ---------------------------------------------------------------- priority queue

    private void HeapPush(Job job)
    {
        if (_heapCount == _heap.Length) Array.Resize(ref _heap, _heap.Length * 2);
        int i = _heapCount++;
        _heap[i] = job;
        job.HeapPos = i;
        SiftUp(i);
    }

    private Job HeapPop()
    {
        Job top = _heap[0];
        Job last = _heap[--_heapCount];
        _heap[_heapCount] = null!;
        if (_heapCount > 0)
        {
            _heap[0] = last;
            last.HeapPos = 0;
            SiftDown(0);
        }
        return top;
    }

    private void SiftUp(int i)
    {
        Job job = _heap[i];
        int p = job.Priority;
        while (i > 0)
        {
            int parent = (i - 1) >> 1;
            Job pj = _heap[parent];
            if (pj.Priority <= p) break;
            _heap[i] = pj;
            pj.HeapPos = i;
            i = parent;
        }
        _heap[i] = job;
        job.HeapPos = i;
    }

    private void SiftDown(int i)
    {
        Job job = _heap[i];
        int p = job.Priority;
        int n = _heapCount;
        while (true)
        {
            int child = 2 * i + 1;
            if (child >= n) break;
            if (child + 1 < n && _heap[child + 1].Priority < _heap[child].Priority) child++;
            Job cj = _heap[child];
            if (cj.Priority >= p) break;
            _heap[i] = cj;
            cj.HeapPos = i;
            i = child;
        }
        _heap[i] = job;
        job.HeapPos = i;
    }
}
