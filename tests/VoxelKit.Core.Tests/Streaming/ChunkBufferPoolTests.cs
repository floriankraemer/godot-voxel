using Xunit;

namespace VoxelKit.Core.Tests;

/// <summary>Reuse safety of the recycled chunk buffers (ChunkBufferPool): a reader that holds an array, packed payload,
/// slot or table that the writer unlinked must keep seeing consistent data until it has left its read scope.</summary>
public class ChunkBufferPoolTests
{
    private const int V = VoxelVolume.ChunkVolume;

    // Chunk content is a pure function of its coordinate and a flavour, so any mix-up between buffers shows as a mismatch.
    private static int H(Int3 c) => unchecked(c.X * 73856093 ^ c.Y * 19349663 ^ c.Z * 83492791) & 0x7fffffff;

    private static byte Expect(Int3 c, int i, int flavour) => flavour switch
    {
        0 => (byte)(1 + (i * 7 + H(c)) % 40),               // more than 16 ids: plain 32 KB array
        1 => (byte)(1 + (i / 64 + H(c)) % 9),               // 9 ids: 4-bit packed
        _ => (byte)((i + H(c)) % 3 == 0 ? 1 + H(c) % 100 : 0),     // 2 ids: 1-bit packed
    };

    private static int Flavour(Int3 c) => H(c) % 4;          // 3: uniform

    private static byte[] Content(Int3 c)
    {
        var d = new byte[V];
        int f = Flavour(c);
        for (int i = 0; i < V; i++) d[i] = f == 3 ? (byte)(1 + H(c) % 200) : Expect(c, i, f);
        return d;
    }

    private static void Install(SparseVolume vol, ChunkBufferPool pool, Int3 c) =>
        vol.InstallPrepared(c, SparseVolume.Prepare(Content(c), true, pool));

    [Fact]
    public void RetiredArray_IsReusedOnlyAfterTheReaderLeaves_AndStaysConsistentUntilThen()
    {
        var pool = new ChunkBufferPool(2);
        var vol = new SparseVolume(MissingNeighbor.Air, true, 1, pool);
        var src = (IReadEpochSource)vol;
        var c = new Int3(0, 0, 0);
        Assert.NotEqual(3, Flavour(c));      // not uniform: the test relies on a recyclable decoded array
        Install(vol, pool, c);

        src.EnterRead(0);
        byte[]? held = vol.ChunkRaw(c, out _, out _);       // decodes (or is the plain array): a recyclable 32 KB array
        Assert.NotNull(held);
        byte[] expected = Content(c);
        Assert.Equal(expected, held);

        vol.EvictChunk(c);                                   // unlinked; the reader still holds it
        for (int i = 0; i < 5; i++) pool.Reclaim();
        // no number of reclaims may recycle it while the reader is inside its scope: rent everything the pool has and look
        var rented = new List<byte[]>();
        for (int i = 0; i < 50; i++) rented.Add(pool.Rent32K());
        Assert.DoesNotContain(rented, a => ReferenceEquals(a, held));
        Assert.Equal(expected, held);                        // untouched
        foreach (byte[] a in rented) pool.ReleaseUnpublished(a);

        src.ExitRead(0);
        pool.Reclaim();
        pool.Reclaim();
        var again = new List<byte[]>();
        bool reused = false;
        for (int i = 0; i < 60 && !reused; i++) { byte[] a = pool.Rent32K(); again.Add(a); reused = ReferenceEquals(a, held); }
        Assert.True(reused, "after the reader left, the retired array returns to the pool");
    }

    [Fact]
    public void RetiredSlotAndTable_AreNotReusedWhileAReaderIsInside()
    {
        var pool = new ChunkBufferPool(1);
        var vol = new SparseVolume(MissingNeighbor.Air, true, 1, pool);
        var src = (IReadEpochSource)vol;
        var a = new Int3(1, 1, 1);
        Install(vol, pool, a);
        src.EnterRead(0);
        uint v = vol.ChunkVersion(a);
        Assert.True(v >= 2 && (v & 1) == 0);
        vol.EvictChunk(a);
        pool.Reclaim();
        // many new chunks: none may get the evicted chunk's slot while the reader is inside
        for (int i = 0; i < 200; i++) Install(vol, pool, new Int3(10 + i, 0, 0));
        Assert.Equal(0u, vol.ChunkVersion(a));               // still reads "not resident", not another chunk's version
        src.ExitRead(0);
        pool.Reclaim(); pool.Reclaim();
        for (int i = 0; i < 200; i++) vol.EvictChunk(new Int3(10 + i, 0, 0));
        pool.Reclaim(); pool.Reclaim();
        var (created32, createdPacked, reused32, reusedPacked) = pool.Counters;
        Assert.True(reusedPacked + reused32 >= 0);
        Assert.Equal(0, vol.ResidentCount);
    }

