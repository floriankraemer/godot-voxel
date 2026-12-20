namespace VoxelKit.Tests;

public class ChunkRegionStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vkr-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = new();

    public void Dispose() { GC.SuppressFinalize(this); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private ChunkRegionStore Open(int region = 16, long minGarbage = 64 * 1024, bool deflate = true, int maxOpen = 16) =>
        new(_dir, new ChunkRegionStoreOptions { RegionSize = region, MaxOpenRegions = maxOpen, Deflate = deflate, CompactMinGarbageBytes = minGarbage, Log = m => { lock (_log) _log.Add(m); } });

    private static byte[] Uniform(byte id) { var a = new byte[VoxelVolume.ChunkVolume]; Array.Fill(a, id); return a; }

    private static byte[] Mixed(int seed, int ids)
    {
        var a = new byte[VoxelVolume.ChunkVolume];
        var rng = new Random(seed);
        // Slab-like content with a few ids so every encoder path is plausible.
        for (int i = 0; i < a.Length; i++) a[i] = (byte)(i / 4096 % ids * (seed % 7 + 1));
        for (int i = 0; i < 200; i++) a[rng.Next(a.Length)] = (byte)rng.Next(ids);
        return a;
    }

    private static byte[] Noise(int seed) { var a = new byte[VoxelVolume.ChunkVolume]; new Random(seed).NextBytes(a); return a; }

    private static byte[] Load(ChunkRegionStore s, Int3 c)
    {
        var d = new byte[VoxelVolume.ChunkVolume];
        return s.TryLoad(c, d) ? d : null!;
    }

    [Fact]
    public void RoundTripAllKinds()
    {
        var cases = new List<byte[]> { Uniform(0), Uniform(7), Uniform(255), Mixed(1, 2), Mixed(2, 3), Mixed(3, 5), Mixed(4, 16), Mixed(5, 40), Noise(6) };
        foreach (bool deflate in new[] { true, false })
        {
            string dir = _dir + (deflate ? "a" : "b");
            using var s = new ChunkRegionStore(dir, new ChunkRegionStoreOptions { Deflate = deflate });
            for (int i = 0; i < cases.Count; i++) s.Save(new Int3(i, 0, 0), cases[i]);
            for (int i = 0; i < cases.Count; i++) Assert.Equal(cases[i], Load(s, new Int3(i, 0, 0)));
            s.Dispose();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AllIdsRoundTrip()
    {
        using var s = Open();
        var a = new byte[VoxelVolume.ChunkVolume];
        for (int i = 0; i < a.Length; i++) a[i] = (byte)(i % 256);
        s.Save(new Int3(1, 2, 3), a);
        Assert.Equal(a, Load(s, new Int3(1, 2, 3)));
    }

    [Fact]
    public void MissingAndOverwriteAndDelete()
    {
        using var s = Open();
        var c = new Int3(3, 4, 5);
        Assert.Null(Load(s, c));
        s.Save(c, Mixed(1, 3));
        s.Save(c, Mixed(2, 4));
        Assert.Equal(Mixed(2, 4), Load(s, c));
        s.Save(new Int3(4, 4, 5), Uniform(3));
        s.Delete(c);
        Assert.Null(Load(s, c));
        Assert.False(s.Contains(c));
        Assert.Equal(Uniform(3), Load(s, new Int3(4, 4, 5)));
        s.Delete(c); // no-op
        s.Delete(new Int3(999, 0, 0)); // no-op, no file
        s.Delete(new Int3(4, 4, 5)); // last chunk of the region: file removed
        Assert.Empty(Directory.GetFiles(_dir, "*.vkr"));
    }

    [Fact]
    public void NegativeCoordinatesAndFileNames()
    {
        using var s = Open();
        var cs = new[] { new Int3(-1, -1, -1), new Int3(-16, 0, 15), new Int3(-17, 16, -32), new Int3(15, -15, 16) };
        for (int i = 0; i < cs.Length; i++) s.Save(cs[i], Uniform((byte)(i + 1)));
        for (int i = 0; i < cs.Length; i++) Assert.Equal(Uniform((byte)(i + 1)), Load(s, cs[i]));
        var names = Directory.GetFiles(_dir, "*.vkr").Select(Path.GetFileName).ToHashSet();
        Assert.Contains("r.-1.-1.-1.vkr", names);
        Assert.Contains("r.-1.0.0.vkr", names);
        Assert.Contains("r.-2.1.-2.vkr", names);
        Assert.Contains("r.0.-1.1.vkr", names);
    }

    [Fact]
    public void ManyRegionsWithSmallHandleCache()
    {
        using var s = Open(region: 2, maxOpen: 3);
        var all = new List<Int3>();
        for (int x = -4; x < 4; x++) for (int z = -4; z < 4; z++) all.Add(new Int3(x, x & 1, z));
        foreach (var c in all) s.Save(c, Uniform((byte)(c.X * 8 + c.Z + 40)));
        foreach (var c in all) Assert.Equal(Uniform((byte)(c.X * 8 + c.Z + 40)), Load(s, c));
        Assert.True(Directory.GetFiles(_dir, "*.vkr").Length > 10);
    }

    [Fact]
    public void ReopenAfterDispose()
    {
        var a = Mixed(9, 6);
        using (var s = Open())
        {
            s.Save(new Int3(0, 0, 0), a);
            s.Save(new Int3(1, 0, 0), Uniform(4));
            s.Save(new Int3(0, 0, 0), Mixed(10, 2));
            s.Save(new Int3(0, 0, 0), a);
            s.Delete(new Int3(1, 0, 0));
            s.Save(new Int3(2, 0, 0), Noise(3));
        }
        using var t = Open();
        Assert.Equal(a, Load(t, new Int3(0, 0, 0)));
        Assert.Null(Load(t, new Int3(1, 0, 0)));
        Assert.Equal(Noise(3), Load(t, new Int3(2, 0, 0)));
        Assert.Throws<ObjectDisposedException>(() => { var s2 = Open(); s2.Dispose(); s2.Save(Int3.Zero, Uniform(1)); });
    }

    private string OnlyFile() => Directory.GetFiles(_dir, "*.vkr").Single();

    [Fact]
    public void TruncatedTailKeepsEarlierChunks()
    {
        foreach (long cut in new[] { 1L, 10L, 100L, 5000L })
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
            using (var s = Open())
                for (int i = 0; i < 5; i++) s.Save(new Int3(i, 0, 0), Noise(i));
            string f = OnlyFile();
            long len = new FileInfo(f).Length;
            using (var fs = new FileStream(f, FileMode.Open)) fs.SetLength(len - cut);
            using var t = Open();
            for (int i = 0; i < 4; i++) Assert.Equal(Noise(i), Load(t, new Int3(i, 0, 0)));
            Assert.Null(Load(t, new Int3(4, 0, 0)));
            // The store keeps working: the torn tail was cut off.
            t.Save(new Int3(4, 0, 0), Noise(44));
            Assert.Equal(Noise(44), Load(t, new Int3(4, 0, 0)));
        }
        Assert.NotEmpty(_log);
    }

    [Fact]
    public void ZeroFilledTailAndPayloadCorruptionAreMissingChunks()
    {
        using (var s = Open())
        {
            s.Save(new Int3(0, 0, 0), Noise(1));
            s.Save(new Int3(1, 0, 0), Noise(2));
            s.Save(new Int3(2, 0, 0), Noise(3));
        }
        string f = OnlyFile();
        byte[] bytes = File.ReadAllBytes(f);
        bytes[bytes.Length - 100] ^= 0xFF;          // inside last record's payload, length intact
        bytes[16 + 16 + 500] ^= 0xFF;               // inside first record's payload
        File.WriteAllBytes(f, bytes);
        using var t = Open();
        Assert.Null(Load(t, new Int3(0, 0, 0)));    // bad CRC at load
        Assert.Equal(Noise(2), Load(t, new Int3(1, 0, 0)));
        Assert.Null(Load(t, new Int3(2, 0, 0)));    // last record dropped at open
        Assert.True(_log.Count >= 2);
    }

    [Fact]
    public void CorruptHeaderInMiddleResyncs()
    {
        using (var s = Open())
            for (int i = 0; i < 4; i++) s.Save(new Int3(i, 0, 0), Noise(i));
        string f = OnlyFile();
        byte[] bytes = File.ReadAllBytes(f);
        int second = 16 + (16 + 32768);
        bytes[second] ^= 0xFF;                       // break record 1's magic
        File.WriteAllBytes(f, bytes);
        using var t = Open();
        Assert.Equal(Noise(0), Load(t, new Int3(0, 0, 0)));
        Assert.Null(Load(t, new Int3(1, 0, 0)));
        Assert.Equal(Noise(2), Load(t, new Int3(2, 0, 0)));
        Assert.Equal(Noise(3), Load(t, new Int3(3, 0, 0)));
    }

    [Fact]
    public void BadFileHeaderIsMovedAside()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "r.0.0.0.vkr"), new byte[100]);
        using var s = Open();
        Assert.Null(Load(s, Int3.Zero));
        s.Save(Int3.Zero, Uniform(2));
        Assert.Equal(Uniform(2), Load(s, Int3.Zero));
        Assert.True(File.Exists(Path.Combine(_dir, "r.0.0.0.vkr.corrupt")));
    }

    [Fact]
    public void CompactionPreservesDataAndShrinksFile()
    {
        using var s = Open(minGarbage: 0);
        var c = new Int3(0, 0, 0);
        var keep = Noise(77);
        s.Save(new Int3(1, 0, 0), keep);
        for (int i = 0; i < 20; i++) s.Save(c, Noise(i));
        Assert.True(s.CompactionCount > 0);
        Assert.Equal(Noise(19), Load(s, c));
        Assert.Equal(keep, Load(s, new Int3(1, 0, 0)));
        long size = new FileInfo(OnlyFile()).Length;
        Assert.True(size < 4 * 33000, $"file {size} bytes");
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        s.Dispose();
        using var t = Open();
        Assert.Equal(Noise(19), Load(t, c));
        Assert.Equal(keep, Load(t, new Int3(1, 0, 0)));
    }

    [Fact]
    public void LeftoverTmpFromInterruptedCompactionIsIgnored()
    {
        using (var s = Open()) s.Save(Int3.Zero, Noise(1));
        File.WriteAllBytes(Path.Combine(_dir, "r.0.0.0.vkr.tmp"), new byte[50]);
        using var t = Open();
        Assert.Equal(Noise(1), Load(t, Int3.Zero));
        Assert.False(File.Exists(Path.Combine(_dir, "r.0.0.0.vkr.tmp")));
    }

    [Fact]
    public async Task ConcurrentSaveAndLoad()
    {
        using var s = Open(minGarbage: 0);
        const int N = 64;
        for (int i = 0; i < N; i++) s.Save(new Int3(i % 8, i / 8, 0), Uniform(1));
        var stop = false;
        var errors = new List<string>();
        var reader = Task.Run(() =>
        {
            var d = new byte[VoxelVolume.ChunkVolume];
            while (!Volatile.Read(ref stop))
                for (int i = 0; i < N; i++)
                {
                    if (!s.TryLoad(new Int3(i % 8, i / 8, 0), d)) { lock (errors) errors.Add("missing " + i); continue; }
                    byte first = d[0];
                    for (int k = 1; k < d.Length; k++) if (d[k] != first) { lock (errors) errors.Add("torn " + i); break; }
                }
        });
        var writer = Task.Run(() =>
        {
            for (int round = 2; round < 40; round++)
                for (int i = 0; i < N; i++) s.Save(new Int3(i % 8, i / 8, 0), Uniform((byte)round));
        });
        await writer;
        Volatile.Write(ref stop, true);
        await reader;
        Assert.Empty(errors);
        for (int i = 0; i < N; i++) Assert.Equal(Uniform(39), Load(s, new Int3(i % 8, i / 8, 0)));
    }
}
