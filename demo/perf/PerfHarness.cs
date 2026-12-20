using System.Diagnostics;
using System.Globalization;
using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// In-engine performance harness (not part of the add-on). Builds the bench scene, loads it into a VoxelWorld, waits for
/// the initial pass, then carves N spheres (a few per frame) and prints the main-thread cost. See docs/performance.md,
/// "In-engine harness". User args (after "--"): --carves=N --per-frame=N --radius=M --ao=0|1.
/// </summary>
public partial class PerfHarness : Node3D
{
    private VoxelWorld _world = null!;
    private Camera3D _camera = null!;
    private int _carves = 200, _perFrame = 4, _shaderAo = 1, _hash;
    private float _radius = 1f, _cluster;
    private int _sub = 1;
    private bool _hot = true, _compact;
    private float _liveVariation = -1f; // --variation=v: set on Conversions.SharedMaterial after the load (tests live uniform changes)
    private string? _raysPath, _shotPath;
    private string _scene = "bench";
    private bool _occlusion, _poses, _cullHide;
    private int _gpuFrames = 120;
    private readonly List<(Vector3 Pos, Vector3 Look)> _poseList = new();
    private int _poseIndex, _poseFrame;
    private readonly List<double> _gpuMs = new(), _cpuMs = new();

    private enum Phase { Loading, Settle, Carving, Drain, Merge, Poses, Done }
    private Phase _phase = Phase.Loading;
    private readonly List<Vector3> _points = new();
    private int _next, _quiet, _frame;
    private long _lastFrameTs;
    private readonly List<double> _frameMs = new(), _applyMs = new();
    private long _lastApplyTicks, _lastWorldTicks;
    private long _allocStart;
    private int _gcStart;
    private long _statApplyStart;
    private long _loadStartTs;
    private long _carveStartTs;
    private int _settleFrames, _mergeFrames;

