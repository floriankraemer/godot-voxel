using System.Collections.Concurrent;
using System.Numerics;

namespace VoxelKit;

/// <summary>State of one (chunk, level) in a <see cref="ResidencyManager"/>.</summary>
public enum ResidencyState : byte
{
    /// <summary>Wanted; waiting for the generator (or for the uniform fast path).</summary>
    Requested,
    /// <summary>A generator job is running or queued.</summary>
    Generating,
    /// <summary>Resident in its level's <see cref="SparseVolume"/>; not meshed (yet).</summary>
    Installed,
    /// <summary>Meshed and ready to be shown, not shown.</summary>
    Meshed,
    /// <summary>Part of the display set (an empty chunk is displayed without a visible mesh).</summary>
    Displayed,
    /// <summary>Being removed (only seen inside <see cref="ResidencyManager.Update"/>).</summary>
    Evicting,
}

/// <summary>One change of the display set, from <see cref="ResidencyManager.Events"/>.</summary>
/// <param name="Show">True: show (or replace the mesh of) the chunk. False: hide it.</param>
/// <param name="Chunk">Chunk coordinates in units of 32 * 2^Lod voxels.</param>
/// <param name="Lod">Level (0 = full resolution).</param>
/// <param name="Mesh">The mesh for a Show, in chunk-local coordinates at the base voxel size (scale the instance by 2^Lod).
/// Valid until the next <see cref="ResidencyManager.Update"/>: upload it before that. Null for a Hide.</param>
public readonly record struct DisplayEvent(bool Show, Int3 Chunk, int Lod, MeshData? Mesh);

/// <summary>Runs generator jobs off the main thread. See <see cref="GenerationWorkers"/>.</summary>
public interface IGenerationExecutor : IDisposable
{
    /// <summary>Runs <paramref name="job"/> on any thread, later. Jobs must not be run on the caller's stack inside
    /// <see cref="ResidencyManager.Update"/> unless the executor is a test double.</summary>
    void Post(Action job);
}

/// <summary>A small FIFO pool of background threads for generator jobs (the manager decides the order it posts them in).</summary>
public sealed class GenerationWorkers : IGenerationExecutor
{
    private readonly Queue<Action> _q = new();
    private readonly Thread[] _threads;
    private bool _stop;

    /// <summary>Starts <paramref name="count"/> (at least 1) below-normal-priority background threads.</summary>
    public GenerationWorkers(int count)
    {
        _threads = new Thread[Math.Max(1, count)];
        for (int i = 0; i < _threads.Length; i++)
        {
            _threads[i] = new Thread(Loop) { IsBackground = true, Name = "VoxelKit generator " + i, Priority = ThreadPriority.BelowNormal };
            _threads[i].Start();
        }
    }

    /// <inheritdoc/>
    public void Post(Action job)
    {
        lock (_q)
        {
            if (_stop) return;
            _q.Enqueue(job);
            Monitor.Pulse(_q);
        }
    }

    private void Loop()
    {
        while (true)
        {
            Action job;
            lock (_q)
            {
                while (_q.Count == 0)
                {
                    if (_stop) return;
                    Monitor.Wait(_q);
                }
                job = _q.Dequeue();
            }
            job();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_q)
        {
            _stop = true;
            _q.Clear();
            Monitor.PulseAll(_q);
        }
        foreach (Thread t in _threads) if (t != Thread.CurrentThread) t.Join();
    }
}

/// <summary>Settings of a <see cref="ResidencyManager"/>. Every value has a default; set what you need.</summary>
public sealed class ResidencyOptions
{
    /// <summary>Shape of the clipmap (levels, radii, hysteresis).</summary>
    public ClipmapOptions Clipmap { get; init; } = new();
    /// <summary>Edge length of a level-0 voxel in world units (metres). Focus and velocity are given in these units.</summary>
    public float VoxelSize { get; init; } = Constants.WorldVoxelSize;
    /// <summary>Mesher threads (default: cores - 2, at least 1).</summary>
    public int MeshWorkers { get; init; } = Math.Max(1, Environment.ProcessorCount - 2);
    /// <summary>Generator threads when <see cref="Executor"/> is null (default 2).</summary>
    public int GenerationWorkers { get; init; } = 2;
    /// <summary>Own executor for generator jobs (the manager does not dispose it). Null: a <see cref="GenerationWorkers"/> pool.</summary>
    public IGenerationExecutor? Executor { get; init; }
    /// <summary>Generator jobs queued or running at once (default 16): the rest wait in the manager, in priority order.</summary>
    public int MaxGeneratorJobs { get; init; } = 16;
    /// <summary>Finished non-uniform chunks installed per Update (default 32).</summary>
    public int MaxInstallsPerUpdate { get; init; } = 32;
    /// <summary>Requested chunks checked for the uniform fast path (and installed that way) per Update (default 4096).</summary>
    public int MaxUniformPerUpdate { get; init; } = 4096;
    /// <summary>Mesh jobs requested per Update (default 256).</summary>
    public int MaxMeshRequestsPerUpdate { get; init; } = 256;
    /// <summary>Parents re-derived from edited children per Update (default 2).</summary>
    public int MaxRederivePerUpdate { get; init; } = 2;
    /// <summary>Priority looks this far ahead along the velocity (default 0.5 s).</summary>
    public float LeadSeconds { get; init; } = 0.5f;
    /// <summary>Longest lead in metres (default 20).</summary>
    public float MaxLeadMetres { get; init; } = 20f;
    /// <summary>A waiting chunk gains this many squared chunk distances of priority per second within its level (default 16).</summary>
    public float AgingPerSecond { get; init; } = 16f;
    /// <summary>The id a non-resident chunk reads as: non-zero (default 1) keeps wasted border faces away.</summary>
    public byte MissingSolidId { get; init; } = 1;
    /// <summary>Bit-pack chunks at rest in the per-level <see cref="SparseVolume"/>s (default true).</summary>
    public bool PackedStorage { get; init; } = true;

