namespace VoxelKit;

/// <summary>Kinds of work whose managed allocation <see cref="StreamingAllocProbe"/> measures.</summary>
public enum AllocKind { Generate, Prepare, Rederive, Mesh, DecodeOnRead, Count }

/// <summary>
/// Diagnostic: per-job-type managed allocation of the streaming threads (<see cref="GC.GetAllocatedBytesForCurrentThread"/>
/// around each job). Off by default (<see cref="Enabled"/>); when off a job costs one static bool read. Mesh jobs include the
/// decode-on-read that happens inside them, which is also listed on its own.
/// </summary>
public static class StreamingAllocProbe
{
    /// <summary>Set before creating a <see cref="ResidencyManager"/> to record.</summary>
    public static bool Enabled;
    private static readonly long[] Bytes = new long[(int)AllocKind.Count];
    private static readonly long[] Jobs = new long[(int)AllocKind.Count];

    internal static long Begin() => Enabled ? GC.GetAllocatedBytesForCurrentThread() : 0;

    internal static void End(AllocKind kind, long start)
    {
        if (!Enabled) return;
        Interlocked.Add(ref Bytes[(int)kind], GC.GetAllocatedBytesForCurrentThread() - start);
        Interlocked.Increment(ref Jobs[(int)kind]);
    }

    private static readonly long[] MissByClass = new long[16];
    internal static void NoteMeshBufferMiss(int sizeClass) => Interlocked.Increment(ref MissByClass[sizeClass]);
    /// <summary>Mesh buffers allocated because the pool had none, per size class (16 KB &lt;&lt; class each).</summary>
    public static long[] MeshBufferMisses() => (long[])MissByClass.Clone();

    /// <summary>Total bytes and job count of a kind since the last <see cref="Reset"/>.</summary>
    public static (long Bytes, long Jobs) Get(AllocKind kind) => (Volatile.Read(ref Bytes[(int)kind]), Volatile.Read(ref Jobs[(int)kind]));

    /// <summary>Zeroes all counters.</summary>
    public static void Reset() { Array.Clear(Bytes); Array.Clear(Jobs); Array.Clear(MissByClass); }
}