    public override void _Ready()
    {
        if (OS.GetCmdlineUserArgs().Contains("--lodtest"))
        {
            // LOD rendering check instead of the perf run (see LodTest).
            SetProcess(false);
            AddChild(new LodTest());
            return;
        }
        if (OS.GetCmdlineUserArgs().Contains("--encodertest"))
        {
            // VoxelSurfaceEncoder equivalence and cost check (see EncoderTest).
            SetProcess(false);
            AddChild(new EncoderTest());
            return;
        }
        if (OS.GetCmdlineUserArgs().Contains("--visibilitytest"))
        {
            // VoxelWorld Visible / Layers forwarding check (see VisibilityTest).
            SetProcess(false);
            AddChild(new VisibilityTest());
            return;
        }
        if (OS.GetCmdlineUserArgs().Contains("--chunkvistest"))
        {
            // per-chunk visibility + material override check (see ChunkVisTest).
            SetProcess(false);
            AddChild(new ChunkVisTest());
            return;
        }
        if (OS.GetCmdlineUserArgs().Contains("--scene=aoshots"))
        {
            // deterministic stills for pixel comparisons (see AoShotTest)
            SetProcess(false);
            AddChild(new AoShotTest());
            return;
        }
        if (OS.GetCmdlineUserArgs().Contains("--scene=seams"))
        {
            // LOD seam crack test (see SeamTest).
            SetProcess(false);
            AddChild(new SeamTest());
            return;
        }
        if (OS.GetCmdlineUserArgs().Contains("--scene=stream"))
        {
            // Streaming terrain flight instead of the VoxelWorld run (see StreamTest).
            SetProcess(false);
            AddChild(new StreamTest());
            return;
        }
        foreach (var a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--carves=")) _carves = int.Parse(a[9..]);
            else if (a.StartsWith("--per-frame=")) _perFrame = int.Parse(a[12..]);
            else if (a.StartsWith("--radius=")) _radius = float.Parse(a[9..], System.Globalization.CultureInfo.InvariantCulture);
            else if (a == "--hash") _hash = 1;
            else if (a == "--hot=0") _hot = false;
            else if (a.StartsWith("--scene=")) _scene = a[8..];
            else if (a.StartsWith("--occlusion=")) _occlusion = a[12..] == "1";
            else if (a == "--poses") _poses = true;
            else if (a.StartsWith("--gpu-frames=")) _gpuFrames = int.Parse(a[13..]);
            else if (a == "--cullmode=hide") _cullHide = true;
            else if (a == "--compact=1") _compact = true;
            else if (a.StartsWith("--variation=")) _liveVariation = float.Parse(a[12..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--screenshot=")) _shotPath = a[13..];
            else if (a.StartsWith("--cluster=")) _cluster = float.Parse(a[10..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--sub=")) _sub = int.Parse(a[6..]);
            else if (a.StartsWith("--rays=")) _raysPath = a[7..];
            else if (a == "--verify") { RegionSurface.VerifyAlways = true; RegionSurfaceCompact.VerifyAlways = true; ChunkMeshCopy.VerifyPacked = true; }
            else if (a.StartsWith("--ao=")) _shaderAo = int.Parse(a[5..]);
        }
        VoxelKitStats.Enabled = true;
        if (_hash != 0) ChunkRenderer.DebugHashes = new();
        _world = new VoxelWorld { Name = "VoxelWorld", ShaderAo = _shaderAo != 0, CollisionSubdivision = _sub, HotChunks = _hot, CompactVertices = _compact, OcclusionCulling = _occlusion };
        _compactMode = _compact;
        AddChild(_world);
        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-55, -35, 0), ShadowEnabled = true });
        _camera = new Camera3D { Position = new Vector3(15, 14, 15), Far = 200f };
        AddChild(_camera);
        _camera.LookAt(new Vector3(15, 3, 15) + new Vector3(0.01f, 0, 0.01f));

        var volume = _scene == "cave" ? new VoxelVolume(new Int3(24, 5, 24)) : VoxelKit.Bench.BenchScene.CreateVolume();
        if (_scene == "cave") BuildCave(volume);
        else
        {
            VoxelKit.Bench.BenchScene.Build(volume);
            _poseList.Add((new Vector3(15, 14, 15), new Vector3(15.01f, 3, 15.01f)));
            _poseList.Add((new Vector3(4, 6, 26), new Vector3(20, 3, 10)));
            _poseList.Add((new Vector3(27, 5, 5), new Vector3(10, 4, 22)));
            _poseList.Add((new Vector3(15, 4.5f, 15), new Vector3(2, 4, 28)));
            _poseList.Add((new Vector3(2, 9, 2), new Vector3(28, 2, 28)));
            _poseList.Add((new Vector3(20, 3.5f, 25), new Vector3(20, 4, 5)));
        }
        if (_cullHide) ChunkRenderer.DebugCullHide = true;
        if (_scene == "cave")
        {
            AddChild(new WorldEnvironment
            {
                Environment = new Godot.Environment
                {
                    BackgroundMode = Godot.Environment.BGMode.Color,
                    BackgroundColor = new Color(0.05f, 0.05f, 0.08f),
                    AmbientLightSource = Godot.Environment.AmbientSource.Color,
                    AmbientLightColor = new Color(0.8f, 0.85f, 1f),
                    AmbientLightEnergy = 0.5f,
                },
            });
            _camera.AddChild(new OmniLight3D { OmniRange = 9f, LightEnergy = 2f, ShadowEnabled = true });
        }
        _loadStartTs = Stopwatch.GetTimestamp();
        _world.Load(volume, VoxelKit.Bench.BenchScene.CreatePalette(), VoxelKit.Bench.BenchScene.VoxelSize);
        GD.Print($"PERF | scene built, {volume.NonEmptyChunks().Count()} chunks, shaderAo={_shaderAo} compact={_compact}");
    }

    public override void _Process(double delta)
    {
        long now = Stopwatch.GetTimestamp();
        double frameMs = _lastFrameTs == 0 ? 0 : (now - _lastFrameTs) * 1000.0 / Stopwatch.Frequency;
        _lastFrameTs = now;
        _frame++;
        switch (_phase)
        {
            case Phase.Loading:
                if (_world.IsLoaded)
                {
                    GD.Print($"PERF | loaded in {Stopwatch.GetElapsedTime(_loadStartTs).TotalMilliseconds:0} ms; fast path {FastPathState()}");
                    _phase = Phase.Settle;
                }
                break;
            case Phase.Settle:
                if (++_settleFrames >= 60 && _poses) BeginPoses();
                else if (_settleFrames >= 60) { CastRays("before"); Shot("before"); if (_liveVariation >= 0) Conversions.SharedMaterial.SetShaderParameter("variation", _liveVariation); BeginCarving(); }
                break;
            case Phase.Carving:
                RecordFrame(frameMs);
                for (int i = 0; i < _perFrame && _next < _points.Count; i++)
                    _world.Carve(_points[_next++], _radius, 200, spawnDebris: false);
                if (_next >= _points.Count) _phase = Phase.Drain;
                break;
            case Phase.Drain:
                RecordFrame(frameMs);
                if (_world.PendingChunks == 0) _quiet++; else _quiet = 0;
                if (_quiet >= 20) Finish();
                break;
            case Phase.Poses:
                StepPoses();
                break;
            case Phase.Merge:
                // Settled: the scheduler has no pending or in-flight job, the renderer has nothing dirty and every hot chunk
                // is merged back, for 30 frames in a row (and at least 120 frames since the carves ended).
                _mergeFrames++;
                if (_world.PendingChunks == 0 && _world.RenderIdle) _quiet++; else _quiet = 0;
                if (_quiet >= 30 && _mergeFrames >= 120) FinishHash();
                break;
        }
    }

    // ------------------------------------------------------------------ cave scene and camera poses (P1.11 cave culling)

    /// <summary>Deterministic cave system: solid rock up to 32 voxels below the top of a 24 x 5 x 24 chunk volume (61 x 13 x 61 m) with 24 winding tunnels (radius 4.5 to 6 voxels, about 0.4 m),
    /// chambers along them, and a vertical shaft from the first tunnel to the open surface so the sun reaches in. Fills the
    /// camera poses with spots inside the first tunnel.</summary>
    private void BuildCave(VoxelVolume v)
    {
        var size = v.Size;
        const float vs = VoxelKit.Bench.BenchScene.VoxelSize;
        const int Rock = VoxelKit.Bench.BenchScene.Rock, Bedrock = VoxelKit.Bench.BenchScene.Bedrock;
        int top = size.Y - 32;
        v.FillBox(Int3.Zero, new Int3(size.X, VoxelKit.Bench.BenchScene.BedrockLayers, size.Z), (byte)Bedrock);
        v.FillBox(new Int3(0, VoxelKit.Bench.BenchScene.BedrockLayers, 0), new Int3(size.X, top, size.Z), (byte)Rock);
        var rng = new Random(31337);
        for (int w = 0; w < 24; w++)
        {
            var p = new System.Numerics.Vector3(rng.Next(60, size.X - 60), rng.Next(25, top - 20), rng.Next(60, size.Z - 60));
            var heading = Norm(new System.Numerics.Vector3((float)rng.NextDouble() - 0.5f, 0f, (float)rng.NextDouble() - 0.5f));
            if (w == 0)
                for (float y = p.Y; y < top + 4; y += 2f) Stamps.Sphere(v, new System.Numerics.Vector3(p.X, y, p.Z), 6f, 0);
            for (int s = 0; s < 170; s++)
            {
                Stamps.Sphere(v, p, 4.5f + (float)rng.NextDouble() * 1.5f, 0);
                if (s % 40 == 20) Stamps.Sphere(v, p, 12f + rng.Next(5), 0);
                if (w == 0) _poseCandidates.Add(p);
                heading += new System.Numerics.Vector3((float)rng.NextDouble() - 0.5f, ((float)rng.NextDouble() - 0.5f) * 0.4f, (float)rng.NextDouble() - 0.5f) * 0.7f;
                heading.Y = Math.Clamp(heading.Y, -0.35f, 0.35f);
                heading = Norm(heading);
                p += heading * 2.5f;
                if (p.X < 24 || p.X > size.X - 24) { heading.X = -heading.X; p.X = Math.Clamp(p.X, 24, size.X - 24); }
                if (p.Z < 24 || p.Z > size.Z - 24) { heading.Z = -heading.Z; p.Z = Math.Clamp(p.Z, 24, size.Z - 24); }
                if (p.Y < 16 || p.Y > top - 16) { heading.Y = -heading.Y; p.Y = Math.Clamp(p.Y, 16, top - 16); }
            }
        }
        foreach (int s in new[] { 4, 30, 60, 85, 105, 125, 140, 160 })
        {
            var a = _poseCandidates[s] * vs;
            var b = _poseCandidates[s + 8] * vs;
            _poseList.Add((new Vector3(a.X, a.Y, a.Z), new Vector3(b.X, b.Y, b.Z)));
        }
        // camera starts in the first tunnel
        var c0 = _poseList[0];
        _camera.Position = c0.Pos;
        _camera.LookAt(c0.Look);
    }

    private readonly List<System.Numerics.Vector3> _poseCandidates = new();

    private static System.Numerics.Vector3 Norm(System.Numerics.Vector3 v) => v.LengthSquared() < 1e-9f ? System.Numerics.Vector3.UnitX : System.Numerics.Vector3.Normalize(v);

    private void BeginPoses()
    {
        RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);
        VoxelKitStats.Reset();
        _poseIndex = 0;
        _poseFrame = 0;
        _gpuMs.Clear();
        _cpuMs.Clear();
        GD.Print($"PERF | poses: scene={_scene} occlusion={_occlusion} cullmode={(_cullHide ? "hide" : "shadows-only")} {_poseList.Count} poses, {_gpuFrames} frames each");
        SetPose(0);
        _phase = Phase.Poses;
    }

