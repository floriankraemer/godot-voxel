namespace VoxelKit;

/// <summary>
/// Surface detail passes that turn flat stamped boxes into brickwork, panelled metal, chipped concrete and so on.
///
/// Rules shared by every pass:
/// - Units are voxels. The pass works inside the box [min, maxExclusive) and never writes outside it.
/// - <c>target</c> selects which voxels the pass may change: only voxels whose id equals it. 0 means "any solid voxel".
/// - Only <see cref="Weather"/> removes voxels and only <see cref="Rubble"/> adds voxels. All other passes swap one
///   solid id for another, so they never change what is walkable.
/// - Writes are raw and ignore hardness. Do not run a pass that could swap an indestructible material for a
///   destructible one over bedrock or boundary walls; decorate those with indestructible shades only.
/// - Deterministic for a given seed, independent of call order elsewhere.
/// - A "surface voxel" is a solid voxel with at least one empty 6-neighbour.
/// </summary>
public static class Detail
{
    private static int Mod(int a, int m) { int r = a % m; return r < 0 ? r + m : r; }
    private static int FloorDiv(int a, int m) { int q = a / m; return (a % m != 0 && ((a < 0) != (m < 0))) ? q - 1 : q; }
    private static float Smooth(float a, float b, float x)
    {
        float t = Math.Clamp((x - a) / (b - a), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>Bit 1 = empty neighbour on X, 2 = on Y, 4 = on Z.</summary>
    private static int Exposure(IVoxelAccess t, int x, int y, int z)
    {
        int f = 0;
        if (Open(t, x - 1, y, z) || Open(t, x + 1, y, z)) f |= 1;
        if (Open(t, x, y - 1, z) || Open(t, x, y + 1, z)) f |= 2;
        if (Open(t, x, y, z - 1) || Open(t, x, y, z + 1)) f |= 4;
        return f;
    }

    /// <summary>True for an empty in-bounds cell. Outside the volume counts as solid, so world-boundary edges are never chipped or seamed.</summary>
    private static bool Open(IVoxelAccess t, int x, int y, int z)
    {
        var s = t.Size;
        if (x < 0 || y < 0 || z < 0 || x >= s.X || y >= s.Y || z >= s.Z) return false;
        return t.Get(x, y, z) == 0;
    }

    /// <summary>2D coordinates of a surface voxel on its face: walls use (run, height), floors and ceilings use (x, z).
    /// The wall run is x + z, which equals the horizontal position on either wall orientation.</summary>
    private static bool FaceCoords(IVoxelAccess t, int x, int y, int z, out int a, out int b)
    {
        int f = Exposure(t, x, y, z);
        a = b = 0;
        if (f == 0) return false;
        if ((f & 5) != 0) { a = x + z; b = y; }
        else { a = x; b = z; }
        return true;
    }

    /// <summary>True when the wall at this voxel runs along X (its thickness is along Z). Decided from the nearest
    /// empty cell on each horizontal axis; ties fall back to the dominant extent of the pass box.</summary>
    private static bool RunAlongX(IVoxelAccess t, int x, int y, int z, bool dominantX)
    {
        int dx = OpenDistance(t, x, y, z, 1, 0), dz = OpenDistance(t, x, y, z, 0, 1);
        if (dx < dz) return false; // thin along X: wall runs along Z
        if (dz < dx) return true;
        return dominantX;
    }

    private static int OpenDistance(IVoxelAccess t, int x, int y, int z, int sx, int sz)
    {
        for (int d = 1; d <= 6; d++)
            if (t.Get(x - sx * d, y, z - sz * d) == 0 || t.Get(x + sx * d, y, z + sz * d) == 0) return d;
        return 7;
    }

    private static bool Matches(byte id, byte target) => target == 0 ? id != 0 : id == target;

    /// <summary>
    /// Running-bond brickwork on target voxels. Bricks are <paramref name="brickLength"/> long (along the wall's
    /// horizontal run) and <paramref name="brickHeight"/> high including a 1-voxel joint; every other course is offset
    /// by half a brick. Joint voxels become <paramref name="mortar"/>; each brick gets one id from
    /// <paramref name="brickShades"/>, chosen by hash. The pattern is evaluated in 3D from the voxel position, so it
    /// is continuous around corners and through the wall's thickness (a carved wall shows bricks inside).
    /// </summary>
    public static void Bricks(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte target, ReadOnlySpan<byte> brickShades, byte mortar,
        int brickLength, int brickHeight, int seed)
    {
        if (!Stamps.Clip(t, ref min, ref maxExclusive)) return;
        if (brickLength < 2) brickLength = 2;
        if (brickHeight < 2) brickHeight = 2;
        int shift = (int)(Noise.Hash(1, 2, 3, seed) % (uint)brickLength);
        int half = brickLength / 2;
        bool domX = (maxExclusive.X - min.X) >= (maxExclusive.Z - min.Z);
        var tiles = new Tiles(t, min, maxExclusive, target);
        while (tiles.Next(out var lo, out var hi))
            for (int z = lo.Z; z < hi.Z; z++)
                for (int y = lo.Y; y < hi.Y; y++)
                {
                    int course = FloorDiv(y, brickHeight);
                    bool hJoint = Mod(y, brickHeight) == brickHeight - 1;
                    int off = (course & 1) != 0 ? half : 0;
                    for (int x = lo.X; x < hi.X; x++)
                    {
                        if (!Matches(t.Get(x, y, z), target)) continue;
                        int u = (RunAlongX(t, x, y, z, domX) ? x : z) + shift + off;
                        byte id;
                        if (hJoint || Mod(u, brickLength) == brickLength - 1) id = mortar;
                        else if (brickShades.Length == 0) continue;
                        else
                        {
                            uint h = Noise.Hash(FloorDiv(u, brickLength), course, 7, seed);
                            id = brickShades[(int)(h % (uint)brickShades.Length)];
                        }
                        t.Set(x, y, z, id);
                    }
                }
    }

    /// <summary>
    /// Panel joints on the surface voxels of target material: a 1-voxel line of <paramref name="seam"/> every
    /// <paramref name="panelWidth"/> voxels horizontally and every <paramref name="panelHeight"/> voxels vertically
    /// (on floors and ceilings the grid uses width on X and height on Z). The seed shifts the grid origin.
    /// </summary>
    public static void PanelSeams(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte target, byte seam, int panelWidth, int panelHeight, int seed)
    {
        if (!Stamps.Clip(t, ref min, ref maxExclusive)) return;
        if (panelWidth < 2) panelWidth = 2;
        if (panelHeight < 2) panelHeight = 2;
        int ox = (int)(Noise.Hash(11, 0, 0, seed) % (uint)panelWidth);
        int oy = (int)(Noise.Hash(0, 13, 0, seed) % (uint)panelHeight);
        var changes = new List<Int3>();
        var tiles = new Tiles(t, min, maxExclusive, target);
        while (tiles.Next(out var lo, out var hi))
            for (int z = lo.Z; z < hi.Z; z++)
                for (int y = lo.Y; y < hi.Y; y++)
                    for (int x = lo.X; x < hi.X; x++)
                    {
                        if (!Matches(t.Get(x, y, z), target)) continue;
                        if (!FaceCoords(t, x, y, z, out int a, out int b)) continue;
                        if (Mod(a + ox, panelWidth) == 0 || Mod(b + oy, panelHeight) == 0) changes.Add(new Int3(x, y, z));
                    }
        for (int i = 0; i < changes.Count; i++) t.Set(changes[i].X, changes[i].Y, changes[i].Z, seam);
    }

    /// <summary>
    /// Rivet heads: single surface voxels of target material swapped to <paramref name="rivet"/>, on a grid with the
    /// given spacing, with a few dropped by hash. Rivets replace surface voxels; they do not protrude.
    /// </summary>
    public static void Rivets(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte target, byte rivet, int spacing, int seed)
    {
        if (!Stamps.Clip(t, ref min, ref maxExclusive)) return;
        if (spacing < 2) spacing = 2;
        int ox = (int)(Noise.Hash(21, 0, 0, seed) % (uint)spacing);
        int oy = (int)(Noise.Hash(0, 23, 0, seed) % (uint)spacing);
        var changes = new List<Int3>();
        var tiles = new Tiles(t, min, maxExclusive, target);
        while (tiles.Next(out var lo, out var hi))
            for (int z = lo.Z; z < hi.Z; z++)
                for (int y = lo.Y; y < hi.Y; y++)
                    for (int x = lo.X; x < hi.X; x++)
                    {
                        if (!Matches(t.Get(x, y, z), target)) continue;
                        // cheap grid test first: only the few grid candidates pay for the neighbour lookups
                        int a0 = (x + z + ox), b0 = (y + oy), a1 = (x + ox), b1 = (z + oy);
                        bool wallGrid = Mod(a0, spacing) == 0 && Mod(b0, spacing) == 0;
                        bool flatGrid = Mod(a1, spacing) == 0 && Mod(b1, spacing) == 0;
                        if (!wallGrid && !flatGrid) continue;
                        int f = Exposure(t, x, y, z);
                        if (f == 0) continue;
                        bool onWall = (f & 5) != 0;
                        if (onWall ? !wallGrid : !flatGrid) continue;
                        if (Noise.Hash01(x, y, z, seed + 31) < 0.12f) continue;
                        changes.Add(new Int3(x, y, z));
                    }
        for (int i = 0; i < changes.Count; i++) t.Set(changes[i].X, changes[i].Y, changes[i].Z, rivet);
    }

    /// <summary>
    /// Chips convex edges and corners: a target surface voxel with empty neighbours on at least two different axes is
    /// removed with probability <paramref name="amount"/> (0 to 1), clustered by noise so damage comes in patches.
    /// Flat faces and concave corners are never touched, so walls do not get holes.
    /// </summary>
    public static void Weather(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte target, float amount, int seed)
    {
        if (amount <= 0f || !Stamps.Clip(t, ref min, ref maxExclusive)) return;
        var removals = new List<Int3>();
        var tiles = new Tiles(t, min, maxExclusive, target);
        while (tiles.Next(out var lo, out var hi))
            for (int z = lo.Z; z < hi.Z; z++)
                for (int y = lo.Y; y < hi.Y; y++)
                    for (int x = lo.X; x < hi.X; x++)
                    {
                        if (!Matches(t.Get(x, y, z), target)) continue;
                        int f = Exposure(t, x, y, z);
                        if (f == 0 || f == 1 || f == 2 || f == 4) continue; // needs two or more axes
                        // patchy damage: noise gives a local multiplier averaging about 1
                        float patch = Smooth(0.30f, 0.70f, Noise.Fbm(x * 0.2f, y * 0.2f, z * 0.2f, 2, seed)) * 2f;
                        if (Noise.Hash01(x, y, z, seed + 77) < amount * patch) removals.Add(new Int3(x, y, z));
                    }
        for (int i = 0; i < removals.Count; i++) t.Set(removals[i].X, removals[i].Y, removals[i].Z, 0);
    }

    /// <summary>
    /// Dirt and colour variation along a shade ramp. <paramref name="ramp"/> lists material ids of one family from
    /// lightest to darkest (for example a family of brick shades). A voxel whose id is <c>ramp[i]</c> moves 0 to
    /// <paramref name="maxSteps"/> places towards the dark end, by smooth noise of wavelength
    /// <paramref name="noiseScale"/> voxels; <paramref name="coverage"/> (0 to 1) is the fraction of voxels that
    /// change at all. Works through the full thickness, not only the surface.
    /// </summary>
    public static void Grime(IVoxelAccess t, Int3 min, Int3 maxExclusive, ReadOnlySpan<byte> ramp, float coverage, float noiseScale, int maxSteps, int seed)
    {
        if (ramp.Length < 2 || coverage <= 0f || maxSteps < 1 || !Stamps.Clip(t, ref min, ref maxExclusive)) return;
        if (coverage > 1f) coverage = 1f;
        if (noiseScale < 1f) noiseScale = 1f;
        Span<sbyte> index = stackalloc sbyte[256];
        index.Fill(-1);
        for (int i = 0; i < ramp.Length; i++) if (index[ramp[i]] < 0) index[ramp[i]] = (sbyte)i;
        float inv = 1f / noiseScale;
        float invY = inv * 0.4f; // stretched vertically so dirt runs in streaks down the wall
        float threshold = 1f - coverage;
        int last = ramp.Length - 1;
        var tiles = new Tiles(t, min, maxExclusive, 0);
        while (tiles.Next(out var lo, out var hi))
            for (int z = lo.Z; z < hi.Z; z++)
                for (int y = lo.Y; y < hi.Y; y++)
                    for (int x = lo.X; x < hi.X; x++)
                    {
                        byte id = t.Get(x, y, z);
                        if (id == 0) continue;
                        int idx = index[id];
                        if (idx < 0 || idx == last) continue;
                        // roughly uniform [0,1] from smooth noise, plus a little grain so patch edges are not clean
                        float n = Smooth(0.2f, 0.8f, Noise.Fbm(x * inv, y * invY, z * inv, 2, seed));
                        n += (Noise.Hash01(x, y, z, seed + 5) - 0.5f) * 0.12f;
                        if (n < threshold) continue;
                        float k = coverage > 0f ? (n - threshold) / coverage : 1f;
                        int steps = 1 + (int)(Math.Clamp(k, 0f, 0.999f) * maxSteps);
                        if (steps > maxSteps) steps = maxSteps;
                        int ni = Math.Min(last, idx + steps);
                        t.Set(x, y, z, ramp[ni]);
                    }
    }

    /// <summary>
    /// Scatters loose rubble: on empty cells that sit directly on a solid voxel, piles 1 to <paramref name="maxPile"/>
    /// voxels high and wide, using ids from <paramref name="materials"/> by hash. <paramref name="density"/> (0 to 1)
    /// is the fraction of floor cells that start a pile. Never fills a cell that is already solid.
    /// </summary>
    public static void Rubble(IVoxelAccess t, Int3 min, Int3 maxExclusive, ReadOnlySpan<byte> materials, float density, int maxPile, int seed)
    {
        if (materials.Length == 0 || density <= 0f || maxPile < 1 || !Stamps.Clip(t, ref min, ref maxExclusive)) return;
        // Pass 1: choose pile starts from the untouched state so piles never start on other piles.
        var starts = new List<Int3>();
        for (int z = min.Z; z < maxExclusive.Z; z++)
            for (int y = min.Y; y < maxExclusive.Y; y++)
                for (int x = min.X; x < maxExclusive.X; x++)
                {
                    if (Noise.Hash01(x, y, z, seed + 101) >= density) continue;
                    if (t.Get(x, y, z) == 0 && t.Get(x, y - 1, z) != 0) starts.Add(new Int3(x, y, z));
                }
        // Pass 2: build the piles.
        for (int s = 0; s < starts.Count; s++)
        {
            var c = starts[s];
            int h = 1 + (int)(Noise.Hash(c.X, c.Y, c.Z, seed + 103) % (uint)maxPile);
            int reach = h; // base radius equals peak height plus a little
            for (int dz = -reach; dz <= reach; dz++)
                for (int dx = -reach; dx <= reach; dx++)
                {
                    int px = c.X + dx, pz = c.Z + dz;
                    if (px < min.X || px >= maxExclusive.X || pz < min.Z || pz >= maxExclusive.Z) continue;
                    float dist = MathF.Sqrt(dx * dx + dz * dz);
                    float jitter = Noise.Hash01(px, c.Y, pz, seed + 107) * 0.8f - 0.4f;
                    int colH = (int)MathF.Round(h + 0.4f - dist * 0.85f + jitter);
                    if (colH < 1) continue;
                    // find the ground of this column near the start height
                    int gy = c.Y;
                    if (t.Get(px, gy, pz) != 0)
                    {
                        int up = 0;
                        while (up < 2 && t.Get(px, gy, pz) != 0) { gy++; up++; }
                        if (t.Get(px, gy, pz) != 0) continue;
                    }
                    else
                    {
                        int down = 0;
                        while (down < 2 && t.Get(px, gy - 1, pz) == 0) { gy--; down++; }
                        if (t.Get(px, gy - 1, pz) == 0) continue;
                    }
                    for (int i = 0; i < colH; i++)
                    {
                        int py = gy + i;
                        if (py < min.Y || py >= maxExclusive.Y) break;
                        if (t.Get(px, py, pz) != 0) break;
                        uint hh = Noise.Hash(px, py, pz, seed + 109);
                        t.Set(px, py, pz, materials[(int)(hh % (uint)materials.Length)]);
                    }
                }
        }
    }
}
