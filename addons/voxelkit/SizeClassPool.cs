using System.Numerics;

namespace VoxelKit.Engine;

/// <summary>
/// Pool of arrays by power-of-two length, for the main thread's per-frame buffers (chunk copies, collider faces). A buffer
/// is rented for the size class its content needs and handed back when the content is gone, so a buffer that was too small
/// is returned instead of being left to the collector: streaming churns thousands of chunks per second, and pooling the
/// objects with whatever arrays they happened to hold (the earlier scheme) reallocated whenever a small holder met a large
/// chunk. <b>Main thread only</b> (no locking). Holds at most about 8 MB per size class.
/// </summary>
internal static class SizeClassPool<T>
{
    private static readonly Stack<T[]>?[] Classes = new Stack<T[]>?[32];
    private static readonly int ElementBytes = System.Runtime.InteropServices.Marshal.SizeOf<T>();

    /// <summary>Rent count: arrays handed out and arrays that had to be allocated (diagnostics).</summary>
    public static long Rents, Allocations;

    /// <summary>An array of at least <paramref name="n"/> elements; the length is a power of two, at least <paramref name="min"/> (also a power of two).</summary>
    public static T[] Rent(int n, int min = 1024)
    {
        int len = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(Math.Max(n, min), 1));
        Rents++;
        var s = Classes[BitOperations.Log2((uint)len)];
        if (s != null && s.TryPop(out T[]? a)) return a;
        Allocations++;
        return new T[len];
    }

    /// <summary>Gives an array back; arrays whose length is not a power of two (not from <see cref="Rent"/>) and empty ones are ignored.</summary>
    public static void Return(T[]? a)
    {
        if (a == null || a.Length < 16 || !BitOperations.IsPow2(a.Length)) return;
        int c = BitOperations.Log2((uint)a.Length);
        var s = Classes[c] ??= new Stack<T[]>();
        int limit = Math.Max(8, (8 << 20) / (ElementBytes * a.Length));
        if (s.Count < limit) s.Push(a);
    }
}