    private void SetPose(int i)
    {
        _camera.Position = _poseList[i].Pos;
        _camera.LookAt(_poseList[i].Look);
        _poseFrame = 0;
        _gpuMs.Clear();
        _cpuMs.Clear();
    }

    private void StepPoses()
    {
        const int Warm = 30;
        if (++_poseFrame <= Warm) return;
        var rid = GetViewport().GetViewportRid();
        _gpuMs.Add(RenderingServer.ViewportGetMeasuredRenderTimeGpu(rid));
        _cpuMs.Add(RenderingServer.ViewportGetMeasuredRenderTimeCpu(rid));
        if (_gpuMs.Count < _gpuFrames) return;

        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var (drawn, total) = _world.DebugCullCounts();
        var vp = GetViewport();
        long objs = vp.GetRenderInfo(Viewport.RenderInfoType.Visible, Viewport.RenderInfo.ObjectsInFrame);
        long prims = vp.GetRenderInfo(Viewport.RenderInfoType.Visible, Viewport.RenderInfo.PrimitivesInFrame);
        long draws = vp.GetRenderInfo(Viewport.RenderInfoType.Visible, Viewport.RenderInfo.DrawCallsInFrame);
        long sObjs = vp.GetRenderInfo(Viewport.RenderInfoType.Shadow, Viewport.RenderInfo.ObjectsInFrame);
        long sDraws = vp.GetRenderInfo(Viewport.RenderInfoType.Shadow, Viewport.RenderInfo.DrawCallsInFrame);
        string chunks = _world.DebugCuller is { } cu ? $"{cu.VisibleCount}/{cu.ChunkCount}" : "off";
        GD.Print($"PERF | pose {_poseIndex}: gpu {_gpuMs.Average():0.000} ms (p50 {Percentile(_gpuMs, 0.5):0.000}) cpu {_cpuMs.Average():0.000} ms | instances drawn {drawn}/{total} | main pass objects {objs} prims {prims} draws {draws} | shadow objects {sObjs} draws {sDraws} | chunks visible {chunks}");
        Shot($"pose{_poseIndex}");
        if (++_poseIndex < _poseList.Count) { SetPose(_poseIndex); return; }

        double cullMs = VoxelKitStats.Ms(VoxelKitStats.CullTicks);
        GD.Print($"PERF | cull searches during poses: {VoxelKitStats.CullRuns}, {cullMs:0.000} ms total ({cullMs / Math.Max(1, VoxelKitStats.CullRuns):0.000} ms each, search + instance update)");
        CullSearchBench();
        _phase = Phase.Done;
        GetTree().Quit();
    }

