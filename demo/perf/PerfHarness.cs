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

    private enum Phase { Loading, Settle, Carving, Drain, Merge, Done }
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
        foreach (var a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--carves=")) _carves = int.Parse(a[9..]);
            else if (a.StartsWith("--per-frame=")) _perFrame = int.Parse(a[12..]);
            else if (a.StartsWith("--radius=")) _radius = float.Parse(a[9..], System.Globalization.CultureInfo.InvariantCulture);
            else if (a == "--hash") _hash = 1;
            else if (a == "--hot=0") _hot = false;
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
        _world = new VoxelWorld { Name = "VoxelWorld", ShaderAo = _shaderAo != 0, CollisionSubdivision = _sub, HotChunks = _hot, CompactVertices = _compact };
        _compactMode = _compact;
        AddChild(_world);
        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-55, -35, 0), ShadowEnabled = true });
        _camera = new Camera3D { Position = new Vector3(15, 14, 15), Far = 200f };
        AddChild(_camera);
        _camera.LookAt(new Vector3(15, 3, 15) + new Vector3(0.01f, 0, 0.01f));

        var volume = VoxelKit.Bench.BenchScene.CreateVolume();
        VoxelKit.Bench.BenchScene.Build(volume);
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
                if (++_settleFrames >= 60) { CastRays("before"); Shot("before"); if (_liveVariation >= 0) Conversions.SharedMaterial.SetShaderParameter("variation", _liveVariation); BeginCarving(); }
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
            case Phase.Merge:
                // Settled: the scheduler has no pending or in-flight job, the renderer has nothing dirty and every hot chunk
                // is merged back, for 30 frames in a row (and at least 120 frames since the carves ended).
                _mergeFrames++;
                if (_world.PendingChunks == 0 && _world.RenderIdle) _quiet++; else _quiet = 0;
                if (_quiet >= 30 && _mergeFrames >= 120) FinishHash();
                break;
        }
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