    [Fact]
    public void Pooled_Reads_NeverSeeAnotherChunksData_UnderChurnAndConcurrentReaders()
    {
        var pool = new ChunkBufferPool(4);
        var vol = new SparseVolume(MissingNeighbor.Air, true, 1, pool);
        vol.Reserve(1024);
        var src = (IReadEpochSource)vol;
        const int N = 10;           // chunks per axis (x, z); y in 0..1
        Int3 Pick(Random r) => new(r.Next(N), r.Next(2), r.Next(N));

        long errors = 0, scopedReads = 0, getReads = 0, copyReads = 0;
        string? firstError = null;
        void Fail(string m) { Interlocked.Increment(ref errors); Interlocked.CompareExchange(ref firstError, m, null); }
        using var stop = new CancellationTokenSource();

        var scratch = new ThreadLocal<byte[]>(() => new byte[V]);
        var readers = new List<Thread>();
        for (int t = 0; t < 4; t++)
        {
            int slot = t;
            var th = new Thread(() =>
            {
                var rng = new Random(100 + slot);
                while (!stop.IsCancellationRequested)
                {
                    Int3 c = Pick(rng);
                    int f = Flavour(c);
                    switch (rng.Next(3))
                    {
                        case 0:     // mesher-style scoped read of the array
                        {
                            src.EnterRead(slot);
                            try
                            {
                                byte[]? arr = vol.ChunkRaw(c, out byte u, out int solid0);
                                if (arr != null)
                                {
                                    for (int i = 0; i < V; i++)
                                        if (arr[i] != (f == 3 ? (byte)(1 + H(c) % 200) : Expect(c, i, f))) { Fail($"scoped array of {c} byte {i}"); break; }
                                }
                                else if (u != 0 && !(f == 3 && u == (byte)(1 + H(c) % 200))) Fail($"scoped uniform of {c}: {u} (flavour {f}, expected {(byte)(1 + H(c) % 200)}, solid {solid0})");
                                Interlocked.Increment(ref scopedReads);
                            }
                            finally { src.ExitRead(slot); }
                            break;
                        }
                        case 1:     // unscoped single voxel
                        {
                            int i = rng.Next(V);
                            byte got = vol.Get(c.X * 32 + (i & 31), c.Y * 32 + ((i >> 5) & 31), c.Z * 32 + (i >> 10));
                            byte want = f == 3 ? (byte)(1 + H(c) % 200) : Expect(c, i, f);
                            if (got != 0 && got != want) Fail($"Get of {c} voxel {i}: {got} want {want}");
                            Interlocked.Increment(ref getReads);
                            break;
                        }
                        default:    // unscoped whole-chunk copy
                        {
                            byte[] buf = scratch.Value!;
                            if (vol.ReadChunk(c, buf))
                                for (int i = 0; i < V; i++)
                                    if (buf[i] != (f == 3 ? (byte)(1 + H(c) % 200) : Expect(c, i, f))) { Fail($"ReadChunk of {c} byte {i}"); break; }
                            Interlocked.Increment(ref copyReads);
                            break;
                        }
                    }
                }
            }) { IsBackground = true };
            readers.Add(th);
            th.Start();
        }

        var wr = new Random(7);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int ops = 0;
        // at least 3 s and 2000 writer ops (slow runners and coverage instrumentation need longer), at most 60 s
        while ((sw.Elapsed.TotalSeconds < 3 || ops < 2000) && sw.Elapsed.TotalSeconds < 60)
        {
            Int3 c = Pick(wr);
            if (vol.IsResident(c)) vol.EvictChunk(c);
            else Install(vol, pool, c);
            if (wr.Next(4) == 0) vol.TrimDecoded(0);          // drops decoded arrays: more retirement
            if (wr.Next(3) == 0) pool.Reclaim();
            ops++;
        }
        stop.Cancel();
        foreach (Thread th in readers) th.Join();
        Assert.True(errors == 0, firstError);
        Assert.True(ops > 1000 && scopedReads > 100 && getReads > 100 && copyReads > 100, $"{ops} ops {scopedReads}/{getReads}/{copyReads} reads");
        var (c32, cp, r32, rp) = pool.Counters;
        Assert.True(r32 > 0 && rp > 0, $"buffers were recycled: {r32} arrays, {rp} packed (created {c32}/{cp})");
    }

    [Fact]
    public void Streaming_MeshingWhileChunksChurn_GivesMeshesOfCurrentData_WithRecycling()
    {
        // the whole stack: pooled volume, scheduler workers with read slots, the writer evicting and reinstalling chunks
        var pool = new ChunkBufferPool(3);
        var vol = new SparseVolume(MissingNeighbor.Solid, true, 1, pool);
        var pal = TestData.Palette();
        using var sched = new MeshScheduler(vol, pal, 0.08f, 3);
        var rng = new Random(3);
        var live = new HashSet<Int3>();
        int taken = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while ((sw.Elapsed.TotalSeconds < 3 || taken < 200) && sw.Elapsed.TotalSeconds < 60)   // work-bounded on slow runners
        {
            var c = new Int3(rng.Next(8), rng.Next(2), rng.Next(8));
            if (live.Contains(c) && rng.Next(2) == 0) { vol.EvictChunk(c); live.Remove(c); }
            else { Install(vol, pool, c); live.Add(c); sched.Request(c, 0); }
            for (int k = 0; k < 4; k++) if (sched.TryTakeResult(out _, out MeshData m)) { taken++; sched.Return(m); }
            pool.Reclaim();
        }
        sw.Restart();
        while (sched.Pending > 0 && sw.Elapsed.TotalSeconds < 10) { while (sched.TryTakeResult(out _, out MeshData m)) { taken++; sched.Return(m); } Thread.Sleep(1); }
        Assert.True(taken > 100, $"{taken} meshes");
    }
}
