using Godot;

namespace VoxelKit.Engine;

/// <summary>
/// The streaming, level-of-detail voxel terrain in the scene: the opt-in counterpart of <see cref="VoxelWorld"/> for worlds
/// that do not fit in memory. Terrain comes from your <see cref="IVoxelGenerator"/>; a clipmap of nine (by default) level-of-detail
/// rings follows <see cref="Focus"/> and is generated, meshed and drawn on worker threads. Level 0 (full resolution) around the focus
/// has collision, edits, debris and optional cave culling; coarser levels only draw (out to roughly 10 km with the defaults at 8 cm
/// voxels). <see cref="VoxelWorld"/> is unchanged and remains the right node for a fixed-size world.
///
/// Scene contract:
/// - Placement: like <see cref="VoxelWorld"/>, simplest at the origin with identity rotation and scale 1 (voxel (x, y, z) has its low
///   corner at world (x, y, z) * <see cref="VoxelSize"/>); the node's transform is honoured and followed. Coordinates are signed
///   and unbounded (stay within about 2^23 level-0 chunks of the origin, see docs/streaming.md).
/// - Rendering and collision use servers directly, no child nodes. Level-0 chunk bodies are on <see cref="CollisionLayer"/> and have
///   this node attached as their object, so a physics ray reports this VoxelTerrain as its <c>collider</c>.
/// - <see cref="Visible"/> and <see cref="Layers"/> are honoured (the chunks are drawn through the RenderingServer, so the node's own
///   flags would not reach them otherwise). Colliders stay when the node is hidden.
/// - Per frame (in _Process): feeds the focus position and velocity to the residency manager, applies its display events to the
///   renderer (the coarse-to-fine swaps in one frame), builds level-0 colliders nearest first, updates cave culling.
///
/// Differences from <see cref="VoxelWorld"/>: edits, queries and raycasts only see <b>resident level-0 chunks</b> (a point beyond them
/// is empty, an edit there is a no-op with an empty result); a ray stops at the edge of the resident level-0 box; there is no
/// <c>SolidLength</c>; <see cref="HotChunks"/> defaults to false (the streamer remeshes chunks as neighbours arrive, which would
/// look like edits). Edits persist when <see cref="SavePath"/> is set.
///
/// Threading: every member is main-thread only.
/// </summary>
public partial class VoxelTerrain : Node3D
{
    private const double LoadFrameBudgetMs = 14.0;
    private const float DebrisDetachedShare = 0.25f;
    private const float TeleportSpeed = 2000f;      // m/s: a larger step in one frame is a jump, not a flight
    private const double CullRerunSeconds = 0.1;    // connectivity changes re-run the cave search at most this often

    private IVoxelGenerator? _generator;
    private VoxelPalette? _palette;
    private float _voxelSize = Constants.WorldVoxelSize;
    /// <summary>Measurement hook (perf harness): time the phases of the residency update.</summary>
    internal static bool DebugProfilePhases;
    private ResidencyOptions? _userOptions;
    private bool _configured, _active, _loaded;

    private ResidencyManager? _res;
    private ChunkLodRenderer? _render;
    private ChunkColliders? _colliders;
    private ChunkRegionStore? _store;
    private CaveCullerWindow? _window;
    private Int3 _lastCullCell = new(int.MinValue, 0, 0);
    private int _lastCullRevision = -1;
    private double _lastCullTime;
    private int _updates;
    private readonly List<Int3> _doneScratch = new();

    private long _lastPreTicks;
    private int _lastApplyVerts;
    private double _msPerVertex;      // measured cost of the pre-draw upload per vertex handed to the renderer (moving average)
    private Vector3 _lastFocus, _velocity;
    private bool _haveLastFocus;
    private uint _layers = 1;
    private bool _coarseShadows = true;
    private int _coarseLevel = 1;
    private double _applyBudgetMs = 4.0;
    private bool _hot;
    private Vector3[] _noFaces = Array.Empty<Vector3>();

    // floating origin
    private Int3 _origin;                 // absolute level-0 voxel that sits at the node's local zero; multiple of RebaseGrain
    private const int RebaseGrain = 64;   // voxels: 2 level-0 chunks (see docs/streaming.md "Floating origin")

    // ---- settings ----

    /// <summary>
    /// Floating origin (metres; default <b>0 = off</b>, which leaves everything exactly as before; live). When the focus is farther than this
    /// from the node's local zero, the node shifts its internal origin by a whole number of level-0 chunk pairs (<see cref="RebaseGrain"/>
    /// voxels = 2 chunks per axis) toward the focus, moves every render instance and collider body by the same amount, and raises
    /// <see cref="OriginShifted"/>. Nothing is regenerated, re-meshed or re-uploaded. See docs/streaming.md "Floating origin" for what the
    /// game has to move. Use a value of a few hundred metres to a few kilometres (not below about 20 m).
    /// </summary>
    public float RebaseThreshold { get; set; }

    /// <summary>
    /// Raised after the origin shifted, in the frame it happened (in this node's <c>_Process</c>, before that frame's physics step).
    /// The argument is the world-space distance the origin moved: <b>every voxel of the terrain just moved by -delta in the world</b>, so a game moves
    /// its own nodes (camera, player, rigid bodies, effects) by <b>-delta</b>, e.g. <c>node.GlobalPosition -= delta</c>, to stay at the same spot of
    /// the terrain. The <see cref="Focus"/> node must be moved in the handler too (it is read again right after).
    /// </summary>
    public event Action<Vector3>? OriginShifted;

    /// <summary>The accumulated shift in world metres: a point at world position <c>p</c> now is at <c>p + OriginOffset</c> in the frame
    /// where the terrain never shifted. Zero until the first shift. Precision: exact to float rounding of the sum, use <see cref="OriginVoxels"/> for integer maths.</summary>
    public Vector3 OriginOffset => Xf.Basis * new Vector3((float)(_origin.X * (double)_voxelSize), (float)(_origin.Y * (double)_voxelSize), (float)(_origin.Z * (double)_voxelSize));

    /// <summary>The same offset as an absolute voxel coordinate: the voxel that is at the node's local zero. Zero until the first shift.</summary>
    public Int3 OriginVoxels => _origin;

