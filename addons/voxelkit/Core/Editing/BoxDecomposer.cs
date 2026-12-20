namespace VoxelKit;

/// <summary>
/// Approximates a grid's solid voxels by a few axis-aligned boxes, for physics colliders of debris and props.
/// </summary>
/// <remarks>
/// Method: a greedy scan-order merge. The first unclaimed solid voxel in z, y, x order starts a box that grows along x,
/// then y, then z, as far as every voxel it would take is solid and unclaimed. This gives an exact, non-overlapping
/// cover. The boxes are then ordered by volume, largest first (ties by position, so the output is deterministic).
/// When that cover has more than <c>maxBoxes</c> boxes, the first <c>maxBoxes - 1</c> are kept and the remaining
/// voxels (exactly the voxels of the dropped boxes) are replaced by their one bounding box.
/// Cost: O(grid volume) plus the box growth checks. The claimed-voxel buffer is per-thread scratch reused across calls.
/// </remarks>
public static class BoxDecomposer
{
    /// <summary>
    /// Greedily merges solid voxels into boxes, largest first. Boxes are in grid voxel coordinates:
    /// <c>Min</c> is the low corner, <c>Size</c> the extent in voxels (so the box covers [Min, Min + Size)).
    /// While fewer than <paramref name="maxBoxes"/> boxes exist, each box contains only solid voxels and no voxel is in
    /// two boxes. If voxels remain when <c>maxBoxes - 1</c> boxes have been emitted, the last box is the bounding box of
    /// all remaining voxels (it may include empty space and overlap earlier boxes).
    /// Returns an empty list for an empty grid. Does not modify the grid.
    /// A <paramref name="maxBoxes"/> below 1 is treated as 1 (one bounding box of the whole solid content).
    /// </summary>
    public static List<(Int3 Min, Int3 Size)> Decompose(VoxelGrid g, int maxBoxes)
    {
        ArgumentNullException.ThrowIfNull(g);
        var boxes = new List<(Int3 Min, Int3 Size)>();
        if (maxBoxes < 1) maxBoxes = 1;

        // SolidCount is not trusted here (direct Data writes may have skipped RecountSolid); the data is scanned.
        int sx = g.Size.X, sy = g.Size.Y, sz = g.Size.Z;
        int n = sx * sy * sz;
        ReadOnlySpan<byte> data = g.Data;

        if (maxBoxes == 1)
        {
            if (SolidBounds(data, sx, sy, sz) is { } only) boxes.Add(only);
            return boxes;
        }

        bool[] claimed = t_claimed is { } c && c.Length >= n ? c : (t_claimed = new bool[Math.Max(n, 4096)]);
        Array.Clear(claimed, 0, n);

        for (int z = 0; z < sz; z++)
        for (int y = 0; y < sy; y++)
        {
            int row = sx * (y + sy * z);
            for (int x = 0; x < sx; x++)
            {
                int i0 = row + x;
                if (data[i0] == 0 || claimed[i0]) continue;

                // Grow along x.
                int x1 = x + 1;
                while (x1 < sx && data[row + x1] != 0 && !claimed[row + x1]) x1++;
                int w = x1 - x;

                // Grow along y: the next row segment must be fully free.
                int y1 = y + 1;
                while (y1 < sy && SpanFree(data, claimed, x + sx * (y1 + sy * z), w)) y1++;
                int h = y1 - y;

                // Grow along z: the next w x h rectangle must be fully free.
                int z1 = z + 1;
                while (z1 < sz)
                {
                    bool ok = true;
                    int baseZ = x + sx * (y + sy * z1);
                    for (int yy = 0; yy < h && ok; yy++)
                        ok = SpanFree(data, claimed, baseZ + yy * sx, w);
                    if (!ok) break;
                    z1++;
                }
                int d = z1 - z;

                for (int zz = 0; zz < d; zz++)
                {
                    int baseZ = x + sx * (y + sy * (z + zz));
                    for (int yy = 0; yy < h; yy++)
                        Array.Fill(claimed, true, baseZ + yy * sx, w);
                }
                boxes.Add((new Int3(x, y, z), new Int3(w, h, d)));
                x = x1 - 1;   // the rest of this row segment is claimed
            }
        }

        boxes.Sort(s_largestFirst);
        if (boxes.Count <= maxBoxes) return boxes;

        // Fallback: keep the largest maxBoxes - 1, cover the rest with their bounding box.
        int keep = maxBoxes - 1;
        int mnx = int.MaxValue, mny = int.MaxValue, mnz = int.MaxValue, mxx = int.MinValue, mxy = int.MinValue, mxz = int.MinValue;
        for (int i = keep; i < boxes.Count; i++)
        {
            var (m, s) = boxes[i];
            if (m.X < mnx) mnx = m.X; if (m.Y < mny) mny = m.Y; if (m.Z < mnz) mnz = m.Z;
            if (m.X + s.X > mxx) mxx = m.X + s.X; if (m.Y + s.Y > mxy) mxy = m.Y + s.Y; if (m.Z + s.Z > mxz) mxz = m.Z + s.Z;
        }
        boxes.RemoveRange(keep, boxes.Count - keep);
        boxes.Add((new Int3(mnx, mny, mnz), new Int3(mxx - mnx, mxy - mny, mxz - mnz)));
        return boxes;
    }

    [ThreadStatic] private static bool[]? t_claimed;

    private static readonly Comparison<(Int3 Min, Int3 Size)> s_largestFirst = (a, b) =>
    {
        int c = b.Size.Volume.CompareTo(a.Size.Volume);
        if (c != 0) return c;
        c = a.Min.Z.CompareTo(b.Min.Z);
        if (c != 0) return c;
        c = a.Min.Y.CompareTo(b.Min.Y);
        return c != 0 ? c : a.Min.X.CompareTo(b.Min.X);
    };

    private static bool SpanFree(ReadOnlySpan<byte> data, bool[] claimed, int start, int w)
    {
        for (int i = start, end = start + w; i < end; i++)
            if (data[i] == 0 || claimed[i]) return false;
        return true;
    }

    private static (Int3 Min, Int3 Size)? SolidBounds(ReadOnlySpan<byte> data, int sx, int sy, int sz)
    {
        int mnx = sx, mny = sy, mnz = sz, mxx = -1, mxy = -1, mxz = -1;   // any found voxel lowers the minima below the sizes
        int i = 0;
        for (int z = 0; z < sz; z++)
        for (int y = 0; y < sy; y++)
        for (int x = 0; x < sx; x++, i++)
        {
            if (data[i] == 0) continue;
            if (x < mnx) mnx = x; if (x > mxx) mxx = x;
            if (y < mny) mny = y; if (y > mxy) mxy = y;
            if (z < mnz) mnz = z; if (z > mxz) mxz = z;
        }
        if (mxx < 0) return null;
        return (new Int3(mnx, mny, mnz), new Int3(mxx - mnx + 1, mxy - mny + 1, mxz - mnz + 1));
    }
}
