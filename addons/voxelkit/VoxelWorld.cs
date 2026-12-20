using Godot;

namespace VoxelKit.Engine;

/// <summary>Result of <see cref="VoxelWorld.RaycastVoxels"/>.</summary>
public struct VoxelRayHit
{
    /// <summary>World position where the ray enters the first solid voxel.</summary>
    public Vector3 Point;
    /// <summary>Axis-aligned unit normal of the voxel face that was entered, in world space.</summary>
    public Vector3 Normal;
    /// <summary>The solid voxel.</summary>
    public Int3 Voxel;
    /// <summary>Its material id.</summary>
    public byte Material;
    /// <summary>Metres from the ray start to <see cref="Point"/>.</summary>
    public float Distance;
}

/// <summary>
/// The destructible voxel world in the scene: shows a <see cref="VoxelVolume"/>, gives it collision, and applies edits.
///
/// Scene contract:
/// - Placement: simplest at the origin with identity rotation and scale 1, so voxel (x, y, z) has its low corner at
///   world (x, y, z) * <see cref="VoxelSize"/>. The conversion methods below honour the node's transform in any case.
/// - Rendering and collision use servers directly: one RenderingServer instance and one PhysicsServer3D static body
///   with a concave shape per non-empty chunk, and no child nodes. Chunk bodies are on <see cref="CollisionLayer"/>
///   and have this node attached as their object (PhysicsServer3D.BodyAttachObjectInstanceId), so a physics ray that
///   hits the world reports this VoxelWorld as its <c>collider</c>.
/// - Per frame (in _Process): moves dirty chunks into the mesh scheduler, nearest to the active camera first; applies
///   finished meshes until <see cref="ApplyBudgetMs"/> is used; rebuilds at most <see cref="MaxCollidersPerFrame"/>
///   chunk colliders.
///
/// Edit timing: an edit changes the voxel data immediately, so <see cref="IsSolidAt"/>, <see cref="MaterialAt"/> and
/// <see cref="RaycastVoxels"/> see it at once. The picture and the physics collider follow when the chunk has been
/// remeshed, normally within 2 frames; until then physics rays still hit the old surface.
///
/// Threading: every member is main-thread only.
/// </summary>
public partial class VoxelWorld : Node3D
{
    // Budgets: steady state from ApplyBudgetMs, a larger one until the initial pass is done.
    private const double LoadApplyBudgetMs = 12.0;
    // Initial pass only: meshes and colliders share one time budget per frame, measured from the start of step 2.
    private const double LoadFrameBudgetMs = 14.0;
    private const float DebrisDetachedShare = 0.25f;

    private VoxelVolume? _volume;
    private VoxelPalette? _palette;
    private float _voxelSize = Constants.WorldVoxelSize;

    private MeshScheduler? _scheduler;
    private Int3 _lastCamCell = new(int.MinValue, 0, 0);
    private ChunkRenderer? _renderer;
    private CaveCuller? _culler;
    private Int3 _lastCullCell = new(int.MinValue, 0, 0);
    private ChunkColliders? _colliders;
    private bool _active;
    private bool _loaded;
    private readonly HashSet<Int3> _initial = new();
    private int _initialTotal;
    private readonly List<Int3> _doneScratch = new();

    /// <summary>
    /// Ambient occlusion of the world's chunks. False: baked into the vertex colours, and faces merge only where their
    /// AO matches. True (shader AO, the default): computed per fragment from a small occupancy texture per render
    /// region, so faces merge by material alone (about 15 to 45 percent fewer quads on typical built scenes) and AO is
    /// interpolated bilinearly. Only the world uses this; bodies, debris and models always bake AO.
    /// Read when a pass starts (<see cref="Load"/>, or entering the tree), so a change shows from the next load on.
    /// </summary>
    public bool ShaderAo { get; set; } = true;

    /// <summary>
    /// Render layers of the world's chunks (<c>VisualInstance3D.Layers</c>, one bit per layer, default 1): cameras and
    /// lights with a cull mask see the world only on these layers. Live. The chunks are drawn through the RenderingServer,
    /// not as child nodes, so this is the world's own setting; the node's <c>Visible</c> is honoured the same way.
    /// </summary>
    public uint Layers
    {
        get => _layers;
        set { _layers = value; _renderer?.SetLayerMask(value); }
    }

    private uint _layers = 1;

