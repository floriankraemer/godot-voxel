# Performance

This page lists the budgets and knobs that control VoxelKit's cost per frame, the counters that measure them, the
benchmark program, the memory figures given in the source, and practical tips.

All times are wall-clock times of the main thread unless a section says otherwise. Mesh workers run on other threads.

## Frame budgets and knobs

### World node

| Setting | Default | Effect on cost |
| --- | --- | --- |
| `ApplyBudgetMs` | 4 ms | Main-thread time per frame for applying finished meshes and re-uploading render regions, after the initial pass. At least one mesh is applied per frame whatever the budget. Lower it for a smoother frame and a slower picture. |
| `MaxCollidersPerFrame` | 2 | Chunk colliders rebuilt per frame after the initial pass, nearest the camera first. Each collider is a concave shape, which can be costly. |
| `CollisionSubdivision` | 1 | Opt-in: `2` or `4` splits each chunk collider into 8 or 64 cells so an edit rebuilds only the changed ones. See "Collider cost". |
| `RenderRegionShift` | 1 | Chunks per region edge as a power of two. Larger regions give fewer draw calls and bigger re-uploads after an edit. |
| `ShaderAo` | true | Shader AO costs fragment time and video memory. It gives fewer quads, so less mesh work. See [rendering.md](rendering.md#ambient-occlusion). |
| `MeshWorkers` | 0 (cores - 2, at least 1) | Mesh threads. More threads mesh faster and take more memory for scratch arrays. Leave some cores for the main thread and the game. |
| `IslandMaxVoxels` | 20 000 | Upper bound for one island fill. A bigger value means more search work per carve when a large piece is cut loose. |

During the initial pass (until `IsLoaded` is true), the world uses larger budgets so that loading finishes sooner:

| Budget | Initial pass | Steady state |
| --- | --- | --- |
| Mesh apply | 12 ms per frame | `ApplyBudgetMs` |
| Colliders | up to 14 ms after the mesh step starts, no count limit | `MaxCollidersPerFrame` per frame |
| Region re-upload | 8 ms per frame | `ApplyBudgetMs` less the mesh-apply time |

These are constants in the source. The loading screen is expected to be up during this phase.

### Debris

| Setting | Default | Effect |
| --- | --- | --- |
| `MaxCrumbs` | 4096 | Crumbs alive at once. Each crumb is updated every frame on the CPU while in flight. Resting crumbs cost nothing until they fade. |
| `CrumbSpawnBudgetPerFrame` | 1200 | Crumbs spawned in one frame. The rest of a burst is dropped. |
| `CrumbRestSeconds` | 6 s | How long resting crumbs stay before fading. |
| `MaxBodies` | 24 | Rigid debris bodies alive at once. Each is a physics body with box colliders. |
| `BodySeconds` | 12 s | Lifetime of a body. |
| `MinBodyVoxels` | 12 | Smaller pieces become crumbs, which are cheaper. |

### Scheduler limits (core)

| Constant | Value | Effect |
| --- | --- | --- |
| `MeshScheduler.ReadyMeshLimit` | 64 | Workers pause while this many results wait. |
| `MeshScheduler.ReadyByteLimit` | 48 MB | Workers pause while the waiting results hold this many bytes. |
| `MeshScheduler.PoolByteBudget` | 64 MB | Idle buffers kept for reuse. |

## `VoxelKitStats`

`VoxelKitStats` (namespace `VoxelKit.Engine`) holds performance counters for the world. It is off by default.

```csharp
VoxelKitStats.Enabled = true;   // start collecting
// ... play for a while ...
VoxelKitStats.Enabled = false;
GD.Print($"{VoxelKitStats.Applies} meshes applied, {VoxelKitStats.Ms(VoxelKitStats.ApplyTicks):0.0} ms in apply");
VoxelKitStats.Reset();          // clear the counters, keep Enabled
```

While `Enabled` is false, every probe is one static boolean test and nothing else. When it is true, the renderer also
prints one line (`REGIONS | load done: ...`) when the initial load phase ends. That line covers rebuild counts and times.

### Members

| Member | Type | Meaning |
| --- | --- | --- |
| `Enabled` | `bool` | Collect counters. Default false. |
| `Applies` | `long` | Finished meshes taken and applied. |
| `ApplyTicks` | `long` | Ticks in mesh application in total (array copy plus server calls, and the region re-upload). |
| `ArraysTicks` | `long` | Ticks building the Godot surface arrays. Part of `ApplyTicks`. |
| `MeshServerTicks` | `long` | Ticks in the region re-upload (server calls). Part of `ApplyTicks`. |
| `FacesTicks` | `long` | Ticks copying collision faces. |
| `Vertices`, `Indices` | `long` | Render vertices and indices applied. |
| `CollisionVertices` | `long` | Collision triangle vertices applied. |
| `Colliders`, `ColliderTicks` | `long` | Colliders built, and the ticks spent building them. |
| `ColliderPickTicks` | `long` | Ticks choosing the nearest pending collider. |
| `WorldProcessTicks` | `long` | Ticks in the whole world `_Process`. |
| `WorldFrames` | `long` | Calls of the world `_Process` while enabled. |
| `BudgetHits` | `long` | Frames in which the apply budget ran out before the queue was empty. |
| `StarvedFrames` | `long` | Frames during the initial pass in which no finished mesh was available although work was pending. |
| `TerrainFrames`, `TerrainTicks`, `TerrainResidencyTicks`, `TerrainEventTicks`, `TerrainColliderTicks` | `long` | Streaming terrain: `VoxelTerrain._Process` calls and ticks, split into the residency update, event application and collider building. |
| `TerrainPreDrawTicks`, `TerrainAtomicTicks` | `long` | Streaming terrain: ticks in the renderers' pre-draw upload (after `_Process`, all levels) and the part spent in atomic swap batches. Add to `TerrainTicks` for the node's true main-thread cost. |
| `TerrainEncodeTicks`, `TerrainAoTicks`, `TerrainRebuilds`, `TerrainRebuiltVerts`, `TerrainRebuildsByLod`, `TerrainVertsByLod` | `long` | Streaming terrain: region encode time, occupancy-texture write time, region rebuilds and vertices encoded (per level too). |
| `TerrainSameGeometry`, `TerrainAoOnly` | `long` | Streaming terrain: re-meshes that drew the same geometry (no re-encode) and those that only needed an occupancy write. |
| `TerrainAllocRes`, `TerrainAllocEv`, `TerrainAllocCol`, `TerrainAllocPre` | `long` | Streaming terrain: managed bytes the main thread allocated in the residency update, event application, colliders and pre-draw upload. |

Helpers:

| Method | Meaning |
| --- | --- |
| `Ms(long ticks)` | Converts Stopwatch ticks to milliseconds. |
| `Reset()` | Clears every counter. Leaves `Enabled` alone. |
| `Now()` | Stopwatch ticks now, or 0 when disabled. |
| `Since(long start)` | Ticks since `start`, or 0 when `start` is 0. |
| `SrvMeshAddTicks`, `SrvMeshClearTicks`, `SrvMeshMiscTicks`, `SrvTexTicks`, `SrvInstTicks`, `SrvFreeTicks` | Streaming diagnostics: ticks inside the region renderer's `RenderingServer` calls (add surface, clear, create and material, occupancy texture, instance create, frees). `SrvMeshAdds`, `SrvSlowPathAdds` (uploads through the array path, should be 0), `SrvTexUpdates`, `SrvCreates`, `SrvFrees` count them. |
| `SurfaceVariantTicks`, `AoFillTicks`, `ColliderAddTicks` | Ticks making the native arrays of a surface, filling the occupancy buffer, adding the shape of a new collision body. |
| `TerrainShows`, `TerrainShowsNew`, `TerrainHides`, `TerrainShowVerts`, `TerrainRebuiltChunks` | Chunk copies into the renderers (all, first shows), hides, their vertices, chunks in rebuilt regions. See [streaming-rootcause.md](streaming-rootcause.md). |

Reading the numbers:

- `BudgetHits` close to `WorldFrames` means the apply budget is the bottleneck. Raise `ApplyBudgetMs`, or lower the rate
  of edits.
- `StarvedFrames` large during loading means the mesh workers are slower than the main thread can consume. More
  `MeshWorkers` helps only up to the number of free cores.
- `ColliderTicks` growing with `Colliders` shows the concave shape cost. Lower `MaxCollidersPerFrame` to spread it out.

## The benchmark

`tools/VoxelKit.Bench` is a console program that measures the core and the scene build. It needs no Godot.

```
dotnet run -c Release --project tools/VoxelKit.Bench -- --quick
dotnet run -c Release --project tools/VoxelKit.Bench -- --json <path>
```

| Argument | Meaning |
| --- | --- |
| `--quick` | Fewer repetitions. |
| `--json <path>` | Also writes the numbers as JSON. |
| `--help` | Prints the usage. |

The exit code is 0 when every row passes. It is 1 when any row fails or is skipped. Always run in `Release`. The program
warns when a debugger is attached.

### What is measured

The benchmark builds a deterministic procedural scene: 12 x 4 x 12 chunks, that is 384 x 128 x 384 voxels, or about
30.7 x 10.2 x 30.7 m at 0.08 m. It has a noise terrain on a bedrock floor, with buildings, towers, arches, pipes and
boulders. The scene is built once and then used by all rows.

Rows and their budgets (constants in `Budgets` in `Program.cs`):

| Row | Budget | Kind |
| --- | --- | --- |
| Scene build, cold | 20 s | max |
| Scene voxels (solid), chunks, memory | none | info |
| Mesh throughput, all cores | 400 chunks per second | min |
| Mesh single-thread median and p95 | none | info |
| Mesh total vertices and triangles | none | info |
| Cache save and load, memory | load 3 s | max for load |
| Cache save and file, file size | load file 3 s | max for load |
| Carve 1 m + remesh, median | 2 frames at 120 fps (about 16.7 ms) | max |
| Carve 1 m + remesh, max, chunks remeshed | none | info |
| Island detach after pillar cut, median | 2 frames at 120 fps | max |
| Island count | none | info |
| Alloc per carve | none | info |
| Alloc per mesh result | none | info |
| Edit throughput | none | info |

The carve rows use a radius of 12.5 voxels (1 m) and a removal power that the notes describe. See the note below.

The budgets are targets for one machine profile, not fixed requirements. Change them in `Budgets` to match your frame
budget.

### Reading a result

```
VoxelKit bench (quick), <processor count> cores, <runtime>

...
N pass, M fail, K skipped, L info
RESULT: PASS | NOT PASSED
```

Each row shows its value, its budget, and a note. Use `--json` to compare runs.

### Baseline (2026-12-20)

Numbers from `--quick` on a 16-core machine with .NET 10.0.16, taken before the performance work in
[research.md](research.md). Other agents may have been building in parallel while these were measured, so treat the
numbers as approximate and compare only against runs from the same machine.

| Row | Value |
| --- | --- |
| Scene build, cold | 0.138 s |
| Scene voxels (solid) | 3,963,153 |
| Chunks non-empty / non-uniform | 323 / 323 (of 576) |
| Scene memory (approx) | 10.09 MiB |
| Mesh throughput, all cores | 12,919 chunks/s (16 workers) |
| Mesh total vertices / triangles | 447,904 / 223,952 |
| Mesh single-thread median / p95 | 0.185 / 0.338 ms per chunk |
| Cache load, memory / file | 0.021 s / 0.017 s |
| Cache file size | 0.132 MiB |
| Carve 1 m + remesh, median / max | 0.607 ms / 0.999 ms (4 chunks remeshed) |
| Island detach after pillar cut | 1.745 ms (carve itself 0.168 ms) |
| Alloc per carve | about 8.4 KB (median managed bytes on the calling thread for one `CarveSphere`, r = 12.5 voxels) |
| Alloc per mesh result | about 86 KB (all threads, includes scheduler setup, divided by chunk count) |
| Edit throughput | about 10 million voxels/s (200 spheres of r = 12.5 voxels, about 6,800 carves/s) |

The last three rows were added after the first baseline run, from a separate run on the same machine.

## In-engine harness

The core benchmark cannot see main-thread cost. `demo/perf/PerfHarness.cs` (scene `demo/perf/perf.tscn`, not part of the
add-on) builds the bench scene (`tools/VoxelKit.Bench/BenchScene.cs`, 323 chunks at 8 cm), loads it into a `VoxelWorld`
with a camera, waits for the initial pass, then carves 200 spheres (r = 1 m, deterministic points, 4 per frame, no debris)
and prints a summary from `VoxelKitStats`: main-thread apply time (total and per carve; chunk copy and region encode plus
server calls), managed bytes allocated on the main thread (`GC.GetAllocatedBytesForCurrentThread`) over the carve phase,
gen0 GC count, and average and p99 frame time (p99 of apply per frame as well).

```
tools/perf/run-perf.sh 3                      # builds the demo project, runs the scene 3 times
tools/perf/run-perf.sh 1 --carves=400 --ao=0  # extra harness args: --carves=N --per-frame=N --radius=M --ao=0|1
# cave culling: --scene=cave|bench --occlusion=0|1 --poses [--gpu-frames=N] [--cullmode=hide] (see "Cave culling" below)
```

which runs, per run:

```
Godot_v4.8-rc2_mono_win64_console.exe --path . --rendering-driver vulkan --windowed --minimized --resolution 640x360 \
    --disable-vsync res://demo/perf/perf.tscn -- --carves=200
```

Do not use `--headless` (or `--display-driver headless`) for the numbers: the dummy renderer never emits
`RenderingServer.frame_pre_draw`, so region re-uploads (`RegionSurface.Calibrate`, the encoding, the occupancy textures)
never run and only the chunk copy is measured. A minimized window with the Vulkan driver runs them for real. Frame time
is capped near 60 fps while minimized, so look at the apply figures rather than the frame average. The numbers come from
the Debug build Godot makes, which is slower than a release build.

Two hooks prove that a change does not alter what is uploaded (both internal, off by default):

- `--hash` prints a hash of the last surface bytes (vertex, attribute and index data, bounds, and the occupancy texture
  source) of every region after the run. Chunks are put in a canonical order in this mode, so the hash is the same on
  every run and can be compared between two builds of the library.
- `--sub=N` sets `CollisionSubdivision`; `--rays=<path>` casts 10,000 deterministic physics rays before and after the carves and writes the hit lists to `<path>.before` / `<path>.after` for diffing.
- `--sub=N` sets `CollisionSubdivision`; `--rays=<path>` casts 10,000 deterministic physics rays before and after the carves and writes the hit lists to `<path>.before` / `<path>.after` for diffing.
- `--verify` compares every region upload and every worker-packed mesh with the engine's own array path and with the
  per-vertex computation, and warns on a difference.

### Screenshots

`--screenshot=<path>` saves `<path>.before.png` (after loading) and `<path>.after.png` (after the carves). The after shot is
taken only once the scheduler has no pending or in-flight job, the renderer has nothing dirty, every hot chunk is merged
back and this has held for 30 frames, so repeated runs of one build give byte-identical files (checked with 3 runs; the
older harness took the shot while remeshing could still be pending and gave two different images). Compare two PNGs with

```
python tools/perf/pngdiff.py a.png b.png      # pure Python, no PIL: prints "WxH: N differing pixels, max channel diff M"
```

exit code 0 when identical, 1 when they differ, 2 for a size or format mismatch. `--compact=1` sets
`VoxelWorld.CompactVertices`. Note that `--hash` and `--verify` change the upload order or timing slightly: compare
screenshots between runs with the same flags (a `--hash --verify` baseline itself varies by 2 pixels of 1 level between runs).

### Collider cost (profiled)

Per edit the chunk collider is rebuilt with `PhysicsServer3D.ShapeSetData` (Jolt builds a mesh BVH synchronously).
Harness, 200 carves, 3 runs: colliders ~173 ms total (~0.86 ms/carve, ~270 builds, ~0.63 ms each at ~70 KiB of faces).
Split: `ShapeSetData` 98 % (~170 ms), PackedVector3Array creation ~1 %, body/transform calls ~0.5 %. The harness prints
the split (`VoxelKitStats.ColliderVariantTicks/ColliderShapeTicks/ColliderBodyTicks`).

- Done: `ChunkColliders.Queue` drops a rebuild whose triangle bytes equal the chunk's current collider (and any older
  queued rebuild). In the harness only ~3 % of results are identical (8 of ~280), so the gain is within noise; it is
  kept because it is free and exact. `--hash` now also prints a collision-vertex hash; it is the same before and after.
  The shape RID is already reused (no `BodySetShape`), and `_pending` already keeps one build per chunk per frame.
