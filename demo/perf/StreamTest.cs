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
    private bool _ao = true, _occ, _compact;
    private string? _shot;
    private VoxelTerrain _terrain = null!;
    private Camera3D _cam = null!;
    private HeightmapGenerator _gen = null!;
    private Vector3 _pos;
    private int _frame;
    private long _lastTs, _startTs, _flightStartTs;
    private bool _loaded, _flying, _done;
    private double _timeToDetail;
    private double _flown;
    private readonly List<double> _frameMs = new(), _resMs = new(), _evMs = new(), _colMs = new(), _totMs = new();
    private long _pRes, _pEv, _pCol, _pTot;
    private int _gc0, _gc1, _gc2;
    private long _alloc0;
    private int _probes, _holes, _probeSets;
    private int _shotStep;
    private bool _trace, _self;
    private int _selfStep;
    private Vector3 _selfPoint;
    private string _selfPath = "";

    public override void _Ready()
    {
        foreach (var a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--speed=")) _speed = float.Parse(a[8..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--seconds=")) _seconds = float.Parse(a[10..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--ao=")) _ao = a[5..] != "0";
            else if (a.StartsWith("--occlusion=")) _occ = a[12..] == "1";
            else if (a == "--compact=1") _compact = true;
            else if (a == "--trace") _trace = true;
            else if (a == "--selftest") _self = true;
            else if (a.StartsWith("--screenshot=")) _shot = a[13..];
        }
        VoxelKitStats.Enabled = true;
        _gen = TerrainWorld.CreateGenerator();
        _selfPath = $"user://voxelkit_selftest_{Stopwatch.GetTimestamp()}";
        _terrain = new VoxelTerrain { Name = "VoxelTerrain", ShaderAo = _ao, OcclusionCulling = _occ, CompactVertices = _compact, SavePath = _self ? _selfPath : null };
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
        _terrain.Start(_gen, TerrainWorld.CreatePalette(), TerrainWorld.VoxelSize);
        GD.Print($"PERF | stream: speed {_speed} m/s, {_seconds} s, ao={_ao} occlusion={_occ} compact={_compact}");
    }

    private void OnLoaded()
    {
        _loaded = true;
        _timeToDetail = Stopwatch.GetElapsedTime(_startTs).TotalMilliseconds;
        var st = _terrain.GetStreamStats()!;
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
            VoxelKitStats.Reset();
            (_pRes, _pEv, _pCol, _pTot) = (0, 0, 0, 0);
            return;
        }

        // fly (after this node's _Process the terrain, with a later priority, reads the camera)
        float dt = (float)delta;
        _pos += new Vector3(_speed, 0, _speed * 0.3f) * dt;
        _pos.Y = TerrainWorld.GroundY(_gen, _pos.X, _pos.Z) + 6f;
        _cam.Position = _pos;
        _flown += dt;

        _frameMs.Add(frameMs);
        _resMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainResidencyTicks - _pRes));
        _evMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainEventTicks - _pEv));
        _colMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainColliderTicks - _pCol));
        _totMs.Add(VoxelKitStats.Ms(VoxelKitStats.TerrainTicks - _pTot));
        _pRes = VoxelKitStats.TerrainResidencyTicks; _pEv = VoxelKitStats.TerrainEventTicks; _pCol = VoxelKitStats.TerrainColliderTicks; _pTot = VoxelKitStats.TerrainTicks;
        if (_frame % 15 == 0) ProbeHoles();
        if (_shot != null && _shotStep == 2 && _flown > _seconds * 0.5) { Shot("flight"); _shotStep = 3; }
        if (_flown >= _seconds) Finish();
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
                _terrain.Start(_gen, TerrainWorld.CreatePalette(), TerrainWorld.VoxelSize);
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
                if (!shown) _holes++;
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
        var st = _terrain.GetStreamStats();
        int spikes = _frameMs.Count(m => m > 33.4);
        GD.Print($"PERF | stream {_speed} m/s over {_flown:0.0} s, {_frameMs.Count} frames");
        GD.Print($"PERF | stream frame ms avg {fa:0.00} p99 {f99:0.00} max {fm:0.00}; frames over 33 ms: {spikes}");
        GD.Print($"PERF | stream main-thread ms (avg/p99/max): terrain total {ta:0.00}/{t99:0.00}/{tm:0.00}; residency update {ra:0.00}/{r99:0.00}/{rm:0.00}; events+render copy {ea:0.00}/{e99:0.00}/{em:0.00}; colliders {ca:0.00}/{c99:0.00}/{cm:0.00}");
        if (st != null)
            GD.Print($"PERF | stream resident {st.Resident.Sum()} ({string.Join("/", st.Resident)}), displayed {string.Join("/", st.Displayed)}, payload {st.PayloadBytes / 1048576.0:0.0} MB, colliders {_terrain.ColliderCount}, regions {_terrain.RenderCounts.Regions}, pending: requested {st.Requested} generating {st.Generating} meshing {st.MeshPending} evict backlog {st.EvictBacklog}");
        GD.Print($"PERF | stream holes {_holes} of {_probes} wanted ground samples ({_probeSets} probe sets)");
        GD.Print($"PERF | stream GC during flight gen0 {GC.CollectionCount(0) - _gc0} gen1 {GC.CollectionCount(1) - _gc1} gen2 {GC.CollectionCount(2) - _gc2}, allocated {(GC.GetTotalAllocatedBytes() - _alloc0) / 1048576.0:0.0} MB");
        _terrain.Stop();
        GetTree().Quit();
    }

    private void Shot(string tag)
    {
        var img = GetViewport().GetTexture().GetImage();
        img.SavePng($"{_shot}.{tag}.png");
        GD.Print($"PERF | stream screenshot {tag} {img.GetWidth()}x{img.GetHeight()}");
    }
}
