using System.Numerics;

namespace VoxelKit.Core.Tests;

public class StampsTests
{
    private const byte S = TestData.Soft;

    [Fact]
    public void Box_FillsExactlyTheHalfOpenBox()
    {
        var g = new VoxelGrid(10, 10, 10);
        Stamps.Box(g, new Int3(2, 3, 4), new Int3(5, 7, 9), S);
        Assert.Equal(3 * 4 * 5, g.SolidCount);
        Assert.Equal(S, g.Get(2, 3, 4));
        Assert.Equal(S, g.Get(4, 6, 8));
        Assert.Equal(0, g.Get(5, 6, 8));
        Assert.Equal(0, g.Get(4, 7, 8));
        Assert.Equal(0, g.Get(4, 6, 9));
        Assert.Equal(0, g.Get(1, 3, 4));
    }

    [Fact]
    public void Box_ClipsToTheTarget_AndIdZeroClears()
    {
        var g = new VoxelGrid(6, 6, 6);
        Stamps.Box(g, new Int3(-5, -5, -5), new Int3(100, 3, 100), S);
        Assert.Equal(6 * 3 * 6, g.SolidCount);
        Stamps.Box(g, new Int3(2, 0, 2), new Int3(4, 10, 4), 0);
        Assert.Equal(6 * 3 * 6 - 2 * 3 * 2, g.SolidCount);
        Stamps.Box(g, new Int3(10, 10, 10), new Int3(20, 20, 20), S);   // fully outside
        Stamps.Box(g, new Int3(3, 3, 3), new Int3(3, 5, 5), S);          // empty
        Assert.Equal(6 * 3 * 6 - 2 * 3 * 2, g.SolidCount);
    }

    [Fact]
    public void Box_OnAVolume_UsesTheChunkFillAndStaysUniform()
    {
        var v = new VoxelVolume(new Int3(2, 1, 1));
        Stamps.Box(v, Int3.Zero, new Int3(64, 32, 32), S);
        Assert.True(v.IsChunkUniform(Int3.Zero, out byte id));
        Assert.Equal(S, id);
        Assert.Equal(0, v.ExpandedChunkCount);
        Stamps.Box(v, new Int3(30, 0, 0), new Int3(34, 4, 4), 0);
        Assert.Equal(2 * 32768 - 4 * 4 * 4, v.ChunkSolidCount(new Int3(0, 0, 0)) + v.ChunkSolidCount(new Int3(1, 0, 0)));
    }

    [Fact]
    public void HollowBox_HasTheDocumentedVoxelCount()
    {
        var g = new VoxelGrid(12, 12, 12);
        Stamps.HollowBox(g, new Int3(1, 1, 1), new Int3(11, 11, 11), 2, S);   // 10^3 box, wall 2
        Assert.Equal(1000 - 6 * 6 * 6, g.SolidCount);
        Assert.Equal(0, g.Get(5, 5, 5));                                       // interior untouched
        Assert.Equal(S, g.Get(1, 5, 5));
        Assert.Equal(S, g.Get(2, 5, 5));
        Assert.Equal(0, g.Get(3, 5, 5));
        Assert.Equal(S, g.Get(10, 10, 10));

        var thin = new VoxelGrid(12, 12, 12);
        Stamps.HollowBox(thin, Int3.Zero, new Int3(4, 4, 4), 2, S);            // wall too thick for a cavity: solid
        Assert.Equal(64, thin.SolidCount);
        var none = new VoxelGrid(4, 4, 4);
        Stamps.HollowBox(none, Int3.Zero, new Int3(4, 4, 4), 0, S);
        Assert.Equal(0, none.SolidCount);
    }

    [Fact]
    public void HollowBox_LeavesWhatIsInsideAlone()
    {
        var g = new VoxelGrid(10, 10, 10);
        g.Set(5, 5, 5, TestData.Brick);
        Stamps.HollowBox(g, Int3.Zero, new Int3(10, 10, 10), 1, S);
        Assert.Equal(TestData.Brick, g.Get(5, 5, 5));
        Assert.Equal(1000 - 8 * 8 * 8 + 1, g.SolidCount);
    }