    /// <summary>Build border walls where levels of different detail meet, so no cracks show between them (default true;
    /// see docs/streaming.md "Seams"). Takes effect at <see cref="Start"/>.</summary>
    public bool LodSeams { get; set; } = true;

    /// <summary>Directory of the edit store; null or empty (default) = edits are not saved. <c>user://</c> and <c>res://</c> paths are
    /// globalized. Read by <see cref="Start"/>. Only edited chunks are written (see "Persistence" in docs/streaming.md).</summary>
    public string? SavePath { get; set; }

    /// <summary>The node whose position and velocity drive residency. Null (default): the active <see cref="Camera3D"/> of the viewport,
    /// else this node's origin. Velocity is measured from the position change between frames.</summary>
    public Node3D? Focus { get; set; }

    /// <summary>
    /// Speed-dependent finest level (default <b>false</b>, opt-in; read by <see cref="Start"/>). When on, a fast <see cref="Focus"/> drops the
    /// finest levels it would outrun: the finest level kept is the first one the focus needs at least <see cref="AdaptiveDetailSeconds"/> to
    /// cross (<see cref="FinestLevelPolicy"/>; with the defaults level 0 up to 13.6 m/s, level 1 to 27, level 2 to 55, level 3 to 109, level 4 to 218,
    /// level 5 to 437 m/s). The level rises at once when the speed rises and drops again only after the speed stayed low enough for a finer
    /// level (with a 25 % margin) for 0.5 s. This is what keeps the main-thread cost of a fast flight at a fraction of the always-everything
    /// cost (see docs/streaming.md "Adaptive detail").
    /// <para><b>Gameplay trade-off.</b> While level 0 is off there is <b>no collision, no edit, no carve, no raycast hit and no
    /// <see cref="IsSolidAt"/> result</b> in the region level 0 would cover, and no level-0 debris collision against terrain: these only exist
    /// on resident level-0 chunks. The terrain still draws, one level coarser at a time (half the resolution per level of drop). Use it for flight, vehicles
    /// and cameras, not for a character that must stand on and dig into the ground at speed; the speeds at which level 0 goes (above
    /// about 13 m/s with <see cref="AdaptiveDetailSeconds"/> 1.5) are above running. A game that needs collision at speed keeps this off or
    /// lowers <see cref="AdaptiveDetailSeconds"/> to keep level 0 longer. When the focus slows down the finer levels are back within
    /// 0.2 to 0.9 s (as after a stop), and physics bodies that were inside level 0 fall until their colliders return.</para></summary>
    public bool AdaptiveDetail { get; set; }

    /// <summary>With <see cref="AdaptiveDetail"/>: seconds the focus must need at least to cross the finest level's half extent (default 1.5).
    /// Higher values drop the finest levels earlier (cheaper, less collision at speed), lower ones keep them longer. Read by <see cref="Start"/>.</summary>
    public float AdaptiveDetailSeconds { get; set; } = 1.5f;

    /// <summary>The finest level that is streamed and drawn now: 0 unless <see cref="AdaptiveDetail"/> dropped finer levels because the focus is fast.</summary>
    public int FinestLevel => _res?.Layout.MinLevel ?? 0;

    /// <summary>Closed chunk meshes (default true; <see cref="ResidencyOptions.ClosedChunks"/>): every chunk that is not uniform gets walls on all six faces, so its
    /// geometry no longer depends on its neighbours or on level borders and a neighbour arriving or a level border moving costs a texture write
    /// instead of a mesh upload. Ambient occlusion is unchanged (verified with screenshot diffs, docs/streaming.md "Closed chunk meshes"); the price is
    /// about 14 % more vertices in surface chunks, buried inside the ground. A camera or body inside the terrain sees or touches the extra walls.
    /// Read by <see cref="Start"/>; needs <see cref="LodSeams"/>.</summary>
    public bool ClosedChunks { get; set; } = true;

    /// <summary>Shader AO (default true), as <see cref="VoxelWorld.ShaderAo"/>. Read by <see cref="Start"/>.</summary>
    public bool ShaderAo { get; set; } = true;
    /// <summary>With <see cref="ShaderAo"/>: also use shader AO on LOD levels above 0 (default true; false makes coarse levels use the AO baked by the mesher,
    /// which costs no occupancy texture writes). Read by <see cref="Start"/>.</summary>
    public bool CoarseShaderAo { get; set; } = true;

    /// <summary>Compact 16-byte vertices (default false), as <see cref="VoxelWorld.CompactVertices"/>. Read by <see cref="Start"/>.</summary>
    public bool CompactVertices { get; set; }

    /// <summary>Cave culling of level 0 (default false): a <see cref="CaveCullerWindow"/> over the level-0 box around the camera. As
    /// <see cref="VoxelWorld.OcclusionCulling"/>: assumes one camera. Read by <see cref="Start"/>.</summary>
    public bool OcclusionCulling { get; set; }

    /// <summary>Hot chunks on level 0 (default <b>false</b>, unlike <see cref="VoxelWorld.HotChunks"/>: every remesh of an uploaded
    /// chunk, including those caused by streaming neighbours, would count as an edit and cost an extra draw call for 2 s). Live.</summary>
    public bool HotChunks
    {
        get => _hot;
        set { _hot = value; if (_render != null) _render.HotChunks = value; }
    }

    /// <summary>Physics layer bits of the level-0 chunk bodies (default 1). Read by <see cref="Start"/>.</summary>
    public uint CollisionLayer { get; set; } = 1;

    /// <summary>Level-0 chunk colliders rebuilt per frame at most (default 2, nearest first). While the backlog is long (more than 8 times
    /// this), the node also builds colliders for up to 1.5 ms per frame so a fast flight does not leave holes in the physics.</summary>
    public int MaxCollidersPerFrame { get; set; } = 2;

    /// <summary>Sub-cells per chunk edge for collision, 1 (default), 2 or 4 (<see cref="VoxelWorld.CollisionSubdivision"/>). Read by <see cref="Start"/>.</summary>
    public int CollisionSubdivision { get; set; } = 1;

    /// <summary>Flood-fill cap for pieces cut loose by a carve (default 20000), as <see cref="VoxelWorld.IslandMaxVoxels"/>. A piece next to
    /// non-resident space counts as supported (see docs/streaming.md).</summary>
    public int IslandMaxVoxels { get; set; } = 20000;

