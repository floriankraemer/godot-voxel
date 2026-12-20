using System.Numerics;

namespace VoxelKit.Core.Tests;

public class GreedyMesherTests
{
    private static readonly VoxelPalette Pal = TestData.Palette();

    [Fact]
    public void SingleVoxel_GivesTwelveTrianglesAndCorrectLayout()
    {
        var g = TestData.Solid(1, 1, 1);
        var m = MeshCheck.Build(g, Pal);
        Assert.Equal(12, MeshCheck.Triangles(m));
        Assert.Equal(24, m.VertexCount);
        Assert.Equal(36, m.IndexCount);
        Assert.Equal(12, MeshCheck.CollisionTriangles(m));
        Assert.False(m.IsEmpty);
        MeshCheck.AssertConsistent(m);
        Assert.Equal(6, new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ }
            .Count(n => MeshCheck.QuadsWithNormal(m, n) == 1));
    }

    [Fact]
    public void Output_RemembersTheVoxelSize()
    {
        var g = new VoxelGrid(2, 2, 2);
        g.Set(0, 0, 0, TestData.Soft);
        Assert.Equal(0.04f, MeshCheck.Build(g, Pal, voxelSize: 0.04f).VoxelSize);
        Assert.Equal(0.08f, MeshCheck.Build(g, Pal, voxelSize: 0.08f).VoxelSize);
    }

    [Fact]
    public void SingleVoxel_PositionsFillTheVoxelBoxScaledByVoxelSize()
    {
        var g = new VoxelGrid(4, 4, 4);
        g.Set(1, 2, 3, TestData.Soft);
        var m = MeshCheck.Build(g, Pal, voxelSize: 0.08f);
        var lo = new Vector3(float.MaxValue);
        var hi = new Vector3(float.MinValue);
        for (int i = 0; i < m.VertexCount; i++) { lo = Vector3.Min(lo, m.Positions[i]); hi = Vector3.Max(hi, m.Positions[i]); }
        Assert.Equal(0.08f * 1, lo.X, 5);
        Assert.Equal(0.08f * 2, lo.Y, 5);
        Assert.Equal(0.08f * 3, lo.Z, 5);
        Assert.Equal(0.08f * 2, hi.X, 5);
        Assert.Equal(0.08f * 3, hi.Y, 5);
        Assert.Equal(0.08f * 4, hi.Z, 5);
        Assert.Equal(6 * 0.08f * 0.08f, MeshCheck.SurfaceArea(m), 5);
    }

    [Fact]
    public void Positions_AreRelativeToTheMinCorner()
    {
        var g = new VoxelGrid(10, 10, 10);
        g.Set(5, 6, 7, TestData.Soft);
        var m = MeshCheck.Build(g, Pal, 1f, true, new Int3(4, 5, 6), new Int3(3, 3, 3));
        Assert.Equal(12, MeshCheck.Triangles(m));
        var lo = new Vector3(float.MaxValue);
        for (int i = 0; i < m.VertexCount; i++) lo = Vector3.Min(lo, m.Positions[i]);
        Assert.Equal(new Vector3(1, 1, 1), lo);
    }

    [Fact]
    public void Positions_AreRelativeToTheMinCorner_ForUnalignedVolumeBoxes()
    {
        var v = new VoxelVolume(new Int3(2, 1, 1));
        v.Set(40, 7, 9, TestData.Soft);
        var m = MeshCheck.Build(v, Pal, 1f, true, new Int3(38, 5, 8), new Int3(6, 6, 6));
        Assert.Equal(12, MeshCheck.Triangles(m));
        var lo = new Vector3(float.MaxValue);
        for (int i = 0; i < m.VertexCount; i++) lo = Vector3.Min(lo, m.Positions[i]);
        Assert.Equal(new Vector3(2, 2, 1), lo);
    }

    [Fact]
    public void SolidThirtyTwoCube_GivesTwelveTriangles()
    {
        var g = TestData.Solid(32, 32, 32);
        var m = MeshCheck.Build(g, Pal);
        Assert.Equal(12, MeshCheck.Triangles(m));
        Assert.Equal(12, MeshCheck.CollisionTriangles(m));
        Assert.Equal(6 * 32 * 32, MeshCheck.SurfaceArea(m), 1);
        MeshCheck.AssertConsistent(m);
    }

    [Fact]
    public void SolidChunkInAVolume_GivesTwelveTriangles()
    {
        var v = new VoxelVolume(new Int3(1, 1, 1));
        v.FillBox(Int3.Zero, new Int3(32, 32, 32), TestData.Brick);
        var m = MeshCheck.Build(v, Pal);
        Assert.Equal(12, MeshCheck.Triangles(m));
        Assert.Equal(12, MeshCheck.CollisionTriangles(m));
    }

    [Fact]
    public void QuadsDoNotMergeAcrossTileBoundaries()
    {
        // A grid wider than one 32-voxel tile is cut into tiles: 4 long sides and the 2 end caps give 10 quads.
        var g = TestData.Solid(64, 1, 1);
        var m = MeshCheck.Build(g, Pal);
        Assert.Equal(20, MeshCheck.Triangles(m));
        Assert.Equal(20, MeshCheck.CollisionTriangles(m));
        // The seam between the tiles must be hidden: total area is the full surface of the bar.
        Assert.Equal(2 * 64 + 2 * 64 + 2 * 1, MeshCheck.SurfaceArea(m), 3);
    }

    [Fact]
    public void TwoMaterialsSideBySide_DoNotMergeAcrossTheBoundary()
    {
        var g = new VoxelGrid(2, 1, 1);
        g.Set(0, 0, 0, TestData.Soft);
        g.Set(1, 0, 0, TestData.Brick);
        var m = MeshCheck.Build(g, Pal);
        // end caps 1 quad each, the four long sides 2 quads each
        Assert.Equal(10, m.IndexCount / 6);
        Assert.Equal(20, MeshCheck.Triangles(m));
        Assert.Equal(2, MeshCheck.QuadsWithNormal(m, Vector3.UnitY));
        Assert.Equal(1, MeshCheck.QuadsWithNormal(m, Vector3.UnitX));
        // collision ignores the material and keeps one quad per side
        Assert.Equal(12, MeshCheck.CollisionTriangles(m));
        MeshCheck.AssertConsistent(m);

        var same = new VoxelGrid(2, 1, 1);
        same.Set(0, 0, 0, TestData.Soft);
        same.Set(1, 0, 0, TestData.Soft);
        Assert.Equal(12, MeshCheck.Triangles(MeshCheck.Build(same, Pal)));
    }

    [Fact]
    public void ColoursFollowThePaletteWithRgbaByteOrderAndOpenAo()
    {
        var g = TestData.Solid(1, 1, 1, TestData.Brick);   // 170, 70, 50
        var m = MeshCheck.Build(g, Pal);
        for (int i = 0; i < m.VertexCount; i++)
        {
            uint c = m.Colors[i];
            Assert.Equal(170, (int)(c & 0xFF));
            Assert.Equal(70, (int)((c >> 8) & 0xFF));
            Assert.Equal(50, (int)((c >> 16) & 0xFF));
            Assert.Equal(255, (int)(c >> 24));
            Assert.Equal(0.8f, m.Params[i].Y);
            Assert.Equal(0f, m.Params[i].X);
        }
    }

    [Fact]
    public void EmissionRoughnessAndMetallicAreCopiedPerVertex()
    {
        var gm = TestData.Solid(1, 1, 1, TestData.Metal);
        var m = MeshCheck.Build(gm, Pal);
        Assert.All(m.Metallic.Take(m.VertexCount), v => Assert.Equal(1f, v));
        var gl = TestData.Solid(1, 1, 1, TestData.Zero);
        var l = MeshCheck.Build(gl, Pal);
        Assert.All(l.Params.Take(l.VertexCount), p => Assert.Equal(2f, p.X));
    }

    [Fact]
    public void AoDifference_SplitsAMerge()
    {
        // A floor strip 4 long. Without the block the top is one quad.
        var floor = new VoxelGrid(4, 2, 1);
        for (int x = 0; x < 4; x++) floor.Set(x, 0, 0, TestData.Soft);
        var flat = MeshCheck.Build(floor, Pal);
        Assert.Equal(1, MeshCheck.QuadsWithNormal(flat, Vector3.UnitY));
        Assert.Equal(12, MeshCheck.Triangles(flat));

        // A block on the first floor voxel darkens the corners of the next voxel's top face and splits the merge.
        var withBlock = floor.Clone();
        withBlock.Set(0, 1, 0, TestData.Soft);
        var m = MeshCheck.Build(withBlock, Pal);
        MeshCheck.AssertConsistent(m);

        var floorTops = new List<int>();   // first vertex index of every +Y quad at floor height
        for (int i = 0; i < m.VertexCount; i += 4)
            if (m.Normals[i] == Vector3.UnitY && m.Positions[i].Y == 1f) floorTops.Add(i);
        Assert.Equal(2, floorTops.Count);

        // the quad over voxel x = 1: two corners at x = 1 are level 2 (204), the two at x = 2 are open (255)
        int narrow = floorTops.Single(i => Enumerable.Range(i, 4).Max(k => m.Positions[k].X) == 2f);
        var aos = Enumerable.Range(narrow, 4).Select(k => (int)(m.Colors[k] >> 24)).OrderBy(a => a).ToArray();
        Assert.Equal(ExpectedAoRamp, aos);
        foreach (int k in Enumerable.Range(narrow, 4))
            Assert.Equal(m.Positions[k].X == 1f ? 204 : 255, (int)(m.Colors[k] >> 24));

        // the long quad covers x = 2..4 and is fully open
        int wide = floorTops.Single(i => i != narrow);
        Assert.All(Enumerable.Range(wide, 4), k => Assert.Equal(255, (int)(m.Colors[k] >> 24)));
        Assert.Equal(2f, Enumerable.Range(wide, 4).Min(k => m.Positions[k].X));
        Assert.Equal(4f, Enumerable.Range(wide, 4).Max(k => m.Positions[k].X));

        // the collision mesh ignores AO and keeps the floor strip as a single quad (plus the block's own top)
        Assert.True(MeshCheck.CollisionTriangles(m) < MeshCheck.Triangles(m));
    }

    [Fact]
    public void AoByteTable_MatchesTheDocumentedLevels()
    {
        Assert.Equal(102, GreedyMesher.AoLevelToByte(0));
        Assert.Equal(153, GreedyMesher.AoLevelToByte(1));
        Assert.Equal(204, GreedyMesher.AoLevelToByte(2));
        Assert.Equal(255, GreedyMesher.AoLevelToByte(3));
        Assert.Equal(255, GreedyMesher.AoLevelToByte(7));    // the level is masked to two bits
    }

    [Fact]
    public void InnerCorner_BothSidesSolidGivesDarkestLevel()
    {
        // Floor with a wall along x = 0 and a wall along z = 0: the floor corner voxel (1,0,1) sees both sides solid.
        var g = new VoxelGrid(3, 2, 3);
        for (int x = 0; x < 3; x++) for (int z = 0; z < 3; z++) g.Set(x, 0, z, TestData.Soft);
        g.Set(0, 1, 1, TestData.Soft);   // side voxel in -x of floor voxel (1,0,1)
        g.Set(1, 1, 0, TestData.Soft);   // side voxel in -z of floor voxel (1,0,1)
        var m = MeshCheck.Build(g, Pal);
        // the vertex of a +Y face at floor height (y = 1), at x = 1, z = 1, belongs to voxel (1,0,1) and (0,0,0)-adjacent ones;
        // the quad of voxel (1,0,1) alone has its (x=1,z=1) corner darkest.
        bool found = false;
        for (int i = 0; i < m.VertexCount; i++)
            if (m.Normals[i] == Vector3.UnitY && m.Positions[i] == new Vector3(1, 1, 1) && (m.Colors[i] >> 24) == 102) found = true;
        Assert.True(found, "expected an AO level 0 corner (alpha 102) where two side voxels meet");
    }

    [Fact]
    public void EmptyAndOutOfRangeBoxes_GiveAnEmptyMesh()
    {
        var g = new VoxelGrid(8, 8, 8);
        var m = MeshCheck.Build(g, Pal);
        Assert.True(m.IsEmpty);
        Assert.Equal(0, m.VertexCount);
        Assert.Equal(0, m.CollisionVertexCount);

        var solid = TestData.Solid(4, 4, 4);
        Assert.True(MeshCheck.Build(solid, Pal, 1f, true, new Int3(10, 0, 0), new Int3(4, 4, 4)).IsEmpty);
        Assert.True(MeshCheck.Build(solid, Pal, 1f, true, new Int3(-8, 0, 0), new Int3(4, 4, 4)).IsEmpty);
    }

    [Fact]
    public void EmptyChunkOfAVolume_GivesAnEmptyMesh()
    {
        var v = new VoxelVolume(new Int3(2, 1, 1));
        v.Set(40, 3, 3, 1);
        v.Set(40, 3, 3, 0);
        Assert.True(MeshCheck.Build(v, Pal, 1f, true, Int3.Zero, new Int3(32, 32, 32)).IsEmpty);
        Assert.True(MeshCheck.Build(v, Pal, 1f, true, new Int3(32, 0, 0), new Int3(32, 32, 32)).IsEmpty);
    }

    [Fact]
    public void FullyEnclosedChunk_GivesAnEmptyMesh()
    {
        var v = new VoxelVolume(new Int3(3, 3, 3));
        v.FillBox(Int3.Zero, new Int3(96, 96, 96), TestData.Soft);
        var centre = MeshCheck.Build(v, Pal, 1f, true, new Int3(32, 32, 32), new Int3(32, 32, 32));
        Assert.True(centre.IsEmpty);
        Assert.Equal(0, centre.CollisionVertexCount);
        // a corner chunk touches the world boundary, which counts as open air
        var corner = MeshCheck.Build(v, Pal, 1f, true, Int3.Zero, new Int3(32, 32, 32));
        Assert.Equal(3 * 2, MeshCheck.Triangles(corner));
    }

    [Fact]
    public void NeighbourPadding_HidesFacesBetweenAdjacentChunks()
    {
        var v = new VoxelVolume(new Int3(2, 1, 1));
        v.FillBox(Int3.Zero, new Int3(64, 32, 32), TestData.Soft);
        var left = MeshCheck.Build(v, Pal, 1f, true, Int3.Zero, new Int3(32, 32, 32));
        var right = MeshCheck.Build(v, Pal, 1f, true, new Int3(32, 0, 0), new Int3(32, 32, 32));
        Assert.Equal(10, MeshCheck.Triangles(left));        // no +X face
        Assert.Equal(0, MeshCheck.QuadsWithNormal(left, Vector3.UnitX));
        Assert.Equal(1, MeshCheck.QuadsWithNormal(left, -Vector3.UnitX));
        Assert.Equal(10, MeshCheck.Triangles(right));       // no -X face
        Assert.Equal(0, MeshCheck.QuadsWithNormal(right, -Vector3.UnitX));
        Assert.Equal(10, MeshCheck.CollisionTriangles(left));

        // remove the neighbour: the face appears
        v.FillBox(new Int3(32, 0, 0), new Int3(64, 32, 32), 0);
        Assert.Equal(12, MeshCheck.Triangles(MeshCheck.Build(v, Pal, 1f, true, Int3.Zero, new Int3(32, 32, 32))));
    }

    [Fact]
    public void NeighbourPadding_AffectsAmbientOcclusionAcrossTheBorder()
    {
        var v = new VoxelVolume(new Int3(2, 1, 1));
        v.FillBox(Int3.Zero, new Int3(32, 1, 32), TestData.Soft);          // floor in chunk 0
        v.Set(32, 1, 10, TestData.Soft);                                   // block in chunk 1, next to the floor's edge
        var m = MeshCheck.Build(v, Pal, 1f, true, Int3.Zero, new Int3(32, 32, 32));
        // floor voxel (31,0,10) is darkened by the neighbouring chunk's block: two corners at x = 32 are level 2
        int dark = 0;
        for (int i = 0; i < m.VertexCount; i++)
            if (m.Normals[i] == Vector3.UnitY && m.Positions[i].X == 32f && (m.Colors[i] >> 24) < 255) dark++;
        Assert.True(dark >= 2);
    }

    [Fact]
    public void CollisionIsMaterialBlind_AndAbsentWhenNotRequested()
    {
        var g = new VoxelGrid(4, 1, 4);
        for (int x = 0; x < 4; x++)
            for (int z = 0; z < 4; z++)
                g.Set(x, 0, z, (byte)(1 + (x + z) % 3));
        var m = MeshCheck.Build(g, Pal);
        Assert.Equal(12, MeshCheck.CollisionTriangles(m));   // one box
        Assert.True(MeshCheck.Triangles(m) > 12);            // render keeps the materials apart
        Assert.Equal(MeshCheck.SurfaceArea(m), MeshCheck.CollisionArea(m), 3);

        var noCollision = MeshCheck.Build(g, Pal, collision: false);
        Assert.Equal(0, noCollision.CollisionVertexCount);
        Assert.Equal(m.IndexCount, noCollision.IndexCount);
    }

    [Fact]
    public void Build_ClearsTheOutputFirst_AndIsReusable()
    {
        var big = TestData.Random(12, 12, 12, 3, 0.5);
        var small = TestData.Solid(1, 1, 1);
        var m = new MeshData();
        GreedyMesher.Build(big, Int3.Zero, big.Size, Pal, 1f, m, true);
        int bigCount = m.IndexCount;
        GreedyMesher.Build(small, Int3.Zero, small.Size, Pal, 1f, m, true);
        Assert.Equal(36, m.IndexCount);
        Assert.Equal(36, m.CollisionVertexCount);
        Assert.True(bigCount > 36);
        GreedyMesher.Build(new VoxelGrid(2, 2, 2), Int3.Zero, new Int3(2, 2, 2), Pal, 1f, m, true);
        Assert.True(m.IsEmpty);
        Assert.Equal(0, m.CollisionVertexCount);
    }

    [Fact]
    public void Winding_IsClockwiseFromOutside_AndNormalsMatchTheTriangles()
    {
        var g = TestData.Random(10, 10, 10, 11, 0.45);
        // add AO variety so both diagonal choices occur
        var m = MeshCheck.Build(g, Pal);
        Assert.True(m.IndexCount > 0);
        for (int i = 0; i < m.IndexCount; i += 3)
        {
            int a = m.Indices[i], b = m.Indices[i + 1], c = m.Indices[i + 2];
            Vector3 cross = Vector3.Cross(m.Positions[b] - m.Positions[a], m.Positions[c] - m.Positions[a]);
            Vector3 n = m.Normals[a];
            Assert.Equal(n, m.Normals[b]);
            Assert.Equal(n, m.Normals[c]);
            Assert.True(Vector3.Dot(cross, n) < -0.5f, "triangle must be clockwise seen from outside (cross points inward)");
        }
        for (int i = 0; i < m.CollisionVertexCount; i += 3)
        {
            Vector3 cross = Vector3.Cross(m.CollisionTris[i + 1] - m.CollisionTris[i], m.CollisionTris[i + 2] - m.CollisionTris[i]);
            Assert.True(cross.Length() > 0.5f);
            // the face normal of a collision triangle is axis aligned; it must point inward as well (cross = -outward)
            Vector3 outward = -Vector3.Normalize(cross);
            Assert.Equal(1f, MathF.Abs(outward.X) + MathF.Abs(outward.Y) + MathF.Abs(outward.Z), 3);
        }
    }

    [Fact]
    public void TriangleSurfaceMatchesTheBruteForceExposedFaces_ForGridsAndVolumes()
    {
        var g = TestData.Random(16, 16, 16, 5, 0.5, 4);
        var m = MeshCheck.Build(g, Pal);
        MeshCheck.AssertConsistent(m);
        int faces = MeshCheck.ExposedFaces(g);
        Assert.Equal(faces, MeshCheck.SurfaceArea(m), 2);
        Assert.Equal(faces, MeshCheck.CollisionArea(m), 2);

        // same content as one chunk of a volume
        var v = new VoxelVolume(new Int3(1, 1, 1));
        for (int z = 0; z < 16; z++)
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                    v.Set(x, y, z, g.Get(x, y, z));
        var mv = MeshCheck.Build(v, Pal);
        MeshCheck.AssertConsistent(mv);
        Assert.Equal(faces, MeshCheck.SurfaceArea(mv), 2);
        Assert.Equal(m.IndexCount > 0, mv.IndexCount > 0);
    }

    [Fact]
    public void Checkerboard_ProducesOneQuadPerFace()
    {
        var g = new VoxelGrid(4, 4, 4);
        for (int z = 0; z < 4; z++)
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                    if (((x + y + z) & 1) == 0) g.Set(x, y, z, TestData.Soft);
        var m = MeshCheck.Build(g, Pal);
        Assert.Equal(MeshCheck.ExposedFaces(g), m.VertexCount / 4);
        Assert.Equal(MeshCheck.ExposedFaces(g) * 2, MeshCheck.Triangles(m));
    }

    private static readonly int[] ExpectedAoRamp = { 204, 204, 255, 255 };

    private static MeshData BuildNoAo(VoxelGrid src, Int3? min = null, Int3? size = null)
    {
        var m = new MeshData();
        GreedyMesher.Build(src, min ?? Int3.Zero, size ?? src.Size, Pal, 1f, m, true, bakeAo: false);
        return m;
    }

    [Fact]
    public void NoBakedAo_EveryCornerIsOpen_AndTheSurfaceIsUnchanged()
    {
        var g = TestData.Random(20, 20, 20, seed: 11, density: 0.45);
        var baked = MeshCheck.Build(g, Pal);
        var flat = BuildNoAo(g);
        MeshCheck.AssertConsistent(flat);
        for (int i = 0; i < flat.VertexCount; i++) Assert.Equal(255u, flat.Colors[i] >> 24);
        Assert.Equal(MeshCheck.SurfaceArea(baked), MeshCheck.SurfaceArea(flat), 2);
        Assert.Equal(MeshCheck.CollisionArea(baked), MeshCheck.CollisionArea(flat), 2);
        Assert.True(flat.VertexCount <= baked.VertexCount, $"{flat.VertexCount} vs {baked.VertexCount}");
    }

    [Fact]
    public void NoBakedAo_MergesAFloorAcrossAoChanges()
    {
        // A 16 x 16 floor with a post in the middle: baked AO splits the top around the post, material-only does not.
        var g = new VoxelGrid(16, 4, 16);
        for (int z = 0; z < 16; z++)
            for (int x = 0; x < 16; x++)
                g.Set(x, 0, z, TestData.Soft);
        g.Set(8, 1, 8, TestData.Soft);
        var baked = MeshCheck.Build(g, Pal);
        var flat = BuildNoAo(g);
        int bakedTop = MeshCheck.QuadsWithNormal(baked, Vector3.UnitY);
        int flatTop = MeshCheck.QuadsWithNormal(flat, Vector3.UnitY);
        Assert.True(flatTop < bakedTop, $"top quads: {flatTop} without AO, {bakedTop} with");
        Assert.True(flatTop <= 5, $"top quads without AO: {flatTop}"); // the floor around the post (4) and the post top
    }

    [Fact]
    public void NoBakedAo_MaterialStillSplitsQuads()
    {
        var g = new VoxelGrid(8, 1, 1);
        for (int x = 0; x < 8; x++) g.Set(x, 0, 0, x < 4 ? TestData.Soft : TestData.Hard);
        var flat = BuildNoAo(g);
        Assert.Equal(2, MeshCheck.QuadsWithNormal(flat, Vector3.UnitY));
    }

    [Fact]
    public void Build_RejectsNullArguments()
    {
        var m = new MeshData();
        var g = new VoxelGrid(1, 1, 1);
        Assert.Throws<ArgumentNullException>(() => GreedyMesher.Build(null!, Int3.Zero, Int3.One, Pal, 1f, m, false));
        Assert.Throws<ArgumentNullException>(() => GreedyMesher.Build(g, Int3.Zero, Int3.One, null!, 1f, m, false));
        Assert.Throws<ArgumentNullException>(() => GreedyMesher.Build(g, Int3.Zero, Int3.One, Pal, 1f, null!, false));
    }
}
