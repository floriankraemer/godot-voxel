using System.Numerics;

namespace VoxelKit;

/// <summary>
/// Solid primitives for building worlds and models.
///
/// Rules shared by every stamp:
/// - Units are voxels of the target. Integer boxes are [min, maxExclusive). Float shapes include a voxel when its
///   centre (integer + 0.5) is inside the shape.
/// - Writes are raw (<see cref="IVoxelAccess.Set"/>): they overwrite whatever is there and ignore hardness.
///   Passing id 0 clears, which is how doors, windows and trenches are cut.
/// - Anything outside the target is silently clipped.
/// - Deterministic: the same call always writes the same voxels.
/// - When the target is a <see cref="VoxelVolume"/>, <see cref="Box"/> should use <see cref="VoxelVolume.FillBox"/>.
/// </summary>
public static class Stamps
{
    /// <summary>The box [min, maxExclusive) a target accepts: its <see cref="IVoxelBounds"/> when it has them, else 0 to Size.</summary>
    internal static void GetBounds(IVoxelAccess t, out Int3 min, out Int3 maxExclusive)
    {
        if (t is IVoxelBounds b) { min = b.Min; maxExclusive = b.MaxExclusive; }
        else { min = Int3.Zero; maxExclusive = t.Size; }
    }

    internal static bool Clip(IVoxelAccess t, ref Int3 min, ref Int3 max)
    {
        GetBounds(t, out Int3 lo, out Int3 s);
        min = new Int3(Math.Max(min.X, lo.X), Math.Max(min.Y, lo.Y), Math.Max(min.Z, lo.Z));
        max = new Int3(Math.Min(max.X, s.X), Math.Min(max.Y, s.Y), Math.Min(max.Z, s.Z));
        return min.X < max.X && min.Y < max.Y && min.Z < max.Z;
    }

    /// <summary>Fills an already clipped box, through FillBox when the target is a chunked volume.</summary>
    internal static void FillClipped(IVoxelAccess t, int x0, int y0, int z0, int x1, int y1, int z1, byte id)
    {
        if (x0 >= x1 || y0 >= y1 || z0 >= z1) return;
        if (t is VoxelVolume v) { v.FillBox(new Int3(x0, y0, z0), new Int3(x1, y1, z1), id); return; }
        for (int z = z0; z < z1; z++)
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                    t.Set(x, y, z, id);
    }

    /// <summary>Fills the box [min, maxExclusive).</summary>
    public static void Box(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte id)
    {
        if (!Clip(t, ref min, ref maxExclusive)) return;
        FillClipped(t, min.X, min.Y, min.Z, maxExclusive.X, maxExclusive.Y, maxExclusive.Z, id);
    }

    /// <summary>Fills only the shell of the box, <paramref name="wall"/> voxels thick on all six sides. The interior is
    /// left as it was. Use <see cref="Box"/> with id 0 first to clear a room.</summary>
    public static void HollowBox(IVoxelAccess t, Int3 min, Int3 maxExclusive, int wall, byte id)
    {
        if (wall <= 0) return;
        var sz = maxExclusive - min;
        if (sz.X <= 0 || sz.Y <= 0 || sz.Z <= 0) return;
        if (sz.X <= 2 * wall || sz.Y <= 2 * wall || sz.Z <= 2 * wall) { Box(t, min, maxExclusive, id); return; }
        var a = min; var b = maxExclusive;
        Box(t, a, new Int3(b.X, a.Y + wall, b.Z), id);
        Box(t, new Int3(a.X, b.Y - wall, a.Z), b, id);
        Box(t, new Int3(a.X, a.Y + wall, a.Z), new Int3(a.X + wall, b.Y - wall, b.Z), id);
        Box(t, new Int3(b.X - wall, a.Y + wall, a.Z), new Int3(b.X, b.Y - wall, b.Z), id);
        Box(t, new Int3(a.X + wall, a.Y + wall, a.Z), new Int3(b.X - wall, b.Y - wall, a.Z + wall), id);
        Box(t, new Int3(a.X + wall, a.Y + wall, b.Z - wall), new Int3(b.X - wall, b.Y - wall, b.Z), id);
    }