    /// <summary>
    /// A material to draw the world's chunks with instead of the stock VoxelKit material; null (default) = stock, output unchanged.
    /// Live: assigning it, or setting it back to null, applies to the chunks that exist now and to later ones. Set it before
    /// <see cref="Load"/> to avoid a frame with the stock look. Collision is unaffected.
    /// <para>The meshes keep the stock vertex format, so a <see cref="ShaderMaterial"/> override should include
    /// <c>res://addons/voxelkit/shaders/voxel.gdshaderinc</c> with the defines of the world's mode (see docs/rendering.md,
    /// "Material override"): <c>VOXEL_SHADER_AO_ARRAY</c> when <see cref="ShaderAo"/> is on (the default), none when it is off,
    /// plus <c>VOXEL_COMPACT</c> with <see cref="CompactVertices"/>. VoxelKit never changes your material: it draws with a copy per
    /// occupancy-texture page that shares your shader, mirrors your parameter changes into the copies every frame, and fills in the
    /// uniforms it owns (<c>ao_occupancy</c>, <c>voxel_palette</c>, <c>voxel_size</c>, <c>voxel_axis_normal</c>) and the instance uniform
    /// <c>region_layer</c>. <c>variation</c> and <c>ao_albedo</c> are yours to set (the stock material's values are not copied). Other
    /// materials (<c>StandardMaterial3D</c> with vertex colours as albedo, ...) work with baked AO (<c>ShaderAo = false</c>) and without
    /// <see cref="CompactVertices"/>. A combination that cannot render correctly is not applied and a warning says why.</para>
    /// </summary>
    public Material? MaterialOverride
    {
        get => _materialOverride;
        set { _materialOverride = value; _renderer?.SetMaterialOverride(value); }
    }

    private Material? _materialOverride;

    // ---- per-chunk visibility ----

    private readonly HashSet<Int3> _hiddenChunks = new();

    /// <summary>
    /// Hides or shows one chunk (chunk coordinates: chunk c covers voxels c * 32 to c * 32 + 31). A hidden chunk is not drawn in any pass
    /// and casts no shadow: its geometry is left out of its render region's surface (that region is re-encoded once, in the next
    /// pre-draw, whatever the frame budget, so the change shows in the same frame). Collision, <see cref="IsSolidAt"/>, raycasts and edits
    /// are unaffected, and the chunk's occupancy still feeds its neighbours' ambient occlusion, so hiding does not change how the rest looks.
    /// <para>The state belongs to the world, like <see cref="Layers"/>: it survives edits (carves, re-meshing, hot chunks) and
    /// <see cref="Load"/> (so you can hide chunks before the first load), until <see cref="ShowAllChunks"/>. Chunks without geometry
    /// (empty, or outside the volume) can be hidden too; it takes effect if they ever get some. A chunk is drawn when the node is visible
    /// (<see cref="Node3D.Visible"/>, parents included), its layer matches (<see cref="Layers"/>), it is not hidden here, and, with
    /// <see cref="OcclusionCulling"/>, a culled chunk is drawn shadows-only, never a hidden one.</para>
    /// </summary>
    public void SetChunkVisible(Int3 chunk, bool visible)
    {
        if (visible) _hiddenChunks.Remove(chunk); else _hiddenChunks.Add(chunk);
        _renderer?.SetChunkHidden(chunk, !visible);
    }

    /// <summary>Whether a chunk is not hidden by <see cref="SetChunkVisible"/> / <see cref="SetVisibleBox"/> (says nothing about node visibility, layers or culling).</summary>
    public bool IsChunkVisible(Int3 chunk) => !_hiddenChunks.Contains(chunk);

    /// <summary>
    /// Hides or shows every chunk that overlaps the voxel box <paramref name="minVoxel"/> to <paramref name="maxVoxel"/> (inclusive,
    /// volume voxel coordinates). The granularity is the chunk: a box covering part of a chunk affects all of it. All regions touched are
    /// re-encoded together in the next pre-draw. With a volume loaded the box is clipped to it. See <see cref="SetChunkVisible"/>.
    /// </summary>
    public void SetVisibleBox(Int3 minVoxel, Int3 maxVoxel, bool visible)
    {
        int cs = VoxelVolume.ChunkSize;
        var lo = new Int3(FloorDiv(Math.Min(minVoxel.X, maxVoxel.X), cs), FloorDiv(Math.Min(minVoxel.Y, maxVoxel.Y), cs), FloorDiv(Math.Min(minVoxel.Z, maxVoxel.Z), cs));
        var hi = new Int3(FloorDiv(Math.Max(minVoxel.X, maxVoxel.X), cs), FloorDiv(Math.Max(minVoxel.Y, maxVoxel.Y), cs), FloorDiv(Math.Max(minVoxel.Z, maxVoxel.Z), cs));
        if (_volume != null)
        {
            var sz = _volume.SizeInChunks;
            lo = new Int3(Math.Max(lo.X, 0), Math.Max(lo.Y, 0), Math.Max(lo.Z, 0));
            hi = new Int3(Math.Min(hi.X, sz.X - 1), Math.Min(hi.Y, sz.Y - 1), Math.Min(hi.Z, sz.Z - 1));
        }
        if (hi.X < lo.X || hi.Y < lo.Y || hi.Z < lo.Z) return;
        if ((long)(hi.X - lo.X + 1) * (hi.Y - lo.Y + 1) * (hi.Z - lo.Z + 1) > 1 << 22)
            throw new ArgumentOutOfRangeException(nameof(maxVoxel), "box covers too many chunks");
        _renderer?.BeginBatch();
        for (int z = lo.Z; z <= hi.Z; z++)
            for (int y = lo.Y; y <= hi.Y; y++)
                for (int x = lo.X; x <= hi.X; x++)
                    SetChunkVisible(new Int3(x, y, z), visible);
        _renderer?.EndBatch();
    }