    [Fact]
    public void Sphere_IsSymmetricAndMatchesTheCentreTest()
    {
        var g = new VoxelGrid(16, 16, 16);
        Stamps.Sphere(g, new Vector3(8, 8, 8), 5f, S);
        int expected = 0;
        for (int z = 0; z < 16; z++)
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                {
                    double d2 = Math.Pow(x + 0.5 - 8, 2) + Math.Pow(y + 0.5 - 8, 2) + Math.Pow(z + 0.5 - 8, 2);
                    bool inside = d2 <= 25;
                    if (inside) expected++;
                    Assert.Equal(inside ? S : 0, g.Get(x, y, z));
                    // mirror symmetry about the centre plane on every axis
                    Assert.Equal(g.Get(x, y, z), g.Get(15 - x, y, z));
                    Assert.Equal(g.Get(x, y, z), g.Get(x, 15 - y, z));
                    Assert.Equal(g.Get(x, y, z), g.Get(x, y, 15 - z));
                }
        Assert.Equal(expected, g.SolidCount);
        Assert.True(expected > 400 && expected < 600);   // about 4/3 * pi * 125 = 523
    }

    [Fact]
    public void Sphere_ClipsAtTheEdgeAndIgnoresNonPositiveRadius()
    {
        var g = new VoxelGrid(8, 8, 8);
        Stamps.Sphere(g, new Vector3(0, 0, 0), 4f, S);
        Assert.True(g.SolidCount > 0);
        Assert.Equal(S, g.Get(0, 0, 0));
        Assert.Equal(0, g.Get(7, 7, 7));
        var h = new VoxelGrid(8, 8, 8);
        Stamps.Sphere(h, new Vector3(4, 4, 4), 0f, S);
        Stamps.Sphere(h, new Vector3(4, 4, 4), -2f, S);
        Assert.Equal(0, h.SolidCount);
    }

    [Fact]
    public void Ellipsoid_UsesOneRadiusPerAxis()
    {
        var g = new VoxelGrid(20, 20, 20);
        Stamps.Ellipsoid(g, new Vector3(10, 10, 10), new Vector3(8, 3, 3), S);
        Assert.Equal(S, g.Get(2, 10, 10));
        Assert.Equal(S, g.Get(17, 9, 9));
        Assert.Equal(0, g.Get(10, 14, 10));
        Assert.Equal(0, g.Get(10, 10, 14));
        for (int x = 0; x < 20; x++) Assert.Equal(g.Get(x, 10, 10), g.Get(x, 9, 9));
        Assert.Equal(g.Get(3, 10, 10), g.Get(16, 10, 10));
        var none = new VoxelGrid(5, 5, 5);
        Stamps.Ellipsoid(none, new Vector3(2, 2, 2), new Vector3(1, 0, 1), S);
        Assert.Equal(0, none.SolidCount);
    }

    [Fact]
    public void Cylinder_HasTheDocumentedFootprintAndLength()
    {
        var g = new VoxelGrid(8, 8, 8);
        // radius 2 around the voxel corner (4, 4): the 4x4 footprint minus its four corners = 12 voxels per layer
        Stamps.Cylinder(g, new Vector3(4, 0, 4), 2f, 5, Axis.Y, S);
        Assert.Equal(60, g.SolidCount);
        Assert.Equal(S, g.Get(3, 0, 3));
        Assert.Equal(S, g.Get(4, 4, 4));
        Assert.Equal(0, g.Get(3, 5, 3));      // length 5: layers 0..4
        Assert.Equal(0, g.Get(2, 2, 2));      // footprint corner
        Assert.Equal(0, g.Get(5, 2, 5));
        Assert.Equal(S, g.Get(2, 2, 3));
    }

