using System.Numerics;

namespace VoxelKit;

/// <summary>
/// Destructive edits that respect material hardness. A voxel is removed (set to 0) only when
/// <see cref="VoxelPalette.CanCarve"/> says so: its hardness is not 255 and <c>power &gt;= hardness</c>.
/// (Power below the hardness leaves the voxel; hardness 255 is immune even to power 255.)
///
/// All positions and radii are in voxel units of the target (a voxel's centre is at integer + 0.5). A voxel is inside a
/// shape when its centre is. Main thread only for a <see cref="VoxelVolume"/>. Each call returns a new
/// <see cref="EditResult"/>; when nothing was removed, <see cref="EditResult.Removed"/> is 0.
/// </summary>
/// <remarks>
/// Cost: only voxels inside the shape are read. Every (y, z) row computes its exact x interval analytically, so a long
/// thin capsule does not pay for its whole bounding box. No allocation per voxel: the only allocations per call are
/// the result and its sample list (which grows to at most <see cref="EditResult.MaxSamples"/>).
/// Samples are a uniform random subset of all removed voxels (reservoir sampling with a generator seeded from the call's
/// arguments, so the same edit on the same data gives the same samples).
/// </remarks>
public static class VoxelEdit
{
    /// <summary>Removes carvable voxels whose centre lies within <paramref name="radiusVoxels"/> of <paramref name="centerVoxels"/>.</summary>
    public static EditResult CarveSphere(IVoxelAccess t, VoxelPalette pal, Vector3 centerVoxels, float radiusVoxels, byte power)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(pal);
        var res = new EditResult();
        if (!(radiusVoxels > 0f) || !float.IsFinite(radiusVoxels) || !IsFinite(centerVoxels)) return res;

        Span<bool> carvable = stackalloc bool[256];
        if (!BuildCarvable(pal, power, carvable)) return res;

        var acc = new Accumulator(res, Seed(centerVoxels, centerVoxels, radiusVoxels, power));
        Stamps.GetBounds(t, out Int3 bmin, out Int3 bmax);
        float r2 = radiusVoxels * radiusVoxels;
        Vector3 c = centerVoxels;

        int z0 = CeilClamp(c.Z - radiusVoxels - 0.5f, bmin.Z, bmax.Z);
        int z1 = FloorClamp(c.Z + radiusVoxels - 0.5f, bmin.Z - 1, bmax.Z - 1);
        int y0 = CeilClamp(c.Y - radiusVoxels - 0.5f, bmin.Y, bmax.Y);
        int y1 = FloorClamp(c.Y + radiusVoxels - 0.5f, bmin.Y - 1, bmax.Y - 1);