    /// <summary>Times the chunk search alone on this world's grid, from the first pose.</summary>
    private void CullSearchBench()
    {
        var vol = _world.Volume!;
        var culler = new CaveCuller(vol.SizeInChunks);
        var n = vol.SizeInChunks;
        for (int z = 0; z < n.Z; z++) for (int y = 0; y < n.Y; y++) for (int x = 0; x < n.X; x++)
            culler.SetConnectivity(new Int3(x, y, z), ChunkConnectivity.Compute(vol, new Int3(x, y, z)));
        var p = _poseList[0].Pos / (VoxelVolume.ChunkSize * _world.VoxelSize);
        var cell = new Int3((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));
        for (int i = 0; i < 200; i++) culler.Run(cell);
        long t0 = Stopwatch.GetTimestamp();
        const int Reps = 5000;
        for (int i = 0; i < Reps; i++) culler.Run(cell);
        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds / Reps;
        GD.Print($"PERF | search alone on {culler.ChunkCount} chunks: {ms * 1000:0.0} us per run, {culler.VisibleCount} chunks reached from {cell}");
    }

    private static bool _compactMode;

    private static string FastPathState()
    {
        // RegionSurface is internal to the assembly; the demo compiles into the same assembly.
        if (_compactMode) return RegionSurfaceCompact.Calibrated ? "compact " + RegionSurfaceCompact.FastPath : "not calibrated yet";
        return RegionSurface.Calibrated ? RegionSurface.FastPath.ToString() : "not calibrated yet";
    }