    /// <summary>Mesh worker threads; 0 (default) = processor count minus 2, at least 1. Read by <see cref="Start"/>; ignored with explicit options.</summary>
    public int MeshWorkers { get; set; }

    /// <summary>Where carves send their debris (optional; also set <see cref="DebrisSystem.Terrain"/> so crumbs collide).</summary>
    public DebrisSystem? Debris { get; set; }

    /// <summary>Number of LOD levels, 1 to 24 (default 9: with 8 cm voxels the last ring ends near 10 km). Read by <see cref="Start"/>; ignored with explicit options.</summary>
    public int Levels { get; set; } = 9;

    /// <summary>Horizontal half extent of every level in chunks of that level (even, at least 4, default 8). Read by <see cref="Start"/>; ignored with explicit options.</summary>
    public int Radius { get; set; } = 8;

    /// <summary>Vertical half extent in chunks (even, at least 4, default 4). Read by <see cref="Start"/>; ignored with explicit options.</summary>
    public int VerticalRadius { get; set; } = 4;

    /// <summary>
    /// Experimental frame budget (default <b>0 = off</b>; live). With a value (for example 4) the node releases what it hands to the renderer's upload per frame in
    /// units (a parent's hide with its children's shows, a new chunk, a replacement mesh), nearest first, as many as half of this budget allows at the measured
    /// cost per vertex (at least one), parks refinements that only add detail under an already displayed coarser chunk, and shortens the catch-up collider building to
    /// a fifth. What waits keeps the coarser chunk on screen, so no hole opens. Measured (docs/streaming.md "Frame budget"): about 5 % less node time at 50 m/s
    /// in an optimized build, but worse at 300 m/s (the backlog it creates costs more than it saves), so it is off. See <see cref="AdaptiveDetail"/> for what works at speed.
    /// </summary>
    public double FrameBudgetMs { get; set; }

    /// <summary>Main-thread milliseconds one residency update may use (default 1.5; 0 = unlimited). Read by <see cref="Start"/>; ignored with explicit options.</summary>
    public float UpdateBudgetMs { get; set; } = 1.5f;

    /// <summary>Chunks per region edge of levels 1 and up as a power of two, 0 to 3 (default 1: 2x2x2 chunks like level 0; the earlier default was 2). Smaller regions
    /// make every re-upload of a changed chunk cheaper (less to encode and to write into the occupancy texture) at the price of more draw calls.
    /// Read by <see cref="Start"/>.</summary>
    public int CoarseRegionShift { get; set; } = 1;

    /// <summary>Main-thread milliseconds per frame for region uploads while the initial fill runs (default 4). Live.</summary>
    public double ApplyBudgetMs
    {
        get => _applyBudgetMs;
        set { _applyBudgetMs = value; if (_render != null) _render.PlayBudgetMs = value; }
    }

    /// <summary>Whether coarse levels (<see cref="CoarseLevel"/> and above) cast shadows (default true). Turning it off saves the shadow
    /// pass the far rings, which the shadow distance rarely reaches anyway. Live.</summary>
    public bool CoarseShadows
    {
        get => _coarseShadows;
        set { _coarseShadows = value; ApplyShadows(); }
    }

    /// <summary>First level counted as coarse by <see cref="CoarseShadows"/> (default 1). Live.</summary>
    public int CoarseLevel
    {
        get => _coarseLevel;
        set { _coarseLevel = Math.Max(1, value); ApplyShadows(); }
    }

    /// <summary>Render layers of every chunk (<c>VisualInstance3D.Layers</c>, default 1). Live.</summary>
    public uint Layers
    {
        get => _layers;
        set { _layers = value; _render?.SetLayerMask(value); }
    }

    /// <summary>
    /// A material to draw the terrain's chunks with instead of the stock VoxelKit material, on every LOD level; null (default) = stock,
    /// output unchanged. Live. Same rules as <see cref="VoxelWorld.MaterialOverride"/> (include <c>voxel.gdshaderinc</c> with
    /// <c>VOXEL_SHADER_AO_ARRAY</c> when <see cref="ShaderAo"/> is on, plus <c>VOXEL_COMPACT</c> with <see cref="CompactVertices"/>).
    /// With <see cref="CoarseShaderAo"/> off, levels above 0 are meshed with baked AO: an override built for shader AO (it declares
    /// <c>ao_occupancy</c>) is then applied to level 0 only, and the coarse levels keep the stock material (a warning is printed once
    /// per level); use an override without <c>ao_occupancy</c> to restyle every level.
    /// </summary>
    public Material? MaterialOverride
    {
        get => _materialOverride;
        set { _materialOverride = value; _render?.SetMaterialOverride(value); }
    }

    private Material? _materialOverride;

    // ---- state ----

    /// <summary>The palette given to <see cref="Start"/>; null before.</summary>
    public VoxelPalette? Palette => _palette;

    /// <summary>The generator given to <see cref="Start"/>; null before.</summary>
    public IVoxelGenerator? Generator => _generator;

    /// <summary>Voxel edge in metres, as given to <see cref="Start"/>.</summary>
    public float VoxelSize => _voxelSize;

    /// <summary>The residency manager (statistics, advanced use); null when stopped. Edit through the node's methods, not through it.</summary>
    public ResidencyManager? Residency => _res;

    /// <summary>True while streaming runs (started, in the tree).</summary>
    public bool IsRunning => _active;

    /// <summary>True once the first complete picture is in: everything the first focus asked for is meshed, shown and has its collider.</summary>
    public bool IsInitialDetailLoaded => _loaded;

    /// <summary>Raised once per <see cref="Start"/>, on the frame <see cref="IsInitialDetailLoaded"/> becomes true.</summary>
    public event Action? InitialDetailLoaded;

    /// <summary>Raised after every carve that removed at least one voxel: world-space bounds of the change and the number of voxels
    /// removed (island voxels included).</summary>
    public event Action<Aabb, int>? Carved;

    /// <summary>Level-0 chunks waiting for a collider plus everything the residency manager still has to do (0 = settled).</summary>
    public int PendingChunks => (_colliders?.PendingCount ?? 0) + (_res != null && !_res.Settled ? 1 : 0);

    /// <summary>Level-0 chunks that currently have a physics body.</summary>
    public int ColliderCount => _colliders?.Count ?? 0;