    /// <summary>Shows every chunk hidden through <see cref="SetChunkVisible"/> / <see cref="SetVisibleBox"/>.</summary>
    public void ShowAllChunks()
    {
        if (_hiddenChunks.Count == 0) return;
        var all = _hiddenChunks.ToArray();
        _hiddenChunks.Clear();
        _renderer?.BeginBatch();
        foreach (var c in all) _renderer?.SetChunkHidden(c, false);
        _renderer?.EndBatch();
    }

    /// <summary>Number of chunks currently hidden by the user.</summary>
    public int HiddenChunkCount => _hiddenChunks.Count;

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>Chunks per render region edge as a power of two, 0 to 3. Default 1: regions of 2×2×2 chunks, one draw
    /// call each. 0 draws every chunk on its own; larger regions mean fewer draw calls but bigger re-uploads after an
    /// edit. Read when a pass starts, like <see cref="ShaderAo"/>.</summary>
    public int RenderRegionShift { get; set; } = 1;

    /// <summary>
    /// Hot chunks (default true). A chunk of an already uploaded render region that is edited gets its own mesh and
    /// draw call, so repeated edits re-encode only that chunk instead of the whole region; it merges back into its region
    /// after 2 s without edits. Costs extra draw calls (every pass, shadows included) while edits are fresh: up to one per
    /// recently edited chunk, on top of the region's. False: every edit re-uploads the whole region (fewer draw calls,
    /// costlier edits). Read when a pass starts, like <see cref="ShaderAo"/>.
    /// </summary>
    public bool HotChunks { get; set; } = true;

    /// <summary>
    /// Opt-in compact render vertices (default false). The world's meshes upload 16 bytes per vertex instead of 36: the
    /// position and one packed value (palette id, baked AO, face axis); the normal is rebuilt from the axis in the shader
    /// and albedo, emission, roughness and metallic are read from a palette texture. The picture is identical. Uses the
    /// shaders <c>voxel_compact.gdshader</c> and <c>voxel_compact_shader_ao_array.gdshader</c> in place of the standard
    /// ones, so a game that swaps in its own material or shader for the world's chunks must leave this off, or build its
    /// shader on <c>voxel.gdshaderinc</c> with <c>#define VOXEL_COMPACT</c>. Collision is not affected. Read when a pass
    /// starts, like <see cref="ShaderAo"/>.
    /// </summary>
    public bool CompactVertices { get; set; }

    /// <summary>
    /// Opt-in cave / visibility culling (default false). The world finds, from the camera's chunk, which chunks a view ray can
    /// reach through the empty space between chunks (face-to-face connectivity per chunk, a breadth-first search; see
    /// docs/rendering.md) and stops drawing the rest in the camera's pass: a cave system behind a hillside, the rooms of a
    /// building the camera is not in. The picture is identical; only hidden chunks are skipped. Chunks that are culled still
    /// cast shadows (their instances switch to shadows-only), so a light shining into a cave from outside keeps its shadows.
    /// Costs one flood fill per meshed chunk on the mesh workers and one search of the chunk grid (well under a millisecond) when
    /// the camera enters another chunk or a chunk's openness changes. Assumes one camera: the instances are shared by every
    /// viewport of the world, so a second camera (split screen, a mirror, a minimap viewport) would see the culling meant for the
    /// first; leave this off in such a game. Read when a pass starts, like <see cref="ShaderAo"/>.
    /// </summary>
    public bool OcclusionCulling { get; set; }

    /// <summary>Main-thread milliseconds per frame for applying finished meshes (and re-uploading render regions)
    /// once the initial pass is done. At least one mesh is applied per frame whatever the budget. Default 4.</summary>
    public double ApplyBudgetMs { get; set; } = 4.0;

    /// <summary>Chunk colliders rebuilt per frame at most, once the initial pass is done (nearest to the camera
    /// first). Default 2.</summary>
    public int MaxCollidersPerFrame { get; set; } = 2;

    /// <summary>Opt-in finer collision shapes: sub-cells per chunk edge, 1 (default: one concave shape per chunk, exactly as
    /// before), 2 or 4. With 2 a chunk body holds up to eight concave shapes of 16-voxel cells, and an edit rebuilds only the
    /// cells whose triangles changed, which is cheaper per carve. Collision quads are then merged within a cell, so the
    /// triangle list (not the surface) differs from 1. Other values act as 1. Read when a pass starts, like <see cref="ShaderAo"/>.</summary>
    public int CollisionSubdivision { get; set; } = 1;