    private void BeginCarving()
    {
        // deterministic points: rays straight down at a fixed lattice-with-jitter, hit points of the loaded world
        var rng = new Random(4242);
        var size = _world.Volume!.Size;
        float vs = _world.VoxelSize;
        float wx = size.X * vs, wz = size.Z * vs;
        int guard = 0;
        while (_points.Count < _carves && guard++ < _carves * 50)
        {
            float span = _cluster > 0 ? _cluster : wx - 4f, spanZ = _cluster > 0 ? _cluster : wz - 4f;
            float x = 2f + (float)rng.NextDouble() * span, z = 2f + (float)rng.NextDouble() * spanZ;
            if (_world.RaycastVoxels(new Vector3(x, size.Y * vs + 1f, z), new Vector3(x, -1f, z), out var hit) && hit.Material != 1)
                _points.Add(hit.Point);
        }
        GD.Print($"PERF | {_points.Count} carve points; starting");
        // let the load-time garbage go before measuring
        GC.Collect();
        GC.WaitForPendingFinalizers();
        _lastApplyTicks = VoxelKitStats.ApplyTicks;
        _lastWorldTicks = VoxelKitStats.WorldProcessTicks;
        _statApplyStart = VoxelKitStats.ApplyTicks;
        VoxelKitStats.Reset();
        _lastApplyTicks = 0;
        _lastWorldTicks = 0;
        _gcStart = GC.CollectionCount(0);
        _allocStart = GC.GetAllocatedBytesForCurrentThread();
        _carveStartTs = Stopwatch.GetTimestamp();
        _frameMs.Clear();
        _applyMs.Clear();
        _phase = Phase.Carving;
    }