    /// <summary>Test hook: return false to hold a finished mesh back (it is offered again next Update).</summary>
    internal Func<int, Int3, bool>? AcceptMeshHook { get; init; }
}

/// <summary>Counts from <see cref="ResidencyManager.GetStats"/>.</summary>
public sealed class ResidencyStats
{
    /// <summary>Resident chunks per level.</summary>
    public int[] Resident = [];
    /// <summary>Chunks displayed per level (including empty ones).</summary>
    public int[] Displayed = [];
    /// <summary>Total records (resident or on the way).</summary>
    public int Records;
    /// <summary>Waiting for the generator.</summary>
    public int Requested;
    /// <summary>Generator jobs queued or running.</summary>
    public int Generating;
    /// <summary>Mesh jobs queued, running or waiting for pickup.</summary>
    public int MeshPending;
    /// <summary>Approximate bytes of chunk payload in all levels.</summary>
    public long PayloadBytes;
}

/// <summary>
/// Streaming and level-of-detail residency for an unbounded world. Engine-independent: no Godot types. Owns one
/// <see cref="SparseVolume"/> per level, the game's <see cref="IVoxelGenerator"/>, a generator job queue and one
/// <see cref="MeshScheduler"/>, and produces the <b>display set</b> as <see cref="DisplayEvent"/>s for a renderer.
///
/// <para><b>Per frame.</b> Call <see cref="Update"/> with the focus (camera or player, metres) and its velocity, then read
/// <see cref="Events"/>: Show uploads (or replaces) the mesh of a chunk, Hide removes it. All calls are main thread.
/// Budgets (see <see cref="ResidencyOptions"/>) bound the work of one Update.</para>
///
/// <para><b>Layout.</b> A <see cref="ClipmapLayout"/> decides which chunks of which level are wanted. Level n chunks are
/// 32 * 2^n voxels wide; <c>level 0</c> is full resolution. Mesh positions are chunk-local at the base voxel size: the
/// renderer scales a level-n chunk by 2^n and places it at <c>chunk * 32 * 2^n * VoxelSize</c>.</para>
///
/// <para><b>State per (chunk, level)</b>: Requested → Generating → Installed → Meshed → Displayed → Evicting
/// (<see cref="ResidencyState"/>). Every request gets a new generation number; a generator result is installed only when
/// its record still exists with that number and is still Generating. A mesh result is accepted only when the chunk is
/// still resident, still has a mesh job pending and is still wanted (or displayed). A finished mesh job for an evicted
/// chunk is therefore dropped (the sparse store reports version 0 for it and the scheduler still delivers it).</para>
///
/// <para><b>Why one keyed scheduler.</b> <see cref="MeshScheduler"/> takes one <see cref="IChunkSource"/> and one set of
/// worker threads. Nine schedulers would mean nine thread sets and nine queues with no shared priority. Instead the
/// levels are presented as one source whose chunk key is <c>(x, y + lod * 2^24, z)</c> (meshes are chunk-local, so the
/// offset never reaches the output), and coarse-first order is just the request priority.</para>
///
/// <para><b>Generation.</b> A priority queue in the manager (coarse levels first, then distance from the velocity-led
/// focus with an aging boost) feeds at most <see cref="ResidencyOptions.MaxGeneratorJobs"/> jobs into a small dedicated
/// <see cref="GenerationWorkers"/> pool (default 2 threads). Uniform chunks (<see cref="IVoxelGenerator.TryGetUniform"/>)
/// are installed immediately on the main thread without a job. A shared lane inside the mesher workers was rejected:
/// it would put generator code into the hot mesher loop and lets one slow generator starve meshing; two small pools cost
/// two idle-most-of-the-time threads.</para>
///
/// <para><b>Display set.</b> A chunk is shown when meshed. A displayed chunk that stops being wanted stays until what
/// replaces it is ready: all wanted finer chunks inside it are meshed (then it is hidden and they are shown in the same
/// Update), or the wanted coarser chunk that covers it is meshed. The shown chunks tile space without overlap except
/// within one Update's event list, and a point that was displayed and is still inside the outermost level never becomes
/// undisplayed. Every Show of an already displayed chunk replaces its mesh (it was remeshed).</para>
///
/// <para><b>Edits.</b> Edit level 0 through <c>Volume(0)</c> (its dirty chunks are remeshed automatically) and call
/// <see cref="NotifyEdited"/>: resident ancestors are re-derived lazily with <see cref="LodDownsample"/> (a parent cell is
/// solid when at least 2 of its 8 child cells are, material = most common solid child material), octants without a
/// resident child keep their generator data. An ancestor that is not resident is generated fresh later and does not
/// see the edit until the persistence layer supplies saved children (not part of this class yet).</para>
/// </summary>
public sealed class ResidencyManager : IDisposable
{
    private sealed class Rec
    {
        public int Lod;
        public Int3 C;
        public int Gen;
        public ResidencyState State;
        public bool Wanted;
        public bool MeshPending;
        public bool Air;            // resident and uniform id 0: never meshed, displayed as nothing
        public bool Visible;        // a Show event is outstanding (not hidden since)
        public MeshData? Mesh;      // Meshed: the mesh waiting to be shown
        public float RequestedAt;
    }

