using System.Diagnostics;

namespace VoxelKit.Engine;

/// <summary>
/// Performance counters of the voxel world. Off by default; set <see cref="Enabled"/> to collect them. While off, every probe is one static bool test and nothing else.
/// Main thread only. Times are Stopwatch ticks; use <see cref="Ms"/> to convert.
/// </summary>
public static class VoxelKitStats
{
    /// <summary>Collect counters. Default false.</summary>
    public static bool Enabled;

    /// <summary>Finished meshes taken from the scheduler and applied (ChunkRenderer.Apply).</summary>
    public static long Applies;
    /// <summary>Ticks in ChunkRenderer.Apply in total (surface arrays + server calls).</summary>
    public static long ApplyTicks;
    /// <summary>Ticks in Conversions.MakeSurfaceArrays (part of <see cref="ApplyTicks"/>).</summary>
    public static long ArraysTicks;
    /// <summary>Ticks in RenderingServer mesh calls (part of <see cref="ApplyTicks"/>).</summary>
    public static long MeshServerTicks;
    /// <summary>Ticks copying collision faces (CopyCollisionFaces).</summary>
    public static long FacesTicks;
    /// <summary>Render vertices and indices applied.</summary>
    public static long Vertices, Indices;
    /// <summary>Collision triangle vertices applied.</summary>
    public static long CollisionVertices;
    /// <summary>Colliders built (ChunkColliders.Build) and the ticks spent there.</summary>
    public static long Colliders, ColliderTicks;
    /// <summary>Collider build split: packed array creation, ShapeSetData, body create/transform calls; and builds skipped because the faces were unchanged.</summary>
    public static long ColliderVariantTicks, ColliderShapeTicks, ColliderBodyTicks, ColliderSkipped;
    /// <summary>Ticks in ChunkColliders.Apply's nearest-first search (the scan of the pending dictionary).</summary>
    public static long ColliderPickTicks;
    /// <summary>Ticks in the whole VoxelWorld._Process.</summary>
    public static long WorldProcessTicks;
    /// <summary>VoxelWorld._Process calls; and calls that stopped because the apply budget ran out.</summary>
    public static long WorldFrames, BudgetHits;
    /// <summary>Frames in which the scheduler had no finished mesh to give although the initial pass was running.</summary>
    public static long StarvedFrames;

    /// <summary>Cave culling searches run (see VoxelWorld.OcclusionCulling) and the ticks they took, the visibility update of the render instances included.</summary>
    public static long CullRuns, CullTicks;

    /// <summary>VoxelTerrain._Process: calls and total ticks, and the parts: ResidencyManager.Update, applying display events to the renderer (and the collision queue), building colliders.</summary>
    public static long TerrainFrames, TerrainTicks, TerrainResidencyTicks, TerrainEventTicks, TerrainColliderTicks;

    /// <summary>Clears every counter (leaves <see cref="Enabled"/> alone).</summary>
    public static void Reset()
    {
        Applies = ApplyTicks = ArraysTicks = MeshServerTicks = FacesTicks = 0;
        Vertices = Indices = CollisionVertices = 0;
        Colliders = ColliderTicks = ColliderPickTicks = 0;
        ColliderVariantTicks = ColliderShapeTicks = ColliderBodyTicks = ColliderSkipped = 0;
        WorldProcessTicks = WorldFrames = BudgetHits = StarvedFrames = 0;
        CullRuns = CullTicks = 0;
        TerrainFrames = TerrainTicks = TerrainResidencyTicks = TerrainEventTicks = TerrainColliderTicks = 0;
    }

    /// <summary>Stopwatch ticks to milliseconds.</summary>
    public static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>Now, in Stopwatch ticks, or 0 when disabled.</summary>
    public static long Now() => Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>Ticks since <paramref name="start"/> (0 when <paramref name="start"/> is 0).</summary>
    public static long Since(long start) => start == 0 ? 0 : Stopwatch.GetTimestamp() - start;
}
