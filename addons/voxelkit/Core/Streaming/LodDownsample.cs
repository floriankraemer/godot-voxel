namespace VoxelKit;

/// <summary>
/// Builds coarse (parent) chunk data from finer (child) chunk data, for chunks that were edited. The rule is the
/// Aokana density rule: a parent cell is solid when at least <see cref="SolidThreshold"/> (2) of the 8 child cells it
/// covers are solid (non-zero id); its material is the most common non-zero id among those child cells (ties go to the
/// lowest id). Otherwise the parent cell is empty (0).
/// </summary>
public static class LodDownsample
{
    /// <summary>Child cells (of 8) that must be solid for the parent cell to be solid.</summary>
    public const int SolidThreshold = 2;

    private const int N = 32, H = 16;

    /// <summary>
    /// Downsamples one 32³ child chunk (index x | y &lt;&lt; 5 | z &lt;&lt; 10) into the 16³ octant of a parent chunk whose
    /// origin inside <paramref name="parent"/> is (<paramref name="ox"/>, <paramref name="oy"/>, <paramref name="oz"/>),
    /// each 0 or 16. The octant of child <c>(cx, cy, cz)</c> (low bits of the child's chunk coordinates) is
    /// <c>(16 * (cx &amp; 1), 16 * (cy &amp; 1), 16 * (cz &amp; 1))</c>.
    /// </summary>
    public static void DownsampleInto(ReadOnlySpan<byte> child, Span<byte> parent, int ox, int oy, int oz)
    {
        Span<int> counts = stackalloc int[256];
        for (int z = 0; z < H; z++)
            for (int y = 0; y < H; y++)
                for (int x = 0; x < H; x++)
                {
                    int solid = 0;
                    int first = 0;
                    byte a0 = 0, a1 = 0, a2 = 0, a3 = 0, a4 = 0, a5 = 0, a6 = 0, a7 = 0;
                    int b = (2 * x) | (2 * y) << 5 | (2 * z) << 10;
                    a0 = child[b]; a1 = child[b + 1]; a2 = child[b + 32]; a3 = child[b + 33];
                    a4 = child[b + 1024]; a5 = child[b + 1025]; a6 = child[b + 1056]; a7 = child[b + 1057];
                    if (a0 != 0) { solid++; first = a0; }
                    if (a1 != 0) { solid++; first = a1; }
                    if (a2 != 0) { solid++; first = a2; }
                    if (a3 != 0) { solid++; first = a3; }
                    if (a4 != 0) { solid++; first = a4; }
                    if (a5 != 0) { solid++; first = a5; }
                    if (a6 != 0) { solid++; first = a6; }
                    if (a7 != 0) { solid++; first = a7; }
                    byte outId = 0;
                    if (solid >= SolidThreshold)
                    {
                        if (a0 == a1 && a1 == a2 && a2 == a3 && a3 == a4 && a4 == a5 && a5 == a6 && a6 == a7) outId = a0;
                        else
                        {
                            counts[a0]++; counts[a1]++; counts[a2]++; counts[a3]++;
                            counts[a4]++; counts[a5]++; counts[a6]++; counts[a7]++;
                            int best = 0, bestId = first;
                            for (int k = 1; k < 256; k++)
                            {
                                if (counts[k] > best) { best = counts[k]; bestId = k; }
                            }
                            outId = (byte)bestId;
                            // clear only what was touched
                            counts[a0] = counts[a1] = counts[a2] = counts[a3] = 0;
                            counts[a4] = counts[a5] = counts[a6] = counts[a7] = 0;
                        }
                    }
                    parent[(ox + x) | (oy + y) << 5 | (oz + z) << 10] = outId;
                }
    }
}