    private struct Entry { public Rec R; public int Gen; public double Key; }

    private sealed class PriList
    {
        public readonly List<Entry> L = [];
        public int Head;
        public int Count => L.Count - Head;
        public void Compact() { if (Head > 1024 && Head > L.Count / 2) { L.RemoveRange(0, Head); Head = 0; } }
    }

    private readonly struct GenDone(Rec rec, int gen, byte[] buf)
    {
        public readonly Rec Rec = rec;
        public readonly int Gen = gen;
        public readonly byte[] Buf = buf;
    }

    private readonly ResidencyOptions _o;
    private readonly IVoxelGenerator _gen;
    private readonly ClipmapLayout _layout;
    private readonly int _levels;
    private readonly SparseVolume[] _vols;
    private readonly LodChunkSource _src;
    private readonly MeshScheduler _sched;
    private readonly IGenerationExecutor _exec;
    private readonly bool _ownsExec;
    private readonly Dictionary<Int3, Rec>[] _recs;
    private readonly ConcurrentQueue<GenDone> _done = new();
    private readonly ConcurrentQueue<byte[]> _bufPool = new();
    private readonly PriList[] _unprobed, _ready;      // per level: coarse levels are served first, so no global sort is needed
    private readonly bool[] _listDirty;
    private readonly Int3[] _lastSort;
    private readonly Queue<Rec> _needMesh = new();
    private readonly HashSet<Rec> _obsolete = [];
    private readonly HashSet<Rec> _pendingShow = [];
    private readonly HashSet<ChunkKey> _stale = [];
    private readonly List<(int Lod, Int3 C, MeshData M)> _held = [];
    private readonly List<DisplayEvent> _events = [];
    private readonly List<MeshData> _shown = [];
    private readonly List<Rec> _scratch = [];
    private readonly List<Rec> _leaves = [];
    private readonly Dictionary<Rec, List<Rec>> _groups = [];
    private readonly Stack<List<Rec>> _listPool = new();
    private readonly byte[] _rederive = new byte[VoxelVolume.ChunkVolume];
    private int _faultReported;
    internal int StaleGenerationsDropped, StaleMeshesDropped;
    private readonly byte[] _childBuf = new byte[VoxelVolume.ChunkVolume];
    private int _inFlight, _requestedCount, _meshPendingCount, _nextGen = 1;
    private bool _displayDirty;
    private Vector3 _led;
    private float _time;
    private int _tick;
    private bool _disposed;

    private readonly record struct ChunkKey(int Lod, Int3 C);

    /// <summary>Creates the manager. Nothing is requested until the first <see cref="Update"/>.</summary>
    /// <param name="generator">Terrain source, called from worker threads.</param>
    /// <param name="palette">Materials for meshing.</param>
    public ResidencyManager(IVoxelGenerator generator, VoxelPalette palette, ResidencyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentNullException.ThrowIfNull(palette);
        _o = options ?? new ResidencyOptions();
        _gen = generator;
        _layout = new ClipmapLayout(_o.Clipmap);
        _levels = _layout.Levels;
        _vols = new SparseVolume[_levels];
        _unprobed = new PriList[_levels];
        _ready = new PriList[_levels];
        _listDirty = new bool[_levels];
        _lastSort = new Int3[_levels];
        for (int n = 0; n < _levels; n++) { _unprobed[n] = new PriList(); _ready[n] = new PriList(); _lastSort[n] = new Int3(int.MinValue, 0, 0); }
        _recs = new Dictionary<Int3, Rec>[_levels];
        for (int n = 0; n < _levels; n++)
        {
            _vols[n] = new SparseVolume(MissingNeighbor.Solid, _o.PackedStorage, _o.MissingSolidId);
            _recs[n] = [];
        }
        _src = new LodChunkSource(_vols);
        _sched = new MeshScheduler(_src, palette, _o.VoxelSize, _o.MeshWorkers);
        _exec = _o.Executor ?? new GenerationWorkers(_o.GenerationWorkers);
        _ownsExec = _o.Executor == null;
    }

    /// <summary>The layout (read-only use: queries and centres).</summary>
    public ClipmapLayout Layout => _layout;
    /// <summary>The chunk store of a level. Edit level 0 here (<see cref="SparseVolume.Set"/>), then call <see cref="NotifyEdited"/>.</summary>
    public SparseVolume Volume(int level) => _vols[level];
    /// <summary>Changes of the display set made by the last <see cref="Update"/>. Replaced by the next call.</summary>
    public IReadOnlyList<DisplayEvent> Events => _events;