        for (int z = z0; z <= z1; z++)
        {
            float dz = z + 0.5f - c.Z;
            float remZ = r2 - dz * dz;
            if (remZ < 0f) continue;
            for (int y = y0; y <= y1; y++)
            {
                float dy = y + 0.5f - c.Y;
                float rem = remZ - dy * dy;
                if (rem < 0f) continue;
                float h = MathF.Sqrt(rem);
                int x0 = CeilClamp(c.X - h - 0.5f, bmin.X, bmax.X);
                int x1 = FloorClamp(c.X + h - 0.5f, bmin.X - 1, bmax.X - 1);
                for (int x = x0; x <= x1; x++)
                {
                    byte id = t.Get(x, y, z);
                    if (!carvable[id]) continue;
                    t.Set(x, y, z, 0);
                    acc.Add(x, y, z, id);
                }
            }
        }
        acc.Finish();
        return res;
    }

    /// <summary>Removes carvable voxels whose centre lies within <paramref name="radiusVoxels"/> of the segment a to b.</summary>
    public static EditResult CarveCapsule(IVoxelAccess t, VoxelPalette pal, Vector3 a, Vector3 b, float radiusVoxels, byte power)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(pal);
        if (!IsFinite(a) || !IsFinite(b) || !(radiusVoxels > 0f) || !float.IsFinite(radiusVoxels)) return new EditResult();

        Vector3 d = b - a;
        double len2 = (double)d.X * d.X + (double)d.Y * d.Y + (double)d.Z * d.Z;
        if (len2 < 1e-8) return CarveSphere(t, pal, a, radiusVoxels, power);

        var res = new EditResult();
        Span<bool> carvable = stackalloc bool[256];
        if (!BuildCarvable(pal, power, carvable)) return res;

        var acc = new Accumulator(res, Seed(a, b, radiusVoxels, power));
        Stamps.GetBounds(t, out Int3 bmin, out Int3 bmax);
        double r = radiusVoxels, r2 = r * r;
        double ax = a.X, ay = a.Y, az = a.Z;
        double dx = d.X, dy = d.Y, dz = d.Z;
        double len = Math.Sqrt(len2);
        double ux = dx / len, uy = dy / len, uz = dz / len;
        double qa = 1.0 - ux * ux;                       // x^2 coefficient of the squared distance to the axis
        const double Eps = 1e-3;

        double minZ = Math.Min(a.Z, b.Z) - r, maxZ = Math.Max(a.Z, b.Z) + r;
        int z0 = CeilClamp(minZ - 0.5, bmin.Z, bmax.Z);
        int z1 = FloorClamp(maxZ - 0.5, bmin.Z - 1, bmax.Z - 1);

        for (int z = z0; z <= z1; z++)
        {
            double pz = z + 0.5;
            // y range of the part of the segment whose z lies within r of this slice, widened by r (conservative).
            double s0, s1;
            if (Math.Abs(dz) < 1e-12)
            {
                if (Math.Abs(pz - az) > r) continue;
                s0 = 0; s1 = 1;
            }
            else
            {
                s0 = (pz - r - az) / dz; s1 = (pz + r - az) / dz;
                if (s0 > s1) (s0, s1) = (s1, s0);
                if (s0 < 0) s0 = 0;
                if (s1 > 1) s1 = 1;
                if (s0 > s1) continue;
            }
            double ya = ay + s0 * dy, yb = ay + s1 * dy;
            int y0 = CeilClamp(Math.Min(ya, yb) - r - 0.5, bmin.Y, bmax.Y);
            int y1 = FloorClamp(Math.Max(ya, yb) + r - 0.5, bmin.Y - 1, bmax.Y - 1);

            for (int y = y0; y <= y1; y++)
            {
                double py = y + 0.5;
                double lo = double.PositiveInfinity, hi = double.NegativeInfinity;

                // End spheres.
                double remA = r2 - (py - ay) * (py - ay) - (pz - az) * (pz - az);
                if (remA >= 0) { double s = Math.Sqrt(remA); lo = Math.Min(lo, ax - s); hi = Math.Max(hi, ax + s); }
                double bx = ax + dx, by = ay + dy, bz = az + dz;
                double remB = r2 - (py - by) * (py - by) - (pz - bz) * (pz - bz);
                if (remB >= 0) { double s = Math.Sqrt(remB); lo = Math.Min(lo, bx - s); hi = Math.Max(hi, bx + s); }

                // Finite cylinder: points P(x) = (x, py, pz).
                double w0x = -ax, w0y = py - ay, w0z = pz - az;
                double sp0 = w0x * ux + w0y * uy + w0z * uz;       // axial coordinate at x = 0
                double cLo, cHi;
                bool cyl;
                if (qa < 1e-12)
                {
                    // Axis parallel to x: distance to the axis does not depend on x; measure it at x = ax.
                    double sPar = w0y * uy + w0z * uz;
                    double perp2 = w0y * w0y + w0z * w0z - sPar * sPar;
                    cyl = perp2 <= r2;
                    cLo = double.NegativeInfinity; cHi = double.PositiveInfinity;
                }
                else
                {
                    double qb = 2.0 * (w0x - sp0 * ux);
                    double qc = w0x * w0x + w0y * w0y + w0z * w0z - sp0 * sp0 - r2;
                    double disc = qb * qb - 4.0 * qa * qc;
                    cyl = disc >= 0;
                    if (cyl)
                    {
                        double sq = Math.Sqrt(disc);
                        cLo = (-qb - sq) / (2.0 * qa);
                        cHi = (-qb + sq) / (2.0 * qa);
                    }
                    else { cLo = 0; cHi = -1; }
                }
                if (cyl)
                {
                    // Slab 0 <= axial <= len, axial(x) = sp0 + x * ux.
                    if (Math.Abs(ux) < 1e-12)
                    {
                        if (sp0 < 0 || sp0 > len) cyl = false;
                    }
                    else
                    {
                        double t1 = -sp0 / ux, t2 = (len - sp0) / ux;
                        if (t1 > t2) (t1, t2) = (t2, t1);
                        cLo = Math.Max(cLo, t1);
                        cHi = Math.Min(cHi, t2);
                        if (cLo > cHi) cyl = false;
                    }
                    if (cyl) { lo = Math.Min(lo, cLo); hi = Math.Max(hi, cHi); }
                }
                if (lo > hi) continue;

                int x0 = CeilClamp(lo - 0.5 - Eps, bmin.X, bmax.X);
                int x1 = FloorClamp(hi - 0.5 + Eps, bmin.X - 1, bmax.X - 1);
                for (int x = x0; x <= x1; x++)
                {
                    // Exact test (the interval above is widened slightly against rounding).
                    double px = x + 0.5;
                    double vx = px - ax, vy = py - ay, vz = pz - az;
                    double tt = (vx * dx + vy * dy + vz * dz) / len2;
                    if (tt < 0) tt = 0; else if (tt > 1) tt = 1;
                    double ex = vx - tt * dx, ey = vy - tt * dy, ez = vz - tt * dz;
                    if (ex * ex + ey * ey + ez * ez > r2) continue;

                    byte id = t.Get(x, y, z);
                    if (!carvable[id]) continue;
                    t.Set(x, y, z, 0);
                    acc.Add(x, y, z, id);
                }
            }
        }
        acc.Finish();
        return res;
    }

    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Fills a 256-entry table from <see cref="VoxelPalette.CanCarve"/>. Returns false when nothing is carvable.</summary>
    private static bool BuildCarvable(VoxelPalette pal, byte power, Span<bool> table)
    {
        bool any = false;
        table[0] = false;
        for (int i = 1; i < 256; i++)
        {
            bool c = pal.CanCarve((byte)i, power);
            table[i] = c;
            any |= c;
        }
        return any;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static int CeilClamp(double v, int lo, int hi)
    {
        if (!(v > lo)) return lo;
        if (v >= hi) return hi;
        return (int)Math.Ceiling(v);
    }

    private static int FloorClamp(double v, int lo, int hi)
    {
        if (!(v < hi)) return hi;
        if (v <= lo) return lo;
        return (int)Math.Floor(v);
    }

    private static ulong Seed(Vector3 a, Vector3 b, float r, byte power)
    {
        ulong h = 0x9E3779B97F4A7C15UL;
        h = Mix(h ^ BitConverter.SingleToUInt32Bits(a.X));
        h = Mix(h ^ BitConverter.SingleToUInt32Bits(a.Y));
        h = Mix(h ^ BitConverter.SingleToUInt32Bits(a.Z));
        h = Mix(h ^ BitConverter.SingleToUInt32Bits(b.X));
        h = Mix(h ^ BitConverter.SingleToUInt32Bits(b.Y));
        h = Mix(h ^ BitConverter.SingleToUInt32Bits(b.Z));
        h = Mix(h ^ BitConverter.SingleToUInt32Bits(r) ^ ((ulong)power << 40));
        return h == 0 ? 0x2545F4914F6CDD1DUL : h;
    }

    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Tracks count, bounds and a reservoir sample of removed voxels.</summary>
    private struct Accumulator
    {
        private readonly EditResult _res;
        private ulong _rng;
        private int _minX, _minY, _minZ, _maxX, _maxY, _maxZ;

        public Accumulator(EditResult res, ulong seed)
        {
            _res = res;
            _rng = seed;
            _minX = _minY = _minZ = int.MaxValue;
            _maxX = _maxY = _maxZ = int.MinValue;
        }

        /// <summary>Writes the bounds into the result. Call once after the last <see cref="Add"/>.</summary>
        public readonly void Finish()
        {
            if (_res.Removed == 0) return;
            _res.Min = new Int3(_minX, _minY, _minZ);
            _res.Max = new Int3(_maxX, _maxY, _maxZ);
        }

        public void Add(int x, int y, int z, byte id)
        {
            int n = ++_res.Removed;
            if (x < _minX) _minX = x;
            if (y < _minY) _minY = y;
            if (z < _minZ) _minZ = z;
            if (x > _maxX) _maxX = x;
            if (y > _maxY) _maxY = y;
            if (z > _maxZ) _maxZ = z;

            var samples = _res.Samples;
            if (samples.Count < EditResult.MaxSamples)
            {
                samples.Add(new RemovedVoxel(new Int3(x, y, z), id));
                return;
            }
            // Algorithm R: keep the new voxel with probability MaxSamples / n.
            _rng ^= _rng << 13; _rng ^= _rng >> 7; _rng ^= _rng << 17;
            int j = (int)(((_rng >> 32) * (ulong)(uint)n) >> 32);
            if (j < EditResult.MaxSamples) samples[j] = new RemovedVoxel(new Int3(x, y, z), id);
        }
    }
}
