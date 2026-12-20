using System.Diagnostics;

namespace VoxelKit.Core.Tests;

public class SparseVolumeTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();
    private const int V = VoxelVolume.ChunkVolume;

    private static byte[] RandomChunk(System.Random rng, int distinct, bool sparse = false)
    {
        var d = new byte[V];
        for (int i = 0; i < V; i++) d[i] = sparse && rng.Next(4) != 0 ? (byte)0 : (byte)(1 + rng.Next(distinct));
        return d;
    }

    private static Int3 Local(int i) => new(i & 31, (i >> 5) & 31, i >> 10);

    // ---------------------------------------------------------------- palette round trips

    [Theory]
    [InlineData(1, 0)]   // uniform
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 2)]
    [InlineData(5, 4)]
    [InlineData(16, 4)]
    [InlineData(17, 8)]  // more than 16 ids: plain array
    [InlineData(200, 8)]
    public void Install_RoundTrips_AndPicksTheNarrowestWidth(int distinct, int bits)
    {
        var rng = new System.Random(distinct);
        var data = new byte[V];
        for (int i = 0; i < V; i++) data[i] = (byte)(distinct == 1 ? 7 : rng.Next(distinct));
        if (distinct > 1) for (int k = 0; k < distinct; k++) data[k * 37] = (byte)k; // every id present
        var sv = new SparseVolume();
        var c = new Int3(-3, 2, -9);
        sv.InstallChunk(c, data);

        var back = new byte[V];
        Assert.True(sv.ReadChunk(c, back));
        Assert.Equal(data, back);
        for (int i = 0; i < V; i += 97)
        {
            var l = Local(i);
            Assert.Equal(data[i], sv.Get(c.X * 32 + l.X, c.Y * 32 + l.Y, c.Z * 32 + l.Z));
        }
        var stats = sv.GetStats();
        if (bits == 0) { Assert.Equal(1, stats.Uniform); Assert.Equal(0, stats.PayloadBytes); }
        else if (bits == 8) { Assert.Equal(1, stats.Decoded); Assert.Equal(V, stats.PayloadBytes); }
        else { Assert.Equal(1, stats.PackedOnly); Assert.Equal(16 + V * bits / 8, stats.PayloadBytes); }

        byte[]? raw = sv.ChunkRaw(c, out byte u, out int solid);
        if (bits == 0) { Assert.Null(raw); Assert.Equal(7, u); Assert.Equal(V, solid); }
        else
        {
            Assert.Equal(data, raw);
            Assert.Equal(V - data.Count(b => b == 0), solid);
        }
    }

    [Fact]
    public void PackedFalse_KeepsPlainArrays()
    {
        var sv = new SparseVolume(packed: false);
        var data = RandomChunk(new System.Random(1), 3);
        sv.InstallChunk(new Int3(0, 0, 0), data);
        Assert.Equal(1, sv.GetStats().Decoded);
        Assert.Equal(0, sv.TrimDecoded(0));
        Assert.Equal(data, sv.ChunkRaw(new Int3(0, 0, 0), out _, out _));
    }

    [Fact]
    public void EditThenTrim_RebuildsPackedForm_AndKeepsVoxels()
    {
        var sv = new SparseVolume();
        var c = new Int3(1, -1, 0);
        var data = RandomChunk(new System.Random(2), 3);
        sv.InstallChunk(c, data);
        Assert.Equal(1, sv.GetStats().PackedOnly);
        sv.Set(32 + 5, -32 + 6, 7, 9);              // decodes, edits
        data[5 | (6 << 5) | (7 << 10)] = 9;
        Assert.Equal(1, sv.GetStats().Decoded);
        for (int i = 0; i < 3; i++) sv.TrimDecoded(1);
        Assert.Equal(1, sv.GetStats().PackedOnly);
        var back = new byte[V];
        sv.ReadChunk(c, back);
        Assert.Equal(data, back);
        Assert.Equal(9, sv.Get(32 + 5, -32 + 6, 7));
    }

    [Fact]
    public void CarvedToUniform_CollapsesOnTrim()
    {
        var sv = new SparseVolume();
        var c = Int3.Zero;
        sv.InstallUniform(c, 3);
        sv.Set(1, 1, 1, 0);
        Assert.Equal(1, sv.GetStats().Decoded);
        sv.Set(1, 1, 1, 3);
        for (int i = 0; i < 3; i++) sv.TrimDecoded(1);
        Assert.Equal(1, sv.GetStats().Uniform);
        Assert.True(sv.IsChunkUniform(c, out byte id));
        Assert.Equal(3, id);
    }

    // ---------------------------------------------------------------- coordinates, versions, dirty

    [Fact]
    public void NegativeCoordinates_GetSetAndBorderBumps()
    {
        var sv = new SparseVolume();
        for (int z = -2; z <= 0; z++) for (int y = -2; y <= 0; y++) for (int x = -2; x <= 0; x++) sv.InstallUniform(new Int3(x, y, z), 0);
        while (sv.TryDequeueDirty(out _)) { }
        var a = new Int3(-1, -1, -1);
        var b = new Int3(0, -1, -1);
        uint va = sv.ChunkVersion(a), vb = sv.ChunkVersion(b);
        sv.Set(-1, -1, -1, 5);                        // local (31,31,31) of chunk (-1,-1,-1): on the border of its neighbours
        Assert.Equal(5, sv.Get(-1, -1, -1));
        Assert.Equal(0, sv.Get(-1, -1, 0));
        Assert.Equal(0u, sv.ChunkVersion(a) & 1);
        Assert.True(sv.ChunkVersion(a) > va);
        Assert.True(sv.ChunkVersion(new Int3(0, 0, 0)) > 0);
        Assert.Equal(vb + 2, sv.ChunkVersion(b));     // x-neighbour sees the voxel in its border
        Assert.True(sv.DirtyCount >= 8);
        sv.Set(-60, -60, -60, 3);                     // chunk (-2,-2,-2): resident
        Assert.Equal(3, sv.Get(-60, -60, -60));
        sv.Set(1000, 0, 0, 3);                        // not resident: ignored
        Assert.Equal(0, sv.Get(1000, 0, 0));
        Assert.True(sv.ResidentBounds(out var mn, out var mx));
        Assert.Equal(new Int3(-2, -2, -2), mn);
        Assert.Equal(new Int3(0, 0, 0), mx);
    }

    [Fact]
    public void ResidentBounds_FollowsInstallsAndEvictions_LikeAFullScan()
    {
        var sv = new SparseVolume();
        var rng = new Random(5);
        var live = new HashSet<Int3>();
        for (int i = 0; i < 4000; i++)
        {
            var c = new Int3(rng.Next(-6, 7), rng.Next(-3, 4), rng.Next(-6, 7));
            if (live.Contains(c) && rng.Next(3) != 0) { sv.EvictChunk(c); live.Remove(c); }
            else if (!live.Contains(c)) { sv.InstallUniform(c, 1); live.Add(c); }
            if (i % 7 != 0) continue;
            bool any = sv.ResidentBounds(out var mn, out var mx);
            Assert.Equal(live.Count > 0, any);
            if (!any) continue;
            Assert.Equal(new Int3(live.Min(v => v.X), live.Min(v => v.Y), live.Min(v => v.Z)), mn);
            Assert.Equal(new Int3(live.Max(v => v.X), live.Max(v => v.Y), live.Max(v => v.Z)), mx);
        }
    }

    [Fact]
    public void EvictReinstall_VersionsStayMonotonic_EvenWhenSideTableOverflows()
    {
        var sv = new SparseVolume { MaxEvictedVersions = 3 };
        var cs = Enumerable.Range(0, 10).Select(i => new Int3(i, -i, 4)).ToArray();
        var last = new uint[cs.Length];
        for (int round = 0; round < 6; round++)
        {
            foreach (var c in cs) sv.InstallUniform(c, (byte)(round + 1));
            for (int i = 0; i < cs.Length; i++)
            {
                uint v = sv.ChunkVersion(cs[i]);
                Assert.Equal(0u, v & 1);
                Assert.True(v > last[i], $"round {round} chunk {cs[i]}: {v} <= {last[i]}");
                last[i] = v;
            }
            foreach (var c in cs) sv.EvictChunk(c);
            Assert.Equal(0u, sv.ChunkVersion(cs[0]));
            Assert.False(sv.IsResident(cs[0]));
        }
        Assert.Equal(0, sv.ResidentCount);
    }

    [Fact]
    public void Dirty_InstallMarksChunkAndResidentNeighbours_EvictedNeverReported()
    {
        var sv = new SparseVolume();
        sv.InstallUniform(new Int3(0, 0, 0), 1);
        sv.InstallUniform(new Int3(1, 0, 0), 1);
        sv.InstallUniform(new Int3(5, 5, 5), 1);
        var got = new HashSet<Int3>();
        while (sv.TryDequeueDirty(out var c)) got.Add(c);
        Assert.Equal(3, got.Count);
        sv.EvictChunk(new Int3(0, 0, 0));
        Assert.True(sv.TryDequeueDirty(out var n));
        Assert.Equal(new Int3(1, 0, 0), n);              // the neighbour must remesh
        Assert.False(sv.TryDequeueDirty(out _));
        Assert.Equal(0, sv.DirtyCount);
        sv.InstallUniform(new Int3(1, 0, 0), 2);
        sv.EvictChunk(new Int3(1, 0, 0));
        Assert.False(sv.TryDequeueDirty(out _));
    }

    [Fact]
    public void ManyChunks_GrowTheTable_AndAllStayFindable()
    {
        var sv = new SparseVolume();
        var rng = new System.Random(5);
        var set = new HashSet<Int3>();
        while (set.Count < 5000) set.Add(new Int3(rng.Next(-300, 300), rng.Next(-8, 8), rng.Next(-300, 300)));
        foreach (var c in set) sv.InstallUniform(c, (byte)(1 + (c.X & 7)));
        foreach (var c in set.Take(2500)) sv.EvictChunk(c);
        foreach (var c in set.Skip(2500)) Assert.Equal(1 + (c.X & 7), sv.Get(c.X * 32, c.Y * 32, c.Z * 32));
        foreach (var c in set.Take(2500)) Assert.False(sv.IsResident(c));
        foreach (var c in set.Take(1000)) sv.InstallUniform(c, 9);
        Assert.Equal(3500, sv.ResidentCount);
        Assert.Equal(3500, sv.ResidentChunks().Count());
    }

    [Fact]
    public void MissingNeighbor_SolidHidesBorderFaces_AirShowsThem()
    {
        var data = new byte[V];
        Array.Fill(data, (byte)1);
        data[5] = 0; // not uniform
        foreach (var mode in new[] { MissingNeighbor.Air, MissingNeighbor.Solid })
        {
            var sv = new SparseVolume(mode);
            sv.InstallChunk(Int3.Zero, data);
            using var s = new MeshScheduler(sv, Pal, 1f, 1);
            s.Request(Int3.Zero, 0);
            var sw = Stopwatch.StartNew();
            MeshData? d;
            while (!s.TryTakeResult(out _, out d!)) { Assert.True(sw.ElapsedMilliseconds < 15000); Thread.Sleep(1); }
            if (mode == MissingNeighbor.Air) Assert.True(d.VertexCount > 40);       // six walls plus the hole
            else Assert.True(d.VertexCount <= 24);                                 // only the hole's faces
            s.Return(d);
        }
    }

    // ---------------------------------------------------------------- mesh equivalence with VoxelVolume

    private static Dictionary<Int3, MeshData> MeshAll(IChunkSource src, IEnumerable<Int3> chunks)
    {
        using var s = new MeshScheduler(src, Pal, 0.08f, 2);
        foreach (var c in chunks) s.Request(c, 0);
        var got = new Dictionary<Int3, MeshData>();
        var sw = Stopwatch.StartNew();
        while (s.Pending > 0)
        {
            if (s.TryTakeResult(out var c, out var d)) got[c] = d;
            else { Assert.True(sw.ElapsedMilliseconds < 20000, "did not drain"); Thread.Sleep(1); }
        }
        while (s.TryTakeResult(out var c, out var d)) got[c] = d;
        return got;
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(-7, -3, -100)]
    public void MeshesEqualAVoxelVolumeWithTheSameData(int ox, int oy, int oz)
    {
        var vol = new VoxelVolume(new Int3(3, 3, 3));
        var rng = new System.Random(21);
        for (int i = 0; i < 9000; i++) vol.Set(rng.Next(96), rng.Next(96), rng.Next(96), (byte)(1 + rng.Next(4)));
        vol.FillBox(new Int3(32, 32, 32), new Int3(64, 64, 64), TestData.Soft);   // solid chunk in the middle
        vol.FillBox(new Int3(0, 64, 0), new Int3(32, 96, 32), 0);                  // an empty one

        var off = new Int3(ox, oy, oz);
        var sv = new SparseVolume();
        var buf = new byte[V];
        var chunks = new List<Int3>();
        for (int z = 0; z < 3; z++) for (int y = 0; y < 3; y++) for (int x = 0; x < 3; x++)
        {
            var c = new Int3(x, y, z);
            vol.ReadChunk(c, buf);
            sv.InstallChunk(c + off, buf);
            chunks.Add(c);
        }
        var a = MeshAll(vol, chunks);
        var b = MeshAll(sv, chunks.Select(c => c + off));
        Assert.Equal(a.Count, b.Count);
        foreach (var c in chunks) Assert.True(MeshCheck.SameMesh(a[c], b[c + off]), $"chunk {c} differs");
    }

    // ---------------------------------------------------------------- concurrency

    [Fact]
    public void Evict_ThenReinstallOtherData_MeshFollowsTheNewData()
    {
        var sv = new SparseVolume();
        var c = new Int3(-4, 1, 6);
        var rng = new System.Random(3);
        sv.InstallChunk(c, RandomChunk(rng, 3, true));
        using var s = new MeshScheduler(sv, Pal, 0.08f, 1);
        s.Request(c, 0);
        var sw = Stopwatch.StartNew();
        MeshData? d;
        while (!s.TryTakeResult(out _, out d!)) { Assert.True(sw.ElapsedMilliseconds < 15000); Thread.Sleep(1); }
        s.Return(d);

        sv.EvictChunk(c);
        var second = RandomChunk(rng, 4, true);
        sv.InstallChunk(c, second);
        s.Request(c, 0);
        while (!s.TryTakeResult(out _, out d!)) { Assert.True(sw.ElapsedMilliseconds < 15000); Thread.Sleep(1); }

        var replica = new SparseVolume();
        replica.InstallChunk(c, second);
        var expected = MeshAll(replica, new[] { c })[c];
        Assert.True(MeshCheck.SameMesh(expected, d));
    }

    [Fact]
    public async Task ConcurrentMeshing_WhileTheWriterInstallsEvictsAndEdits_NeverReturnsTornMeshes()
    {
        var sv = new SparseVolume();
        const int R = 4; // chunks -2..1 on each axis
        var rng = new System.Random(77);
        Int3 Rand() => new(rng.Next(R) - 2, rng.Next(R) - 2, rng.Next(R) - 2);
        foreach (var _ in Enumerable.Range(0, 40)) sv.InstallChunk(Rand(), RandomChunk(rng, 3, true));

        using var sched = new MeshScheduler(sv, Pal, 0.08f, 3);
        var results = 0;
        using var cts = new CancellationTokenSource();
        var consumer = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                if (sched.TryTakeResult(out _, out var d)) { sched.Return(d); results++; }
                else Thread.Sleep(0);
            }
        });

        var sw = Stopwatch.StartNew();
        int ops = 0;
        while (sw.ElapsedMilliseconds < 1500)
        {
            var c = Rand();
            switch (rng.Next(6))
            {
                case 0: sv.EvictChunk(c); break;
                case 1: sv.InstallUniform(c, (byte)rng.Next(3)); break;
                case 2:
                case 3: sv.InstallChunk(c, RandomChunk(rng, 2 + rng.Next(5), true)); break;
                default:
                    for (int k = 0; k < 20; k++) sv.Set(c.X * 32 + rng.Next(32), c.Y * 32 + rng.Next(32), c.Z * 32 + rng.Next(32), (byte)rng.Next(4));
                    break;
            }
            if (rng.Next(8) == 0) sv.TrimDecoded(1);
            while (sv.TryDequeueDirty(out var dc)) sched.Request(dc, rng.Next(100));
            ops++;
        }
        // Quiesce: drain, then every resident chunk must mesh to exactly what a fresh replica of the final data gives.
        var deadline = Stopwatch.StartNew();
        while (sched.Pending > 0) { Assert.True(deadline.ElapsedMilliseconds < 20000); Thread.Sleep(1); }
        cts.Cancel();
        await consumer;
        while (sched.TryTakeResult(out _, out var d)) sched.Return(d);

        var resident = sv.ResidentChunks().ToList();
        var replica = new SparseVolume();
        var buf = new byte[V];
        foreach (var c in resident) { sv.ReadChunk(c, buf); replica.InstallChunk(c, buf); }
        var expected = MeshAll(replica, resident);
        var actual = MeshAll(sv, resident);
        foreach (var c in resident) Assert.True(MeshCheck.SameMesh(expected[c], actual[c]), $"chunk {c} differs after {ops} ops");
        Assert.True(results > 0);
    }

    [Fact]
    public async Task Prepare_OffThread_ThenInstallPrepared_EqualsInstallChunk()
    {
        var data = new byte[32768];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i % 7 == 0 ? 3 : i % 5 == 0 ? 2 : 0);
        var prep = await Task.Run(() => SparseVolume.Prepare(data));
        var a = new SparseVolume();
        var b = new SparseVolume();
        a.InstallPrepared(new Int3(1, 2, 3), prep);
        b.InstallChunk(new Int3(1, 2, 3), data);
        var ra = new byte[32768];
        var rb = new byte[32768];
        Assert.True(a.ReadChunk(new Int3(1, 2, 3), ra));
        Assert.True(b.ReadChunk(new Int3(1, 2, 3), rb));
        Assert.Equal(rb, ra);
        Assert.False(prep.IsUniform(out _));
        Assert.True(SparseVolume.Prepare(new byte[32768]).IsUniform(out byte id) && id == 0);
    }

    [Fact]
    public void Reserve_KeepsLookupsAndAvoidsGrowthForThatMany()
    {
        var v = new SparseVolume();
        v.Reserve(5000);
        for (int i = 0; i < 5000; i++) v.InstallUniform(new Int3(i % 40, i / 1600, i / 40 % 40), 1);
        Assert.Equal(5000, v.ResidentCount);
        Assert.True(v.IsResident(new Int3(7, 0, 0)));
    }
}
