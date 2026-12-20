using System.Diagnostics;
using System.Numerics;

namespace VoxelKit.Core.Tests;

public class ResidencyManagerTests
{
    private static readonly System.Text.Json.JsonSerializerOptions StatsJson = new() { IncludeFields = true };
    private static readonly VoxelPalette Pal = TestData.Palette();
    private const float Vs = 0.08f;
    private const float ChunkM = 32 * Vs;   // 2.56 m

    /// <summary>Executor that runs jobs only when the test says so, in any order.</summary>
    private sealed class ManualExecutor : IGenerationExecutor
    {
        public readonly List<Action> Queue = [];
        public void Post(Action job) => Queue.Add(job);
        public int RunAll(bool reverse = false)
        {
            int n = Queue.Count;
            var jobs = Queue.ToArray();
            Queue.Clear();
            if (reverse) Array.Reverse(jobs);
            foreach (var j in jobs) j();
            return n;
        }
        public int RunSome(int count, System.Random rng)
        {
            int ran = 0;
            while (ran < count && Queue.Count > 0)
            {
                int i = rng.Next(Queue.Count);
                var j = Queue[i];
                Queue.RemoveAt(i);
                j();
                ran++;
            }
            return ran;
        }
        public void Dispose() { }
    }

    private static HeightmapGenerator Gen() => new() { Seed = 5, BaseHeight = 64, Amplitude = 40, Frequency = 1f / 128f };

    private static ResidencyOptions Opts(ManualExecutor? ex = null, int levels = 4, Func<int, Int3, bool>? hook = null, float budgetMs = 1.5f, float neighbourWait = 0.5f, Func<long>? clock = null) => new()
    {
        Clipmap = new ClipmapOptions { Levels = levels, RadiusH = 4, RadiusV = 4 },
        VoxelSize = Vs,
        MeshWorkers = 2,
        Executor = ex,
        AcceptMeshHook = hook,
        MaxGeneratorJobs = 64,
        UpdateBudgetMs = budgetMs,
        MeshNeighbourWaitSeconds = neighbourWait,
        Clock = clock,
    };

    private static Vector3 At(double voxelsX, double voxelsY, double voxelsZ) => new((float)(voxelsX * Vs), (float)(voxelsY * Vs), (float)(voxelsZ * Vs));

    private static bool Covered(ResidencyManager m, int levels, long x, long y, long z)
    {
        for (int n = 0; n < levels; n++)
            if (m.IsDisplayed(n, ClipmapLayout.ChunkOfVoxel(x, y, z, n))) return true;
        return false;
    }

    private static int DisplayedCovering(ResidencyManager m, int levels, long x, long y, long z)
    {
        int c = 0;
        for (int n = 0; n < levels; n++) if (m.IsDisplayed(n, ClipmapLayout.ChunkOfVoxel(x, y, z, n))) c++;
        return c;
    }

    private static void Pump(ResidencyManager m, ManualExecutor? ex, Vector3 focus, Vector3 vel, Func<bool> done, double seconds = 20)
    {
        var sw = Stopwatch.StartNew();
        var rng = new System.Random(1);
        while (!done())
        {
            Assert.True(sw.Elapsed.TotalSeconds < seconds, "did not settle " + System.Text.Json.JsonSerializer.Serialize(m.GetStats(), StatsJson));
            ex?.RunSome(8, rng);
            m.Update(focus, vel, 0.016f);
            Thread.Sleep(1);
        }
    }

    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void ColdStart_DisplaysEveryLevelsShell_AndSettles()
    {
        using var m = new ResidencyManager(Gen(), Pal, Opts());
        Vector3 f = At(500, 70, 900);
        Pump(m, null, f, default, () => m.Settled && m.Layout.Initialised);
        // every wanted chunk is displayed (as a visible or an empty chunk), nothing else
        int expect = 0;
        for (int n = 0; n < 4; n++) m.Layout.ForEachDesired(n, _ => expect++);
        int shown = 0;
        m.ForEachDisplayed((_, _) => shown++);
        Assert.Equal(expect, shown);
        // the sky is installed as uniform air, the terrain meshed
        Assert.True(m.Volume(0).ResidentCount > 0);
        Assert.True(m.GetStats().Records >= expect);
    }

