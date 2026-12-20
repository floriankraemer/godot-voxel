using System.Collections.Concurrent;
using System.Diagnostics;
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

    /// <summary>Wall-clock budget of one <see cref="ResidencyManager.Update"/> in milliseconds (default 1.5; 0 or less: unlimited).
    /// Work is split into stages that stop at a share of the budget (layout diff, installs, uniform probes and dispatch, mesh
    /// requests) and resume next frame; evictions use what is left. Every stage still makes some progress per Update, so a tiny
    /// budget slows streaming down but never stops it. Display decisions are made once the layout diff is complete.</summary>
    public float UpdateBudgetMs { get; init; } = 1.5f;
    /// <summary>Tick source of the update budget (default <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>, with <see cref="System.Diagnostics.Stopwatch.Frequency"/> ticks per second). For tests: a scripted clock makes time-sliced stages reproducible.</summary>
    internal Func<long>? Clock { get; init; }
    /// <summary>A freshly installed chunk waits at most this long for neighbours on its way (generating or requested) before it is
    /// meshed anyway (default 0.5 s). Meshing once instead of again for every neighbour that arrives saves mesher work.
    /// 0 disables waiting.</summary>
    public float MeshNeighbourWaitSeconds { get; init; } = 0.25f;

    /// <summary>Time each phase of <see cref="ResidencyManager.Update"/> (see <see cref="ResidencyManager.PhaseTicks"/>). Default false; costs a few timer reads per Update.</summary>
    public bool ProfilePhases { get; init; }

    /// <summary>Speed-dependent finest level (see <see cref="FinestLevelPolicy"/>): the finest level kept is the first one the focus needs at
    /// least this many seconds to cross, so a fast focus does not stream levels it outruns. 0 (default) keeps every level always, as before.
    /// A level below the finest has no chunks, no colliders and no edits until the focus slows down. About 1.5 is a good value.</summary>
    public float FinestLevelSeconds { get; init; }
    /// <summary>With <see cref="FinestLevelSeconds"/>: seconds the focus must be slow enough for a finer level before it comes back (default 0.5).</summary>
    public float FinestLevelRelaxSeconds { get; init; } = 0.5f;

    /// <summary>Optional persistence (the manager does not dispose it). Null (default): edits are not saved. With a store, an edited
    /// LOD-0 chunk is written when it is evicted and read back instead of generated when it is requested again (saved data wins over
    /// the generator); see "Editing and persistence" in docs/streaming.md. All store access runs on one IO thread.</summary>
    public ChunkRegionStore? Store { get; init; }
    /// <summary>Executor for store jobs (saves and existence checks). Must run jobs one at a time in order (the default is one thread).
    /// Null: a private single-thread <see cref="GenerationWorkers"/>. Not disposed by the manager when given.</summary>
    public IGenerationExecutor? IoExecutor { get; init; }
    /// <summary>With a <see cref="Store"/>: also save re-derived (coarse) chunks, keyed by level, so edits stay visible in far levels
    /// after their children are evicted (default true). Costs one existence check per requested coarse chunk.</summary>
    public bool PersistCoarseLevels { get; init; } = true;
    /// <summary>Compute each LOD-0 chunk's face connectivity while meshing (see <see cref="ResidencyManager.Connectivity"/>, for
    /// <see cref="CaveCullerWindow"/>). Costs one flood fill per mesh. Default false.</summary>
    public bool Connectivity { get; init; }
    /// <summary>Mesh without baked AO and attach the occupancy data the shader-AO render path needs (see <see cref="MeshScheduler"/>). Default false: baked AO, as before.</summary>
    public bool ShaderAo { get; init; }
    /// <summary>With <see cref="ShaderAo"/>: highest level that uses shader AO; coarser levels are meshed with baked AO and no occupancy (default <see cref="int.MaxValue"/>: all levels, as before).</summary>
    public int ShaderAoMaxLevel { get; init; } = int.MaxValue;
    /// <summary>Also build the packed render form on the mesh workers (<see cref="MeshScheduler.PackRender"/>) so the renderer's chunk copy is cheap. Default false.</summary>
    public bool PackRender { get; init; }
    /// <summary>Also hash the geometry of every mesh on the workers (<see cref="MeshScheduler.GeometryHash"/>), so a renderer can skip re-uploading a re-mesh that changed nothing visible. Default false.</summary>
    public bool GeometryHash { get; init; }
    /// <summary>Build border walls on chunk faces that touch another level (<see cref="ClipmapLayout.SeamMask"/>) so no cracks open between
    /// levels of different cell size. Costs some extra faces and meshes the underground chunks along level borders. Default false.</summary>
    public bool LodSeams { get; init; }
    /// <summary>Mesh every chunk that is not uniform with walls on all six faces, so its mesh depends on the chunk alone: a neighbour arriving or leaving, or a
    /// level border moving, never changes its geometry (the faces between two solid chunks are buried inside the ground). With <see cref="LodSeams"/>.
    /// Ambient occlusion is unchanged (the mesher keeps the borders the level borders gave it for AO and occupancy, <see cref="IChunkSource.OpenFacesAoSplit"/>);
    /// a neighbour or level border change still re-meshes the chunk, but with the same geometry, which costs a texture write with shader AO instead of a replacement upload. Costs about 14 % more vertices in surface chunks; saves the
    /// replacement uploads for seam walls and neighbours (docs/streaming.md "Closed chunk meshes"). Uniform solid chunks keep the exact walls of
    /// <see cref="LodSeams"/>. Default false: meshes as before.</summary>
    public bool ClosedChunks { get; init; }
    /// <summary>Collision sub-cells per chunk edge, 1 (default), 2 or 4 (<see cref="MeshScheduler.CollisionSplit"/>). The mesher builds collision triangles for every level; only a game that uses them (level 0) reads them.</summary>
    public int CollisionSplit { get; init; } = 1;
    /// <summary>Highest level whose meshes carry collision triangles (default <see cref="int.MaxValue"/>: all, as before). A renderer that only
    /// collides level 0 sets 0: coarse levels are then meshed without the collision merge (less worker time and memory).</summary>
    public int MaxCollisionLevel { get; init; } = int.MaxValue;

    /// <summary>Test hook: return false to hold a finished mesh back (it is offered again next Update).</summary>
    internal Func<int, Int3, bool>? AcceptMeshHook { get; init; }
}