    /// <summary>Solid cylinder. <paramref name="baseCenter"/> is the centre of the low end cap; the cylinder extends
    /// <paramref name="length"/> voxels along the positive direction of <paramref name="axis"/>.</summary>
    public static void Cylinder(IVoxelAccess t, Vector3 baseCenter, float radius, int length, Axis axis, byte id)
    {
        if (length <= 0 || radius <= 0) return;
        GetBounds(t, out Int3 bmin, out Int3 s);
        float ca, cb, cl;
        int la, lb, ll, oa, ob, ol;
        switch (axis)
        {
            case Axis.X: ca = baseCenter.Y; cb = baseCenter.Z; cl = baseCenter.X; la = s.Y; lb = s.Z; ll = s.X; oa = bmin.Y; ob = bmin.Z; ol = bmin.X; break;
            case Axis.Y: ca = baseCenter.X; cb = baseCenter.Z; cl = baseCenter.Y; la = s.X; lb = s.Z; ll = s.Y; oa = bmin.X; ob = bmin.Z; ol = bmin.Y; break;
            default: ca = baseCenter.X; cb = baseCenter.Y; cl = baseCenter.Z; la = s.X; lb = s.Y; ll = s.Z; oa = bmin.X; ob = bmin.Y; ol = bmin.Z; break;
        }
        // voxels i with centre i+0.5 in [cl, cl+length)
        int l0 = Math.Max(ol, (int)MathF.Ceiling(cl - 0.5f));
        int l1 = Math.Min(ll, (int)MathF.Ceiling(cl + length - 0.5f));
        if (l0 >= l1) return;
        int a0 = Math.Max(oa, (int)MathF.Floor(ca - radius)), a1 = Math.Min(la - 1, (int)MathF.Ceiling(ca + radius));
        int b0 = Math.Max(ob, (int)MathF.Floor(cb - radius)), b1 = Math.Min(lb - 1, (int)MathF.Ceiling(cb + radius));
        float r2 = radius * radius;
        for (int b = b0; b <= b1; b++)
        {
            float db = b + 0.5f - cb;
            for (int a = a0; a <= a1; a++)
            {
                float da = a + 0.5f - ca;
                if (da * da + db * db > r2) continue;
                switch (axis)
                {
                    case Axis.X: FillClipped(t, l0, a, b, l1, a + 1, b + 1, id); break;
                    case Axis.Y: FillClipped(t, a, l0, b, a + 1, l1, b + 1, id); break;
                    default: FillClipped(t, a, b, l0, a + 1, b + 1, l1, id); break;
                }
            }
        }
    }

    /// <summary>Solid sphere.</summary>
    public static void Sphere(IVoxelAccess t, Vector3 center, float radius, byte id)
        => Ellipsoid(t, center, new Vector3(radius, radius, radius), id);

    /// <summary>Solid axis-aligned ellipsoid with a radius per axis.</summary>
    public static void Ellipsoid(IVoxelAccess t, Vector3 center, Vector3 radii, byte id)
    {
        if (radii.X <= 0 || radii.Y <= 0 || radii.Z <= 0) return;
        GetBounds(t, out Int3 bmin, out Int3 s);
        int y0 = Math.Max(bmin.Y, (int)MathF.Floor(center.Y - radii.Y)), y1 = Math.Min(s.Y - 1, (int)MathF.Ceiling(center.Y + radii.Y));
        int z0 = Math.Max(bmin.Z, (int)MathF.Floor(center.Z - radii.Z)), z1 = Math.Min(s.Z - 1, (int)MathF.Ceiling(center.Z + radii.Z));
        for (int z = z0; z <= z1; z++)
        {
            float dz = (z + 0.5f - center.Z) / radii.Z;
            for (int y = y0; y <= y1; y++)
            {
                float dy = (y + 0.5f - center.Y) / radii.Y;
                float rem = 1f - dy * dy - dz * dz;
                if (rem < 0) continue;
                float xr = radii.X * MathF.Sqrt(rem);
                int xa = Math.Max(bmin.X, (int)MathF.Ceiling(center.X - xr - 0.5f));
                int xb = Math.Min(s.X, (int)MathF.Floor(center.X + xr - 0.5f) + 1);
                FillClipped(t, xa, y, z, xb, y + 1, z + 1, id);
            }
        }
    }

