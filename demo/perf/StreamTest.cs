using System.Diagnostics;
using System.Globalization;
using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// Streaming terrain harness (<c>--scene=stream</c> of the perf scene, see docs/streaming.md "Harness"): a <see cref="VoxelTerrain"/>
/// over the demo heightmap; waits for the initial detail, then flies a camera 6 m above the ground along a straight path
/// (speed, 0, 0.3 speed) for N seconds and prints frame time (avg, p99, max), the main-thread cost of the residency update, of
/// applying events and of building colliders, resident and displayed chunks per level, holes (sampled ground points that no level
/// shows although the layout wants them), and GC counts. User args: --speed=50 --seconds=30 --ao=0|1 --occlusion=1 --compact=1 --screenshot=path.
/// </summary>
public partial class StreamTest : Node3D
{
    private float _speed = 50f, _seconds = 30f;
    private bool _adaptive, _closed = true;
    private double _frameBudget;
    private float _adaptiveSeconds = 1.5f;
    private bool _ao = true, _occ, _compact, _seams = true, _coarseAo = true;
    private long _meshes0, _seamChanges0;
    private string? _shot;
    private VoxelTerrain _terrain = null!;
    private Camera3D _cam = null!;
    private HeightmapGenerator _gen = null!;
    private Vector3 _pos;
    private int _frame, _lastFinest, _levelSwitches, _finestAtEnd;
    private long _lastTs, _startTs, _flightStartTs;
    private bool _loaded, _flying, _done;
    private double _timeToDetail;
    private double _flown;
    private readonly List<double> _frameMs = new(), _resMs = new(), _evMs = new(), _colMs = new(), _totMs = new();
    private long _pRes, _pEv, _pCol, _pTot;
    private int _gc0, _gc1, _gc2;
    private long _alloc0;
    private int _probes, _holes, _probeSets;
    private readonly Dictionary<string, int> _holeKinds = new();
    private int _shotStep;
    private bool _trace, _self, _profile;
    private int _coarseShift = 1;
    private bool _allocTypes;
    private readonly Dictionary<string, float> _opts = new();
    private int _warmGc0 = -1, _warmGc2, _warmEnd0, _warmEnd2;
    private long _warmAlloc, _warmAllocEnd;
    private StreamAllocListener? _typeListener;
    private readonly List<double> _nodeMs = new(), _atomMs = new(), _preMs = new();
    private readonly List<double>[] _phaseMs = Enumerable.Range(0, (int)ResidencyPhase.Count).Select(_ => new List<double>()).ToArray();
    private long _pPre, _pAtom;
    private long _mainAlloc0;
    private bool _settling;
    private long _settleStartTs;
    private int[] _initialDisplayed = [];
    private double[] _fillSecs = [];
    private readonly List<double[]> _coverage = new();
    private int _settleFrames;
    private int _selfStep;
    private Vector3 _selfPoint;
    private string _selfPath = "";

    // ---- root-cause trace (docs/streaming-rootcause.md): one row of counters per flight frame, written as CSV with --csv=path ----
    private string? _csv;
    private readonly HashSet<string> _exps = new();
    private readonly List<(string Name, Func<double> Get, bool Cumulative)> _cols = new();
    private double[] _colPrev = [];
    private readonly List<double[]> _rows = new();
    private long _drawTicks;
    private long _lastPreEndSeen;

    /// <summary>--exp=a,b: measurement switches. strictaabb = bounds check as before the flat-region fix; slowpath = array upload path from the
    /// first rebuild on; noevict / faceonly = skip re-meshes caused only by an evicted neighbour / by edge and corner neighbours.</summary>
    private void ApplyExperiments()
    {
        RegionSurface.DebugStrictAabb = _exps.Contains("strictaabb");
        RegionSurface.DebugArrayPathOnly = _exps.Contains("slowpath");
        RegionSurface.DebugShadowCopy = _exps.Contains("shadowcopy");
        ResidencyManager.ExpNoEvictRemesh = _exps.Contains("noevict");
        ResidencyManager.ExpFaceOnlyRemesh = _exps.Contains("faceonly");
        ResidencyManager.ExpEvictCap = 0;
        foreach (var e in _exps) if (e.StartsWith("evictcap")) ResidencyManager.ExpEvictCap = int.Parse(e[8..]);
        ChunkColliders.DebugSpaceLast = _exps.Contains("spacelast");
        if (_exps.Count > 0) GD.Print($"PERF | stream experiments: {string.Join(",", _exps)}");
    }

    private void OnPostDraw()
    {
        long pre = VoxelKitStats.LastPreDrawEndTs;
        if (pre == 0 || pre == _lastPreEndSeen) return;
        _lastPreEndSeen = pre;
        _drawTicks += Stopwatch.GetTimestamp() - pre;
    }

