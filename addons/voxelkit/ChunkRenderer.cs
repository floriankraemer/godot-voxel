using System.Diagnostics;
using Godot;

namespace VoxelKit.Engine;

/// <summary>
/// Internal helper of <see cref="VoxelWorld"/>: shows the chunk meshes it is given through the RenderingServer. No nodes.
///
/// Chunks are drawn in <b>regions</b> of <see cref="RegionSize"/>³ chunks: one server mesh and one instance per
/// non-empty region instead of one per chunk, which divides the draw calls of the world (every pass, shadow passes
/// included) by about the number of chunks per region. Each chunk keeps a compact CPU copy of its mesh
/// (<see cref="ChunkMeshCopy"/>); <see cref="Apply"/> and <see cref="Remove"/> only update that copy and mark the
/// region dirty. Dirty regions are re-uploaded once per frame, just before drawing
/// (<see cref="RenderingServer.FramePreDraw"/>), so a chunk applied in a frame is visible in that same frame, as before.
/// The rebuild writes the server's surface format directly (<see cref="RegionSurface"/>), one pass over the region's
/// vertices. Vertex positions are region-local and stay on the voxel grid (offsets are whole chunks).
///
/// Shader-AO mode (<c>shaderAo</c> in the constructor, see <see cref="VoxelWorld.ShaderAo"/>): the meshes carry no baked
/// AO, so each region also gets a layer of a shared R8 texture array (a page, see <see cref="AoPage"/>) with the padded
/// solidity of each of its chunks (<see cref="MeshData.Occupancy"/>). All regions of a page draw with one material with the
/// <c>voxel_shader_ao_array</c> shader (layer through the instance uniform <c>region_layer</c>), which computes the
/// same corner AO per fragment and interpolates it bilinearly. Layer layout for R chunks per region edge: width
/// 5R * 34R, height 34R; the chunk in slot (sx, sy, sz) puts padded voxel (px, py, pz) into texel
/// ((sz * 34 + pz) * 5R + sx * 5 + px / 8, sy * 34 + py), bit px % 8. About 46 KB of video memory per region of 2³ chunks;
/// the CPU keeps 5.8 KB per chunk (<see cref="ChunkMeshCopy.Occupancy"/>).
/// </summary>
internal sealed class ChunkRenderer : IDisposable
{
    /// <summary>Chunks per region edge as a power of two (0 to 3): 1 = 2×2×2 chunks. 0 draws every chunk on its own.
    /// See <see cref="VoxelWorld.RenderRegionShift"/>.</summary>
    public readonly int RegionShift;

    /// <summary>LOD level of the chunks this renderer shows (0 = full detail). A level-n chunk covers 2^n times the edge of a
    /// level-0 chunk: its meshes are built at the base voxel size (as <c>ResidencyManager</c> does) and the region instances
    /// are scaled by 2^n and placed at <c>chunk * 32 * voxelSize * 2^n</c>. Shaders work in model space, so shader AO,
    /// per-voxel variation (one coarse cell = one model voxel) and compact vertices need no change. See docs/rendering.md.</summary>
    public readonly int Lod;

    /// <summary>Chunks per region edge.</summary>
    public int RegionSize => 1 << RegionShift;

    /// <summary>Main-thread budget for region re-uploads in play, shared with the time spent in <see cref="Apply"/> in
    /// the same frame (<see cref="VoxelWorld.ApplyBudgetMs"/>). At least one region is rebuilt per frame whatever the
    /// budget.</summary>
    public double PlayBudgetMs { get; set; } = 4.0;
    /// <summary>Budget while the initial pass is running (results arrive in bulk; the loading screen is up).</summary>
    private const double LoadBudgetMs = 8.0;
    /// <summary>The load phase ends when nothing was dirty for this many frames in a row.</summary>
    private const int LoadQuietFrames = 10;

    private sealed class Region
    {
        public readonly Int3 Key;
        public readonly List<ChunkMeshCopy> Chunks = new(4);
        public Rid Mesh, Instance;
        /// <summary>Shader-AO mode only: the page (texture array + material) and layer holding the region's occupancy; -1 until the first upload.</summary>
        public int AoPage = -1, AoLayer = -1;
        public bool Queued;
        /// <summary>Touched inside a <see cref="BeginBatch"/> group: uploaded in the next pre-draw whatever the budget.</summary>
        public bool Atomic;
        /// <summary>Cave culling: the region instance is switched to shadows-only (<see cref="ChunkRenderer.Culler"/> says no member chunk is visible).</summary>
        public bool Culled;
        /// <summary>The region surface (cold chunks) must be re-encoded.</summary>
        public bool ColdDirty;
        /// <summary>The occupancy texture must be rewritten (a hot chunk changed or went away).</summary>
        public bool AoDirty;
        /// <summary>Chunks edited in play: drawn by their own mesh and instance, not part of <see cref="Chunks"/>.</summary>
        public Dictionary<ChunkMeshCopy, HotChunk>? Hot;
        public Region(Int3 key) => Key = key;
    }

    /// <summary>A chunk of an uploaded region that was edited in play. It has its own server mesh and instance (encoded
    /// with the same region-relative offsets, drawn with the region's transform and material, so the pixels are the
    /// same). It goes back into its region's surface once it has been left alone for <see cref="HotIdleSeconds"/>.</summary>
    private sealed class HotChunk
    {
        public Rid Mesh, Instance;
        public bool Dirty;
        /// <summary>Cave culling: switched to shadows-only.</summary>
        public bool Culled;
        public long LastEdit;
    }

    /// <summary>Seconds a hot chunk stays unedited before it is merged back into its region surface.</summary>
    internal static double HotIdleSeconds = 2.0;
    /// <summary>Off: every edit re-uploads the whole region (the behavior before hot chunks). See <see cref="VoxelWorld.HotChunks"/>.</summary>
    internal bool HotChunks { get; set; } = true;
    /// <summary>Test hook: merge every hot chunk back as soon as possible (so a hash covers the merged state).</summary>
    internal static bool DebugMergeAll;
    /// <summary>Test hook (perf harness): no region is waiting for a re-upload and no chunk is hot (all merged back).</summary>
    internal bool IsIdle => _dirty.Count == 0 && _hotRegions.Count == 0;
    /// <summary>Measurement hooks: server instances alive now, the most seen, hot chunks created, merge-backs done.</summary>
    internal static int DebugInstances, DebugMaxInstances, DebugHotCreated, DebugMerged;
    private static long T() => VoxelKitStats.Enabled ? Stopwatch.GetTimestamp() : 0;
    private static void Acc(ref long acc, long t0) { if (t0 != 0) acc += Stopwatch.GetTimestamp() - t0; }
    private static void InstanceDelta(int d) { DebugInstances += d; if (DebugInstances > DebugMaxInstances) DebugMaxInstances = DebugInstances; }

    private readonly HashSet<Region> _hotRegions = new();
    private readonly List<Region> _atomic = new();
    private int _batchDepth;
    private bool _visible = true, _castShadows = true;
    private uint _layerMask = 1;
    private readonly List<ChunkMeshCopy> _one = new(1);