    /// <summary>Chunks shown over all levels, and server instances (regions) used.</summary>
    public (int Chunks, int Regions) RenderCounts => (_render?.Count ?? 0, _render?.RegionCount ?? 0);

    /// <summary>Residency statistics (resident and displayed chunks per level, pending work). Allocates; for overlays and logs.</summary>
    public ResidencyStats? GetStreamStats() => _res?.GetStats();

    /// <summary>Level-0 cave culling counters (instances drawn / alive); (0, 0) when culling is off.</summary>
    public (int Drawn, int Total) CullCounts => _render?.CullCounts() ?? (0, 0);

    // ---- lifecycle ----

    /// <summary>
    /// Starts streaming. Returns at once; watch <see cref="IsInitialDetailLoaded"/> or <see cref="InitialDetailLoaded"/>. Calling it
    /// again stops the previous run (and saves its edits) first. The node must be in the tree to run; before that it waits.
    /// </summary>
    /// <param name="generator">Terrain source; called from worker threads (see <see cref="IVoxelGenerator"/>).</param>
    /// <param name="voxelSize">Level-0 voxel edge in metres.</param>
    /// <param name="options">Optional full <see cref="ResidencyOptions"/> (budgets, executors, clipmap...). Its <c>VoxelSize</c>, <c>Store</c>
    /// (when <see cref="SavePath"/> is set), <c>ShaderAo</c>, <c>PackRender</c>, <c>CollisionSplit</c> and <c>Connectivity</c> (when
    /// <see cref="OcclusionCulling"/>) are replaced by this node's settings; with it, <see cref="Levels"/>, <see cref="Radius"/>,
    /// <see cref="VerticalRadius"/>, <see cref="UpdateBudgetMs"/> and <see cref="MeshWorkers"/> are ignored.</param>
    public void Start(IVoxelGenerator generator, VoxelPalette palette, float voxelSize, ResidencyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentNullException.ThrowIfNull(palette);
        Stop();
        _generator = generator;
        _palette = palette;
        _voxelSize = voxelSize;
        _userOptions = options;
        _configured = true;
        if (IsInsideTree()) Begin();
    }

    /// <summary>Stops streaming, saves edits (when <see cref="SavePath"/> was set) and frees every server object. The node can be started again.</summary>
    public void Stop()
    {
        Teardown();
        _configured = false;
        _generator = null;
        _palette = null;
        _userOptions = null;
    }

    /// <summary>Writes every edited chunk to <see cref="SavePath"/> and flushes it to disk; blocks until the IO thread is done. Does nothing without a path.
    /// Also runs on stop, on leaving the tree and on the window's close request.</summary>
    public void Save() => _res?.Flush();

    public override void _Ready()
    {
        ProcessPriority = 100;
        SetProcess(true);
    }

    public override void _EnterTree()
    {
        if (_configured && !_active) Begin();
    }

    public override void _ExitTree() => Teardown();

    public override void _Notification(int what)
    {
        if (what == NotificationWMCloseRequest) Save();
        else if (what == NotificationVisibilityChanged) _render?.SetVisible(IsVisibleInTree());
    }

    private void Begin()
    {
        var world = GetWorld3D();
        if (!string.IsNullOrEmpty(SavePath))
        {
            string dir = SavePath.StartsWith("user://") || SavePath.StartsWith("res://") ? ProjectSettings.GlobalizePath(SavePath) : SavePath;
            Directory.CreateDirectory(dir);
            _store = new ChunkRegionStore(dir);
        }
        int workers = MeshWorkers > 0 ? MeshWorkers : Math.Max(1, System.Environment.ProcessorCount - 2);
        var o = _userOptions;
        var clip = o?.Clipmap ?? new ClipmapOptions { Levels = Levels, RadiusH = Radius, RadiusV = VerticalRadius };
        var opts = new ResidencyOptions
        {
            Clipmap = clip,
            VoxelSize = _voxelSize,
            MeshWorkers = o?.MeshWorkers ?? workers,
            GenerationWorkers = o?.GenerationWorkers ?? Math.Clamp(System.Environment.ProcessorCount / 4, 2, 6),
            Executor = o?.Executor,
            MaxGeneratorJobs = o?.MaxGeneratorJobs ?? 128,   // refilled once per frame: 16 caps generation at 16 chunks per frame (960/s at 60 fps)
            MaxInstallsPerUpdate = o?.MaxInstallsPerUpdate ?? 256,   // per frame at 60 fps: the manager default (32) is 1900 chunks/s, too few for a 50 m/s flight; the update budget still bounds the time
            MaxUniformPerUpdate = o?.MaxUniformPerUpdate ?? 4096,
            MaxMeshRequestsPerUpdate = o?.MaxMeshRequestsPerUpdate ?? 256,
            MaxRederivePerUpdate = o?.MaxRederivePerUpdate ?? 2,
            LeadSeconds = o?.LeadSeconds ?? 0.5f,
            MaxLeadMetres = o?.MaxLeadMetres ?? 20f,
            AgingPerSecond = o?.AgingPerSecond ?? 16f,
            MissingSolidId = o?.MissingSolidId ?? 1,
            LodSeams = LodSeams,
            ClosedChunks = ClosedChunks,
            PackedStorage = o?.PackedStorage ?? true,
            UpdateBudgetMs = o?.UpdateBudgetMs ?? UpdateBudgetMs,
            MeshNeighbourWaitSeconds = o?.MeshNeighbourWaitSeconds ?? 0.25f,
            ProfilePhases = o?.ProfilePhases ?? DebugProfilePhases,
            FinestLevelSeconds = AdaptiveDetail ? Math.Max(0.1f, AdaptiveDetailSeconds) : 0f,
            FinestLevelRelaxSeconds = o?.FinestLevelRelaxSeconds ?? 0.5f,
            Store = _store ?? o?.Store,
            IoExecutor = o?.IoExecutor,
            PersistCoarseLevels = o?.PersistCoarseLevels ?? true,
            Connectivity = OcclusionCulling || (o?.Connectivity ?? false),
            ShaderAo = ShaderAo,
            ShaderAoMaxLevel = CoarseShaderAo ? int.MaxValue : 0,
            PackRender = true,
            GeometryHash = true,
            CollisionSplit = CollisionSubdivision,
            MaxCollisionLevel = 0,   // only level 0 has colliders: coarse levels skip the collision merge
        };
        _res = new ResidencyManager(_generator!, _palette!, opts);
        int coarseShift = Math.Clamp(CoarseRegionShift, 0, 3);
        _render = new ChunkLodRenderer(world.Scenario, _voxelSize, clip.Levels, ShaderAo, CompactVertices ? _palette : null, lod => lod == 0 ? 1 : coarseShift)
        {
            HotChunks = _hot,
            PlayBudgetMs = _applyBudgetMs,
            ShaderAoMaxLevel = CoarseShaderAo ? int.MaxValue : 0,
        };
        _render.SetVisible(IsVisibleInTree());
        if (_layers != 1) _render.SetLayerMask(_layers);
        if (_materialOverride != null) _render.SetMaterialOverride(_materialOverride);
        ApplyShadows();
        _colliders = new ChunkColliders(world.Space, CollisionLayer, GetInstanceId(), _voxelSize) { PoolCapacity = 256 };
        if (OcclusionCulling)
        {
            _window = new CaveCullerWindow(new Int3(2 * clip.RadiusH + 1, 2 * clip.RadiusV + 1, 2 * clip.RadiusH + 1), _res.Connectivity);
            _render.SetCullTest(_window.IsVisible);
        }
        _lastCullCell = new Int3(int.MinValue, 0, 0);
        _lastCullRevision = -1;
        _origin = default;
        _shifts = 0;
        _updates = 0;
        _haveLastFocus = false;
        _velocity = Vector3.Zero;
        _loaded = false;
        _active = true;
    }