    private void SetupTrace()
    {
        void C(string n, Func<double> g) => _cols.Add((n, g, true));
        void A(string n, Func<double> g) => _cols.Add((n, g, false));
        static double Ms(long t) => VoxelKitStats.Ms(t);
        var rm = _terrain.Residency!;
        C("res_ms", () => Ms(VoxelKitStats.TerrainResidencyTicks));
        C("ev_ms", () => Ms(VoxelKitStats.TerrainEventTicks));
        C("col_ms", () => Ms(VoxelKitStats.TerrainColliderTicks));
        C("proc_ms", () => Ms(VoxelKitStats.TerrainTicks));
        C("pre_ms", () => Ms(VoxelKitStats.TerrainPreDrawTicks));
        C("atom_ms", () => Ms(VoxelKitStats.TerrainAtomicTicks));
        C("draw_ms", () => Ms(_drawTicks));
        C("gcpause_ms", () => GC.GetTotalPauseDuration().TotalMilliseconds);
        C("gc0", () => GC.CollectionCount(0));
        C("gc2", () => GC.CollectionCount(2));
        C("alloc_kb", () => GC.GetAllocatedBytesForCurrentThread() / 1024.0);
        A("recentre", () => rm.DebugRecentreMask);
        A("events", () => rm.Events.Count);
        C("shows", () => VoxelKitStats.TerrainShows);
        C("shows_new", () => VoxelKitStats.TerrainShowsNew);
        C("show_new_verts", () => VoxelKitStats.TerrainShowNewVerts);
        C("hides", () => VoxelKitStats.TerrainHides);
        C("show_verts", () => VoxelKitStats.TerrainShowVerts);
        C("copy_ms", () => Ms(VoxelKitStats.ArraysTicks));
        C("same_geo", () => VoxelKitStats.TerrainSameGeometry);
        C("ao_only", () => VoxelKitStats.TerrainAoOnly);
        C("rebuilds", () => VoxelKitStats.TerrainRebuilds);
        C("rebuilt_chunks", () => VoxelKitStats.TerrainRebuiltChunks);
        C("rebuilt_verts", () => VoxelKitStats.TerrainRebuiltVerts);
        C("encode_ms", () => Ms(VoxelKitStats.TerrainEncodeTicks));
        C("variant_ms", () => Ms(VoxelKitStats.SurfaceVariantTicks));
        C("ao_ms", () => Ms(VoxelKitStats.TerrainAoTicks));
        C("aofill_ms", () => Ms(VoxelKitStats.AoFillTicks));
        C("srv_tex_ms", () => Ms(VoxelKitStats.SrvTexTicks));
        C("srv_clear_ms", () => Ms(VoxelKitStats.SrvMeshClearTicks));
        C("srv_add_ms", () => Ms(VoxelKitStats.SrvMeshAddTicks));
        C("srv_misc_ms", () => Ms(VoxelKitStats.SrvMeshMiscTicks));
        C("srv_inst_ms", () => Ms(VoxelKitStats.SrvInstTicks));
        C("srv_free_ms", () => Ms(VoxelKitStats.SrvFreeTicks));
        C("mesh_adds", () => VoxelKitStats.SrvMeshAdds);
        C("slow_adds", () => VoxelKitStats.SrvSlowPathAdds);
        C("tex_updates", () => VoxelKitStats.SrvTexUpdates);
        C("creates", () => VoxelKitStats.SrvCreates);
        C("frees", () => VoxelKitStats.SrvFrees);
        C("colliders", () => VoxelKitStats.Colliders);
        C("col_shape_ms", () => Ms(VoxelKitStats.ColliderShapeTicks));
        C("col_skipped", () => VoxelKitStats.ColliderSkipped);
        A("col_pending", () => _terrain.PendingChunks);
        C("installs", () => rm.DebugInstalls);
        C("uniform_installs", () => rm.DebugUniformInstalls);
        C("evictions", () => rm.DebugEvictions);
        C("mesh_requests", () => rm.DebugMeshRequests);
        C("acc_first", () => rm.AcceptedFirst);
        C("acc_repl_pending", () => rm.AcceptedReplacedPending);
        C("acc_repl_displayed", () => rm.AcceptedReplacedDisplayed);
        C("acc_unwanted", () => rm.AcceptedUnwanted);
        C("seam_changes", () => rm.SeamMaskChanges);
        if (_profile)
            for (int i = 0; i < (int)ResidencyPhase.Count; i++)
            {
                int k = i;
                A("ph_" + (ResidencyPhase)i, () => Ms(rm.PhaseTicks[k]));
            }
        _colPrev = new double[_cols.Count];
        for (int i = 0; i < _cols.Count; i++) _colPrev[i] = _cols[i].Get();
    }

    private void TraceRow(double frameMs)
    {
        var row = new double[_cols.Count + 1];
        row[0] = frameMs;
        for (int i = 0; i < _cols.Count; i++)
        {
            double v = _cols[i].Get();
            row[i + 1] = _cols[i].Cumulative ? v - _colPrev[i] : v;
            _colPrev[i] = v;
        }
        _rows.Add(row);
    }

    private void WriteTrace()
    {
        if (_csv == null || _rows.Count == 0) return;
        var sb = new System.Text.StringBuilder();
        sb.Append("frame_ms");
        foreach (var c in _cols) sb.Append(',').Append(c.Name);
        sb.Append('\n');
        foreach (var r in _rows)
        {
            for (int i = 0; i < r.Length; i++) { if (i > 0) sb.Append(','); sb.Append(r[i].ToString("0.####", CultureInfo.InvariantCulture)); }
            sb.Append('\n');
        }
        File.WriteAllText(_csv, sb.ToString());
        GD.Print($"PERF | stream trace: {_rows.Count} rows, {_cols.Count + 1} columns to {_csv}");
    }