    private void RecordFrame(double frameMs)
    {
        _frameMs.Add(frameMs);
        // main-thread cost of the previous frame's apply + region upload (counters are updated in this frame's world
        // _Process / FramePreDraw, so the delta read here covers the previous frame)
        long a = VoxelKitStats.ApplyTicks, w = VoxelKitStats.WorldProcessTicks;
        _applyMs.Add(VoxelKitStats.Ms((a - _lastApplyTicks) + 0));
        _lastApplyTicks = a;
        _lastWorldTicks = w;
    }

    /// <summary>10k deterministic rays (jittered grid straight down, plus slanted ones) against the physics world; hits are
    /// written to "<--rays path>.tag" for diffing between configurations.</summary>
    private void CastRays(string tag)
    {
        if (_raysPath == null) return;
        var space = GetWorld3D().DirectSpaceState;
        var rng = new Random(777);
        var size = _world.Volume!.Size;
        float vs = _world.VoxelSize, wx = size.X * vs, wy = size.Y * vs, wz = size.Z * vs;
        var sb = new System.Text.StringBuilder();
        int hits = 0;
        for (int i = 0; i < 10000; i++)
        {
            var from = new Vector3((float)rng.NextDouble() * wx, wy + 1f, (float)rng.NextDouble() * wz);
            var to = i % 2 == 0
                ? new Vector3(from.X, -1f, from.Z)
                : new Vector3((float)rng.NextDouble() * wx, (float)rng.NextDouble() * wy * 0.3f, (float)rng.NextDouble() * wz);
            var r = space.IntersectRay(PhysicsRayQueryParameters3D.Create(from, to));
            if (r.Count == 0) { sb.Append("miss\n"); continue; }
            hits++;
            var p = (Vector3)r["position"];
            sb.Append(CultureInfo.InvariantCulture, $"{p.X:0.00000} {p.Y:0.00000} {p.Z:0.00000}\n");
        }
        System.IO.File.WriteAllText($"{_raysPath}.{tag}", sb.ToString());
        GD.Print($"PERF | rays {tag}: {hits} hits of 10000");
    }

    /// <summary>--screenshot=path: saves the viewport as path.tag.png (use a visible window; compare PNGs between builds).</summary>
    private void Shot(string tag)
    {
        if (_shotPath == null) return;
        var img = GetViewport().GetTexture().GetImage();
        img.SavePng($"{_shotPath}.{tag}.png");
        GD.Print($"PERF | screenshot {tag} {img.GetWidth()}x{img.GetHeight()}");
    }

    private static double Percentile(List<double> v, double p)
    {
        if (v.Count == 0) return 0;
        var s = v.OrderBy(x => x).ToList();
        return s[Math.Min(s.Count - 1, (int)Math.Ceiling(p * s.Count) - 1)];
    }

