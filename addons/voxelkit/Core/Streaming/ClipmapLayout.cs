using System.Numerics;

namespace VoxelKit;

/// <summary>Shape of a <see cref="ClipmapLayout"/>.</summary>
public sealed class ClipmapOptions
{
    /// <summary>Number of levels, 1 to 24 (default 9). Level n has cells of 2^n voxels, so a chunk covers 32 * 2^n voxels.</summary>
    public int Levels { get; init; } = 9;
    /// <summary>Horizontal (X and Z) half extent of every level's box in chunks of that level. Even, at least 4 (default 8).</summary>
    public int RadiusH { get; init; } = 8;
    /// <summary>Vertical half extent in chunks of that level. Even, at least 4 (default 4: terrain is flat-ish).</summary>
    public int RadiusV { get; init; } = 4;
    /// <summary>Dead band in chunks of the level's own size: a level keeps its centre until the focus is further than this
    /// from it on an axis (default 1.5). Larger values recentre less often; the nesting rule can still force a recentre.</summary>
    public float HysteresisChunks { get; init; } = 1.5f;
}

/// <summary>
/// Concentric box rings ("clipmap") of level-of-detail chunks around a moving focus. Engine-independent, no allocation
/// after construction.
///
/// <para><b>Coordinates.</b> A chunk of level n has coordinates in units of 32 * 2^n voxels. Its children are the 8 chunks
/// of level n-1 at <c>2c .. 2c+1</c> (per axis), its parent the chunk of level n+1 at <c>floor(c / 2)</c>.</para>
///
/// <para><b>Footprint.</b> Level n has a box <c>[centre - R, centre + R)</c> per axis (R is <see cref="ClipmapOptions.RadiusH"/>
/// horizontally and <see cref="ClipmapOptions.RadiusV"/> vertically, in level-n chunks). Level n displays that box except its
/// <b>hole</b>: the footprint of level n-1 (in level-n units; level 0 has no hole). Centres are always even, so footprint
/// bounds are even and the hole's bounds are whole chunks of the coarser level: children tile their parents exactly.</para>
///
/// <para><b>Nesting rule (proves 2:1 balance).</b> A level may only be centred where the finer level's footprint, halved,
/// lies at least one chunk inside it on every side: <c>|c(n) - c(n-1)/2| &lt;= R/2 - 1</c> per axis. Then the level-n
/// shell around the hole is at least one chunk thick on every side, so a chunk of level n only ever touches levels
/// n-1, n and n+1 across a face (<see cref="FacesBalanced"/> checks it structurally, the tests check it for many
/// foci). <see cref="Recentre"/> establishes the rule bottom-up, so it holds after every call by construction.</para>
///
/// <para><b>Hysteresis.</b> <see cref="Recentre"/> moves a level only when the focus left its dead band, or when the
/// nesting rule demands it (a finer level moved far). It then snaps to the nearest valid even coordinate. Level 0 moves
/// every 2 chunks of travel at the earliest, level n every <c>2 * 2^n</c> level-0 chunks.</para>
/// </summary>
public sealed class ClipmapLayout
{
    private readonly int _levels;
    private readonly int _rh, _rv;
    private readonly float _band;
    private readonly Int3[] _centre;
    private bool _initialised;
    private int _minLevel;

    /// <summary>Creates a layout. Call <see cref="Recentre"/> before any query.</summary>
    public ClipmapLayout(ClipmapOptions? options = null)
    {
        options ??= new ClipmapOptions();
        if (options.Levels is < 1 or > 24) throw new ArgumentOutOfRangeException(nameof(options), "Levels must be 1..24");
        if (options.RadiusH < 4 || (options.RadiusH & 1) != 0) throw new ArgumentOutOfRangeException(nameof(options), "RadiusH must be even and >= 4");
        if (options.RadiusV < 4 || (options.RadiusV & 1) != 0) throw new ArgumentOutOfRangeException(nameof(options), "RadiusV must be even and >= 4");
        _levels = options.Levels;
        _rh = options.RadiusH;
        _rv = options.RadiusV;
        _band = Math.Max(0.5f, options.HysteresisChunks);
        _centre = new Int3[_levels];
    }

    /// <summary>Number of levels.</summary>
    public int Levels => _levels;
    /// <summary>True after the first <see cref="Recentre"/>.</summary>
    public bool Initialised => _initialised;
    /// <summary>Centre of level <paramref name="level"/> in chunks of that level (even on every axis).</summary>
    public Int3 Centre(int level) => _centre[level];

    /// <summary>Half extent of the boxes: (horizontal, vertical, horizontal).</summary>
    public Int3 Radius => new(_rh, _rv, _rh);