/// <summary>Phases of <see cref="ResidencyManager.Update"/> timed when <see cref="ResidencyOptions.ProfilePhases"/> is set.</summary>
public enum ResidencyPhase { Layout, Evict, Sort, Uniform, Dispatch, Install, Rederive, MeshRequest, TakeMeshes, Display, Count }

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
    /// <summary>Mesh results accepted so far, and the number of distinct chunks that got at least one (the ratio is remeshes per chunk).</summary>
    public int MeshesAccepted, ChunksMeshed;
    /// <summary>Meshed chunks waiting for the display set to cover them, displayed chunks waiting to be replaced, evictions queued, installed chunks waiting for neighbours before their first mesh.</summary>
    public int WaitingToShow, Obsolete, EvictBacklog, WaitingForNeighbours;
    /// <summary>Mesh results dropped because the chunk was evicted or no longer asked for.</summary>
    public int StaleMeshes;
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
/// see the edit unless a <see cref="ResidencyOptions.Store"/> supplies the saved (coarse cache) chunk, see docs/streaming.md "Editing and persistence".</para>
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
        public MeshData? Replacement;   // Displayed: a newer mesh waiting for its turn under the display budget (null with InReplaceQ: the chunk became empty)
        public bool InReplaceQ;
        public int ReplacementCost;     // vertices to count against the display budget (small when the geometry equals the displayed one: only the occupancy is written)
        public float RequestedAt;
        public int MeshCount;
        public int BlockedEpoch = -1;   // step 2 of EvaluateDisplay found a displayed ancestor while no chunk above this level had been hidden since
        public bool Waiting;        // Installed, queued behind neighbours that are still arriving
        public float InstalledAt;
        public bool Pooled;         // sitting in the record pool (no longer in any table; stale queue entries may still name it)
        public bool Edited;         // changed since it was generated or loaded: saved when evicted (with a store)
        public byte Saved;          // store lookup: 0 not asked, 1 asked, 2 not in the store, 3 in the store (load it instead of generating)
        public ushort Conn = ChunkConnectivity.AllConnected;   // LOD 0: from the last mesh (ResidencyOptions.Connectivity)
        public bool HasConn;
        public uint Seam;           // OpenFaces mask the volume holds (a superset of what is needed until the next mesh, see UpdateSeam)
        // diagnostics: dirty reasons since the last accepted mesh, and what that mesh drew
        public byte WhyAcc;
        public bool HasLast;
        public int LastVerts;
        public ulong LastHash;
    }

    private struct Entry { public Rec R; public int Gen; public double Key; }

    private sealed class PriList
    {
        public readonly List<Entry> L = [];
        public int Head;
        public int Count => L.Count - Head;
        public void Compact() { if (Head > 1024 && Head > L.Count / 2) { L.RemoveRange(0, Head); Head = 0; } }
    }

    private readonly struct GenDone(Rec rec, int gen, SparseVolume.PreparedChunk prep)
    {
        public readonly Rec Rec = rec;
        public readonly int Gen = gen;
        public readonly SparseVolume.PreparedChunk Prep = prep;
    }

    private readonly struct RederiveDone(ChunkKey key, Rec? rec, int recGen, SparseVolume.PreparedChunk? prep)
    {
        public readonly ChunkKey Key = key;
        public readonly Rec? Rec = rec;
        public readonly int RecGen = recGen;
        public readonly SparseVolume.PreparedChunk? Prep = prep;      // null: the job found nothing to do (retry later)
    }

    private readonly MultiProducerQueue<RederiveDone> _rdDone = new();
    private readonly HashSet<ChunkKey> _rdActive = [];
    private readonly int[] _rdInFlight;
    // time budget of the current Update
    private long _t0, _budgetTicks;
    // layout diff in progress, per level: 0 idle, 1 scanning the box, 2 scanning the records outside it
    private readonly int[] _lvStage, _lvCur, _lvAge;      // _lvStage: 0 idle, 1 work list to build, 2 running; _lvCur: cell cursor in the current box; _lvAge: Updates the diff has been pending (a diff that is a frame old runs to completion)
    private int _lvPending;
    // incremental layout diff: per level the wanted set the records were last reconciled with (rec) and the one the layout asks for now (tgt), as
    // a box and the hole inside it; the work is the cells of the differences between the two
    private readonly LevelBoxes[] _lvRec, _lvTgt;
    private readonly List<WorkBox>[] _lvWork, _lvCarry;      // _lvCarry: boxes a restarted diff had queued; its cells may already have been touched for a target that is gone
    private readonly int[] _lvBox;
    private readonly List<WorkBox> _boxScratch = [];
    private readonly Queue<Rec> _evictQ = new();
    private List<Rec> _waiting = [], _waitSwap = [];
    private Int3 _focusChunk0 = new(int.MinValue, 0, 0);
    private readonly List<Int3> _reqKeys = [];
    private readonly List<int> _reqPri = [];
    private int _displayDeferred;
    private readonly int[] _hideEpoch = new int[32];      // per level: count of chunks hidden there (a blocked chunk is only re-checked when one above it was)

    private readonly ResidencyOptions _o;
    private readonly IVoxelGenerator _gen;
    private readonly ClipmapLayout _layout;
    private readonly int _levels;
    private readonly SparseVolume[] _vols;
    private readonly LodChunkSource _src;
    private readonly MeshScheduler _sched;
    private readonly IGenerationExecutor _exec;
    private readonly bool _ownsExec;
    private readonly VoxelPalette _pal;
    private readonly ChunkRegionStore? _store;
    private readonly IGenerationExecutor? _io;
    private readonly bool _ownsIo;
    private readonly Stack<byte[]> _ioBufs = new();        // 32 KB copies handed to save jobs (lock)
    private readonly Stack<SaveJob> _saveJobs = new();     // (lock)
    private readonly Stack<CheckJob> _checkJobs = new();   // main thread only
    private readonly MultiProducerQueue<CheckJob> _checkDone = new();
    private readonly List<Entry> _checkQ = [];
    private int _saveInFlight, _checksInFlight, _ioFaultReported;
    private int _connRevision;
    private readonly Dictionary<Int3, Rec>[] _recs;
    private readonly MultiProducerQueue<GenDone> _done = new();
    private readonly Stack<byte[]> _bufPool = new();      // generator scratch buffers (lock)
    private readonly Stack<Rec> _recPool = new();
    private readonly Stack<RdJob> _rdJobs = new();
    private readonly List<ChunkKey> _keyScratch = [];
    private readonly Stack<GenJob> _genJobs = new();      // reusable generator job objects (lock)
    private readonly ChunkBufferPool _pool;
    private readonly Func<Int3, int> _meshPrio;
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
    private readonly long[] _phase = new long[(int)ResidencyPhase.Count];
    private readonly long[] _phaseAlloc = new long[(int)ResidencyPhase.Count];
    private long _allocMark;
    private readonly bool _prof;
    private int _faultReported;
    internal int StaleGenerationsDropped, StaleMeshesDropped;
    /// <summary>Accepted meshes by what they did: first mesh of an installed chunk, replaced a mesh still waiting to be shown, replaced a displayed one, dropped (not wanted).</summary>
    internal int AcceptedFirst, AcceptedReplacedPending, AcceptedReplacedDisplayed, AcceptedUnwanted;
    private int _meshesAccepted, _chunksMeshed;
    /// <summary>Diagnostics (docs/streaming-rootcause.md): levels recentred by the last Update (bit n = level n); chunks installed, evicted and
    /// meshes requested so far; re-mesh requests of already meshed chunks by dirty reason (index = SparseVolume.Dirty* bits), and of displayed ones.</summary>
    internal uint DebugRecentreMask;
    internal long DebugInstalls, DebugUniformInstalls, DebugEvictions, DebugMeshRequests;
    internal readonly long[] DebugRemeshWhy = new long[128], DebugRemeshWhyDisplayed = new long[128];
    /// <summary>Diagnostics: accepted re-meshes by dirty reason: all, those that drew exactly what the previous mesh drew, and those that were and stayed empty.</summary>
    internal readonly long[] DebugRemeshResult = new long[128], DebugRemeshSame = new long[128], DebugRemeshEmpty = new long[128];
    private readonly FinestLevelPolicy? _finest;
    private readonly Queue<Rec> _replaceQ = new();
    private int _dispSpent, _dispUnits, _acceptSpent;
    private readonly HashSet<Rec> _heldParents = [];
    /// <summary>Vertices of the last Update's shows that the display budget never holds back (chunks filling space nothing displays); part of <see cref="DisplayCost"/>.</summary>
    internal int ExemptCost { get; private set; }
    private readonly List<(int Lod, Int3 C, MeshData M)> _deferred = [];
    private bool _dispLimited;
    private readonly List<DisplayUnit> _units = [];
    private readonly List<Rec> _unitLeaves = [];
    private readonly List<ShowCand> _shows = [];
    private readonly bool _closed;
    private readonly byte[] _childBuf = new byte[VoxelVolume.ChunkVolume];
    private int _inFlight, _requestedCount, _meshPendingCount, _nextGen = 1;
    private bool _displayDirty;
    private Vector3 _led;
    private float _time;
    private int _tick;
    private bool _disposed;

    private readonly record struct ChunkKey(int Lod, Int3 C);

    /// <summary>One generator dispatch. Pooled with its delegate, so posting a job allocates nothing.</summary>
    private sealed class GenJob
    {
        private readonly ResidencyManager _m;
        public readonly Action Run;
        public Rec R = null!;
        public int Gen, Lod;
        public Int3 C;
        public bool Saved;      // the store has this chunk: load it instead of generating

        public GenJob(ResidencyManager m) { _m = m; Run = Execute; }

        private void Execute()
        {
            ResidencyManager m = _m;
            byte[]? buf;
            lock (m._bufPool) m._bufPool.TryPop(out buf);
            buf ??= new byte[VoxelVolume.ChunkVolume];
            long a0 = StreamingAllocProbe.Begin();
            try
            {
                bool loaded = false;
                if (Saved)
                {
                    try { loaded = m._store!.TryLoad(StoreKey(Lod, C), buf); } catch (Exception) { loaded = false; }      // unreadable: regenerate
                }
                if (!loaded) m._gen.Generate(C, Lod, buf);
            }
            catch (Exception e)
            {
                if (Interlocked.Exchange(ref m._faultReported, 1) == 0)
                    Console.Error.WriteLine($"VoxelKit: generator failed for chunk {C} at level {Lod}; it is empty. {e}");
                Array.Clear(buf);
            }
            StreamingAllocProbe.End(AllocKind.Generate, a0);
            // pack on this worker: the main thread only publishes the finished payload
            a0 = StreamingAllocProbe.Begin();
            SparseVolume.PreparedChunk prep = SparseVolume.Prepare(buf, m._o.PackedStorage, m._pool);
            StreamingAllocProbe.End(AllocKind.Prepare, a0);
            lock (m._bufPool) m._bufPool.Push(buf);
            Rec r = R;
            int gen = Gen;
            R = null!;
            lock (m._genJobs) m._genJobs.Push(this);
            m._done.Enqueue(new GenDone(r, gen, prep));
        }
    }

    /// <summary>Creates the manager. Nothing is requested until the first <see cref="Update"/>.</summary>
    /// <param name="generator">Terrain source, called from worker threads.</param>
    /// <param name="palette">Materials for meshing.</param>
    public ResidencyManager(IVoxelGenerator generator, VoxelPalette palette, ResidencyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentNullException.ThrowIfNull(palette);
        _o = options ?? new ResidencyOptions();
        _prof = _o.ProfilePhases;
        _gen = generator;
        _layout = new ClipmapLayout(_o.Clipmap);
        _levels = _layout.Levels;
        if (_o.FinestLevelSeconds > 0)
            _finest = new FinestLevelPolicy(_o.Clipmap.RadiusH * 32.0 * _o.VoxelSize, _levels, _o.FinestLevelSeconds, _o.FinestLevelRelaxSeconds);
        _vols = new SparseVolume[_levels];
        _pool = new ChunkBufferPool(_o.MeshWorkers);
        _meshPrio = MeshPriorityOfKey;
        _unprobed = new PriList[_levels];
        _ready = new PriList[_levels];
        _listDirty = new bool[_levels];
        _lastSort = new Int3[_levels];
        for (int n = 0; n < _levels; n++) { _unprobed[n] = new PriList(); _ready[n] = new PriList(); _lastSort[n] = new Int3(int.MinValue, 0, 0); }
        _recs = new Dictionary<Int3, Rec>[_levels];
        _rdInFlight = new int[_levels];
        _lvStage = new int[_levels];
        _lvCur = new int[_levels];
        _lvAge = new int[_levels];
        _lvRec = new LevelBoxes[_levels];
        _lvTgt = new LevelBoxes[_levels];
        _lvWork = new List<WorkBox>[_levels];
        _lvBox = new int[_levels];
        _lvCarry = new List<WorkBox>[_levels];
        for (int n = 0; n < _levels; n++) { _lvWork[n] = []; _lvCarry[n] = []; }
        int footprint = 8 * _o.Clipmap.RadiusH * _o.Clipmap.RadiusH * _o.Clipmap.RadiusV;
        for (int n = 0; n < _levels; n++)
        {
            _vols[n] = new SparseVolume(MissingNeighbor.Solid, _o.PackedStorage, _o.MissingSolidId, _pool);
            _vols[n].Reserve(footprint * 2);      // growth would land on a busy frame
            _recs[n] = new Dictionary<Int3, Rec>(footprint * 2);
        }
        _closed = _o.ClosedChunks && _o.LodSeams;
        _src = new LodChunkSource(_vols, _pool, _closed);
        _sched = new MeshScheduler(_src, palette, _o.VoxelSize, _o.MeshWorkers, _o.ShaderAo) { ShaderAoFilter = _o.ShaderAoMaxLevel == int.MaxValue ? null : (key => LodChunkSource.Decode(key, out _) <= _o.ShaderAoMaxLevel), PackRender = _o.PackRender, GeometryHash = _o.GeometryHash, CollisionSplit = _o.CollisionSplit, CollisionFilter = _o.MaxCollisionLevel == int.MaxValue ? null : (key => LodChunkSource.Decode(key, out _) <= _o.MaxCollisionLevel) };
        _exec = _o.Executor ?? new GenerationWorkers(_o.GenerationWorkers);
        _ownsExec = _o.Executor == null;
        _pal = palette;
        _store = _o.Store;
        _sched.Connectivity = _o.Connectivity;
        if (_store != null)
        {
            _io = _o.IoExecutor ?? new GenerationWorkers(1);
            _ownsIo = _o.IoExecutor == null;
        }
    }

    /// <summary>
    /// How many vertices of new meshes one <see cref="Update"/> may put into <see cref="Events"/> (set it before each Update; default
    /// <see cref="int.MaxValue"/> = everything at once, as before). The work is released in <b>units</b> a unit being one parent-to-children swap
    /// (the parent's hide and its children's shows stay together), one chunk newly shown, or one replacement mesh of a displayed chunk, nearest to
    /// the focus first, until the budget is spent; at least one unit per Update with a cost goes through. What does not fit waits: a displayed
    /// parent stays displayed until its children are released, so the budget never opens a hole, it only delays detail. The caller scales
    /// it to what its renderer can upload in a frame (the node derives it from the measured cost per vertex).
    /// </summary>
    public int DisplayBudget { get; set; } = int.MaxValue;

    /// <summary>Vertices of meshes shown and hidden by the last <see cref="Update"/> (what the renderer has to upload: hidden chunks count with their last mesh; replacements that
    /// drew the same geometry count a little). Reliable while <see cref="DisplayBudget"/> is set.</summary>
    public int DisplayCost { get; private set; }

    /// <summary>Display units (swaps, shows, replacements) waiting for the display budget.</summary>
    public int WaitingUnits => _replaceQ.Count + (_displayDirty ? _obsolete.Count + _pendingShow.Count : 0);

    /// <summary>The layout (read-only use: queries and centres).</summary>
    public ClipmapLayout Layout => _layout;
    /// <summary>The chunk store of a level. Edit level 0 here (<see cref="SparseVolume.Set"/>), then call <see cref="NotifyEdited"/>.</summary>
    public SparseVolume Volume(int level) => _vols[level];
    /// <summary>Stopwatch ticks spent per <see cref="ResidencyPhase"/> by the last <see cref="Update"/> (all zero unless
    /// <see cref="ResidencyOptions.ProfilePhases"/> is set). Evict and Sort are included in the phase that called them (Layout, Uniform, Dispatch).</summary>
    public ReadOnlySpan<long> PhaseTicks => _phase;
    /// <summary>Managed bytes the main thread allocated per phase in the last Update (needs <see cref="ResidencyOptions.ProfilePhases"/>).</summary>
    public ReadOnlySpan<long> PhaseAllocBytes => _phaseAlloc;

    private long Now() => _prof ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
    private void Lap(ResidencyPhase p, ref long t)
    {
        if (!_prof) return;
        long n = System.Diagnostics.Stopwatch.GetTimestamp();
        _phase[(int)p] += n - t;
        t = n;
        long al = GC.GetAllocatedBytesForCurrentThread();
        _phaseAlloc[(int)p] += al - _allocMark;
        _allocMark = al;
    }

    /// <summary>Changes of the display set made by the last <see cref="Update"/>. Replaced by the next call.</summary>
    public IReadOnlyList<DisplayEvent> Events => _events;

    /// <summary>True when nothing is waiting: no chunk requested or generating, no mesh pending, no swap or re-derive outstanding.</summary>
    public bool Settled =>
        _requestedCount == 0 && _inFlight == 0 && _meshPendingCount == 0 && _obsolete.Count == 0 && _pendingShow.Count == 0 &&
        _stale.Count == 0 && !_displayDirty && _replaceQ.Count == 0 && _deferred.Count == 0 && _needMesh.Count == 0 && _held.Count == 0 && _done.IsEmpty && _sched.Pending == 0 && !HasDirty() &&
        _lvPending == 0 && _evictQ.Count == 0 && _waiting.Count == 0 && _rdActive.Count == 0 && _rdDone.IsEmpty &&
        _checkQ.Count == 0 && _checksInFlight == 0 && Volatile.Read(ref _saveInFlight) == 0 && _checkDone.IsEmpty;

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
        s.WaitingToShow = _pendingShow.Count; s.Obsolete = _obsolete.Count; s.EvictBacklog = _evictQ.Count; s.WaitingForNeighbours = _waiting.Count;
        s.MeshesAccepted = _meshesAccepted; s.ChunksMeshed = _chunksMeshed; s.StaleMeshes = StaleMeshesDropped;
        return s;
    }

    /// <summary>
    /// Marks the ancestors (levels 1 and up) of an edited level-0 chunk stale. Resident ancestors are re-derived from
    /// their resident children during the next Updates (<see cref="ResidencyOptions.MaxRederivePerUpdate"/> per call), and the chunk
    /// itself is marked edited: with a <see cref="ResidencyOptions.Store"/> it is saved when evicted.
    /// </summary>
    public void NotifyEdited(Int3 lod0Chunk)
    {
        if (_recs[0].TryGetValue(lod0Chunk, out Rec? er) && er.State >= ResidencyState.Installed && er.State != ResidencyState.Evicting) er.Edited = true;
        Int3 c = lod0Chunk;
        for (int n = 1; n < _levels; n++)
        {
            c = ClipmapLayout.Parent(c);
            _stale.Add(new ChunkKey(n, c));
        }
    }

    // ------------------------------------------------------------------------------------------------ editing and persistence

    private bool UsesStore(int lod) => _store != null && (lod == 0 || _o.PersistCoarseLevels);

    /// <summary>Key of a chunk in the region store: the chunk itself at level 0, <c>(x, y + lod * 2^24, z)</c> above it.</summary>
    private static Int3 StoreKey(int lod, Int3 c) => lod == 0 ? c : LodChunkSource.Key(lod, c);

    /// <summary>Saves and existence checks handed to the IO thread and not finished yet (0 without a <see cref="ResidencyOptions.Store"/>).</summary>
    public int PendingIo => Volatile.Read(ref _saveInFlight) + _checksInFlight;

    /// <summary>
    /// Carves a sphere out of the LOD-0 terrain (voxel units of level 0, see <see cref="VoxelEdit.CarveSphere"/>) and records the
    /// chunks it changed as edited: they are remeshed, their coarser ancestors are re-derived, and with a
    /// <see cref="ResidencyOptions.Store"/> they are saved when evicted. Chunks that are not resident are not touched (nothing is
    /// removed there). Negative and far coordinates work. Main thread only.
    /// </summary>
    public EditResult CarveSphere(Vector3 centerVoxels, float radiusVoxels, byte power) =>
        ApplyEdit(v => VoxelEdit.CarveSphere(v, _pal, centerVoxels, radiusVoxels, power));

    /// <summary>As <see cref="CarveSphere"/> for a capsule (see <see cref="VoxelEdit.CarveCapsule"/>).</summary>
    public EditResult CarveCapsule(Vector3 a, Vector3 b, float radiusVoxels, byte power) =>
        ApplyEdit(v => VoxelEdit.CarveCapsule(v, _pal, a, b, radiusVoxels, power));

    /// <summary>
    /// Runs your edit (any <see cref="VoxelEdit"/> or <see cref="Stamps"/> call) on the LOD-0 store, whose bounds are the resident
    /// chunks (<see cref="IVoxelBounds"/>), then marks the chunks in the returned box as edited (<see cref="MarkEdited(EditResult)"/>).
    /// Main thread only.
    /// </summary>
    public EditResult ApplyEdit(Func<SparseVolume, EditResult> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        EditResult r = edit(_vols[0]);
        MarkEdited(r);
        return r;
    }

    /// <summary>Marks the chunks of an edit's box edited (see <see cref="MarkEdited(Int3, Int3)"/>). Does nothing when nothing was removed.</summary>
    public void MarkEdited(EditResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Any) MarkEdited(result.Min, result.Max);
    }

    /// <summary>
    /// Records that voxels in the inclusive LOD-0 voxel box were written through <see cref="Volume"/>(0): each resident chunk in it
    /// is saved when evicted (with a store) and its ancestors are re-derived (<see cref="NotifyEdited"/>).
    /// </summary>
    public void MarkEdited(Int3 minVoxel, Int3 maxVoxelInclusive)
    {
        Int3 a = Int3.Min(minVoxel, maxVoxelInclusive), b = Int3.Max(minVoxel, maxVoxelInclusive);
        for (int z = a.Z >> 5; z <= b.Z >> 5; z++)
            for (int y = a.Y >> 5; y <= b.Y >> 5; y++)
                for (int x = a.X >> 5; x <= b.X >> 5; x++)
                    NotifyEdited(new Int3(x, y, z));
    }

    /// <summary>
    /// <see cref="Islands.DetachFloatingSparse"/> on the LOD-0 store with the streaming anchor rule (a voxel next to a chunk that is not
    /// resident counts as anchored), then marks the chunks the islands were cut from as edited. Main thread only.
    /// </summary>
    public List<VoxelIsland> DetachFloating(Int3 editMin, Int3 editMax, int maxVoxels = 20000, int anchorY = int.MinValue, IslandAnchorRule? anchorRule = null)
    {
        List<VoxelIsland> islands = Islands.DetachFloatingSparse(_vols[0], _pal, editMin, editMax, maxVoxels, anchorY, anchorRule);
        foreach (VoxelIsland i in islands)
            MarkEdited(i.Origin, i.Origin + i.Grid.Size - Int3.One);
        return islands;
    }

    /// <summary>Face connectivity of a LOD-0 chunk for <see cref="CaveCullerWindow"/>: from its last mesh when
    /// <see cref="ResidencyOptions.Connectivity"/> is on; <see cref="ChunkConnectivity.AllConnected"/> (conservative) for chunks that are
    /// empty, not meshed yet or not resident.</summary>
    public ushort Connectivity(Int3 lod0Chunk) =>
        _recs[0].TryGetValue(lod0Chunk, out Rec? r) && r.HasConn && r.State >= ResidencyState.Installed && r.State != ResidencyState.Evicting && !r.Air
            ? r.Conn : ChunkConnectivity.AllConnected;

    /// <summary>Counts every change of a LOD-0 chunk's connectivity (a new mesh with another value): rebuild the cave culling when it moves.</summary>
    public int ConnectivityRevision => _connRevision;

    /// <summary>
    /// Saves every edited resident chunk (levels with persistence) and waits until the IO thread has written everything, then flushes the
    /// store to disk. Call it before quitting or at a save point; <see cref="Dispose"/> calls it too. Blocks the caller for the writes.
    /// Does nothing without a <see cref="ResidencyOptions.Store"/>.
    /// </summary>
    public void Flush()
    {
        if (_store == null) return;
        for (int n = 0; n < _levels; n++)
            if (UsesStore(n))
                foreach (Rec r in _recs[n].Values)
                    if (r.Edited && r.State >= ResidencyState.Installed && r.State != ResidencyState.Evicting) SaveRec(r);
        var sw = new SpinWait();
        while (Volatile.Read(ref _saveInFlight) > 0) sw.SpinOnce();
        try { _store.Flush(); } catch (Exception e) { ReportIoFault(e); }
    }

    private void ReportIoFault(Exception e)
    {
        if (Interlocked.Exchange(ref _ioFaultReported, 1) == 0)
            Console.Error.WriteLine($"VoxelKit: saving to the chunk store failed; edits may be lost. {e}");
    }

    /// <summary>Copies a resident edited chunk and hands the copy to the IO thread. The copy is private to the job, so the chunk may be
    /// evicted, its buffers recycled or edited again right after.</summary>
    private void SaveRec(Rec r)
    {
        byte[]? buf;
        lock (_ioBufs) _ioBufs.TryPop(out buf);
        buf ??= new byte[VoxelVolume.ChunkVolume];
        if (!_vols[r.Lod].ReadChunk(r.C, buf))
        {
            lock (_ioBufs) _ioBufs.Push(buf);
            return;
        }
        r.Edited = false;
        SaveJob? job;
        lock (_saveJobs) _saveJobs.TryPop(out job);
        job ??= new SaveJob(this);
        job.Key = StoreKey(r.Lod, r.C);
        job.Buf = buf;
        Interlocked.Increment(ref _saveInFlight);
        _io!.Post(job.Run);
    }

    /// <summary>One save, pooled with its delegate.</summary>
    private sealed class SaveJob
    {
        private readonly ResidencyManager _m;
        public readonly Action Run;
        public Int3 Key;
        public byte[] Buf = null!;

        public SaveJob(ResidencyManager m) { _m = m; Run = Execute; }

        private void Execute()
        {
            ResidencyManager m = _m;
            try { m._store!.Save(Key, Buf); }
            catch (Exception e) { m.ReportIoFault(e); }
            byte[] b = Buf;
            Buf = null!;
            lock (m._ioBufs) m._ioBufs.Push(b);
            lock (m._saveJobs) m._saveJobs.Push(this);
            Interlocked.Decrement(ref m._saveInFlight);
        }
    }

    private const int CheckBatch = 256;

    /// <summary>A batch of "is this chunk in the store" questions for requested chunks. Pooled with its delegate and arrays.</summary>
    private sealed class CheckJob
    {
        private readonly ResidencyManager _m;
        public readonly Action Run;
        public readonly Entry[] E = new Entry[CheckBatch];
        public readonly Int3[] K = new Int3[CheckBatch];
        public readonly bool[] Present = new bool[CheckBatch];
        public int N;

        public CheckJob(ResidencyManager m) { _m = m; Run = Execute; }

        private void Execute()
        {
            ResidencyManager m = _m;
            try { for (int i = 0; i < N; i++) Present[i] = m._store!.Contains(K[i]); }
            catch (Exception) { Array.Clear(Present, 0, N); }
            m._checkDone.Enqueue(this);
        }
    }

    /// <summary>Posts the chunks gathered by the uniform stage that must be looked up in the store first.</summary>
    private void FlushChecks()
    {
        int i = 0;
        while (i < _checkQ.Count)
        {
            CheckJob job = _checkJobs.Count > 0 ? _checkJobs.Pop() : new CheckJob(this);
            int n = Math.Min(CheckBatch, _checkQ.Count - i);
            for (int k = 0; k < n; k++)
            {
                Entry e = _checkQ[i + k];
                job.E[k] = e;
                job.K[k] = StoreKey(e.R.Lod, e.R.C);
            }
            job.N = n;
            i += n;
            _checksInFlight++;
            _io!.Post(job.Run);
        }
        _checkQ.Clear();
    }

    /// <summary>Applies finished store lookups: a saved chunk is generated from the store (skipping the uniform shortcut), the rest go on to the uniform probe.</summary>
    private void ProcessChecks()
    {
        while (_checkDone.TryDequeue(out CheckJob? job))
        {
            _checksInFlight--;
            for (int i = 0; i < job.N; i++)
            {
                Entry e = job.E[i];
                job.E[i] = default;
                if (!EntryValid(e)) continue;
                int n = e.R.Lod;
                e.R.Saved = job.Present[i] ? (byte)3 : (byte)2;
                (job.Present[i] ? _ready[n] : _unprobed[n]).L.Add(e);
                _listDirty[n] = true;
            }
            job.N = 0;
            _checkJobs.Push(job);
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

        _pool.Reclaim();      // buffers unlinked earlier that no reader can hold any more go back to the pool

        // meshes handed out last time are uploaded by now
        foreach (MeshData m in _shown) _sched.Return(m);
        _shown.Clear();
        _events.Clear();
        _dispLimited = DisplayBudget != int.MaxValue;
        _dispSpent = 0; _dispUnits = 0; _acceptSpent = 0; ExemptCost = 0;

        float inv = 1f / _o.VoxelSize;
        Vector3 focusVox = focus * inv;
        Vector3 lead = velocity * _o.LeadSeconds;
        float ll = lead.Length();
        if (ll > _o.MaxLeadMetres) lead *= _o.MaxLeadMetres / ll;
        _led = focusVox + lead * inv;

        Array.Clear(_phase);
        Array.Clear(_phaseAlloc);
        if (_prof) _allocMark = GC.GetAllocatedBytesForCurrentThread();
        long t = Now();
        _t0 = _o.Clock?.Invoke() ?? Stopwatch.GetTimestamp();
        _budgetTicks = _o.UpdateBudgetMs > 0 ? (long)(_o.UpdateBudgetMs / 1000.0 * Stopwatch.Frequency) : 0;

        uint changed = _layout.Recentre(focusVox);
        if (_finest != null && deltaSeconds > 0)
        {
            // a fast focus switches the finest levels off, a slow one brings them back; only the levels between the old and the new finest level are diffed
            uint moved = _layout.SetMinLevel(_finest.Update(velocity.Length(), deltaSeconds));
            changed &= ~((1u << _layout.MinLevel) - 1);      // the centres of switched-off levels follow the focus, but nothing is diffed for them
            changed |= moved;
        }
        DebugRecentreMask = changed;
        ScheduleLayout();
        // queued mesh jobs follow the camera once it crosses a level-0 chunk
        var fc = new Int3((int)MathF.Floor(focusVox.X / 32f), (int)MathF.Floor(focusVox.Y / 32f), (int)MathF.Floor(focusVox.Z / 32f));
        if (fc != _focusChunk0)
        {
            _focusChunk0 = fc;
            _sched.Reprioritize(_meshPrio);
        }
        if (_lvPending != 0) RunLayout();
        Lap(ResidencyPhase.Layout, ref t);

        if (_store != null) ProcessChecks();
        ProcessGenerated();
        Lap(ResidencyPhase.Install, ref t);
        ProbeAndDispatch();
        t = Now();
        Rederive();
        Lap(ResidencyPhase.Rederive, ref t);
        RequestMeshes();
        Lap(ResidencyPhase.MeshRequest, ref t);
        TakeMeshes();
        Lap(ResidencyPhase.TakeMeshes, ref t);
        // the display set is only decided on a complete layout: a half-applied diff could show a coarse chunk next to its
        // still-displayed children
        // over budget: the evaluation waits one Update (never more), so a busy frame does not pay for it twice
        if (_displayDirty && _lvPending == 0 && (TimeLeft(1.0) || _displayDeferred >= 1)) { _displayDeferred = 0; EvaluateDisplay(); }
        else if (_displayDirty) _displayDeferred++;
        if (_replaceQ.Count > 0) FlushReplacements();
        DisplayCost = _dispSpent;
        Lap(ResidencyPhase.Display, ref t);
        DrainEvictions();
    }

    /// <summary>True while the Update is below <paramref name="share"/> of its budget (always true without a budget).</summary>
    private bool TimeLeft(double share) => _budgetTicks <= 0 || (_o.Clock?.Invoke() ?? Stopwatch.GetTimestamp()) - _t0 < _budgetTicks * share;

    // ------------------------------------------------------------------------------------------------ layout changes

    /// <summary>An axis-aligned box of chunk coordinates, <c>[Min, Max)</c>; empty when any extent is not positive.</summary>
    private readonly struct Box(Int3 min, Int3 max)
    {
        public readonly Int3 Min = min, Max = max;
        public bool Empty => Max.X <= Min.X || Max.Y <= Min.Y || Max.Z <= Min.Z;
        public bool Contains(Int3 c) => c.X >= Min.X && c.X < Max.X && c.Y >= Min.Y && c.Y < Max.Y && c.Z >= Min.Z && c.Z < Max.Z;
        public Box Grow(int d) => new(new Int3(Min.X - d, Min.Y - d, Min.Z - d), new Int3(Max.X + d, Max.Y + d, Max.Z + d));
        public bool Same(in Box o) => Empty ? o.Empty : !o.Empty && Min == o.Min && Max == o.Max;
    }

    /// <summary>What a level wants: its box and the hole of the finer level inside it. A level that is switched off has neither.</summary>
    private struct LevelBoxes
    {
        public Box Foot, Hole;
        public bool Same(in LevelBoxes o) => Foot.Same(o.Foot) && Hole.Same(o.Hole);
    }

    /// <summary>A box of cells to reconcile; <c>SeamOnly</c> boxes (the ring around a change) only refresh the seam masks of wanted chunks.</summary>
    private readonly record struct WorkBox(Box B, bool SeamOnly);

    private LevelBoxes BoxesOf(int n)
    {
        var r = default(LevelBoxes);
        if (n < _layout.MinLevel) return r;
        _layout.Footprint(n, out Int3 a, out Int3 b);
        r.Foot = new Box(a, b);
        if (n > _layout.MinLevel)
        {
            _layout.Footprint(n - 1, out Int3 fa, out Int3 fb);
            r.Hole = new Box(new Int3(fa.X >> 1, fa.Y >> 1, fa.Z >> 1), new Int3(fb.X >> 1, fb.Y >> 1, fb.Z >> 1));
        }
        return r;
    }

    /// <summary>Compares what the layout wants now with what the last diff of each level was made for and queues a diff for the levels that differ.
    /// A diff in progress restarts against the new target (it is idempotent and still starts from what the records were last reconciled with).</summary>
    private void ScheduleLayout()
    {
        for (int n = 0; n < _levels; n++)
        {
            LevelBoxes now = BoxesOf(n);
            if (_lvTgt[n].Same(now)) continue;
            _lvTgt[n] = now;
            _displayDirty = true;
            if (_lvStage[n] == 0) { _lvPending++; _lvAge[n] = 0; }
            else if (_lvStage[n] == 2)
            {
                // restarted before it was done: the cells it queued may have been created or changed for the old target, so they stay on the list
                foreach (WorkBox wb in _lvWork[n]) if (!wb.SeamOnly) _lvCarry[n].Add(wb);
            }
            _lvStage[n] = 1;
            _lvCur[n] = 0;
            _lvBox[n] = 0;
        }
    }

    /// <summary>Adds the cells of <paramref name="a"/> that are not in <paramref name="b"/> as up to six boxes.</summary>
    private static void Subtract(Box a, Box b, bool seamOnly, List<WorkBox> into)
    {
        if (a.Empty) return;
        if (b.Empty || a.Max.X <= b.Min.X || a.Min.X >= b.Max.X || a.Max.Y <= b.Min.Y || a.Min.Y >= b.Max.Y || a.Max.Z <= b.Min.Z || a.Min.Z >= b.Max.Z) { into.Add(new WorkBox(a, seamOnly)); return; }
        Int3 lo = a.Min, hi = a.Max;
        if (lo.X < b.Min.X) { into.Add(new WorkBox(new Box(lo, new Int3(b.Min.X, hi.Y, hi.Z)), seamOnly)); lo = new Int3(b.Min.X, lo.Y, lo.Z); }
        if (hi.X > b.Max.X) { into.Add(new WorkBox(new Box(new Int3(b.Max.X, lo.Y, lo.Z), hi), seamOnly)); hi = new Int3(b.Max.X, hi.Y, hi.Z); }
        if (lo.Y < b.Min.Y) { into.Add(new WorkBox(new Box(lo, new Int3(hi.X, b.Min.Y, hi.Z)), seamOnly)); lo = new Int3(lo.X, b.Min.Y, lo.Z); }
        if (hi.Y > b.Max.Y) { into.Add(new WorkBox(new Box(new Int3(lo.X, b.Max.Y, lo.Z), hi), seamOnly)); hi = new Int3(hi.X, b.Max.Y, hi.Z); }
        if (lo.Z < b.Min.Z) { into.Add(new WorkBox(new Box(lo, new Int3(hi.X, hi.Y, b.Min.Z)), seamOnly)); lo = new Int3(lo.X, lo.Y, b.Min.Z); }
        if (hi.Z > b.Max.Z) { into.Add(new WorkBox(new Box(new Int3(lo.X, lo.Y, b.Max.Z), hi), seamOnly)); }
    }

    private void BuildWork(int n)
    {
        List<WorkBox> w = _lvWork[n];
        w.Clear();
        LevelBoxes rec = _lvRec[n], tgt = _lvTgt[n];
        // cells that entered or left the box, and cells that entered or left the hole
        Subtract(tgt.Foot, rec.Foot, false, w);
        Subtract(rec.Foot, tgt.Foot, false, w);
        Subtract(rec.Hole, tgt.Hole, false, w);
        Subtract(tgt.Hole, rec.Hole, false, w);
        List<WorkBox> carry = _lvCarry[n];
        if (carry.Count > 0) { w.AddRange(carry); carry.Clear(); }
        if (_o.LodSeams)
        {
            // the chunks next to a changed cell may need other walls
            int m = w.Count;
            for (int i = 0; i < m; i++)
            {
                if (w[i].SeamOnly) continue;
                Box g = w[i].B.Grow(1);
                _boxScratch.Clear();
                Subtract(g, w[i].B, true, _boxScratch);
                w.AddRange(_boxScratch);
            }
        }
    }

    /// <summary>Continues the layout diff of every level that has one pending, lowest level first, within 35% of the budget.</summary>
    private void RunLayout()
    {
        RunLayoutCore();
        for (int n = 0; n < _levels; n++) if (_lvStage[n] != 0) _lvAge[n]++;
    }

    /// <summary>Brings the record of one cell in line with the layout: wanted chunks get a record (and their walls), unwanted ones lose their
    /// wanted flag, and a record outside the box is queued for eviction unless it is still displayed or being generated (those leave on their own).</summary>
    private void ReconcileCell(int n, Int3 c, Dictionary<Int3, Rec> level)
    {
        level.TryGetValue(c, out Rec? r);
        bool inFoot = _layout.InFootprint(n, c);
        if (inFoot && !_layout.InHole(n, c))
        {
            if (r == null) Create(n, c);
            else
            {
                if (!r.Wanted) MakeWanted(r);
                if (_o.LodSeams) UpdateSeam(r);
            }
        }
        else if (r != null)
        {
            if (r.Wanted) MakeUnwanted(r);
            // a displayed chunk stays until what covers it is ready (EvaluateDisplay), a generating one is dropped when its result arrives;
            // the rest is evicted later, within the budget
            if (!inFoot && r.State is not (ResidencyState.Displayed or ResidencyState.Generating) && level.ContainsKey(c)) _evictQ.Enqueue(r);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void RunLayoutCore()
    {
        for (int n = 0; n < _levels; n++)
        {
            if (_lvStage[n] == 0) continue;
            Dictionary<Int3, Rec> level = _recs[n];
            if (_lvStage[n] == 1) { BuildWork(n); _lvStage[n] = 2; _lvCur[n] = 0; _lvBox[n] = 0; }
            List<WorkBox> work = _lvWork[n];
            int bi = _lvBox[n], cur = _lvCur[n], ticks = 0;
            for (; bi < work.Count; bi++, cur = 0)
            {
                WorkBox wb = work[bi];
                Box b = wb.B;
                int dx = b.Max.X - b.Min.X, dy = b.Max.Y - b.Min.Y, total = dx * dy * (b.Max.Z - b.Min.Z);
                int i = cur;
                for (; i < total; i++)
                {
                    if ((++ticks & 63) == 0 && _lvAge[n] == 0 && !TimeLeft(0.35)) break;
                    var c = new Int3(b.Min.X + i % dx, b.Min.Y + i / dx % dy, b.Min.Z + i / (dx * dy));
                    if (wb.SeamOnly)
                    {
                        if (level.TryGetValue(c, out Rec? r) && r.Wanted) UpdateSeam(r);
                    }
                    else ReconcileCell(n, c, level);
                }
                if (i < total) { _lvBox[n] = bi; _lvCur[n] = i; return; }
            }
            // done: the records now match the target this work was built for
            _lvRec[n] = _lvTgt[n];
            work.Clear();
            _lvStage[n] = 0;
            _lvPending--;
        }
    }

    /// <summary>Evicts queued chunks with the time that is left (at least 16 per Update so the backlog cannot grow without bound).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void DrainEvictions()
    {
        int done = 0;
        int floor = 16 + _evictQ.Count / 4;      // the backlog shrinks geometrically even with no time left
        while (_evictQ.Count > 0 && (done < floor || TimeLeft(1.0)))
        {
            Rec r = _evictQ.Dequeue();
            done++;
            if (!_recs[r.Lod].TryGetValue(r.C, out Rec? cur) || !ReferenceEquals(cur, r)) continue;
            if (r.Wanted || r.State is ResidencyState.Displayed or ResidencyState.Generating or ResidencyState.Evicting || _layout.InFootprint(r.Lod, r.C)) continue;
            Evict(r);
        }
    }


    // Records are recycled: a (chunk, level) comes and goes at the rate the focus moves, and an allocation per record is
    // what the collector then has to promote. A recycled record gets a new generation number, so every queue entry,
    // generator result and mesh result that still names it by (record, generation) is rejected as before; entries that
    // only name the record are re-validated against the tables (identity and state) where they are consumed.
    private Rec NewRec(int lod, Int3 c, ResidencyState state, bool wanted)
    {
        Rec r = _recPool.Count > 0 ? _recPool.Pop() : new Rec();
        r.Lod = lod; r.C = c; r.Gen = _nextGen++; r.State = state; r.Wanted = wanted;
        r.MeshPending = false; r.Air = false; r.Visible = false; r.Mesh = null; r.Replacement = null; r.InReplaceQ = false;
        r.RequestedAt = _time; r.MeshCount = 0; r.BlockedEpoch = -1; r.Waiting = false; r.InstalledAt = 0; r.Pooled = false; r.Edited = false; r.Saved = 0; r.Conn = ChunkConnectivity.AllConnected; r.HasConn = false; r.Seam = 0;
        r.WhyAcc = 0; r.HasLast = false;
        return r;
    }

    /// <summary>The record left every table and holds nothing (state Evicting): park it for reuse.</summary>
    private void Recycle(Rec r)
    {
        if (r.Pooled) return;
        r.Pooled = true;
        r.Mesh = null;
        if (r.InReplaceQ || r.Replacement != null) DropReplacement(r);
        _recPool.Push(r);
    }

    private void Create(int lod, Int3 c)
    {
        Rec r = NewRec(lod, c, ResidencyState.Requested, true);
        _recs[lod].Add(c, r);
        _requestedCount++;
        _unprobed[lod].L.Add(new Entry { R = r, Gen = r.Gen, Key = 0 });
        _listDirty[lod] = true;
    }

    private void MakeWanted(Rec r)
    {
        r.BlockedEpoch = -1;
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
                Recycle(r);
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
        if (r.InReplaceQ || r.Replacement != null) DropReplacement(r);
    }

    private void Evict(Rec r)
    {
        long t0 = Now();
        EvictCore(r);
        if (_prof) _phase[(int)ResidencyPhase.Evict] += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
    }

    private void EvictCore(Rec r)
    {
        if (r.State == ResidencyState.Evicting) return;
        if (r.Edited && r.State >= ResidencyState.Installed && UsesStore(r.Lod)) SaveRec(r);      // copy before the chunk leaves the store
        if (r.State >= ResidencyState.Installed && r.State != ResidencyState.Evicting) _vols[r.Lod].EvictChunk(r.C);
        DebugEvictions++;
        DropMesh(r);
        if (r.State == ResidencyState.Requested) _requestedCount--;
        r.State = ResidencyState.Evicting;
        r.Wanted = false;
        _obsolete.Remove(r);
        _pendingShow.Remove(r);
        _recs[r.Lod].Remove(r.C);
        // a pending mesh job is delivered later and dropped: no record, or a record without MeshPending
        if (r.MeshPending) { r.MeshPending = false; _meshPendingCount--; }
        Recycle(r);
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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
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
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l.L).Sort(EntryByKey);
        l.Head = 0;
    }

    private static readonly Comparison<Entry> EntryByKey = static (x, y) => x.Key.CompareTo(y.Key);      // cached: a sort call must not allocate a delegate

    private void SortIfNeeded(int n)
    {
        long t0 = Now();
        SortIfNeededCore(n);
        if (_prof) _phase[(int)ResidencyPhase.Sort] += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void SortIfNeededCore(int n)
    {
        var chunk = new Int3((int)MathF.Floor(_led.X / (32f * (1 << n))), (int)MathF.Floor(_led.Y / (32f * (1 << n))), (int)MathF.Floor(_led.Z / (32f * (1 << n))));
        bool moved = chunk != _lastSort[n];
        if (!_listDirty[n] && !(moved && (_ready[n].Count > 1 || _unprobed[n].Count > 1))) return;
        _lastSort[n] = chunk;
        _listDirty[n] = false;
        SortList(_unprobed[n]);
        SortList(_ready[n]);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void ProbeAndDispatch()
    {
        long t = Now();
        // stage A: uniform fast path, coarse levels first
        int probes = 0;
        for (int n = _levels - 1; n >= 0 && probes < _o.MaxUniformPerUpdate; n--)
        {
            PriList u = _unprobed[n];
            if (u.Count == 0) continue;
            SortIfNeeded(n);
            while (u.Head < u.L.Count && probes < _o.MaxUniformPerUpdate)
            {
                if ((probes & 31) == 31 && !TimeLeft(0.6)) break;
                Entry e = u.L[u.Head++];
                if (!EntryValid(e)) continue;
                probes++;
                Rec r = e.R;
                if (_store != null && r.Saved == 0 && UsesStore(n)) { r.Saved = 1; _checkQ.Add(e); continue; }      // asks the store first (IO thread)
                if (_gen.TryGetUniform(r.C, r.Lod, out byte id))
                {
                    _requestedCount--;
                    _vols[n].InstallUniform(r.C, id);
                    DebugUniformInstalls++;
                    OnInstalled(r);
                }
                else
                {
                    _ready[n].L.Add(e);
                    _listDirty[n] = true;
                }
            }
            u.Compact();
            if (!TimeLeft(0.6)) break;
        }

        if (_checkQ.Count > 0) FlushChecks();
        Lap(ResidencyPhase.Uniform, ref t);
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
                GenJob? job;
                lock (_genJobs) _genJobs.TryPop(out job);
                job ??= new GenJob(this);
                job.R = r;
                job.Gen = e.Gen;
                job.C = r.C;
                job.Lod = r.Lod;
                job.Saved = r.Saved == 3 && _store != null;
                _exec.Post(job.Run);
            }
            rd.Compact();
        }
        Lap(ResidencyPhase.Dispatch, ref t);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void ProcessGenerated()
    {
        int budget = _o.MaxInstallsPerUpdate;
        int installed = 0;
        while (budget > 0 && _done.TryDequeue(out GenDone d))
        {
            _inFlight--;
            Rec r = d.Rec;
            bool valid = r.Gen == d.Gen && r.State == ResidencyState.Generating && _recs[r.Lod].TryGetValue(r.C, out Rec? cur) && ReferenceEquals(cur, r);
            if (!valid) { StaleGenerationsDropped++; _vols[0].DiscardPrepared(d.Prep); continue; }          // evicted or re-requested meanwhile
            if (!r.Wanted && !_layout.InFootprint(r.Lod, r.C))
            {
                _recs[r.Lod].Remove(r.C);
                r.State = ResidencyState.Evicting;
                Recycle(r);
                StaleGenerationsDropped++;
                _vols[0].DiscardPrepared(d.Prep);
                continue;
            }
            budget--;
            _vols[r.Lod].InstallPrepared(r.C, d.Prep);
            DebugInstalls++;
            OnInstalled(r);
            if (r.Saved == 3 && r.Lod == 0 && !_o.PersistCoarseLevels) NotifyEdited(r.C);      // no saved coarse levels: derive them from the loaded edits
            // a few installs always go through; the rest wait for the share of the budget
            if (++installed >= 4 && !TimeLeft(0.6)) break;
        }
    }

    /// <summary>Gives an installed chunk the seam mask its position needs now (a change remeshes it, see <see cref="SeamMaskChanges"/>).</summary>
    private void UpdateSeam(Rec r)
    {
        if (r.State < ResidencyState.Installed || r.State == ResidencyState.Evicting || r.Air) return;
        uint m = NeededSeams(r.Lod, r.C);
        // A wall that is no longer needed only costs faces buried in the terrain, so it is dropped at the next mesh (RequestMesh)
        // instead of remeshing the chunk for it; a wall that is newly needed (a coarser neighbour appeared) must go in at once.
        if ((m & ~r.Seam) == 0) return;
        m |= r.Seam;
        r.Seam = m;
        if (_vols[r.Lod].SetOpenFaces(r.C, m) && r.MeshCount > 0) SeamMaskChanges++;
    }

    private bool UniformSolid(int lod, Int3 c) => _vols[lod].IsChunkUniform(c, out byte id) && id != 0;

    private static Int3 Step(Int3 c, int face) => (face >> 1) switch
    {
        0 => new Int3(c.X + ((face & 1) == 0 ? 1 : -1), c.Y, c.Z),
        1 => new Int3(c.X, c.Y + ((face & 1) == 0 ? 1 : -1), c.Z),
        _ => new Int3(c.X, c.Y, c.Z + ((face & 1) == 0 ? 1 : -1)),
    };

    /// <summary>The structural seam mask without the faces whose neighbouring chunks in the other level are known to be solid throughout
    /// (a wall there would be buried: deep underground chunks along a level border stay unmeshed).</summary>
    private uint NeededSeams(int lod, Int3 c)
    {
        uint m = _layout.SeamMask(lod, c);
        for (int f = 0; f < 6; f++)
        {
            if ((m & 1u << f) == 0) continue;
            Int3 nb = Step(c, f);
            bool solid;
            if (!_layout.InFootprint(lod, nb)) solid = UniformSolid(lod + 1, new Int3(nb.X >> 1, nb.Y >> 1, nb.Z >> 1));
            else
            {
                // the 2 x 2 chunks of the finer level that touch the shared face
                int a = f >> 1, near = (f & 1) == 0 ? 0 : 1;
                solid = true;
                for (int i = 0; i < 4 && solid; i++)
                {
                    int u = i & 1, v = i >> 1;
                    Int3 fc = a switch
                    {
                        0 => new Int3(2 * nb.X + near, 2 * nb.Y + u, 2 * nb.Z + v),
                        1 => new Int3(2 * nb.X + u, 2 * nb.Y + near, 2 * nb.Z + v),
                        _ => new Int3(2 * nb.X + u, 2 * nb.Y + v, 2 * nb.Z + near),
                    };
                    solid = UniformSolid(lod - 1, fc);
                }
            }
            if (solid) m &= ~(1u << f);
        }
        return m;
    }

    /// <summary>A chunk appeared or changed: the chunks across its level borders may need (or no longer need) their walls.</summary>
    private void PokeAcross(Rec r)
    {
        uint m = _layout.SeamMask(r.Lod, r.C);
        for (int f = 0; f < 6; f++)
        {
            if ((m & 1u << f) == 0) continue;
            Int3 nb = Step(r.C, f);
            if (!_layout.InFootprint(r.Lod, nb))
            {
                if (_recs[r.Lod + 1].TryGetValue(new Int3(nb.X >> 1, nb.Y >> 1, nb.Z >> 1), out Rec? o)) UpdateSeam(o);
                continue;
            }
            int a = f >> 1, near = (f & 1) == 0 ? 0 : 1;
            for (int i = 0; i < 4; i++)
            {
                int u = i & 1, v = i >> 1;
                Int3 fc = a switch
                {
                    0 => new Int3(2 * nb.X + near, 2 * nb.Y + u, 2 * nb.Z + v),
                    1 => new Int3(2 * nb.X + u, 2 * nb.Y + near, 2 * nb.Z + v),
                    _ => new Int3(2 * nb.X + u, 2 * nb.Y + v, 2 * nb.Z + near),
                };
                if (_recs[r.Lod - 1].TryGetValue(fc, out Rec? o)) UpdateSeam(o);
            }
        }
    }

    /// <summary>Meshed chunks that were queued for a new mesh because the level next to them changed (<see cref="ResidencyOptions.LodSeams"/>).</summary>
    public long SeamMaskChanges;

    private void OnInstalled(Rec r)
    {
        r.State = ResidencyState.Installed;
        r.InstalledAt = _time;
        r.Air = _vols[r.Lod].IsChunkUniform(r.C, out byte id) && id == 0;
        if (_o.LodSeams) { r.Seam = 0; UpdateSeam(r); PokeAcross(r); }
        if (r.Wanted && r.Air)
        {
            r.State = ResidencyState.Meshed;
            _pendingShow.Add(r);
            _displayDirty = true;
        }
    }

    // ------------------------------------------------------------------------------------------------ meshing

    private int MeshPriority(Rec r) => MeshPriorityAt(r.Lod, r.C);

    private int MeshPriorityAt(int lod, Int3 c)
    {
        double chunk = 1.0 / (1 << lod) / 32.0;
        double dx = (c.X + 0.5) - _led.X * chunk, dy = (c.Y + 0.5) - _led.Y * chunk, dz = (c.Z + 0.5) - _led.Z * chunk;
        double d2 = Math.Min(dx * dx + dy * dy + dz * dz, 1e6);
        return (_levels - 1 - lod) * 50_000_000 + (int)(d2 * 64);
    }

    private int MeshPriorityOfKey(Int3 key)
    {
        int lod = LodChunkSource.Decode(key, out Int3 c);
        return MeshPriorityAt(lod, c);
    }

    private void RequestMesh(Rec r)
    {
        if (_o.LodSeams && r.Seam != 0)
        {
            uint m = NeededSeams(r.Lod, r.C);
            if (m != r.Seam) { r.Seam = m; _vols[r.Lod].SetOpenFaces(r.C, m, markDirty: false); }
        }
        if (!r.MeshPending) { r.MeshPending = true; _meshPendingCount++; }
        DebugMeshRequests++;
        _reqKeys.Add(LodChunkSource.Key(r.Lod, r.C));      // flushed under one scheduler lock at the end of RequestMeshes
        _reqPri.Add(MeshPriority(r));
    }

    /// <summary>True while a face neighbour of a never-meshed chunk is still on its way (requested or generating) and the wait
    /// limit has not passed: meshing now would be redone when the neighbour's border arrives.</summary>
    private bool WaitsForNeighbours(Rec r)
    {
        if (r.MeshCount != 0 || _o.MeshNeighbourWaitSeconds <= 0 || _time - r.InstalledAt >= _o.MeshNeighbourWaitSeconds) return false;
        Dictionary<Int3, Rec> level = _recs[r.Lod];
        Int3 c = r.C;
        return Arriving(level, new Int3(c.X - 1, c.Y, c.Z)) || Arriving(level, new Int3(c.X + 1, c.Y, c.Z)) ||
               Arriving(level, new Int3(c.X, c.Y - 1, c.Z)) || Arriving(level, new Int3(c.X, c.Y + 1, c.Z)) ||
               Arriving(level, new Int3(c.X, c.Y, c.Z - 1)) || Arriving(level, new Int3(c.X, c.Y, c.Z + 1));
    }

    private static bool Arriving(Dictionary<Int3, Rec> level, Int3 c) =>
        level.TryGetValue(c, out Rec? n) && n.Wanted && n.State is ResidencyState.Requested or ResidencyState.Generating;

    /// <summary>Requests the mesh of a wanted, installed chunk, or parks it while neighbours are arriving.</summary>
    private bool RequestOrWait(Rec r)
    {
        if (WaitsForNeighbours(r))
        {
            if (!r.Waiting) { r.Waiting = true; _waiting.Add(r); }
            return false;
        }
        RequestMesh(r);
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void RequestMeshes()
    {
        int budget = _o.MaxMeshRequestsPerUpdate;
        if (_waiting.Count > 0)
        {
            // parked chunks go once their neighbours are in (or the wait limit passed)
            var keep = _waitSwap;
            keep.Clear();
            foreach (Rec r in _waiting)
            {
                if (!r.Waiting) continue;
                if (!r.Wanted || r.State != ResidencyState.Installed || r.Air || !_recs[r.Lod].TryGetValue(r.C, out Rec? cur) || !ReferenceEquals(cur, r)) { r.Waiting = false; continue; }
                if (budget > 0 && !WaitsForNeighbours(r)) { r.Waiting = false; RequestMesh(r); budget--; }
                else keep.Add(r);
            }
            _waitSwap = _waiting;
            _waiting = keep;
        }
        while (budget > 0 && _needMesh.Count > 0)
        {
            Rec r = _needMesh.Dequeue();
            if (!r.Wanted || r.State != ResidencyState.Installed || r.Air || r.Waiting) continue;
            if (RequestOrWait(r)) budget--;
        }
        // finest first is not needed here: the scheduler orders by priority
        int taken = 0;
        for (int n = 0; n < _levels && budget > 0; n++)
        {
            SparseVolume v = _vols[n];
            while (budget > 0 && ((++taken & 63) != 0 || TimeLeft(0.85)) && v.TryDequeueDirty(out Int3 c, out byte why))
            {
                if (!_recs[n].TryGetValue(c, out Rec? r) || r.State < ResidencyState.Installed || r.State == ResidencyState.Evicting) continue;
                bool air = v.IsChunkUniform(c, out byte id) && id == 0;
                if (_o.LodSeams && r.MeshCount > 0) PokeAcross(r);       // an edit may have changed what the chunks across a level border see
                if (air && r.Air) continue;
                r.Air = air;
                if (!r.Wanted) continue;      // retired chunks are meshed when they become wanted again
                if (air)
                {
                    // an edit emptied it: show nothing, mesh not needed
                    if (r.State == ResidencyState.Displayed && r.Visible) { _events.Add(new DisplayEvent(false, r.C, r.Lod, null)); r.Visible = false; }
                    continue;
                }
                if (r.Waiting) continue;
                r.WhyAcc |= why;
                if (r.MeshCount > 0)
                {
                    DebugRemeshWhy[why & 127]++;
                    if (r.State == ResidencyState.Displayed) DebugRemeshWhyDisplayed[why & 127]++;
                }
                if (RequestOrWait(r)) budget--;
            }
        }
        if (_reqKeys.Count > 0)
        {
            _sched.RequestBatch(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_reqKeys), System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_reqPri));
            _reqKeys.Clear();
            _reqPri.Clear();
        }
    }

    /// <summary>Most refinement meshes (finer chunks waiting to replace a displayed coarser one) parked under the display budget; beyond it the workers' results stay in the scheduler.</summary>
    private const int DeferredLimit = 192;

    /// <summary>True for the first mesh of a wanted chunk that sits under a displayed coarser chunk: it only refines what is already on screen, so it may
    /// wait for the display budget (a chunk that fills space nothing displays never does).</summary>
    private bool IsRefinement(int lod, Int3 c) =>
        _recs[lod].TryGetValue(c, out Rec? r) && r.Wanted && r.State == ResidencyState.Installed && r.MeshPending && DisplayedAncestor(r);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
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
        // refinements that waited for the budget, oldest (nearest and coarsest first, the order the workers delivered them) first
        int accepted = 0;
        if (_deferred.Count > 0)
        {
            int i = 0;
            for (; i < _deferred.Count; i++)
            {
                if (_dispLimited && accepted > 0 && _acceptSpent >= DisplayBudget) break;
                var h = _deferred[i];
                _acceptSpent += h.M.VertexCount;
                accepted++;
                AcceptMesh(h.Lod, h.C, h.M);
            }
            _deferred.RemoveRange(0, i);
        }
        while (!(_dispLimited && _deferred.Count >= DeferredLimit) && _sched.TryTakeResult(out Int3 key, out MeshData m))
        {
            int lod = LodChunkSource.Decode(key, out Int3 c);
            if (_o.AcceptMeshHook != null && !_o.AcceptMeshHook(lod, c)) { _held.Add((lod, c, m)); continue; }
            if (_dispLimited && IsRefinement(lod, c))
            {
                if (accepted > 0 && _acceptSpent >= DisplayBudget) { _deferred.Add((lod, c, m)); continue; }
                _acceptSpent += m.VertexCount;
                accepted++;
            }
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
        _meshesAccepted++; if (r.MeshCount++ == 0) _chunksMeshed++;
        _meshPendingCount--;
        bool sameGeo = false;
        {
            int verts = m.IsEmpty ? 0 : m.VertexCount;
            ulong hash = m.HasGeometryHash ? m.GeometryHash : 0;
            sameGeo = m.HasGeometryHash && r.HasLast && verts == r.LastVerts && hash == r.LastHash;
            if (r.MeshCount > 1 && r.HasLast)
            {
                int w = r.WhyAcc & 127;
                DebugRemeshResult[w]++;
                if (verts == 0 && r.LastVerts == 0) DebugRemeshEmpty[w]++;
                else if (verts == r.LastVerts && hash == r.LastHash) DebugRemeshSame[w]++;
            }
            r.HasLast = true; r.LastVerts = verts; r.LastHash = hash; r.WhyAcc = 0;
        }
        if (lod == 0 && m.HasConnectivity)
        {
            if (!r.HasConn || r.Conn != m.Connectivity) _connRevision++;
            r.Conn = m.Connectivity; r.HasConn = true;
        }
        // the scheduler folds a request that arrived during the job into one result; a later change delivers another
        if (!r.Wanted) { AcceptedUnwanted++; _sched.Return(m); return; }   // retired, or an obsolete displayed chunk that keeps its old mesh until swapped out
        MeshData? mesh = m;
        if (m.IsEmpty) { _sched.Return(m); mesh = null; }
        switch (r.State)
        {
            case ResidencyState.Installed:
                AcceptedFirst++;
                r.State = ResidencyState.Meshed;
                r.Mesh = mesh;
                _pendingShow.Add(r);
                _displayDirty = true;
                break;
            case ResidencyState.Meshed:
                AcceptedReplacedPending++;
                DropMesh(r);
                r.Mesh = mesh;
                break;
            case ResidencyState.Displayed:
                AcceptedReplacedDisplayed++;
                if (_dispLimited)
                {
                    // under a display budget the replacement waits its turn (newest wins)
                    if (r.Replacement != null) _sched.Return(r.Replacement);
                    r.Replacement = mesh;
                    r.ReplacementCost = mesh == null ? 0 : sameGeo ? Math.Min(mesh.VertexCount, 256) : mesh.VertexCount;
                    if (!r.InReplaceQ) { r.InReplaceQ = true; _replaceQ.Enqueue(r); }
                    break;
                }
                EmitReplacement(r, mesh);
                break;
        }
    }

    // ------------------------------------------------------------------------------------------------ display set

    private void EmitReplacement(Rec r, MeshData? mesh)
    {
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
    }

    /// <summary>Releases waiting replacement meshes of displayed chunks while the display budget lasts (at least one unit with a cost per Update).</summary>
    private void FlushReplacements()
    {
        while (_replaceQ.Count > 0)
        {
            Rec r = _replaceQ.Peek();
            if (!r.InReplaceQ) { _replaceQ.Dequeue(); continue; }      // dropped while waiting
            int cost = r.ReplacementCost;
            if (cost > 0 && _dispLimited && _dispSpent >= DisplayBudget && _dispUnits > 0) break;
            _replaceQ.Dequeue();
            r.InReplaceQ = false;
            MeshData? m = r.Replacement;
            r.Replacement = null;
            if (r.State != ResidencyState.Displayed || !r.Wanted) { if (m != null) _sched.Return(m); continue; }
            EmitReplacement(r, m);
            if (cost > 0) { _dispSpent += cost; _dispUnits++; }
        }
    }

    private void DropReplacement(Rec r)
    {
        if (r.Replacement != null) { _sched.Return(r.Replacement); r.Replacement = null; }
        r.InReplaceQ = false;       // the queue entry is skipped when it comes up
    }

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
        _hideEpoch[r.Lod]++;
        if (r.Visible) { _events.Add(new DisplayEvent(false, r.C, r.Lod, null)); r.Visible = false; }
        _obsolete.Remove(r);
        if (r.InReplaceQ || r.Replacement != null) DropReplacement(r);
        if (_layout.InFootprint(r.Lod, r.C)) r.State = ResidencyState.Installed;   // kept resident for when it is wanted again
        else { r.State = ResidencyState.Installed; _evictQ.Enqueue(r); }      // evicted later with the time that is left, not inside the swap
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

    /// <summary>One swap that must reach the renderer in a single Update: a group of obsolete displayed chunks replaced by one coarser chunk
    /// (<see cref="Parent"/>), or one obsolete chunk replaced by the finer chunks in <see cref="_unitLeaves"/>.</summary>
    private struct DisplayUnit
    {
        public Rec Head;
        public Rec? Parent;
        public List<Rec>? Group;
        public int LeafStart, LeafCount, Cost;
        public float Key;
    }

    private struct ShowCand { public Rec R; public int Cost; }

    private static readonly Comparison<DisplayUnit> UnitByKey = static (a, b) => a.Key.CompareTo(b.Key);

    /// <summary>Distance of a chunk's centre from the focus in level-0 chunk units (ordering of units under the display budget: nearest first).</summary>
    private float DisplayKey(int lod, Int3 c)
    {
        double chunk = 1.0 / (1 << lod) / 32.0;
        double dx = (c.X + 0.5) - _led.X * chunk, dy = (c.Y + 0.5) - _led.Y * chunk, dz = (c.Z + 0.5) - _led.Z * chunk;
        return (float)(Math.Sqrt(dx * dx + dy * dy + dz * dz) * (1 << lod));
    }

    private static int CostOf(Rec r) => r.Mesh?.VertexCount ?? 0;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void EvaluateDisplay()
    {
        _displayDirty = false;
        bool deferred = false;
        _heldParents.Clear();

        // 1. displayed chunks that are no longer wanted: swap them for what covers them, or drop them
        if (_obsolete.Count > 0)
        {
            _scratch.Clear();
            _scratch.AddRange(_obsolete);
            _units.Clear();
            _unitLeaves.Clear();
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
                        var u = new DisplayUnit { Head = a, LeafStart = _unitLeaves.Count, LeafCount = _leaves.Count, Cost = a.Visible ? a.LastVerts : 0, Key = _dispLimited ? DisplayKey(a.Lod, a.C) : 0 };
                        foreach (Rec l in _leaves) { _unitLeaves.Add(l); u.Cost += CostOf(l); }
                        _units.Add(u);
                    }
                }
                else { if (a.Visible) _dispSpent += a.LastVerts; HideRec(a); }      // left the outermost level: nothing replaces it
            }
            foreach (var kv in _groups)
            {
                if (kv.Key.State == ResidencyState.Meshed)
                {
                    int hides = 0;
                    foreach (Rec a in kv.Value) if (a.Visible) hides += a.LastVerts;
                    _units.Add(new DisplayUnit { Head = kv.Value[0], Parent = kv.Key, Group = kv.Value, Cost = CostOf(kv.Key) + hides, Key = _dispLimited ? DisplayKey(kv.Key.Lod, kv.Key.C) : 0 });
                }
                else { kv.Value.Clear(); _listPool.Push(kv.Value); }
            }
            _groups.Clear();
            if (_dispLimited && _units.Count > 1) SortUnitsIfOverBudget();
            for (int i = 0; i < _units.Count; i++)
            {
                DisplayUnit u = _units[i];
                if (u.Cost > 0 && _dispLimited && _dispSpent >= DisplayBudget && _dispUnits > 0)
                {
                    deferred = true;
                    if (u.Group != null)
                    {
                        _heldParents.Add(u.Parent!);       // its children stay displayed until the swap: showing the parent now would overlap them
                        u.Group.Clear(); _listPool.Push(u.Group);
                    }
                    continue;
                }
                if (u.Group != null)
                {
                    foreach (Rec a in u.Group) HideRec(a);
                    ShowRec(u.Parent!);
                    u.Group.Clear();
                    _listPool.Push(u.Group);
                }
                else
                {
                    HideRec(u.Head);
                    for (int k = 0; k < u.LeafCount; k++) ShowRec(_unitLeaves[u.LeafStart + k]);
                }
                if (u.Cost > 0) { _dispSpent += u.Cost; _dispUnits++; }
            }
            _units.Clear();
            _unitLeaves.Clear();
        }

        // 2. wanted, meshed chunks with nothing displayed above them show up
        if (_pendingShow.Count > 0)
        {
            Span<int> above = stackalloc int[_levels + 1];
            for (int m = _levels - 1; m >= 0; m--) above[m] = above[m + 1] + (m + 1 < _levels ? _hideEpoch[m + 1] : 0);
            _scratch.Clear();
            _scratch.AddRange(_pendingShow);
            _shows.Clear();
            foreach (Rec r in _scratch)
            {
                if (!r.Wanted || r.State != ResidencyState.Meshed) { _pendingShow.Remove(r); continue; }
                int e = above[r.Lod];
                if (_heldParents.Contains(r)) continue;       // its displayed children wait for the budget: the swap shows it
                if (r.BlockedEpoch == e) continue;       // still blocked: nothing above it was hidden since the last check
                if (DisplayedAncestor(r)) { r.BlockedEpoch = e; continue; }      // waits for its siblings (step 1 swaps them together)
                _shows.Add(new ShowCand { R = r, Cost = CostOf(r) });
            }
            // chunks that fill space nothing displays yet (the leading edge of every level) are never held back: a hole is worse than a late detail
            foreach (ShowCand c in _shows)
            {
                ShowRec(c.R);
                if (c.Cost > 0) { _dispSpent += c.Cost; _dispUnits++; ExemptCost += c.Cost; }
            }
            _shows.Clear();
        }
        if (deferred) _displayDirty = true;       // the rest is released by the next Update
    }

    private void SortUnitsIfOverBudget()
    {
        long total = 0;
        foreach (DisplayUnit u in _units) total += u.Cost;
        if (_dispSpent + total > DisplayBudget) _units.Sort(UnitByKey);
    }

    // ------------------------------------------------------------------------------------------------ edits

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void Rederive()
    {
        // 1. publish finished jobs
        int published = 0;
        while (_rdDone.TryDequeue(out RederiveDone d))
        {
            int n = d.Key.Lod;
            _rdInFlight[n]--;
            _rdActive.Remove(d.Key);
            _recs[n].TryGetValue(d.Key.C, out Rec? cur);
            // valid when the chunk is still the one the job started from (resident record, or still no record at all)
            bool same = d.Rec == null ? cur == null : ReferenceEquals(cur, d.Rec) && cur.Gen == d.RecGen && cur.State >= ResidencyState.Installed && cur.State != ResidencyState.Evicting;
            if (d.Prep == null || !same || !_layout.InFootprint(n, d.Key.C))
            {
                if (d.Prep == null || same) { }       // nothing to publish
                else _stale.Add(d.Key);                 // the chunk changed under the job: derive again from what is there now
                if (d.Prep != null) _vols[0].DiscardPrepared(d.Prep);
                continue;
            }
            _vols[n].InstallPrepared(d.Key.C, d.Prep);
            Rec rec = d.Rec!;
            if (d.Rec == null)
            {
                // kept resident (not wanted: it lies under finer levels) so the edit survives until it is needed
                rec = NewRec(n, d.Key.C, ResidencyState.Installed, false);
                rec.InstalledAt = _time;
                _recs[n].Add(d.Key.C, rec);
            }
            rec.Air = _vols[n].IsChunkUniform(d.Key.C, out byte id) && id == 0;
            if (UsesStore(n)) rec.Edited = true;
            if (++published >= 4 && !TimeLeft(0.7)) break;
        }

        if (_stale.Count == 0) return;
        // 2. start jobs, lowest level first: a level starts only when every level below is done and published
        int budget = _o.MaxRederivePerUpdate;
        for (int n = 1; n < _levels && budget > 0; n++)
        {
            if (_rdInFlight[n - 1] > 0) return;      // level n reads level n-1: wait for its jobs
            _keyScratch.Clear();
            foreach (ChunkKey sk in _stale) if (sk.Lod == n) _keyScratch.Add(sk);
            if (_keyScratch.Count == 0) continue;
            SparseVolume child = _vols[n - 1];
            for (int ki = 0; ki < _keyScratch.Count; ki++)
            {
                ChunkKey k = _keyScratch[ki];
                if (budget <= 0) return;
                if (_rdActive.Contains(k)) continue;      // one job per chunk at a time; the next edit is picked up afterwards
                if (!_layout.InFootprint(n, k.C)) { _stale.Remove(k); continue; }
                _recs[n].TryGetValue(k.C, out Rec? rec);
                if (rec != null && rec.State is ResidencyState.Requested or ResidencyState.Generating) continue;   // retried once installed

                bool any = false;
                for (int i = 0; i < 8 && !any; i++)
                    any = child.IsResident(new Int3((k.C.X << 1) | (i & 1), (k.C.Y << 1) | ((i >> 1) & 1), (k.C.Z << 1) | (i >> 2)));
                _stale.Remove(k);
                if (!any) continue;
                _rdActive.Add(k);
                _rdInFlight[n]++;
                budget--;
                RdJob? job;
                lock (_rdJobs) _rdJobs.TryPop(out job);
                job ??= new RdJob(this);
                job.Key = k;
                job.Rec = rec;
                job.RecGen = rec?.Gen ?? 0;
                job.Child = child;
                job.Parent = _vols[n];
                // the parent's current data (resident chunk, or the generator's when it was not resident), then each resident
                // child downsampled into its octant: all on a worker, the main thread only publishes
                _exec.Post(job.Run);
            }
            if (HasStale(n) || _rdInFlight[n] > 0) return;
        }
    }

    private bool HasStale(int n)
    {
        foreach (ChunkKey k in _stale) if (k.Lod == n) return true;
        return false;
    }

    /// <summary>One re-derive dispatch, pooled with its delegate and two scratch chunks.</summary>
    private sealed class RdJob
    {
        private readonly ResidencyManager _m;
        public readonly Action Run;
        public ChunkKey Key;
        public Rec? Rec;
        public int RecGen;
        public SparseVolume Child = null!, Parent = null!;
        private readonly byte[] _parent = new byte[VoxelVolume.ChunkVolume], _childBuf = new byte[VoxelVolume.ChunkVolume];

        public RdJob(ResidencyManager m) { _m = m; Run = Execute; }

        private void Execute()
        {
            ResidencyManager m = _m;
            SparseVolume.PreparedChunk? prep = null;
            long a0 = StreamingAllocProbe.Begin();
            try
            {
                byte[] parent = _parent, childBuf = _childBuf;
                bool ok = true;
                if (Rec == null)
                {
                    bool loaded = false;
                    if (m.UsesStore(Key.Lod)) { try { loaded = m._store!.TryLoad(StoreKey(Key.Lod, Key.C), parent); } catch (Exception) { loaded = false; } }
                    if (!loaded) m._gen.Generate(Key.C, Key.Lod, parent);
                }
                else ok = Parent.ReadChunk(Key.C, parent);
                if (ok)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        var cc = new Int3((Key.C.X << 1) | (i & 1), (Key.C.Y << 1) | ((i >> 1) & 1), (Key.C.Z << 1) | (i >> 2));
                        if (!Child.ReadChunk(cc, childBuf)) continue;
                        LodDownsample.DownsampleInto(childBuf, parent, (i & 1) * 16, ((i >> 1) & 1) * 16, (i >> 2) * 16);
                    }
                    prep = SparseVolume.Prepare(parent, m._o.PackedStorage, m._pool);
                }
            }
            catch (Exception e)
            {
                if (Interlocked.Exchange(ref m._faultReported, 1) == 0)
                    Console.Error.WriteLine($"VoxelKit: re-deriving chunk {Key.C} at level {Key.Lod} failed. {e}");
            }
            StreamingAllocProbe.End(AllocKind.Rederive, a0);
            var done = new RederiveDone(Key, Rec, RecGen, prep);
            Rec = null;
            Child = Parent = null!;
            lock (m._rdJobs) m._rdJobs.Push(this);
            m._rdDone.Enqueue(done);
        }
    }

    // ------------------------------------------------------------------------------------------------ shutdown

    /// <summary>Stops the workers. Results in flight are lost.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        if (_store != null) Flush();
        _disposed = true;
        _sched.Dispose();
        if (_ownsExec) _exec.Dispose();
        if (_ownsIo) _io!.Dispose();
    }
}