    [Fact]
    public void Displayed_ChunksNeverOverlap_AndNoPointEverLosesCoverage_WhileFlyingAndTeleporting() => FlyAndTeleport(1.5f);

    [Fact]
    public void TinyUpdateBudget_StillNoHolesOrOverlap_AndWorkResumesNextFrame() => FlyAndTeleport(0.0005f);

    [Fact]
    public void AdaptiveFinestLevel_SwitchesLevelsOffAndOn_WithoutHolesOrOverlap() => FlyAndTeleport(1.5f, adaptive: true);

    [Fact]
    public void ClosedChunks_WithSeams_NoHolesOrOverlap_WhileFlyingAndTeleporting() => FlyAndTeleport(1.5f, closed: true);

    [Fact]
    public void DisplayBudget_TinyAndTight_NoHolesOrOverlap_AndEveryUpdateStaysWithinBudgetPlusOneUnit() => FlyAndTeleport(1.5f, displayBudget: 4000);

    /// <summary>The display budget with the time slices of the Update ending at scripted points (a wall clock made these failures flaky): seeds 11 and 29 once showed a parent over children whose swap the budget had deferred.</summary>
    [Theory]
    [InlineData(11)] [InlineData(29)] [InlineData(3)] [InlineData(57)]
    public void DisplayBudget_WithScriptedClock_NoHolesOrOverlap(int seed) => FlyAndTeleport(1.5f, displayBudget: 4000, clockSeed: seed);

    [Fact]
    public void DisplayBudget_WithClosedChunksAndAdaptiveLevel() => FlyAndTeleport(1.5f, adaptive: true, closed: true, displayBudget: 6000);

    [Fact]
    public void ClosedChunks_AndAdaptiveFinestLevel_Together() => FlyAndTeleport(1.5f, adaptive: true, closed: true);

    /// <summary>A clock that advances by a random amount per reading (in bursts of fast and slow phases), so the time slices of an Update end at reproducible, arbitrary points.</summary>
    private static Func<long> ScriptedClock(int seed)
    {
        var r = new System.Random(seed);
        long now = 0; int left = 0; long max = 1;
        long perMicro = System.Diagnostics.Stopwatch.Frequency / 1_000_000;
        return () =>
        {
            if (--left <= 0) { left = r.Next(1, 80); max = new long[] { 0, 2, 20, 200, 2000 }[r.Next(5)] * perMicro + 1; }
            now += r.NextInt64(0, max);
            return now;
        };
    }