    /// <summary>True when nothing is waiting: no chunk requested or generating, no mesh pending, no swap or re-derive outstanding.</summary>
    public bool Settled =>
        _requestedCount == 0 && _inFlight == 0 && _meshPendingCount == 0 && _obsolete.Count == 0 && _pendingShow.Count == 0 &&
        _stale.Count == 0 && !_displayDirty && _needMesh.Count == 0 && _held.Count == 0 && _done.IsEmpty && _sched.Pending == 0 && !HasDirty();

    private bool HasDirty()
    {
        for (int n = 0; n < _levels; n++) if (_vols[n].DirtyCount > 0) return true;
        return false;
    }

    /// <summary>State of a chunk, or null when the manager holds no record of it.</summary>
    public ResidencyState? StateOf(int lod, Int3 chunk) =>
        (uint)lod < (uint)_levels && _recs[lod].TryGetValue(chunk, out Rec? r) ? r.State : null;

    /// <summary>True when the chunk is part of the display set.</summary>
    public bool IsDisplayed(int lod, Int3 chunk) => StateOf(lod, chunk) == ResidencyState.Displayed;

    /// <summary>Calls <paramref name="visit"/> for every chunk in the display set.</summary>
    public void ForEachDisplayed(Action<int, Int3> visit)
    {
        for (int n = 0; n < _levels; n++)
            foreach (Rec r in _recs[n].Values) if (r.State == ResidencyState.Displayed) visit(n, r.C);
    }

    /// <summary>Counts per level and totals.</summary>
    public ResidencyStats GetStats()
    {
        var s = new ResidencyStats { Resident = new int[_levels], Displayed = new int[_levels] };
        for (int n = 0; n < _levels; n++)
        {
            s.Resident[n] = _vols[n].ResidentCount;
            s.Records += _recs[n].Count;
            foreach (Rec r in _recs[n].Values) if (r.State == ResidencyState.Displayed) s.Displayed[n]++;
            s.PayloadBytes += _vols[n].GetStats().PayloadBytes;
        }
        s.Requested = _requestedCount;
        s.Generating = _inFlight;
        s.MeshPending = _meshPendingCount;
        return s;
    }

    /// <summary>
    /// Marks the ancestors (levels 1 and up) of an edited level-0 chunk stale. Resident ancestors are re-derived from
    /// their resident children during the next Updates (<see cref="ResidencyOptions.MaxRederivePerUpdate"/> per call).
    /// </summary>
    public void NotifyEdited(Int3 lod0Chunk)
    {
        Int3 c = lod0Chunk;
        for (int n = 1; n < _levels; n++)
        {
            c = ClipmapLayout.Parent(c);
            _stale.Add(new ChunkKey(n, c));
        }
    }

    // ------------------------------------------------------------------------------------------------ Update

    /// <summary>
    /// Advances streaming by one frame. <paramref name="focus"/> and <paramref name="velocity"/> are in world units
    /// (metres per second for velocity). Fills <see cref="Events"/>.
    /// </summary>
    public void Update(Vector3 focus, Vector3 velocity, float deltaSeconds)
    {
        if (_disposed) return;
        _tick++;
        _time += Math.Max(0, deltaSeconds);

        // meshes handed out last time are uploaded by now
        foreach (MeshData m in _shown) _sched.Return(m);
        _shown.Clear();
        _events.Clear();

        float inv = 1f / _o.VoxelSize;
        Vector3 focusVox = focus * inv;
        Vector3 lead = velocity * _o.LeadSeconds;
        float ll = lead.Length();
        if (ll > _o.MaxLeadMetres) lead *= _o.MaxLeadMetres / ll;
        _led = focusVox + lead * inv;

        uint changed = _layout.Recentre(focusVox);
        if (changed != 0) ApplyLayout(changed | changed << 1);

        ProcessGenerated();
        ProbeAndDispatch();
        Rederive();
        RequestMeshes();
        TakeMeshes();
        if (_displayDirty) EvaluateDisplay();
    }

    // ------------------------------------------------------------------------------------------------ layout changes

    private void ApplyLayout(uint mask)
    {
        _displayDirty = true;
        for (int n = 0; n < _levels; n++)
        {
            if ((mask & 1u << n) == 0) continue;
            Dictionary<Int3, Rec> level = _recs[n];
            _layout.Footprint(n, out Int3 a, out Int3 b);

            // 1. everything in the box: wanted or not
            for (int z = a.Z; z < b.Z; z++)
                for (int y = a.Y; y < b.Y; y++)
                    for (int x = a.X; x < b.X; x++)
                    {
                        var c = new Int3(x, y, z);
                        bool desired = !_layout.InHole(n, c);
                        level.TryGetValue(c, out Rec? r);
                        if (desired)
                        {
                            if (r == null) Create(n, c);
                            else if (!r.Wanted) MakeWanted(r);
                        }
                        else if (r != null && r.Wanted) MakeUnwanted(r);
                    }

            // 2. records outside the box
            _scratch.Clear();
            foreach (Rec r in level.Values)
                if (!_layout.InFootprint(n, r.C)) _scratch.Add(r);
            foreach (Rec r in _scratch)
            {
                if (r.Wanted) MakeUnwanted(r);
                // a displayed chunk stays until what covers it is ready (EvaluateDisplay), a generating one is dropped
                // when its result arrives
                if (r.State is ResidencyState.Displayed or ResidencyState.Generating) continue;
                if (!level.ContainsKey(r.C)) continue;
                Evict(r);
            }
        }
    }