    /// <summary>Flood-fill cap when looking for pieces cut loose by a carve: a connected piece bigger than this many
    /// voxels is treated as supported and stays in place. Default 20000.</summary>
    public int IslandMaxVoxels { get; set; } = 20000;

    /// <summary>Mesh worker threads. 0 (default) means processor count minus 2, at least 1. Read when a pass starts.</summary>
    public int MeshWorkers { get; set; }

    /// <summary>Physics layer bits of the chunk bodies. Default 1 (layer 1). Set before <see cref="Load"/>.</summary>
    public uint CollisionLayer { get; set; } = 1;

    /// <summary>Where carves send their debris. Optional: without it, carving spawns nothing. Set by whoever creates
    /// both nodes.</summary>
    public DebrisSystem? Debris { get; set; }

    /// <summary>The volume being shown; null before <see cref="Load"/>. Read it freely; write to it only through the
    /// carve methods (raw writes are allowed too and are picked up through the dirty set, but they skip debris,
    /// islands and <see cref="Carved"/>).</summary>
    public VoxelVolume? Volume => _volume;

    /// <summary>The palette given to <see cref="Load"/>; null before.</summary>
    public VoxelPalette? Palette => _palette;

    /// <summary>Voxel edge in metres, as given to <see cref="Load"/>.</summary>
    public float VoxelSize => _voxelSize;

    /// <summary>
    /// Takes over a volume and starts meshing all of it (every chunk from <see cref="VoxelVolume.NonEmptyChunks"/>;
    /// the volume's dirty set is cleared first). Returns at once; watch <see cref="IsLoaded"/>. The world keeps the
    /// volume and palette: do not write to them from another thread afterwards. Calling Load again replaces the
    /// previous volume and frees its chunks.
    /// </summary>
    public void Load(VoxelVolume volume, VoxelPalette palette, float voxelSize)
    {
        Teardown();
        _volume = volume;
        _palette = palette;
        _voxelSize = voxelSize;
        _loaded = false;
        if (IsInsideTree()) StartPass();
    }

    /// <summary>True once every chunk of the initial pass is meshed and has its collider, so things can stand on the
    /// world. (Not called "Ready": Node already has that event.)</summary>
    public bool IsLoaded => _loaded;

    /// <summary>Progress of the initial pass, 0 to 1, for a loading bar.</summary>
    public float LoadProgress
    {
        get
        {
            if (_loaded) return 1f;
            if (_volume == null || !_active) return 0f;
            if (_initialTotal == 0) return 1f;
            return 1f - (float)_initial.Count / _initialTotal;
        }
    }

    /// <summary>Raised once per <see cref="Load"/>, on the frame <see cref="IsLoaded"/> becomes true.</summary>
    public event Action? Loaded;

    /// <summary>
    /// Raised after every carve that removed at least one voxel, with the world-space bounds of the change and the
    /// number of voxels removed (island voxels included). Useful for rebaking navigation or updating anything that depends on the shape.
    /// </summary>
    public event Action<Aabb, int>? Carved;

    // ---- node lifecycle ----

    public override void _Ready()
    {
        ProcessPriority = 100;
        SetProcess(true);
    }

    public override void _EnterTree()
    {
        if (_volume != null && !_active) StartPass();
    }

    public override void _ExitTree() => Teardown();

    public override void _Notification(int what)
    {
        // Chunks are RenderingServer instances, not child nodes: hiding the node (or a parent) must reach them explicitly.
        if (what == NotificationVisibilityChanged) _renderer?.SetVisible(IsVisibleInTree());
    }

    private void StartPass()
    {
        var vol = _volume!;
        var world = GetWorld3D();
        vol.ClearDirty();
        bool shaderAo = ShaderAo;
        _renderer = new ChunkRenderer(world.Scenario, _voxelSize, shaderAo, RenderRegionShift, CompactVertices ? _palette : null) { HotChunks = HotChunks };
        _renderer.SetLayerMask(_layers);
        _renderer.SetVisible(IsVisibleInTree());
        foreach (var c in _hiddenChunks) _renderer.SetChunkHidden(c, true);
        if (_materialOverride != null) _renderer.SetMaterialOverride(_materialOverride);
        _culler = OcclusionCulling ? new CaveCuller(vol.SizeInChunks) : null;
        _lastCullCell = new Int3(int.MinValue, 0, 0);
        _renderer.Culler = _culler;
        _colliders = new ChunkColliders(world.Space, CollisionLayer, GetInstanceId(), _voxelSize);
        _scheduler = new MeshScheduler(vol, _palette!, _voxelSize, MeshWorkers > 0 ? MeshWorkers : Math.Max(1, System.Environment.ProcessorCount - 2), shaderAo) { PackRender = true, CollisionSplit = CollisionSubdivision, Connectivity = OcclusionCulling };
        _initial.Clear();
        var camChunk = CameraInChunkUnits();
        foreach (var c in vol.NonEmptyChunks())
        {
            _initial.Add(c);
            _scheduler.Request(c, PriorityOf(c, camChunk));
        }
        _initialTotal = _initial.Count;
        _active = true;
    }

