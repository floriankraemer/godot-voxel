using System.Diagnostics;
using System.Numerics;

namespace VoxelKit.Bench;

/// <summary>Thrown by a row that cannot run because an earlier row did not produce its input.</summary>
internal sealed class SkipException(string message) : Exception(message);

/// <summary>Targets the rows are checked against. Tune them to your own frame budget.</summary>
internal static class Budgets
{
    public const double SceneBuildSeconds = 20.0;
    public const int MeshChunksPerSecond = 400;
    public const double CacheLoadSeconds = 3.0;
    public const int TargetFps = 120;
    /// <summary>Frames from a carve to the remeshed result.</summary>
    public const int CarveVisibleFrames = 2;
    public const int IslandMaxVoxels = 20000;
}

internal static partial class Program
{
    private static bool _quick, _residencyOnly;
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool QueryThreadCycleTime(IntPtr h, out ulong cycles);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentThread();
    private static ulong Cycles() { QueryThreadCycleTime(GetCurrentThread(), out ulong c); return c; }
    private static VoxelPalette _pal = null!;
    private static VoxelVolume? _vol;
    private static Int3[] _chunks = [];
    private static readonly List<BenchRow> Rows = [];

    private static int Main(string[] args)
    {
        string? jsonPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--quick": _quick = true; break;
                case "--residency": _residencyOnly = true; break;
                case "--json":
                    if (i + 1 >= args.Length) return Usage("--json needs a path");
                    jsonPath = args[++i];
                    break;
                case "-h":
                case "--help": Usage(null); return 0;
                default: return Usage("unknown argument " + args[i]);
            }
        }

        Console.WriteLine($"VoxelKit bench ({(_quick ? "quick" : "full")}), {Environment.ProcessorCount} cores, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        if (Debugger.IsAttached) Console.WriteLine("warning: debugger attached, numbers are not representative");
        Console.WriteLine();

        _pal = BenchScene.CreatePalette();

        Section(["Scene build, cold", "Scene voxels (solid)", "Scene chunks non-empty", "Scene chunks non-uniform", "Scene memory (approx)"], SceneBuild);
        Section(["Mesh throughput, all cores", "Mesh single-thread median", "Mesh single-thread p95", "Mesh total vertices", "Mesh total triangles", "Alloc per mesh result"], Meshing);
        Section(["Near chunks after camera jump, no reprioritize", "Near chunks after camera jump, reprioritize", "Reprioritize lock hold (~8000 queued)"], CameraJump);
        Section(["Cache save, memory", "Cache load, memory", "Cache save, file", "Cache load, file", "Cache file size"], Cache);
        Section(["Carve 1 m + remesh, median", "Carve 1 m + remesh, max", "Carve chunks remeshed (mean)", "Alloc per carve"], Carve);
        Section(["Edit throughput"], EditThroughput);
        Section(["Island detach after pillar cut", "Island count"], IslandDetach);

        Section(["Generator LOD 0, 1 thread", "Generator LOD 0, all cores", "Generator uniform fraction (16x4x16), LOD 0"], Generator);

        Section(["Sparse install, packed", "Sparse install, plain arrays", "Sparse decode (packed -> array)", "Sparse Get", "Sparse Set (edit, decoded chunk)",
                 "Sparse memory per chunk, plain", "Sparse memory per chunk, packed", "Sparse memory, 4600 chunks, plain", "Sparse memory, 4600 chunks, packed at rest",
                 "Sparse memory, 4600 chunks, packed + decoded", "Mesh throughput, VoxelVolume (same data)", "Mesh throughput, SparseVolume cold", "Mesh throughput, SparseVolume warm"], SparseStore);

        Section(["Region store save, deflate", "Region store load, deflate", "Region store bytes/chunk, deflate",
                 "Region store save, no deflate", "Region store load, no deflate", "Region store bytes/chunk, no deflate"], RegionStore);
        Section(["Residency cold start to full display", "Residency cold start chunks displayed", "Residency Update, stationary (median)",
                 "Residency Update, 50 m/s", "Residency Update, 300 m/s", "Residency Update 300 m/s, p99", "Residency resident chunks, 300 m/s", "Residency memory, 300 m/s"], Residency);

        Report.PrintTable(Rows, Console.Out);
        var (pass, fail, skipped, info) = Report.Count(Rows);
        Console.WriteLine();
        Console.WriteLine($"{pass} pass, {fail} fail, {skipped} skipped, {info} info");

        // Skipped rows are unverified, so they keep the gate closed as well.
        bool allPassed = fail == 0 && skipped == 0;
        Console.WriteLine(allPassed ? "RESULT: PASS" : "RESULT: NOT PASSED");

        if (jsonPath != null)
        {
            try
            {
                Report.WriteJson(jsonPath, Rows, _quick, allPassed);
                Console.WriteLine("JSON written to " + jsonPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("could not write JSON: " + ex.Message);
                return 1;
            }
        }
        return allPassed ? 0 : 1;
    }

    private static int Usage(string? error)
    {
        if (error != null) Console.Error.WriteLine("error: " + error);
        Console.WriteLine("usage: VoxelKit.Bench [--quick] [--json <path>]");
        Console.WriteLine("  --quick        fewer repetitions");
        Console.WriteLine("  --json <path>  also write the numbers as JSON");
        Console.WriteLine("exit code 0 when every row passes, 1 when any row fails or is skipped");
        return error != null ? 1 : 0;
    }

    /// <summary>
    /// Runs one group of rows. Rows are added to the table as the body emits them; rows it never got to are marked
    /// SKIPPED (not implemented yet, or an earlier input is missing) or FAIL (any other exception).
    /// </summary>
    private static void Section(string[] names, Action<List<BenchRow>> body)
    {
        if (_residencyOnly && body.Method.Name != nameof(Residency)) return;
        var emitted = new List<BenchRow>();
        string? skipReason = null;
        string? failReason = null;
        try
        {
            body(emitted);
        }
        catch (NotImplementedException ex)
        {
            skipReason = "not implemented yet" + Where(ex);
        }
        catch (SkipException ex)
        {
            skipReason = ex.Message;
        }
        catch (Exception ex)
        {
            failReason = ex.GetType().Name + ": " + ex.Message + Where(ex);
        }

        Rows.AddRange(emitted);
        foreach (string n in names)
        {
            bool have = false;
            foreach (var r in emitted) if (r.Name == n) { have = true; break; }
            if (have) continue;
            Rows.Add(skipReason != null ? BenchRow.Skipped(n, skipReason)
                   : failReason != null ? BenchRow.Failed(n, failReason)
                   : BenchRow.Skipped(n, "not produced"));
        }
    }

    private static string Where(Exception ex)
    {
        string? st = ex.StackTrace;
        if (st == null) return "";
        int nl = st.IndexOf('\n');
        string first = (nl < 0 ? st : st[..nl]).Trim();
        int inIdx = first.IndexOf(" in ", StringComparison.Ordinal);
        if (inIdx > 0) first = first[..inIdx];
        return " (" + first + ")";
    }

    // ---------------------------------------------------------------- statistics

    private static double Median(List<double> v)
    {
        var a = v.ToArray();
        Array.Sort(a);
        int n = a.Length;
        return n == 0 ? 0 : (n % 2 == 1 ? a[n / 2] : 0.5 * (a[n / 2 - 1] + a[n / 2]));
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        int idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static VoxelVolume RequireVolume()
        => _vol ?? throw new SkipException("scene volume not available (scene build row did not finish)");

    private static void WaitSpin(ref SpinWait spin, Stopwatch guard, double timeoutSeconds, string what)
    {
        if (guard.Elapsed.TotalSeconds > timeoutSeconds) throw new TimeoutException(what + " did not finish within " + timeoutSeconds + " s");
        spin.SpinOnce(-1);
    }

    // ---------------------------------------------------------------- scene build

    private static void SceneBuild(List<BenchRow> rows)
    {
        int reps = _quick ? 1 : 3;
        var times = new List<double>();
        long managedDelta = 0;
        VoxelVolume? last = null;
        for (int i = 0; i < reps; i++)
        {
            last = null;
            _vol = null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long before = i == 0 ? GC.GetTotalMemory(true) : 0;

            var sw = Stopwatch.StartNew();
            var v = BenchScene.CreateVolume();
            BenchScene.Build(v);
            sw.Stop();
            times.Add(sw.Elapsed.TotalSeconds);

            if (i == 0) managedDelta = GC.GetTotalMemory(true) - before;
            last = v;
        }

        last!.ClearDirty();
        _vol = last;
        _chunks = last.NonEmptyChunks().ToArray();

        double med = Median(times);
        string note = reps == 1
            ? "1 run (cold, includes JIT)"
            : $"{reps} runs, first (cold) {times[0]:0.##} s, min {times.Min():0.##} s, max {times.Max():0.##} s";
        rows.Add(BenchRow.Measure("Scene build, cold", "s", med, Budgets.SceneBuildSeconds, BudgetKind.Max, note));

        long solid = 0;
        int nonUniform = 0;
        var buf = new byte[VoxelVolume.ChunkVolume];
        foreach (var c in _chunks)
        {
            if (last.IsChunkUniform(c, out byte id))
            {
                if (id != 0) solid += VoxelVolume.ChunkVolume;
            }
            else
            {
                nonUniform++;
                last.ReadChunk(c, buf);
                int n = 0;
                foreach (byte b in buf) if (b != 0) n++;
                solid += n;
            }
        }
        long approxBytes = (long)nonUniform * VoxelVolume.ChunkVolume;
        rows.Add(BenchRow.Info("Scene voxels (solid)", "", solid));
        rows.Add(BenchRow.Info("Scene chunks non-empty", "", _chunks.Length,
            $"of {last.SizeInChunks.X * last.SizeInChunks.Y * last.SizeInChunks.Z:N0} total"));
        rows.Add(BenchRow.Info("Scene chunks non-uniform", "", nonUniform));
        rows.Add(BenchRow.Info("Scene memory (approx)", "MiB", approxBytes / 1048576.0,
            $"non-uniform chunks x 32 KiB; managed heap delta {managedDelta / 1048576.0:0.#} MiB"));
    }

    // ---------------------------------------------------------------- meshing

    private static void Meshing(List<BenchRow> rows)
    {
        var vol = RequireVolume();
        if (_chunks.Length == 0) throw new SkipException("scene has no non-empty chunks");

        // All cores: warm up on a prefix, then time full passes.
        int workers = Environment.ProcessorCount;
        int reps = _quick ? 1 : 3;
        if (!_quick) MeshPass(vol, _chunks.AsSpan(0, Math.Min(_chunks.Length, 128)).ToArray(), workers, out _, out _);

        var rates = new List<double>();
        long verts = 0, tris = 0;
        long allocPerResult = 0;
        for (int i = 0; i < reps; i++)
        {
            long a0 = GC.GetTotalAllocatedBytes(true);
            double secs = MeshPass(vol, _chunks, workers, out long v, out long t);
            if (i == 0) allocPerResult = (GC.GetTotalAllocatedBytes(true) - a0) / Math.Max(1, _chunks.Length);
            rates.Add(_chunks.Length / secs);
            if (i == 0) { verts = v; tris = t; }
        }
        rows.Add(BenchRow.Measure("Mesh throughput, all cores", "chunks/s", Median(rates), Budgets.MeshChunksPerSecond, BudgetKind.Min,
            $"{_chunks.Length:N0} chunks, {workers} workers, {reps} run(s), min {rates.Min():0} max {rates.Max():0}"));
        rows.Add(BenchRow.Info("Mesh total vertices", "", verts, "whole scene, with collision"));
        rows.Add(BenchRow.Info("Mesh total triangles", "", tris, "render triangles"));
        rows.Add(BenchRow.Info("Alloc per mesh result", "B", allocPerResult,
            "all threads, first throughput pass incl. scheduler setup / chunk count"));

        // Opt-in connectivity for cave culling: the same pass with the flag on, interleaved with the plain one.
        var plain = new List<double>();
        var withConn = new List<double>();
        for (int i = 0; i < reps + 4; i++)
        {
            { double a = _chunks.Length / MeshPass(vol, _chunks, workers, out _, out _); if (i > 0) plain.Add(a); }
            { double b = _chunks.Length / MeshPass(vol, _chunks, workers, out _, out _, connectivity: true); if (i > 0) withConn.Add(b); }
        }
        double mp = Median(plain), mc = Median(withConn);
        rows.Add(BenchRow.Info("Mesh throughput, connectivity on", "chunks/s", mc,
            $"{(mp / mc - 1) * 100:+0.0;-0.0}% mesher cost vs {mp:0} chunks/s with it off (same run, {reps + 3} interleaved passes each after one warm-up pair)"));
        var plain1 = new List<double>();
        var conn1 = new List<double>();
        for (int i = 0; i < reps + 4; i++)
        {
            { double a = MeshPass(vol, _chunks, 1, out _, out _) / _chunks.Length * 1000; if (i > 0) plain1.Add(a); }
            { double b = MeshPass(vol, _chunks, 1, out _, out _, connectivity: true) / _chunks.Length * 1000; if (i > 0) conn1.Add(b); }
        }
        rows.Add(BenchRow.Info("Mesh per chunk, 1 worker, connectivity on", "ms/chunk", Median(conn1),
            $"+{Median(conn1) - Median(plain1):0.000} ms/chunk over {Median(plain1):0.000} ms/chunk with it off ({(Median(conn1) / Median(plain1) - 1) * 100:+0.0;-0.0}%)"));
        var conn = new double[_chunks.Length];
        ushort sink = 0;
        for (int i = 0; i < _chunks.Length; i++) sink ^= ChunkConnectivity.Compute(vol, _chunks[i]); // warm-up
        for (int i = 0; i < _chunks.Length; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            sink ^= ChunkConnectivity.Compute(vol, _chunks[i]);
            conn[i] = Ms(Stopwatch.GetTimestamp() - t0);
        }
        Array.Sort(conn);
        rows.Add(BenchRow.Info("Connectivity alone, median", "ms/chunk", Percentile(conn, 0.5),
            $"p95 {Percentile(conn, 0.95):0.000} ms, max {conn[^1]:0.000} ms; includes the 32 KB chunk copy of the standalone API ({sink & 1})"));

        // Cave search (CaveCuller.Run) over the scene's chunk grid, from a chunk in the middle, and over a big open grid.
        var culler = new CaveCuller(vol.SizeInChunks);
        var grid = vol.SizeInChunks;
        for (int z = 0; z < grid.Z; z++) for (int y = 0; y < grid.Y; y++) for (int x = 0; x < grid.X; x++)
            culler.SetConnectivity(new Int3(x, y, z), ChunkConnectivity.Compute(vol, new Int3(x, y, z)));
        var mid = new Int3(grid.X / 2, grid.Y / 2, grid.Z / 2);
        rows.Add(BenchRow.Info("Cave search, scene grid", "us/run", TimeRuns(() => culler.Run(mid)),
            $"{culler.ChunkCount} chunks, {culler.VisibleCount} reached from the middle"));
        var big = new CaveCuller(new Int3(32, 8, 32)); // 8192 chunks, every chunk open: the worst case for the search
        rows.Add(BenchRow.Info("Cave search, 8192 open chunks", "us/run", TimeRuns(() => big.Run(new Int3(16, 4, 16))),
            $"{big.VisibleCount} reached"));

        // Single thread: GreedyMesher.Build per chunk on an even sample of the non-empty chunks.
        int cap = _quick ? 300 : 1500;
        int stride = Math.Max(1, _chunks.Length / cap);
        var sample = new List<Int3>();
        for (int i = 0; i < _chunks.Length; i += stride) sample.Add(_chunks[i]);

        var md = new MeshData();
        var size = new Int3(VoxelVolume.ChunkSize, VoxelVolume.ChunkSize, VoxelVolume.ChunkSize);
        int warm = Math.Min(sample.Count, _quick ? 20 : 60);
        for (int i = 0; i < warm; i++)
            GreedyMesher.Build(vol, sample[i] * VoxelVolume.ChunkSize, size, _pal, BenchScene.VoxelSize, md, true);

        int passes = _quick ? 1 : 3;
        var per = new double[sample.Count * passes];
        int k = 0;
        for (int p = 0; p < passes; p++)
        {
            foreach (var c in sample)
            {
                long t0 = Stopwatch.GetTimestamp();
                GreedyMesher.Build(vol, c * VoxelVolume.ChunkSize, size, _pal, BenchScene.VoxelSize, md, true);
                per[k++] = Ms(Stopwatch.GetTimestamp() - t0);
            }
        }
        Array.Sort(per);
        string n2 = $"{sample.Count} chunks x {passes} pass(es)";
        rows.Add(BenchRow.Info("Mesh single-thread median", "ms/chunk", Percentile(per, 0.5), n2));
        rows.Add(BenchRow.Info("Mesh single-thread p95", "ms/chunk", Percentile(per, 0.95), n2));
    }

    /// <summary>Median microseconds of one call of <paramref name="run"/> (after warm-up).</summary>
    private static double TimeRuns(Action run)
    {
        for (int i = 0; i < 100; i++) run();
        var t = new double[11];
        for (int k = 0; k < t.Length; k++)
        {
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < 200; i++) run();
            t[k] = Ms(Stopwatch.GetTimestamp() - t0) * 1000 / 200;
        }
        Array.Sort(t);
        return t[t.Length / 2];
    }

    /// <summary>Meshes every given chunk through a fresh <see cref="MeshScheduler"/> and returns the wall time in seconds.</summary>
    private static double MeshPass(IChunkSource vol, Int3[] chunks, int workers, out long vertices, out long triangles, bool connectivity = false)
    {
        long verts = 0, tris = 0;
        using var sched = vol is VoxelVolume vv ? new MeshScheduler(vv, _pal, BenchScene.VoxelSize, workers) : new MeshScheduler(vol, _pal, BenchScene.VoxelSize, workers);
        sched.Connectivity = connectivity;
        var guard = Stopwatch.StartNew();
        var sw = Stopwatch.StartNew();
        foreach (var c in chunks) sched.Request(c, 0);
        int got = 0;
        var spin = new SpinWait();
        while (got < chunks.Length)
        {
            if (sched.TryTakeResult(out _, out var data))
            {
                got++;
                verts += data.VertexCount;
                tris += data.IndexCount / 3;
                sched.Return(data);
                spin.Reset();
            }
            else
            {
                WaitSpin(ref spin, guard, 300, "mesh pass");
            }
        }
        sw.Stop();
        vertices = verts;
        triangles = tris;
        return sw.Elapsed.TotalSeconds;
    }

    // ---------------------------------------------------------------- camera jump

    private static void CameraJump(List<BenchRow> rows)
    {
        var vol = RequireVolume();
        if (_chunks.Length < 64) throw new SkipException("scene has too few non-empty chunks");
        var size = vol.SizeInChunks;
        var far = new System.Numerics.Vector3(0.5f, 0.5f, 0.5f);
        var focus = new System.Numerics.Vector3(size.X - 0.5f, 0.5f, size.Z - 0.5f);
        var targets = _chunks.OrderBy(c => MeshScheduler.PriorityOf(c, focus)).Take(27).ToHashSet();
        int workers = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 2));
        int reps = _quick ? 3 : 7;

        foreach (bool reprio in new[] { false, true })
        {
            var times = new List<double>();
            for (int r = 0; r < reps; r++)
            {
                using var sched = new MeshScheduler(vol, _pal, BenchScene.VoxelSize, workers);
                var guard = Stopwatch.StartNew();
                var sw = Stopwatch.StartNew();
                foreach (var c in _chunks) sched.Request(c, MeshScheduler.PriorityOf(c, far));
                if (reprio) sched.Reprioritize(focus);
                int left = targets.Count;
                var spin = new SpinWait();
                while (left > 0)
                {
                    if (sched.TryTakeResult(out var chunk, out var data))
                    {
                        if (targets.Contains(chunk)) left--;
                        sched.Return(data);
                        spin.Reset();
                    }
                    else WaitSpin(ref spin, guard, 300, "camera jump");
                }
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            rows.Add(BenchRow.Info(reprio ? "Near chunks after camera jump, reprioritize" : "Near chunks after camera jump, no reprioritize",
                "ms", Median(times), $"{_chunks.Length} chunks queued from the far corner, {workers} workers, time until the 27 chunks around the new focus are meshed"));
        }

        // Lock hold of Reprioritize with 5000 queued entries (workers parked by a big ready backlog are not needed:
        // a volume with 5000+ chunks is simulated by requesting with a scheduler whose workers cannot keep up).
        // One voxel per chunk, one worker, nobody takes results: the worker stalls at ReadyMeshLimit and the rest stays queued.
        var big = new VoxelVolume(new Int3(20, 20, 20));
        for (int z = 0; z < 20; z++) for (int y = 0; y < 20; y++) for (int x = 0; x < 20; x++) big.Set(x * 32 + 16, y * 32 + 16, z * 32 + 16, 1);
        big.ClearDirty();
        var rnd = new Random(1);
        using var s2 = new MeshScheduler(big, _pal, BenchScene.VoxelSize, 1);
        for (int z = 0; z < 20; z++) for (int y = 0; y < 20; y++) for (int x = 0; x < 20; x++)
            s2.Request(new Int3(x, y, z), rnd.Next(100000));
        Thread.Sleep(500);
        int queued = s2.Pending - MeshScheduler.ReadyMeshLimit;
        var hold = new List<double>();
        for (int i = 0; i < 200; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            s2.Reprioritize(new System.Numerics.Vector3(rnd.Next(20), rnd.Next(20), rnd.Next(20)));
            hold.Add(Ms(Stopwatch.GetTimestamp() - t0));
        }
        rows.Add(BenchRow.Info("Reprioritize lock hold (~8000 queued)", "us", Median(hold) * 1000, $"~{queued} entries queued, median of 200 calls"));
    }

    // ---------------------------------------------------------------- cache

    private static void Cache(List<BenchRow> rows)
    {
        var vol = RequireVolume();
        ulong hash = BenchScene.ContentHash();
        int reps = _quick ? 1 : 3;
        int expectedChunks = _chunks.Length;

        // Memory stream.
        var saveMem = new List<double>();
        var loadMem = new List<double>();
        var ms = new MemoryStream(64 * 1024 * 1024);
        for (int i = -(_quick ? 0 : 1); i < reps; i++)
        {
            ms.SetLength(0);
            var sw = Stopwatch.StartNew();
            VolumeCache.Save(ms, vol, hash);
            sw.Stop();
            double s = sw.Elapsed.TotalSeconds;

            ms.Position = 0;
            sw.Restart();
            var loaded = VolumeCache.Load(ms, hash);
            sw.Stop();
            double l = sw.Elapsed.TotalSeconds;
            if (loaded == null) throw new InvalidOperationException("VolumeCache.Load returned null for a freshly saved stream");
            if (i == 0 || (_quick && i == 0)) CheckLoaded(loaded, expectedChunks, "memory");
            if (i >= 0) { saveMem.Add(s); loadMem.Add(l); }
        }
        long size = ms.Length;
        rows.Add(BenchRow.Info("Cache save, memory", "s", Median(saveMem), $"{reps} run(s)"));
        rows.Add(BenchRow.Measure("Cache load, memory", "s", Median(loadMem), Budgets.CacheLoadSeconds, BudgetKind.Max, $"{reps} run(s)"));

        // Temp file.
        string path = Path.Combine(Path.GetTempPath(), "voxelkit-bench-" + Environment.ProcessId + ".vcache");
        try
        {
            var saveFile = new List<double>();
            var loadFile = new List<double>();
            for (int i = -(_quick ? 0 : 1); i < reps; i++)
            {
                var sw = Stopwatch.StartNew();
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                    VolumeCache.Save(fs, vol, hash);
                sw.Stop();
                double s = sw.Elapsed.TotalSeconds;

                sw.Restart();
                VoxelVolume? loaded;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
                    loaded = VolumeCache.Load(fs, hash);
                sw.Stop();
                double l = sw.Elapsed.TotalSeconds;
                if (loaded == null) throw new InvalidOperationException("VolumeCache.Load returned null for a freshly saved file");
                if (i <= 0) CheckLoaded(loaded, expectedChunks, "file");
                if (i >= 0) { saveFile.Add(s); loadFile.Add(l); }
            }
            long fileSize = new FileInfo(path).Length;
            rows.Add(BenchRow.Info("Cache save, file", "s", Median(saveFile), $"{reps} run(s)"));
            rows.Add(BenchRow.Measure("Cache load, file", "s", Median(loadFile), Budgets.CacheLoadSeconds, BudgetKind.Max,
                $"{reps} run(s), OS file cache is warm"));
            rows.Add(BenchRow.Info("Cache file size", "MiB", fileSize / 1048576.0, $"memory stream {size / 1048576.0:0.##} MiB"));
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private static void CheckLoaded(VoxelVolume loaded, int expectedChunks, string what)
    {
        int n = 0;
        foreach (var _ in loaded.NonEmptyChunks()) n++;
        if (n != expectedChunks)
            throw new InvalidOperationException($"cache ({what}) round trip changed the non-empty chunk count: {expectedChunks} -> {n}");
        if (loaded.DirtyCount != 0)
            throw new InvalidOperationException($"cache ({what}) load returned a volume with {loaded.DirtyCount} dirty chunks, expected 0");
    }

    // ---------------------------------------------------------------- carve + remesh

    private static void Carve(List<BenchRow> rows)
    {
        var vol = RequireVolume();
        double budgetMs = Budgets.CarveVisibleFrames * 1000.0 / Budgets.TargetFps;
        int warm = _quick ? 1 : 2;
        int measured = _quick ? 3 : 8;
        float radius = 1.0f / BenchScene.VoxelSize; // 1 m in voxels (12.5)

        // Distinct surface points: carvable solid voxels with an empty neighbour, away from the boundary, above bedrock.
        const byte power = BenchScene.CarvePower;
        var rng = new Random(1234);
        var points = new List<Vector3>();
        int attempts = 0;
        int minY = BenchScene.BedrockLayers + 4;
        while (points.Count < warm + measured && attempts++ < 5000)
        {
            int x = rng.Next((int)(vol.Size.X * 0.2), (int)(vol.Size.X * 0.8));
            int z = rng.Next((int)(vol.Size.Z * 0.2), (int)(vol.Size.Z * 0.8));
            int y = -1;
            for (int yy = vol.Size.Y - 2; yy > minY; yy--)
            {
                byte id = vol.Get(x, yy, z);
                if (id == 0 || !_pal.CanCarve(id, power)) continue;
                if (vol.Get(x + 1, yy, z) == 0 || vol.Get(x - 1, yy, z) == 0 || vol.Get(x, yy + 1, z) == 0 ||
                    vol.Get(x, yy - 1, z) == 0 || vol.Get(x, yy, z + 1) == 0 || vol.Get(x, yy, z - 1) == 0)
                { y = yy; break; }
            }
            if (y < 0) continue;
            // Keep clear of other points so every carve removes fresh voxels.
            var p = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f);
            bool near = false;
            foreach (var q in points) if (Vector3.Distance(p, q) < radius * 3) { near = true; break; }
            if (!near) points.Add(p);
        }
        if (points.Count < warm + 1) throw new InvalidOperationException("could not find surface points in the scene");

        vol.ClearDirty();
        using var sched = new MeshScheduler(vol, _pal, BenchScene.VoxelSize, Environment.ProcessorCount);
        var times = new List<double>();
        long remeshed = 0;
        var allocs = new List<double>();
        int sampled = 0, useless = 0;
        for (int i = 0; i < points.Count; i++)
        {
            var guard = Stopwatch.StartNew();
            long t0 = Stopwatch.GetTimestamp();
            var res = vol.CarveAndRequest(sched, _pal, points[i], radius, out int requested, guard, out long carveAlloc);
            long t1 = Stopwatch.GetTimestamp();
            if (i < warm) continue;
            sampled++;
            if (!res) { useless++; continue; }
            times.Add(Ms(t1 - t0));
            allocs.Add(carveAlloc);
            remeshed += requested;
        }
        int usable = sampled - useless;
        string usableNote = $"{usable} of {sampled} sampled points usable ({useless} removed nothing)";
        if (times.Count == 0 || usable * 2 < sampled)
            throw new InvalidOperationException("fewer than half of the sampled carve points removed voxels: " + usableNote);

        double med = Median(times);
        rows.Add(BenchRow.Measure("Carve 1 m + remesh, median", "ms", med, budgetMs, BudgetKind.Max,
            $"{usableNote}; r=12.5 voxels, power 254; budget = {Budgets.CarveVisibleFrames} frames at {Budgets.TargetFps} fps"));
        rows.Add(BenchRow.Info("Carve 1 m + remesh, max", "ms", times.Max(), "time from carve call until every remesh result is back"));
        rows.Add(BenchRow.Info("Carve chunks remeshed (mean)", "", (double)remeshed / times.Count));
        rows.Add(BenchRow.Info("Alloc per carve", "B", Median(allocs),
            $"median managed bytes on the calling thread for one VoxelEdit.CarveSphere, r=12.5 voxels, {allocs.Count} points"));
    }

    /// <summary>Carves a sphere, queues every dirty chunk and waits until all results are back. Returns false when nothing was removed.</summary>
    private static bool CarveAndRequest(this VoxelVolume vol, MeshScheduler sched, VoxelPalette pal, Vector3 center, float radius, out int requested, Stopwatch guard, out long carveAlloc)
    {
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        var edit = VoxelEdit.CarveSphere(vol, pal, center, radius, 254);
        carveAlloc = GC.GetAllocatedBytesForCurrentThread() - a0;
        requested = 0;
        while (vol.TryDequeueDirty(out var c))
        {
            sched.Request(c, 0);
            requested++;
        }
        var spin = new SpinWait();
        while (sched.Pending > 0)
        {
            if (sched.TryTakeResult(out _, out var data))
            {
                sched.Return(data);
                spin.Reset();
            }
            else
            {
                WaitSpin(ref spin, guard, 60, "remesh after carve");
            }
        }
        return edit.Any;
    }

    // ---------------------------------------------------------------- edit throughput

    private static void Generator(List<BenchRow> rows)
    {
        var gen = new HeightmapGenerator { Seed = 1, BaseHeight = 64, Amplitude = 48, Frequency = 1f / 256f };
        double minMs = 200;
        for (int lod = 0; lod <= 4; lod++)
        {
            // Surface chunks only: random columns, y range around the terrain, TryGetUniform == false.
            var rng = new Random(3 + lod);
            var list = new List<Int3>();
            int maxCy = Math.Max(0, 128 / (32 << lod));
            while (list.Count < 512)
            {
                var c = new Int3(rng.Next(-64, 64), rng.Next(0, maxCy + 1), rng.Next(-64, 64));
                if (!gen.TryGetUniform(c, lod, out _)) list.Add(c);
            }
            var chunks = list.ToArray();
            int L = lod;

            // Single thread: warm up until the JIT has settled (tier-up), then time whole passes for >= minMs.
            var buf = new byte[VoxelVolume.ChunkVolume];
            var warm = Stopwatch.StartNew();
            while (warm.ElapsedMilliseconds < 300) foreach (var c in chunks) gen.Generate(c, L, buf);
            long n = 0;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalMilliseconds < minMs) { foreach (var c in chunks) gen.Generate(c, L, buf); n += chunks.Length; }
            double one = n / sw.Elapsed.TotalSeconds;
            rows.Add(BenchRow.Info($"Generator LOD {lod}, 1 thread", "chunks/s", one, $"{1e6 / one:0.#} us/chunk, {n} surface chunks"));

            // All cores: thread-local buffers, no per-chunk allocation.
            int passes = 0;
            sw.Restart();
            while (sw.Elapsed.TotalMilliseconds < minMs)
            {
                Parallel.For(0, chunks.Length, () => new byte[VoxelVolume.ChunkVolume], (i, _, b) => { gen.Generate(chunks[i], L, b); return b; }, _ => { });
                passes++;
            }
            double all = (double)passes * chunks.Length / sw.Elapsed.TotalSeconds;
            rows.Add(BenchRow.Info($"Generator LOD {lod}, all cores", "chunks/s", all, $"{1e6 / all:0.#} us/chunk, {Environment.ProcessorCount} cores"));
        }
        for (int lod = 0; lod <= 4; lod++)
        {
            int hit = 0, total = 0;
            for (int x = 0; x < 16; x++) for (int y = 0; y < 4; y++) for (int z = 0; z < 16; z++)
            { total++; if (gen.TryGetUniform(new Int3(x, y, z), lod, out _)) hit++; }
            rows.Add(BenchRow.Info($"Generator uniform fraction (16x4x16), LOD {lod}", "%", 100.0 * hit / total, $"{hit}/{total} chunks"));
        }
    }

    // ---------------------------------------------------------------- residency (streaming + LOD)

    private static void Residency(List<BenchRow> rows)
    {
        const float vs = 0.08f;
        var gen = new HeightmapGenerator { Seed = 1, BaseHeight = 64, Amplitude = 48, Frequency = 1f / 256f };
        var opts = new ResidencyOptions { VoxelSize = vs };   // 9 levels, +-8 horizontal, +-4 vertical
        var focus = new Vector3(100 * vs, 70 * vs, 100 * vs);

        // cold start: stationary focus until everything is displayed
        using (var m = new ResidencyManager(gen, _pal, opts))
        {
            var sw = Stopwatch.StartNew();
            while (!(m.Settled && m.Layout.Initialised) && sw.Elapsed.TotalSeconds < 120)
            {
                m.Update(focus, default, 0.016f);
                Thread.Sleep(0);
            }
            double ms = sw.Elapsed.TotalMilliseconds;
            var st = m.GetStats();
            rows.Add(BenchRow.Info("Residency cold start to full display", "ms", ms, $"9 levels, {Environment.ProcessorCount} cores, 2 generator + {opts.MeshWorkers} mesher threads"));
            rows.Add(BenchRow.Info("Residency cold start chunks displayed", "chunks", st.Displayed.Sum(), "per level " + string.Join("/", st.Displayed) + $", {st.Resident.Sum()} resident, {st.PayloadBytes / 1048576.0:0.0} MB payload"));

            // steady state, stationary
            var t = new List<double>();
            for (int i = 0; i < 2000; i++)
            {
                long a = Stopwatch.GetTimestamp();
                m.Update(focus, default, 0.016f);
                t.Add((Stopwatch.GetTimestamp() - a) * 1e6 / Stopwatch.Frequency);
            }
            t.Sort();
            rows.Add(BenchRow.Info("Residency Update, stationary (median)", "us", t[t.Count / 2], "nothing moves, nothing pending"));
        }

        foreach (double speed in Environment.GetEnvironmentVariable("VK_SPEED") is string vs0 ? new[] { double.Parse(vs0) } : new[] { 50.0, 300.0 })
        {
            var popts = new ResidencyOptions { VoxelSize = vs, ProfilePhases = true, UpdateBudgetMs = float.TryParse(Environment.GetEnvironmentVariable("VK_BUDGET"), out float bud) ? bud : 1.5f, MeshNeighbourWaitSeconds = float.TryParse(Environment.GetEnvironmentVariable("VK_WAIT"), out float wt) ? wt : 0.25f, MeshWorkers = int.TryParse(Environment.GetEnvironmentVariable("VK_MESH"), out int mw) ? mw : new ResidencyOptions().MeshWorkers };
            using var m = new ResidencyManager(gen, _pal, popts);
            var f = focus;
            var vel = new Vector3((float)speed, 0, (float)(speed * 0.3));
            int frames = int.TryParse(Environment.GetEnvironmentVariable("VK_FRAMES"), out int fr) ? fr : _quick ? 1500 : 4000;
            int skip = int.TryParse(Environment.GetEnvironmentVariable("VK_SKIP"), out int sk) ? sk : 300;      // frames before measuring starts (warm-up: pools fill, code is jitted)
            int resMax = 0;
            long bytes = 0;
            var tot = new List<double>();
            var ph = new List<double[]>();
            var gcs = new List<int>();
            var ctl = new List<double>();
            var cyc = new List<double>();
            var gpa = new List<(double, long)>();
            var frameNo = new List<int>();
            var phAlloc = new double[(int)ResidencyPhase.Count];
            int c0g0 = 0, c0g1 = 0, c0g2 = 0, l0g0 = 0, l0g1 = 0, l0g2 = 0; long c0alloc = 0, l0alloc = 0; var swRun = new Stopwatch();
            StreamingAllocProbe.Enabled = true;
            using var typeListener = Environment.GetEnvironmentVariable("VK_ALLOCTYPES") != null ? new AllocTypeListener() : null;
            for (int i = 0; i < frames; i++)
            {
                if (i == frames - 1200) { l0g0 = GC.CollectionCount(0); l0g1 = GC.CollectionCount(1); l0g2 = GC.CollectionCount(2); l0alloc = GC.GetTotalAllocatedBytes(); }
                if (i == skip) { if (typeListener != null) lock (typeListener.Bytes) typeListener.Bytes.Clear(); StreamingAllocProbe.Reset(); c0g0 = GC.CollectionCount(0); c0g1 = GC.CollectionCount(1); c0g2 = GC.CollectionCount(2); c0alloc = GC.GetTotalAllocatedBytes(); swRun.Restart(); }
                f += vel * (1f / 60f);
                int g0 = GC.CollectionCount(0), g2 = GC.CollectionCount(2);
                long a = Stopwatch.GetTimestamp();
                ulong cy0 = Cycles(); long ab0 = GC.GetAllocatedBytesForCurrentThread(); var gp0 = GC.GetTotalPauseDuration();
                m.Update(f, vel, 1f / 60f);
                double mcyc = (Cycles() - cy0) / 1e6; double gpUs = (GC.GetTotalPauseDuration() - gp0).TotalMicroseconds; long ab = GC.GetAllocatedBytesForCurrentThread() - ab0;
                double us = (Stopwatch.GetTimestamp() - a) * 1e6 / Stopwatch.Frequency;
                if (i >= skip)                            // skip the start-up
                {
                    tot.Add(us);
                    var p = new double[(int)ResidencyPhase.Count];
                    var pt = m.PhaseTicks;
                    for (int k = 0; k < p.Length; k++) p[k] = pt[k] * 1e6 / Stopwatch.Frequency;
                    ph.Add(p);
                    gcs.Add((GC.CollectionCount(0) - g0) + 100 * (GC.CollectionCount(2) - g2));
                    cyc.Add(mcyc); gpa.Add((gpUs, ab));
                    var pa = m.PhaseAllocBytes; for (int k = 0; k < phAlloc.Length; k++) phAlloc[k] += pa[k];
                    frameNo.Add(i);
                }
                if (Environment.GetEnvironmentVariable("VK_TRACE") != null && i % 100 == 0) { var s0 = m.GetStats(); Console.WriteLine($"   f{i} upd {us:0}us res {s0.Resident.Sum()} rec {s0.Records} req {s0.Requested} gen {s0.Generating} meshPend {s0.MeshPending} pshow {s0.WaitingToShow} obs {s0.Obsolete} evq {s0.EvictBacklog} wn {s0.WaitingForNeighbours} displayed {s0.Displayed.Sum()} acc {s0.MeshesAccepted}"); }
                if (i % 60 == 0 && i >= skip)
                {
                    var st = m.GetStats();
                    resMax = Math.Max(resMax, st.Resident.Sum());
                    bytes = Math.Max(bytes, st.PayloadBytes);
                }
                { long c0 = Stopwatch.GetTimestamp(); long ce = c0 + Stopwatch.Frequency / 2000; double sink = 0; while (Stopwatch.GetTimestamp() < ce) sink += 1; if (i >= skip) ctl.Add((Stopwatch.GetTimestamp() - c0) * 1e6 / Stopwatch.Frequency - 500 + (sink < 0 ? 1 : 0)); }
                Thread.Sleep(0);
            }
            swRun.Stop();
            if (typeListener != null) lock (typeListener.Bytes) foreach (var kv in typeListener.Bytes.OrderByDescending(k => k.Value).Take(12)) Console.WriteLine($"   alloc type {kv.Key,-60} {kv.Value / 1024.0,10:0} KB (sampled)");
            StreamingAllocProbe.Enabled = false;
            {
                double mins = swRun.Elapsed.TotalMinutes, simMin = (frames - skip) / 60.0 / 60.0;
                Console.WriteLine($"-- Allocation at {speed:0} m/s over {frames - skip} frames ({simMin * 60:0} s simulated, {swRun.Elapsed.TotalSeconds:0.0} s wall): gen0 {GC.CollectionCount(0) - c0g0} gen1 {GC.CollectionCount(1) - c0g1} gen2 {GC.CollectionCount(2) - c0g2} (per simulated minute: {(GC.CollectionCount(0) - c0g0) / simMin:0} / {(GC.CollectionCount(1) - c0g1) / simMin:0} / {(GC.CollectionCount(2) - c0g2) / simMin:0}), total allocated {(GC.GetTotalAllocatedBytes() - c0alloc) / 1048576.0:0.0} MB");
                Console.WriteLine($"   last 1200 frames (20 s simulated, after warm-up): gen0 {GC.CollectionCount(0) - l0g0} gen1 {GC.CollectionCount(1) - l0g1} gen2 {GC.CollectionCount(2) - l0g2}, total allocated {(GC.GetTotalAllocatedBytes() - l0alloc) / 1048576.0:0.0} MB");
                foreach (AllocKind k in Enum.GetValues<AllocKind>()) { if (k == AllocKind.Count) continue; var (b, n) = StreamingAllocProbe.Get(k); Console.WriteLine($"   worker {k,-12} jobs {n,7} alloc {b / 1024.0,9:0.0} KB total, {(n > 0 ? b / (double)n : 0),9:0} B/job"); }
                Console.WriteLine("   mesh buffer pool misses by class (16 KB << class): " + string.Join(" ", StreamingAllocProbe.MeshBufferMisses().Select((c, k) => c > 0 ? $"{k}:{c}" : "").Where(x => x != "")));
                Console.WriteLine($"   main per Update (KB, mean) by phase: " + string.Join(" ", Enumerable.Range(0, (int)ResidencyPhase.Count).Select(k => $"{(ResidencyPhase)k}={phAlloc[k] / tot.Count / 1024:0.00}")) + $"; total {phAlloc.Sum() / tot.Count / 1024:0.00}");
            }
            var t = new List<double>(tot);
            t.Sort();
            string key = speed == 50 ? "Residency Update, 50 m/s" : "Residency Update, 300 m/s";
            rows.Add(BenchRow.Info(key, "us", t[t.Count / 2], $"median over {t.Count} frames at 60 Hz, mean {t.Average():0}, p99 {t[(int)(t.Count * 0.99)]:0}, max {t[^1]:0}"));
            rows.Add(BenchRow.Info($"Residency Update {speed:0} m/s, p99", "us", t[(int)(t.Count * 0.99)], "stop-and-go work like recentres lands here"));
            rows.Add(BenchRow.Info($"Residency Update {speed:0} m/s, max", "us", t[^1], "worst frame"));
            if (speed == 300)
            {
                rows.Add(BenchRow.Info("Residency resident chunks, 300 m/s", "chunks", resMax, "max over the run, all levels (uniform sky included)"));
                rows.Add(BenchRow.Info("Residency memory, 300 m/s", "MB", bytes / 1048576.0, "chunk payload in the sparse stores (meshes not counted)"));
            }
            Console.WriteLine($"   process: gen0 {GC.CollectionCount(0)} gen1 {GC.CollectionCount(1)} gen2 {GC.CollectionCount(2)} total alloc {GC.GetTotalAllocatedBytes() / 1048576} MB, main-thread alloc/frame mean {gpa.Average(x => x.Item2) / 1024:0} K, GC pause total {GC.GetTotalPauseDuration().TotalMilliseconds:0} ms");
            var order = Enumerable.Range(0, tot.Count).OrderBy(i => tot[i]).ToArray();
            Console.WriteLine($"-- Update phase split at {speed:0} m/s (us); columns: {string.Join(" ", Enum.GetNames<ResidencyPhase>().Take((int)ResidencyPhase.Count))}");
            void Show(string label, int idx) =>
                Console.WriteLine($"   {label,-8} total {tot[idx],7:0} Mcyc {cyc[idx],6:0} gcpause {gpa[idx].Item1,6:0} alloc {gpa[idx].Item2 / 1024,5}K frame {frameNo[idx],5} gc {gcs[idx] % 100}/{gcs[idx] / 100}: " + string.Join(" ", ph[idx].Select(v => $"{v,6:0}")));
            Show("p50", order[order.Length / 2]);
            Show("p99", order[(int)(order.Length * 0.99)]);
            for (int k = 1; k <= 5; k++) Show("max-" + k, order[^k]);
            ctl.Sort(); Console.WriteLine($"   control (500 us spin, overshoot us): p50 {ctl[ctl.Count / 2]:0} p99 {ctl[(int)(ctl.Count * 0.99)]:0} max {ctl[^1]:0}");
            Console.WriteLine($"   frames with a GC during Update: {gcs.Count(x => x > 0)}, mean phases: " + string.Join(" ", Enumerable.Range(0, (int)ResidencyPhase.Count).Select(k => $"{ph.Average(p => p[k]),6:0}")));
            var st2 = m.GetStats();
            rows.Add(BenchRow.Info($"Residency remeshes per chunk, {speed:0} m/s", "x", st2.MeshesAccepted / Math.Max(1.0, st2.ChunksMeshed), $"{st2.MeshesAccepted} meshes accepted for {st2.ChunksMeshed} distinct chunks, {st2.StaleMeshes} stale dropped"));
        }
    }

    // ---------------------------------------------------------------- sparse store

    private static void RegionStore(List<BenchRow> rows)
    {
        // Heightmap terrain, 8 x 3 x 8 chunks, carved with 1 m spheres at random surface points; the chunks whose
        // version changed are the "edited" chunks a streaming world would persist.
        var gen = new HeightmapGenerator { Seed = 1, BaseHeight = 40, Amplitude = 24, Frequency = 1f / 128f };
        var vol = new VoxelVolume(new Int3(8, 3, 8));
        var buf = new byte[VoxelVolume.ChunkVolume];
        for (int z = 0; z < 8; z++) for (int y = 0; y < 3; y++) for (int x = 0; x < 8; x++)
        { gen.Generate(new Int3(x, y, z), 0, buf); vol.WriteChunk(new Int3(x, y, z), buf); }
        var before = new Dictionary<Int3, uint>();
        for (int z = 0; z < 8; z++) for (int y = 0; y < 3; y++) for (int x = 0; x < 8; x++) before[new Int3(x, y, z)] = vol.ChunkVersion(new Int3(x, y, z));
        var rng = new Random(5);
        int carves = _quick ? 20 : 60;
        for (int i = 0; i < carves; i++)
        {
            int x = rng.Next(20, vol.Size.X - 20), z = rng.Next(20, vol.Size.Z - 20);
            for (int y = vol.Size.Y - 2; y > 4; y--)
                if (vol.Get(x, y, z) != 0) { VoxelEdit.CarveSphere(vol, _pal, new Vector3(x + .5f, y + .5f, z + .5f), 12.5f, BenchScene.CarvePower); break; }
        }
        var edited = before.Where(kv => vol.ChunkVersion(kv.Key) != kv.Value).Select(kv => kv.Key).ToArray();
        if (edited.Length == 0) throw new InvalidOperationException("no chunk was edited");
        var data = edited.Select(c => { var a = new byte[VoxelVolume.ChunkVolume]; vol.ReadChunk(c, a); return a; }).ToArray();

        foreach (bool deflate in new[] { true, false })
        {
            string tag = deflate ? "deflate" : "no deflate";
            string dir = Path.Combine(Path.GetTempPath(), "vkr-bench-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var store = new ChunkRegionStore(dir, new ChunkRegionStoreOptions { Deflate = deflate });
                for (int i = 0; i < edited.Length; i++) store.Save(edited[i], data[i]); // warm up
                int reps = _quick ? 3 : 10;
                var sw = Stopwatch.StartNew();
                for (int r = 0; r < reps; r++) for (int i = 0; i < edited.Length; i++) store.Save(edited[i], data[i]);
                double saveUs = sw.Elapsed.TotalMilliseconds * 1000 / (reps * edited.Length);
                sw.Restart();
                for (int r = 0; r < reps; r++) for (int i = 0; i < edited.Length; i++) store.TryLoad(edited[i], buf);
                double loadUs = sw.Elapsed.TotalMilliseconds * 1000 / (reps * edited.Length);
                store.Dispose();
                long bytes = 0;
                foreach (var f in Directory.GetFiles(dir, "*.vkr")) bytes += new FileInfo(f).Length;
                using var again = new ChunkRegionStore(dir, new ChunkRegionStoreOptions { Deflate = deflate });
                var cmp = new byte[VoxelVolume.ChunkVolume];
                for (int i = 0; i < edited.Length; i++)
                    if (!again.TryLoad(edited[i], cmp) || !cmp.AsSpan().SequenceEqual(data[i])) throw new InvalidOperationException("region store round trip mismatch");
                rows.Add(BenchRow.Info($"Region store save, {tag}", "us/chunk", saveUs, $"{edited.Length} edited chunks, includes {reps}x overwrite garbage"));
                rows.Add(BenchRow.Info($"Region store load, {tag}", "us/chunk", loadUs));
                rows.Add(BenchRow.Info($"Region store bytes/chunk, {tag}", "bytes", (double)bytes / edited.Length, $"file bytes incl. superseded records (upper bound), 32768 raw"));
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }
    }

    private static void SparseStore(List<BenchRow> rows)
    {
        var gen = new HeightmapGenerator { Seed = 1, BaseHeight = 64, Amplitude = 48, Frequency = 1f / 256f };
        // ~4600 chunks over four levels of detail: the surface slab of a 24 x 24 column patch per level.
        var data = new List<(int lod, Int3 c, byte[]? d, byte uni)>();
        for (int lod = 0; lod <= 3; lod++)
        {
            int ny = Math.Max(1, 4 >> lod);
            for (int z = -12; z < 12; z++) for (int y = 0; y < ny; y++) for (int x = -12; x < 12; x++)
            {
                var c = new Int3(x, y, z);
                if (gen.TryGetUniform(c, lod, out byte u)) { data.Add((lod, c, null, u)); continue; }
                var b = new byte[VoxelVolume.ChunkVolume];
                gen.Generate(c, lod, b);
                data.Add((lod, c, b, 0));
            }
        }
        var heavy = data.Where(e => e.d != null).ToList();

        SparseVolume Fill(bool packed)
        {
            var sv = new SparseVolume(MissingNeighbor.Air, packed);
            foreach (var e in data)
            {
                var c = e.c + new Int3(e.lod * 1000, 0, 0); // one store holds all levels here, only to measure
                if (e.d != null) sv.InstallChunk(c, e.d); else sv.InstallUniform(c, e.uni);
            }
            return sv;
        }

        foreach (bool packed in new[] { true, false })
        {
            double best = double.MaxValue;
            for (int rep = 0; rep < 5; rep++)
            {
                var sv = new SparseVolume(MissingNeighbor.Air, packed);
                var sw = Stopwatch.StartNew();
                foreach (var e in heavy) sv.InstallChunk(e.c + new Int3(e.lod * 1000, 0, 0), e.d!);
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds * 1000 / heavy.Count);
            }
            rows.Add(BenchRow.Info(packed ? "Sparse install, packed" : "Sparse install, plain arrays", "us/chunk", best, $"{heavy.Count} generated chunks, about a quarter collapse to uniform (min of 5)"));
        }

        // memory, measured by the GC (includes slots, payload objects, table)
        long Mem(Func<SparseVolume> make, out SparseVolume keep)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long before = GC.GetTotalMemory(true);
            keep = make();
            GC.Collect();
            return GC.GetTotalMemory(true) - before;
        }
        long plain = Mem(() => Fill(false), out var svPlain);
        long packedAtRest = Mem(() => Fill(true), out var svPacked);
        var st = svPacked.GetStats();
        rows.Add(BenchRow.Info("Sparse memory, 4600 chunks, plain", "MB", plain / 1048576.0, $"{svPlain.GetStats().Resident} resident, {svPlain.GetStats().Uniform} uniform"));
        rows.Add(BenchRow.Info("Sparse memory, 4600 chunks, packed at rest", "MB", packedAtRest / 1048576.0, $"{st.PackedOnly} packed, {st.Uniform} uniform, payload {st.PayloadBytes / 1048576.0:0.0} MB"));
        double nonUniform = st.PackedOnly; // chunks that stayed non-uniform after install
        rows.Add(BenchRow.Info("Sparse memory per chunk, plain", "KB", plain / nonUniform / 1024, "KB per non-uniform chunk (uniform chunks cost about 0.1 KB each)"));
        rows.Add(BenchRow.Info("Sparse memory per chunk, packed", "KB", packedAtRest / nonUniform / 1024, $"mean bytes by width: {Widths(heavy.Select(e => e.d!).Where(d => d.AsSpan().IndexOfAnyExcept(d[0]) >= 0))}"));

        // decode cost: drop every decoded array, then read each chunk once (the first read decodes)
        var decodeUs = new List<double>();
        for (int rep = 0; rep < 7; rep++)
        {
            svPacked.TrimDecoded(-1);
            var sw = Stopwatch.StartNew();
            foreach (var e in heavy) svPacked.ChunkRaw(e.c + new Int3(e.lod * 1000, 0, 0), out _, out _);
            decodeUs.Add(sw.Elapsed.TotalMilliseconds * 1000 / heavy.Count);
        }
        rows.Add(BenchRow.Info("Sparse decode (packed -> array)", "us/chunk", Median(decodeUs), "includes the 32 KB allocation"));
        var all = svPacked.GetStats();
        rows.Add(BenchRow.Info("Sparse memory, 4600 chunks, packed + decoded", "MB", (packedAtRest + (long)all.Decoded * VoxelVolume.ChunkVolume) / 1048576.0, $"{all.Decoded} decoded arrays on top (every chunk meshed once)"));

        // Get / Set
        var rng = new Random(9);
        var pts = new (int x, int y, int z)[4096];
        for (int i = 0; i < pts.Length; i++)
        {
            var e = heavy[rng.Next(heavy.Count)];
            var c = e.c + new Int3(e.lod * 1000, 0, 0);
            pts[i] = (c.X * 32 + rng.Next(32), c.Y * 32 + rng.Next(32), c.Z * 32 + rng.Next(32));
        }
        double GetNs(SparseVolume sv)
        {
            long acc = 0;
            for (int w = 0; w < 200; w++) foreach (var p in pts) acc += sv.Get(p.x, p.y, p.z);
            var sw = Stopwatch.StartNew();
            for (int w = 0; w < 1000; w++) foreach (var p in pts) acc += sv.Get(p.x, p.y, p.z);
            double ns = sw.Elapsed.TotalMilliseconds * 1e6 / (1000.0 * pts.Length);
            GC.KeepAlive(acc);
            return ns;
        }
        rows.Add(BenchRow.Info("Sparse Get", "ns", GetNs(svPlain), $"decoded/plain arrays; packed chunks without array: {GetNs(PackedOnly(svPacked, data)):0.0} ns; VoxelVolume reference {VolumeGetNs(pts):0.0} ns"));
        double setNs;
        {
            byte v = 20;
            foreach (var p in pts) svPlain.Set(p.x, p.y, p.z, v); // warm
            var sw = Stopwatch.StartNew();
            for (int w = 0; w < 200; w++) { v = (byte)(21 + (w & 1)); foreach (var p in pts) svPlain.Set(p.x, p.y, p.z, v); }
            setNs = sw.Elapsed.TotalMilliseconds * 1e6 / (200.0 * pts.Length);
        }
        rows.Add(BenchRow.Info("Sparse Set (edit, decoded chunk)", "ns", setNs, "interior and border voxels mixed"));

        // mesh throughput over the same data: LOD 0 patch as VoxelVolume (shifted to 0..23) and as SparseVolume
        var lod0 = data.Where(e => e.lod == 0).ToList();
        var vol = new VoxelVolume(new Int3(24, 4, 24));
        var sparse = new SparseVolume();
        var shift = new Int3(12, 0, 12);
        foreach (var e in lod0)
        {
            var vc = e.c + shift;
            if (e.d != null) { vol.WriteChunk(vc, e.d); sparse.InstallChunk(vc, e.d); }
            else { vol.FillChunk(vc, e.uni); sparse.InstallUniform(vc, e.uni); }
        }
        vol.ClearDirty();
        var mesh = lod0.Where(e => e.d != null || e.uni != 0).Select(e => e.c + shift).ToArray();
        int workers = Environment.ProcessorCount;
        double Best(IChunkSource src, bool cold)
        {
            double best = double.MaxValue;
            for (int rep = 0; rep < 5; rep++)
            {
                if (cold && src is SparseVolume sv) sv.TrimDecoded(-1);
                best = Math.Min(best, MeshPass(src, mesh, workers, out _, out _));
            }
            return mesh.Length / best;
        }
        rows.Add(BenchRow.Info("Mesh throughput, VoxelVolume (same data)", "chunks/s", Best(vol, false), $"{mesh.Length} chunks, {workers} workers"));
        rows.Add(BenchRow.Info("Mesh throughput, SparseVolume cold", "chunks/s", Best(sparse, true), "decoded arrays dropped before every pass"));
        rows.Add(BenchRow.Info("Mesh throughput, SparseVolume warm", "chunks/s", Best(sparse, false), "arrays already decoded"));
    }

    private static SparseVolume PackedOnly(SparseVolume sv, List<(int lod, Int3 c, byte[]? d, byte uni)> data)
    {
        sv.TrimDecoded(-1);
        return sv;
    }

    private static double VolumeGetNs((int x, int y, int z)[] pts)
    {
        var v = new VoxelVolume(new Int3(2, 2, 2));
        for (int i = 0; i < 3000; i++) v.Set(i % 64, (i * 7) % 64, (i * 13) % 64, (byte)(1 + i % 3));
        long acc = 0;
        var sw = Stopwatch.StartNew();
        for (int w = 0; w < 1000; w++) foreach (var p in pts) acc += v.Get(p.x & 63, p.y & 63, p.z & 63);
        GC.KeepAlive(acc);
        return sw.Elapsed.TotalMilliseconds * 1e6 / (1000.0 * pts.Length);
    }

    private static string Widths(IEnumerable<byte[]> chunks)
    {
        var counts = new int[5];
        long[] bytes = new long[5];
        foreach (var d in chunks)
        {
            var seen = new HashSet<byte>();
            foreach (var b in d) { seen.Add(b); if (seen.Count > 16) break; }
            int k = seen.Count <= 2 ? 1 : seen.Count <= 4 ? 2 : seen.Count <= 16 ? 3 : 4;
            counts[k]++;
            bytes[k] += k == 4 ? 32768 : 16 + 32768 * (k == 1 ? 1 : k == 2 ? 2 : 4) / 8;
        }
        string[] names = ["", "1-bit", "2-bit", "4-bit", "8-bit"];
        return string.Join(", ", Enumerable.Range(1, 4).Where(k => counts[k] > 0).Select(k => $"{names[k]} x{counts[k]}"));
    }

    private static void EditThroughput(List<BenchRow> rows)
    {
        // Rebuilds a fresh scene so earlier carves do not change the result, then carves many spheres in a grid
        // over the terrain. No meshing: this measures the edit itself.
        var vol = BenchScene.CreateVolume();
        BenchScene.Build(vol);
        vol.ClearDirty();
        float radius = 1.0f / BenchScene.VoxelSize;
        int count = _quick ? 200 : 1000;
        var rng = new Random(77);
        var centers = new Vector3[count];
        for (int i = 0; i < count; i++)
        {
            centers[i] = new Vector3(
                rng.Next((int)(vol.Size.X * 0.1), (int)(vol.Size.X * 0.9)),
                rng.Next(BenchScene.BedrockLayers + 4, vol.Size.Y - 2),
                rng.Next((int)(vol.Size.Z * 0.1), (int)(vol.Size.Z * 0.9)));
        }
        for (int i = 0; i < Math.Min(10, count); i++) VoxelEdit.CarveSphere(vol, _pal, centers[i], radius, 254); // warm-up
        long removed = 0;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < count; i++) removed += VoxelEdit.CarveSphere(vol, _pal, centers[i], radius, 254).Removed;
        sw.Stop();
        rows.Add(BenchRow.Info("Edit throughput", "voxels/s", removed / sw.Elapsed.TotalSeconds,
            $"{count} spheres r=12.5 voxels, {removed:N0} voxels removed in {sw.Elapsed.TotalMilliseconds:0.#} ms, {count / sw.Elapsed.TotalSeconds:N0} carves/s"));
    }

    // ---------------------------------------------------------------- island detach

    private static void IslandDetach(List<BenchRow> rows)
    {
        // Self-contained scene (independent of the bench scene): 3x3x3 chunks, a 4-voxel floor and a 12 x 40 x 12
        // voxel pillar (about 1 m x 3.2 m). A capsule cuts the pillar at its base; the part above floats.
        double budgetMs = Budgets.CarveVisibleFrames * 1000.0 / Budgets.TargetFps;
        int reps = _quick ? 3 : 11;
        var detach = new List<double>();
        var cut = new List<double>();
        int islandCount = 0;
        long islandVoxels = 0;
        for (int i = -1; i < reps; i++)
        {
            var v = new VoxelVolume(new Int3(3, 3, 3));
            v.FillBox(new Int3(0, 0, 0), new Int3(96, 4, 96), BenchScene.ConcreteA);
            v.FillBox(new Int3(42, 4, 42), new Int3(54, 44, 54), BenchScene.ConcreteB);
            v.ClearDirty();

            long t0 = Stopwatch.GetTimestamp();
            var edit = VoxelEdit.CarveCapsule(v, _pal, new Vector3(42, 6, 48), new Vector3(54, 6, 48), 8f, 254);
            long t1 = Stopwatch.GetTimestamp();
            if (!edit.Any) throw new InvalidOperationException("pillar cut removed no voxels");
            var islands = Islands.DetachFloating(v, _pal, edit.Min, edit.Max, Budgets.IslandMaxVoxels);
            long t2 = Stopwatch.GetTimestamp();

            if (islands.Count == 0) throw new InvalidOperationException("no island detached after cutting the pillar at its base");
            if (i < 0) continue; // warm-up
            detach.Add(Ms(t2 - t1));
            cut.Add(Ms(t1 - t0));
            islandCount = islands.Count;
            islandVoxels = 0;
            foreach (var isl in islands)
            {
                var g = isl.Grid.Size;
                islandVoxels += g.Volume;
            }
        }

        rows.Add(BenchRow.Measure("Island detach after pillar cut", "ms", Median(detach), budgetMs, BudgetKind.Max,
            $"{reps} run(s); carve itself {Median(cut):0.###} ms; budget = {Budgets.CarveVisibleFrames} frames at {Budgets.TargetFps} fps"));
        rows.Add(BenchRow.Info("Island count", "", islandCount, $"grid volume of detached part {islandVoxels:N0} voxels"));
    }
}


/// <summary>Counts sampled allocations by type (GC AllocationTick events, one per ~100 KB): VK_ALLOCTYPES=1.</summary>
internal sealed class AllocTypeListener : System.Diagnostics.Tracing.EventListener
{
    public readonly Dictionary<string, long> Bytes = new();
    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
    }
    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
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