    private void Create(int lod, Int3 c)
    {
        var r = new Rec { Lod = lod, C = c, Gen = _nextGen++, State = ResidencyState.Requested, Wanted = true, RequestedAt = _time };
        _recs[lod].Add(c, r);
        _requestedCount++;
        _unprobed[lod].L.Add(new Entry { R = r, Gen = r.Gen, Key = 0 });
        _listDirty[lod] = true;
    }

    private void MakeWanted(Rec r)
    {
        r.Wanted = true;
        _obsolete.Remove(r);
        switch (r.State)
        {
            case ResidencyState.Installed:
                if (r.Air) { r.State = ResidencyState.Meshed; _pendingShow.Add(r); }
                else if (!r.MeshPending) _needMesh.Enqueue(r);
                break;
            case ResidencyState.Meshed: _pendingShow.Add(r); break;
        }
        _displayDirty = true;
    }

    private void MakeUnwanted(Rec r)
    {
        r.Wanted = false;
        _pendingShow.Remove(r);
        switch (r.State)
        {
            case ResidencyState.Requested:
                _requestedCount--;
                _recs[r.Lod].Remove(r.C);   // queue entries are skipped lazily (the record is gone)
                r.State = ResidencyState.Evicting;
                break;
            case ResidencyState.Meshed:
                DropMesh(r);
                r.State = ResidencyState.Installed;
                break;
            case ResidencyState.Displayed:
                _obsolete.Add(r);
                break;
        }
        _displayDirty = true;
    }

    private void DropMesh(Rec r)
    {
        if (r.Mesh != null) { _sched.Return(r.Mesh); r.Mesh = null; }
    }

    private void Evict(Rec r)
    {
        if (r.State == ResidencyState.Evicting) return;
        if (r.State >= ResidencyState.Installed && r.State != ResidencyState.Evicting) _vols[r.Lod].EvictChunk(r.C);
        DropMesh(r);
        if (r.State == ResidencyState.Requested) _requestedCount--;
        r.State = ResidencyState.Evicting;
        r.Wanted = false;
        _obsolete.Remove(r);
        _pendingShow.Remove(r);
        _recs[r.Lod].Remove(r.C);
        // a pending mesh job is delivered later and dropped: no record, or a record without MeshPending
        if (r.MeshPending) { r.MeshPending = false; _meshPendingCount--; }
    }

    // ------------------------------------------------------------------------------------------------ generation

    private bool EntryValid(in Entry e) =>
        e.R.Gen == e.Gen && e.R.State == ResidencyState.Requested && _recs[e.R.Lod].TryGetValue(e.R.C, out Rec? cur) && ReferenceEquals(cur, e.R);

    private double KeyOf(Rec r)
    {
        double chunk = 1.0 / (1 << r.Lod) / 32.0;
        double dx = (r.C.X + 0.5) - _led.X * chunk, dy = (r.C.Y + 0.5) - _led.Y * chunk, dz = (r.C.Z + 0.5) - _led.Z * chunk;
        double d2 = dx * dx + dy * dy + dz * dz - (_time - r.RequestedAt) * _o.AgingPerSecond;
        if (d2 < 0) d2 = 0;
        return d2;
    }

    private void SortList(PriList l)
    {
        // drop entries whose chunk is gone (evicted, re-requested) while we are at it, then order by priority
        int w = 0;
        for (int i = l.Head; i < l.L.Count; i++)
        {
            Entry e = l.L[i];
            if (!EntryValid(e)) continue;
            e.Key = KeyOf(e.R);
            l.L[w++] = e;
        }
        l.L.RemoveRange(w, l.L.Count - w);
        l.L.Sort(0, l.L.Count, EntryComparer.Instance);
        l.Head = 0;
    }

    private sealed class EntryComparer : IComparer<Entry>
    {
        public static readonly EntryComparer Instance = new();
        public int Compare(Entry x, Entry y) => x.Key.CompareTo(y.Key);
    }

    private void SortIfNeeded(int n)
    {
        var chunk = new Int3((int)MathF.Floor(_led.X / (32f * (1 << n))), (int)MathF.Floor(_led.Y / (32f * (1 << n))), (int)MathF.Floor(_led.Z / (32f * (1 << n))));
        bool moved = chunk != _lastSort[n];
        if (!_listDirty[n] && !(moved && (_ready[n].Count > 1 || _unprobed[n].Count > 1))) return;
        _lastSort[n] = chunk;
        _listDirty[n] = false;
        SortList(_unprobed[n]);
        SortList(_ready[n]);
    }

