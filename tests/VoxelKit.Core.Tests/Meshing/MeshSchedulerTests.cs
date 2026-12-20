namespace VoxelKit.Core.Tests;

public class MeshSchedulerTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    /// <summary>Takes results until the scheduler is drained, failing instead of hanging.</summary>
    private static List<(Int3 Chunk, MeshData Data)> Drain(MeshScheduler s, int timeoutMs = 15000)
    {
        var list = new List<(Int3, MeshData)>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (s.TryTakeResult(out var c, out var d)) { list.Add((c, d)); continue; }
            if (s.Pending == 0) break;
            if (sw.ElapsedMilliseconds > timeoutMs) Assert.Fail($"Scheduler did not drain: Pending = {s.Pending}");
            Thread.Sleep(1);
        }
        return list;
    }

    private static void TakeN(MeshScheduler s, int n, List<Int3> into, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (n > 0)
        {
            if (s.TryTakeResult(out var c, out var d)) { into.Add(c); s.Return(d); n--; continue; }
            if (sw.ElapsedMilliseconds > timeoutMs) Assert.Fail($"Timed out waiting for results; {n} missing, Pending = {s.Pending}");
            Thread.Sleep(1);
        }
    }

    private static VoxelVolume VolumeWithOneVoxelPerChunk(int nx, int ny, int nz)
    {
        var v = new VoxelVolume(new Int3(nx, ny, nz));
        for (int cz = 0; cz < nz; cz++)
            for (int cy = 0; cy < ny; cy++)
                for (int cx = 0; cx < nx; cx++)
                    v.Set(cx * 32 + 16, cy * 32 + 16, cz * 32 + 16, TestData.Soft);
        v.ClearDirty();
        return v;
    }

    [Fact]
    public void Request_CoalescesDuplicateChunks()
    {
        var v = VolumeWithOneVoxelPerChunk(2, 2, 2);
        using var s = new MeshScheduler(v, Pal, 1f, 2);
        var chunk = new Int3(1, 0, 1);
        for (int i = 0; i < 200; i++) s.Request(chunk, 200 - i);   // 200 requests, priorities improving

        // nothing is taken yet, so all requests must fold into one result
        TestData.WaitUntil(() => s.Pending == 1, "one pending result", 15000);
        Thread.Sleep(50);
        Assert.Equal(1, s.Pending);

        var results = Drain(s);
        Assert.Single(results);
        Assert.Equal(chunk, results[0].Chunk);
        Assert.Equal(12, MeshCheck.Triangles(results[0].Data));
        s.Return(results[0].Data);

        Thread.Sleep(100);
        Assert.False(s.TryTakeResult(out _, out var extra), "a duplicate result was delivered");
        Assert.Null(extra);
        Assert.Equal(0, s.Pending);
    }

    [Fact]
    public void Request_RepeatedWhileResultsAreFlowing_StillGivesOneResultPerBatch()
    {
        var v = VolumeWithOneVoxelPerChunk(3, 3, 1);
        using var s = new MeshScheduler(v, Pal, 1f, 2);
        for (int round = 0; round < 25; round++)
            for (int cy = 0; cy < 3; cy++)
                for (int cx = 0; cx < 3; cx++)
                    s.Request(new Int3(cx, cy, 0), round);
        TestData.WaitUntil(() => s.Pending == 9, "nine pending results");
        var results = Drain(s);
        Assert.Equal(9, results.Count);
        Assert.Equal(9, results.Select(r => r.Chunk).Distinct().Count());
    }

    [Fact]
    public void Results_ArriveForEveryRequestedChunk_IncludingEmptyOnes()
    {
        var v = new VoxelVolume(new Int3(4, 2, 2));
        v.FillBox(new Int3(0, 0, 0), new Int3(128, 5, 64), TestData.Brick);   // a slab through the bottom chunks
        v.ClearDirty();
        using var s = new MeshScheduler(v, Pal, 0.08f, 3);

        var wanted = new HashSet<Int3>();
        for (int z = 0; z < 2; z++)
            for (int y = 0; y < 2; y++)
                for (int x = 0; x < 4; x++)
                {
                    wanted.Add(new Int3(x, y, z));
                    s.Request(new Int3(x, y, z), x + y + z);
                }
        var results = Drain(s);
        Assert.Equal(16, results.Count);
        Assert.Equal(wanted, results.Select(r => r.Chunk).ToHashSet());
        foreach (var (chunk, data) in results)
        {
            MeshCheck.AssertConsistent(data);
            if (chunk.Y == 0) Assert.False(data.IsEmpty);            // slab chunks have visible faces
            else Assert.True(data.IsEmpty);                          // the chunks above are air
            Assert.True(data.CollisionVertexCount > 0 == !data.IsEmpty);
        }
        foreach (var r in results) s.Return(r.Data);
        Assert.Equal(0, s.Pending);
    }

    [Fact]
    public void Results_MatchADirectMeshOfTheSameChunk()
    {
        var v = new VoxelVolume(new Int3(2, 1, 2));
        var rng = new System.Random(4);
        for (int i = 0; i < 4000; i++)
            v.Set(rng.Next(64), rng.Next(32), rng.Next(64), (byte)(1 + rng.Next(3)));
        v.ClearDirty();
        using var s = new MeshScheduler(v, Pal, 0.08f, 2);
        foreach (var c in v.NonEmptyChunks().ToList()) s.Request(c, 0);
        var results = Drain(s);
        Assert.Equal(4, results.Count);
        foreach (var (chunk, data) in results)
        {
            var direct = MeshCheck.Build(v, Pal, 0.08f, true, chunk * 32, new Int3(32, 32, 32));
            Assert.True(MeshCheck.SameMesh(direct, data), $"chunk {chunk} differs from a direct build");
        }
    }

    [Fact]
    public void ShaderAo_ResultsHaveNoBakedAo_AndOccupancyMatchesTheVolume()
    {
        var v = new VoxelVolume(new Int3(2, 2, 2));
        var rng = new System.Random(9);
        for (int i = 0; i < 20000; i++)
            v.Set(rng.Next(64), rng.Next(64), rng.Next(64), (byte)(1 + rng.Next(3)));
        v.ClearDirty();
        using var s = new MeshScheduler(v, Pal, 0.08f, 2, shaderAo: true);
        foreach (var c in v.NonEmptyChunks().ToList()) s.Request(c, 0);
        var results = Drain(s);
        Assert.Equal(8, results.Count);
        foreach (var (chunk, data) in results)
        {
            var direct = new MeshData();
            GreedyMesher.Build(v, chunk * 32, new Int3(32, 32, 32), Pal, 0.08f, direct, true, bakeAo: false);
            Assert.True(MeshCheck.SameMesh(direct, data), $"chunk {chunk} differs from a direct build without baked AO");

            Assert.True(data.HasOccupancy);
            var occ = data.Occupancy!;
            for (int pz = 0; pz < MeshData.OccupancyPad; pz++)
                for (int py = 0; py < MeshData.OccupancyPad; py++)
                    for (int px = 0; px < MeshData.OccupancyPad; px++)
                    {
                        int x = chunk.X * 32 + px - 1, y = chunk.Y * 32 + py - 1, z = chunk.Z * 32 + pz - 1;
                        bool expected = v.Get(x, y, z) != 0; // outside the volume reads as empty
                        int bit = (occ[(pz * MeshData.OccupancyPad + py) * MeshData.OccupancyRowBytes + (px >> 3)] >> (px & 7)) & 1;
                        Assert.True(expected == (bit == 1), $"chunk {chunk} padded ({px}, {py}, {pz})");
                    }
            s.Return(data);
        }
    }

    [Fact]
    public void BakedAoMode_ResultsCarryNoOccupancy()
    {
        var v = VolumeWithOneVoxelPerChunk(1, 1, 1);
        using var s = new MeshScheduler(v, Pal, 1f, 1);
        s.Request(Int3.Zero, 0);
        var results = Drain(s);
        Assert.Single(results);
        Assert.False(results[0].Data.HasOccupancy);
    }

    [Fact]
    public void OutOfBoundsChunks_AreIgnored()
    {
        var v = VolumeWithOneVoxelPerChunk(1, 1, 1);
        using var s = new MeshScheduler(v, Pal, 1f, 1);
        s.Request(new Int3(5, 0, 0), 0);
        s.Request(new Int3(-1, 0, 0), 0);
        Assert.Equal(0, s.Pending);
        Assert.False(s.TryTakeResult(out _, out var d));
        Assert.Null(d);
    }

    // ---- priority --------------------------------------------------------------------------------------------

    /// <summary>
    /// Fills the single worker's result limit with 64 chunks of priority 0, so it blocks. Then <paramref name="queue"/>
    /// queues a batch (priorities 1 and up), and the batch results are collected after the held ones.
    /// </summary>
    private static List<Int3> BatchOrder(Action<MeshScheduler> queue, int batchSize)
    {
        var v = VolumeWithOneVoxelPerChunk(10, 10, 1);
        using var s = new MeshScheduler(v, Pal, 1f, 1);
        for (int i = 0; i < MeshScheduler.ReadyMeshLimit; i++) s.Request(new Int3(i % 10, i / 10, 0), 0);
        queue(s);
        var taken = new List<Int3>();
        TakeN(s, MeshScheduler.ReadyMeshLimit + batchSize, taken);
        return taken.Skip(MeshScheduler.ReadyMeshLimit).ToList();
    }

    [Fact]
    public void Priority_LowerNumbersAreMeshedFirst()
    {
        var chunks = Enumerable.Range(64, 20).Select(i => new Int3(i % 10, i / 10, 0)).ToArray();
        var prios = Enumerable.Range(1, 20).OrderBy(i => (i * 7919) % 23).ToArray();   // a fixed shuffle
        Assert.False(prios.SequenceEqual(prios.OrderBy(p => p)));

        var order = BatchOrder(s =>
        {
            for (int i = 0; i < chunks.Length; i++) s.Request(chunks[i], prios[i]);
        }, chunks.Length);

        var expected = chunks.Zip(prios).OrderBy(t => t.Second).Select(t => t.First).ToList();
        Assert.Equal(expected, order);
    }

    [Fact]
    public void Priority_RequestingAgainWithABetterPriorityMovesTheChunkUp()
    {
        var a = new Int3(4, 6, 0);
        var b = new Int3(5, 6, 0);
        var c = new Int3(6, 6, 0);
        var order = BatchOrder(s =>
        {
            s.Request(a, 30);
            s.Request(b, 20);
            s.Request(c, 10);
            s.Request(a, 5);     // better: moves ahead
            s.Request(c, 99);    // worse: ignored
        }, 3);
        Assert.Equal(new[] { a, c, b }, order);
    }

    // ---- edits while pending -----------------------------------------------------------------------------------

    [Fact]
    public void ChunkEditedWhilePending_DeliversAResultMatchingTheFinalData()
    {
        var v = new VoxelVolume(new Int3(2, 1, 1));
        v.FillBox(new Int3(0, 0, 0), new Int3(64, 4, 32), TestData.Soft);
        v.ClearDirty();
        using var s = new MeshScheduler(v, Pal, 1f, 2);

        s.Request(new Int3(0, 0, 0), 0);
        v.Set(10, 10, 10, TestData.Brick);          // edit after the request
        s.Request(new Int3(0, 0, 0), 0);
        v.Set(11, 10, 10, TestData.Hard);
        v.Set(31, 2, 5, 0);                         // border voxel: also changes chunk 1's border
        s.Request(new Int3(0, 0, 0), 0);
        s.Request(new Int3(1, 0, 0), 0);
        v.Set(40, 20, 20, TestData.Metal);
        s.Request(new Int3(1, 0, 0), 0);

        var latest = new Dictionary<Int3, MeshData>();
        foreach (var (c, d) in Drain(s)) latest[c] = d;

        foreach (var chunk in new[] { new Int3(0, 0, 0), new Int3(1, 0, 0) })
        {
            var direct = MeshCheck.Build(v, Pal, 1f, true, chunk * 32, new Int3(32, 32, 32));
            Assert.True(MeshCheck.SameMesh(direct, latest[chunk]), $"stale mesh delivered for chunk {chunk}");
        }
    }

    [Fact]
    public void ResultOfAStaleRequest_IsReplacedWhenTheChunkChangesBeforeTheResultIsTaken()
    {
        var v = new VoxelVolume(new Int3(1, 1, 1));
        v.Set(5, 5, 5, TestData.Soft);
        v.ClearDirty();
        using var s = new MeshScheduler(v, Pal, 1f, 1);

        s.Request(Int3.Zero, 0);
        TestData.WaitUntil(() => s.Pending == 1, "first request registered");
        Thread.Sleep(100);                     // let the worker finish and park the untaken result
        v.Set(9, 9, 9, TestData.Soft);         // the parked result is now stale
        s.Request(Int3.Zero, 0);

        var results = Drain(s);
        Assert.Single(results);
        Assert.Equal(24, MeshCheck.Triangles(results[0].Data));
    }

    [Fact]
    public void ConcurrentEditsAndRequests_EndWithMeshesThatMatchTheFinalVolume()
    {
        var v = new VoxelVolume(new Int3(2, 2, 1));
        v.FillBox(new Int3(0, 0, 0), new Int3(64, 8, 32), TestData.Soft);
        v.ClearDirty();
        using var s = new MeshScheduler(v, Pal, 1f, 3);
        var rng = new System.Random(99);
        var latest = new Dictionary<Int3, MeshData>();

        for (int i = 0; i < 400; i++)
        {
            for (int k = 0; k < 6; k++)
            {
                // concentrate on the chunk borders (x = 31/32, y = 31/32) so neighbours are involved
                int x = rng.Next(4) == 0 ? 30 + rng.Next(4) : rng.Next(64);
                int y = rng.Next(4) == 0 ? 30 + rng.Next(4) : rng.Next(12);
                v.Set(x, y, rng.Next(32), (byte)rng.Next(3));
            }
            while (v.TryDequeueDirty(out var c)) s.Request(c, rng.Next(10));
            while (s.TryTakeResult(out var rc, out var rd))
            {
                if (latest.TryGetValue(rc, out var old)) s.Return(old);
                latest[rc] = rd;
            }
        }
        foreach (var (c, d) in Drain(s))
        {
            if (latest.TryGetValue(c, out var old)) s.Return(old);
            latest[c] = d;
        }

        foreach (var (chunk, data) in latest)
        {
            var direct = MeshCheck.Build(v, Pal, 1f, true, chunk * 32, new Int3(32, 32, 32));
            Assert.True(MeshCheck.SameMesh(direct, data), $"mesh for chunk {chunk} does not match the final data");
        }
    }

    // ---- lifecycle ---------------------------------------------------------------------------------------------

    [Fact]
    public void Return_AllowsBuffersToBeReusedWithoutCorruption()
    {
        var v = VolumeWithOneVoxelPerChunk(2, 2, 2);
        using var s = new MeshScheduler(v, Pal, 1f, 2);
        for (int round = 0; round < 5; round++)
        {
            foreach (var c in v.NonEmptyChunks().ToList()) s.Request(c, 0);
            var results = Drain(s);
            Assert.Equal(8, results.Count);
            foreach (var (_, d) in results)
            {
                Assert.Equal(12, MeshCheck.Triangles(d));
                MeshCheck.AssertConsistent(d);
                s.Return(d);
            }
        }
        s.Return(null!);                       // tolerated
        s.Return(new MeshData());              // a foreign buffer is tolerated
    }

    [Fact]
    public async Task Dispose_StopsTheWorkers_IgnoresLaterRequests_AndIsIdempotent()
    {
        var v = VolumeWithOneVoxelPerChunk(3, 3, 3);
        var s = new MeshScheduler(v, Pal, 1f, 3);
        foreach (var c in v.NonEmptyChunks().ToList()) s.Request(c, 0);

        Assert.True(await CompletesWithin(Task.Run(s.Dispose), 10000), "Dispose did not return: a worker is stuck");

        int pendingAfter = s.Pending;
        s.Request(new Int3(0, 0, 0), 0);
        Assert.Equal(pendingAfter, s.Pending);

        Assert.True(await CompletesWithin(Task.Run(s.Dispose), 10000));   // second call is harmless
        Thread.Sleep(50);
        Assert.Equal(pendingAfter, s.Pending);          // nothing runs any more
    }

    [Fact]
    public async Task Dispose_WhileWorkersAreBlockedByBackPressure_DoesNotHang()
    {
        var v = VolumeWithOneVoxelPerChunk(10, 10, 1);
        var s = new MeshScheduler(v, Pal, 1f, 2);
        for (int i = 0; i < 100; i++) s.Request(new Int3(i % 10, i / 10, 0), i);   // more than ReadyMeshLimit, none taken
        Thread.Sleep(100);
        Assert.True(await CompletesWithin(Task.Run(s.Dispose), 10000), "Dispose hung while workers waited for the consumer");
    }

    [Fact]
    public void Constructor_RequiresVolumeAndPalette_AndAtLeastOneWorkerIsStarted()
    {
        var v = VolumeWithOneVoxelPerChunk(1, 1, 1);
        Assert.Throws<ArgumentNullException>(() => new MeshScheduler(null!, Pal, 1f, 1));
        Assert.Throws<ArgumentNullException>(() => new MeshScheduler(v, null!, 1f, 1));
        using var s = new MeshScheduler(v, Pal, 1f, 0);   // clamped to one worker
        s.Request(Int3.Zero, 0);
        var results = Drain(s);
        Assert.Single(results);
    }

    [Fact]
    public void Reprioritize_ReordersQueuedChunksByNewDistance()
    {
        // One worker stalls once ReadyMeshLimit results wait, so the rest stays queued while we re-rank it.
        var v = VolumeWithOneVoxelPerChunk(8, 8, 4); // 256 chunks
        using var s = new MeshScheduler(v, Pal, 1f, 1);
        var far = new System.Numerics.Vector3(0.5f, 0.5f, 0.5f);
        var focus = new System.Numerics.Vector3(7.5f, 7.5f, 3.5f);
        for (int z = 0; z < 4; z++) for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++)
            s.Request(new Int3(x, y, z), MeshScheduler.PriorityOf(new Int3(x, y, z), far));
        TestData.WaitUntil(() => s.Pending == 256, "all pending", 5000);
        Thread.Sleep(300); // worker stalls at the ready limit
        s.Reprioritize(focus);

        var order = new List<Int3>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (order.Count < 256)
        {
            if (s.TryTakeResult(out var c, out var d)) { order.Add(c); s.Return(d); continue; }
            if (sw.ElapsedMilliseconds > 15000) Assert.Fail("timeout");
            Thread.Sleep(1);
        }
        Assert.Equal(256, order.Distinct().Count());
        // Skip what was meshed (or in flight) before the re-rank.
        var tail = order.Skip(MeshScheduler.ReadyMeshLimit + 2).Select(c => MeshScheduler.PriorityOf(c, focus)).ToList();
        Assert.True(tail.Count > 100);
        for (int i = 1; i < tail.Count; i++) Assert.True(tail[i - 1] <= tail[i], $"order broken at {i}");
    }

    [Fact]
    public void ReprioritizeWithKeyFunction_AndRequestBatch_OrderLikeTheVectorOverload()
    {
        var v = VolumeWithOneVoxelPerChunk(8, 8, 4);
        using var s = new MeshScheduler(v, Pal, 1f, 1);
        var far = new System.Numerics.Vector3(0.5f, 0.5f, 0.5f);
        var focus = new System.Numerics.Vector3(7.5f, 7.5f, 3.5f);
        var keys = new List<Int3>();
        var pri = new List<int>();
        for (int z = 0; z < 4; z++) for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++)
        {
            keys.Add(new Int3(x, y, z));
            pri.Add(MeshScheduler.PriorityOf(new Int3(x, y, z), far));
        }
        s.RequestBatch(keys.ToArray(), pri.ToArray());
        TestData.WaitUntil(() => s.Pending == 256, "all pending", 5000);
        Thread.Sleep(300);
        s.Reprioritize(c => MeshScheduler.PriorityOf(c, focus));

        var order = new List<Int3>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (order.Count < 256)
        {
            if (s.TryTakeResult(out var c, out var d)) { order.Add(c); s.Return(d); continue; }
            if (sw.ElapsedMilliseconds > 15000) Assert.Fail("timeout");
            Thread.Sleep(1);
        }
        Assert.Equal(256, order.Distinct().Count());
        var tail = order.Skip(MeshScheduler.ReadyMeshLimit + 2).Select(c => MeshScheduler.PriorityOf(c, focus)).ToList();
        for (int i = 1; i < tail.Count; i++) Assert.True(tail[i - 1] <= tail[i], $"order broken at {i}");
    }

    [Fact]
    public async Task Reprioritize_ConcurrentWithRequestsAndCompletion_LosesAndDuplicatesNothing()
    {
        var v = VolumeWithOneVoxelPerChunk(6, 6, 6);
        using var s = new MeshScheduler(v, Pal, 1f, 3);
        using var cts = new CancellationTokenSource();
        var rnd = new Random(7);
        var reprio = Task.Run(() =>
        {
            var r = new Random(3);
            while (!cts.IsCancellationRequested)
                s.Reprioritize(new System.Numerics.Vector3(r.Next(6), r.Next(6), r.Next(6)));
        });
        var seen = new HashSet<Int3>();
        for (int round = 0; round < 5; round++)
        {
            for (int z = 0; z < 6; z++) for (int y = 0; y < 6; y++) for (int x = 0; x < 6; x++)
                s.Request(new Int3(x, y, z), rnd.Next(1000));
            seen.Clear();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (seen.Count < 216 || s.Pending > 0)
            {
                if (s.TryTakeResult(out var c, out var d)) { Assert.True(seen.Add(c), "duplicate result " + c); s.Return(d); continue; }
                if (sw.ElapsedMilliseconds > 15000) Assert.Fail($"timeout, Pending = {s.Pending}");
                Thread.Sleep(1);
            }
            Assert.Equal(216, seen.Count);
        }
        cts.Cancel();
        await reprio;
        Assert.Equal(0, s.Pending);
    }

    /// <summary>True when <paramref name="t"/> finishes within <paramref name="ms"/> milliseconds (rethrows its exception).</summary>
    private static async Task<bool> CompletesWithin(Task t, int ms)
    {
        if (await Task.WhenAny(t, Task.Delay(ms)) != t) return false;
        await t;
        return true;
    }
}
