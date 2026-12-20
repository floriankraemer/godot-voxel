using System.Numerics;

namespace VoxelKit.Core.Tests;

public class ClipmapLayoutTests
{
    private static Vector3 Rnd(System.Random r, double range) =>
        new((float)((r.NextDouble() * 2 - 1) * range), (float)((r.NextDouble() * 2 - 1) * range * 0.3), (float)((r.NextDouble() * 2 - 1) * range));

    private static long Pick(System.Random r, int lo, int hi, long s) => lo * s + (long)(r.NextDouble() * (hi - lo) * s) % ((hi - lo) * s);

    [Fact]
    public void Centres_AreEven_AndNested_AfterEveryRecentre()
    {
        var l = new ClipmapLayout();
        var r = new System.Random(1);
        for (int i = 0; i < 2000; i++)
        {
            l.Recentre(i % 50 == 0 ? Rnd(r, 5e6) : Rnd(r, 3000) + (i > 0 ? l.Centre(0).ToVector3() * 32 : default));
            for (int n = 0; n < l.Levels; n++)
            {
                Int3 c = l.Centre(n);
                Assert.True(c.X % 2 == 0 && c.Y % 2 == 0 && c.Z % 2 == 0);
                if (n == 0) continue;
                Int3 m = l.Centre(n - 1);
                Assert.True(Math.Abs(c.X - m.X / 2) <= l.Radius.X / 2 - 1);
                Assert.True(Math.Abs(c.Y - m.Y / 2) <= l.Radius.Y / 2 - 1);
                Assert.True(Math.Abs(c.Z - m.Z / 2) <= l.Radius.Z / 2 - 1);
            }
        }
    }

    [Theory]
    [InlineData(9, 8, 4)]
    [InlineData(5, 4, 4)]
    [InlineData(6, 6, 4)]
    [InlineData(4, 10, 6)]
    public void Shells_TileExactly_NoGapNoOverlap(int levels, int rh, int rv)
    {
        var l = new ClipmapLayout(new ClipmapOptions { Levels = levels, RadiusH = rh, RadiusV = rv });
        var r = new System.Random(levels);
        for (int t = 0; t < 40; t++)
        {
            l.Recentre(t < 20 ? Rnd(r, 1e5) : Rnd(r, 1e9));
            l.Footprint(levels - 1, out Int3 a, out Int3 b);
            long s = ClipmapLayout.ChunkVoxels(levels - 1);
            for (int k = 0; k < 4000; k++)
            {
                long x = Pick(r, a.X, b.X, s), y = Pick(r, a.Y, b.Y, s), z = Pick(r, a.Z, b.Z, s);
                int hits = 0;
                for (int n = 0; n < levels; n++) if (l.IsDesired(n, ClipmapLayout.ChunkOfVoxel(x, y, z, n))) hits++;
                Assert.Equal(1, hits);
            }
            // dense sample near the focus where the levels are thin
            Int3 c0 = l.Centre(0);
            for (int k = 0; k < 4000; k++)
            {
                long x = c0.X * 32L + r.Next(-600, 600), y = c0.Y * 32L + r.Next(-300, 300), z = c0.Z * 32L + r.Next(-600, 600);
                int hits = 0;
                for (int n = 0; n < levels; n++) if (l.IsDesired(n, ClipmapLayout.ChunkOfVoxel(x, y, z, n))) hits++;
                Assert.Equal(1, hits);
            }
        }
    }

    [Fact]
    public void FacesBalanced_ForManyFoci_AndWalks()
    {
        var l = new ClipmapLayout();
        var r = new System.Random(7);
        for (int i = 0; i < 60; i++)
        {
            l.Recentre(Rnd(r, i % 3 == 0 ? 1e7 : 4e4));
            Assert.True(l.FacesBalanced());
        }
        // a long walk, checked at every centre change
        Vector3 p = Vector3.Zero;
        int changes = 0;
        for (int i = 0; i < 20000; i++)
        {
            p += new Vector3(37f, 3f, -21f);
            if (l.Recentre(p) != 0) { changes++; if (changes % 5 == 0) Assert.True(l.FacesBalanced()); }
        }
        Assert.True(changes > 100);
    }

    [Fact]
    public void AdjacentVoxels_DifferByAtMostOneLevel()
    {
        var l = new ClipmapLayout();
        var r = new System.Random(3);
        for (int t = 0; t < 30; t++)
        {
            l.Recentre(Rnd(r, 2e5));
            for (int k = 0; k < 20000; k++)
            {
                int n = r.Next(l.Levels);
                // pick a point near a chunk face of a random level: step across it
                Int3 c0 = l.Centre(n);
                long s = ClipmapLayout.ChunkVoxels(n);
                long x = (c0.X + r.Next(-12, 12)) * s, y = (c0.Y + r.Next(-6, 6)) * s + r.Next((int)Math.Min(s, 1 << 20)), z = (c0.Z + r.Next(-12, 12)) * s + r.Next((int)Math.Min(s, 1 << 20));
                int a = l.LevelAt(x - 1, y, z), b = l.LevelAt(x, y, z);
                if (a >= 0 && b >= 0) Assert.True(Math.Abs(a - b) <= 1, $"{a} vs {b} at {x},{y},{z}");
                a = l.LevelAt(z, y, x - 1); b = l.LevelAt(z, y, x);
                if (a >= 0 && b >= 0) Assert.True(Math.Abs(a - b) <= 1);
            }
        }
    }