    private void ProbeAndDispatch()
    {
        // stage A: uniform fast path, coarse levels first
        int probes = 0;
        for (int n = _levels - 1; n >= 0 && probes < _o.MaxUniformPerUpdate; n--)
        {
            PriList u = _unprobed[n];
            if (u.Count == 0) continue;
            SortIfNeeded(n);
            while (u.Head < u.L.Count && probes < _o.MaxUniformPerUpdate)
            {
                Entry e = u.L[u.Head++];
                if (!EntryValid(e)) continue;
                probes++;
                Rec r = e.R;
                if (_gen.TryGetUniform(r.C, r.Lod, out byte id))
                {
                    _requestedCount--;
                    _vols[n].InstallUniform(r.C, id);
                    OnInstalled(r);
                }
                else
                {
                    _ready[n].L.Add(e);
                    _listDirty[n] = true;
                }
            }
            u.Compact();
        }

        // stage B: dispatch, coarse levels first
        for (int n = _levels - 1; n >= 0 && _inFlight < _o.MaxGeneratorJobs; n--)
        {
            PriList rd = _ready[n];
            if (rd.Count == 0) continue;
            SortIfNeeded(n);
            while (rd.Head < rd.L.Count && _inFlight < _o.MaxGeneratorJobs)
            {
                Entry e = rd.L[rd.Head++];
                if (!EntryValid(e)) continue;
                Rec r = e.R;
                r.State = ResidencyState.Generating;
                _requestedCount--;
                _inFlight++;
                int gen = e.Gen;
                Int3 c = r.C;
                int lod = r.Lod;
                _exec.Post(() =>
                {
                    if (!_bufPool.TryDequeue(out byte[]? buf)) buf = new byte[VoxelVolume.ChunkVolume];
                    try { _gen.Generate(c, lod, buf); }
                    catch (Exception e)
                    {
                        if (Interlocked.Exchange(ref _faultReported, 1) == 0)
                            Console.Error.WriteLine($"VoxelKit: generator failed for chunk {c} at level {lod}; it is empty. {e}");
                        Array.Clear(buf);
                    }
                    _done.Enqueue(new GenDone(r, gen, buf));
                });
            }
            rd.Compact();
        }
    }

    private void ProcessGenerated()
    {
        int budget = _o.MaxInstallsPerUpdate;
        while (budget > 0 && _done.TryDequeue(out GenDone d))
        {
            _inFlight--;
            Rec r = d.Rec;
            bool valid = r.Gen == d.Gen && r.State == ResidencyState.Generating && _recs[r.Lod].TryGetValue(r.C, out Rec? cur) && ReferenceEquals(cur, r);
            if (!valid) { _bufPool.Enqueue(d.Buf); StaleGenerationsDropped++; continue; }          // evicted or re-requested meanwhile
            if (!r.Wanted && !_layout.InFootprint(r.Lod, r.C))
            {
                _recs[r.Lod].Remove(r.C);
                r.State = ResidencyState.Evicting;
                _bufPool.Enqueue(d.Buf);
                StaleGenerationsDropped++;
                continue;
            }
            budget--;
            _vols[r.Lod].InstallChunk(r.C, d.Buf);
            _bufPool.Enqueue(d.Buf);
            OnInstalled(r);
        }
    }

    private void OnInstalled(Rec r)
    {
        r.State = ResidencyState.Installed;
        r.Air = _vols[r.Lod].IsChunkUniform(r.C, out byte id) && id == 0;
        if (r.Wanted && r.Air)
        {
            r.State = ResidencyState.Meshed;
            _pendingShow.Add(r);
            _displayDirty = true;
        }
    }

    // ------------------------------------------------------------------------------------------------ meshing

    private int MeshPriority(Rec r)
    {
        double chunk = 1.0 / (1 << r.Lod) / 32.0;
        double dx = (r.C.X + 0.5) - _led.X * chunk, dy = (r.C.Y + 0.5) - _led.Y * chunk, dz = (r.C.Z + 0.5) - _led.Z * chunk;
        double d2 = Math.Min(dx * dx + dy * dy + dz * dz, 1e6);
        return (_levels - 1 - r.Lod) * 50_000_000 + (int)(d2 * 64);
    }

    private void RequestMesh(Rec r)
    {
        if (!r.MeshPending) { r.MeshPending = true; _meshPendingCount++; }
        _sched.Request(LodChunkSource.Key(r.Lod, r.C), MeshPriority(r));
    }

    private void RequestMeshes()
    {
        int budget = _o.MaxMeshRequestsPerUpdate;
        while (budget > 0 && _needMesh.Count > 0)
        {
            Rec r = _needMesh.Dequeue();
            if (!r.Wanted || r.State != ResidencyState.Installed || r.Air) continue;
            RequestMesh(r);
            budget--;
        }
        // finest first is not needed here: the scheduler orders by priority
        for (int n = 0; n < _levels && budget > 0; n++)
        {
            SparseVolume v = _vols[n];
            while (budget > 0 && v.TryDequeueDirty(out Int3 c))
            {
                if (!_recs[n].TryGetValue(c, out Rec? r) || r.State < ResidencyState.Installed || r.State == ResidencyState.Evicting) continue;
                bool air = v.IsChunkUniform(c, out byte id) && id == 0;
                if (air && r.Air) continue;
                r.Air = air;
                if (!r.Wanted) continue;      // retired chunks are meshed when they become wanted again
                if (air)
                {
                    // an edit emptied it: show nothing, mesh not needed
                    if (r.State == ResidencyState.Displayed && r.Visible) { _events.Add(new DisplayEvent(false, r.C, r.Lod, null)); r.Visible = false; }
                    continue;
                }
                RequestMesh(r);
                budget--;
            }
        }
    }