- Rejected, own worker-thread `ShapeSetData`: PhysicsServer3D is only safe from other threads when the physics thread
  model is multi-threaded (project setting, off by default); a library must not force it, and otherwise the call is
  unsafe from workers.
- Rejected, box-compound collider: a surface chunk has ~2000 triangles; its box decomposition is in the same order
  or more, so a compound of that many Jolt shapes is not expected to be cheaper (not implemented, so not measured).
  It would also change contact normals and edges.

### Compact vertices

`VoxelWorld.CompactVertices` (opt-in, see [rendering.md](rendering.md#compact-vertices-opt-in)). Debug build, bench scene,
shader AO, `--carves=400`, mean of 3 runs:

| | standard | compact |
| --- | --- | --- |
| bytes per vertex (position + attributes) | 36 | 16 |
| surface bytes for the 233,000-vertex initial load | 8.4 MB | 3.7 MB |
| encode time of the initial load | 7 to 8 ms | 4 ms |
| region encode+server / carve | 0.58 ms | 0.45 ms |
| chunk copy / carve (palette id lookup added) | 0.02 ms | 0.06 ms |
| **total apply / carve** | **0.60 ms** | **0.51 ms** |
| harness load time (`loaded in`) | about 240 ms | about 235 ms |
| screenshot difference | | 0 pixels (shader AO and baked AO, hot chunks on and off) |

`--hash` with the option off still prints `eb9b98aed8b2b3d1` (`--ao=1`) and `62bf3a94875ebdbf` (`--ao=0`), collision
`c30e40f2b0572d69`. Considered and rejected: the engine's attribute compression (24 bytes per vertex, not pixel-identical).

### Cave culling

`VoxelWorld.OcclusionCulling` (opt-in, see [rendering.md](rendering.md#cave-culling-opt-in)). Measured with
`--scene=cave --poses` (a 24 x 5 x 24 chunk rock volume, 61 x 13 x 61 m, with 24 deterministic winding tunnels, chambers and a
sunlit shaft; camera poses inside the first tunnel, an omni light on the camera plus the shadowed sun) and `--scene=bench --poses`
(the bench terrain, 6 poses outdoors and inside buildings). Demo built Debug (the core is compiled optimized), 1280 x 720 visible window, vsync off, Vulkan, GPU
and CPU render time from `RenderingServer.ViewportGetMeasuredRenderTimeGpu/Cpu`, mean of 240 frames after 30 warm-up frames.

```
GODOT --path . --rendering-driver vulkan --windowed --resolution 1280x720 --disable-vsync res://demo/perf/perf.tscn -- \
   --scene=cave --poses --occlusion=1 --screenshot=out/cave_on --gpu-frames=240   # --occlusion=0 for the baseline, --cullmode=hide for the variant
python tools/perf/pngdiff.py out/cave_off.pose0.png out/cave_on.pose0.png
```

Cave scene, camera pass (the numbers that culling can change):

| pose | instances drawn off / on | main-pass primitives off / on | GPU ms off / on (shadows-only) / on (hidden) | CPU render ms off / on |
| --- | --- | --- | --- | --- |
| 0 | 288 / 5 | 279,472 / 13,158 | 0.450 / 0.368 / 0.258 | 0.346 / 0.257 |
| 1 | 288 / 5 | 598,602 / 9,674 | 0.640 / 0.401 / 0.254 | 0.476 / 0.329 |
| 2 | 288 / 15 | 258,000 / 40,702 | 0.520 / 0.443 / 0.281 | 0.355 / 0.344 |
| 3 | 288 / 20 | 475,718 / 36,932 | 0.570 / 0.396 / 0.272 | 0.363 / 0.297 |
| 4 | 288 / 20 | 122,350 / 36,696 | 0.371 / 0.375 / 0.261 | 0.200 / 0.182 |
| 5 | 288 / 21 | 47,260 / 25,474 | 0.327 / 0.360 / 0.258 | 0.168 / 0.160 |
| 6 | 288 / 21 | 14,206 / 14,138 | 0.353 / 0.377 / 0.277 | 0.142 / 0.141 |
| 7 | 288 / 21 | 66,372 / 13,204 | 0.323 / 0.338 / 0.285 | 0.191 / 0.178 |

Reading it: culling removes 93 to 98 % of the camera-pass instances and, in the poses with a lot of hidden geometry (0 to 3), 84 to
98 % of the primitives and 15 to 37 % of the GPU time. The scene is small for this GPU (a frame costs 0.3 to 0.6 ms), so poses
with little hidden geometry (4 to 7) are within noise or slightly slower: culled instances stay in the shadow passes
(`shadow objects` unchanged: 249 to 547 draws in poses 0 to 3), and the switch to shadows-only costs nothing on its own but saves nothing there.
`--cullmode=hide` removes the shadow draws too and gives 0.25 to 0.29 ms everywhere, but changes the picture (4 of 8 poses
differ from the baseline by 6,886 to 374,624 pixels, because the hidden chunks stop casting shadows), so it is a measurement only,
not a mode. Bench terrain (outdoors): nothing is culled (65 of 65 instances in every pose, 570 to 576 of 576 chunks reached),
GPU and CPU times equal the baseline within 0.03 ms.

Cost of the feature:

| | |
| --- | --- |
| mesher, one worker, bench scene | 0.034 ms/chunk to 0.042 ms/chunk (+0.008 ms, about +25 % on the scene average; about 0.03 ms on a chunk with open space, 0 on empty or solid chunks) |
| mesher, all 16 workers | +19 % in the same run (31,500 vs 37,600 chunks/s; noisy, the pass is 8 ms long) |
| `ChunkConnectivity.Compute` alone | median 0.034 ms/chunk, p95 0.073 ms (includes the 32 KB chunk copy of the standalone call) |
| `CaveCuller.Run`, bench grid (576 chunks, all reached) | 61 us |
| `CaveCuller.Run`, cave grid (2,880 chunks, 594 reached) | 42 us |
| `CaveCuller.Run`, 8,192 open chunks (worst case) | 122 us |
| search + instance update per camera-chunk change (cave, 288 instances) | 0.48 ms (most of it the instance calls; bench 0.13 ms) |
| memory | about 11 bytes per chunk in the `CaveCuller` (connectivity, entry faces, visit stamp, queue link, visible bit) |

The search runs when the camera enters another chunk or a chunk's connectivity changes, so a camera moving inside one chunk costs nothing. While
the world loads it runs once per frame in which results arrive. Counters: `VoxelKitStats.CullRuns` and `CullTicks`.

Screenshots, opt-in on against off (same build, same poses, `pngdiff`): bench scene 6 poses, **0 differing pixels** in all;
cave scene 8 poses: 5 with 0 pixels, 3 with exactly **1 pixel** (poses 0, 1, 3) that is a seam crack in a wall, which shows the far rock
with culling off and the background with it on. The pixel's ray was checked: the first solid voxel it meets lies in a chunk
that is visible, and two off runs (and two on runs) are identical to each other, so the pixel is not noise.
With the option off `--hash` prints `eb9b98aed8b2b3d1` (upload) and `c30e40f2b0572d69` (collision), unchanged.

### Hot chunks (edited chunks get their own mesh)

Debug build, bench scene, 200 carves of r = 1 m, 4 per frame, mean of 3 runs. "Before" is `--hot=0` (internal switch that
re-uploads the whole region per edit, the previous behavior). `--cluster=8` carves inside an 8 m square (repeated edits of the
same chunks).

| Case | region encode+server / carve | total apply / carve | apply-per-frame p99 | instances at end of carving |
| --- | --- | --- | --- | --- |
| shader AO, before | 0.90 ms | 0.92 ms | 4.64 ms | 64 |
| shader AO, hot chunks | 0.66 ms | 0.69 ms | 4.29 ms | about 237 (max 262), 64 again 2 s after |
| baked AO (`--ao=0`), before | 1.07 ms | 1.10 ms | 4.96 ms | 64 |
| baked AO, hot chunks | 0.61 ms | 0.64 ms | 4.17 ms | about 237 (max 262), 64 again 2 s after |
| shader AO, `--cluster=8`, before | 0.40 ms | 0.41 ms | 3.7 ms | 64 |
| shader AO, `--cluster=8`, hot chunks | 0.26 ms | 0.27 ms | 4.2 ms | 103 |

The first edit of a chunk costs about what it did before (one region re-encode plus the chunk), so random carves spread over
the whole world gain 25 to 40 %; repeated edits in one area gain more per edit. The per-frame p99 does not improve much
because it is set by first edits. `--hash` (which merges every hot chunk back before hashing) gives the same hash as with
`--hot=0` for `--ao=1` (`eb9b98aed8b2b3d1`) and `--ao=0` (`62bf3a94875ebdbf`); `--verify` is clean.

#### Sub-chunk collision shapes (`CollisionSubdivision`, opt-in)

`CollisionSubdivision = 2` (or 4) keeps one static body per chunk but gives it one concave shape per non-empty cell of
16 (or 8) voxels. The mesher merges collision quads inside a cell only (no quad crosses a cell boundary; Core option
`collisionSplit`, `MeshData.CollisionCellEnds`), so a carve changes only the cells it touches, and
`ChunkColliders` compares each cell's triangle bytes with its current shape and skips unchanged cells. Shapes stay in
chunk-local space (identity shape transform). Emptied cells are disabled on the body, not removed.

Harness, 200 carves, mean of 3 runs, main-thread colliders total (of which `ShapeSetData`):

| Config | r = 1 m | r = 0.3 m |
| --- | --- | --- |
| subdivision 1 (default) | 179.9 ms (176.4) | 87.6 ms (85.4) |
| subdivision 2 | 158.7 ms (152.8) | 57.5 ms (54.5) |
| subdivision 4 | 185.0 ms (171.5) | 54.2 ms (50.3) |

A 1 m carve spans most 1.28 m cells of a 2.56 m chunk, so the gain is small there (-12 %); small edits gain about a third.
Subdivision 4 does not help the large carve (more, smaller shapes cost more per triangle). Total collision triangles
rise by ~5.7 % (686,856 vs 649,974 vertices; the extra quads come from the cell boundaries). Verified geometry:
10,000 deterministic rays through `PhysicsDirectSpaceState3D` (`--rays=<path>`) before and after the carves hit identical
points for subdivision 1, 2 and 4 (max difference 2e-5 m). The collision hash differs from the baseline by design
(`c14eafae3db6972a` vs `c30e40f2b0572d69`); with subdivision 1 it is unchanged. Cell seams are coplanar and share exact
vertices on the boundary, but a body with several concave shapes can in principle report a contact on an internal edge
(a "ghost" normal) for a character sliding across a cell border; keep the default if you see that.

#### Threaded physics (`physics/3d/run_on_separate_thread`)

With the project setting on (off by default), `PhysicsServer3D` runs behind a command queue: `ShapeSetData` from the main
thread is queued and the Jolt BVH build happens on the physics thread. Measured with an `override.cfg` containing
`[physics]` / `3d/run_on_separate_thread=true` (not committed; VoxelKit does not change the setting):

| Config | r = 1 m | r = 0.3 m |
| --- | --- | --- |
| subdivision 1, threaded | 3.5 ms (ShapeSetData 0.6) | 2.4 ms (0.5) |
| subdivision 2, threaded | 6.1 ms (1.1) | 3.5 ms (0.6) |

That is about 50x less main-thread collider time than the default 180 ms, so **recommended for edit-heavy games**; no
internal worker-thread path is needed (nor added). Caveats: the physics thread now owns the cost, so a very heavy edit
burst can lengthen the physics step; with the setting on, `PhysicsDirectSpaceState3D` is only accessible in
`_PhysicsProcess` (elsewhere it fails with "Space state is inaccessible right now", so do not use the harness `--rays`
option with it), and all physics callbacks and queries must follow Godot's threading rules. Subdivision adds nothing on
top when threaded; use one or the other. New colliders reach the simulation one physics step later.

### Streaming terrain

`--scene=stream` of the same harness flies a `VoxelTerrain`; the measured table, the profile of where the main thread went, what each
optimization bought and what was rejected are in [streaming.md](streaming.md#harness). The short version for a game: the cost of the node is
dominated by the region upload that runs after `_Process` (count it, `VoxelKitStats.TerrainPreDrawTicks`), by garbage (chunk copies and mesh buffers
are pooled now, about 3 MB/s remain at 50 m/s) and by one blocking gen2 collection of 30 to 35 ms every minute or so; a game with a streaming world
should set `DOTNET_GCgen0size=0x10000000` (or the runtime-config equivalent) to turn most collections into none during a flight. Hot encode
and copy loops carry `[MethodImpl(AggressiveOptimization)]` because Godot builds the game assembly in Debug, where the JIT would not optimize them.

### Running from the editor: optimized add-on code

Godot builds a C# game as `Debug` when it runs from the editor, and the add-on's sources are part of that assembly, so the JIT does not optimize any of it (`[MethodImpl(AggressiveOptimization)]` on the hot loops recovers part: the encode loop runs at 27.6 ns per vertex in Debug and 7.6 optimized). What a game can do, measured on the stream harness (50 m/s, seams on, closed meshes, no adaptive detail, node avg / p99 ms, `--scene=stream`):

| Setting | Node | Residency update | Pre-draw upload |
|---|---|---|---|
| Debug assembly, everything compiled in the game (default) | 5.4 / 11.9 | 1.96 / 3.4 | 2.1 / 6.4 |
| **Core as its own optimized assembly** (below) | 3.9 / 8.4 | 0.57 / 1.5 | 2.0 / 5.2 |
| whole game assembly optimized (`Optimize` in Debug, below), what an exported game runs | 2.9 / 5.9 | (0.65 median frame) | (0.95 median frame) |

1. **Whole assembly optimized, from the editor too.** In the game's `.csproj`:
   ```xml
   <PropertyGroup Condition="'$(Configuration)' == 'Debug'">
     <Optimize>true</Optimize>
     <DebugType>portable</DebugType>
   </PropertyGroup>
   ```
   Breakpoints keep working (symbols stay on); stepping and watching locals in optimized code is less reliable, and a `dotnet build` of an up-to-date project does not notice a changed property (build once with `--no-incremental`). This also optimizes the game's own code, which is the point for most games. The harness switch is `OPT=1 sh tools/perf/run-perf.sh ...` (builds optimized, rebuilds Debug afterwards).
2. **Only VoxelKit's Core optimized.** `addons/voxelkit/Core` has no engine types and no internal dependency from the Godot side, so it can be built as its own assembly (`src/VoxelKit.Core/VoxelKit.Core.csproj` compiles it optimized even in Debug, with symbols) and referenced instead of compiled into the game:
   ```xml
   <ItemGroup>
     <Compile Remove="addons/voxelkit/Core/**" />
     <ProjectReference Include="path/to/voxelkit/src/VoxelKit.Core/VoxelKit.Core.csproj" />   <!-- or a prebuilt VoxelKit.Core.dll as a Reference -->
   </ItemGroup>
   ```
   (the demo does this with `-p:VoxelKitCoreAssembly=true`; the Core project compiles `addons/voxelkit/Core` through a relative path, so keep `src/` next to `addons/` or reference the built DLL). The game's own code and the add-on's Godot side (chunk copies, the region encode and server calls, colliders, the nodes themselves) stay Debug. Meshing, residency, edits, storage and IO get the full optimizer; the node's main-thread time falls by 28 %. The Godot-side files cannot move the same way: the nodes are `partial` classes the Godot source generator must see in the game assembly.
3. **More `AggressiveOptimization`.** Tried on the layout, seam, eviction and display methods of the residency manager, the sparse store's `Find`/`Commit`/`EvictChunk` and the renderer's `Apply`/`Remove` (Debug build, 50 m/s): residency update 1.96 ms against 1.87 to 2.00 before, node 5.33 / 5.55 against 5.31. No measurable gain, so not kept; the hot loops that already carry it (encode, copies, mesher) stay as they were. Option 2 is what recovers it.

### Tried and rejected: row-wise carving

A fast path for `CarveSphere` and `CarveCapsule` on a `VoxelVolume` wrote each row of a carve straight into the
chunk array, raising chunk versions and marking dirty chunks once per row segment instead of once per voxel. Results
were identical to the per-voxel path (voxels, `EditResult`, dirty set, versions), but the `Edit throughput` bench row
fell from about 11.5 to 9.7 million voxels/s on an idle machine (two runs each), so it was not merged. The per-voxel
`Set` is not the bottleneck of a carve; the extra passes (removed-id buffer, inside mask) cost more than they saved.
The 8.4 KB allocated per carve comes from building the `EditResult`, not from writing voxels.

### Deferred: back-face bucket culling

Splitting each region into six per-direction surfaces and skipping the ones that face away from the camera saves vertex
work (about half the geometry when a region lies wholly on one side of a face plane), but costs up to six draw calls
per region. On the test machine the whole voxel world takes 0.4 to 0.6 ms of GPU time per frame (see the cave-culling
numbers), so there was no vertex cost to save and the extra draw calls would only add CPU work. Revisit with a far
larger view distance (phase 2) or a weak GPU, measured with the harness GPU timing.

## Memory figures

From the source comments and from the field types:

| What | Figure |
| --- | --- |
| Expanded volume chunk | 32 768 bytes of voxels, plus about 22 bytes of bookkeeping. |
| Uniform volume chunk | No voxel array. |
| `VoxelGrid` | `sx * sy * sz` bytes. |
| Mesh buffers in the scheduler pool | At most 64 MB of idle buffers (`PoolByteBudget`). |
| Results waiting to be applied | At most about 48 MB before workers pause (`ReadyByteLimit`). |
| Scheduler copy of one chunk while meshing | About 40 KB (source comment in `MeshScheduler`). |
| Mesher scratch per thread | About 70 KB, allocated once (source comment in `GreedyMesher`). |
| CPU copy of a render mesh | About 11 bytes per vertex. A world with 1.9 M render vertices keeps about 21 MB. |
| CPU occupancy of a chunk (shader AO) | 5 780 bytes. |
| Video memory of one shader-AO region of 2 x 2 x 2 chunks | About 46 KB. |
| Volume cache file | A 32-byte header, then a Deflate stream of runs or raw chunks. Size depends on the content. |

The benchmark reports the scene's approximate memory as an info row.

## Tips

Building:

- **Fill with boxes, not voxels.** `FillBox` and `Stamps.Box` turn whole chunks uniform. Per-voxel loops expand every
  chunk they touch, which costs 32 KB each.
- **Call `Compact()` after a build** that wrote voxel by voxel. It releases chunks that ended up holding one id.
- **Cache generated worlds** with `VolumeCache`. Loading a cache is much faster than rebuilding (the benchmark asks for
  under 3 seconds).
- **Build off the main thread when you can.** The voxel writer must be one thread at a time, but a generator can run on
  any thread before the volume is handed to the world.

Editing:

- **Batch edits.** Several carves in one frame produce one remesh per dirty chunk, not one per carve. The scheduler
  folds repeated requests for the same chunk.
- **Keep carve radii moderate.** A carve touches the voxels inside its shape and dirties the chunks they belong to.
  Large spheres dirty many chunks.
- **Use `Carved` to schedule expensive work.** Rebake navigation after the picture settles, not in the handler itself.
- **Use `RaycastVoxels` for per-frame queries.** It walks only the cells along the ray. Avoid `GetCollisionFaces` in
  per-frame code. It allocates a new array.

Rendering:

- **Choose the AO mode for your scene.** Shader AO gives fewer quads and costs video memory and fragment time. Baked AO
  costs more quads on flat surfaces.
- **Choose a region size.** The default of 2 x 2 x 2 chunks suits most scenes. Smaller regions re-upload less per edit.
  Larger regions draw in fewer calls.
- **Set `ShaderAo` and `RenderRegionShift` before `Load`.** They are read when a pass starts.

Debris:

- **Keep the debris caps.** Crumbs cost CPU time while they fly. Bodies cost physics time.
- **Use `MinBodyVoxels`** to turn small pieces into crumbs. A body with a few voxels is wasteful.

Frame time:

- **Watch `PendingChunks`.** Under constant edits it should return to zero between bursts.
- **Look at `BudgetHits` and `StarvedFrames`** with `VoxelKitStats` before you change anything else.

## Priority refresh after a camera jump

`VoxelWorld` calls `MeshScheduler.Reprioritize` when the camera enters another chunk cell and chunks are still pending, so
chunks near the camera are meshed before chunks that were queued when the camera was elsewhere. Bench rows (quick run,
4 workers, 323 chunks queued from one corner, focus moved to the opposite corner, time until the 27 chunks around the new
focus are meshed): 17.2 ms without `Reprioritize`, 1.9 ms with it. One call holds the scheduler lock for about 0.1 ms with
about 8000 queued entries. Numbers depend on the machine and scene.

## Notes

- The benchmark's carve rows remove voxels with power 254 (the `CarveAndRequest` helper). Sample points are chosen
  among voxels carvable at `BenchScene.CarvePower` (160). See [meshing-core.md](meshing-core.md) for the scheduler itself.
- The numbers in the source comments were not re-measured for this documentation. Run the benchmark on your target
  machine.