    /// <summary>A ramp filling the box [min, maxExclusive): full height on the side the box faces in
    /// <paramref name="rise"/>, zero height on the opposite side, linear between. Solid below the slope.</summary>
    public static void Wedge(IVoxelAccess t, Int3 min, Int3 maxExclusive, Dir rise, byte id)
    {
        var sz = maxExclusive - min;
        if (sz.X <= 0 || sz.Y <= 0 || sz.Z <= 0) return;
        Int3 lo = min, hi = maxExclusive;
        if (!Clip(t, ref lo, ref hi)) return;
        bool alongX = rise == Dir.PosX || rise == Dir.NegX;
        bool positive = rise == Dir.PosX || rise == Dir.PosZ;
        int run = alongX ? sz.X : sz.Z;
        int start = alongX ? lo.X : lo.Z, end = alongX ? hi.X : hi.Z;
        for (int p = start; p < end; p++)
        {
            int local = p - (alongX ? min.X : min.Z);
            float tt = positive ? (local + 0.5f) / run : (run - local - 0.5f) / run;
            float h = tt * sz.Y;
            int top = Math.Min(hi.Y, min.Y + (int)MathF.Floor(h + 0.5f));
            if (top <= lo.Y) continue;
            if (alongX) FillClipped(t, p, lo.Y, lo.Z, p + 1, top, hi.Z, id);
            else FillClipped(t, lo.X, lo.Y, p, hi.X, top, p + 1, id);
        }
    }

    /// <summary>Solid stairs filling the box, climbing in direction <paramref name="rise"/>. Each step is
    /// <paramref name="stepHeight"/> voxels high; the tread depth follows from the box so the top step reaches the
    /// box's full height.</summary>
    public static void Stairs(IVoxelAccess t, Int3 min, Int3 maxExclusive, Dir rise, int stepHeight, byte id)
    {
        var sz = maxExclusive - min;
        if (sz.X <= 0 || sz.Y <= 0 || sz.Z <= 0) return;
        if (stepHeight < 1) stepHeight = 1;
        Int3 lo = min, hi = maxExclusive;
        if (!Clip(t, ref lo, ref hi)) return;
        bool alongX = rise == Dir.PosX || rise == Dir.NegX;
        bool positive = rise == Dir.PosX || rise == Dir.PosZ;
        int run = alongX ? sz.X : sz.Z;
        int steps = Math.Max(1, (sz.Y + stepHeight - 1) / stepHeight);
        if (steps > run) steps = run;
        int start = alongX ? lo.X : lo.Z, end = alongX ? hi.X : hi.Z;
        for (int p = start; p < end; p++)
        {
            int local = p - (alongX ? min.X : min.Z);
            int d = positive ? local : run - 1 - local;
            int k = Math.Min(steps - 1, (int)((long)d * steps / run));
            int h = k == steps - 1 ? sz.Y : Math.Min(sz.Y, (k + 1) * stepHeight);
            int top = Math.Min(hi.Y, min.Y + h);
            if (top <= lo.Y) continue;
            if (alongX) FillClipped(t, p, lo.Y, lo.Z, p + 1, top, hi.Z, id);
            else FillClipped(t, lo.X, lo.Y, p, hi.X, top, p + 1, id);
        }
    }