    private void Teardown()
    {
        _active = false;
        _scheduler?.Dispose();
        _scheduler = null;
        _renderer?.Dispose();
        _renderer = null;
        _culler = null;
        _colliders?.Dispose();
        _colliders = null;
        _initial.Clear();
        _initialTotal = 0;
        _loaded = false;
    }

    public override void _Process(double delta)
    {
        if (!_active || _volume == null) return;
        long statT0 = VoxelKitStats.Now(); // stats (0 when disabled)
        var sched = _scheduler!;
        var renderer = _renderer!;
        var colliders = _colliders!;
        var xf = Xf;
        var camChunk = CameraInChunkUnits();

        // 0. follow the node if it moved since the last frame.
        renderer.SetWorldTransform(xf);
        colliders.SetWorldTransform(xf);

        // 1. dirty chunks to the scheduler, prioritised by distance to the camera. When the camera enters another
        // chunk cell, queued chunks are re-ranked so the ones near it are meshed first.
        var camCell = new Int3((int)MathF.Floor(camChunk.X), (int)MathF.Floor(camChunk.Y), (int)MathF.Floor(camChunk.Z));
        if (camCell != _lastCamCell)
        {
            _lastCamCell = camCell;
            if (sched.Pending > 0) sched.Reprioritize(new System.Numerics.Vector3(camChunk.X, camChunk.Y, camChunk.Z));
        }
        while (_volume.TryDequeueDirty(out var dirty))
            sched.Request(dirty, PriorityOf(dirty, camChunk));

        // 2. finished meshes, until the time budget is used (at least one per frame).
        double budget = _loaded ? ApplyBudgetMs : LoadApplyBudgetMs;
        renderer.PlayBudgetMs = ApplyBudgetMs;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        int statApplied = 0;
        bool statBudget = false;
        while (sched.TryTakeResult(out var chunk, out var data))
        {
            renderer.Apply(chunk, data, xf);
            if (_culler != null) _culler.SetConnectivity(chunk, data.HasConnectivity ? data.Connectivity : ChunkConnectivity.AllConnected);
            long statF = VoxelKitStats.Now();
            int faceCount = data.CollisionVertexCount;
            var faces = ChunkColliders.Rent(faceCount);
            Conversions.CopyCollisionFaces(data, faces);
            if (statF != 0)
            {
                VoxelKitStats.FacesTicks += VoxelKitStats.Since(statF);
                VoxelKitStats.CollisionVertices += faceCount;
                statApplied++;
            }
            int[]? cellEnds = data.CollisionSplit > 1 && faceCount > 0 ? data.CollisionCellEnds.AsSpan().ToArray() : null;
            sched.Return(data);
            if (colliders.Queue(chunk, faces, faceCount, cellEnds)) _initial.Remove(chunk);
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budget) { statBudget = true; break; }
        }

        // 3. colliders, nearest first.
        _doneScratch.Clear();
        if (_loaded)
            colliders.Apply(MaxCollidersPerFrame, camChunk, xf, _doneScratch);
        else
        {
            long deadline = start + (long)(LoadFrameBudgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            colliders.Apply(int.MaxValue, deadline, camChunk, xf, _doneScratch);
        }
        for (int i = 0; i < _doneScratch.Count; i++) _initial.Remove(_doneScratch[i]);

        // 4. cave culling: search again when the camera entered another chunk or a chunk's openness changed.
        if (_culler != null) UpdateCulling(_culler, renderer);

        if (statT0 != 0)
        {
            VoxelKitStats.WorldProcessTicks += VoxelKitStats.Since(statT0);
            VoxelKitStats.WorldFrames++;
            if (statBudget) VoxelKitStats.BudgetHits++;
            if (!_loaded && statApplied == 0 && sched.Pending > 0) VoxelKitStats.StarvedFrames++;
        }

        if (!_loaded && _initial.Count == 0 && sched.Pending == 0 && colliders.PendingCount == 0)
        {
            _loaded = true;
            Loaded?.Invoke();
        }
    }

    private Vector3 CameraInChunkUnits()
    {
        var cam = GetViewport()?.GetCamera3D();
        var pos = cam != null ? cam.GlobalPosition : Xf.Origin;
        return (Xf.AffineInverse() * pos) / (VoxelVolume.ChunkSize * _voxelSize);
    }

    private static int PriorityOf(Int3 c, Vector3 camChunk) =>
        MeshScheduler.PriorityOf(c, new System.Numerics.Vector3(camChunk.X, camChunk.Y, camChunk.Z));