    private string RemeshWhyLine()
    {
        var rm = _terrain.Residency;
        if (rm == null) return "";
        static string Bits(int w)
        {
            var p = new List<string>();
            if ((w & 1) != 0) p.Add("self");
            if ((w & 2) != 0) p.Add("faceInstall");
            if ((w & 32) != 0) p.Add("diagInstall");
            if ((w & 4) != 0) p.Add("faceEvict");
            if ((w & 64) != 0) p.Add("diagEvict");
            if ((w & 8) != 0) p.Add("seam");
            if ((w & 16) != 0) p.Add("edit");
            return p.Count == 0 ? "none" : string.Join("+", p);
        }
        var parts = Enumerable.Range(0, 128).Where(w => rm.DebugRemeshWhy[w] > 0).OrderByDescending(w => rm.DebugRemeshWhy[w])
            .Select(w => $"{Bits(w)} {rm.DebugRemeshWhy[w]} ({rm.DebugRemeshWhyDisplayed[w]} displayed)");
        var res = Enumerable.Range(0, 128).Where(w => rm.DebugRemeshResult[w] > 0).OrderByDescending(w => rm.DebugRemeshResult[w])
            .Select(w => $"{Bits(w)} {rm.DebugRemeshResult[w]} (same {rm.DebugRemeshSame[w]}, empty {rm.DebugRemeshEmpty[w]})");
        return "PERF | stream re-mesh requests of already meshed chunks by cause (flight): " + string.Join("; ", parts)
            + "\nPERF | stream re-mesh results by cause (flight; same = identical geometry hash, empty = no faces before and after): " + string.Join("; ", res);
    }