    /// <summary>A tube between two points, with round end caps. With <paramref name="innerRadius"/> 0 it is a solid rod
    /// (use this for limbs, cables, rails and barrels); otherwise the bore is left untouched.</summary>
    public static void Pipe(IVoxelAccess t, Vector3 a, Vector3 b, float outerRadius, float innerRadius, byte id)
    {
        if (outerRadius <= 0) return;
        GetBounds(t, out Int3 bmin, out Int3 s);
        var lo = Vector3.Min(a, b) - new Vector3(outerRadius);
        var hi = Vector3.Max(a, b) + new Vector3(outerRadius);
        int x0 = Math.Max(bmin.X, (int)MathF.Floor(lo.X)), x1 = Math.Min(s.X - 1, (int)MathF.Ceiling(hi.X));
        int y0 = Math.Max(bmin.Y, (int)MathF.Floor(lo.Y)), y1 = Math.Min(s.Y - 1, (int)MathF.Ceiling(hi.Y));
        int z0 = Math.Max(bmin.Z, (int)MathF.Floor(lo.Z)), z1 = Math.Min(s.Z - 1, (int)MathF.Ceiling(hi.Z));
        var ab = b - a;
        float len2 = ab.LengthSquared();
        float or2 = outerRadius * outerRadius, ir2 = innerRadius * innerRadius;
        bool hollow = innerRadius > 0;
        for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    var p = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) - a;
                    float u = len2 > 1e-9f ? Math.Clamp(Vector3.Dot(p, ab) / len2, 0f, 1f) : 0f;
                    float d2 = (p - ab * u).LengthSquared();
                    if (d2 > or2) continue;
                    if (hollow && d2 < ir2) continue;
                    t.Set(x, y, z, id);
                }
    }

    /// <summary>Fills the box except for an arched opening that runs through it along <paramref name="through"/>
    /// (X or Z): the opening spans the box's full width, has straight sides, and a semicircular top that touches the
    /// top of the box minus <paramref name="crown"/> voxels. The opening itself is cleared to 0.</summary>
    public static void Arch(IVoxelAccess t, Int3 min, Int3 maxExclusive, Axis through, int crown, byte id)
    {
        var sz = maxExclusive - min;
        if (sz.X <= 0 || sz.Y <= 0 || sz.Z <= 0) return;
        Box(t, min, maxExclusive, id);
        bool alongZ = through == Axis.Z;
        int width = alongZ ? sz.X : sz.Z;
        float r = width * 0.5f;
        float topY = sz.Y - Math.Max(0, crown);
        float spring = topY - r;
        Int3 lo = min, hi = maxExclusive;
        if (!Clip(t, ref lo, ref hi)) return;
        int wStart = alongZ ? lo.X : lo.Z, wEnd = alongZ ? hi.X : hi.Z;
        for (int w = wStart; w < wEnd; w++)
        {
            float u = w + 0.5f - (alongZ ? min.X : min.Z) - r;
            float inside = r * r - u * u;
            if (inside <= 0) continue;
            float yTop = spring + MathF.Sqrt(inside);
            int top = Math.Min((int)MathF.Floor(yTop + 0.5f), (int)topY);
            int yEnd = Math.Min(hi.Y, min.Y + top);
            if (yEnd <= lo.Y) continue;
            if (alongZ) FillClipped(t, w, lo.Y, lo.Z, w + 1, yEnd, hi.Z, 0);
            else FillClipped(t, lo.X, lo.Y, w, hi.X, yEnd, w + 1, 0);
        }
    }

    /// <summary>Changes every voxel in the box that equals <paramref name="from"/> into <paramref name="to"/>.
    /// With <paramref name="from"/> 0 it fills only empty space; with <paramref name="to"/> 0 it removes one material.</summary>
    public static void Replace(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte from, byte to)
    {
        if (from == to || !Clip(t, ref min, ref maxExclusive)) return;
        var tiles = new Tiles(t, min, maxExclusive, from, from == 0);
        while (tiles.Next(out var lo, out var hi))
            for (int z = lo.Z; z < hi.Z; z++)
                for (int y = lo.Y; y < hi.Y; y++)
                    for (int x = lo.X; x < hi.X; x++)
                        if (t.Get(x, y, z) == from) t.Set(x, y, z, to);
    }

    /// <summary>Copies a grid into the target with the grid's voxel (0,0,0) at <paramref name="at"/>. Empty source
    /// voxels are skipped unless <paramref name="copyEmpty"/> is set. <paramref name="quarterTurnsY"/> rotates the
    /// source about +Y by that many 90 degree steps (counter-clockwise seen from above) before placing; the rotated
    /// grid's low corner still lands at <paramref name="at"/>.</summary>
    public static void Blit(IVoxelAccess t, Int3 at, VoxelGrid source, int quarterTurnsY = 0, bool copyEmpty = false)
    {
        int q = ((quarterTurnsY % 4) + 4) % 4;
        var ss = source.Size;
        for (int z = 0; z < ss.Z; z++)
            for (int y = 0; y < ss.Y; y++)
                for (int x = 0; x < ss.X; x++)
                {
                    byte v = source.Get(x, y, z);
                    if (v == 0 && !copyEmpty) continue;
                    int rx = x, rz = z, sx = ss.X, sz = ss.Z;
                    for (int i = 0; i < q; i++)
                    {
                        // rotation about +Y by +90 degrees (CCW from above): x' = z, z' = sx - 1 - x; size swaps
                        int nx = rz, nz = sx - 1 - rx;
                        rx = nx; rz = nz;
                        (sx, sz) = (sz, sx);
                    }
                    t.Set(at.X + rx, at.Y + y, at.Z + rz, v);
                }
    }
}

