using Godot;

namespace VoxelKit.Engine;

/// <summary>
/// Internal helper of the streaming terrain node: shows chunks of many LOD levels through one <see cref="ChunkRenderer"/>
/// per level (created on first use), so regions only ever batch chunks of the same level (one server mesh and instance per
/// region, one material set per level). The meshes are the ones <c>ResidencyManager</c> produces: chunk-local at the base
/// voxel size; level n's renderer scales its region instances by 2^n (see <see cref="ChunkRenderer.Lod"/>). Chunk
/// coordinates are in units of the chunk's own level.
///
/// Events (<see cref="Show"/>, <see cref="Hide"/>, <see cref="ApplyEvents"/>) only update CPU copies and mark regions dirty;
/// the server is touched in <see cref="RenderingServer.FramePreDraw"/>. Changes made between <see cref="BeginBatch"/> and
/// <see cref="EndBatch"/> (what <see cref="ApplyEvents"/> does by default) are uploaded together in the next pre-draw,
/// whatever the per-frame budget, on every level, so a parent chunk disappears in the same frame as its children appear.
/// Not used by <see cref="VoxelWorld"/>.
/// </summary>
internal sealed class ChunkLodRenderer : IDisposable
{
    private readonly Rid _scenario;
    private readonly float _voxelSize;
    private readonly bool _shaderAo;
    private readonly VoxelPalette? _compactPalette;
    private readonly Func<int, int> _regionShift;
    private readonly ChunkRenderer?[] _levels;
    private Transform3D _xf = Transform3D.Identity;
    private bool _visible = true, _disposed;
    private uint _layerMask = 1;
    private readonly bool[] _castShadows;

    /// <param name="levels">Number of LOD levels (1 to 25).</param>
    /// <param name="regionShift">Chunks per region edge (power of two) of a level; null = 2×2×2 chunks on level 0, 4×4×4 above
    /// (coarse levels hold many chunks of small meshes, so bigger regions save draw calls).</param>
    public ChunkLodRenderer(Rid scenario, float voxelSize, int levels, bool shaderAo = false, VoxelPalette? compactPalette = null, Func<int, int>? regionShift = null)
    {
        _scenario = scenario;
        _voxelSize = voxelSize;
        _shaderAo = shaderAo;
        _compactPalette = compactPalette;
        _regionShift = regionShift ?? (lod => lod == 0 ? 1 : 2);
        levels = Math.Clamp(levels, 1, 25);
        _levels = new ChunkRenderer?[levels];
        _castShadows = new bool[levels];
        Array.Fill(_castShadows, true);
    }

    /// <summary>Highest level drawn with shader AO (others use the baked AO of their meshes). Set before the first Show. Default: all.</summary>
    public int ShaderAoMaxLevel { get; set; } = int.MaxValue;

    public int Levels => _levels.Length;

    /// <summary>Chunks shown, over all levels.</summary>
    public int Count { get { int n = 0; foreach (var l in _levels) if (l != null) n += l.Count; return n; } }

    /// <summary>Server instances (regions), over all levels.</summary>
    public int RegionCount { get { int n = 0; foreach (var l in _levels) if (l != null) n += l.RegionCount; return n; } }

    /// <summary>The renderer of a level, or null if nothing was shown on it yet.</summary>
    internal ChunkRenderer? Level(int lod) => (uint)lod < (uint)_levels.Length ? _levels[lod] : null;

    private ChunkRenderer Get(int lod)
    {
        if ((uint)lod >= (uint)_levels.Length) throw new ArgumentOutOfRangeException(nameof(lod));
        var r = _levels[lod];
        if (r != null) return r;
        r = new ChunkRenderer(_scenario, _voxelSize, _shaderAo && lod <= ShaderAoMaxLevel, _regionShift(lod), _compactPalette, lod);
        r.SetWorldTransform(_xf);
        r.SetOrigin(_origin);
        if (!_visible) r.SetVisible(false);
        if (_layerMask != 1) r.SetLayerMask(_layerMask);
        if (!_castShadows[lod]) r.SetCastShadows(false);
        if (_materialOverride != null) r.SetMaterialOverride(_materialOverride);
        if (lod == 0) { r.HotChunks = _hotChunks; r.CullTest = _cullTest; }
        r.PlayBudgetMs = _playBudgetMs;
        for (int i = 0; i < _batch; i++) r.BeginBatch();
        return _levels[lod] = r;
    }

    private Material? _materialOverride;

    /// <summary>Material drawn instead of the stock one on every level, present and future (null = stock). See <see cref="VoxelTerrain.MaterialOverride"/>.</summary>
    public void SetMaterialOverride(Material? material)
    {
        _materialOverride = material;
        foreach (var l in _levels) l?.SetMaterialOverride(material);
    }

    private int _batch;
    private bool _hotChunks = true;
    private double _playBudgetMs = 4.0;
    private Func<Int3, bool>? _cullTest;

    /// <summary>Hot chunks on level 0 (see <see cref="VoxelWorld.HotChunks"/>); coarse levels never use them. Default true.</summary>
    public bool HotChunks
    {
        get => _hotChunks;
        set { _hotChunks = value; if (_levels[0] != null) _levels[0]!.HotChunks = value; }
    }