/// <summary>Presents the per-level stores as one <see cref="IChunkSource"/> with key <c>(x, y + lod * 2^24, z)</c>.</summary>
internal sealed class LodChunkSource : IChunkSource, IReadEpochSource
{
    private const int Band = 1 << 24;
    private const long Bias = 1 << 23;
    private readonly SparseVolume[] _v;

    private readonly ChunkBufferPool? _pool;

    private readonly bool _closed;

    public LodChunkSource(SparseVolume[] levels, ChunkBufferPool? pool = null, bool closed = false) { _v = levels; _pool = pool; _closed = closed; }

    int IReadEpochSource.ReadSlots => _pool?.ReaderSlots ?? 0;
    void IReadEpochSource.EnterRead(int slot) => _pool?.Enter(slot);
    void IReadEpochSource.ExitRead(int slot) => _pool?.Exit(slot);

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

    public uint OpenFaces(Int3 chunk)
    {
        SparseVolume? v = Pick(chunk, out Int3 c);
        if (v == null) return 0;
        uint m = v.OpenFaces(c);
        if (_closed && !v.IsChunkUniform(c, out _))
        {
            // walls on every face; the AO border stays what the level borders (m) say, so the occlusion is what an open mesh would get
            return 63 | IChunkSource.OpenFacesAoSplit | (m << 8);
        }
        return m;
    }
}