    /// <summary>Runs the cave search when needed and hands the result to the renderer. Counted in <see cref="VoxelKitStats"/>
    /// (CullRuns, CullTicks).</summary>
    private void UpdateCulling(CaveCuller culler, ChunkRenderer renderer)
    {
        var cam = GetViewport()?.GetCamera3D();
        Int3 cell;
        if (cam == null)
            cell = new Int3(int.MinValue, 1, 1); // no camera: nothing is culled
        else
        {
            // The interpolated transform is what is drawn when physics interpolation is on.
            var p = (Xf.AffineInverse() * cam.GetGlobalTransformInterpolated().Origin) / (VoxelVolume.ChunkSize * _voxelSize);
            cell = new Int3((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));
        }
        if (cell == _lastCullCell && !culler.Dirty) return;
        long t0 = VoxelKitStats.Now();
        if (cam == null) culler.SetAllVisible(); else culler.Run(cell);
        _lastCullCell = cell;
        renderer.ApplyCulling();
        if (t0 != 0)
        {
            VoxelKitStats.CullRuns++;
            VoxelKitStats.CullTicks += VoxelKitStats.Since(t0);
        }
    }

    /// <summary>The node's world transform; usable before the node is in the tree.</summary>
    private Transform3D Xf => IsInsideTree() ? GlobalTransform : Transform;

    // ---- coordinates ----

    /// <summary>The voxel that contains a world point. May lie outside the volume.</summary>
    public Int3 WorldToVoxel(Vector3 world)
    {
        var p = (Xf.AffineInverse() * world) / _voxelSize;
        return new Int3((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));
    }

    /// <summary>World position of a voxel's centre.</summary>
    public Vector3 VoxelToWorld(Int3 voxel) =>
        Xf * ((new Vector3(voxel.X, voxel.Y, voxel.Z) + new Vector3(0.5f, 0.5f, 0.5f)) * _voxelSize);

    /// <summary>World position of a voxel's low corner. A detached island's grid corner is at this point for its
    /// <see cref="VoxelIsland.Origin"/>.</summary>
    public Vector3 VoxelCornerToWorld(Int3 voxel) => Xf * (new Vector3(voxel.X, voxel.Y, voxel.Z) * _voxelSize);

    // ---- queries ----

    /// <summary>True when the world point lies inside a solid voxel. False outside the volume and before Load.</summary>
    public bool IsSolidAt(Vector3 world)
    {
        if (_volume == null) return false;
        var v = WorldToVoxel(world);
        return _volume.IsSolid(v.X, v.Y, v.Z);
    }

    /// <summary>The world-to-grid transform (inverse of the node's current transform), for callers that test many
    /// points in one go and want to pay for the engine transform lookup once. Valid until the node moves.</summary>
    internal Transform3D WorldToGridTransform() => Xf.AffineInverse();

    /// <summary><see cref="IsSolidAt"/> with a transform from <see cref="WorldToGridTransform"/> (same result, no engine calls).</summary>
    internal bool IsSolidAt(Vector3 world, in Transform3D worldToGrid)
    {
        if (_volume == null) return false;
        var p = (worldToGrid * world) / _voxelSize;
        return _volume.IsSolid((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));
    }

    /// <summary>Material id of the voxel at a world point; 0 when empty, outside the volume or before Load.</summary>
    public byte MaterialAt(Vector3 world)
    {
        if (_volume == null) return 0;
        var v = WorldToVoxel(world);
        return _volume.Get(v.X, v.Y, v.Z);
    }

    /// <summary>
    /// Maps a physics hit on the world to the voxel that was struck: steps half a voxel from
    /// <paramref name="hitPoint"/> against <paramref name="hitNormal"/> (the outward surface normal from the ray
    /// result) and reads that voxel. Returns false when that voxel is empty (the collider was stale).
    /// </summary>
    public bool TryGetHitVoxel(Vector3 hitPoint, Vector3 hitNormal, out Int3 voxel, out byte material)
    {
        voxel = default;
        material = 0;
        if (_volume == null) return false;
        voxel = WorldToVoxel(hitPoint - hitNormal * (0.5f * _voxelSize));
        material = _volume.Get(voxel.X, voxel.Y, voxel.Z);
        return material != 0;
    }