    [Theory]
    [InlineData(Axis.X)]
    [InlineData(Axis.Y)]
    [InlineData(Axis.Z)]
    public void Cylinder_HasTheSameShapeOnEveryAxis(Axis axis)
    {
        var reference = new VoxelGrid(10, 10, 10);
        // the base centre sits at 1 along the axis and at 5 on both other axes
        Vector3 c = axis switch
        {
            Axis.X => new Vector3(1, 5, 5),
            Axis.Y => new Vector3(5, 1, 5),
            _ => new Vector3(5, 5, 1),
        };
        Stamps.Cylinder(reference, c, 2.2f, 6, axis, S);
        Assert.Equal(6 * (reference.SolidCount / 6), reference.SolidCount);
        Assert.True(reference.SolidCount > 6 * 8);
        // symmetric about the axis in both perpendicular directions
        var s = reference.Size;
        for (int z = 0; z < s.Z; z++)
            for (int y = 0; y < s.Y; y++)
                for (int x = 0; x < s.X; x++)
                    switch (axis)
                    {
                        case Axis.X: Assert.Equal(reference.Get(x, y, z), reference.Get(x, 9 - y, z)); break;
                        case Axis.Y: Assert.Equal(reference.Get(x, y, z), reference.Get(9 - x, y, z)); break;
                        default: Assert.Equal(reference.Get(x, y, z), reference.Get(x, 9 - y, z)); break;
                    }
    }

    [Fact]
    public void Cylinder_RejectsEmptyShapes()
    {
        var g = new VoxelGrid(8, 8, 8);
        Stamps.Cylinder(g, new Vector3(4, 0, 4), 2f, 0, Axis.Y, S);
        Stamps.Cylinder(g, new Vector3(4, 0, 4), 0f, 5, Axis.Y, S);
        Stamps.Cylinder(g, new Vector3(4, 100, 4), 2f, 5, Axis.Y, S);   // entirely above
        Assert.Equal(0, g.SolidCount);
    }

    [Fact]
    public void Wedge_FillsASlopeThatRisesInTheGivenDirection()
    {
        var g = new VoxelGrid(6, 6, 6);
        Stamps.Wedge(g, Int3.Zero, new Int3(4, 4, 4), Dir.PosX, S);
        Assert.Equal((1 + 2 + 3 + 4) * 4, g.SolidCount);
        for (int x = 0; x < 4; x++)
        {
            Assert.Equal(S, g.Get(x, x, 2));
            Assert.Equal(0, g.Get(x, x + 1, 2));
        }

        var h = new VoxelGrid(6, 6, 6);
        Stamps.Wedge(h, Int3.Zero, new Int3(4, 4, 4), Dir.NegX, S);
        Assert.Equal(g.SolidCount, h.SolidCount);
        for (int x = 0; x < 4; x++)
            for (int y = 0; y < 4; y++)
                Assert.Equal(g.Get(3 - x, y, 1), h.Get(x, y, 1));

        var z = new VoxelGrid(6, 6, 6);
        Stamps.Wedge(z, Int3.Zero, new Int3(4, 4, 4), Dir.PosZ, S);
        Assert.Equal(g.SolidCount, z.SolidCount);
        Assert.Equal(S, z.Get(1, 3, 3));
        Assert.Equal(0, z.Get(1, 3, 0));
    }

    [Fact]
    public void Stairs_ClimbOneStepPerTread()
    {
        var g = new VoxelGrid(6, 6, 6);
        Stamps.Stairs(g, Int3.Zero, new Int3(4, 4, 4), Dir.PosX, 1, S);
        Assert.Equal((1 + 2 + 3 + 4) * 4, g.SolidCount);
        for (int x = 0; x < 4; x++)
        {
            Assert.Equal(S, g.Get(x, x, 0));
            Assert.Equal(0, g.Get(x, x + 1, 0));
        }
        var tall = new VoxelGrid(8, 8, 8);
        Stamps.Stairs(tall, Int3.Zero, new Int3(4, 8, 2), Dir.PosX, 2, S);      // 4 steps of height 2
        Assert.Equal(S, tall.Get(0, 1, 0));
        Assert.Equal(0, tall.Get(0, 2, 0));
        Assert.Equal(S, tall.Get(3, 7, 1));
        Assert.Equal(2 * (2 + 4 + 6 + 8), tall.SolidCount);
    }

