using System.Collections;
using System.Diagnostics;
using System.Reflection;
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
    private float _rebase, _rtPos = 8000f;
    private bool _rtest;
    private int _rtStep;
    private readonly List<int> _shiftAt = new();
    private int _shiftsSeen;
    private Vector3 _selfPoint;
    private string _selfPath = "";

    // ---- root-cause trace (docs/streaming-rootcause.md): one row of counters per flight frame, written as CSV with --csv=path ----
    private string? _csv;
    private readonly List<(string Name, Func<double> Get, bool Cumulative)> _cols = new();
    private double[] _colPrev = [];
    private readonly List<double[]> _rows = new();
    private long _drawTicks;
    private long _lastPreEndSeen;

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
            if (a.StartsWith("--seconds=")) _secondsGiven = true;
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
            else if (a.StartsWith("--rebase=")) _rebase = float.Parse(a[9..], CultureInfo.InvariantCulture);
            else if (a == "--rebasetest") _rtest = true;
            else if (a == "--teleport") _teleport = true;
            else if (a == "--drawcalls") _drawcalls = true;
            else if (a == "--soak") _soak = true;
            else if (a == "--soak-gc") _soakGc = true;
            else if (a.StartsWith("--loop=")) _loopR = float.Parse(a[7..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--rebasepos=")) _rtPos = float.Parse(a[12..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--screenshot=")) _shot = a[13..];
            else if (a.StartsWith("--csv=")) _csv = a[6..];
        }
        if (_soak && !_secondsGiven) _seconds = 180f;
        VoxelKitStats.Enabled = true;
        if (_profile) { VoxelTerrain.DebugProfilePhases = true; StreamingAllocProbe.Enabled = true; }
        if (_allocTypes) _typeListener = new StreamAllocListener();
        _gen = TerrainWorld.CreateGenerator();
        _selfPath = $"user://voxelkit_selftest_{Stopwatch.GetTimestamp()}";
        _terrain = new VoxelTerrain { Name = "VoxelTerrain", ShaderAo = _ao, OcclusionCulling = _occ, CompactVertices = _compact, LodSeams = _seams, CoarseRegionShift = _coarseShift, CoarseShaderAo = _coarseAo, SavePath = _self ? _selfPath : null, AdaptiveDetail = _adaptive, ClosedChunks = _closed, FrameBudgetMs = _frameBudget, AdaptiveDetailSeconds = _adaptiveSeconds, RebaseThreshold = _rtest ? 0f : _rebase };
        _terrain.OriginShifted += d => { _cam.GlobalPosition -= d; _shiftsSeen++; _shiftAt.Add(_nodeMs.Count); };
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
        float sx = _rtest ? _rtPos + 0.037f : 0f, sz = _rtest ? _rtPos * 0.3f + 0.0123f : 0f;
        _pos = new Vector3(sx, TerrainWorld.GroundY(_gen, sx, sz) + 6f, sz);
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
        if (_rtest) { RebaseTest(); return; }
        if (_teleport) { TeleportTest(); return; }
        if (_drawcalls) { DrawCallTest(); return; }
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
            if (_soak) { _soakLive0 = LiveHeap(); _loopC = _pos - new Vector3(_loopR, 0, 0); SoakSample(0); _nextSample = SoakEvery; }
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
        if (_soak && _loopR > 0)
        {
            _ang += _speed / _loopR * dt;
            _pos = new Vector3(_loopC.X + MathF.Cos(_ang) * _loopR, 0, _loopC.Z + MathF.Sin(_ang) * _loopR);
        }
        else _pos += new Vector3(_speed, 0, _speed * 0.3f) * dt;
        _pos.Y = TerrainWorld.GroundY(_gen, _pos.X, _pos.Z) + 6f;
        _cam.Position = _pos - _terrain.OriginOffset;
        if (_soak && _loopR > 0) _cam.LookAt(_cam.Position + new Vector3(-MathF.Sin(_ang), -0.1f, MathF.Cos(_ang)));
        _flown += dt;
        if (_soak && _flown >= _nextSample) { SoakSample(_flown); _nextSample += SoakEvery; }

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

    private sealed record RtSnap(int Accepted, int Meshed, int Requested, int Generating, int MeshPending, string Resident, string Displayed, int Colliders, int Records);
    private RtSnap Snap()
    {
        var st = _terrain.GetStreamStats()!;
        return new RtSnap(st.MeshesAccepted, st.ChunksMeshed, st.Requested, st.Generating, st.MeshPending, string.Join("/", st.Resident), string.Join("/", st.Displayed), _terrain.ColliderCount, st.Records);
    }
    private RtSnap? _rtS0;
    private Vector3 _rtCarveAbs;
    private double _rtCarveBefore;
    private Int3 _rtVoxel0;
    private byte _rtMat0;
    private Vector3d _rtHitAbs0, _rtPhysAbs0;
    private int _rtFails;

    private readonly record struct Vector3d(double X, double Y, double Z)
    {
        public static Vector3d Abs(Vector3 w, Vector3 off) => new((double)w.X + off.X, (double)w.Y + off.Y, (double)w.Z + off.Z);
        public double Dist(Vector3d o) => Math.Sqrt((X - o.X) * (X - o.X) + (Y - o.Y) * (Y - o.Y) + (Z - o.Z) * (Z - o.Z));
    }

    private void RtCheck(string what, bool ok, string detail = "")
    {
        if (!ok) _rtFails++;
        GD.Print($"PERF | rebasetest {(ok ? "OK  " : "FAIL")} {what}{(detail.Length > 0 ? ": " + detail : "")}");
    }

    /// <summary>Precision probe: 64 downward rays on a grid around the camera; per ray the physics hit (collider position) against the exact voxel hit, as absolute coordinates in double.</summary>
    private (double MeanErr, double MaxErr, int N) RtProbe()
    {
        var space = GetWorld3D().DirectSpaceState;
        var off = _terrain.OriginOffset;
        double sum = 0, max = 0; int n = 0;
        for (int i = 0; i < 64; i++)
        {
            float dx = ((i % 8) - 3.5f) * 1.37f + 0.0371f, dz = ((i / 8) - 3.5f) * 1.37f + 0.0113f;
            var from = _cam.GlobalPosition + new Vector3(dx, 0, dz);
            var to = from + Vector3.Down * 30f;
            if (!_terrain.RaycastVoxels(from, to, out var h)) continue;
            var r = space.IntersectRay(PhysicsRayQueryParameters3D.Create(from, to));
            if (r.Count == 0) continue;
            var p = r["position"].AsVector3();
            double e = Math.Abs((double)p.Y - h.Point.Y);   // same world frame, only the vertical difference is meaningful for a flat voxel top
            sum += e; max = Math.Max(max, e); n++;
        }
        return (n > 0 ? sum / n : 0, max, n);
    }

    // ---- --teleport: jump the focus and time the catch-up (docs/streaming.md "Teleport") ----
    private bool _teleport, _drawcalls, _soak, _soakGc, _secondsGiven;
    private double _liveLast;
    private float _loopR = 700f, _ang, _nextSample;
    private Vector3 _loopC;
    private const float SoakEvery = 3f;
    private int _tpStep, _tpJump, _tpFrames, _tpBaseFinest, _tpMaxFinest, _tpProbeSets, _tpHoleSets, _tpMaxHoles, _tpGc0, _tpGc2;
    private long _tpStepTs, _tpT0, _tpPTot, _tpPPre, _tpLastTs;
    private double _tpGround, _tpDetail, _tpFirstHole, _tpLastHole, _tpPause0;
    private int[] _tpBase = [];
    private readonly List<double> _tpFrameMs = new(), _tpNodeMs = new();
    // 199 m and 5 029 m: the first stays inside the clipmap's coarse levels' cells partly, the second leaves every level's box
    private readonly (float X, float Z)[] _tpJumps = [(190f, 60f), (4800f, 1500f)];

    private void TeleportTest()
    {
        long now = Stopwatch.GetTimestamp();
        switch (_tpStep)
        {
            case 0:   // settle where we are
            {
                if (_tpFrames == 0) _tpStepTs = now;
                _tpFrames++;
                bool timeout = Stopwatch.GetElapsedTime(_tpStepTs).TotalSeconds > 90;
                if (!timeout && (_tpFrames < 90 || _terrain.PendingChunks != 0)) return;
                var st = _terrain.GetStreamStats()!;
                _tpBase = (int[])st.Displayed.Clone();
                _tpBaseFinest = _terrain.FinestLevel;
                GD.Print($"PERF | teleport settled at ({_pos.X:0}, {_pos.Z:0}) after {Stopwatch.GetElapsedTime(_tpStepTs).TotalSeconds:0.0} s{(timeout ? " (TIMEOUT)" : "")}: resident {string.Join("/", st.Resident)} displayed {string.Join("/", st.Displayed)} finest level {_tpBaseFinest}");
                if (_tpJump >= _tpJumps.Length) { GD.Print("PERF | teleport done"); _terrain.Stop(); GetTree().Quit(); _done = true; return; }
                var j = _tpJumps[_tpJump];
                _pos += new Vector3(j.X, 0, j.Z);
                _pos.Y = TerrainWorld.GroundY(_gen, _pos.X, _pos.Z) + 6f;
                _cam.Position = _pos - _terrain.OriginOffset;
                VoxelKitStats.Reset();
                _tpPTot = _tpPPre = 0;
                _tpT0 = now; _tpLastTs = now; _tpFrames = 0; _tpStep = 1;
                _tpGround = _tpDetail = _tpFirstHole = _tpLastHole = -1;
                _tpProbeSets = _tpHoleSets = _tpMaxHoles = 0; _tpMaxFinest = 0;
                _tpFrameMs.Clear(); _tpNodeMs.Clear();
                _tpGc0 = GC.CollectionCount(0); _tpGc2 = GC.CollectionCount(2); _tpPause0 = GC.GetTotalPauseDuration().TotalMilliseconds;
                return;
            }
            case 1:   // catch-up
            {
                _tpFrames++;
                double t = (now - _tpT0) * 1000.0 / Stopwatch.Frequency;
                _tpFrameMs.Add((now - _tpLastTs) * 1000.0 / Stopwatch.Frequency); _tpLastTs = now;
                _tpNodeMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainTicks - _tpPTot) + VoxelKitStats.Ms(VoxelKitStats.TerrainPreDrawTicks - _tpPPre));
                _tpPTot = VoxelKitStats.TerrainTicks; _tpPPre = VoxelKitStats.TerrainPreDrawTicks;
                _tpMaxFinest = Math.Max(_tpMaxFinest, _terrain.FinestLevel);
                bool timeout = t > 90_000;
                if (_tpFrames >= 3 && _tpFrames % 2 == 0 || timeout)
                {
                    var (wanted, holes, near) = ProbeSet(false);
                    if (near > 0)   // the layout is centred on the new position
                    {
                        _tpProbeSets++;
                        if (holes > 0) { _tpHoleSets++; _tpMaxHoles = Math.Max(_tpMaxHoles, holes); if (_tpFirstHole < 0) _tpFirstHole = t; _tpLastHole = t; }
                        else if (_tpGround < 0) _tpGround = t;
                        if (_tpDetail < 0 && _terrain.PendingChunks == 0 && _terrain.FinestLevel == _tpBaseFinest && holes == 0) _tpDetail = t;
                    }
                }
                if (_tpDetail >= 0 || timeout)
                {
                    var st = _terrain.GetStreamStats()!;
                    var (fa, f99, fm) = Stat(_tpFrameMs);
                    var (na, n99, nm) = Stat(_tpNodeMs);
                    double d = Math.Sqrt(_tpJumps[_tpJump].X * _tpJumps[_tpJump].X + _tpJumps[_tpJump].Z * _tpJumps[_tpJump].Z);
                    GD.Print($"PERF | teleport {d:0} m adaptive={_adaptive}: first hole-free ground {(_tpGround < 0 ? "never" : _tpGround.ToString("0") + " ms")}, full detail (finest level {_tpBaseFinest} shown, residency settled) {(_tpDetail < 0 ? "NOT REACHED in 90 s" : _tpDetail.ToString("0") + " ms")}");
                    GD.Print($"PERF | teleport {d:0} m catch-up window ({_tpFrameMs.Count} frames): node main-thread ms avg/p99/max {na:0.00}/{n99:0.00}/{nm:0.00}; frame ms avg/p99/max {fa:0.0}/{f99:0.0}/{fm:0.0}; max finest level {_tpMaxFinest}");
                    GD.Print($"PERF | teleport {d:0} m holes: {_tpHoleSets} of {_tpProbeSets} probe sets had holes (max {_tpMaxHoles} samples), from {(_tpFirstHole < 0 ? "-" : _tpFirstHole.ToString("0"))} to {(_tpLastHole < 0 ? "-" : _tpLastHole.ToString("0"))} ms");
                    GD.Print($"PERF | teleport {d:0} m GC during catch-up: gen0 {GC.CollectionCount(0) - _tpGc0} gen2 {GC.CollectionCount(2) - _tpGc2}, pause {GC.GetTotalPauseDuration().TotalMilliseconds - _tpPause0:0} ms; resident {string.Join("/", st.Resident)} displayed {string.Join("/", st.Displayed)} (before the jump {string.Join("/", _tpBase)})");
                    _tpJump++; _tpStep = 0; _tpFrames = 0;
                }
                return;
            }
        }
    }

    // ---- --drawcalls: render cost per level of a settled view (docs/research.md "Phase 3 gate") ----
    private int _dcStep, _dcFrame, _dcConfig, _dcYaw;
    private readonly List<(double Calls, double Prims, double Objects, double GpuMs, double CpuMs)>[] _dcRes = new List<(double, double, double, double, double)>[12];
    private int _dcSettle;

    private ChunkLodRenderer? Renderer() => typeof(VoxelTerrain).GetField("_render", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(_terrain) as ChunkLodRenderer;

    private void DrawCallTest()
    {
        var r = Renderer();
        if (r == null) { GD.Print("PERF | drawcalls: renderer not found"); GetTree().Quit(); _done = true; return; }
        int levels = _terrain.Levels;
        switch (_dcStep)
        {
            case 0:
                if (++_dcSettle < 90 || _terrain.PendingChunks != 0) return;
                RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);
                for (int i = 0; i < _dcRes.Length; i++) _dcRes[i] = new();
                _dcConfig = 0; _dcYaw = 0; _dcFrame = 0; _dcStep = 1;
                GD.Print($"PERF | drawcalls: view of a settled terrain, {levels} levels; chunk and region counts per level: " + string.Join(" ", Enumerable.Range(0, levels).Select(n => $"L{n} {r.Level(n)?.Count ?? 0}/{r.Level(n)?.RegionCount ?? 0}")) + $"; camera far {_cam.Far} m");
                return;
            case 1:
            {
                // config 0: everything; config k (1..levels): level k-1 hidden. Four yaws each, 4 frames to settle after every change, read on the 4th.
                if (_dcFrame == 0)
                {
                    for (int n = 0; n < levels; n++) r.Level(n)?.SetVisible(_dcConfig == 0 || n != _dcConfig - 1);
                    _cam.Rotation = new Vector3(-0.1f, _dcYaw * MathF.PI / 2, 0);
                }
                if (++_dcFrame < 4) return;
                var vp = GetViewport().GetViewportRid();
                _dcRes[_dcConfig].Add((RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalDrawCallsInFrame), RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalPrimitivesInFrame),
                    RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalObjectsInFrame), RenderingServer.ViewportGetMeasuredRenderTimeGpu(vp), RenderingServer.ViewportGetMeasuredRenderTimeCpu(vp)));
                _dcFrame = 0;
                if (++_dcYaw < 4) return;
                _dcYaw = 0;
                if (++_dcConfig <= levels) return;
                for (int n = 0; n < levels; n++) r.Level(n)?.SetVisible(true);
                var all = _dcRes[0];
                double A(List<(double Calls, double Prims, double Objects, double GpuMs, double CpuMs)> l, Func<(double Calls, double Prims, double Objects, double GpuMs, double CpuMs), double> f) => l.Average(f);
                GD.Print($"PERF | drawcalls all levels (mean over 4 yaws): draw calls {A(all, x => x.Calls):0}, primitives {A(all, x => x.Prims) / 1000:0} k, objects {A(all, x => x.Objects):0}, GPU render {A(all, x => x.GpuMs):0.00} ms, CPU render {A(all, x => x.CpuMs):0.00} ms (min GPU over yaws {all.Min(x => x.GpuMs):0.00}, max {all.Max(x => x.GpuMs):0.00})");
                for (int n = 0; n < levels; n++)
                {
                    var h = _dcRes[n + 1];
                    GD.Print($"PERF | drawcalls level {n} (cost = all minus level hidden): draw calls {A(all, x => x.Calls) - A(h, x => x.Calls):0}, primitives {(A(all, x => x.Prims) - A(h, x => x.Prims)) / 1000:0} k, objects {A(all, x => x.Objects) - A(h, x => x.Objects):0}, GPU {A(all, x => x.GpuMs) - A(h, x => x.GpuMs):0.00} ms");
                }
                _terrain.Stop(); GetTree().Quit(); _done = true;
                return;
            }
        }
    }

    // ---- --soak: memory plateau over a long loop flight ----
    private sealed class SoakRow
    {
        public double T;
        public int[] Resident = [], Displayed = [];
        public Dictionary<string, double> V = new();
    }
    private readonly List<SoakRow> _soakRows = new();
    private double _soakLive0, _soakLive1;

    private static double LiveHeap() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return GC.GetTotalMemory(true) / 1048576.0; }

    private static object? Fld(object o, string name) => o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(o);

    private static long CountOf(object? o) => o switch { null => 0, ICollection c => c.Count, _ => 0 };

    private void SoakSample(double t)
    {
        var row = new SoakRow { T = t };
        var st = _terrain.GetStreamStats()!;
        row.Resident = (int[])st.Resident.Clone(); row.Displayed = (int[])st.Displayed.Clone();
        var v = row.V;
        v["resident_total"] = st.Resident.Sum();
        v["displayed_total"] = st.Displayed.Sum();
        v["records"] = st.Records;
        v["payload_MB"] = st.PayloadBytes / 1048576.0;
        var res = _terrain.Residency!;
        if (Fld(res, "_vols") is SparseVolume[] vols)
        {
            int uni = 0, packed = 0, dec = 0;
            foreach (var vol in vols) { var s = vol.GetStats(); uni += s.Uniform; packed += s.PackedOnly; dec += s.Decoded; }
            v["chunks_uniform"] = uni; v["chunks_packed_only"] = packed; v["chunks_decoded"] = dec;
        }
        if (Fld(res, "_pool") is ChunkBufferPool pool)
        {
            var c = pool.Counters;
            v["pool_created_32K"] = c.Created32K; v["pool_created_packed"] = c.CreatedPacked;
            v["pool_reused"] = c.Reused32K + c.ReusedPacked;
            v["pool_retired_pending"] = pool.RetiredCount;
            long free32 = CountOf(Fld(pool, "_free32"));
            v["pool_free_32K_buffers"] = free32;
            v["pool_free_32K_MB"] = free32 * 32.0 / 1024;
            long freePacked = 0;
            if (Fld(pool, "_freePacked") is Array fp) foreach (var o in fp) freePacked += CountOf(o);
            v["pool_free_packed_buffers"] = freePacked;
            v["pool_free_payloads"] = CountOf(Fld(pool, "_freePayloads"));
            v["pool_free_prepared"] = CountOf(Fld(pool, "_freePrepared"));
        }
        var rc = _terrain.RenderCounts;
        v["render_chunks"] = rc.Chunks; v["render_regions"] = rc.Regions;
        v["colliders"] = _terrain.ColliderCount;
        v["sizeclass_allocs_Vector3"] = SizeClassPool<Vector3>.Allocations;
        v["sizeclass_allocs_uint"] = SizeClassPool<uint>.Allocations;
        v["sizeclass_allocs_ushort"] = SizeClassPool<ushort>.Allocations;
        v["sizeclass_allocs_byte"] = SizeClassPool<byte>.Allocations;
        v["sizeclass_allocs_int"] = SizeClassPool<int>.Allocations;
        v["heap_MB"] = GC.GetTotalMemory(false) / 1048576.0;
        var gi = GC.GetGCMemoryInfo();
        v["gc_heap_size_MB"] = gi.HeapSizeBytes / 1048576.0;
        v["gc_committed_MB"] = gi.TotalCommittedBytes / 1048576.0;
        v["gen2_count"] = GC.CollectionCount(2);
        // --soak-gc: live managed heap (full collection) every fifth sample, carried over in between; the pause is part of the soak, not of a measured frame
        if (_soakGc && (_soakRows.Count % 5 == 0)) _liveLast = LiveHeap();
        if (_soakGc) v["live_heap_MB"] = _liveLast;
        using (var p = Process.GetCurrentProcess()) { v["working_set_MB"] = p.WorkingSet64 / 1048576.0; v["private_MB"] = p.PrivateMemorySize64 / 1048576.0; }
        v["rs_video_MB"] = RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed) / 1048576.0;
        v["rs_buffer_MB"] = RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.BufferMemUsed) / 1048576.0;
        v["rs_texture_MB"] = RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed) / 1048576.0;
        _soakRows.Add(row);
    }

    private void SoakReport()
    {
        if (_soakRows.Count < 4) return;
        double T = _soakRows[^1].T;
        var first = _soakRows.Where(r => r.T <= 30.5).ToList();
        var last = _soakRows.Where(r => r.T >= T - 30.5).ToList();
        GD.Print($"PERF | soak {_speed} m/s, loop radius {_loopR} m, {T:0} s, {_soakRows.Count} samples every {SoakEvery:0} s; first 30 s = {first.Count} samples, last 30 s = {last.Count}");
        GD.Print($"PERF | soak live managed heap after a full collection: before flight {_soakLive0:0.0} MB, after {_soakLive1:0.0} MB");
        foreach (var key in _soakRows[0].V.Keys)
        {
            double a = first.Average(r => r.V[key]), b = last.Average(r => r.V[key]), mx = _soakRows.Max(r => r.V[key]);
            GD.Print($"PERF | soak {key,-26} first30 {a,10:0.0} last30 {b,10:0.0} max {mx,10:0.0} ratio {(a > 0 ? b / a : 0):0.00}");
        }
        for (int n = 0; n < _soakRows[0].Resident.Length; n++)
        {
            double a = first.Average(r => r.Resident[n]), b = last.Average(r => r.Resident[n]), mx = _soakRows.Max(r => r.Resident[n]);
            double da = first.Average(r => r.Displayed[n]), db = last.Average(r => r.Displayed[n]);
            GD.Print($"PERF | soak level {n} resident chunks first30 {a,8:0} last30 {b,8:0} max {mx,8:0}; displayed first30 {da,8:0} last30 {db,8:0}");
        }
        GD.Print("PERF | soak series (every 5th sample: t, resident, payload MB, heap MB, live heap MB (--soak-gc), working set MB): " + string.Join("; ", _soakRows.Where((_, i) => i % 5 == 0).Select(r => $"{r.T:0}s {r.V["resident_total"]:0} {r.V["payload_MB"]:0.0} {r.V["heap_MB"]:0} {r.V.GetValueOrDefault("live_heap_MB"):0} {r.V["working_set_MB"]:0}")));
    }

    private static double XfMs(long t) => t * 1000.0 / Stopwatch.Frequency;

    private void RebaseTest()
    {
        _frame++;
        switch (_rtStep)
        {
            case 0:
            {
                if (_frame < 30) return;
                var from = _cam.GlobalPosition;
                var off = _terrain.OriginOffset;
                bool ok = _terrain.RaycastVoxels(from, from + Vector3.Down * 30f, out var hit);
                RtCheck("raycast down hits terrain", ok, $"abs point {Vector3d.Abs(hit.Point, off)}");
                _rtVoxel0 = hit.Voxel; _rtMat0 = hit.Material; _rtHitAbs0 = Vector3d.Abs(hit.Point, off);
                var r = GetWorld3D().DirectSpaceState.IntersectRay(PhysicsRayQueryParameters3D.Create(from, from + Vector3.Down * 30f));
                _rtPhysAbs0 = r.Count > 0 ? Vector3d.Abs(r["position"].AsVector3(), off) : default;
                RtCheck("physics ray hits terrain", r.Count > 0 && r["collider"].AsGodotObject() == _terrain, $"abs point {_rtPhysAbs0}, distance to voxel hit {_rtPhysAbs0.Dist(_rtHitAbs0) * 1000:0.00} mm");
                var pt = hit.Point + Vector3.Down * 0.05f;
                _rtCarveAbs = pt + off;   // float: only used to find the point again (centimetre accuracy is enough)
                bool before = _terrain.IsSolidAt(pt);
                var cr = _terrain.Carve(pt, 0.5f, 200, false);
                RtCheck("carve removes voxels", before && cr.Removed > 0 && !_terrain.IsSolidAt(pt), $"removed {cr.Removed}");
                _rtStep = 1; _frame = 0;
                break;
            }
            case 1:
            {
                if (_frame < 120) return;
                _rtS0 = Snap();
                {
                    var f0 = _cam.GlobalPosition; var o0 = _terrain.OriginOffset;
                    _terrain.RaycastVoxels(f0, f0 + Vector3.Down * 30f, out var h0);
                    _rtVoxel0 = h0.Voxel; _rtMat0 = h0.Material; _rtHitAbs0 = Vector3d.Abs(h0.Point, o0);
                    var r0 = GetWorld3D().DirectSpaceState.IntersectRay(PhysicsRayQueryParameters3D.Create(f0, f0 + Vector3.Down * 30f));
                    _rtPhysAbs0 = r0.Count > 0 ? Vector3d.Abs(r0["position"].AsVector3(), o0) : default;
                }
                var pr = RtProbe();
                GD.Print($"PERF | rebasetest probe before shift (origin {_terrain.OriginVoxels}, camera world {_cam.GlobalPosition}): physics vs voxel hit height error mean {pr.MeanErr * 1000:0.000} mm max {pr.MaxErr * 1000:0.000} mm over {pr.N} rays");
                if (_shot != null) Shot("before");
                _rtCam0 = _cam.GlobalPosition + _terrain.OriginOffset;
                _rtCamBasis = _cam.GlobalBasis;
                if (_rebase > 0) _terrain.RebaseThreshold = _rebase;
                _rtStep = 2; _frame = 0;
                break;
            }
            case 2:
            {
                if (_frame < 120) return;
                var s1 = Snap();
                var off = _terrain.OriginOffset;
                GD.Print($"PERF | rebasetest after: shifts {_terrain.ShiftCount}, origin {_terrain.OriginVoxels}, offset {off}, camera world {_cam.GlobalPosition}, absolute {Vector3d.Abs(_cam.GlobalPosition, off)}");
                if (_terrain.ShiftCount > 0)
                {
                    int shifts = _terrain.ShiftCount;
                    var rc = _terrain.RenderCounts;
                    GD.Print($"PERF | rebasetest shift cost with {rc.Chunks} chunks in {rc.Regions} regions on 9 levels and {_terrain.ColliderCount} colliders: instance transforms {XfMs(ChunkRenderer.XfApplyTicks) / shifts:0.000} ms per shift ({ChunkRenderer.XfApplyCount / shifts} level passes), collider bodies {XfMs(ChunkColliders.ShiftTicks) / shifts:0.000} ms per shift");
                }
                if (_rebase > 0) RtCheck("exactly one shift happened", _terrain.ShiftCount == 1 && _shiftsSeen == 1, $"{_terrain.ShiftCount}");
                RtCheck("no loads, meshes, evictions or collider rebuilds were caused by the shift", s1 == _rtS0, $"before {_rtS0} after {s1}");
                var from = _cam.GlobalPosition;
                bool ok = _terrain.RaycastVoxels(from, from + Vector3.Down * 30f, out var hit);
                RtCheck("raycast hits the same absolute voxel and material", ok && hit.Voxel == _rtVoxel0 && hit.Material == _rtMat0, $"{hit.Voxel} vs {_rtVoxel0}");
                RtCheck("raycast hit point agrees (absolute, double)", ok && Vector3d.Abs(hit.Point, off).Dist(_rtHitAbs0) < 0.002, $"{Vector3d.Abs(hit.Point, off).Dist(_rtHitAbs0) * 1000:0.000} mm");
                var r = GetWorld3D().DirectSpaceState.IntersectRay(PhysicsRayQueryParameters3D.Create(from, from + Vector3.Down * 30f));
                var physAbs = r.Count > 0 ? Vector3d.Abs(r["position"].AsVector3(), off) : default;
                RtCheck("physics ray hits the same absolute point", r.Count > 0 && physAbs.Dist(_rtPhysAbs0) < 0.005, $"{physAbs.Dist(_rtPhysAbs0) * 1000:0.000} mm");
                RtCheck("collider surface agrees with rendered voxel surface", r.Count > 0 && ok && physAbs.Dist(Vector3d.Abs(hit.Point, off)) < 0.01, $"{physAbs.Dist(Vector3d.Abs(hit.Point, off)) * 1000:0.000} mm");
                var pr2 = RtProbe();
                GD.Print($"PERF | rebasetest probe after shift (origin {_terrain.OriginVoxels}, camera world {_cam.GlobalPosition}): physics vs voxel hit height error mean {pr2.MeanErr * 1000:0.000} mm max {pr2.MaxErr * 1000:0.000} mm over {pr2.N} rays");
                var carvedWorld = _rtCarveAbs - off;
                RtCheck("earlier carve is still carved at the same absolute spot", !_terrain.IsSolidAt(carvedWorld) && _terrain.MaterialAt(carvedWorld) == 0);
                var side = carvedWorld + new Vector3(1.5f, -0.3f, 0f);
                bool solidSide = _terrain.IsSolidAt(side);
                var wv = _terrain.WorldToVoxel(carvedWorld);
                RtCheck("WorldToVoxel/VoxelToWorld round trip", _terrain.WorldToVoxel(_terrain.VoxelToWorld(wv)) == wv && (_terrain.VoxelToWorld(wv) - carvedWorld).Length() < 0.1f, $"{wv}");
                // a new carve after the shift: carve + IsSolidAt + RaycastVoxels agree
                var p2 = hit.Point + new Vector3(0.9f, -0.05f, 0.4f);
                bool ray2 = _terrain.RaycastVoxels(p2 + Vector3.Up * 3f, p2 + Vector3.Down * 3f, out var h2);
                var q = h2.Point + Vector3.Down * 0.05f;
                bool b2 = _terrain.IsSolidAt(q);
                var c2 = _terrain.Carve(q, 0.4f, 200, false);
                RtCheck("carve after the shift edits the voxels IsSolidAt and the ray see", ray2 && b2 && c2.Removed > 0 && !_terrain.IsSolidAt(q) && _terrain.RaycastVoxels(h2.Point + Vector3.Up * 3f, h2.Point + Vector3.Down * 3f, out var h3) && h3.Distance > h2.Distance + 0.1f, $"removed {c2.Removed}");
                // camera creep: 0.1 mm per step for 200 steps; how far the camera node's stored float position is from the exact absolute position
                var camSaved = _cam.GlobalPosition;
                double maxErr = 0, absX = (double)camSaved.X + _terrain.OriginOffset.X;
                var offNow = _terrain.OriginOffset;
                for (int i = 0; i < 200; i++)
                {
                    absX += 0.0001;
                    _cam.GlobalPosition = new Vector3((float)(absX - offNow.X), _cam.GlobalPosition.Y, _cam.GlobalPosition.Z);
                    maxErr = Math.Max(maxErr, Math.Abs((_cam.GlobalPosition.X + (double)offNow.X) - absX));
                }
                GD.Print($"PERF | rebasetest camera creep (200 steps of 0.1 mm at absolute x {absX:0.0} m): max position error of the node's float transform {maxErr * 1000:0.0000} mm (float spacing at that coordinate {MathF.BitIncrement(MathF.Abs(_cam.GlobalPosition.X)) - MathF.Abs(_cam.GlobalPosition.X):0.0000} m)");
                _cam.GlobalPosition = camSaved;
                _rtStep = 3; _frame = 0;
                break;
            }
            case 3:
            {
                if (_frame < 30) return;
                if (_shot != null) Shot("after");
                GD.Print($"PERF | rebasetest {(_rtFails == 0 ? "PASS" : "FAIL " + _rtFails)}");
                _terrain.Stop();
                GetTree().Quit();
                _done = true;
                break;
            }
        }
    }
    private Vector3 _rtCam0;
    private Basis _rtCamBasis;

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
        if (_soak) { SoakSample(_flown); _soakLive1 = LiveHeap(); }
        _whyLine = RemeshWhyLine();
        _fastLine = $"PERF | stream flight end: direct encoding fast path {RegionSurface.FastPath} (compact {RegionSurfaceCompact.FastPath}); surface uploads {VoxelKitStats.SrvMeshAdds}, of them through the array path {VoxelKitStats.SrvSlowPathAdds}";
        _serverLine = $"PERF | stream pre-draw split, ms per 30 s flight: encode loop {VoxelKitStats.Ms(VoxelKitStats.TerrainEncodeTicks - VoxelKitStats.SurfaceVariantTicks):0}, native arrays {VoxelKitStats.Ms(VoxelKitStats.SurfaceVariantTicks):0}, MeshAddSurface {VoxelKitStats.Ms(VoxelKitStats.SrvMeshAddTicks):0}, MeshClear {VoxelKitStats.Ms(VoxelKitStats.SrvMeshClearTicks):0}, mesh create+material {VoxelKitStats.Ms(VoxelKitStats.SrvMeshMiscTicks):0}, instance create {VoxelKitStats.Ms(VoxelKitStats.SrvInstTicks):0} ({VoxelKitStats.SrvCreates}), frees {VoxelKitStats.Ms(VoxelKitStats.SrvFreeTicks):0} ({VoxelKitStats.SrvFrees}), AO fill {VoxelKitStats.Ms(VoxelKitStats.AoFillTicks):0}, AO texture update {VoxelKitStats.Ms(VoxelKitStats.SrvTexTicks):0} ({VoxelKitStats.SrvTexUpdates}); chunks in rebuilt regions {VoxelKitStats.TerrainRebuiltChunks}, chunk shows {VoxelKitStats.TerrainShows} ({VoxelKitStats.TerrainShowVerts / 1000} k vertices; first shows {VoxelKitStats.TerrainShowsNew} with {VoxelKitStats.TerrainShowNewVerts / 1000} k), hides {VoxelKitStats.TerrainHides}; draw (pre-draw end to post-draw) {VoxelKitStats.Ms(_drawTicks):0} ms; colliders built {VoxelKitStats.Colliders} in {VoxelKitStats.Ms(VoxelKitStats.ColliderTicks):0} ms (ShapeSetData {VoxelKitStats.Ms(VoxelKitStats.ColliderShapeTicks):0}, face array {VoxelKitStats.Ms(VoxelKitStats.ColliderVariantTicks):0}, body calls {VoxelKitStats.Ms(VoxelKitStats.ColliderBodyTicks):0} of which add shape of a new body {VoxelKitStats.Ms(VoxelKitStats.ColliderAddTicks):0}, pick {VoxelKitStats.Ms(VoxelKitStats.ColliderPickTicks):0}), skipped {VoxelKitStats.ColliderSkipped}; GC pause {GC.GetTotalPauseDuration().TotalMilliseconds - _gcPause0:0} ms";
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
        _probeSets++;
        var (wanted, holes, _) = ProbeSet(true);
        _probes += wanted; _holes += holes;
    }

    /// <summary>One probe set: ground points on 24 rays at 10 m to 4 km around the camera; counts those some level wants (and those within 60 m)
    /// and those of them no level shows (holes). <paramref name="record"/>: also tally the hole kinds.</summary>
    private (int Wanted, int Holes, int Near) ProbeSet(bool record)
    {
        int nWanted = 0, nHoles = 0, nNear = 0;
        var res = _terrain.Residency;
        if (res == null) return (0, 0, 0);
        var lay = res.Layout;
        const int dirs = 24;
        float[] dist = { 10, 30, 60, 120, 250, 500, 1000, 2000, 4000 };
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
                nWanted++;
                if (d <= 60) nNear++;
                if (!shown)
                {
                    nHoles++;
                    if (!record) continue;
                    for (int n = 0; n < lay.Levels; n++)
                    {
                        var c = new Int3(wx >> (5 + n), lo >> (5 + n), wz >> (5 + n));
                        if (!lay.IsDesired(n, c)) continue;
                        string key = $"L{n} {(res.StateOf(n, c)?.ToString() ?? "no record")} at {d} m";
                        _holeKinds[key] = _holeKinds.GetValueOrDefault(key) + 1;
                    }
                }
            }
        return (nWanted, nHoles, nNear);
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
        if (_rebase > 0)
        {
            double msF(long t) => t * 1000.0 / Stopwatch.Frequency;
            GD.Print($"PERF | rebase threshold {_rebase} m: {_terrain.ShiftCount} shifts, origin {_terrain.OriginVoxels}, offset {_terrain.OriginOffset}; instance transform pass {msF(ChunkRenderer.XfApplyTicks) / Math.Max(1, ChunkRenderer.XfApplyCount):0.000} ms avg over {ChunkRenderer.XfApplyCount} passes, collider body moves {msF(ChunkColliders.ShiftTicks) / Math.Max(1, _terrain.ShiftCount):0.000} ms avg per shift; node ms in the frame after each shift: {string.Join(", ", _shiftAt.Where(i => i < _nodeMs.Count).Select(i => _nodeMs[i].ToString("0.00")))}");
        }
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
        if (_soak) SoakReport();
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