    /// <summary>
    /// Walks the voxel grid from <paramref name="from"/> to <paramref name="to"/> (world space) and reports the first
    /// solid voxel entered. Exact, cheap, independent of physics and always up to date with edits. A ray that starts
    /// inside a solid voxel reports that voxel with distance 0 and a normal opposing the ray. Use it for line-of-sight
    /// tests, for measuring wall thickness, and for projectiles that must not tunnel through a wall whose collider is
    /// being rebuilt. It sees only the world, not bodies or enemies.
    /// </summary>
    public bool RaycastVoxels(Vector3 from, Vector3 to, out VoxelRayHit hit)
    {
        hit = default;
        if (_volume == null) return false;
        var vol = _volume;
        var xf = Xf;
        var inv = xf.AffineInverse();
        var a = (inv * from) / _voxelSize;
        var d = (inv * to) / _voxelSize - a;

        int x = (int)MathF.Floor(a.X), y = (int)MathF.Floor(a.Y), z = (int)MathF.Floor(a.Z);
        var worldDir = to - from;
        float worldLen = worldDir.Length();

        byte m = vol.Get(x, y, z);
        if (m != 0)
        {
            hit = new VoxelRayHit
            {
                Point = from,
                Normal = worldLen > 1e-9f ? -worldDir / worldLen : Vector3.Up,
                Voxel = new Int3(x, y, z),
                Material = m,
                Distance = 0f,
            };
            return true;
        }

        InitAxis(a.X, d.X, x, out int sx, out float tx, out float dtx);
        InitAxis(a.Y, d.Y, y, out int sy, out float ty, out float dty);
        InitAxis(a.Z, d.Z, z, out int sz, out float tz, out float dtz);

        while (true)
        {
            int axis;
            float t;
            if (tx <= ty && tx <= tz) { axis = 0; t = tx; }
            else if (ty <= tz) { axis = 1; t = ty; }
            else { axis = 2; t = tz; }
            if (t > 1f) return false;

            Vector3 n;
            if (axis == 0) { x += sx; tx += dtx; n = new Vector3(-sx, 0, 0); }
            else if (axis == 1) { y += sy; ty += dty; n = new Vector3(0, -sy, 0); }
            else { z += sz; tz += dtz; n = new Vector3(0, 0, -sz); }

            m = vol.Get(x, y, z);
            if (m != 0)
            {
                hit = new VoxelRayHit
                {
                    Point = from + worldDir * t,
                    Normal = (xf.Basis * n).Normalized(),
                    Voxel = new Int3(x, y, z),
                    Material = m,
                    Distance = t * worldLen,
                };
                return true;
            }
        }
    }

    /// <summary>
    /// Length in metres of solid material along the segment, counted from the first solid voxel entered up to
    /// <paramref name="to"/> (gaps are not counted). 0 when the segment touches nothing. Useful for penetration checks.
    /// </summary>
    public float SolidLength(Vector3 from, Vector3 to)
    {
        if (_volume == null) return 0f;
        var vol = _volume;
        var inv = Xf.AffineInverse();
        var a = (inv * from) / _voxelSize;
        var d = (inv * to) / _voxelSize - a;
        float worldLen = (to - from).Length();
        if (worldLen <= 1e-9f) return 0f;

        int x = (int)MathF.Floor(a.X), y = (int)MathF.Floor(a.Y), z = (int)MathF.Floor(a.Z);
        InitAxis(a.X, d.X, x, out int sx, out float tx, out float dtx);
        InitAxis(a.Y, d.Y, y, out int sy, out float ty, out float dty);
        InitAxis(a.Z, d.Z, z, out int sz, out float tz, out float dtz);

        float prev = 0f, solid = 0f;
        bool inSolid = vol.Get(x, y, z) != 0;
        while (true)
        {
            int axis;
            float t;
            if (tx <= ty && tx <= tz) { axis = 0; t = tx; }
            else if (ty <= tz) { axis = 1; t = ty; }
            else { axis = 2; t = tz; }
            float end = t > 1f ? 1f : t;
            if (inSolid) solid += end - prev;
            if (t > 1f) break;
            prev = t;
            if (axis == 0) { x += sx; tx += dtx; }
            else if (axis == 1) { y += sy; ty += dty; }
            else { z += sz; tz += dtz; }
            inSolid = vol.Get(x, y, z) != 0;
        }
        return solid * worldLen;
    }

    private static void InitAxis(float a, float d, int cell, out int step, out float tMax, out float tDelta)
    {
        if (d > 0f)
        {
            step = 1;
            tDelta = 1f / d;
            tMax = (cell + 1 - a) * tDelta;
        }
        else if (d < 0f)
        {
            step = -1;
            tDelta = -1f / d;
            tMax = (a - cell) * tDelta;
        }
        else
        {
            step = 0;
            tDelta = float.PositiveInfinity;
            tMax = float.PositiveInfinity;
        }
    }

    // ---- edits ----

    /// <summary>
    /// Removes the carvable voxels within <paramref name="radiusMeters"/> of a world point (see
    /// <see cref="VoxelPalette.CanCarve"/>), then detaches any pieces left without support
    /// (<see cref="Islands.DetachFloating(VoxelVolume, VoxelPalette, Int3, Int3, int, int)"/>).
    /// With <paramref name="spawnDebris"/> and a <see cref="Debris"/> system, removed voxels fly off as crumbs and
    /// detached pieces fall as bodies; without, they vanish. Raises <see cref="Carved"/> when anything changed.
    /// Returns the sphere's edit result in volume voxel coordinates (islands are not included in it).
    /// Safe to call at any time after <see cref="Load"/>, also before <see cref="IsLoaded"/>; before Load it returns
    /// an empty result.
    /// </summary>
    public EditResult Carve(Vector3 world, float radiusMeters, byte power, bool spawnDebris = true)
        => CarveSphereInternal(world, radiusMeters, power, spawnDebris, Vector3.Zero);