    private void Teardown()
    {
        bool had = _active || _res != null;
        _active = false;
        _loaded = false;
        if (!had) return;
        _res?.Dispose();              // flushes edited chunks
        _res = null;
        _store?.Dispose();
        _store = null;
        _render?.Dispose();
        _render = null;
        _colliders?.Dispose();
        _colliders = null;
        _window = null;
    }

    private void ApplyShadows()
    {
        if (_render == null) return;
        _render.SetCastShadowsFrom(1, true);
        if (!_coarseShadows) _render.SetCastShadowsFrom(_coarseLevel, false);
    }

    public override void _Process(double delta)
    {
        if (!_active || _res == null) return;
        long statT0 = VoxelKitStats.Now();
        long a0 = statT0 != 0 ? GC.GetAllocatedBytesForCurrentThread() : 0, a1 = 0, a2 = 0, a3 = 0;
        var res = _res;
        var render = _render!;
        var colliders = _colliders!;
        var xf = Xf;

        // 0. follow the node if it moved.
        render.SetWorldTransform(xf);
        colliders.SetWorldTransform(xf);

        // 0b. floating origin: shift before anything reads positions this frame.
        if (RebaseThreshold > 0f) MaybeRebase(xf);
        render.SetOrigin(_origin);
        colliders.SetOrigin(_origin);

        // 1. focus position and velocity (metres, node-local, relative to the floating origin) into the residency manager.
        var focusWorld = FocusPosition(out var focusXf);
        var inv = xf.AffineInverse();
        Vector3 focusLocal = inv * focusWorld;
        float dt = (float)Math.Max(delta, 1e-4);
        if (_haveLastFocus)
        {
            Vector3 v = (focusLocal - _lastFocus) / dt;
            _velocity = v.Length() > TeleportSpeed ? Vector3.Zero : _velocity.Lerp(v, 0.3f);
        }
        _lastFocus = focusLocal;
        _haveLastFocus = true;
        // what the last frame's pre-draw upload cost per vertex handed to it, then this frame's budget in vertices
        long pt = ChunkRenderer.PreDrawTicksTotal;
        double preMs = (pt - _lastPreTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _lastPreTicks = pt;
        if (_loaded && _lastApplyVerts >= 3000 && preMs > 0.02)
        {
            double c = preMs / _lastApplyVerts;
            _msPerVertex = _msPerVertex <= 0 ? c : _msPerVertex * 0.9 + c * 0.1;
        }
        _lastApplyVerts = 0;
        res.DisplayBudget = !_loaded || FrameBudgetMs <= 0 ? int.MaxValue
            : (int)Math.Clamp(FrameBudgetMs * 0.5 / (_msPerVertex > 0 ? _msPerVertex : 0.00006), 8000, 4_000_000);
        long t1 = VoxelKitStats.Now();
        res.Update(AbsoluteLocal(focusLocal).ToNumerics(), _velocity.ToNumerics(), dt);
        _updates++;
        long t2 = VoxelKitStats.Now();
        if (statT0 != 0) a1 = GC.GetAllocatedBytesForCurrentThread();

        // 2. display events: renderer and level-0 colliders. Atomic after the initial fill so a swap is one frame.
        var events = res.Events;
        if (events.Count > 0)
        {
            _lastApplyVerts = res.DisplayCost;
            render.ApplyEvents(events, atomic: _loaded);
            QueueColliders(events, colliders);
        }
        long t3 = VoxelKitStats.Now();
        if (statT0 != 0) a2 = GC.GetAllocatedBytesForCurrentThread();

        // 3. colliders, nearest first.
        var camChunk = AbsoluteLocal(focusLocal) / (VoxelVolume.ChunkSize * _voxelSize);
        _doneScratch.Clear();
        if (!_loaded)
        {
            long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(LoadFrameBudgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            colliders.Apply(int.MaxValue, deadline, camChunk, xf, _doneScratch);
        }
        else
        {
            colliders.Apply(Math.Max(1, MaxCollidersPerFrame), camChunk, xf, _doneScratch);
            if (colliders.PendingCount > 8 * Math.Max(1, MaxCollidersPerFrame))
            {
                double catchUpMs = FrameBudgetMs > 0 ? Math.Max(0.4, FrameBudgetMs * 0.2) : 1.5;
                long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(catchUpMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
                colliders.Apply(int.MaxValue, deadline, camChunk, xf, _doneScratch);
            }
        }
        long t4 = VoxelKitStats.Now();
        if (statT0 != 0) a3 = GC.GetAllocatedBytesForCurrentThread();

        // 4. cave culling.
        if (_window != null) UpdateCulling(res, render, focusXf, xf);

        if (statT0 != 0)
        {
            VoxelKitStats.TerrainFrames++;
            VoxelKitStats.TerrainTicks += VoxelKitStats.Since(statT0);
            VoxelKitStats.TerrainResidencyTicks += t2 - t1;
            VoxelKitStats.TerrainEventTicks += t3 - t2;
            VoxelKitStats.TerrainColliderTicks += t4 - t3;
            VoxelKitStats.TerrainAllocRes += a1 - a0; VoxelKitStats.TerrainAllocEv += a2 - a1; VoxelKitStats.TerrainAllocCol += a3 - a2;
        }

        if (!_loaded && _updates >= 3 && res.Settled && colliders.PendingCount == 0 && render.IsIdle)
        {
            _loaded = true;
            InitialDetailLoaded?.Invoke();
        }
    }

    /// <summary>Level-0 events to the collision queue: hides first (as the renderer does), then shows.</summary>
    private void QueueColliders(IReadOnlyList<DisplayEvent> events, ChunkColliders colliders)
    {
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (e.Lod == 0 && !e.Show) colliders.Queue(e.Chunk, _noFaces, 0);
        }
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (e.Lod != 0 || !e.Show || e.Mesh == null) continue;
            var data = e.Mesh;
            int faceCount = data.CollisionVertexCount;
            var faces = ChunkColliders.Rent(faceCount);
            if (faceCount > 0) Conversions.CopyCollisionFaces(data, faces);
            int[]? cellEnds = data.CollisionSplit > 1 && faceCount > 0 ? data.CollisionCellEnds.AsSpan().ToArray() : null;
            colliders.Queue(e.Chunk, faces, faceCount, cellEnds);
        }
    }

    private Vector3 FocusPosition(out Transform3D interpolated)
    {
        Node3D? n = Focus;
        if (n == null || !n.IsInsideTree()) n = GetViewport()?.GetCamera3D();
        if (n == null) { interpolated = Xf; return Xf.Origin; }
        interpolated = n.GetGlobalTransformInterpolated();
        return n.GlobalPosition;
    }

    private void UpdateCulling(ResidencyManager res, ChunkLodRenderer render, Transform3D focusXf, Transform3D xf)
    {
        if (GetViewport()?.GetCamera3D() == null && Focus == null) return;   // nothing to cull from
        // The interpolated transform is what is drawn when physics interpolation is on.
        var p = (xf.AffineInverse() * focusXf.Origin) / (VoxelVolume.ChunkSize * _voxelSize);
        var cell = new Int3((int)MathF.Floor(p.X) + _origin.X / VoxelVolume.ChunkSize, (int)MathF.Floor(p.Y) + _origin.Y / VoxelVolume.ChunkSize,
            (int)MathF.Floor(p.Z) + _origin.Z / VoxelVolume.ChunkSize);
        double now = Time.GetTicksMsec() / 1000.0;
        bool moved = cell != _lastCullCell;
        bool changed = res.ConnectivityRevision != _lastCullRevision && now - _lastCullTime >= CullRerunSeconds;
        if (!moved && !changed) return;
        long t0 = VoxelKitStats.Now();
        _window!.Run(cell);
        _lastCullCell = cell;
        _lastCullRevision = res.ConnectivityRevision;
        _lastCullTime = now;
        render.ApplyCulling();
        if (t0 != 0)
        {
            VoxelKitStats.CullRuns++;
            VoxelKitStats.CullTicks += VoxelKitStats.Since(t0);
        }
    }

    /// <summary>Node-local metres relative to the floating origin -> node-local metres on the absolute grid (what the residency manager and the
    /// Core use). Summed in double, rounded once; the identity when the origin is zero.</summary>
    private Vector3 AbsoluteLocal(Vector3 rel)
    {
        if (_origin == default) return rel;
        double vs = _voxelSize;
        return new Vector3((float)(rel.X + _origin.X * vs), (float)(rel.Y + _origin.Y * vs), (float)(rel.Z + _origin.Z * vs));
    }

    /// <summary>Absolute voxel coordinate (as the Core uses) -> node-local metres relative to the floating origin, exact in the integer part.</summary>
    private Vector3 RelativeLocalCorner(Int3 voxel) => new(
        (float)(((long)voxel.X - _origin.X) * (double)_voxelSize), (float)(((long)voxel.Y - _origin.Y) * (double)_voxelSize), (float)(((long)voxel.Z - _origin.Z) * (double)_voxelSize));

    /// <summary>Absolute local frame -> world, for APIs that take absolute voxel positions plus a transform (debris): the node transform moved by -origin.</summary>
    private Transform3D AbsoluteGridToWorld(Transform3D xf)
    {
        if (_origin == default) return xf;
        double vs = _voxelSize;
        double dx = _origin.X * vs, dy = _origin.Y * vs, dz = _origin.Z * vs;
        var b = xf.Basis;
        var o = new Vector3(
            (float)(xf.Origin.X - (b.Column0.X * dx + b.Column1.X * dy + b.Column2.X * dz)),
            (float)(xf.Origin.Y - (b.Column0.Y * dx + b.Column1.Y * dy + b.Column2.Y * dz)),
            (float)(xf.Origin.Z - (b.Column0.Z * dx + b.Column1.Z * dy + b.Column2.Z * dz)));
        return new Transform3D(b, o);
    }

    private void MaybeRebase(Transform3D xf)
    {
        var focusWorld = FocusPosition(out _);
        Vector3 rel = xf.AffineInverse() * focusWorld;
        if (rel.Length() <= RebaseThreshold) return;
        float grainM = RebaseGrain * _voxelSize;
        var shift = new Int3((int)MathF.Round(rel.X / grainM) * RebaseGrain, (int)MathF.Round(rel.Y / grainM) * RebaseGrain,
            (int)MathF.Round(rel.Z / grainM) * RebaseGrain);
        if (shift == default) return;
        _origin += shift;
        var shiftLocal = new Vector3(shift.X, shift.Y, shift.Z) * _voxelSize;
        _lastFocus -= shiftLocal;   // keeps the velocity estimate continuous (the focus does not move, the frame does)
        _render!.SetOrigin(_origin);
        _colliders!.SetOrigin(_origin);
        _shifts++;
        var delta = xf.Basis * shiftLocal;
        Debris?.ShiftWorld(-delta);
        OriginShifted?.Invoke(delta);
    }

    /// <summary>Number of origin shifts since <see cref="Start"/> (statistics and tests).</summary>
    public int ShiftCount => _shifts;
    private int _shifts;

    /// <summary>The node's world transform; usable before the node is in the tree.</summary>
    private Transform3D Xf => IsInsideTree() ? GlobalTransform : Transform;

    // ---- coordinates ----

    /// <summary>The voxel that contains a world point (any point; it need not be resident).</summary>
    public Int3 WorldToVoxel(Vector3 world)
    {
        var p = (Xf.AffineInverse() * world) / _voxelSize;
        return new Int3((int)MathF.Floor(p.X) + _origin.X, (int)MathF.Floor(p.Y) + _origin.Y, (int)MathF.Floor(p.Z) + _origin.Z);
    }

    /// <summary>World position of a voxel's centre.</summary>
    public Vector3 VoxelToWorld(Int3 voxel) =>
        _origin == default ? Xf * ((new Vector3(voxel.X, voxel.Y, voxel.Z) + new Vector3(0.5f, 0.5f, 0.5f)) * _voxelSize)
            : Xf * (RelativeLocalCorner(voxel) + new Vector3(0.5f, 0.5f, 0.5f) * _voxelSize);

    /// <summary>World position of a voxel's low corner (a detached island's grid corner is at this point for its <see cref="VoxelIsland.Origin"/>).</summary>
    public Vector3 VoxelCornerToWorld(Int3 voxel) =>
        _origin == default ? Xf * (new Vector3(voxel.X, voxel.Y, voxel.Z) * _voxelSize) : Xf * RelativeLocalCorner(voxel);

    // ---- queries (resident level-0 chunks only) ----

    /// <summary>True when the world point lies inside a solid voxel of a resident level-0 chunk. False elsewhere and before <see cref="Start"/>.</summary>
    public bool IsSolidAt(Vector3 world)
    {
        if (_res == null) return false;
        var v = WorldToVoxel(world);
        return _res.Volume(0).Get(v.X, v.Y, v.Z) != 0;
    }

    internal Transform3D WorldToGridTransform() => Xf.AffineInverse();

    internal bool IsSolidAt(Vector3 world, in Transform3D worldToGrid)
    {
        if (_res == null) return false;
        var p = (worldToGrid * world) / _voxelSize;
        return _res.Volume(0).Get((int)MathF.Floor(p.X) + _origin.X, (int)MathF.Floor(p.Y) + _origin.Y, (int)MathF.Floor(p.Z) + _origin.Z) != 0;
    }

    /// <summary>Material id at a world point; 0 when empty, not in a resident level-0 chunk, or before <see cref="Start"/>.</summary>
    public byte MaterialAt(Vector3 world)
    {
        if (_res == null) return 0;
        var v = WorldToVoxel(world);
        return _res.Volume(0).Get(v.X, v.Y, v.Z);
    }

    /// <summary>Maps a physics hit on the terrain to the voxel that was struck (as <see cref="VoxelWorld.TryGetHitVoxel"/>). False when that voxel is empty or not resident.</summary>
    public bool TryGetHitVoxel(Vector3 hitPoint, Vector3 hitNormal, out Int3 voxel, out byte material)
    {
        voxel = default;
        material = 0;
        if (_res == null) return false;
        voxel = WorldToVoxel(hitPoint - hitNormal * (0.5f * _voxelSize));
        material = _res.Volume(0).Get(voxel.X, voxel.Y, voxel.Z);
        return material != 0;
    }

    /// <summary>
    /// As <see cref="VoxelWorld.RaycastVoxels"/> over the resident level-0 chunks: the first solid voxel entered between <paramref name="from"/> and
    /// <paramref name="to"/>, exact and up to date with edits. The ray is clipped to the box of resident level-0 chunks first, so terrain
    /// that is only drawn (coarser levels) or not loaded yet is never hit; use a physics ray or a longer-range game query for that.
    /// </summary>
    public bool RaycastVoxels(Vector3 from, Vector3 to, out VoxelRayHit hit)
    {
        hit = default;
        if (_res == null) return false;
        var vol = _res.Volume(0);
        if (!vol.ResidentBounds(out Int3 cmin, out Int3 cmax)) return false;
        var xf = Xf;
        var inv = xf.AffineInverse();
        var a = (inv * from) / _voxelSize;
        var d = (inv * to) / _voxelSize - a;
        var worldDir = to - from;
        float worldLen = worldDir.Length();

        // clip the segment to the resident box (voxel space, parameter 0..1)
        float t0 = 0f, t1 = 1f;
        for (int ax = 0; ax < 3; ax++)
        {
            int og = ax == 0 ? _origin.X : ax == 1 ? _origin.Y : _origin.Z;
            float lo = (ax == 0 ? cmin.X : ax == 1 ? cmin.Y : cmin.Z) * VoxelVolume.ChunkSize - og;
            float hi = ((ax == 0 ? cmax.X : ax == 1 ? cmax.Y : cmax.Z) + 1) * VoxelVolume.ChunkSize - og;
            float o = ax == 0 ? a.X : ax == 1 ? a.Y : a.Z, dd = ax == 0 ? d.X : ax == 1 ? d.Y : d.Z;
            if (MathF.Abs(dd) < 1e-9f) { if (o < lo || o >= hi) return false; continue; }
            float ta = (lo - o) / dd, tb = (hi - o) / dd;
            if (ta > tb) (ta, tb) = (tb, ta);
            t0 = MathF.Max(t0, ta);
            t1 = MathF.Min(t1, tb);
            if (t0 > t1) return false;
        }

        var p0 = a + d * (t0 > 0f ? t0 + 1e-5f : 0f);
        int x = (int)MathF.Floor(p0.X), y = (int)MathF.Floor(p0.Y), z = (int)MathF.Floor(p0.Z);
        int ox = _origin.X, oy = _origin.Y, oz = _origin.Z;   // x, y, z below are relative to the floating origin
        byte m = vol.Get(x + ox, y + oy, z + oz);
        if (m != 0)
        {
            hit = new VoxelRayHit
            {
                Point = from + worldDir * t0,
                Normal = worldLen > 1e-9f ? -worldDir / worldLen : Vector3.Up,
                Voxel = new Int3(x + ox, y + oy, z + oz),
                Material = m,
                Distance = t0 * worldLen,
            };
            return true;
        }

        InitAxis(p0.X, d.X, x, out int sx, out float tx, out float dtx);
        InitAxis(p0.Y, d.Y, y, out int sy, out float ty, out float dty);
        InitAxis(p0.Z, d.Z, z, out int sz, out float tz, out float dtz);
        float tBase = t0 > 0f ? t0 + 1e-5f : 0f;
        tx += tBase; ty += tBase; tz += tBase;

        while (true)
        {
            int axis;
            float t;
            if (tx <= ty && tx <= tz) { axis = 0; t = tx; }
            else if (ty <= tz) { axis = 1; t = ty; }
            else { axis = 2; t = tz; }
            if (t > t1) return false;

            Vector3 n;
            if (axis == 0) { x += sx; tx += dtx; n = new Vector3(-sx, 0, 0); }
            else if (axis == 1) { y += sy; ty += dty; n = new Vector3(0, -sy, 0); }
            else { z += sz; tz += dtz; n = new Vector3(0, 0, -sz); }

            m = vol.Get(x + ox, y + oy, z + oz);
            if (m != 0)
            {
                hit = new VoxelRayHit
                {
                    Point = from + worldDir * t,
                    Normal = (xf.Basis * n).Normalized(),
                    Voxel = new Int3(x + ox, y + oy, z + oz),
                    Material = m,
                    Distance = t * worldLen,
                };
                return true;
            }
        }
    }

    private static void InitAxis(float a, float d, int cell, out int step, out float tMax, out float tDelta)
    {
        if (d > 0f) { step = 1; tDelta = 1f / d; tMax = (cell + 1 - a) * tDelta; }
        else if (d < 0f) { step = -1; tDelta = -1f / d; tMax = (a - cell) * tDelta; }
        else { step = 0; tDelta = float.PositiveInfinity; tMax = float.PositiveInfinity; }
    }

    // ---- edits ----

    /// <summary>
    /// Removes the carvable voxels within <paramref name="radiusMeters"/> of a world point (see <see cref="VoxelPalette.CanCarve"/>) from the
    /// resident level-0 chunks, then detaches pieces left without support. The edit is saved with <see cref="SavePath"/> and shows in the
    /// coarse levels after they are re-derived. Voxels in chunks that are not resident are not touched; a carve entirely outside them returns an
    /// empty result. Debris and <see cref="Carved"/> as <see cref="VoxelWorld.Carve(Vector3, float, byte, bool)"/>. Before <see cref="Start"/> returns an empty result.
    /// </summary>
    public EditResult Carve(Vector3 world, float radiusMeters, byte power, bool spawnDebris = true)
        => CarveSphereInternal(world, radiusMeters, power, spawnDebris, Vector3.Zero);

    /// <summary>As <see cref="Carve(Vector3, float, byte, bool)"/> with debris, crumbs getting <paramref name="debrisVelocity"/> (m/s, world space).</summary>
    public EditResult Carve(Vector3 world, float radiusMeters, byte power, Vector3 debrisVelocity)
        => CarveSphereInternal(world, radiusMeters, power, true, debrisVelocity);

    /// <summary>As <see cref="Carve(Vector3, float, byte, bool)"/> for a capsule from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public EditResult CarveLine(Vector3 from, Vector3 to, float radiusMeters, byte power, bool spawnDebris = true)
    {
        if (_res == null) return new EditResult();
        var inv = Xf.AffineInverse();
        var a = (inv * from) / _voxelSize;
        var b = (inv * to) / _voxelSize;
        var off = new Vector3(_origin.X, _origin.Y, _origin.Z);
        var res = _res.CarveCapsule((a + off).ToNumerics(), (b + off).ToNumerics(), radiusMeters / _voxelSize, power);
        return FinishCarve(res, spawnDebris, Vector3.Zero);
    }

    private EditResult CarveSphereInternal(Vector3 world, float radiusMeters, byte power, bool spawnDebris, Vector3 velocity)
    {
        if (_res == null) return new EditResult();
        var c = (Xf.AffineInverse() * world) / _voxelSize;
        c += new Vector3(_origin.X, _origin.Y, _origin.Z);
        var res = _res.CarveSphere(c.ToNumerics(), radiusMeters / _voxelSize, power);
        return FinishCarve(res, spawnDebris, velocity);
    }

    /// <summary>The voxels were edited (and marked edited) by the manager: find islands, hand samples and islands to the debris system, raise <see cref="Carved"/>.</summary>
    private EditResult FinishCarve(EditResult res, bool spawnDebris, Vector3 velocity)
    {
        if (!res.Any) return res;
        var pal = _palette!;
        var xf = Xf;

        var islands = _res!.DetachFloating(res.Min, res.Max, IslandMaxVoxels);

        var dbg = spawnDebris ? Debris : null;
        dbg?.SpawnCrumbs(res, AbsoluteGridToWorld(xf), _voxelSize, pal, velocity);

        Int3 lo = res.Min, hi = res.Max;
        int removed = res.Removed;
        for (int i = 0; i < islands.Count; i++)
        {
            var isl = islands[i];
            removed += isl.Grid.SolidCount;
            lo = Int3.Min(lo, isl.Origin);
            hi = Int3.Max(hi, isl.Origin + isl.Grid.Size - Int3.One);
            dbg?.SpawnBody(isl.Grid, pal, _voxelSize, new Transform3D(xf.Basis, VoxelCornerToWorld(isl.Origin)),
                velocity * DebrisDetachedShare);
        }

        var local = new Aabb(RelativeLocalCorner(lo),
            new Vector3(hi.X + 1 - lo.X, hi.Y + 1 - lo.Y, hi.Z + 1 - lo.Z) * _voxelSize);
        Carved?.Invoke(xf * local, removed);
        return res;
    }

    // ---- navigation support ----

    /// <summary>The current level-0 collision triangles of every chunk that intersects <paramref name="worldBounds"/>, in world space, three vertices
    /// per triangle (see <see cref="VoxelWorld.GetCollisionFaces"/>). Allocates; for baking only.</summary>
    public Vector3[] GetCollisionFaces(Aabb worldBounds)
    {
        if (_colliders == null) return Array.Empty<Vector3>();
        var list = new List<Vector3>();
        _colliders.CollectFaces(worldBounds, Xf, list);   // the colliders know the origin
        return list.ToArray();
    }
}