    [Fact]
    public void Pipe_SolidRodAndHollowTube()
    {
        var g = new VoxelGrid(12, 12, 12);
        Stamps.Pipe(g, new Vector3(1.5f, 6, 6), new Vector3(10.5f, 6, 6), 2f, 0f, S);
        Assert.True(g.SolidCount > 9 * 8);
        Assert.Equal(S, g.Get(5, 5, 5));
        Assert.Equal(0, g.Get(5, 9, 5));

        var tube = new VoxelGrid(12, 12, 12);
        Stamps.Pipe(tube, new Vector3(1.5f, 6, 6), new Vector3(10.5f, 6, 6), 3f, 2f, S);
        Assert.Equal(0, tube.Get(5, 5, 5));       // bore (distance ~0.7 from the axis)
        Assert.True(tube.SolidCount > 0);
        Assert.Equal(S, tube.Get(5, 8, 5));       // wall: distance ~2.1 to 3 from the axis
        Assert.Equal(0, g.Get(0, 0, 0));
        var none = new VoxelGrid(4, 4, 4);
        Stamps.Pipe(none, Vector3.Zero, Vector3.One, 0f, 0f, S);
        Assert.Equal(0, none.SolidCount);
    }

    [Fact]
    public void Arch_CutsASymmetricOpeningThroughTheBox()
    {
        var g = new VoxelGrid(8, 8, 3);
        Stamps.Arch(g, Int3.Zero, new Int3(8, 8, 3), Axis.Z, 0, S);
        Assert.True(g.SolidCount > 0 && g.SolidCount < 8 * 8 * 3);
        for (int z = 0; z < 3; z++)
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                {
                    Assert.Equal(g.Get(x, y, z), g.Get(7 - x, y, z));      // mirror symmetry
                    Assert.Equal(g.Get(x, y, 0), g.Get(x, y, z));          // the opening runs through the whole depth
                }
        Assert.Equal(0, g.Get(0, 0, 1));          // the opening spans the full width at the bottom
        Assert.Equal(0, g.Get(3, 7, 1));          // and reaches the top at the centre
        Assert.Equal(S, g.Get(0, 7, 1));          // corners above the arch stay solid
        // an opening only ever gets narrower going up
        for (int y = 1; y < 8; y++)
            for (int x = 0; x < 8; x++)
                if (g.Get(x, y - 1, 1) != 0) Assert.NotEqual(0, g.Get(x, y, 1));
    }

    [Fact]
    public void Replace_ChangesOnlyTheMatchingMaterial()
    {
        var g = new VoxelGrid(6, 6, 6);
        Stamps.Box(g, Int3.Zero, new Int3(6, 3, 6), S);
        Stamps.Box(g, new Int3(0, 3, 0), new Int3(6, 6, 6), TestData.Brick);
        Stamps.Replace(g, new Int3(0, 0, 0), new Int3(3, 6, 6), S, TestData.Metal);
        Assert.Equal(3 * 3 * 6, TestData.CountId(g, TestData.Metal));
        Assert.Equal(3 * 3 * 6, TestData.CountId(g, S));
        Assert.Equal(6 * 3 * 6, TestData.CountId(g, TestData.Brick));

        Stamps.Replace(g, Int3.Zero, new Int3(6, 6, 6), TestData.Brick, 0);
        Assert.Equal(0, TestData.CountId(g, TestData.Brick));

        Stamps.Replace(g, Int3.Zero, new Int3(6, 6, 6), 0, TestData.Zero);   // fill empty space only
        Assert.Equal(6 * 6 * 6 - 3 * 3 * 6 * 2, TestData.CountId(g, TestData.Zero));
        Assert.Equal(216, g.SolidCount);
    }