    private void Finish()
    {
        long alloc = GC.GetAllocatedBytesForCurrentThread() - _allocStart;
        int gc0 = GC.CollectionCount(0) - _gcStart;
        double wall = Stopwatch.GetElapsedTime(_carveStartTs).TotalMilliseconds;
        int n = Math.Max(1, _points.Count);
        double apply = VoxelKitStats.Ms(VoxelKitStats.ApplyTicks);
        double server = VoxelKitStats.Ms(VoxelKitStats.MeshServerTicks);
        double arrays = VoxelKitStats.Ms(VoxelKitStats.ArraysTicks);
        double faces = VoxelKitStats.Ms(VoxelKitStats.FacesTicks);
        double world = VoxelKitStats.Ms(VoxelKitStats.WorldProcessTicks);
        double coll = VoxelKitStats.Ms(VoxelKitStats.ColliderTicks);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        GD.Print("PERF | ---- summary ----");
        GD.Print($"PERF | carves {_points.Count} (r={_radius} m), frames {_frameMs.Count}, wall {wall:0} ms, chunks applied {VoxelKitStats.Applies}, vertices {VoxelKitStats.Vertices}");
        GD.Print($"PERF | main apply total {apply:0.00} ms ({apply / n:0.000} ms/carve)  [copy {arrays:0.00} ms/{arrays / n:0.000}, region encode+server {server:0.00} ms/{server / n:0.000}]");
        GD.Print($"PERF | collision faces {faces:0.00} ms ({VoxelKitStats.CollisionVertices * 12 / 1024} KiB of Vector3[]), colliders {coll:0.00} ms ({VoxelKitStats.Colliders} builds, {VoxelKitStats.ColliderSkipped} skipped; {coll / n:0.000} ms/carve) [variant {VoxelKitStats.Ms(VoxelKitStats.ColliderVariantTicks):0.00}, ShapeSetData {VoxelKitStats.Ms(VoxelKitStats.ColliderShapeTicks):0.00}, body/xf {VoxelKitStats.Ms(VoxelKitStats.ColliderBodyTicks):0.00}], world _Process total {world:0.00} ms");
        GD.Print($"PERF | main-thread managed alloc {alloc / 1024.0:0} KiB ({alloc / 1024.0 / n:0.0} KiB/carve), gen0 GCs {gc0}");
        CastRays("after");
        GD.Print($"PERF | frame time avg {_frameMs.Average():0.00} ms, p99 {Percentile(_frameMs, 0.99):0.00} ms, max {_frameMs.Max():0.00} ms; apply-per-frame p99 {Percentile(_applyMs, 0.99):0.000} ms");
        if (VoxelKitStats.CullRuns > 0) GD.Print($"PERF | cave culling: {VoxelKitStats.CullRuns} searches, {VoxelKitStats.Ms(VoxelKitStats.CullTicks):0.00} ms total");
        GD.Print($"PERF | AO array growths {ChunkRenderer.DebugAoGrowths} ({ChunkRenderer.DebugAoGrowMs:0.00} ms)");
        GD.Print($"PERF | instances now {ChunkRenderer.DebugInstances}, max {ChunkRenderer.DebugMaxInstances}, hot chunks created {ChunkRenderer.DebugHotCreated}, merged back {ChunkRenderer.DebugMerged}");
        if (_hash != 0 || _shotPath != null) ChunkRenderer.DebugMergeAll = true;
        if (_hash != 0 || _shotPath != null) { _phase = Phase.Merge; _quiet = 0; _mergeFrames = 0; return; }
        FinishHash();
    }

    private void FinishHash()
    {
        if (_hash != 0) GD.Print($"PERF | instances after merge {ChunkRenderer.DebugInstances}, merged {ChunkRenderer.DebugMerged}");
        if (_hash != 0)
        {
            // Order-independent hash of every collision vertex in the world (proves collision geometry is unchanged).
            var cf = _world.GetCollisionFaces(_world.GetWorldBounds().Grow(1f));
            ulong h = 0;
            foreach (var v in cf)
                h += (((ulong)BitConverter.SingleToUInt32Bits(v.X) * 0x9E3779B97F4A7C15UL) ^ ((ulong)BitConverter.SingleToUInt32Bits(v.Y) * 0xC2B2AE3D27D4EB4FUL) ^ ((ulong)BitConverter.SingleToUInt32Bits(v.Z) * 0x165667B19E3779F9UL)) * 0xFF51AFD7ED558CCDUL;
            GD.Print($"PERF | collision hash {h:x16} over {cf.Length} vertices");
        }
        if (_hash != 0) GD.Print($"PERF | final upload hash {ChunkRenderer.DebugFinalHash():x16} over {ChunkRenderer.DebugHashes!.Count} regions");
        Shot("after");
        _phase = Phase.Done;
        GetTree().Quit();
    }
}
