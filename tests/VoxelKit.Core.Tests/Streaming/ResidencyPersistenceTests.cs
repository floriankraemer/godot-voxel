using System.Diagnostics;
using System.Numerics;

namespace VoxelKit.Core.Tests;

/// <summary>Edits through the residency manager and their persistence in a <see cref="ChunkRegionStore"/>.</summary>
public class ResidencyPersistenceTests : IDisposable
{
    private static readonly System.Text.Json.JsonSerializerOptions StatsJson = new() { IncludeFields = true };
    private static readonly VoxelPalette Pal = TestData.Palette();
    private const float Vs = 0.08f;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vk-persist-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { GC.SuppressFinalize(this); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    // ids 1 (hardness 10) and 2 (hardness 20): everything is carvable
    private static HeightmapGenerator Gen() => new() { Seed = 5, BaseHeight = 64, Amplitude = 30, Frequency = 1f / 128f, Bedrock = 2, Stone = 2, Dirt = 1, Grass = 1 };

    /// <summary>Records which threads ran the jobs it was given. Runs them on one private thread, in order.</summary>
    private sealed class RecordingIo : IGenerationExecutor
    {
        private readonly GenerationWorkers _w = new(1);
        public readonly HashSet<int> Threads = [];
        public int Jobs;
        public void Post(Action job) => _w.Post(() => { lock (Threads) { Threads.Add(Environment.CurrentManagedThreadId); Jobs++; } job(); });
        public void Dispose() => _w.Dispose();
    }

    private static ResidencyOptions Opts(ChunkRegionStore? store, IGenerationExecutor? io = null, bool coarse = true) => new()
    {
        Clipmap = new ClipmapOptions { Levels = 3, RadiusH = 4, RadiusV = 4 },
        VoxelSize = Vs,
        MeshWorkers = 2,
        Store = store,
        IoExecutor = io,
        PersistCoarseLevels = coarse,
        MeshNeighbourWaitSeconds = 0.05f,
    };

    private static Vector3 At(double x, double y, double z) => new((float)(x * Vs), (float)(y * Vs), (float)(z * Vs));

    private static void Pump(ResidencyManager m, Vector3 focus, Func<bool>? extra = null, double seconds = 30)
    {
        var sw = Stopwatch.StartNew();
        m.Update(focus, default, 0.016f);      // the layout follows the focus in Update: settled before it means nothing
        while (!(m.Settled && m.Layout.Initialised && (extra == null || extra())))
        {
            Assert.True(sw.Elapsed.TotalSeconds < seconds, "did not settle: " + System.Text.Json.JsonSerializer.Serialize(m.GetStats(), StatsJson));
            m.Update(focus, default, 0.016f);
            Thread.Sleep(1);
        }
        for (int i = 0; i < 3; i++) m.Update(focus, default, 0.016f);
    }

    private static int SurfaceY(ResidencyManager m, int x, int z)
    {
        for (int y = 400; y > -64; y--) if (m.Volume(0).Get(x, y, z) != 0) return y;
        throw new InvalidOperationException("no ground at " + x + "," + z);
    }

    private static Dictionary<Int3, byte[]> Snapshot(ResidencyManager m, Int3 minChunk, Int3 maxChunk)
    {
        var d = new Dictionary<Int3, byte[]>();
        for (int z = minChunk.Z; z <= maxChunk.Z; z++) for (int y = minChunk.Y; y <= maxChunk.Y; y++) for (int x = minChunk.X; x <= maxChunk.X; x++)
        {
            var c = new Int3(x, y, z);
            var b = new byte[32768];
            if (m.Volume(0).ReadChunk(c, b)) d[c] = b;
        }
        return d;
    }

    [Theory]
    [InlineData(300, 700)]
    [InlineData(-5000, -3000)]       // negative chunk coordinates
    [InlineData(-90, 400)]
    public void EditedChunks_SurviveEviction_AndComeBackIdentical(int fx, int fz)
    {
        using var store = new ChunkRegionStore(_dir);
        using var m = new ResidencyManager(Gen(), Pal, Opts(store));
        Vector3 home = At(fx, 80, fz);
        Pump(m, home);
        int sy = SurfaceY(m, fx, fz);
        var center = new Vector3(fx, sy - 2, fz);
        EditResult r = m.CarveSphere(center, 9, 255);
        Assert.True(r.Any);
        // a second edit that crosses a chunk border, and a stamp of rock-like id 2 in the sky above (a chunk the generator calls uniform air)
        m.CarveCapsule(center + new Vector3(30, 0, 0), center + new Vector3(60, 5, 20), 4, 255);
        int skyY = sy + 70;
        Stamps.Box(m.Volume(0), new Int3(fx + 2, skyY, fz + 2), new Int3(fx + 9, skyY + 4, fz + 7), 2);
        m.MarkEdited(new Int3(fx + 2, skyY, fz + 2), new Int3(fx + 8, skyY + 3, fz + 6));
        Pump(m, home);

        Int3 lo = new((fx - 40) >> 5, (sy - 40) >> 5, (fz - 40) >> 5), hi = new((fx + 90) >> 5, (skyY + 8) >> 5, (fz + 60) >> 5);
        var before = Snapshot(m, lo, hi);
        Assert.NotEmpty(before);

        // fly far away: everything is evicted and the edited chunks are saved
        Pump(m, At(fx + 40000, 80, fz - 40000), () => !m.Volume(0).IsResident(new Int3(fx >> 5, sy >> 5, fz >> 5)) && m.PendingIo == 0);
        Assert.True(store.Contains(new Int3(fx >> 5, sy >> 5, fz >> 5)));
        Assert.True(store.Contains(new Int3((fx + 4) >> 5, skyY >> 5, (fz + 4) >> 5)));
        // chunks nobody edited are not stored
        Assert.False(store.Contains(new Int3((fx >> 5) + 3, (sy >> 5) - 3, (fz >> 5) + 3)));

        Pump(m, home);
        var after = Snapshot(m, lo, hi);
        Assert.Equal(before.Count, after.Count);
        foreach (var (c, data) in before)
            Assert.True(data.AsSpan().SequenceEqual(after[c]), $"chunk {c} differs after the round trip");
        // and the sky stamp is there
        Assert.Equal(2, m.Volume(0).Get(fx + 3, skyY + 1, fz + 3));
        Assert.Equal(0, m.Volume(0).Get((int)center.X, (int)center.Y, (int)center.Z));
    }

    [Fact]
    public void Saves_AndStoreLookups_RunOffTheMainThread_AndTheSavedPayloadIsACopy()
    {
        using var store = new ChunkRegionStore(_dir);
        using var io = new RecordingIo();
        using var m = new ResidencyManager(Gen(), Pal, Opts(store, io));
        Vector3 home = At(100, 80, 100);
        Pump(m, home);
        int sy = SurfaceY(m, 100, 100);
        m.CarveSphere(new Vector3(100, sy - 2, 100), 8, 255);
        var c = new Int3(100 >> 5, (sy - 2) >> 5, 100 >> 5);
        var buf = new byte[32768];
        Assert.True(m.Volume(0).ReadChunk(c, buf));
        Pump(m, At(30000, 80, 30000), () => !m.Volume(0).IsResident(c) && m.PendingIo == 0);
        Assert.True(io.Jobs > 0);
        Assert.DoesNotContain(Environment.CurrentManagedThreadId, io.Threads);
        var saved = new byte[32768];
        Assert.True(store.TryLoad(c, saved));
        Assert.True(buf.AsSpan().SequenceEqual(saved));
    }

    [Fact]
    public void WithoutAStore_EditsStillWork_AndEvictedEditsAreRegenerated()
    {
        using var m = new ResidencyManager(Gen(), Pal, Opts(null));
        Vector3 home = At(100, 80, 100);
        Pump(m, home);
        int sy = SurfaceY(m, 100, 100);
        var c = new Int3(100 >> 5, (sy - 2) >> 5, 100 >> 5);
        byte pristine = m.Volume(0).Get(100, sy - 2, 100);
        Assert.NotEqual(0, pristine);
        m.CarveSphere(new Vector3(100, sy - 2, 100), 8, 255);
        Assert.Equal(0, m.Volume(0).Get(100, sy - 2, 100));
        Pump(m, At(30000, 80, 30000), () => !m.Volume(0).IsResident(c));
        Pump(m, home);
        Assert.Equal(pristine, m.Volume(0).Get(100, sy - 2, 100));       // not persisted
        Assert.Equal(0, m.PendingIo);
    }

    [Fact]
    public void EditedChunks_AreRemeshed_ThroughTheBudgetedPath()
    {
        using var m = new ResidencyManager(Gen(), Pal, Opts(null));
        Vector3 home = At(100, 80, 100);
        Pump(m, home);
        int sy = SurfaceY(m, 100, 100);
        int accepted = m.GetStats().MeshesAccepted;
        m.CarveSphere(new Vector3(100, sy - 1, 100), 8, 255);
        bool shown = false;
        var sw = Stopwatch.StartNew();
        while (!(shown && m.Settled) && sw.Elapsed.TotalSeconds < 20)
        {
            m.Update(home, default, 0.016f);
            if (m.Events.Any(e => e.Show && e.Lod == 0 && e.Chunk == new Int3(100 >> 5, (sy - 1) >> 5, 100 >> 5))) shown = true;
            Thread.Sleep(1);
        }
        Assert.True(shown);
        Assert.True(m.GetStats().MeshesAccepted > accepted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CoarseLevels_ShowEditsAfterEverythingWasEvicted_OnlyWithTheCoarseCache(bool persistCoarse)
    {
        using var store = new ChunkRegionStore(_dir);
        using var m = new ResidencyManager(Gen(), Pal, Opts(store, null, persistCoarse));
        int fx = 700, fz = 900;
        Vector3 home = At(fx, 80, fz);
        Pump(m, home);
        int sy = SurfaceY(m, fx, fz);
        int ey = sy - 12;
        m.CarveSphere(new Vector3(fx, ey, fz), 9, 255);
        Pump(m, home, () => m.Volume(1).IsResident(new Int3(fx >> 6, ey >> 6, fz >> 6)));
        // the L1 cell over the carve centre was re-derived from the edit
        Assert.Equal(0, m.Volume(1).Get(fx >> 1, ey >> 1, fz >> 1));
        var l1 = new Int3(fx >> 6, ey >> 6, fz >> 6);

        Pump(m, At(fx + 50000, 80, fz - 50000), () => !m.Volume(1).IsResident(l1) && !m.Volume(0).IsResident(new Int3(fx >> 5, ey >> 5, fz >> 5)) && m.PendingIo == 0);
        // come back so the edit lies outside the LOD-0 box (6 chunks away) but inside LOD 1
        Pump(m, At(fx - 6 * 32 - 20, 80, fz), () => m.Volume(1).IsResident(l1));
        Assert.False(m.Volume(0).IsResident(new Int3(fx >> 5, ey >> 5, fz >> 5)));
        var expect = new byte[32768];
        Gen().Generate(l1, 1, expect);
        byte generated = expect[((fx >> 1) & 31) | (((ey >> 1) & 31) << 5) | (((fz >> 1) & 31) << 10)];
        Assert.NotEqual(0, generated);
        byte now = m.Volume(1).Get(fx >> 1, ey >> 1, fz >> 1);
        if (persistCoarse) Assert.Equal(0, now);       // came from the coarse cache
        else Assert.Equal(generated, now);             // documented limitation: the generator's data
    }

    [Fact]
    public void Dispose_FlushesEditedChunksThatWereNeverEvicted()
    {
        var c = new Int3(100 >> 5, 0, 100 >> 5);
        using (var store = new ChunkRegionStore(_dir))
        using (var m = new ResidencyManager(Gen(), Pal, Opts(store)))
        {
            Pump(m, At(100, 80, 100));
            int sy = SurfaceY(m, 100, 100);
            m.CarveSphere(new Vector3(100, sy - 2, 100), 6, 255);
            c = new Int3(100 >> 5, (sy - 2) >> 5, 100 >> 5);
        }
        using var again = new ChunkRegionStore(_dir);
        Assert.True(again.Contains(c));
    }

    [Fact]
    public void DetachFloating_OnTheManager_MarksIslandChunksEdited_AndNeverCutsTerrainAtTheLoadedBoundary()
    {
        using var store = new ChunkRegionStore(_dir);
        using var m = new ResidencyManager(Gen(), Pal, Opts(store));
        Vector3 home = At(100, 80, 100);
        Pump(m, home);
        int sy = SurfaceY(m, 100, 100);
        // a carve in plain terrain detaches nothing: the ground is connected to the resident boundary
        EditResult r = m.CarveSphere(new Vector3(100, sy - 4, 100), 6, 255);
        Assert.Empty(m.DetachFloating(r.Min, r.Max));
        // a block floating above the surface detaches
        int by = sy + 20;
        Stamps.Box(m.Volume(0), new Int3(100, by, 100), new Int3(104, by + 4, 104), 1);
        var islands = m.DetachFloating(new Int3(100, by, 100), new Int3(103, by + 3, 103));
        Assert.Single(islands);
        Assert.Equal(0, m.Volume(0).Get(101, by + 1, 101));
    }
}