    private static void FlyAndTeleport(float budgetMs, bool adaptive = false, bool closed = false, int displayBudget = int.MaxValue, int? clockSeed = null)
    {
        var ex = new ManualExecutor();
        var rng = new System.Random(11);
        // meshes arrive late and in a different order than they were asked for
        var held = new Dictionary<(int, Int3), int>();
        bool Hook(int lod, Int3 c)
        {
            if (!held.TryGetValue((lod, c), out int left)) left = rng.Next(0, 4);
            if (left > 0) { held[(lod, c)] = left - 1; return false; }
            held.Remove((lod, c));
            return true;
        }
        var o = Opts(ex, hook: Hook, budgetMs: budgetMs, clock: clockSeed is int cs ? ScriptedClock(cs) : null);
        if (adaptive || closed) o = new ResidencyOptions { Clipmap = o.Clipmap, VoxelSize = o.VoxelSize, MeshWorkers = o.MeshWorkers, Executor = ex, AcceptMeshHook = Hook, MaxGeneratorJobs = 64, UpdateBudgetMs = budgetMs, Clock = o.Clock, MeshNeighbourWaitSeconds = o.MeshNeighbourWaitSeconds, FinestLevelSeconds = adaptive ? 1.5f : 0f, FinestLevelRelaxSeconds = 0.2f, LodSeams = closed, ClosedChunks = closed };
        using var m = new ResidencyManager(Gen(), Pal, o);
        int minSeen = 0, maxSeen = 0, switches = 0, lastMin = 0;

        // fixed sample points around the whole route
        var pts = new List<(long x, long y, long z)>();
        for (int i = 0; i < 6000; i++)
            pts.Add((rng.NextInt64(-30000, 90000), rng.NextInt64(-400, 2000), rng.NextInt64(-30000, 90000)));
        var prev = new bool[pts.Count];

        Vector3 focus = At(0, 70, 0);
        Vector3 vel = new(120, 0, 40);
        int frames = 0, holesChecked = 0;
        var shownByEvents = new HashSet<(int, Int3)>();
        for (int step = 0; step < 900; step++)
        {
            if (step == 300) focus = At(50000, 90, 20000);     // teleport
            else if (step == 600) focus = At(1000, 70, 1000);  // teleport back
            else focus += vel * 0.05f;
            if (adaptive)
            {
                // fast, slow down to a stop, fast again, stop: the finest level goes up and comes back twice
                vel = step < 150 ? new Vector3(120, 0, 40) : step < 330 ? Vector3.Zero : step < 480 ? new Vector3(40, 0, 10) : step < 700 ? new Vector3(120, 0, 40) : Vector3.Zero;
            }
            ex.RunSome(rng.Next(0, 6), rng);                    // slow, out-of-order generation
            m.DisplayBudget = displayBudget;
            m.Update(focus, vel, 0.05f);
            frames++;
            if (displayBudget != int.MaxValue)
            {
                // the Shows of one Update beyond the budget are at most one unit (a swap of up to 8 children, a chunk or a replacement); chunks that fill space
                // nothing displays are exempt by contract (a hole is worse than a late detail) and are counted apart
                long verts = 0; int shows = 0, maxOne = 0;
                foreach (var e in m.Events) if (e.Show && e.Mesh != null) { verts += e.Mesh.VertexCount; shows++; maxOne = Math.Max(maxOne, e.Mesh.VertexCount); }
                long budgeted = verts - m.ExemptCost;
                Assert.True(budgeted <= displayBudget + 8L * Math.Max(maxOne, 1) + 4096 || shows <= 9, $"step {step}: {budgeted} budgeted vertices ({verts} with {m.ExemptCost} exempt) in {shows} shows against a budget of {displayBudget}, maxOne={maxOne}");
            }
            if (m.Layout.MinLevel != lastMin) { switches++; lastMin = m.Layout.MinLevel; }
            minSeen = Math.Min(minSeen, m.Layout.MinLevel); maxSeen = Math.Max(maxSeen, m.Layout.MinLevel);
            foreach (var e in m.Events)
            {
                if (e.Show) { Assert.NotNull(e.Mesh); Assert.True(m.IsDisplayed(e.Lod, e.Chunk)); shownByEvents.Add((e.Lod, e.Chunk)); }
                else shownByEvents.Remove((e.Lod, e.Chunk));
            }
            for (int i = 0; i < pts.Count; i++)
            {
                var (x, y, z) = pts[i];
                int covering = DisplayedCovering(m, 4, x, y, z);
                Assert.True(covering <= 1, $"overlap at step {step} pt {x},{y},{z} levels {string.Join(",", Enumerable.Range(0,4).Where(n => m.IsDisplayed(n, ClipmapLayout.ChunkOfVoxel(x, y, z, n))))} events: {string.Join(" ", m.Events.Select(e => (e.Show?"+":"-")+e.Lod+":"+e.Chunk))} budget-left waiting={m.WaitingUnits} min={m.Layout.MinLevel}");
                bool now = covering == 1;
                if (prev[i] && !now && m.Layout.LevelAt(x, y, z) >= 0 && step != 300 && step != 600)
                    Assert.Fail($"hole at step {step}, point {x},{y},{z}");
                if (prev[i] && !now && m.Layout.LevelAt(x, y, z) >= 0) holesChecked++;
                prev[i] = now;
            }
        }
        Assert.Equal(900, frames);
        if (adaptive) { Assert.True(maxSeen >= 2, $"finest level never rose (max {maxSeen})"); Assert.True(switches >= 3, $"finest level switched {switches} times"); }
        // events and state agree: a chunk the events left visible is a displayed chunk
        foreach (var (lod, c) in shownByEvents) Assert.True(m.IsDisplayed(lod, c));
    }