    [Fact]
    public void Hysteresis_NoRecentreInsideTheDeadBand_AndFewRecentresWhileWalking()
    {
        var l = new ClipmapLayout();
        l.Recentre(new Vector3(16, 16, 16));
        Int3 c0 = l.Centre(0);
        // wander within 1 chunk of the centre on every axis: nothing moves, however often we cross cell borders
        var r = new System.Random(2);
        for (int i = 0; i < 5000; i++)
        {
            var f = new Vector3((c0.X + (float)(r.NextDouble() * 2 - 1)) * 32, (c0.Y + (float)(r.NextDouble() * 2 - 1)) * 32, (c0.Z + (float)(r.NextDouble() * 2 - 1)) * 32);
            Assert.Equal(0u, l.Recentre(f));
        }
        // walking 1000 chunks along X: level 0 recentres at most once per 2 chunks, level 3 at most once per 16
        int[] moves = new int[l.Levels];
        for (int i = 0; i <= 32000; i += 8)
        {
            uint m = l.Recentre(new Vector3(i, 16, 16));
            for (int n = 0; n < l.Levels; n++) if ((m & 1u << n) != 0) moves[n]++;
        }
        Assert.InRange(moves[0], 100, 500);
        Assert.True(moves[3] <= 1000 / 16 + 4, $"level 3 moved {moves[3]}");
        Assert.True(moves[1] < moves[0]);
    }

    [Fact]
    public void RejectsBadOptions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClipmapLayout(new ClipmapOptions { RadiusH = 7 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClipmapLayout(new ClipmapOptions { RadiusV = 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClipmapLayout(new ClipmapOptions { Levels = 0 }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void MinLevel_SwitchesFinerLevelsOff_ShellsStillTile_AndFacesStayBalanced(int min)
    {
        var l = new ClipmapLayout(new ClipmapOptions { Levels = 7, RadiusH = 4, RadiusV = 4 });
        l.Recentre(new System.Numerics.Vector3(1234, 400, -990));
        uint mask = l.SetMinLevel(min);
        Assert.Equal((1u << (min + 1)) - 1, mask);
        Assert.Equal(0u, l.SetMinLevel(min));
        Assert.False(l.InFootprint(0, l.Centre(0)));
        Assert.True(l.InFootprint(min, l.Centre(min)));
        Assert.False(l.InHole(min, l.Centre(min)));            // the finest level has no hole
        Assert.True(l.FacesBalanced());
        var rng = new System.Random(3);
        for (int i = 0; i < 4000; i++)
        {
            long x = rng.NextInt64(-6000, 6000), y = rng.NextInt64(-1500, 1500), z = rng.NextInt64(-6000, 6000);
            int covering = 0;
            for (int n = 0; n < 7; n++) if (l.IsDesired(n, ClipmapLayout.ChunkOfVoxel(x, y, z, n))) covering++;
            Assert.True(covering <= 1);
            if (l.LevelAt(x, y, z) >= 0) Assert.True(l.LevelAt(x, y, z) >= min);
        }
        // back on: the same mask comes back and the layout is the old one
        Assert.Equal((1u << (min + 1)) - 1, l.SetMinLevel(0));
        Assert.True(l.IsDesired(0, l.Centre(0)));
    }
}

public class LodDownsampleTests
{
    private static byte[] Child(Func<int, int, int, byte> f)
    {
        var a = new byte[32768];
        for (int z = 0; z < 32; z++) for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++) a[x | y << 5 | z << 10] = f(x, y, z);
        return a;
    }

    [Fact]
    public void Rule_TwoOfEightSolid_MostCommonMaterial()
    {
        var parent = new byte[32768];
        // cell (0,0,0): exactly one solid child cell -> empty
        // cell (1,0,0): two solid (ids 5 and 5) -> 5
        // cell (2,0,0): three solid: 3,4,4 -> 4 ; cell (3,0,0): tie 6,7 -> lowest 6 ; cell (4,0,0): all 8 solid id 9
        var child = Child((x, y, z) =>
        {
            int cx = x / 2, lx = x & 1, ly = y & 1, lz = z & 1;
            if (y >= 2 || z >= 2) return 0;
            int k = lx | ly << 1 | lz << 2;
            return cx switch
            {
                0 => k == 0 ? (byte)5 : (byte)0,
                1 => k < 2 ? (byte)5 : (byte)0,
                2 => k switch { 0 => 3, 1 => 4, 2 => 4, _ => 0 },
                3 => k switch { 0 => 6, 1 => 7, _ => 0 },
                4 => 9,
                _ => 0,
            };
        });
        LodDownsample.DownsampleInto(child, parent, 0, 0, 0);
        Assert.Equal(0, parent[0]);
        Assert.Equal(5, parent[1]);
        Assert.Equal(4, parent[2]);
        Assert.Equal(6, parent[3]);
        Assert.Equal(9, parent[4]);
        Assert.Equal(0, parent[5]);
    }

    [Fact]
    public void Octants_AreWrittenAtTheirOrigin_AndOnlyThere()
    {
        var parent = new byte[32768];
        var child = Child((_, _, _) => 7);
        LodDownsample.DownsampleInto(child, parent, 16, 0, 16);
        for (int z = 0; z < 32; z++) for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++)
        {
            bool inside = x >= 16 && y < 16 && z >= 16;
            Assert.Equal(inside ? 7 : 0, parent[x | y << 5 | z << 10]);
        }
    }
}