    public override void _Ready()
    {
        foreach (var a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--speed=")) _speed = float.Parse(a[8..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--seconds=")) _seconds = float.Parse(a[10..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--adaptive=")) { _adaptive = a[11..] != "0"; if (_adaptive && float.TryParse(a[11..], NumberStyles.Float, CultureInfo.InvariantCulture, out var T) && T > 1) _adaptiveSeconds = T; }
            else if (a.StartsWith("--frame-budget=")) _frameBudget = double.Parse(a[15..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--closed=")) _closed = a[9..] != "0";
            else if (a.StartsWith("--ao=")) _ao = a[5..] != "0";
            else if (a.StartsWith("--occlusion=")) _occ = a[12..] == "1";
            else if (a == "--compact=1") _compact = true;
            else if (a.StartsWith("--seams=")) _seams = a[8..] != "0";
            else if (a == "--trace") _trace = true;
            else if (a == "--profile") _profile = true;
            else if (a == "--alloc-types") _allocTypes = true;
            else if (a == "--gc-lowlat") System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
            else if (a.StartsWith("--opt=")) { var kv = a[6..].Split('='); _opts[kv[0]] = float.Parse(kv[1], CultureInfo.InvariantCulture); }
            else if (a.StartsWith("--coarse-ao=")) _coarseAo = a[12..] != "0";
            else if (a.StartsWith("--coarse-shift=")) _coarseShift = int.Parse(a[15..]);
            else if (a == "--selftest") _self = true;
            else if (a.StartsWith("--screenshot=")) _shot = a[13..];
            else if (a.StartsWith("--csv=")) _csv = a[6..];
            else if (a.StartsWith("--exp=")) foreach (var e in a[6..].Split(',')) _exps.Add(e);
        }
        ApplyExperiments();
        VoxelKitStats.Enabled = true;
        if (_profile) { VoxelTerrain.DebugProfilePhases = true; StreamingAllocProbe.Enabled = true; }
        if (_allocTypes) _typeListener = new StreamAllocListener();
        _gen = TerrainWorld.CreateGenerator();
        _selfPath = $"user://voxelkit_selftest_{Stopwatch.GetTimestamp()}";
        _terrain = new VoxelTerrain { Name = "VoxelTerrain", ShaderAo = _ao, OcclusionCulling = _occ, CompactVertices = _compact, LodSeams = _seams, CoarseRegionShift = _coarseShift, CoarseShaderAo = _coarseAo, SavePath = _self ? _selfPath : null, AdaptiveDetail = _adaptive, ClosedChunks = _closed, FrameBudgetMs = _frameBudget, AdaptiveDetailSeconds = _adaptiveSeconds };
        AddChild(_terrain);
        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-45, -35, 0), ShadowEnabled = true, DirectionalShadowMaxDistance = 150f });
        AddChild(new WorldEnvironment
        {
            Environment = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Color,
                BackgroundColor = new Color(0.55f, 0.7f, 0.9f),
                AmbientLightSource = Godot.Environment.AmbientSource.Color,
                AmbientLightColor = new Color(0.8f, 0.85f, 1f),
                AmbientLightEnergy = 0.6f,
            },
        });
        _pos = new Vector3(0, TerrainWorld.GroundY(_gen, 0, 0) + 6f, 0);
        _cam = new Camera3D { Position = _pos, Near = 0.2f, Far = 12000f };
        AddChild(_cam);
        _cam.LookAt(_pos + new Vector3(1, -0.1f, 0.3f));
        _terrain.InitialDetailLoaded += OnLoaded;
        _startTs = Stopwatch.GetTimestamp();
        _terrain.Start(_gen, TerrainWorld.CreatePalette(), TerrainWorld.VoxelSize, _opts.Count > 0 ? MakeOptions() : null);
        GD.Print($"PERF | stream: speed {_speed} m/s, {_seconds} s, ao={_ao} occlusion={_occ} compact={_compact} adaptive={_adaptive}{(_adaptive ? $" ({_adaptiveSeconds} s)" : "")}");
    }

    private void OnLoaded()
    {
        _loaded = true;
        _timeToDetail = Stopwatch.GetElapsedTime(_startTs).TotalMilliseconds;
        var st = _terrain.GetStreamStats()!;
        _initialDisplayed = (int[])st.Displayed.Clone();
        _fillSecs = new double[_initialDisplayed.Length];
        Array.Fill(_fillSecs, -1.0);
        GD.Print($"PERF | stream: initial detail in {_timeToDetail:0} ms, resident {string.Join("/", st.Resident)} displayed {string.Join("/", st.Displayed)} colliders {_terrain.ColliderCount}");
    }

    public override void _Process(double delta)
    {
        long now = Stopwatch.GetTimestamp();
        double frameMs = _lastTs == 0 ? 0 : (now - _lastTs) * 1000.0 / Stopwatch.Frequency;
        _lastTs = now;
        _frame++;
        if (_done) return;
        if (!_loaded && _frame % 60 == 0 && _trace && _terrain.GetStreamStats() is { } ls) GD.Print($"PERF | stream load f{_frame} resident {ls.Resident.Sum()} displayed {ls.Displayed.Sum()} requested {ls.Requested} generating {ls.Generating} meshing {ls.MeshPending} wts {ls.WaitingToShow} wn {ls.WaitingForNeighbours} colliders pending {_terrain.PendingChunks}");
        if (!_loaded) { if (Stopwatch.GetElapsedTime(_startTs).TotalSeconds > 120) { GD.Print("PERF | stream: initial detail not reached in 120 s"); Finish(); } return; }
        if (_self) { SelfTest(); return; }
        if (_settling) { SettleStep(); return; }
        if (!_flying)
        {
            if (_shot != null && _shotStep < 2)
            {
                if (_shotStep == 0) { _frame = 0; _shotStep = 1; return; }
                if (_frame < 30) return;
                Shot("still");
                _shotStep = 2;
            }
            _flying = true;
            _flightStartTs = now;
            _gc0 = GC.CollectionCount(0); _gc1 = GC.CollectionCount(1); _gc2 = GC.CollectionCount(2);
            _alloc0 = GC.GetTotalAllocatedBytes();
            _gcPause0 = GC.GetTotalPauseDuration().TotalMilliseconds;
            _mainAlloc0 = GC.GetAllocatedBytesForCurrentThread();
            if (_typeListener != null) lock (_typeListener.Bytes) { _typeListener.Bytes.Clear(); _typeListener.GcLog.Clear(); }
            StreamingAllocProbe.Reset();
            if (_terrain.Residency is { } rm0) { _meshes0 = rm0.GetStats().MeshesAccepted; _seamChanges0 = rm0.SeamMaskChanges; }
            VoxelKitStats.Reset();
            (_pRes, _pEv, _pCol, _pTot, _pPre, _pAtom) = (0, 0, 0, 0, 0, 0);
            if (_terrain.Residency is { } rmw) { Array.Clear(rmw.DebugRemeshWhy); Array.Clear(rmw.DebugRemeshWhyDisplayed); Array.Clear(rmw.DebugRemeshResult); Array.Clear(rmw.DebugRemeshSame); Array.Clear(rmw.DebugRemeshEmpty); }
            GD.Print($"PERF | stream flight start: direct encoding calibrated {RegionSurface.Calibrated} fast path {RegionSurface.FastPath}; compact calibrated {RegionSurfaceCompact.Calibrated} fast path {RegionSurfaceCompact.FastPath}");
            RenderingServer.Singleton.Connect(RenderingServer.SignalName.FramePostDraw, Callable.From(OnPostDraw));
            SetupTrace();
            return;
        }

        // fly (after this node's _Process the terrain, with a later priority, reads the camera)
        float dt = (float)delta;
        _pos += new Vector3(_speed, 0, _speed * 0.3f) * dt;
        _pos.Y = TerrainWorld.GroundY(_gen, _pos.X, _pos.Z) + 6f;
        _cam.Position = _pos;
        _flown += dt;

        if (_warmGc0 < 0 && _flown >= 10.0) { _warmGc0 = GC.CollectionCount(0); _warmGc2 = GC.CollectionCount(2); _warmAlloc = GC.GetTotalAllocatedBytes(); }
        if (_terrain.FinestLevel != _lastFinest) { _lastFinest = _terrain.FinestLevel; _levelSwitches++; }
        _frameMs.Add(frameMs);
        TraceRow(frameMs);
        _resMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainResidencyTicks - _pRes));
        _evMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainEventTicks - _pEv));
        _colMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainColliderTicks - _pCol));
        _totMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainTicks - _pTot));
        _pRes = VoxelKitStats.TerrainResidencyTicks; _pEv = VoxelKitStats.TerrainEventTicks; _pCol = VoxelKitStats.TerrainColliderTicks; _pTot = VoxelKitStats.TerrainTicks;
        _preMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainPreDrawTicks - _pPre));
        _atomMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainAtomicTicks - _pAtom));
        _nodeMs.Add(_totMs[^1] + _preMs[^1]);
        _gcFrame.Add(GC.CollectionCount(2) * 1000 + GC.CollectionCount(0));
        _pPre = VoxelKitStats.TerrainPreDrawTicks; _pAtom = VoxelKitStats.TerrainAtomicTicks;
        if (_profile && _terrain.Residency is { } rm)
        {
            var pt = rm.PhaseTicks;
            for (int i = 0; i < pt.Length; i++) _phaseMs[i].Add(VoxelKitStats.Ms(pt[i]));
        }
        if (_frame % 30 == 0 && _flown > _seconds * 0.5 && _terrain.GetStreamStats() is { } cs && _initialDisplayed.Length > 0)
        {
            var cov = new double[_initialDisplayed.Length];
            for (int i = 0; i < cov.Length; i++) cov[i] = Math.Min(1.0, cs.Displayed[i] / (double)Math.Max(1, _initialDisplayed[i]));
            _coverage.Add(cov);
        }
        if (_frame % 15 == 0) ProbeHoles();
        if (_shot != null && _shotStep == 2 && _flown > _seconds * 0.5) { Shot("flight"); _shotStep = 3; }
        if (_flown >= _seconds) BeginSettle();
    }

    /// <summary>--selftest: raycast, carve, collision, then stop/start with a save path and check the edit came back.</summary>
    private void SelfTest()
    {
        switch (_selfStep)
        {
            case 0:
            {
                var from = _cam.Position;
                bool hitOk = _terrain.RaycastVoxels(from, from + Vector3.Down * 30f, out var hit);
                GD.Print($"PERF | selftest raycast down: hit={hitOk} dist={hit.Distance:0.00} voxel={hit.Voxel} mat={hit.Material}; ground by generator {TerrainWorld.GroundY(_gen, from.X, from.Z):0.00} m, camera y {from.Y:0.00}");
                _selfPoint = hit.Point + Vector3.Down * 0.05f;
                bool before = _terrain.IsSolidAt(_selfPoint);
                var r = _terrain.Carve(_selfPoint, 0.5f, 200, false);
                bool after = _terrain.IsSolidAt(_selfPoint);
                GD.Print($"PERF | selftest carve: removed {r.Removed}, solid before {before} after {after}");
                var far = _terrain.Carve(new Vector3(5000, 100, 5000), 1f, 200, false);
                GD.Print($"PERF | selftest carve far away (not resident LOD 0): removed {far.Removed}");
                _selfStep = 1; _frame = 0;
                break;
            }
            case 1:
                if (_frame < 90) return;
                GD.Print($"PERF | selftest colliders {_terrain.ColliderCount}, collision faces near hit {_terrain.GetCollisionFaces(new Aabb(_selfPoint - Vector3.One, Vector3.One * 2)).Length / 3} triangles");
                var space = GetWorld3D().DirectSpaceState;
                var q = PhysicsRayQueryParameters3D.Create(_cam.Position, _selfPoint + Vector3.Down * 2f);
                var res = space.IntersectRay(q);
                GD.Print($"PERF | selftest physics ray: {(res.Count > 0 ? "hit at " + res["position"] + " collider is terrain " + ((res["collider"].AsGodotObject()) == _terrain) : "no hit")}");
                _terrain.Stop();
                _terrain.Start(_gen, TerrainWorld.CreatePalette(), TerrainWorld.VoxelSize, _opts.Count > 0 ? MakeOptions() : null);
                _selfStep = 2; _frame = 0;
                break;
            case 2:
                if (!_terrain.IsInitialDetailLoaded) return;
                GD.Print($"PERF | selftest after restart: solid at carved point {_terrain.IsSolidAt(_selfPoint)} (expected False: edit persisted)");
                _terrain.Stop();
                GetTree().Quit();
                _done = true;
                break;
        }
    }

    private int _gcE0, _gcE1, _gcE2;
    private long _allocE, _mainAllocE;
    private bool _flightEnded;
    private ResidencyStats? _stEnd;
    private string? _detailLine;
    private string? _levelLine, _whyLine, _fastLine, _serverLine;
    private double _gcPause0;
    private readonly List<int> _gcFrame = new();

    /// <summary>Ends the measured flight (freezes GC and allocation counts), then stops the camera and times how long each level takes to fill.</summary>
    private void BeginSettle()
    {
        _gcE0 = GC.CollectionCount(0) - _gc0; _gcE1 = GC.CollectionCount(1) - _gc1; _gcE2 = GC.CollectionCount(2) - _gc2;
        _allocE = GC.GetTotalAllocatedBytes() - _alloc0;
        _mainAllocE = GC.GetAllocatedBytesForCurrentThread() - _mainAlloc0;
        _flightEnded = true;
        _finestAtEnd = _terrain.FinestLevel;
        _warmEnd0 = GC.CollectionCount(0) - _warmGc0; _warmEnd2 = GC.CollectionCount(2) - _warmGc2; _warmAllocEnd = GC.GetTotalAllocatedBytes() - _warmAlloc;
        if (_typeListener != null) lock (_typeListener.Bytes) GD.Print("PERF | stream GCs (since flight start): " + string.Join(", ", _typeListener.GcLog));
        if (_typeListener != null) lock (_typeListener.Bytes) foreach (var kv in _typeListener.Bytes.OrderByDescending(k => k.Value).Take(14)) GD.Print($"PERF | stream alloc type {kv.Key,-60} {kv.Value / 1048576.0,8:0.0} MB (sampled, all threads)");
        _stEnd = _terrain.GetStreamStats();
        _whyLine = RemeshWhyLine();
        _fastLine = $"PERF | stream flight end: direct encoding fast path {RegionSurface.FastPath} (compact {RegionSurfaceCompact.FastPath}); surface uploads {VoxelKitStats.SrvMeshAdds}, of them through the array path {VoxelKitStats.SrvSlowPathAdds}";
        _serverLine = $"PERF | stream pre-draw split, ms per 30 s flight: encode loop {VoxelKitStats.Ms(VoxelKitStats.TerrainEncodeTicks - VoxelKitStats.SurfaceVariantTicks):0}, native arrays {VoxelKitStats.Ms(VoxelKitStats.SurfaceVariantTicks):0}, MeshAddSurface {VoxelKitStats.Ms(VoxelKitStats.SrvMeshAddTicks):0}, MeshClear {VoxelKitStats.Ms(VoxelKitStats.SrvMeshClearTicks):0}, mesh create+material {VoxelKitStats.Ms(VoxelKitStats.SrvMeshMiscTicks):0}, instance create {VoxelKitStats.Ms(VoxelKitStats.SrvInstTicks):0} ({VoxelKitStats.SrvCreates}), frees {VoxelKitStats.Ms(VoxelKitStats.SrvFreeTicks):0} ({VoxelKitStats.SrvFrees}), AO fill {VoxelKitStats.Ms(VoxelKitStats.AoFillTicks):0}, AO texture update {VoxelKitStats.Ms(VoxelKitStats.SrvTexTicks):0} ({VoxelKitStats.SrvTexUpdates}); chunks in rebuilt regions {VoxelKitStats.TerrainRebuiltChunks}, chunk shows {VoxelKitStats.TerrainShows} ({VoxelKitStats.TerrainShowVerts / 1000} k vertices; first shows {VoxelKitStats.TerrainShowsNew} with {VoxelKitStats.TerrainShowNewVerts / 1000} k), hides {VoxelKitStats.TerrainHides}; shadow copy {VoxelKitStats.Ms(VoxelKitStats.ShadowCopyTicks):0} ms; draw (pre-draw end to post-draw) {VoxelKitStats.Ms(_drawTicks):0} ms; colliders built {VoxelKitStats.Colliders} in {VoxelKitStats.Ms(VoxelKitStats.ColliderTicks):0} ms (ShapeSetData {VoxelKitStats.Ms(VoxelKitStats.ColliderShapeTicks):0}, face array {VoxelKitStats.Ms(VoxelKitStats.ColliderVariantTicks):0}, body calls {VoxelKitStats.Ms(VoxelKitStats.ColliderBodyTicks):0} of which add shape of a new body {VoxelKitStats.Ms(VoxelKitStats.ColliderAddTicks):0}, pick {VoxelKitStats.Ms(VoxelKitStats.ColliderPickTicks):0}), skipped {VoxelKitStats.ColliderSkipped}; GC pause {GC.GetTotalPauseDuration().TotalMilliseconds - _gcPause0:0} ms";
        _detailLine = DetailLine();
        _levelLine = $"PERF | stream region rebuilds per level (count / k vertices): {string.Join(" ", Enumerable.Range(0, _initialDisplayed.Length).Select(i => $"L{i} {VoxelKitStats.TerrainRebuildsByLod[i]}/{VoxelKitStats.TerrainVertsByLod[i] / 1000}"))}; AO texture upload {VoxelKitStats.Ms(VoxelKitStats.TerrainAoTicks):0} ms";
        _settling = true;
        _settleStartTs = Stopwatch.GetTimestamp();
    }

    private void SettleStep()
    {
        if (++_settleFrames % 4 != 0) return;
        double t = Stopwatch.GetElapsedTime(_settleStartTs).TotalSeconds;
        var st = _terrain.GetStreamStats()!;
        bool all = true;
        for (int i = 0; i < _fillSecs.Length; i++)
        {
            if (_fillSecs[i] < 0 && st.Displayed[i] >= 0.97 * _initialDisplayed[i]) _fillSecs[i] = t;
            if (_fillSecs[i] < 0) all = false;
        }
        if (all || t > 40) Finish();
    }

    private void ProbeHoles()
    {
        var res = _terrain.Residency;
        if (res == null) return;
        var lay = res.Layout;
        const int dirs = 24;
        float[] dist = { 10, 30, 60, 120, 250, 500, 1000, 2000, 4000 };
        _probeSets++;
        foreach (float d in dist)
            for (int k = 0; k < dirs; k++)
            {
                float a = k * MathF.Tau / dirs;
                float x = _pos.X + MathF.Cos(a) * d, z = _pos.Z + MathF.Sin(a) * d;
                int wx = (int)MathF.Floor(x / TerrainWorld.VoxelSize), wz = (int)MathF.Floor(z / TerrainWorld.VoxelSize);
                int lo = 0, hi = 8192;
                while (hi - lo > 1) { int mid = (lo + hi) >> 1; if (_gen.IdAt(wx, mid, wz) != 0) lo = mid; else hi = mid; }
                bool wanted = false, shown = false;
                for (int n = 0; n < lay.Levels && !shown; n++)
                {
                    var c = new Int3(wx >> (5 + n), lo >> (5 + n), wz >> (5 + n));
                    if (lay.IsDesired(n, c)) wanted = true;
                    if (res.IsDisplayed(n, c)) shown = true;
                }
                if (!wanted) continue;
                _probes++;
                if (!shown)
                {
                    _holes++;
                    for (int n = 0; n < lay.Levels; n++)
                    {
                        var c = new Int3(wx >> (5 + n), lo >> (5 + n), wz >> (5 + n));
                        if (!lay.IsDesired(n, c)) continue;
                        string key = $"L{n} {(res.StateOf(n, c)?.ToString() ?? "no record")} at {d} m";
                        _holeKinds[key] = _holeKinds.GetValueOrDefault(key) + 1;
                    }
                }
            }
    }

    private static (double Avg, double P99, double Max) Stat(List<double> v)
    {
        if (v.Count == 0) return (0, 0, 0);
        var s = new List<double>(v);
        s.Sort();
        return (v.Average(), s[Math.Min(s.Count - 1, (int)(s.Count * 0.99))], s[^1]);
    }

    private void Finish()
    {
        _done = true;
        var (fa, f99, fm) = Stat(_frameMs);
        var (ra, r99, rm) = Stat(_resMs);
        var (ea, e99, em) = Stat(_evMs);
        var (ca, c99, cm) = Stat(_colMs);
        var (ta, t99, tm) = Stat(_totMs);
        var st = _stEnd ?? _terrain.GetStreamStats();
        var (na, n99, nm) = Stat(_nodeMs);
        var (pa, p99, pm) = Stat(_preMs);
        var (aa, a99, am) = Stat(_atomMs);
        int spikes = _frameMs.Count(m => m > 33.4);
        GD.Print($"PERF | stream {_speed} m/s over {_flown:0.0} s, {_frameMs.Count} frames");
        GD.Print($"PERF | stream frame ms avg {fa:0.00} p99 {f99:0.00} max {fm:0.00}; frames over 33 ms: {spikes}");
        GD.Print($"PERF | stream NODE main-thread ms (avg/p99/max) incl. pre-draw upload: {na:0.00}/{n99:0.00}/{nm:0.00}");
        if (_terrain.Residency is { } rmS) GD.Print($"PERF | stream seams={_seams}: meshes accepted during flight {rmS.GetStats().MeshesAccepted - _meshes0}, of them remeshes caused by a level border change {rmS.SeamMaskChanges - _seamChanges0}");
        GD.Print(_detailLine ?? DetailLine());
        if (_levelLine != null) GD.Print(_levelLine);
        if (_fastLine != null) GD.Print(_fastLine);
        if (_serverLine != null) GD.Print(_serverLine);
        if (!string.IsNullOrEmpty(_whyLine)) GD.Print(_whyLine);
        WriteTrace();
        GD.Print($"PERF | stream main-thread parts (avg/p99/max): _Process {ta:0.00}/{t99:0.00}/{tm:0.00}; residency update {ra:0.00}/{r99:0.00}/{rm:0.00}; events+render copy {ea:0.00}/{e99:0.00}/{em:0.00}; colliders {ca:0.00}/{c99:0.00}/{cm:0.00}; pre-draw upload {pa:0.00}/{p99:0.00}/{pm:0.00} of which atomic swaps {aa:0.00}/{a99:0.00}/{am:0.00}");
        if (_profile && _nodeMs.Count > 0)
        {
            var idx = Enumerable.Range(0, _nodeMs.Count).OrderByDescending(i => _nodeMs[i]).Take(8);
            GD.Print("PERF | stream worst frames (node ms: residency/events/colliders/predraw(atomic); gen0 GCs in frame): " + string.Join("; ", idx.Select(i => $"{_nodeMs[i]:0.0}: {_resMs[i]:0.0}/{_evMs[i]:0.0}/{_colMs[i]:0.0}/{_preMs[i]:0.0}({_atomMs[i]:0.0}) gc{(i > 0 ? _gcFrame[i] - _gcFrame[i - 1] : 0)}")));
        }
        if (_profile)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < _phaseMs.Length; i++)
            {
                var (xa, x99, xm) = Stat(_phaseMs[i]);
                sb.Append($" {(ResidencyPhase)i} {xa:0.00}/{x99:0.00}/{xm:0.00};");
            }
            GD.Print($"PERF | stream residency phases ms (avg/p99/max):{sb}");
            double secs = Math.Max(0.001, _flown);
            foreach (AllocKind k in Enum.GetValues<AllocKind>())
            {
                if (k == AllocKind.Count) continue;
                var (b, n) = StreamingAllocProbe.Get(k);
                GD.Print($"PERF | stream worker {k,-12} jobs {n} ({n / secs:0.0}/s) alloc {b / 1048576.0:0.0} MB ({(n > 0 ? b / (double)n : 0):0} B/job)");
            }
        }
        if (st != null)
            GD.Print($"PERF | stream resident {st.Resident.Sum()} ({string.Join("/", st.Resident)}), displayed {string.Join("/", st.Displayed)}, payload {st.PayloadBytes / 1048576.0:0.0} MB, colliders {_terrain.ColliderCount}, regions {_terrain.RenderCounts.Regions}, pending: requested {st.Requested} generating {st.Generating} meshing {st.MeshPending} evict backlog {st.EvictBacklog}; meshes accepted {st.MeshesAccepted} chunks meshed {st.ChunksMeshed} (same-geometry skips {VoxelKitStats.TerrainSameGeometry} of which occupancy-only {VoxelKitStats.TerrainAoOnly}; first {_terrain.Residency!.AcceptedFirst}, replaced pending {_terrain.Residency.AcceptedReplacedPending}, replaced displayed {_terrain.Residency.AcceptedReplacedDisplayed}, unwanted {_terrain.Residency.AcceptedUnwanted}, stale {st.StaleMeshes})");
        GD.Print($"PERF | stream finest level at the end of the flight {_finestAtEnd}, level switches {_levelSwitches}");
        if (_holeKinds.Count > 0) GD.Print("PERF | stream hole samples by wanted level, state of its record and distance: " + string.Join("; ", _holeKinds.OrderByDescending(k => k.Value).Take(12).Select(k => $"{k.Key} x{k.Value}")));
        GD.Print($"PERF | stream holes {_holes} of {_probes} wanted ground samples ({_probeSets} probe sets)");
        if (_coverage.Count > 0)
        {
            var avg = new double[_coverage[0].Length];
            foreach (var c in _coverage) for (int i = 0; i < avg.Length; i++) avg[i] += c[i] / _coverage.Count;
            GD.Print($"PERF | stream in-flight coverage (displayed / stationary count, 2nd half of flight) per level: {string.Join(" ", avg.Select(x => x.ToString("0.00")))}");
        }
        GD.Print($"PERF | stream fill latency after stopping (s to 97% of stationary count) per level: {string.Join(" ", _fillSecs.Select(x => x < 0 ? "never" : x.ToString("0.0")))}");
        if (_flightEnded)
            GD.Print($"PERF | stream GC after 10 s warm-up (last {_flown - 10:0} s): gen0 {_warmEnd0} gen2 {_warmEnd2}, allocated {_warmAllocEnd / 1048576.0:0.0} MB");
            GD.Print($"PERF | stream memory at end of flight: managed heap {GC.GetTotalMemory(false) / 1048576.0:0} MB, working set {System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576.0:0} MB");
            GD.Print($"PERF | stream GC during flight gen0 {_gcE0} gen1 {_gcE1} gen2 {_gcE2}, allocated {_allocE / 1048576.0:0.0} MB (main thread {_mainAllocE / 1048576.0:0.0} MB)");
        _terrain.Stop();
        GetTree().Quit();
    }

    private void Shot(string tag)
    {
        var img = GetViewport().GetTexture().GetImage();
        img.SavePng($"{_shot}.{tag}.png");
        GD.Print($"PERF | stream screenshot {tag} {img.GetWidth()}x{img.GetHeight()}");
    }

    /// <summary>--opt=name=value (repeatable): residency options on top of the node's own defaults. Names: workers, genworkers, genjobs,
    /// installs, meshreq, lead, maxlead, budget, wait.</summary>
    private ResidencyOptions MakeOptions()
    {
        float G(string k, float d) => _opts.TryGetValue(k, out var v) ? v : d;
        return new ResidencyOptions
        {
            Clipmap = new ClipmapOptions { Levels = _terrain.Levels, RadiusH = _terrain.Radius, RadiusV = _terrain.VerticalRadius },
            MeshWorkers = (int)G("workers", Math.Max(1, System.Environment.ProcessorCount - 2)),
            GenerationWorkers = (int)G("genworkers", Math.Clamp(System.Environment.ProcessorCount / 4, 2, 6)),
            MaxGeneratorJobs = (int)G("genjobs", 128),
            MaxInstallsPerUpdate = (int)G("installs", 256),
            MaxUniformPerUpdate = 4096,
            MaxMeshRequestsPerUpdate = (int)G("meshreq", 256),
            MaxRederivePerUpdate = 2,
            LeadSeconds = G("lead", 0.5f),
            MaxLeadMetres = G("maxlead", 20f),
            AgingPerSecond = 16f,
            MissingSolidId = 1,
            PackedStorage = true,
            UpdateBudgetMs = G("budget", 1.5f),
            MeshNeighbourWaitSeconds = G("wait", 0.25f),
            PersistCoarseLevels = true,
        };
    }

    private static string DetailLine() => $"PERF | stream pre-draw detail: encode {VoxelKitStats.Ms(VoxelKitStats.TerrainEncodeTicks):0} ms total over {VoxelKitStats.TerrainRebuilds} region rebuilds ({VoxelKitStats.TerrainRebuiltVerts / 1000} k vertices, {VoxelKitStats.Ms(VoxelKitStats.TerrainEncodeTicks) / Math.Max(1, VoxelKitStats.TerrainRebuiltVerts) * 1e6:0} ns/vertex); main-thread alloc MB: residency {VoxelKitStats.TerrainAllocRes / 1048576.0:0.0}, events {VoxelKitStats.TerrainAllocEv / 1048576.0:0.0}, colliders {VoxelKitStats.TerrainAllocCol / 1048576.0:0.0}, pre-draw {VoxelKitStats.TerrainAllocPre / 1048576.0:0.0}";
}