    /// <summary>Main-thread milliseconds per frame for non-atomic region uploads (<see cref="ChunkRenderer.PlayBudgetMs"/>) on every level. Default 4.</summary>
    public double PlayBudgetMs
    {
        get => _playBudgetMs;
        set { _playBudgetMs = value; foreach (var l in _levels) if (l != null) l.PlayBudgetMs = value; }
    }

    /// <summary>Cave culling of level 0: visibility by absolute chunk coordinate (null = off). Call <see cref="ApplyCulling"/> after the test's answers change.</summary>
    public void SetCullTest(Func<Int3, bool>? test)
    {
        _cullTest = test;
        if (_levels[0] != null) _levels[0]!.CullTest = test;
    }

    /// <summary>Applies the level-0 culling test to every level-0 instance.</summary>
    public void ApplyCulling() => _levels[0]?.ApplyCulling();

    /// <summary>Level-0 instances drawn / alive after culling.</summary>
    public (int Drawn, int Total) CullCounts() => _levels[0]?.CullCounts() ?? (0, 0);

    /// <summary>True when no level has anything left to upload.</summary>
    public bool IsIdle { get { foreach (var l in _levels) if (l != null && !l.IsIdle) return false; return true; } }

    /// <summary>Shows (or replaces) a chunk of level <paramref name="lod"/>. An empty mesh hides it. The mesh is copied; it
    /// may be reused by the caller afterwards.</summary>
    public void Show(Int3 chunk, int lod, MeshData mesh) => Get(lod).Apply(chunk, mesh, _xf);

    /// <summary>Hides a chunk (from the next draw on). The mesh is dropped: show it again with <see cref="Show"/>. Same as
    /// <see cref="Remove"/>, which exists for symmetry with the residency manager's evictions.</summary>
    public void Hide(Int3 chunk, int lod) => Level(lod)?.Remove(chunk);

    /// <summary>Drops a chunk of level <paramref name="lod"/>.</summary>
    public void Remove(Int3 chunk, int lod) => Level(lod)?.Remove(chunk);

    /// <summary>Starts a group of changes that reach the server in the same frame. Nestable.</summary>
    public void BeginBatch()
    {
        _batch++;
        foreach (var l in _levels) l?.BeginBatch();
    }

    /// <summary>Ends a group started by <see cref="BeginBatch"/>.</summary>
    public void EndBatch()
    {
        if (_batch == 0) return;
        _batch--;
        foreach (var l in _levels) l?.EndBatch();
    }

    /// <summary>Applies the display events of one <c>ResidencyManager.Update</c>. With <paramref name="atomic"/> (default) all
    /// of them are uploaded in the same pre-draw whatever the frame budget (the parent/children swap is one event batch);
    /// pass false to let the budget spread large bursts, e.g. while loading, at the risk of a one-frame hole or overlap.</summary>
    public void ApplyEvents(IReadOnlyList<DisplayEvent> events, bool atomic = true)
    {
        if (atomic) BeginBatch();
        // Hide first, so a chunk shown at the same coordinate (a re-mesh) is not removed by its own stale hide event.
        for (int i = 0; i < events.Count; i++)
            if (!events[i].Show) Hide(events[i].Chunk, events[i].Lod);
        for (int i = 0; i < events.Count; i++)
            if (events[i].Show && events[i].Mesh != null) Show(events[i].Chunk, events[i].Lod, events[i].Mesh!);
        if (atomic) EndBatch();
    }

    private Int3 _origin;

    /// <summary>Floating origin in level-0 voxels (see <see cref="ChunkRenderer.SetOrigin"/>); moves all instances of all levels.</summary>
    public void SetOrigin(Int3 originVoxels)
    {
        _origin = originVoxels;
        foreach (var l in _levels) l?.SetOrigin(originVoxels);
    }

    /// <summary>Follows the owning node's transform.</summary>
    public void SetWorldTransform(Transform3D worldXf)
    {
        _xf = worldXf;
        foreach (var l in _levels) l?.SetWorldTransform(worldXf);
    }

    /// <summary>Hides or shows everything (all levels, instances that exist now and later), independent of cave culling.</summary>
    public void SetVisible(bool visible)
    {
        _visible = visible;
        foreach (var l in _levels) l?.SetVisible(visible);
    }

    /// <summary>Render layers of every instance, present and future (default 1).</summary>
    public void SetLayerMask(uint mask)
    {
        _layerMask = mask;
        foreach (var l in _levels) l?.SetLayerMask(mask);
    }

    /// <summary>Whether level <paramref name="lod"/> casts shadows (default true on every level).</summary>
    public void SetCastShadows(int lod, bool cast)
    {
        if ((uint)lod >= (uint)_levels.Length) return;
        _castShadows[lod] = cast;
        _levels[lod]?.SetCastShadows(cast);
    }

    /// <summary>Whether levels <paramref name="fromLod"/> and coarser cast shadows.</summary>
    public void SetCastShadowsFrom(int fromLod, bool cast)
    {
        for (int i = Math.Max(0, fromLod); i < _levels.Length; i++) SetCastShadows(i, cast);
    }

    /// <summary>Frees every server object.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var l in _levels) l?.Dispose();
        Array.Clear(_levels);
    }
}