    [Fact]
    public void Replace_OnAVolume_SkipsUniformChunksAndMatchesTheGridResult()
    {
        var v = new VoxelVolume(new Int3(2, 1, 1));
        Stamps.Box(v, Int3.Zero, new Int3(32, 32, 32), S);
        Stamps.Box(v, new Int3(32, 0, 0), new Int3(64, 32, 32), TestData.Brick);
        Stamps.Replace(v, Int3.Zero, new Int3(64, 32, 32), S, TestData.Metal);
        Assert.True(v.IsChunkUniform(new Int3(1, 0, 0), out byte b));
        Assert.Equal(TestData.Brick, b);
        Assert.Equal(TestData.Metal, v.Get(0, 0, 0));
        Assert.Equal(TestData.Metal, v.Get(31, 31, 31));
        Stamps.Replace(v, Int3.Zero, new Int3(64, 32, 32), 0, 9);   // nothing empty: no change
        Assert.Equal(0, TestData.CountId(v, 9));
        Stamps.Replace(v, Int3.Zero, new Int3(64, 32, 32), TestData.Metal, TestData.Metal);   // from == to
        Assert.Equal(32768, TestData.CountId(v, TestData.Metal));
    }

    [Fact]
    public void Blit_CopiesAGridAndSkipsEmptyVoxelsUnlessAsked()
    {
        var src = new VoxelGrid(3, 2, 2);
        src.Set(0, 0, 0, 5);
        src.Set(2, 1, 1, 6);
        var dst = new VoxelGrid(10, 10, 10);
        dst.Set(4, 3, 3, 9);
        Stamps.Blit(dst, new Int3(3, 2, 2), src);
        Assert.Equal(5, dst.Get(3, 2, 2));
        Assert.Equal(6, dst.Get(5, 3, 3));
        Assert.Equal(9, dst.Get(4, 3, 3));                  // empty source voxel did not overwrite
        Stamps.Blit(dst, new Int3(3, 2, 2), src, 0, true);
        Assert.Equal(0, dst.Get(4, 3, 3));                  // copyEmpty clears it
    }

    [Fact]
    public void Blit_QuarterTurnsRotateAboutY_AndFourTurnsAreTheIdentity()
    {
        var src = TestData.Random(3, 2, 2, 12, 0.6);
        // documented: x' = z, z' = sx - 1 - x for one turn; the result is 2 wide (x) and 3 deep (z)
        var turned = new VoxelGrid(4, 2, 4);
        Stamps.Blit(turned, Int3.Zero, src, 1);
        for (int z = 0; z < 2; z++)
            for (int y = 0; y < 2; y++)
                for (int x = 0; x < 3; x++)
                    if (src.Get(x, y, z) != 0)
                        Assert.Equal(src.Get(x, y, z), turned.Get(z, y, 3 - 1 - x));
        Assert.Equal(src.SolidCount, turned.SolidCount);
        Assert.Equal(0, turned.Get(2, 0, 0) + turned.Get(3, 0, 0));   // footprint is only 2 x 3

        var four = new VoxelGrid(3, 2, 2);
        Stamps.Blit(four, Int3.Zero, src, 4);
        Assert.True(four.Data.SequenceEqual(src.Data));
        var minusOne = new VoxelGrid(4, 2, 4);
        var three = new VoxelGrid(4, 2, 4);
        Stamps.Blit(minusOne, Int3.Zero, src, -1);
        Stamps.Blit(three, Int3.Zero, src, 3);
        Assert.True(minusOne.Data.SequenceEqual(three.Data));
    }

    [Fact]
    public void Blit_ClipsAtTheTargetEdge()
    {
        var src = TestData.Solid(4, 4, 4);
        var dst = new VoxelGrid(5, 5, 5);
        Stamps.Blit(dst, new Int3(3, 3, 3), src);
        Assert.Equal(8, dst.SolidCount);
        Stamps.Blit(dst, new Int3(-10, -10, -10), src);
        Assert.Equal(8, dst.SolidCount);
    }

    [Fact]
    public void Stamps_AreDeterministic()
    {
        VoxelGrid Make()
        {
            var g = new VoxelGrid(24, 24, 24);
            Stamps.Sphere(g, new Vector3(12, 12, 12), 8f, S);
            Stamps.Cylinder(g, new Vector3(12, 0, 12), 3f, 24, Axis.Y, 0);
            Stamps.Pipe(g, new Vector3(2, 2, 2), new Vector3(20, 15, 9), 1.5f, 0.5f, TestData.Brick);
            return g;
        }
        Assert.True(Make().Data.SequenceEqual(Make().Data));
    }
}