    /// <summary>
    /// As <see cref="Carve(Vector3, float, byte, bool)"/> with debris, and the crumbs get
    /// <paramref name="debrisVelocity"/> (m/s, world space) as their base velocity instead of scattering evenly: pass
    /// a velocity back towards the source of the impact for a crater. Detached pieces start with a small share of it.
    /// </summary>
    public EditResult Carve(Vector3 world, float radiusMeters, byte power, Vector3 debrisVelocity)
        => CarveSphereInternal(world, radiusMeters, power, true, debrisVelocity);

    /// <summary>
    /// As <see cref="Carve(Vector3, float, byte, bool)"/>, for a capsule from <paramref name="from"/> to <paramref name="to"/> (a bored tunnel, a
    /// cable cut, a beam).
    /// </summary>
    public EditResult CarveLine(Vector3 from, Vector3 to, float radiusMeters, byte power, bool spawnDebris = true)
    {
        if (_volume == null || _palette == null) return new EditResult();
        var inv = Xf.AffineInverse();
        var a = (inv * from) / _voxelSize;
        var b = (inv * to) / _voxelSize;
        var res = VoxelEdit.CarveCapsule(_volume, _palette, a.ToNumerics(), b.ToNumerics(), radiusMeters / _voxelSize, power);
        return FinishCarve(res, spawnDebris, Vector3.Zero);
    }

    private EditResult CarveSphereInternal(Vector3 world, float radiusMeters, byte power, bool spawnDebris, Vector3 velocity)
    {
        if (_volume == null || _palette == null) return new EditResult();
        var c = (Xf.AffineInverse() * world) / _voxelSize;
        var res = VoxelEdit.CarveSphere(_volume, _palette, c.ToNumerics(), radiusMeters / _voxelSize, power);
        return FinishCarve(res, spawnDebris, velocity);
    }

    /// <summary>Order: the voxel data was edited by the caller, now find islands, hand samples and islands to the
    /// debris system, then raise <see cref="Carved"/>.</summary>
    private EditResult FinishCarve(EditResult res, bool spawnDebris, Vector3 velocity)
    {
        if (!res.Any) return res;
        var vol = _volume!;
        var pal = _palette!;
        var xf = Xf;

        var islands = Islands.DetachFloating(vol, pal, res.Min, res.Max, IslandMaxVoxels);

        var dbg = spawnDebris ? Debris : null;
        dbg?.SpawnCrumbs(res, xf, _voxelSize, pal, velocity);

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

        // Local box transformed as a whole, so the bounds enclose the change for a rotated node as well.
        var local = new Aabb(new Vector3(lo.X, lo.Y, lo.Z) * _voxelSize,
            new Vector3(hi.X + 1 - lo.X, hi.Y + 1 - lo.Y, hi.Z + 1 - lo.Z) * _voxelSize);
        var bounds = xf * local;
        Carved?.Invoke(bounds, removed);
        return res;
    }

    // ---- navigation support ----

    /// <summary>
    /// The current collision triangles of every chunk that intersects <paramref name="worldBounds"/>, in world space,
    /// three vertices per triangle. Use it as source geometry for navigation baking: chunk colliders are server
    /// objects without nodes, so a scene-tree parse finds nothing. Reflects colliders as currently built (an edit
    /// from the last frame or two may be missing). Allocates a new array; call it for baking only, never per frame.
    /// </summary>
    public Vector3[] GetCollisionFaces(Aabb worldBounds)
    {
        if (_colliders == null) return Array.Empty<Vector3>();
        var list = new List<Vector3>();
        _colliders.CollectFaces(worldBounds, Xf, list);
        return list.ToArray();
    }

    /// <summary>World-space bounds of the whole volume.</summary>
    public Aabb GetWorldBounds()
    {
        if (_volume == null) return new Aabb(Xf.Origin, Vector3.Zero);
        var s = _volume.Size;
        return Xf * new Aabb(Vector3.Zero, new Vector3(s.X, s.Y, s.Z) * _voxelSize);
    }

    /// <summary>Test hook (perf harness): the renderer has nothing left to upload or merge.</summary>
    internal bool RenderIdle => _renderer == null || _renderer.IsIdle;

    /// <summary>Perf harness hooks for cave culling: the culler, and instances drawn / alive after culling.</summary>
    internal CaveCuller? DebugCuller => _culler;
    internal (int Drawn, int Total) DebugCullCounts() => _renderer?.CullCounts() ?? (0, 0);

    /// <summary>Chunks waiting for a mesh or a collider. 0 means picture and physics match the voxel data.</summary>
    public int PendingChunks =>
        (_scheduler?.Pending ?? 0) + (_colliders?.PendingCount ?? 0) + (_volume?.DirtyCount ?? 0);
}