/// <summary>--profile: sampled managed allocations by type (GC AllocationTick events, one per ~100 KB), all threads.</summary>
internal sealed class StreamAllocListener : System.Diagnostics.Tracing.EventListener
{
    public readonly Dictionary<string, long> Bytes = new();
    /// <summary>GC starts: generation and reason (0 small alloc, 1 induced, 2 low memory, 3 empty, 4 large (LOH) alloc, 5 out of space SOH, 6 out of space LOH).</summary>
    public readonly List<string> GcLog = new();
    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
    }
    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        if (e.EventName != null && e.EventName.StartsWith("GCStart") && e.Payload != null)
        {
            int depth = -1, reason = -1;
            for (int i = 0; i < e.PayloadNames!.Count; i++)
            {
                if (e.PayloadNames[i] == "Depth") depth = Convert.ToInt32(e.Payload[i]);
                else if (e.PayloadNames[i] == "Reason") reason = Convert.ToInt32(e.Payload[i]);
            }
            lock (Bytes) GcLog.Add($"gen{depth}/reason{reason}");
            return;
        }
        if (e.EventName == null || !e.EventName.StartsWith("GCAllocationTick") || e.Payload == null) return;
        string? type = null; long amount = 100_000;
        for (int i = 0; i < e.PayloadNames!.Count; i++)
        {
            if (e.PayloadNames[i] == "TypeName") type = e.Payload[i] as string;
            else if (e.PayloadNames[i] == "AllocationAmount64" && e.Payload[i] is long a) amount = a;
        }
        lock (Bytes) Bytes[type ?? "?"] = Bytes.GetValueOrDefault(type ?? "?") + amount;
    }
}