    private void TakeMeshes()
    {
        for (int i = 0; i < _held.Count;)
        {
            var h = _held[i];
            if (_o.AcceptMeshHook == null || _o.AcceptMeshHook(h.Lod, h.C))
            {
                _held.RemoveAt(i);
                AcceptMesh(h.Lod, h.C, h.M);
            }
            else i++;
        }
        while (_sched.TryTakeResult(out Int3 key, out MeshData m))
        {
            int lod = LodChunkSource.Decode(key, out Int3 c);
            if (_o.AcceptMeshHook != null && !_o.AcceptMeshHook(lod, c)) { _held.Add((lod, c, m)); continue; }
            AcceptMesh(lod, c, m);
        }
    }

    private void AcceptMesh(int lod, Int3 c, MeshData m)
    {
        if ((uint)lod >= (uint)_levels || !_recs[lod].TryGetValue(c, out Rec? r) || !r.MeshPending ||
            r.State is ResidencyState.Requested or ResidencyState.Generating or ResidencyState.Evicting ||
            !_vols[lod].IsResident(c))
        {
            _sched.Return(m);       // evicted, re-requested or never asked for: stale
            StaleMeshesDropped++;
            return;
        }
        r.MeshPending = false;
        _meshPendingCount--;
        // the scheduler folds a request that arrived during the job into one result; a later change delivers another
        if (!r.Wanted) { _sched.Return(m); return; }   // retired, or an obsolete displayed chunk that keeps its old mesh until swapped out
        MeshData? mesh = m;
        if (m.IsEmpty) { _sched.Return(m); mesh = null; }
        switch (r.State)
        {
            case ResidencyState.Installed:
                r.State = ResidencyState.Meshed;
                r.Mesh = mesh;
                _pendingShow.Add(r);
                _displayDirty = true;
                break;
            case ResidencyState.Meshed:
                DropMesh(r);
                r.Mesh = mesh;
                break;
            case ResidencyState.Displayed:
                if (mesh != null)
                {
                    _events.Add(new DisplayEvent(true, r.C, r.Lod, mesh));
                    _shown.Add(mesh);
                    r.Visible = true;
                }
                else if (r.Visible)
                {
                    _events.Add(new DisplayEvent(false, r.C, r.Lod, null));
                    r.Visible = false;
                }
                break;
        }
    }

    // ------------------------------------------------------------------------------------------------ display set

    private void ShowRec(Rec r)
    {
        r.State = ResidencyState.Displayed;
        _pendingShow.Remove(r);
        if (r.Mesh != null)
        {
            _events.Add(new DisplayEvent(true, r.C, r.Lod, r.Mesh));
            _shown.Add(r.Mesh);
            r.Mesh = null;
            r.Visible = true;
        }
    }

    private void HideRec(Rec r)
    {
        if (r.Visible) { _events.Add(new DisplayEvent(false, r.C, r.Lod, null)); r.Visible = false; }
        _obsolete.Remove(r);
        if (_layout.InFootprint(r.Lod, r.C)) r.State = ResidencyState.Installed;   // kept resident for when it is wanted again
        else Evict(r);
    }

    /// <summary>The wanted ancestor of a chunk, or null.</summary>
    private Rec? WantedAncestor(Rec r)
    {
        Int3 c = r.C;
        for (int n = r.Lod + 1; n < _levels; n++)
        {
            c = ClipmapLayout.Parent(c);
            if (_layout.IsDesired(n, c)) return _recs[n].TryGetValue(c, out Rec? p) ? p : null;
        }
        return null;
    }

    private bool DisplayedAncestor(Rec r)
    {
        Int3 c = r.C;
        for (int n = r.Lod + 1; n < _levels; n++)
        {
            c = ClipmapLayout.Parent(c);
            if (_recs[n].TryGetValue(c, out Rec? p) && p.State == ResidencyState.Displayed) return true;
        }
        return false;
    }

    /// <summary>Collects the wanted chunks inside a chunk the layout covers with finer levels. False when one has no record.</summary>
    private bool CollectLeaves(int lod, Int3 c)
    {
        if (_layout.IsDesired(lod, c))
        {
            if (!_recs[lod].TryGetValue(c, out Rec? r)) return false;
            _leaves.Add(r);
            return true;
        }
        if (lod == 0 || !_layout.InHole(lod, c)) return true;     // outside every finer level: nothing to wait for
        for (int i = 0; i < 8; i++)
            if (!CollectLeaves(lod - 1, new Int3((c.X << 1) | (i & 1), (c.Y << 1) | ((i >> 1) & 1), (c.Z << 1) | (i >> 2)))) return false;
        return true;
    }