/// <summary>Walks a clipped box in chunk-sized tiles, skipping tiles of a <see cref="VoxelVolume"/> that cannot hold
/// anything of interest (uniformly empty, or uniformly a different material than the wanted one).</summary>
internal struct Tiles
{
    private readonly VoxelVolume? _v;
    private readonly Int3 _min, _max;
    private readonly byte _want;
    private readonly bool _wantEmpty;
    private bool _done;
    private int _cx, _cy, _cz;
    private readonly int _cx0, _cy0, _cx1, _cy1, _cz1;

    /// <param name="want">Material that must be present for a tile to matter; 0 means any solid.</param>
    /// <param name="wantEmpty">True when empty voxels are wanted (a uniformly empty tile is not skipped).</param>
    public Tiles(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte want, bool wantEmpty = false)
    {
        _min = min; _max = maxExclusive; _want = want; _wantEmpty = wantEmpty;
        _v = t as VoxelVolume;
        _done = false;
        _cx0 = _cy0 = _cx1 = _cy1 = _cz1 = 0;
        _cx = _cy = _cz = 0;
        if (_v != null)
        {
            const int c = VoxelVolume.ChunkSize;
            _cx0 = min.X / c; _cy0 = min.Y / c; _cx1 = (maxExclusive.X - 1) / c;
            _cy1 = (maxExclusive.Y - 1) / c; _cz1 = (maxExclusive.Z - 1) / c;
            _cx = _cx0 - 1; _cy = _cy0; _cz = min.Z / c;
        }
    }

    public bool Next(out Int3 lo, out Int3 hi)
    {
        lo = default; hi = default;
        if (_v == null)
        {
            if (_done) return false;
            _done = true; lo = _min; hi = _max; return true;
        }
        const int c = VoxelVolume.ChunkSize;
        while (true)
        {
            _cx++;
            if (_cx > _cx1) { _cx = _cx0; _cy++; }
            if (_cy > _cy1) { _cy = _cy0; _cz++; }
            if (_cz > _cz1) return false;
            if (_v.IsChunkUniform(new Int3(_cx, _cy, _cz), out byte id))
            {
                if (_wantEmpty ? id != 0 : (id == 0 || (_want != 0 && id != _want))) continue;
            }
            lo = new Int3(Math.Max(_min.X, _cx * c), Math.Max(_min.Y, _cy * c), Math.Max(_min.Z, _cz * c));
            hi = new Int3(Math.Min(_max.X, (_cx + 1) * c), Math.Min(_max.Y, (_cy + 1) * c), Math.Min(_max.Z, (_cz + 1) * c));
            return true;
        }
    }
}