    /// <summary>Voxels along one chunk edge at a level: 32 * 2^level.</summary>
    public static long ChunkVoxels(int level) => 32L << level;

    /// <summary>The chunk of level <paramref name="level"/> that contains a lod-0 voxel position.</summary>
    public static Int3 ChunkOfVoxel(long x, long y, long z, int level) =>
        new((int)(x >> (5 + level)), (int)(y >> (5 + level)), (int)(z >> (5 + level)));

    /// <summary>Parent chunk (level + 1) of a chunk.</summary>
    public static Int3 Parent(Int3 c) => new(c.X >> 1, c.Y >> 1, c.Z >> 1);

    /// <summary>
    /// Moves the levels toward <paramref name="focusVoxels"/> (lod-0 voxel units, absolute). Returns a bit mask of the
    /// levels whose centre changed (bit n = level n); 0 when nothing moved. The first call places every level.
    /// </summary>
    public uint Recentre(Vector3 focusVoxels)
    {
        uint changed = _initialised ? 0 : (uint)((1L << _levels) - 1);   // the first call places every level
        for (int n = 0; n < _levels; n++)
        {
            double chunk = 32.0 * (1L << n);
            Int3 old = _centre[n];
            Int3 c = old;
            Int3 m = n == 0 ? Int3.Zero : new Int3(_centre[n - 1].X / 2, _centre[n - 1].Y / 2, _centre[n - 1].Z / 2);
            c = new Int3(
                PickCentre(old.X, focusVoxels.X / chunk, _rh, n, m.X),
                PickCentre(old.Y, focusVoxels.Y / chunk, _rv, n, m.Y),
                PickCentre(old.Z, focusVoxels.Z / chunk, _rh, n, m.Z));
            if (c != old) { _centre[n] = c; changed |= 1u << n; }
        }
        _initialised = true;
        return changed;
    }

    private int PickCentre(int centre, double f, int radius, int level, int m)
    {
        int lim = radius / 2 - 1;
        bool keep = _initialised && Math.Abs(f - centre) <= _band && (level == 0 || Math.Abs(centre - m) <= lim);
        if (keep) return centre;
        double lo = level == 0 ? double.NegativeInfinity : m - lim;
        double hi = level == 0 ? double.PositiveInfinity : m + lim;
        double t = Math.Clamp(f, lo, hi);
        long best = 2 * (long)Math.Round(t / 2.0, MidpointRounding.AwayFromZero);
        if (level > 0)
        {
            if (best < m - lim) best += 2;
            if (best > m + lim) best -= 2;
        }
        return (int)best;
    }

    /// <summary>Inclusive-exclusive box <c>[min, max)</c> of a level, in chunks of that level.</summary>
    public void Footprint(int level, out Int3 min, out Int3 max)
    {
        Int3 c = _centre[level];
        min = new Int3(c.X - _rh, c.Y - _rv, c.Z - _rh);
        max = new Int3(c.X + _rh, c.Y + _rv, c.Z + _rh);
    }

    /// <summary>
    /// The finest level in use (default 0). Levels below it are switched off: they have no footprint, so nothing of them is wanted,
    /// displayed or kept resident, and this level has no hole (it covers the whole of its box). The centres of the switched-off levels
    /// still follow the focus, so they can be switched on again at once. Set it through <see cref="SetMinLevel"/>.
    /// </summary>
    public int MinLevel => _minLevel;

    /// <summary>
    /// Sets <see cref="MinLevel"/> (clamped to the existing levels) and returns the bit mask of the levels whose wanted set changes
    /// (every level from the old to the new finest level; 0 when nothing changed): their layout diff has to run again.
    /// </summary>
    public uint SetMinLevel(int level)
    {
        level = Math.Clamp(level, 0, _levels - 1);
        if (level == _minLevel) return 0;
        int lo = Math.Min(level, _minLevel), hi = Math.Max(level, _minLevel);
        _minLevel = level;
        return (uint)(((1L << (hi + 1)) - 1) & ~((1L << lo) - 1));
    }

    /// <summary>True when the chunk lies in the level's box (shell and hole). Always false for a level below <see cref="MinLevel"/>.</summary>
    public bool InFootprint(int level, Int3 c)
    {
        if (level < _minLevel) return false;
        Int3 o = _centre[level];
        return c.X >= o.X - _rh && c.X < o.X + _rh && c.Y >= o.Y - _rv && c.Y < o.Y + _rv && c.Z >= o.Z - _rh && c.Z < o.Z + _rh;
    }

    /// <summary>True when the whole chunk lies in the hole, i.e. it is covered by finer levels. Level 0 has no hole.</summary>
    public bool InHole(int level, Int3 c) => level > _minLevel && InFootprint(level - 1, new Int3(c.X << 1, c.Y << 1, c.Z << 1));