    private void EvaluateDisplay()
    {
        _displayDirty = false;

        // 1. displayed chunks that are no longer wanted: swap them for what covers them, or drop them
        if (_obsolete.Count > 0)
        {
            _scratch.Clear();
            _scratch.AddRange(_obsolete);
            foreach (Rec a in _scratch)
            {
                if (a.Wanted || a.State != ResidencyState.Displayed) { _obsolete.Remove(a); continue; }
                Rec? x = WantedAncestor(a);
                if (x != null)
                {
                    if (!_groups.TryGetValue(x, out List<Rec>? g))
                    {
                        g = _listPool.Count > 0 ? _listPool.Pop() : [];
                        _groups.Add(x, g);
                    }
                    g.Add(a);
                }
                else if (_layout.InHole(a.Lod, a.C))
                {
                    _leaves.Clear();
                    bool ok = CollectLeaves(a.Lod, a.C);
                    if (ok)
                    {
                        foreach (Rec l in _leaves) if (l.State != ResidencyState.Meshed) { ok = false; break; }
                    }
                    if (ok)
                    {
                        HideRec(a);
                        foreach (Rec l in _leaves) ShowRec(l);
                    }
                }
                else HideRec(a);      // left the outermost level: nothing replaces it
            }
            foreach (var kv in _groups)
            {
                if (kv.Key.State == ResidencyState.Meshed)
                {
                    foreach (Rec a in kv.Value) HideRec(a);
                    ShowRec(kv.Key);
                }
                kv.Value.Clear();
                _listPool.Push(kv.Value);
            }
            _groups.Clear();
        }

        // 2. wanted, meshed chunks with nothing displayed above them show up
        if (_pendingShow.Count > 0)
        {
            _scratch.Clear();
            _scratch.AddRange(_pendingShow);
            foreach (Rec r in _scratch)
            {
                if (!r.Wanted || r.State != ResidencyState.Meshed) { _pendingShow.Remove(r); continue; }
                if (DisplayedAncestor(r)) continue;      // waits for its siblings (step 1 swaps them together)
                ShowRec(r);
            }
        }
    }

    // ------------------------------------------------------------------------------------------------ edits

    private void Rederive()
    {
        if (_stale.Count == 0) return;
        int budget = _o.MaxRederivePerUpdate;
        for (int n = 1; n < _levels && budget > 0; n++)
        {
            ChunkKey[] keys = _stale.Where(k => k.Lod == n).ToArray();
            if (keys.Length == 0) continue;
            SparseVolume child = _vols[n - 1];
            foreach (ChunkKey k in keys)
            {
                if (budget <= 0) return;      // lower levels first: a level is only started when the one below is done
                if (!_layout.InFootprint(n, k.C)) { _stale.Remove(k); continue; }
                _recs[n].TryGetValue(k.C, out Rec? rec);
                if (rec != null && rec.State is ResidencyState.Requested or ResidencyState.Generating) continue;   // retried once installed

                // the parent's current data: resident chunk, or the generator's (main thread, once per edited ancestor)
                bool any = false;
                for (int i = 0; i < 8 && !any; i++)
                    any = child.IsResident(new Int3((k.C.X << 1) | (i & 1), (k.C.Y << 1) | ((i >> 1) & 1), (k.C.Z << 1) | (i >> 2)));
                _stale.Remove(k);
                if (!any) continue;
                if (rec == null) _gen.Generate(k.C, n, _rederive);
                else if (!_vols[n].ReadChunk(k.C, _rederive)) continue;
                for (int i = 0; i < 8; i++)
                {
                    var cc = new Int3((k.C.X << 1) | (i & 1), (k.C.Y << 1) | ((i >> 1) & 1), (k.C.Z << 1) | (i >> 2));
                    if (!child.ReadChunk(cc, _childBuf)) continue;
                    LodDownsample.DownsampleInto(_childBuf, _rederive, (i & 1) * 16, ((i >> 1) & 1) * 16, (i >> 2) * 16);
                }
                _vols[n].InstallChunk(k.C, _rederive);
                if (rec == null)
                {
                    // kept resident (not wanted: it lies under finer levels) so the edit survives until it is needed
                    rec = new Rec { Lod = n, C = k.C, Gen = _nextGen++, State = ResidencyState.Installed, Wanted = false, RequestedAt = _time };
                    _recs[n].Add(k.C, rec);
                }
                rec.Air = _vols[n].IsChunkUniform(k.C, out byte id) && id == 0;
                budget--;
            }
            if (_stale.Any(k => k.Lod == n)) return;
        }
    }

    // ------------------------------------------------------------------------------------------------ shutdown

    /// <summary>Stops the workers. Results in flight are lost.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sched.Dispose();
        if (_ownsExec) _exec.Dispose();
    }
}

/// <summary>Presents the per-level stores as one <see cref="IChunkSource"/> with key <c>(x, y + lod * 2^24, z)</c>.</summary>
internal sealed class LodChunkSource : IChunkSource
{
    private const int Band = 1 << 24;
    private const long Bias = 1 << 23;
    private readonly SparseVolume[] _v;

    public LodChunkSource(SparseVolume[] levels) => _v = levels;

    public static Int3 Key(int lod, Int3 c) => new(c.X, c.Y + lod * Band, c.Z);

    public static int Decode(Int3 key, out Int3 c)
    {
        int lod = (int)((key.Y + Bias) >> 24);
        c = new Int3(key.X, key.Y - lod * Band, key.Z);
        return lod;
    }

    private SparseVolume? Pick(Int3 key, out Int3 c)
    {
        int lod = Decode(key, out c);
        return (uint)lod < (uint)_v.Length ? _v[lod] : null;
    }

    public bool ChunkInBounds(Int3 chunk) => Pick(chunk, out Int3 c)?.IsResident(c) ?? false;

    public byte[]? ChunkRaw(Int3 chunk, out byte uniform, out int solid)
    {
        SparseVolume? v = Pick(chunk, out Int3 c);
        if (v == null) { uniform = 0; solid = 0; return null; }
        return v.ChunkRaw(c, out uniform, out solid);
    }

    public uint ChunkVersion(Int3 chunk) => Pick(chunk, out Int3 c)?.ChunkVersion(c) ?? 0;
}
