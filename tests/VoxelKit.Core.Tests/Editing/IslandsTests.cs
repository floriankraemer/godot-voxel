namespace VoxelKit.Core.Tests;

public class IslandsTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();
    private const byte S = TestData.Soft;

    /// <summary>64^3 volume with a ground slab y = 0..3 (anchor layer is y &lt;= 2).</summary>
    private static VoxelVolume Level()
    {
        var v = new VoxelVolume(new Int3(2, 2, 2));
        v.FillBox(new Int3(0, 0, 0), new Int3(64, 4, 64), S);
        v.ClearDirty();
        return v;
    }

    /// <summary>A block 5x5x5 at (bx, 10, bz) on a one-voxel pillar from the ground, pillar x = bx + 2, z = bz + 2.</summary>
    private static void BlockOnPillar(VoxelVolume v, int bx, int bz, byte block = S, byte pillar = S)
    {
        v.FillBox(new Int3(bx + 2, 4, bz + 2), new Int3(bx + 3, 10, bz + 3), pillar);
        v.FillBox(new Int3(bx, 10, bz), new Int3(bx + 5, 15, bz + 5), block);
    }

    private static int Count(VoxelVolume v) => TestData.CountSolid(v);

    [Fact]
    public void FloatingBlock_DetachesWhenItsPillarIsCut()
    {
        var v = Level();
        BlockOnPillar(v, 10, 10);
        int before = Count(v);
        v.Set(12, 5, 12, 0);
        var islands = Islands.DetachFloating(v, new Int3(12, 5, 12), new Int3(12, 5, 12));

        var island = Assert.Single(islands);
        // pillar remnant y = 6..9 (4 voxels) hangs from the 125-voxel block
        Assert.Equal(129, island.Grid.SolidCount);
        Assert.Equal(new Int3(10, 6, 10), island.Origin);
        Assert.Equal(new Int3(5, 9, 5), island.Grid.Size);
        Assert.Equal(S, island.Grid.Get(2, 0, 2));       // lowest pillar voxel (12, 6, 12)
        Assert.Equal(0, island.Grid.Get(0, 0, 0));
        Assert.Equal(S, island.Grid.Get(0, 4, 0));       // block corner (10, 10, 10)

        // the volume lost exactly those voxels (and the one that was cut)
        Assert.Equal(before - 1 - 129, Count(v));
        Assert.Equal(0, v.Get(12, 6, 12));
        Assert.Equal(0, v.Get(10, 10, 10));
        Assert.Equal(0, v.Get(14, 14, 14));
        Assert.Equal(S, v.Get(12, 4, 12));               // stump below the cut stays with the ground
        Assert.Equal(S, v.Get(5, 3, 5));
    }

    [Fact]
    public void DetachedVoxels_AreMarkedDirtyAndKeepTheirMaterials()
    {
        var v = Level();
        v.FillBox(new Int3(30, 4, 30), new Int3(31, 10, 31), S);
        v.FillBox(new Int3(28, 10, 28), new Int3(33, 12, 33), TestData.Brick);
        v.Set(30, 11, 30, TestData.Metal);
        v.Set(30, 5, 30, 0);
        TestData.DrainDirty(v);
        var islands = Islands.DetachFloating(v, new Int3(30, 5, 30), new Int3(30, 5, 30));
        var island = Assert.Single(islands);
        Assert.Equal(TestData.Metal, island.Grid.Get(30 - island.Origin.X, 11 - island.Origin.Y, 30 - island.Origin.Z));
        Assert.Equal(TestData.Brick, island.Grid.Get(0, 4, 0));
        Assert.Equal(S, island.Grid.Get(2, 0, 2));
        Assert.True(v.DirtyCount > 0);
    }

    [Fact]
    public void BlockRestingOnTheAnchorLayer_DoesNotDetach()
    {
        var v = Level();
        v.FillBox(new Int3(10, 4, 10), new Int3(15, 9, 15), S);     // stands on the ground slab
        int before = Count(v);
        v.Set(12, 8, 12, 0);                                        // chip its top
        var islands = Islands.DetachFloating(v, new Int3(12, 8, 12), new Int3(12, 8, 12));
        Assert.Empty(islands);
        Assert.Equal(before - 1, Count(v));
    }

    [Fact]
    public void PillarCutAboveItsBase_KeepsTheStumpAndDropsOnlyTheTop()
    {
        var v = Level();
        v.FillBox(new Int3(20, 4, 20), new Int3(21, 12, 21), S);
        v.Set(20, 9, 20, 0);
        var islands = Islands.DetachFloating(v, new Int3(20, 9, 20), new Int3(20, 9, 20));
        // the part above the cut (y 10..11) is cut off from the ground: it floats
        var island = Assert.Single(islands);
        Assert.Equal(2, island.Grid.SolidCount);
        Assert.Equal(S, v.Get(20, 8, 20));
        Assert.Equal(0, v.Get(20, 10, 20));
    }

    [Fact]
    public void AnchorY_DecidesWhichLayerHoldsThingsUp()
    {
        var v = new VoxelVolume(new Int3(1, 1, 1));
        v.FillBox(new Int3(10, 5, 10), new Int3(15, 8, 15), S);     // slab floating at y 5..7, never attached to anything
        v.Set(12, 7, 12, 0);
        // default anchorY = 2: nothing connects the slab to y <= 2, so it floats
        var clone = new VoxelVolume(new Int3(1, 1, 1));
        clone.FillBox(new Int3(10, 5, 10), new Int3(15, 8, 15), S);
        clone.Set(12, 7, 12, 0);

        Assert.Single(Islands.DetachFloating(v, new Int3(12, 7, 12), new Int3(12, 7, 12)));
        int before = Count(clone);
        Assert.Empty(Islands.DetachFloating(clone, new Int3(12, 7, 12), new Int3(12, 7, 12), 20000, anchorY: 5));
        Assert.Equal(before, Count(clone));
    }

    [Fact]
    public void BlockAttachedToBedrock_DoesNotDetach_WithThePaletteOverload()
    {
        VoxelVolume Make()
        {
            var v = Level();
            // a floating bedrock boulder (x 40..45) with a soft block against it (x 46..50), the block stands on a pillar
            v.FillBox(new Int3(40, 20, 20), new Int3(46, 26, 26), TestData.Rock);
            v.FillBox(new Int3(46, 20, 20), new Int3(51, 25, 25), S);
            v.FillBox(new Int3(48, 4, 22), new Int3(49, 20, 23), S);
            v.Set(48, 10, 22, 0);
            return v;
        }

        var held = Make();
        int before = Count(held);
        var none = Islands.DetachFloating(held, Pal, new Int3(48, 10, 22), new Int3(48, 10, 22));
        Assert.Empty(none);
        Assert.Equal(before, Count(held));
        Assert.Equal(S, held.Get(48, 15, 22));

        // the overload without a palette cannot see bedrock: boulder, block and pillar remnant all fall (6^3 + 5^3 + 9)
        var blind = Make();
        var island = Assert.Single(Islands.DetachFloating(blind, new Int3(48, 10, 22), new Int3(48, 10, 22)));
        Assert.Equal(216 + 125 + 9, island.Grid.SolidCount);
        Assert.Equal(0, blind.Get(42, 22, 22));
    }

    [Fact]
    public void HardnessIndestructibleMaterial_AlsoAnchors_WithThePaletteOverload()
    {
        var pal = TestData.Palette();
        pal.Set(40, new VoxelMaterial(0xFFFFFFFF, 1, 0, 0, MatClass.Stone, 255));   // not bedrock class, but indestructible
        var v = Level();
        v.FillBox(new Int3(30, 20, 30), new Int3(33, 23, 33), 40);
        v.FillBox(new Int3(33, 20, 30), new Int3(36, 23, 33), S);
        v.FillBox(new Int3(35, 4, 31), new Int3(36, 20, 32), S);
        v.Set(35, 10, 31, 0);
        Assert.Empty(Islands.DetachFloating(v, pal, new Int3(35, 10, 31), new Int3(35, 10, 31)));
    }

    [Fact]
    public void ComponentOverTheCap_IsTreatedAsAnchored()
    {
        VoxelVolume Make()
        {
            var v = Level();
            BlockOnPillar(v, 10, 10);
            v.Set(12, 5, 12, 0);
            return v;
        }

        // the floating component is 129 voxels: at a cap of 128 it is "too big to simulate" and stays
        var v1 = Make();
        int before = Count(v1);
        Assert.Empty(Islands.DetachFloating(v1, new Int3(12, 5, 12), new Int3(12, 5, 12), maxVoxels: 128));
        Assert.Equal(before, Count(v1));

        // at a cap of 129 it detaches
        var v2 = Make();
        var island = Assert.Single(Islands.DetachFloating(v2, new Int3(12, 5, 12), new Int3(12, 5, 12), maxVoxels: 129));
        Assert.Equal(129, island.Grid.SolidCount);
        Assert.Equal(before - 129, Count(v2));

        // a cap of zero or less anchors everything
        var v3 = Make();
        Assert.Empty(Islands.DetachFloating(v3, new Int3(12, 5, 12), new Int3(12, 5, 12), maxVoxels: 0));
        Assert.Equal(before, Count(v3));
    }

    [Fact]
    public void TwoIslandsFromOneEdit_BothDetach()
    {
        var v = Level();
        BlockOnPillar(v, 10, 10);
        BlockOnPillar(v, 40, 40);
        int before = Count(v);
        v.Set(12, 5, 12, 0);
        v.Set(42, 5, 42, 0);
        var islands = Islands.DetachFloating(v, new Int3(12, 5, 12), new Int3(42, 5, 42));

        Assert.Equal(2, islands.Count);
        Assert.All(islands, i => Assert.Equal(129, i.Grid.SolidCount));
        var origins = islands.Select(i => i.Origin).OrderBy(o => o.X).ToList();
        Assert.Equal(new Int3(10, 6, 10), origins[0]);
        Assert.Equal(new Int3(40, 6, 40), origins[1]);
        Assert.Equal(before - 2 - 2 * 129, Count(v));
        Assert.Equal(0, v.Get(42, 12, 42));
        Assert.Equal(0, v.Get(12, 12, 12));
    }

    [Fact]
    public void IslandVoxels_AreRemovedFromTheVolume_AndGridPlusRemainderEqualsTheOriginal()
    {
        var v = Level();
        BlockOnPillar(v, 10, 10, TestData.Brick);
        var original = TestData.Dump(v);
        v.Set(12, 5, 12, 0);
        var island = Assert.Single(Islands.DetachFloating(v, new Int3(11, 4, 11), new Int3(13, 6, 13)));

        var s = island.Grid.Size;
        for (int z = 0; z < s.Z; z++)
            for (int y = 0; y < s.Y; y++)
                for (int x = 0; x < s.X; x++)
                {
                    byte id = island.Grid.Get(x, y, z);
                    int wx = x + island.Origin.X, wy = y + island.Origin.Y, wz = z + island.Origin.Z;
                    if (id != 0)
                    {
                        Assert.Equal(0, v.Get(wx, wy, wz));
                        Assert.Equal(original[wx + 64 * (wy + 64 * wz)], id);
                    }
                }
        // voxels outside the island are untouched except for the cut voxel
        int mismatches = 0;
        for (int z = 0; z < 64; z++)
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                {
                    bool inIsland = island.Grid.Get(x - island.Origin.X, y - island.Origin.Y, z - island.Origin.Z) != 0;
                    if (!inIsland && v.Get(x, y, z) != original[x + 64 * (y + 64 * z)]) mismatches++;
                }
        Assert.Equal(1, mismatches);   // only the manually cleared voxel (12, 5, 12)
    }

    [Fact]
    public void NothingToDo_ReturnsAnEmptyList()
    {
        var v = Level();
        Assert.Empty(Islands.DetachFloating(v, new Int3(30, 30, 30), new Int3(30, 30, 30)));     // empty air
        Assert.Empty(Islands.DetachFloating(v, new Int3(500, 500, 500), new Int3(600, 600, 600))); // outside
        Assert.Empty(Islands.DetachFloating(v, new Int3(-50, -50, -50), new Int3(-40, -40, -40)));
        Assert.Equal(64 * 64 * 4, Count(v));
    }

    [Fact]
    public void SwappedEditCorners_AreAccepted()
    {
        var v = Level();
        BlockOnPillar(v, 10, 10);
        v.Set(12, 5, 12, 0);
        var islands = Islands.DetachFloating(v, new Int3(13, 6, 13), new Int3(11, 4, 11));
        Assert.Single(islands);
    }

    [Fact]
    public void NullArguments_AreRejected()
    {
        var v = Level();
        Assert.Throws<ArgumentNullException>(() => Islands.DetachFloating(null!, Int3.Zero, Int3.Zero));
        Assert.Throws<ArgumentNullException>(() => Islands.DetachFloating(null!, Pal, Int3.Zero, Int3.Zero));
        Assert.Throws<ArgumentNullException>(() => Islands.DetachFloating(v, null!, Int3.Zero, Int3.Zero));
    }

    /// <summary>A plain dictionary world over a box that includes negative coordinates.</summary>
    private sealed class DictWorld : IIslandWorld
    {
        public readonly Dictionary<Int3, byte> Cells = new();
        public Int3 Min { get; init; }
        public Int3 MaxExclusive { get; init; }
        public byte Get(int x, int y, int z) => Cells.GetValueOrDefault(new Int3(x, y, z));
        public void Set(int x, int y, int z, byte id) { if (id == 0) Cells.Remove(new Int3(x, y, z)); else Cells[new Int3(x, y, z)] = id; }
    }

    [Fact]
    public void NegativeCoordinates_FloatingBlockDetaches_AndGroundStays()
    {
        var w = new DictWorld { Min = new Int3(-50, -50, -50), MaxExclusive = new Int3(50, 50, 50) };
        for (int x = -20; x < 20; x++) for (int z = -20; z < 20; z++) for (int y = -10; y <= -8; y++) w.Set(x, y, z, S);   // ground, anchor y <= -8
        for (int y = -7; y < 0; y++) w.Set(-3, y, -4, S);                                                                // pillar
        for (int x = -5; x < 0; x++) for (int y = 0; y < 4; y++) for (int z = -6; z < -2; z++) w.Set(x, y, z, S);        // block
        w.Set(-3, -5, -4, 0);                                                                                           // cut
        var islands = Islands.DetachFloatingWorld(w, Pal, new Int3(-3, -5, -4), new Int3(-3, -5, -4), 20000, -8);
        var island = Assert.Single(islands);
        Assert.Equal(new Int3(-5, -4, -6), island.Origin);
        Assert.Equal(80 + 4, island.Grid.SolidCount);   // block 5*4*4 + pillar remnant y -4..-1 (4)
        Assert.Equal(0, w.Get(-3, -2, -4));
        Assert.Equal(S, w.Get(0, -10, 0));
    }

    [Fact]
    public void AnchorRule_ReplacesTheHeightTest()
    {
        var w = new DictWorld { Min = new Int3(-10, -10, -10), MaxExclusive = new Int3(10, 10, 10) };
        for (int x = -3; x <= 3; x++) w.Set(x, 0, 0, S);          // a bar along x, nothing under it
        // default rule (y <= 2 anchors): the bar touches the anchor layer, so nothing detaches
        Assert.Empty(Islands.DetachFloatingWorld(w, Pal, new Int3(0, 0, 0), new Int3(0, 0, 0)));
        // rule: only x >= 3 anchors; cut the bar in the middle: the left part floats
        w.Set(0, 0, 0, 0);
        var islands = Islands.DetachFloatingWorld(w, Pal, new Int3(0, 0, 0), new Int3(0, 0, 0), 20000, 2, (x, y, z) => x >= 3);
        var island = Assert.Single(islands);
        Assert.Equal(new Int3(-3, 0, 0), island.Origin);
        Assert.Equal(3, island.Grid.SolidCount);
        Assert.Equal(S, w.Get(1, 0, 0));
    }
}