    private readonly Dictionary<Int3, ChunkMeshCopy> _chunks = new();
    private readonly Dictionary<Int3, Region> _regions = new();
    private readonly Queue<Region> _dirty = new();
    private readonly Rid _scenario;
    private Rid _material;
    /// <summary>Compact vertex mode (<see cref="VoxelWorld.CompactVertices"/>): the palette texture and lookup; null in the normal format.</summary>
    private readonly CompactPalette? _compact;
    private Rid _compactMaterial;
    private Godot.Vector3[]? _axisNormals;
    private static readonly Godot.Vector3[] ExactAxes = [new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1)];
    private readonly bool _shaderAo;
    private readonly float _voxelSize;
    private readonly Callable _preDraw;
    private Transform3D _xf = Transform3D.Identity;
    private bool _xfChanged;
    private bool _loading = true;
    private int _quietFrames;
    private long _applyTicksThisFrame;
    private bool _disposed;

    /// <summary>Shader-AO mode: CPU source of one region's occupancy texture, shared (the image copies it).</summary>
    private static byte[]? _aoScratch;
    /// <summary>Shader-AO mode: the image the occupancy textures are made and updated from (see <see cref="UpdateAo"/>).</summary>
    private static Image? _aoImage;
    /// <summary>Uniforms copied from <see cref="Conversions.SharedMaterial"/> when a region material is created.</summary>
    private static readonly StringName[] SharedParams = { "variation", "ao_albedo" };

    private const string AoArrayShaderPath = "res://addons/voxelkit/shaders/voxel_shader_ao_array.gdshader";
    private static Shader? _aoArrayShader;
    private const string CompactShaderPath = "res://addons/voxelkit/shaders/voxel_compact.gdshader";
    private const string CompactAoArrayShaderPath = "res://addons/voxelkit/shaders/voxel_compact_shader_ao_array.gdshader";
    private static Shader? _compactShader, _compactAoArrayShader;
    private static readonly StringName PaletteParam = "voxel_palette", VoxelSizeParam = "voxel_size", AxisNormalParam = "voxel_axis_normal";
    /// <summary>Layers per page at most (the minimum array-layer limit of the graphics APIs Godot targets is 256).</summary>
    internal const int AoPageMaxLayers = 256;
    private static readonly StringName LayerParam = "region_layer";
    private static readonly StringName OccupancyParam = "ao_occupancy";

    /// <summary>Shader-AO mode: one Texture2DArray (a layer per region) and the one material that draws all regions
    /// whose layers it holds. A world needing more than <see cref="AoPageMaxLayers"/> regions gets further pages.</summary>
    private sealed class AoPage
    {
        public Rid Texture, Material;
        public int Capacity, Next;
        public readonly Stack<int> Free = new();
    }
    private readonly List<AoPage> _pages = new();
    private readonly float[] _lastShared = { float.NaN, float.NaN };
    /// <summary>Measurement hook: texture array (re)allocations and the milliseconds they took.</summary>
    internal static int DebugAoGrowths;
    internal static double DebugAoGrowMs;

    /// <param name="shaderAo">The meshes come without baked AO and with occupancy (a scheduler in shader-AO mode).</param>
    /// <param name="regionShift">Chunks per region edge as a power of two, clamped to 0..3.</param>
    /// <param name="lod">LOD level shown (see <see cref="Lod"/>); the meshes given are always at <paramref name="voxelSize"/>.</param>
    /// <param name="compactPalette">Not null: compact vertex mode (<see cref="VoxelWorld.CompactVertices"/>), with this palette as the material table.</param>
    public ChunkRenderer(Rid scenario, float voxelSize, bool shaderAo = false, int regionShift = 1, VoxelPalette? compactPalette = null, int lod = 0)
    {
        _scenario = scenario;
        Lod = Math.Clamp(lod, 0, 24);
        if (Lod > 0) HotChunks = false; // coarse chunks are not edited in play; re-meshes re-upload their region
        _voxelSize = voxelSize;
        _shaderAo = shaderAo;
        RegionShift = Math.Clamp(regionShift, 0, 3);
        _material = Conversions.SharedMaterial.GetRid();
        if (compactPalette != null)
        {
            _compact = new CompactPalette(compactPalette);
            if (_compactShader == null || !GodotObject.IsInstanceValid(_compactShader)) _compactShader = GD.Load<Shader>(CompactShaderPath);
            if (_compactAoArrayShader == null || !GodotObject.IsInstanceValid(_compactAoArrayShader)) _compactAoArrayShader = GD.Load<Shader>(CompactAoArrayShaderPath);
            if (!shaderAo)
            {
                _compactMaterial = MakeCompactMaterial(_compactShader!);
                _material = _compactMaterial;
            }
        }
        if (shaderAo && (_aoArrayShader == null || !GodotObject.IsInstanceValid(_aoArrayShader))) _aoArrayShader = GD.Load<Shader>(AoArrayShaderPath);
        _preDraw = Callable.From(OnFramePreDraw);
        RenderingServer.Singleton.Connect(RenderingServer.SignalName.FramePreDraw, _preDraw);
    }

    /// <summary>Chunks that currently have a visible mesh.</summary>
    public int Count => _chunks.Count;

    /// <summary>Server instances in use (one per non-empty region).</summary>
    public int RegionCount => _regions.Count;

    /// <summary>
    /// Replaces the picture of a chunk. An empty <paramref name="data"/> removes it. <paramref name="worldXf"/> is the
    /// transform of the owning node; the chunk's own offset is added here. Does not keep <paramref name="data"/>.
    /// The change reaches the server before this frame is drawn.
    /// </summary>
    public void Apply(Int3 chunk, MeshData data, Transform3D worldXf)
    {
        if (data.IsEmpty)
        {
            Remove(chunk);
            return;
        }

        long t0 = Stopwatch.GetTimestamp();
        long statT0 = VoxelKitStats.Now(); // stats (0 when disabled)
        if (worldXf != _xf) { _xf = worldXf; _xfChanged = true; }
        if (!_chunks.TryGetValue(chunk, out var copy))
        {
            var key = RegionOf(chunk);
            if (!_regions.TryGetValue(key, out var region))
            {
                region = new Region(key);
                _regions[key] = region;
            }
            int cs = VoxelVolume.ChunkSize;
            copy = RentCopy((chunk.X - key.X * RegionSize) * cs, (chunk.Y - key.Y * RegionSize) * cs, (chunk.Z - key.Z * RegionSize) * cs);
            _chunks[chunk] = copy;
            region.Chunks.Add(copy);
            region.ColdDirty = true;
            MarkDirty(region);
            if (VoxelKitStats.Enabled) { VoxelKitStats.TerrainShowsNew++; VoxelKitStats.TerrainShowNewVerts += data.VertexCount; }
        }
        else
        {
            var region = _regions[RegionOf(chunk)];
            if (copy.SameGeometry(data))
            {
                // A re-mesh (a neighbour arrived) that changed nothing drawn: no re-encode. Only the occupancy (shader AO) may have
                // changed, which costs a texture write instead of a region rebuild.
                if (VoxelKitStats.Enabled) VoxelKitStats.TerrainSameGeometry++;
                if (copy.UpdateOccupancy(data) && _shaderAo)
                {
                    region.AoDirty = true;
                    MarkDirty(region);
                    if (VoxelKitStats.Enabled) VoxelKitStats.TerrainAoOnly++;
                }
                return;
            }
            if (region.Hot != null && region.Hot.TryGetValue(copy, out var hot))
            {
                hot.Dirty = true;
                hot.LastEdit = t0;
            }
            else if (HotChunks && !_loading && region.Mesh.IsValid)
            {
                // First edit of a chunk of an uploaded region: it leaves the region surface (one re-encode, as before)
                // and gets its own mesh; further edits only re-encode this chunk.
                region.Chunks.Remove(copy);
                region.Hot ??= new();
                region.Hot[copy] = new HotChunk { Dirty = true, LastEdit = t0 };
                _hotRegions.Add(region);
                region.ColdDirty = true;
                DebugHotCreated++;
            }
            else region.ColdDirty = true;
            MarkDirty(region);
        }
        copy.CopyFrom(data, _voxelSize, _compact);
        if (VoxelKitStats.Enabled) { VoxelKitStats.TerrainShows++; VoxelKitStats.TerrainShowVerts += data.VertexCount; }
        _applyTicksThisFrame += Stopwatch.GetTimestamp() - t0;
        if (statT0 != 0)
        {
            // Stats counters. "arrays" is the compact CPU copy made here and "server" is the
            // region re-upload, counted in OnFramePreDraw (see there); ApplyTicks holds both.
            VoxelKitStats.Applies++;
            long dt = VoxelKitStats.Since(statT0);
            VoxelKitStats.ArraysTicks += dt;
            VoxelKitStats.ApplyTicks += dt;
            VoxelKitStats.Vertices += data.VertexCount;
            VoxelKitStats.Indices += data.IndexCount;
        }
    }

    /// <summary>Removes the picture of a chunk, if any (from this frame's drawing on).</summary>
    public void Remove(Int3 chunk)
    {
        if (!_chunks.Remove(chunk, out var copy)) return;
        if (VoxelKitStats.Enabled) VoxelKitStats.TerrainHides++;
        var region = _regions[RegionOf(chunk)];
        if (region.Hot != null && region.Hot.Remove(copy, out var hot))
        {
            FreeHot(hot);
            region.AoDirty = true;
            if (region.Hot.Count == 0) { region.Hot = null; _hotRegions.Remove(region); }
        }
        else
        {
            region.Chunks.Remove(copy);
            region.ColdDirty = true;
        }
        ReturnCopy(copy);
        MarkDirty(region);
    }

    // Streaming churns chunk copies (every show allocates one with its arrays, about 30 KB with shader AO): finished ones are reused.
    private readonly Stack<ChunkMeshCopy> _copyPool = new();
    private const int CopyPoolMax = 4096;

    private ChunkMeshCopy RentCopy(int ox, int oy, int oz)
    {
        if (_copyPool.TryPop(out var c)) { c.Reset(ox, oy, oz); return c; }
        return new ChunkMeshCopy(ox, oy, oz);
    }

    private void ReturnCopy(ChunkMeshCopy c)
    {
        c.Release();      // its arrays go to the size-class pool; the pooled object only keeps its occupancy buffer
        if (_copyPool.Count < CopyPoolMax) _copyPool.Push(c);
    }

    private static void FreeHot(HotChunk h)
    {
        if (h.Instance.IsValid) { RenderingServer.FreeRid(h.Instance); InstanceDelta(-1); }
        if (h.Mesh.IsValid) RenderingServer.FreeRid(h.Mesh);
        h.Instance = default;
        h.Mesh = default;
    }

    /// <summary>Frees every server object.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (RenderingServer.Singleton.IsConnected(RenderingServer.SignalName.FramePreDraw, _preDraw))
            RenderingServer.Singleton.Disconnect(RenderingServer.SignalName.FramePreDraw, _preDraw);
        foreach (var r in _regions.Values) FreeRids(r);
        foreach (var p in _pages)
        {
            if (p.Material.IsValid) RenderingServer.FreeRid(p.Material);
            if (p.Texture.IsValid) RenderingServer.FreeRid(p.Texture);
        }
        _pages.Clear();
        _ovr?.Dispose();
        _ovr = null;
        if (_compactMaterial.IsValid) RenderingServer.FreeRid(_compactMaterial);
        _compactMaterial = default;
        _compact?.Dispose();
        _regions.Clear();
        _hotRegions.Clear();
        _chunks.Clear();
        _dirty.Clear();
    }

    /// <summary>Transform of a chunk's local space (origin at its low corner) given the world node's transform.</summary>
    /// <summary>As <see cref="ChunkTransform(Int3, Transform3D, float, int)"/> with a floating origin: the chunk's position is taken relative to
    /// <paramref name="originVoxels"/> (level-0 voxels, absolute grid) in exact integer arithmetic, so the result is as precise near the origin
    /// as it is far from the absolute zero. A zero origin gives the same transform as the overload without it.</summary>
    public static Transform3D ChunkTransform(Int3 chunk, Transform3D worldXf, float voxelSize, int lod, Int3 originVoxels)
    {
        if (originVoxels == default) return ChunkTransform(chunk, worldXf, voxelSize, lod);
        float scale = 1 << lod;
        var basis = lod == 0 ? Basis.Identity : Basis.Identity.Scaled(new Vector3(scale, scale, scale));
        double vs = voxelSize;
        long rx = (((long)chunk.X * VoxelVolume.ChunkSize) << lod) - originVoxels.X;
        long ry = (((long)chunk.Y * VoxelVolume.ChunkSize) << lod) - originVoxels.Y;
        long rz = (((long)chunk.Z * VoxelVolume.ChunkSize) << lod) - originVoxels.Z;
        return worldXf * new Transform3D(basis, new Vector3((float)(rx * vs), (float)(ry * vs), (float)(rz * vs)));
    }

    public static Transform3D ChunkTransform(Int3 chunk, Transform3D worldXf, float voxelSize, int lod = 0)
    {
        float scale = 1 << lod;
        float edge = VoxelVolume.ChunkSize * voxelSize * scale;
        var basis = lod == 0 ? Basis.Identity : Basis.Identity.Scaled(new Vector3(scale, scale, scale));
        return worldXf * new Transform3D(basis, new Vector3(chunk.X * edge, chunk.Y * edge, chunk.Z * edge));
    }

    // ------------------------------------------------------------------ node-level visibility, layers, shadows

    /// <summary>Whether this renderer's instances are drawn at all (every pass). Independent of cave culling, which only
    /// switches instances to shadows-only. Applies to instances that exist now and to those created later. Default true.
    /// <see cref="VoxelWorld"/> and <see cref="VoxelTerrain"/> forward their node visibility here.</summary>
    internal void SetVisible(bool visible)
    {
        if (_visible == visible) return;
        _visible = visible;
        ForEachInstance((inst, culled, hidden) => RenderingServer.InstanceSetVisible(inst, visible && !hidden && !(DebugCullHide && culled)));
    }

    /// <summary>Render layers (<c>VisualInstance3D.Layers</c>, one bit per layer; default 1) of every instance, present and future.</summary>
    internal void SetLayerMask(uint mask)
    {
        if (_layerMask == mask) return;
        _layerMask = mask;
        ForEachInstance((inst, _, _) => RenderingServer.InstanceSetLayerMask(inst, mask));
    }

    /// <summary>Whether the instances cast shadows (default true). Cave culling still switches culled instances to
    /// shadows-only when this is on and to off when it is not.</summary>
    internal void SetCastShadows(bool cast)
    {
        if (_castShadows == cast) return;
        _castShadows = cast;
        ForEachInstance((inst, culled, _) => RenderingServer.InstanceGeometrySetCastShadowsSetting(inst, ShadowSetting(culled)));
    }

    private RenderingServer.ShadowCastingSetting ShadowSetting(bool culled) =>
        !_castShadows ? RenderingServer.ShadowCastingSetting.Off
        : culled && !DebugCullHide ? RenderingServer.ShadowCastingSetting.ShadowsOnly : RenderingServer.ShadowCastingSetting.On;

    /// <summary>Calls <paramref name="f"/> with every instance, its culled flag and (hot chunks only) whether the user hid its chunk.</summary>
    private void ForEachInstance(Action<Rid, bool, bool> f)
    {
        foreach (var r in _regions.Values)
        {
            if (r.Instance.IsValid) f(r.Instance, r.Culled, false);
            if (r.Hot != null)
                foreach (var kv in r.Hot)
                    if (kv.Value.Instance.IsValid) f(kv.Value.Instance, kv.Value.Culled, IsHidden(r, kv.Key));
        }
    }

    /// <summary>Applies the non-default node-level settings to a new instance (default settings cost no server call).</summary>
    private void ConfigureInstance(Rid inst, bool hidden = false)
    {
        if (!_visible || hidden) RenderingServer.InstanceSetVisible(inst, false);
        if (_layerMask != 1) RenderingServer.InstanceSetLayerMask(inst, _layerMask);
        if (!_castShadows) RenderingServer.InstanceGeometrySetCastShadowsSetting(inst, RenderingServer.ShadowCastingSetting.Off);
    }

    /// <summary>Starts a group of changes (<see cref="Apply"/>, <see cref="Remove"/>) that must reach the server in the
    /// same frame, for example hiding a parent chunk while its children appear. Regions touched until the matching
    /// <see cref="EndBatch"/> are uploaded in the next pre-draw whatever the frame budget. Nestable.</summary>
    internal void BeginBatch() => _batchDepth++;

    /// <summary>Ends a group started by <see cref="BeginBatch"/>.</summary>
    internal void EndBatch() { if (_batchDepth > 0) _batchDepth--; }

    // ------------------------------------------------------------------ cave culling

    /// <summary>Cave culling state (<see cref="VoxelWorld.OcclusionCulling"/>); null = off, every instance drawn as before.
    /// Set by the world right after construction.</summary>
    internal CaveCuller? Culler { get; set; }

    /// <summary>Streaming terrain: visibility test by absolute chunk coordinate (a <c>CaveCullerWindow</c>), used when <see cref="Culler"/> is null.</summary>
    internal Func<Int3, bool>? CullTest { get; set; }

    /// <summary>Measurement hook: hide culled instances outright (<c>InstanceSetVisible</c>) instead of switching them to
    /// shadows-only. Culled chunks then stop casting shadows, so the picture can differ; only for measuring the cost of
    /// the shadow passes.</summary>
    internal static bool DebugCullHide;

    /// <summary>Instances drawn by the camera pass now, and instances alive (regions plus hot chunks), after cave culling.</summary>
    internal (int Drawn, int Total) CullCounts()
    {
        int drawn = 0, total = 0;
        foreach (var r in _regions.Values)
        {
            if (r.Instance.IsValid) { total++; if (!r.Culled) drawn++; }
            if (r.Hot != null)
                foreach (var h in r.Hot.Values)
                    if (h.Instance.IsValid) { total++; if (!h.Culled) drawn++; }
        }
        return (drawn, total);
    }

    /// <summary>Applies the culler's current visible set to every instance. Only instances whose state changes cost a server call.</summary>
    internal void ApplyCulling()
    {
        if (Culler == null && CullTest == null) return;
        foreach (var r in _regions.Values) SyncCull(r);
    }

    private Int3 ChunkOf(Region r, ChunkMeshCopy c) =>
        new((r.Key.X << RegionShift) + c.Ox / VoxelVolume.ChunkSize,
            (r.Key.Y << RegionShift) + c.Oy / VoxelVolume.ChunkSize,
            (r.Key.Z << RegionShift) + c.Oz / VoxelVolume.ChunkSize);

    private bool ChunkVisible(Region r, ChunkMeshCopy c)
    {
        var chunk = ChunkOf(r, c);
        return Culler != null ? Culler.IsVisible(chunk) : CullTest!(chunk);
    }

    /// <summary>A region is drawn when any of its surface's chunks is visible; a hot chunk by its own flag.</summary>
    private void SyncCull(Region r)
    {
        if (r.Instance.IsValid)
        {
            bool visible = false;
            foreach (var c in r.Chunks)
                if (!IsHidden(r, c) && ChunkVisible(r, c)) { visible = true; break; }
            SetCulled(r.Instance, ref r.Culled, !visible, false);
        }
        if (r.Hot != null)
            foreach (var kv in r.Hot)
                if (kv.Value.Instance.IsValid) SetCulled(kv.Value.Instance, ref kv.Value.Culled, !ChunkVisible(r, kv.Key), IsHidden(r, kv.Key));
    }

    private void SetCulled(Rid instance, ref bool flag, bool culled, bool hidden)
    {
        if (flag == culled) return;
        flag = culled;
        if (DebugCullHide) RenderingServer.InstanceSetVisible(instance, _visible && !hidden && !culled);
        else RenderingServer.InstanceGeometrySetCastShadowsSetting(instance, ShadowSetting(culled));
    }

    // ------------------------------------------------------------------ regions

    private Int3 RegionOf(Int3 chunk) => new(chunk.X >> RegionShift, chunk.Y >> RegionShift, chunk.Z >> RegionShift);

    private void MarkDirty(Region r)
    {
        if (_batchDepth > 0 && !r.Atomic) { r.Atomic = true; _atomic.Add(r); }
        if (r.Queued) return;
        r.Queued = true;
        _dirty.Enqueue(r);
    }

    /// <summary>Moves every region instance to follow the owning node (applied before the next draw). Cheap when the
    /// transform did not change.</summary>
    public void SetWorldTransform(Transform3D worldXf)
    {
        if (worldXf != _xf) { _xf = worldXf; _xfChanged = true; }
    }

    private Int3 _origin;

    /// <summary>Floating origin (level-0 voxels on the absolute grid): moves every region instance, nothing is re-meshed or re-uploaded.
    /// Applied before the next draw like a node move.</summary>
    public void SetOrigin(Int3 originVoxels)
    {
        if (originVoxels != _origin) { _origin = originVoxels; _xfChanged = true; }
    }

    /// <summary>Re-uploads dirty regions, oldest first, within the frame budget. Runs on the main thread after every
    /// node's _Process and before the frame is drawn. Does nothing (and allocates nothing) when no region is dirty.</summary>
    /// <summary>Stopwatch ticks spent in the pre-draw upload of every renderer so far (main thread; the streaming node differences it per frame to learn what an upload costs).</summary>
    internal static long PreDrawTicksTotal;
    /// <summary>Measurement hook: stopwatch ticks and count of transform re-applications to all region instances (node moves, floating-origin shifts).</summary>
    internal static long XfApplyTicks, XfApplyCount;

    private void OnFramePreDraw()
    {
        long statT0 = VoxelKitStats.Now();
        long aa = statT0 != 0 ? GC.GetAllocatedBytesForCurrentThread() : 0;
        long pd0 = Stopwatch.GetTimestamp();
        PreDraw();
        PreDrawTicksTotal += Stopwatch.GetTimestamp() - pd0;
        if (statT0 != 0) VoxelKitStats.TerrainAllocPre += GC.GetAllocatedBytesForCurrentThread() - aa;
        if (statT0 != 0) { VoxelKitStats.TerrainPreDrawTicks += VoxelKitStats.Since(statT0); VoxelKitStats.LastPreDrawEndTs = Stopwatch.GetTimestamp(); }
    }

    private void PreDraw()
    {
        if (_disposed) return;
        if (_pages.Count > 0 || _compactMaterial.IsValid) SyncSharedParams();
        if (_ovr != null) SyncOverride();
        if (_xfChanged)
        {
            _xfChanged = false;
            long xt0 = Stopwatch.GetTimestamp();
            foreach (var r in _regions.Values)
            {
                if (r.Instance.IsValid) RenderingServer.InstanceSetTransform(r.Instance, RegionTransform(r));
                if (r.Hot != null)
                    foreach (var h in r.Hot.Values)
                        if (h.Instance.IsValid) RenderingServer.InstanceSetTransform(h.Instance, RegionTransform(r));
            }
            XfApplyTicks += Stopwatch.GetTimestamp() - xt0;
            XfApplyCount++;
        }
        if (_atomic.Count > 0 && _batchDepth == 0) ProcessAtomic();
        if (_dirty.Count == 0)
        {
            if (_hotRegions.Count > 0) MergeIdleHot();
            _applyTicksThisFrame = 0;
            if (_loading && ++_quietFrames >= LoadQuietFrames) { _loading = false; RegionStats.EndLoad(this); }
            return;
        }
        _quietFrames = 0;
        if (_compact != null) { if (!RegionSurfaceCompact.Calibrated) RegionSurfaceCompact.Calibrate(_voxelSize); }
        else if (!RegionSurface.Calibrated) RegionSurface.Calibrate(_voxelSize);

        long start = Stopwatch.GetTimestamp();
        double budgetMs = _loading ? LoadBudgetMs : PlayBudgetMs - _applyTicksThisFrame * 1000.0 / Stopwatch.Frequency;
        _applyTicksThisFrame = 0;
        int rebuilt = 0;
        while (_dirty.Count > 0)
        {
            var r = _dirty.Dequeue();
            r.Queued = false;
            Process(r);
            rebuilt++;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs) break;
        }
        long ticks = Stopwatch.GetTimestamp() - start;
        RegionStats.Frame(rebuilt, ticks, _loading);
        if (VoxelKitStats.Enabled)
        {
            // Stats counters: the region re-upload is the server part of applying meshes.
            VoxelKitStats.MeshServerTicks += ticks;
            VoxelKitStats.ApplyTicks += ticks;
        }
    }

    /// <summary>Uploads every region touched by a finished batch, outside the budget, so that all changes of the batch (on
    /// this renderer) reach the server in the same frame. Entries left in the dirty queue find nothing to do later.</summary>
    private void ProcessAtomic()
    {
        if (_compact != null) { if (!RegionSurfaceCompact.Calibrated) RegionSurfaceCompact.Calibrate(_voxelSize); }
        else if (!RegionSurface.Calibrated) RegionSurface.Calibrate(_voxelSize);
        long t0 = Stopwatch.GetTimestamp();
        for (int i = 0; i < _atomic.Count; i++)
        {
            var r = _atomic[i];
            r.Atomic = false;
            Process(r);
        }
        _atomic.Clear();
        _quietFrames = 0;
        long dt = Stopwatch.GetTimestamp() - t0;
        _applyTicksThisFrame += dt;
        if (VoxelKitStats.Enabled) VoxelKitStats.TerrainAtomicTicks += dt;
    }

    /// <summary>Merges the hot chunks that were left alone long enough back into their region (one region per frame,
    /// only in frames with nothing else to upload); the region is rebuilt in the next frame.</summary>
    private void MergeIdleHot()
    {
        long now = Stopwatch.GetTimestamp();
        long idle = (long)(HotIdleSeconds * Stopwatch.Frequency);
        bool all = DebugMergeAll;
        List<Region>? due = null;
        foreach (var r in _hotRegions)
        {
            foreach (var h in r.Hot!.Values)
                if (all || now - h.LastEdit >= idle) { (due ??= new()).Add(r); break; }
            if (due != null && !all) break;
        }
        if (due == null) return;
        foreach (var r in due)
        {
            var merged = new List<ChunkMeshCopy>();
            foreach (var kv in r.Hot!)
                // S2583 false positive: `all` is copied from the mutable DebugMergeAll and is true when the debug switch is on.
#pragma warning disable S2583
                if (all || now - kv.Value.LastEdit >= idle) merged.Add(kv.Key);
#pragma warning restore S2583
            foreach (var c in merged)
            {
                FreeHot(r.Hot[c]);
                r.Hot.Remove(c);
                r.Chunks.Add(c);
                DebugMerged++;
            }
            if (r.Hot.Count == 0) { r.Hot = null; _hotRegions.Remove(r); }
            r.ColdDirty = true;
            r.AoDirty = true;
            MarkDirty(r);
        }
    }

    private void Process(Region r)
    {
        ProcessCore(r);
        if ((Culler != null || CullTest != null) && _regions.ContainsKey(r.Key)) SyncCull(r);
    }

    private void ProcessCore(Region r)
    {
        bool aoDone = false;
        if (r.ColdDirty)
        {
            r.ColdDirty = false;
            aoDone = RebuildCold(r);
            if (!_regions.ContainsKey(r.Key)) return; // region emptied
        }
        if (r.Hot == null)
        {
            // occupancy-only change (a re-mesh with the same geometry): write the texture layer, keep the surface
            if (_shaderAo && r.AoDirty && !aoDone && r.AoLayer >= 0) UpdateAo(r, false);
            r.AoDirty = false;
            return;
        }
        if (_shaderAo && !aoDone && (r.AoDirty || r.Hot.Values.Any(h => h.Dirty))) UpdateAo(r, false);
        r.AoDirty = false;
        foreach (var kv in r.Hot)
        {
            var h = kv.Value;
            if (!h.Dirty) continue;
            h.Dirty = false;
            var c = kv.Key;
            if (c.VertexCount == 0 || c.IndexCount == 0) { FreeHot(h); continue; }
            bool fresh = !h.Mesh.IsValid;
            if (fresh) h.Mesh = RenderingServer.MeshCreate();
            else RenderingServer.MeshClear(h.Mesh);
            _one.Clear();
            _one.Add(c);
            AddSurface(h.Mesh, _one, c.VertexCount, c.IndexCount, default, false);
            RenderingServer.MeshSurfaceSetMaterial(h.Mesh, 0, _shaderAo ? _pages[r.AoPage].Material : _material);
            if (fresh)
            {
                h.Instance = RenderingServer.InstanceCreate2(h.Mesh, _scenario);
                h.Culled = false;
                ConfigureInstance(h.Instance, IsHidden(r, c));
                if (_shaderAo) RenderingServer.InstanceGeometrySetShaderParameter(h.Instance, LayerParam, r.AoLayer);
                ApplyOverride(h.Instance, r);
                RenderingServer.InstanceSetTransform(h.Instance, RegionTransform(r));
                InstanceDelta(1);
            }
            RegionStats.Rebuilt(c.VertexCount);
        }
    }

    private void AddSurface(Rid mesh, List<ChunkMeshCopy> chunks, int vc, int ic, Int3 hashKey, bool hash)
    {
        if (_compact != null)
        {
            if (RegionSurfaceCompact.FastPath)
            {
                long te = Stopwatch.GetTimestamp();
                var surface = RegionSurfaceCompact.Encode(chunks, vc, ic, _voxelSize);
                { long de = Stopwatch.GetTimestamp() - te; RegionStats.EncodeTicks += de; VoxelKitStats.TerrainEncodeTicks += de; }
                RegionSurfaceCompact.VerifyIfDue(chunks, vc, ic, _voxelSize, surface);
                if (hash && DebugHashes != null && RegionSurfaceCompact.FastPath) DebugHashes[hashKey] = HashSurface(surface);
                if (RegionSurfaceCompact.FastPath)
                {
                    long ts = T();
                    RenderingServer.MeshAddSurface(mesh, surface);
                    Acc(ref VoxelKitStats.SrvMeshAddTicks, ts);
                    VoxelKitStats.SrvMeshAdds++;
                    RegionSurfaceCompact.ReleaseSurface();
                    return;
                }
                RegionSurfaceCompact.ReleaseSurface();
            }
            long tc = T();
            RegionSurfaceCompact.AddFromArrays(mesh, chunks, vc, ic, _voxelSize);
            Acc(ref VoxelKitStats.SrvMeshAddTicks, tc);
            VoxelKitStats.SrvMeshAdds++; VoxelKitStats.SrvSlowPathAdds++;
            return;
        }
        if (RegionSurface.FastPath)
        {
            long te = Stopwatch.GetTimestamp();
            var surface = RegionSurface.Encode(chunks, vc, ic, _voxelSize);
            { long de = Stopwatch.GetTimestamp() - te; RegionStats.EncodeTicks += de; VoxelKitStats.TerrainEncodeTicks += de; }
            RegionSurface.VerifyIfDue(chunks, vc, ic, _voxelSize, surface);
            if (hash && DebugHashes != null && RegionSurface.FastPath) DebugHashes[hashKey] = HashSurface(surface);
            if (RegionSurface.FastPath)
            {
                long ts = T();
                RenderingServer.MeshAddSurface(mesh, surface);
                Acc(ref VoxelKitStats.SrvMeshAddTicks, ts);
                VoxelKitStats.SrvMeshAdds++;
                RegionSurface.ReleaseSurface();
            }
            else
            {
                RegionSurface.ReleaseSurface();
                long ts = T();
                RenderingServer.MeshAddSurfaceFromArrays(mesh, RenderingServer.PrimitiveType.Triangles, RegionSurface.BuildArrays(chunks, vc, ic, _voxelSize));
                Acc(ref VoxelKitStats.SrvMeshAddTicks, ts);
                VoxelKitStats.SrvMeshAdds++; VoxelKitStats.SrvSlowPathAdds++;
            }
        }
        else
        {
            long ts = T();
            RenderingServer.MeshAddSurfaceFromArrays(mesh, RenderingServer.PrimitiveType.Triangles, RegionSurface.BuildArrays(chunks, vc, ic, _voxelSize));
            Acc(ref VoxelKitStats.SrvMeshAddTicks, ts);
            VoxelKitStats.SrvMeshAdds++; VoxelKitStats.SrvSlowPathAdds++;
        }
    }

    /// <summary>Re-encodes the region surface from its cold chunks. Returns whether the occupancy texture was written.</summary>
    private bool RebuildCold(Region r)
    {
        int vc = 0, ic = 0;
        var src = DrawnChunks(r);
        foreach (var c in src) { vc += c.VertexCount; ic += c.IndexCount; }
        if (vc == 0 || ic == 0)
        {
            DebugHashes?.Remove(r.Key);
            if (r.Hot != null || (!ReferenceEquals(src, r.Chunks) && r.Chunks.Count > 0))
            {
                // Only hot chunks (or only user-hidden chunks) left: drop the empty region mesh, keep the texture and material they use.
                if (r.Instance.IsValid) { RenderingServer.FreeRid(r.Instance); InstanceDelta(-1); }
                if (r.Mesh.IsValid) RenderingServer.FreeRid(r.Mesh);
                r.Instance = default;
                r.Mesh = default;
                return false;
            }
            FreeRids(r);
            _regions.Remove(r.Key);
            return false;
        }

        // Test hook: a canonical chunk order, so that the bytes do not depend on the order the workers finished in.
        if (DebugHashes != null) r.Chunks.Sort((a, b) => (a.Oz, a.Oy, a.Ox).CompareTo((b.Oz, b.Oy, b.Ox)));
        bool fresh = !r.Mesh.IsValid;
        long tm = T();
        if (fresh) { r.Mesh = RenderingServer.MeshCreate(); Acc(ref VoxelKitStats.SrvMeshMiscTicks, tm); }
        else { RenderingServer.MeshClear(r.Mesh); Acc(ref VoxelKitStats.SrvMeshClearTicks, tm); }

        AddSurface(r.Mesh, src, vc, ic, r.Key, true);
        if (_shaderAo)
        {
            long aoT0 = VoxelKitStats.Now();
            UpdateAo(r, true);
            if (aoT0 != 0) VoxelKitStats.TerrainAoTicks += VoxelKitStats.Since(aoT0);
            tm = T();
            RenderingServer.MeshSurfaceSetMaterial(r.Mesh, 0, _pages[r.AoPage].Material);
            Acc(ref VoxelKitStats.SrvMeshMiscTicks, tm);
        }
        else { tm = T(); RenderingServer.MeshSurfaceSetMaterial(r.Mesh, 0, _material); Acc(ref VoxelKitStats.SrvMeshMiscTicks, tm); }

        if (fresh)
        {
            tm = T();
            r.Instance = RenderingServer.InstanceCreate2(r.Mesh, _scenario);
            r.Culled = false;
            ConfigureInstance(r.Instance);
            if (_shaderAo) RenderingServer.InstanceGeometrySetShaderParameter(r.Instance, LayerParam, r.AoLayer);
            ApplyOverride(r.Instance, r);
            RenderingServer.InstanceSetTransform(r.Instance, RegionTransform(r));
            InstanceDelta(1);
            Acc(ref VoxelKitStats.SrvInstTicks, tm);
            VoxelKitStats.SrvCreates++;
        }
        RegionStats.Rebuilt(vc);
        if (VoxelKitStats.Enabled) VoxelKitStats.TerrainRebuiltChunks += src.Count;
        if (VoxelKitStats.Enabled) { VoxelKitStats.TerrainRebuildsByLod[Lod]++; VoxelKitStats.TerrainVertsByLod[Lod] += vc; }
        return _shaderAo;
    }

    private Transform3D RegionTransform(Region r)
        => ChunkTransform(new Int3(r.Key.X * RegionSize, r.Key.Y * RegionSize, r.Key.Z * RegionSize), _xf, _voxelSize, Lod, _origin);

    /// <summary>Test hook (perf harness): when not null, the hash of the last surface uploaded for every region through
    /// the direct encoding. Used to prove that two builds of the library upload the same bytes. Null in normal use.</summary>
    internal static Dictionary<Int3, ulong>? DebugHashes;

    /// <summary>Order-independent fold of <see cref="DebugHashes"/> (0 when the hook is off).</summary>
    internal static ulong DebugFinalHash()
    {
        ulong sum = 0;
        if (DebugHashes == null) return 0;
        foreach (var kv in DebugHashes)
        {
            ulong h = kv.Value ^ ((ulong)(uint)kv.Key.X * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)kv.Key.Y * 0xC2B2AE3D27D4EB4FUL) ^ ((ulong)(uint)kv.Key.Z * 0x165667B19E3779F9UL);
            sum += h * 0xFF51AFD7ED558CCDUL;
        }
        return sum;
    }

    private static ulong HashSurface(Godot.Collections.Dictionary s)
    {
        ulong h = 14695981039346656037UL;
        h = (h ^ (ulong)s["format"].AsInt64()) * 1099511628211UL;
        h = (h ^ (ulong)s["vertex_count"].AsInt32()) * 1099511628211UL;
        h = (h ^ (ulong)s["index_count"].AsInt32()) * 1099511628211UL;
        foreach (string key in new[] { "vertex_data", "attribute_data", "index_data" })
            foreach (byte b in s[key].AsByteArray()) h = (h ^ b) * 1099511628211UL;
        var a = s["aabb"].AsAabb();
        foreach (float f in new[] { a.Position.X, a.Position.Y, a.Position.Z, a.Size.X, a.Size.Y, a.Size.Z })
            h = (h ^ BitConverter.SingleToUInt32Bits(f)) * 1099511628211UL;
        return h;
    }

    private void FreeRids(Region r)
    {
        long tf = T();
        try { FreeRidsCore(r); }
        finally { Acc(ref VoxelKitStats.SrvFreeTicks, tf); VoxelKitStats.SrvFrees++; }
    }

    private void FreeRidsCore(Region r)
    {
        if (r.Hot != null) { foreach (var h in r.Hot.Values) FreeHot(h); r.Hot = null; _hotRegions.Remove(r); }
        if (r.Instance.IsValid) { RenderingServer.FreeRid(r.Instance); InstanceDelta(-1); }
        if (r.Mesh.IsValid) RenderingServer.FreeRid(r.Mesh);
        if (r.AoLayer >= 0) { _pages[r.AoPage].Free.Push(r.AoLayer); r.AoPage = r.AoLayer = -1; }
        r.Instance = default;
        r.Mesh = default;
    }

    /// <summary>Shader-AO mode: writes the occupancy of every chunk of the region into its texture (layout in the
    /// class summary) and creates the texture and the region's material on first use.</summary>
    private void UpdateAo(Region r, bool hash)
    {
        const int pad = MeshData.OccupancyPad, rb = MeshData.OccupancyRowBytes;
        int n = RegionSize;
        int width = rb * n * pad * n, height = pad * n;
        // grow-only: renderers of different region sizes (streaming levels) share it, and a size change must not reallocate (large object heap)
        if (_aoScratch == null || _aoScratch.Length < width * height) _aoScratch = new byte[width * height];
        var buf = _aoScratch;
        long tfill = T();
        buf.AsSpan(0, width * height).Clear();
        AoCopy(r.Chunks, buf, width);
        if (r.Hot != null) AoCopy(r.Hot.Keys, buf, width);
        Acc(ref VoxelKitStats.AoFillTicks, tfill);

        if (hash && DebugHashes != null)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < width * height; i++) h = (h ^ buf[i]) * 1099511628211UL;
            DebugHashes.TryGetValue(r.Key, out ulong prev);
            DebugHashes[r.Key] = prev ^ h;
        }
        UploadAoImage(r, buf, width, height);
    }

    private void AoCopy(List<ChunkMeshCopy> chunks, byte[] buf, int width)
    {
        for (int i = 0; i < chunks.Count; i++) AoCopyOne(chunks[i], buf, width);
    }

    private void AoCopy(Dictionary<ChunkMeshCopy, HotChunk>.KeyCollection chunks, byte[] buf, int width)
    {
        foreach (var c in chunks) AoCopyOne(c, buf, width);
    }

    /// <summary>Writes one chunk's occupancy rows into the region texture buffer (5 bytes per row, 34 x 34 rows).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void AoCopyOne(ChunkMeshCopy c, byte[] buf, int width)
    {
        const int pad = MeshData.OccupancyPad, rb = MeshData.OccupancyRowBytes, cs = VoxelVolume.ChunkSize;
        byte[]? occ = c.Occupancy;
        if (occ == null) return;
        int n = RegionSize;
        int sx = c.Ox / cs, sy = c.Oy / cs, sz = c.Oz / cs;
        // bounds once: the last row written ends at ((sy * pad + pad - 1) * width + (sz * pad + pad - 1) * rb * n + sx * rb + rb)
        if (occ.Length < MeshData.OccupancyBytes || buf.Length < (sy * pad + pad - 1) * width + (sz * pad + pad - 1) * rb * n + sx * rb + rb)
            throw new InvalidOperationException("occupancy layout mismatch");
        ref byte src0 = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(occ);
        ref byte dst0 = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(buf);
        for (int pz = 0; pz < pad; pz++)
        {
            int col = (sz * pad + pz) * rb * n + sx * rb;
            int s = pz * pad * rb;
            for (int py = 0; py < pad; py++, s += rb)
            {
                ref byte d = ref System.Runtime.CompilerServices.Unsafe.Add(ref dst0, (sy * pad + py) * width + col);
                ref byte sr = ref System.Runtime.CompilerServices.Unsafe.Add(ref src0, s);
                System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref d, System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref sr));
                System.Runtime.CompilerServices.Unsafe.Add(ref d, 4) = System.Runtime.CompilerServices.Unsafe.Add(ref sr, 4);
            }
        }
    }

    private void UploadAoImage(Region r, byte[] buf, int width, int height)
    {
        // One image object for all regions: SetData replaces its contents (the server copies them), so a rebuild does not
        // allocate a managed Image. The span overload makes the one native copy the API needs.
        var image = _aoImage;
        long tt = T();
        if (image == null || !GodotObject.IsInstanceValid(image)) _aoImage = image = new Image();
        image.SetData(width, height, false, Image.Format.R8, buf.AsSpan(0, width * height));
        if (r.AoLayer < 0) AllocLayer(r, width, height);
        RenderingServer.Texture2DUpdate(_pages[r.AoPage].Texture, image, r.AoLayer);
        Acc(ref VoxelKitStats.SrvTexTicks, tt);
        VoxelKitStats.SrvTexUpdates++; VoxelKitStats.TerrainAoWrites++;
    }

    private int AoLayerBytes => MeshData.OccupancyRowBytes * RegionSize * MeshData.OccupancyPad * RegionSize * MeshData.OccupancyPad * RegionSize;

    /// <summary>Gives the region a layer of the first page that has one, growing a page (geometrically) or adding a page.</summary>
    private void AllocLayer(Region r, int width, int height)
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            var p = _pages[i];
            if (p.Free.Count > 0) { r.AoLayer = p.Free.Pop(); r.AoPage = i; return; }
            if (p.Next >= p.Capacity)
            {
                if (p.Capacity >= AoPageMaxLayers) continue;
                GrowPage(i, width, height);
            }
            r.AoLayer = p.Next++;
            r.AoPage = i;
            return;
        }
        // First page: about 8 MB of layers to start with, at least 2 and at most 32.
        int cap = Math.Clamp(8 * 1024 * 1024 / Math.Max(1, width * height), 2, 32);
        _pages.Add(NewPage(cap, width, height));
        var np = _pages[^1];
        r.AoLayer = np.Next++;
        r.AoPage = _pages.Count - 1;
    }

    private AoPage NewPage(int capacity, int width, int height)
    {
        var p = new AoPage { Capacity = capacity };
        p.Texture = CreateArray(capacity, width, height, null);
        p.Material = RenderingServer.MaterialCreate();
        RenderingServer.MaterialSetShader(p.Material, (_compact != null ? _compactAoArrayShader! : _aoArrayShader!).GetRid());
        if (_compact != null) ConfigureCompact(p.Material);
        RenderingServer.MaterialSetParam(p.Material, OccupancyParam, p.Texture);
        // Same look as every other voxel mesh: take the shared material's tuning uniforms (kept in sync every frame).
        var shared = Conversions.SharedMaterial;
        for (int i = 0; i < SharedParams.Length; i++)
        {
            var value = shared.GetShaderParameter(SharedParams[i]);
            if (value.VariantType != Variant.Type.Nil) { RenderingServer.MaterialSetParam(p.Material, SharedParams[i], value); _lastShared[i] = (float)value.AsDouble(); }
        }
        return p;
    }

    /// <summary>Texture array of <paramref name="capacity"/> layers; the layers of <paramref name="owners"/> (layer to region)
    /// are filled from the regions' CPU copies, the rest are empty.</summary>
    private Rid CreateArray(int capacity, int width, int height, Region?[]? owners)
    {
        var blank = Image.CreateEmpty(width, height, false, Image.Format.R8);
        var layers = new Godot.Collections.Array<Image>();
        var buf = new byte[width * height];
        for (int l = 0; l < capacity; l++)
        {
            var owner = owners != null && l < owners.Length ? owners[l] : null;
            if (owner == null) { layers.Add(blank); continue; }
            buf.AsSpan(0, width * height).Clear();
            AoCopy(owner.Chunks, buf, width);
            if (owner.Hot != null) AoCopy(owner.Hot.Keys, buf, width);
            layers.Add(Image.CreateFromData(width, height, false, Image.Format.R8, buf));
        }
        return RenderingServer.Texture2DLayeredCreate(layers, RenderingServer.TextureLayeredType.Layered2DArray);
    }

    /// <summary>Doubles a page's layer count (at most <see cref="AoPageMaxLayers"/>): a new array is created from the
    /// regions' CPU copies, the material is pointed at it and the old one is freed.</summary>
    private void GrowPage(int index, int width, int height)
    {
        long t0 = Stopwatch.GetTimestamp();
        var p = _pages[index];
        int cap = Math.Min(AoPageMaxLayers, p.Capacity * 2);
        var owners = new Region?[p.Capacity];
        foreach (var rg in _regions.Values)
            if (rg.AoPage == index && rg.AoLayer >= 0 && rg.AoLayer < owners.Length) owners[rg.AoLayer] = rg;
        var old = p.Texture;
        p.Texture = CreateArray(cap, width, height, owners);
        p.Capacity = cap;
        RenderingServer.MaterialSetParam(p.Material, OccupancyParam, p.Texture);
        _ovr?.SetParam(index, OccupancyParam, p.Texture);
        RenderingServer.FreeRid(old);
        DebugAoGrowths++;
        DebugAoGrowMs += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    /// <summary>Compact vertex mode: the material of a world without shader AO (shared by every region).</summary>
    private Rid MakeCompactMaterial(Shader shader)
    {
        var m = RenderingServer.MaterialCreate();
        RenderingServer.MaterialSetShader(m, shader.GetRid());
        ConfigureCompact(m);
        var shared = Conversions.SharedMaterial;
        for (int i = 0; i < SharedParams.Length; i++)
        {
            var value = shared.GetShaderParameter(SharedParams[i]);
            if (value.VariantType != Variant.Type.Nil) { RenderingServer.MaterialSetParam(m, SharedParams[i], value); _lastShared[i] = (float)value.AsDouble(); }
        }
        return m;
    }

    /// <summary>Compact vertex mode: the palette texture and voxel edge a material's shader reads.</summary>
    private void ConfigureCompact(Rid material)
    {
        RenderingServer.MaterialSetParam(material, PaletteParam, _compact!.Texture);
        RenderingServer.MaterialSetParam(material, VoxelSizeParam, _voxelSize);
        _axisNormals ??= RegionSurface.DecodedAxisNormals(_voxelSize) ?? ExactAxes;
        RenderingServer.MaterialSetParam(material, AxisNormalParam, Variant.From(_axisNormals));
    }

    // ------------------------------------------------------------------ user-hidden chunks (VoxelWorld.SetChunkVisible)

    /// <summary>Chunks the user hid (null or empty = none). A hidden chunk's geometry is left out of its region surface (so it neither
    /// draws nor casts a shadow) and a hot chunk's instance is switched off; the CPU copy, the occupancy (neighbours' AO) and collision are
    /// untouched. Survives re-meshes, hot promotion/merge and region rebuilds because it is a set of coordinates, not a flag of an object.</summary>
    private HashSet<Int3>? _hidden;

    /// <summary>Chunks hidden now.</summary>
    internal int HiddenCount => _hidden?.Count ?? 0;

    internal bool IsChunkHidden(Int3 chunk) => _hidden != null && _hidden.Contains(chunk);

    private bool IsHidden(Region r, ChunkMeshCopy c) => _hidden != null && _hidden.Count > 0 && _hidden.Contains(ChunkOf(r, c));

    /// <summary>The chunks that make up the region surface: all cold chunks, minus the hidden ones. The cold list itself when nothing is hidden.</summary>
    private List<ChunkMeshCopy> DrawnChunks(Region r)
    {
        if (_hidden == null || _hidden.Count == 0) return r.Chunks;
        List<ChunkMeshCopy>? list = null;
        for (int i = 0; i < r.Chunks.Count; i++)
        {
            if (!IsHidden(r, r.Chunks[i])) continue;
            list = new List<ChunkMeshCopy>(r.Chunks.Count);
            for (int j = 0; j < r.Chunks.Count; j++) if (!IsHidden(r, r.Chunks[j])) list.Add(r.Chunks[j]);
            break;
        }
        return list ?? r.Chunks;
    }

    /// <summary>Hides or shows a chunk (it need not have a mesh yet). Reaches the server in the next pre-draw, in the same frame whatever the budget.</summary>
    internal void SetChunkHidden(Int3 chunk, bool hidden)
    {
        _hidden ??= new();
        if (hidden ? !_hidden.Add(chunk) : !_hidden.Remove(chunk)) return;
        if (!_chunks.TryGetValue(chunk, out var copy)) return;
        var region = _regions[RegionOf(chunk)];
        BeginBatch();
        if (region.Hot != null && region.Hot.TryGetValue(copy, out var hot))
        {
            if (hot.Instance.IsValid) RenderingServer.InstanceSetVisible(hot.Instance, _visible && !hidden && !(DebugCullHide && hot.Culled));
        }
        else
        {
            region.ColdDirty = true;
            MarkDirty(region);
        }
        EndBatch();
    }

    // ------------------------------------------------------------------ material override (VoxelWorld.MaterialOverride)

    private ChunkMaterialOverride? _ovr;
    private bool _ovrWarned;

    /// <summary>Draws every region with <paramref name="material"/> instead of the stock material (null = stock, byte-identical to never having set
    /// one). Applied to existing instances at once. A shader material whose shader declares <c>ao_occupancy</c> only makes sense on a
    /// shader-AO renderer, and one without <c>voxel_palette</c> not on a compact one: such a combination is not applied (a warning says why).</summary>
    internal void SetMaterialOverride(Material? material)
    {
        _ovr?.Dispose();
        _ovr = null;
        if (material != null && GodotObject.IsInstanceValid(material))
        {
            var o = new ChunkMaterialOverride(material);
            if (Accepts(o)) _ovr = o; else o.Dispose();
        }
        _ovrSource = material;
        foreach (var r in _regions.Values)
        {
            if (r.Instance.IsValid) ApplyOverride(r.Instance, r);
            if (r.Hot != null)
                foreach (var h in r.Hot.Values)
                    if (h.Instance.IsValid) ApplyOverride(h.Instance, r);
        }
        _ovrApplied = _ovr != null;
    }

    private Material? _ovrSource;

    private bool Accepts(ChunkMaterialOverride o)
    {
        string? problem = null;
        if (_compact != null && !(o.IsDerived && o.HasPalette)) problem = "the world uses CompactVertices, so the material needs a ShaderMaterial whose shader declares voxel_palette (include voxel.gdshaderinc with VOXEL_COMPACT)";
        else if (!_shaderAo && o.HasOccupancy) problem = "its shader declares ao_occupancy (shader AO) but this renderer meshes with baked AO (ShaderAo off, or a LOD level above ShaderAoMaxLevel)";
        if (problem != null)
        {
            if (!_ovrWarned) GD.PushWarning($"VoxelKit: MaterialOverride not applied on LOD {Lod}: {problem}.");
            _ovrWarned = true;
            return false;
        }
        if (_shaderAo && o.IsDerived && !o.HasOccupancy && !_ovrWarned)
        {
            _ovrWarned = true;
            GD.PushWarning("VoxelKit: MaterialOverride shader declares no ao_occupancy: this world uses shader AO, so ambient occlusion will not show (include voxel.gdshaderinc with VOXEL_SHADER_AO_ARRAY, or set ShaderAo = false).");
        }
        return true;
    }

    private void ApplyOverride(Rid instance, Region r)
    {
        if (_ovr == null) { if (_ovrApplied) RenderingServer.InstanceGeometrySetMaterialOverride(instance, default); return; }
        int slot = _shaderAo ? r.AoPage : 0;
        if (slot < 0) return;
        RenderingServer.InstanceGeometrySetMaterialOverride(instance, _ovr.Get(slot, rid => ConfigureOverride(rid, slot)));
        _ovrApplied = true;
    }

    private bool _ovrApplied;

    private void ConfigureOverride(Rid rid, int slot)
    {
        var o = _ovr!;
        if (_shaderAo && o.HasOccupancy) RenderingServer.MaterialSetParam(rid, OccupancyParam, _pages[slot].Texture);
        if (_compact != null)
        {
            RenderingServer.MaterialSetParam(rid, PaletteParam, _compact.Texture);
            _axisNormals ??= RegionSurface.DecodedAxisNormals(_voxelSize) ?? ExactAxes;
            RenderingServer.MaterialSetParam(rid, VoxelSizeParam, _voxelSize);
            RenderingServer.MaterialSetParam(rid, AxisNormalParam, Variant.From(_axisNormals));
        }
    }

    /// <summary>Per frame: mirrors parameter changes of the user's shader material; re-derives when it was freed or got another shader.</summary>
    private void SyncOverride()
    {
        if (!_ovr!.IsCurrent) { SetMaterialOverride(_ovrSource != null && GodotObject.IsInstanceValid(_ovrSource) ? _ovrSource : null); return; }
        _ovr.Sync();
    }

    /// <summary>Copies changes of <see cref="Conversions.SharedMaterial"/>'s tuning uniforms to every page material.</summary>
    private void SyncSharedParams()
    {
        var shared = Conversions.SharedMaterial;
        for (int i = 0; i < SharedParams.Length; i++)
        {
            var value = shared.GetShaderParameter(SharedParams[i]);
            if (value.VariantType == Variant.Type.Nil) continue;
            float f = (float)value.AsDouble();
            // Change detection against the last value pushed (copied from the same double), not a tolerance comparison.
#pragma warning disable S1244
            if (f == _lastShared[i]) continue;
#pragma warning restore S1244
            _lastShared[i] = f;
            foreach (var p in _pages) RenderingServer.MaterialSetParam(p.Material, SharedParams[i], value);
            if (_compactMaterial.IsValid) RenderingServer.MaterialSetParam(_compactMaterial, SharedParams[i], value);
        }
    }

    // ------------------------------------------------------------------ measurement

    /// <summary>Region re-upload counters, printed once when the load phase ends while
    /// <see cref="VoxelKitStats.Enabled"/> is on. Each counter is a plain add; nothing allocates.</summary>
    private static class RegionStats
    {
        private static long _rebuilds, _verts, _ticks, _frames, _maxTicks;
        public static long EncodeTicks;

        public static void Rebuilt(int vc) { _rebuilds++; _verts += vc; VoxelKitStats.TerrainRebuilds++; VoxelKitStats.TerrainRebuiltVerts += vc; }

        public static void Frame(int rebuilt, long ticks, bool loading)
        {
            _ticks += ticks;
            _frames++;
            if (ticks > _maxTicks) _maxTicks = ticks;
        }

        public static void EndLoad(ChunkRenderer r)
        {
            if (VoxelKitStats.Enabled)
            {
                double ms = _ticks * 1000.0 / Stopwatch.Frequency;
                GD.Print($"  REGIONS | load done: {r._chunks.Count} chunks in {r._regions.Count} regions of {r.RegionSize}^3 | rebuilds {_rebuilds} ({_verts} vertices) in {_frames} frames, {ms:0} ms total, {(_rebuilds > 0 ? ms / _rebuilds : 0):0.000} ms each (encoding {EncodeTicks * 1000.0 / Stopwatch.Frequency:0} ms of it), max {_maxTicks * 1000.0 / Stopwatch.Frequency:0.00} ms in one frame | direct encoding {RegionSurface.FastPath}");
            }
            _rebuilds = _verts = _ticks = _frames = _maxTicks = EncodeTicks = 0;
        }
    }
}