    [Fact]
    public void FlyingFocus_NoHole_WithRealThreads_AndMemoryPlateaus()
    {
        using var m = new ResidencyManager(Gen(), Pal, Opts());
        var rng = new System.Random(4);
        var pts = new List<(long x, long y, long z)>();
        for (int i = 0; i < 3000; i++) pts.Add((rng.NextInt64(-5000, 60000), rng.NextInt64(0, 400), rng.NextInt64(-5000, 20000)));
        var prev = new bool[pts.Count];
        var focus = At(0, 70, 0);
        var vel = new Vector3(40, 0, 10);       // m/s
        int maxEarly = 0, maxLate = 0;
        int steps = 900;
        for (int step = 0; step < steps; step++)
        {
            focus += vel * 0.016f * 8;           // 8x faster than real time: 5 m per frame
            m.Update(focus, vel, 0.016f);
            for (int i = 0; i < pts.Count; i += 3)
            {
                var (x, y, z) = pts[i];
                bool now = Covered(m, 4, x, y, z);
                if (prev[i] && !now && m.Layout.LevelAt(x, y, z) >= 0) Assert.Fail($"hole at step {step}");
                prev[i] = now;
            }
            int resident = 0;
            for (int n = 0; n < 4; n++) resident += m.Volume(n).ResidentCount;
            if (step > 100 && step < 500) maxEarly = Math.Max(maxEarly, resident);
            if (step >= 600) maxLate = Math.Max(maxLate, resident);
            if (step % 4 == 0) Thread.Sleep(1);
        }
        // bound: every level's whole box
        int bound = 0;
        for (int n = 0; n < 4; n++) { m.Layout.Footprint(n, out var a, out var b); bound += (b.X - a.X) * (b.Y - a.Y) * (b.Z - a.Z); }
        Assert.True(maxLate <= bound * 2, $"resident {maxLate} vs box total {bound}");
        Assert.True(maxLate <= Math.Max(maxEarly, 1) * 1.5, $"resident grew: early {maxEarly}, late {maxLate}");
        // after settling, nothing outside the boxes stays resident
        Pump(m, null, focus, default, () => m.Settled);
        for (int n = 0; n < 4; n++)
            foreach (Int3 c in m.Volume(n).ResidentChunks()) Assert.True(m.Layout.InFootprint(n, c), $"leak at level {n} {c}");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void IncrementalLayoutDiff_ReachesTheExactDisplaySet_AfterRandomMovesAndTeleports(bool adaptive, bool closed)
    {
        var ex = new ManualExecutor();
        var o = new ResidencyOptions { Clipmap = new ClipmapOptions { Levels = 4, RadiusH = 4, RadiusV = 4 }, VoxelSize = Vs, MeshWorkers = 2, Executor = ex, MaxGeneratorJobs = 64, UpdateBudgetMs = 0.3f, MeshNeighbourWaitSeconds = 0.1f, LodSeams = closed, ClosedChunks = closed, FinestLevelSeconds = adaptive ? 1.5f : 0 };
        using var m = new ResidencyManager(Gen(), Pal, o);
        var rng = new System.Random(21);
        Vector3 focus = At(0, 70, 0);
        for (int round = 0; round < 6; round++)
        {
            // a few frames of motion in random directions at random speeds (restarting diffs that are still running), then a teleport now and then
            for (int step = 0; step < 40; step++)
            {
                var v = new Vector3((float)(rng.NextDouble() - 0.5) * 300, 0, (float)(rng.NextDouble() - 0.5) * 300);
                focus += v * 0.05f;
                ex.RunSome(rng.Next(0, 5), rng);
                m.Update(focus, v, 0.05f);
            }
            if (round % 2 == 1) focus = At(rng.Next(-80000, 80000), 70, rng.Next(-80000, 80000));
            // let it settle at rest, then compare the display set with what the layout wants
            Pump(m, ex, focus, default, () => m.Settled && m.Layout.MinLevel == 0, 60);
            int want = 0, shown = 0;
            for (int n = 0; n < 4; n++)
            {
                m.Layout.ForEachDesired(n, c =>
                {
                    want++;
                    Assert.True(m.IsDisplayed(n, c), $"round {round}: wanted chunk {c} of level {n} is {m.StateOf(n, c)?.ToString() ?? "missing"}");
                });
            }
            m.ForEachDisplayed((_, _) => shown++);
            Assert.Equal(want, shown);
            for (int n = 0; n < 4; n++) foreach (Int3 c in m.Volume(n).ResidentChunks()) Assert.True(m.Layout.InFootprint(n, c), $"leak at level {n} {c}");
        }
    }

    [Fact]
    public void LateGeneratorResults_ForEvictedOrRerequestedChunks_AreDropped()
    {
        var ex = new ManualExecutor();
        using var m = new ResidencyManager(Gen(), Pal, Opts(ex));
        Vector3 a = At(500, 70, 500), far = At(300000, 70, 300000);
        m.Update(a, default, 0.016f);
        m.Update(a, default, 0.016f);
        int queued = ex.Queue.Count;
        Assert.True(queued > 0);
        m.Update(far, default, 0.016f);                 // everything requested for `a` is no longer wanted ...
        ex.RunAll();                                    // ... when its jobs finish
        for (int i = 0; i < 20; i++) m.Update(far, default, 0.016f);
        Assert.True(m.StaleGenerationsDropped > 0, "old results were not recognised as stale");
        // nothing for the far focus survives, nothing installed twice
        for (int n = 0; n < 4; n++)
            foreach (Int3 c in m.Volume(n).ResidentChunks()) Assert.True(m.Layout.InFootprint(n, c));
    }

    [Fact]
    public void LateMeshResults_ForEvictedChunks_AreDropped_AndNeverShown()
    {
        bool release = false;
        var ex = new ManualExecutor();
        using var m = new ResidencyManager(Gen(), Pal, Opts(ex, hook: (_, _) => release));
        Vector3 a = At(500, 70, 500), far = At(400000, 70, 400000);
        // meshes are requested but held back by the hook
        Pump(m, ex, a, default, () => m.GetStats().MeshPending > 50 && ex.Queue.Count == 0 && m.GetStats().Generating == 0, 20);
        m.Update(far, default, 0.016f);                 // the chunks whose meshes are held back are evicted
        release = true;
        var shownOld = new List<(int, Int3)>();
        for (int i = 0; i < 150; i++)
        {
            ex.RunAll();
            m.Update(far, default, 0.016f);
            foreach (var e in m.Events) if (e.Show && !m.Layout.IsDesired(e.Lod, e.Chunk)) shownOld.Add((e.Lod, e.Chunk));
            Thread.Sleep(1);
        }
        Assert.Empty(shownOld);
        for (int n = 0; n < 4; n++) foreach (Int3 c in m.Volume(n).ResidentChunks()) Assert.True(m.Layout.InFootprint(n, c));
        Assert.True(m.StaleMeshesDropped > 0, "held meshes of evicted chunks were not dropped");
    }

    [Fact]
    public void UniformSky_IsInstalledWithoutAGeneratorJob()
    {
        var ex = new ManualExecutor();
        using var m = new ResidencyManager(Gen(), Pal, Opts(ex, clock: () => 0));
        m.Update(At(500, 70, 500), default, 0.016f);
        // a chunk far above the terrain is air, installed immediately, displayed once the manager sees it
        var sky = new Int3(ClipmapLayout.ChunkOfVoxel(500, 0, 500, 0).X, m.Layout.Centre(0).Y + 3, ClipmapLayout.ChunkOfVoxel(500, 0, 500, 0).Z);
        Assert.True(m.Layout.IsDesired(0, sky));
        Assert.True(m.Volume(0).IsResident(sky));
        Assert.True(m.Volume(0).IsChunkUniform(sky, out byte id) && id == 0);
        Assert.True(m.IsDisplayed(0, sky));
    }

    [Fact]
    public void ParentWaitsForAllChildren_ThenSwapsInOneUpdate()
    {
        var ex = new ManualExecutor();
        using var m = new ResidencyManager(Gen(), Pal, Opts(ex));
        Vector3 f = At(0, 70, 0);
        Pump(m, ex, f, default, () => m.Settled && m.Layout.Initialised);
        // move so level 1 expands over what level 2 showed, with level 0 children generated slowly
        var swaps = 0;
        Vector3 g = f;
        for (int step = 0; step < 300; step++)
        {
            g += At(14, 0, 0);
            ex.RunSome(12, new System.Random(step));
            m.Update(g, default, 0.016f);
            var hidden = new HashSet<(int, Int3)>();
            var shown = new HashSet<(int, Int3)>();
            foreach (var e in m.Events) (e.Show ? shown : hidden).Add((e.Lod, e.Chunk));
            foreach (var (lod, c) in hidden)
            {
                // a hidden chunk whose region is still wanted by finer chunks: all its displayed replacements appear in this same Update
                if (lod == 0 || !m.Layout.InHole(lod, c)) continue;
                swaps++;
                for (int i = 0; i < 8; i++)
                {
                    var ch = new Int3((c.X << 1) | (i & 1), (c.Y << 1) | ((i >> 1) & 1), (c.Z << 1) | (i >> 2));
                    Assert.True(m.IsDisplayed(lod - 1, ch) || m.Layout.InHole(lod - 1, ch), "parent hidden before child displayed");
                }
            }
            Thread.Sleep(1);
        }
        Assert.True(swaps > 0);
    }

    [Fact]
    public void NotifyEdited_RederivesResidentAndGeneratedAncestors_WithTheDownsampleRule()
    {
        var ex = new ManualExecutor();
        using var m = new ResidencyManager(Gen(), Pal, Opts(ex));
        Vector3 f = At(500, 70, 500);
        Pump(m, ex, f, default, () => m.Settled && m.Layout.Initialised);
        // an air chunk at level 0, well above the terrain
        Int3 c0 = m.Layout.Centre(0);
        var chunk = new Int3(c0.X, c0.Y + 3, c0.Z);
        Assert.True(m.Volume(0).IsChunkUniform(chunk, out byte id) && id == 0);
        int bx = chunk.X * 32, by = chunk.Y * 32, bz = chunk.Z * 32;
        // two voxels of one parent cell: solid; one voxel of another: not solid
        m.Volume(0).Set(bx + 4, by + 6, bz + 8, 9);
        m.Volume(0).Set(bx + 5, by + 6, bz + 8, 9);
        m.Volume(0).Set(bx + 10, by + 6, bz + 8, 9);
        m.NotifyEdited(chunk);
        Pump(m, ex, f, default, () => m.Settled);      // re-deriving runs on the generator executor
        Assert.Equal(9, m.Volume(1).Get((bx + 4) / 2, (by + 6) / 2, (bz + 8) / 2));
        Assert.Equal(0, m.Volume(1).Get((bx + 10) / 2, (by + 6) / 2, (bz + 8) / 2));
        // the next level up sees only one solid child cell of its 8: empty
        Assert.Equal(0, m.Volume(2).Get((bx + 4) / 4, (by + 6) / 4, (bz + 8) / 4));
    }

    [Fact]
    public void TinyBudget_SettlesAndMatchesTheUnbudgetedDisplaySet()
    {
        var ex1 = new ManualExecutor();
        var ex2 = new ManualExecutor();
        using var a = new ResidencyManager(Gen(), Pal, Opts(ex1, budgetMs: 0));
        using var b = new ResidencyManager(Gen(), Pal, Opts(ex2, budgetMs: 0.0005f));
        Vector3 f = At(500, 70, 500);
        Pump(a, ex1, f, default, () => a.Settled && a.Layout.Initialised);
        Pump(b, ex2, f, default, () => b.Settled && b.Layout.Initialised);
        var sa = new HashSet<(int, Int3)>();
        var sb = new HashSet<(int, Int3)>();
        a.ForEachDisplayed((l, c) => sa.Add((l, c)));
        b.ForEachDisplayed((l, c) => sb.Add((l, c)));
        Assert.NotEmpty(sa);
        Assert.True(sa.SetEquals(sb), "a tiny budget changes how fast the display set is reached, not what it is");
        Assert.Equal(a.GetStats().Records, b.GetStats().Records);
    }

    [Fact]
    public void TinyBudget_EvictionBacklogDrains_AfterALongJump()
    {
        var ex = new ManualExecutor();
        using var m = new ResidencyManager(Gen(), Pal, Opts(ex, budgetMs: 0.0005f));
        Pump(m, ex, At(500, 70, 500), default, () => m.Settled && m.Layout.Initialised);
        Vector3 far = At(40000, 70, 40000);
        Pump(m, ex, far, default, () => m.Settled && m.Layout.InFootprint(0, ClipmapLayout.ChunkOfVoxel(40000, 70, 40000, 0)));
        for (int n = 0; n < 4; n++)
            foreach (Int3 c in m.Volume(n).ResidentChunks()) Assert.True(m.Layout.InFootprint(n, c), $"left over at level {n} {c}");
        Assert.Equal(0, m.GetStats().EvictBacklog);
    }

    [Fact]
    public void Rederive_RunsOnTheExecutor_NotOnTheCallingThread()
    {
        var ex = new ManualExecutor();
        using var m = new ResidencyManager(Gen(), Pal, Opts(ex));
        Vector3 f = At(500, 70, 500);
        Pump(m, ex, f, default, () => m.Settled && m.Layout.Initialised);
        Int3 c0 = m.Layout.Centre(0);
        var chunk = new Int3(c0.X, c0.Y + 3, c0.Z);
        int bx = chunk.X * 32, by = chunk.Y * 32, bz = chunk.Z * 32;
        m.Volume(0).Set(bx + 4, by + 6, bz + 8, 9);
        m.Volume(0).Set(bx + 5, by + 6, bz + 8, 9);
        m.NotifyEdited(chunk);
        for (int i = 0; i < 5; i++) m.Update(f, default, 0.016f);
        Assert.Equal(0, m.Volume(1).Get((bx + 4) / 2, (by + 6) / 2, (bz + 8) / 2));     // job queued, not run
        Assert.NotEmpty(ex.Queue);
        Assert.False(m.Settled);
        Pump(m, ex, f, default, () => m.Settled);
        Assert.Equal(9, m.Volume(1).Get((bx + 4) / 2, (by + 6) / 2, (bz + 8) / 2));
    }

    [Fact]
    public void WaitingForNeighbours_MeshesLessOften_AndNeverStalls()
    {
        int Run(float wait)
        {
            var ex = new ManualExecutor();
            // no time slicing (scripted clock), and every frame waits for its meshes: the count depends on the arrival
            // order of the generated chunks only, not on how fast the mesh workers are (slow CI runners, coverage)
            using var m = new ResidencyManager(Gen(), Pal, Opts(ex, neighbourWait: wait, clock: () => 0));
            var rng = new System.Random(3);
            Vector3 f = At(500, 70, 500);
            // generation finishes a few chunks per frame in random order: neighbours arrive one after the other
            for (int i = 0; i < 4000 && !(m.Settled && m.Layout.Initialised); i++)
            {
                ex.RunSome(6, rng);
                m.Update(f, default, 0.016f);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (m.GetStats().MeshPending > 0 && sw.ElapsedMilliseconds < 5000) { Thread.Sleep(1); m.Update(f, default, 0f); }
            }
            Assert.True(m.Settled, "did not settle");
            return m.GetStats().MeshesAccepted;
        }
        int without = Run(0);
        int with = Run(100f);       // never times out: only neighbour arrival releases a chunk
        Assert.True(with < without, $"with the rule {with} meshes, without {without}");
    }

    [Fact]
    public void RederiveOfAnEvictedParent_IsDroppedNotInstalled()
    {
        var ex = new ManualExecutor();
        using var m = new ResidencyManager(Gen(), Pal, Opts(ex));
        Pump(m, ex, At(500, 70, 500), default, () => m.Settled && m.Layout.Initialised);
        Int3 c0 = m.Layout.Centre(0);
        var chunk = new Int3(c0.X, c0.Y + 3, c0.Z);
        m.Volume(0).Set(chunk.X * 32 + 4, chunk.Y * 32 + 6, chunk.Z * 32 + 8, 9);
        m.NotifyEdited(chunk);
        for (int i = 0; i < 3; i++) m.Update(At(500, 70, 500), default, 0.016f);
        // jump away before the job runs, then run it
        Vector3 far = At(40000, 70, 40000);
        for (int i = 0; i < 3; i++) m.Update(far, default, 0.016f);
        ex.RunAll();
        Pump(m, ex, far, default, () => m.Settled && m.Layout.InFootprint(0, ClipmapLayout.ChunkOfVoxel(40000, 70, 40000, 0)));
        for (int n = 0; n < 4; n++)
            foreach (Int3 c in m.Volume(n).ResidentChunks()) Assert.True(m.Layout.InFootprint(n, c), $"leak at level {n} {c}");
    }
}