    /// <summary>
    /// Seam mask of a chunk of a level: bit i (0 +X, 1 -X, 2 +Y, 3 -Y, 4 +Z, 5 -Z) is set when the face neighbour is shown by another
    /// level, a finer one (it lies in the hole) or a coarser one (outside the footprint; never for the outermost level). Such faces
    /// get border walls from the mesher (<see cref="IChunkSource.OpenFaces"/>).
    /// </summary>
    public uint SeamMask(int level, Int3 c)
    {
        uint m = 0;
        for (int i = 0; i < 6; i++)
        {
            int s = (i & 1) == 0 ? 1 : -1;
            Int3 nb = (i >> 1) switch { 0 => new Int3(c.X + s, c.Y, c.Z), 1 => new Int3(c.X, c.Y + s, c.Z), _ => new Int3(c.X, c.Y, c.Z + s) };
            if (!InFootprint(level, nb)) { if (level + 1 < _levels) m |= 1u << i; }
            else if (InHole(level, nb)) m |= 1u << i;
        }
        return m;
    }

    /// <summary>True when the chunk belongs to the displayed shell of its level.</summary>
    public bool IsDesired(int level, Int3 c) => (uint)level < (uint)_levels && InFootprint(level, c) && !InHole(level, c);

    /// <summary>The level that displays a lod-0 voxel position, or -1 when it is outside the outermost level.</summary>
    public int LevelAt(long x, long y, long z)
    {
        for (int n = 0; n < _levels; n++)
            if (IsDesired(n, ChunkOfVoxel(x, y, z, n))) return n;
        return -1;
    }

    /// <summary>Calls <paramref name="visit"/> for every displayed chunk of a level (the shell).</summary>
    public void ForEachDesired(int level, Action<Int3> visit)
    {
        if (level < _minLevel) return;
        Footprint(level, out Int3 a, out Int3 b);
        for (int z = a.Z; z < b.Z; z++)
            for (int y = a.Y; y < b.Y; y++)
                for (int x = a.X; x < b.X; x++)
                {
                    var c = new Int3(x, y, z);
                    if (!InHole(level, c)) visit(c);
                }
    }

    /// <summary>
    /// Structural proof of the 2:1 rule for the current centres: every face neighbour of every displayed chunk is
    /// displayed at the same level, one level finer or one level coarser (or lies outside the outermost level). Cost
    /// is proportional to the surface of the shells; use it in tests, not per frame.
    /// </summary>
    public bool FacesBalanced()
    {
        for (int n = 0; n < _levels; n++)
        {
            bool ok = true;
            ForEachDesired(n, c =>
            {
                if (!ok) return;
                for (int d = 0; d < 6 && ok; d++)
                {
                    Int3 nb = d switch
                    {
                        0 => new Int3(c.X + 1, c.Y, c.Z), 1 => new Int3(c.X - 1, c.Y, c.Z),
                        2 => new Int3(c.X, c.Y + 1, c.Z), 3 => new Int3(c.X, c.Y - 1, c.Z),
                        4 => new Int3(c.X, c.Y, c.Z + 1), _ => new Int3(c.X, c.Y, c.Z - 1),
                    };
                    if (IsDesired(n, nb)) continue;
                    if (InFootprint(n, nb))
                    {
                        // in the hole: the 4 children of nb that touch c must be displayed at level n-1
                        ok = n > 0 && ChildrenOnFaceDesired(n - 1, nb, d);
                    }
                    else if (n + 1 < _levels)
                    {
                        ok = IsDesired(n + 1, Parent(nb));
                    }
                    // else: outside the outermost level, nothing displayed there
                }
            });
            // S2583 false positive: ok is assigned inside the ForEachDesired callback, which the analyzer does not follow.
#pragma warning disable S2583
            if (!ok) return false;
#pragma warning restore S2583
        }
        return true;
    }

    private bool ChildrenOnFaceDesired(int childLevel, Int3 nb, int dir)
    {
        // nb is the chunk across face `dir` of a level childLevel+1 chunk; its children touching that face are on the
        // side facing the chunk: dir 0 (+X neighbour) -> child x bit 0, dir 1 (-X) -> bit 1, and so on.
        int axis = dir >> 1;
        int bit = (dir & 1) == 0 ? 0 : 1;
        for (int a = 0; a < 2; a++)
            for (int b = 0; b < 2; b++)
            {
                int ox = axis == 0 ? bit : a, oy = axis == 1 ? bit : (axis == 0 ? a : b), oz = axis == 2 ? bit : b;
                var child = new Int3((nb.X << 1) + ox, (nb.Y << 1) + oy, (nb.Z << 1) + oz);
                if (!IsDesired(childLevel, child)) return false;
            }
        return true;
    }
}
