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
    /// <summary>Root-cause instrumentation: ticks adding the shape of a new body (and, in the experiment, entering the space); part of <see cref="ColliderBodyTicks"/>.</summary>
    public static long ColliderAddTicks;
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

    /// <summary>Streaming terrain: ticks in the renderers' pre-draw upload (all levels; runs outside VoxelTerrain._Process), and the part spent in atomic batches (swaps).</summary>
    public static long TerrainPreDrawTicks, TerrainAtomicTicks;
    /// <summary>Streaming terrain: ticks encoding region surfaces (part of the pre-draw upload), regions rebuilt and vertices encoded.</summary>
    public static long TerrainEncodeTicks, TerrainRebuilds, TerrainRebuiltVerts;
    /// <summary>Streaming terrain: ticks writing occupancy textures (shader AO) and rebuilds and vertices per level.</summary>
    public static long TerrainAoTicks;
    /// <summary>Streaming terrain: re-meshes that drew the same geometry (no region re-encode), and those of them that only needed an occupancy texture write.</summary>
    public static long TerrainSameGeometry, TerrainAoOnly;
    public static readonly long[] TerrainRebuildsByLod = new long[25], TerrainVertsByLod = new long[25];
    /// <summary>Streaming terrain: managed bytes the main thread allocated in the residency update, event application, colliders and the pre-draw upload.</summary>
    public static long TerrainAllocRes, TerrainAllocEv, TerrainAllocCol, TerrainAllocPre;

    /// <summary>Root-cause instrumentation (docs/streaming-rootcause.md): ticks inside server calls made by the region renderer
    /// (mesh clear / add surface / create + material / occupancy texture / instance create + params / frees), ticks making the native
    /// byte arrays of a surface (Variant.CreateFrom + dictionary stores), ticks filling the occupancy scratch buffer, and call counts.</summary>
    public static long SrvMeshClearTicks, SrvMeshAddTicks, SrvMeshMiscTicks, SrvTexTicks, SrvInstTicks, SrvFreeTicks, SurfaceVariantTicks, AoFillTicks;
    public static long SrvMeshAdds, SrvTexUpdates, SrvCreates, SrvFrees, SrvSlowPathAdds;
    /// <summary>Root-cause instrumentation: chunk shows (new or replaced copy) and hides applied to the renderers, vertices of shown chunks,
    /// chunks and occupancy layers of the regions rebuilt.</summary>
    public static long TerrainShows, TerrainHides, TerrainShowVerts, TerrainRebuiltChunks, TerrainAoWrites, TerrainShowsNew, TerrainShowNewVerts;
    /// <summary>Root-cause instrumentation: Stopwatch timestamp at the end of the last renderer pre-draw callback (0 = none yet).</summary>
    public static long LastPreDrawEndTs;
    /// <summary>Root-cause instrumentation (RegionSurface.DebugShadowCopy): ticks assembling a region's bytes by copying per-chunk slices and rebasing indices.</summary>
    public static long ShadowCopyTicks;

    /// <summary>Clears every counter (leaves <see cref="Enabled"/> alone).</summary>
    public static void Reset()
    {
        Applies = ApplyTicks = ArraysTicks = MeshServerTicks = FacesTicks = 0;
        Vertices = Indices = CollisionVertices = 0;
        Colliders = ColliderTicks = ColliderPickTicks = 0;
        ColliderVariantTicks = ColliderShapeTicks = ColliderBodyTicks = ColliderSkipped = ColliderAddTicks = 0;
        WorldProcessTicks = WorldFrames = BudgetHits = StarvedFrames = 0;
        CullRuns = CullTicks = 0;
        TerrainFrames = TerrainTicks = TerrainResidencyTicks = TerrainEventTicks = TerrainColliderTicks = 0;
        TerrainPreDrawTicks = TerrainAtomicTicks = TerrainEncodeTicks = TerrainRebuilds = TerrainRebuiltVerts = 0;
        TerrainAoTicks = TerrainSameGeometry = TerrainAoOnly = 0; Array.Clear(TerrainRebuildsByLod); Array.Clear(TerrainVertsByLod);
        TerrainAllocRes = TerrainAllocEv = TerrainAllocCol = TerrainAllocPre = 0;
        SrvMeshClearTicks = SrvMeshAddTicks = SrvMeshMiscTicks = SrvTexTicks = SrvInstTicks = SrvFreeTicks = SurfaceVariantTicks = AoFillTicks = 0;
        SrvMeshAdds = SrvTexUpdates = SrvCreates = SrvFrees = SrvSlowPathAdds = 0;
        ShadowCopyTicks = 0;
        TerrainShows = TerrainHides = TerrainShowVerts = TerrainRebuiltChunks = TerrainAoWrites = TerrainShowsNew = TerrainShowNewVerts = 0;
    }

    /// <summary>Stopwatch ticks to milliseconds.</summary>
    public static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>Now, in Stopwatch ticks, or 0 when disabled.</summary>
    public static long Now() => Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>Ticks since <paramref name="start"/> (0 when <paramref name="start"/> is 0).</summary>
    public static long Since(long start) => start == 0 ? 0 : Stopwatch.GetTimestamp() - start;
}
