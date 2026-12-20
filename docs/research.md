# Performance research

This page collects the techniques that could make VoxelKit faster or let it handle larger worlds. It ranks them,
says which ones apply to a blocky, editable, destructible engine in Godot, reviews one large external design, and
points to the roadmap that follows from it.

It is a maintainer document. Nothing here is a promise, and none of it describes shipped behavior. The numbers in
the "reported gain" column come from the sources and were measured on their hardware, not on VoxelKit. Current
VoxelKit numbers are in [performance.md](performance.md#baseline-2026-12-20).

## Summary

- VoxelKit today holds a fixed-size world fully in memory and meshes it on the CPU with greedy meshing. There is no
  streaming, no level of detail (LOD) and no compute work.
- The mesher is already fast: about 0.19 ms per chunk on one thread, and about 13,000 chunks per second on 16 workers.
  Binary greedy meshing, the best-known fast mesher, reports 50 to 200 us per chunk, so meshing speed is not the
  bottleneck.
- The limits are elsewhere: how much data is resident (a flat 32 KiB per non-uniform chunk), how far the player can
  see, what the upload path and allocations cost per edit, and how many triangles are sent for chunks that cannot
  be seen.
- The plan has three tiers. Tier 1 is cheap, local changes. Tier 2 adds opt-in streaming and LOD for large worlds.
  Tier 3 is an experimental GPU far field.
- Compatibility rule: **public API changes are additive only, and any feature that changes output (vertex format,
  culling, LOD, storage) is opt-in.** A game that updates VoxelKit and changes nothing sees the same meshes and the
  same behavior.

## Ranked techniques

Ranked by expected value for VoxelKit, highest first. "Applies" means to VoxelKit as it is: blocky voxels, runtime
edits, Godot 4 with C#, no mesh shaders and no public hardware ray tracing.

| # | Technique | Source, year | Reported gain | Applies to VoxelKit? How in Godot |
| --- | --- | --- | --- | --- |
| 1 | Streaming plus clipmap LOD (coarse chunks first, finer near the camera) | Aokana (Fang, Wang, Wang), 2025; Virtual Voxel | About 5% of the data resident in the paper's scenes; 64K^3 worlds | Yes, as an opt-in tier. A CPU octree decides which chunks to load. Coarse levels are meshed with the same greedy mesher on downsampled data. |
| 2 | Palette plus bit-packed chunk storage | Minecraft paletted containers (wiki.vg, Chunk_Format); Checchi gist | 4 to 8 times less RAM | Yes. Replaces the flat `byte[]` per chunk. A uniform chunk needs no array. Keep a separate `ulong` occupancy mask for meshing. |
| 3 | Packed 8-byte quads and vertex pulling, face-direction buckets | cgerikj/binary-greedy-meshing; Vercidium; Cubyz | Half the geometry skipped when a chunk lies entirely on one side of a face plane | Partly. Compact vertices are an opt-in mesh format decoded in the vertex shader. Direction buckets need a surface per face direction. |
| 4 | Cave culling: face-to-face connectivity per chunk, BFS away from the camera | Tommaso Checchi, 2014; Ryan Hitchman, Nov 2025; Douira (Sodium) | 50 to 99% of geometry culled in caves; the frustum refinement adds 5 to 25%; angle refinement about 11% more | Yes, opt-in. A 15-bit connectivity mask per chunk is computed on the CPU while meshing. The BFS runs per frame and sets `Visible` on chunk regions. |
| 5 | Better upload path and fewer allocations per edit and per mesh result | Profiling in this repo | Not measured in a paper | Yes. See the baseline rows `Alloc per carve` and `Alloc per mesh result`. Row-level re-upload after an edit avoids copying whole regions. |
| 6 | Binary greedy meshing (64-wide `ulong` columns, bitwise face culling) | cgerikj, v2 by Ethan Gore, MIT | 50 to 200 us per chunk, 74 us on average on one thread | Already done in spirit: VoxelKit uses 32-wide columns with AVX2 masks. Keep. |
| 7 | SIMD noise (FastNoise2) | Auburn | About 4 to 8 times over FastNoise Lite with AVX2 | Maybe. Only matters for generator jobs in tier 2. Own `Vector256` noise or P/Invoke. |
| 8 | Sparse 64-trees with a 64-bit child mask and popcount indexing | dubiousconst282, Oct 2024 (crate `tree64`) | 16,903 to 6,358 cycles per ray (about 2.7 times); 0.62 B per voxel against 1.02 for ESVO | Only for tier 3. Good for compute ray-traced far field, shadows and AO. Not for the editable near field. |
| 9 | GPU-driven multi-LOD with Hi-Z culling and indirect draws | Voxy (MCRcortex) | 10 to 100 times the view distance | Tier 3, experimental. Godot has compute through `RenderingDevice` and `draw_list_draw_indirect`. Mesh shaders do not exist in Godot, so the Nvidium variant does not apply. |
| 10 | Teardown-style marching in a fragment shader | Acko.net write-up of Teardown's frame | Not stated | Only for small debris. A box mesh with a spatial shader over a `Texture3D` works, but it is fill-rate heavy for terrain. |
| 11 | Smooth-terrain LOD (surface nets, Transvoxel) | jorisar; godot_voxel | Not applicable | No. VoxelKit is blocky. Skirts and boundary fill are enough. |
| 12 | Editing compressed volumes (HashDAG, GPU hash tables, transform-aware SVDAGs) | Careil et al. 2020; Molenaar and Eisemann, PG 2024; i3D 2025 best paper | Research-grade | No, for now. Interesting, but the cost of editing a DAG does not fit a game that edits every frame. |

Other references, read but not used: "Editing Compressed High-resolution Voxel Scenes with Attributes" (CGF 42(2),
2023), "Encoding Occupancy in Memory Location" (CGF), "Hybrid Voxel Formats for Efficient Ray Tracing"
(arXiv 2410.14128) and fVDB (arXiv 2407.01781, aimed at machine learning).

Not verified: no usable write-ups were found for the renderers of Douglas Dwyer or John Lin. A Voxagon post from
December 2024 mentions 8^3 chunks with a 3D bitmap, and was not read in detail.

## Aokana deep-dive

Aokana (Fang, Wang, Wang; ACM PACMCGIT 8(1), 2025, i3D; doi 10.1145/3728299; arXiv 2505.02017) renders worlds of up to
64K^3 voxels (about 10 billion) at about 6 ms per frame on an RTX 3060 Ti. It is the closest recent system to what a
large VoxelKit world would need, so it is worth understanding in detail, and worth being clear about where it does not
fit.

### How it works

- **World layout.** A grid of 256^3 chunks. Each chunk is its own shallow sparse voxel DAG (SVDAG) with 8 levels.
- **Nodes.** 8 to 40 bytes: a 32-bit head whose low 8 bits are the child mask, a 32-bit leaf count (used to index
  colors in depth-first order) and 0 to 8 child pointers. The deepest 4x4x4 blocks are a single 64-bit occupancy
  bitmap.
- **Colors** are stored apart from the structure, in a DFS-ordered array. Neighbouring colors are merged when they
  differ by at most 0.05 from the running average. This is lossy. Lookup is a binary search.
- **LOD.** Eight LOD-n chunks become one LOD-(n+1) chunk, still 256^3. A parent voxel exists when at least 2 of its
  8 children are solid. Its color is the average.
- **Streaming metric** (from Virtual Voxel): `LODError = ChunkSize * StreamingFactor - |center - camera|`. A positive
  value means subdivide, a negative one means load. The factor is 2.0. A CPU-side implicit octree evaluates it, and a
  coroutine descends whenever the camera enters a new chunk. Coarse levels load first. About 5% of the data is
  resident.
- **Rendering** is all compute on Vulkan: cull chunk boxes against the frustum; test 8x8 screen tiles against last
  frame's Hi-Z depth; ray march what remains with an ESVO-like traversal into a 64-bit visibility buffer
  (`InterlockedMax` over depth, normal, chunk id and voxel position); build the Hi-Z from the result; re-test the
  tiles that were culled against the new Hi-Z and march those; resolve colors per pixel.
- **Results.** 2 to 4 times faster than HashDAG above 32K^3, and up to 9 times less memory (the San Miguel scene
  at 64K^3 is about 424 MB against about 3,475 MB for HashDAG; these two figures come from a summary and were not
  checked against the paper). Disk use is higher.
- **Limits.** No runtime edits, no transparency, no collision, lossy color.

### What VoxelKit adopts

| Idea | Why it fits | Where it lands |
| --- | --- | --- |
| LOD streaming metric (Eq. 1 above) | It is cheap, has one tunable (the factor) and gives a stable split and load decision from camera distance alone. | Tier 2 chunk selection. |
| Coarse-first loading | The player sees something right away and detail fills in. It also bounds the cost of a teleport. | Tier 2 load order. |
| Downsample rule "parent exists when at least 2 of 8 children are solid" | Preserves thin walls better than "any" and removes specks better than "all". It also fixes the color rule: average the children. | Tier 2 LOD chunk generation. |
| Two-pass Hi-Z culling (cull against last frame, then re-test the culled set against the new depth) | Removes the one-frame lag artifacts of single-pass Hi-Z without a second full pass. | Tier 3 only, if a compute far field is built. |
| 4^3 blocks stored as one 64-bit mask | The same trick as our column masks. One `popcount` gives the child index. | Tier 3 tree layout, and a possible leaf format for LOD chunks. |

### What VoxelKit does not adopt

- **SVDAG ray marching for editable terrain.** A DAG shares identical subtrees, so one edit may split shared nodes
  and rewrite many parents. Aokana avoids the problem by not supporting edits. A game that digs every frame needs a
  structure that is cheap to write. The chunk grid with palette storage is that structure.
- **Lossy color merging.** VoxelKit materials carry gameplay meaning (hardness, carve power). They cannot be averaged.
- **No collision and no transparency.** Both are required here.

## Review of the external "GPU-driven pipeline" design

A long design conversation with another AI assistant proposed a GPU-driven dirty-chunk pipeline with LOD balancing, a
slab allocator, fences, and Vulkan and D3D12 adapters. Much of it is sound at the level of ideas and wrong for this
project at the level of mechanism. The review is split accordingly.

### Adopt (as CPU-side equivalents)

| Idea | How it is used |
| --- | --- |
| Two-level dirty tracking and budgeted priority work queues with aging | Chunk dirty flags plus region dirty flags; a queue ordered by distance and age so that far work cannot starve. |
| LOD hysteresis: separate split and merge distances, plus a cooldown | Stops chunks from flickering between levels at a boundary. |
| 2:1 neighbor balancing, with a diff-gated remesh of neighbors | Adjacent LOD levels differ by at most one. A neighbor is remeshed only when the shared boundary data changed. |
| A single-owner seam rule, and separate regular and transition geometry | Exactly one side of a seam draws it. Skirts live in their own buffer so a LOD change does not rebuild the chunk. |
| Slab or page allocator with power-of-two size classes and deferred reclaim | Mesh memory in a few large buffers. A freed slot waits a frame or two before reuse so the renderer is never reading it. |
| Generation tags against ABA and stale async results | A late job that finishes after its chunk changed is dropped. |
| Open-addressing spatial hash keyed by (coordinate, LOD), with an explicit state machine (loading, resident, evicting) | Late completions are discarded when the state no longer matches. |
| Velocity-lead prefetch | Load toward where the camera is going, not only where it is. |
| Eviction order "trim LOD before evict" | Lower detail first; remove a chunk only when that is not enough. |

### Reject for VoxelKit

| Idea | Reason |
| --- | --- |
| D3D12 and Vulkan barrier emitters, queue-family ownership transfers, timeline semaphores, `vkQueueSubmit2` helpers | Godot's `RenderingServer` owns synchronization. Bypassing it is fragile and not portable across Godot versions. |
| GPU free-stacks, GPU mark-and-sweep, GPU telemetry auto-scaling, GPU rehash | Meshing is on the CPU. The GPU-side bookkeeping adds complexity and failure modes without a matching gain at our scale. |
| Transvoxel | Needed for smooth voxels. VoxelKit is blocky, so skirts and boundary fill are enough. |

### Bugs noted in the conversation's code

Listed so nobody copies them.

- `TryPopPage` decrements, then checks. Concurrent pops and pushes corrupt the stack, and the `InterlockedMax`
  restore is wrong.
- `AllocateChunkSlabCS` reuses `ReclaimVertCount` as a ring cursor.
- `PushFree` writes `stack[idx + 1]` with no ordering against a concurrent pop.
- `PackKey` for the hash table uses 10-bit coordinates. It wraps beyond plus or minus 512 chunks, and a rollback
  leaves stale keys behind.
- `SolveCutoffs` can leave a bucket that only partly fits to be truncated in atomic order, so the choice inside that
  bucket is not deterministic.
- `BalanceLodStep` caps only the coarser side. That is fine in itself, but `EmitTransitionDiff` is called with LODs
  that may not have converged yet.

## Roadmap pointer

Details belong in the implementation plan. This is the shape.

**Tier 1: quick wins.** Each is local and can ship alone.

- Upload path: fewer copies from `MeshData` to the Godot mesh arrays; row-level re-upload of edited regions.
- Zero-allocation work on the hot paths: `CarveSphere` (see the `Alloc per carve` baseline) and the mesh result
  pipeline (`Alloc per mesh result`).
- Compact 8-byte vertices, **opt-in**.
- Face-direction buckets, **opt-in**. (Cave culling shipped as `VoxelWorld.OcclusionCulling`, P1.11; see rendering.md.)

**Tier 2: opt-in streaming and LOD.** For worlds larger than comfortably fit in memory.

- Palette storage per chunk, with a uniform mode and a separate occupancy mask.
- Generator jobs on worker threads, with generation tags.
- Clipmap LOD using the Aokana metric, with the "at least 2 of 8" downsample rule.
- Skirts at LOD seams, and 2:1 balancing with hysteresis.

**Tier 3: experimental GPU far field.** Either a compute ray march over a 64-tree built from LOD data, or a
Voxy-style indirect-draw path. It is a separate, clearly experimental module, and the CPU path stays the default.

### Status (2026-12-20)

**Tier 1 is done** (see [performance.md](performance.md)). **Phase 2 (tier 2) is done**: opt-in streaming and LOD for unbounded worlds, shipped as the `VoxelTerrain` node
and the Core streaming types. Numbers: [streaming.md](streaming.md#measured).

| Step | What shipped |
| --- | --- |
| 2.0 | `IChunkSource` seam: coordinate-keyed `MeshScheduler`, generic chunk loading, `Islands` with negative coordinates. |
| 2.1 | `SparseVolume`: sparse unbounded chunk store, paletted and bit-packed payloads, uniform chunks without an array, lock-free reads. |
| 2.2 | `IVoxelGenerator`, the SIMD `HeightmapGenerator`, generator bench. |
| 2.3 | `ClipmapLayout` and `ResidencyManager` (9 levels, generator jobs, time-sliced `Update`, LOD downsample with the "at least 2 of 8" rule, velocity lead, aging queues); `ChunkRegionStore` for edited chunks. |
| 2.4 | Unbounded edits and edit persistence (2.4a), the multi-level renderer (2.4b), the `VoxelTerrain` node with level-0 collision, carving, debris, cave culling window (2.4c). |
| 2.5 | LOD seams: border walls between levels (crack test 114 k px to 0). |
| (frame time) | Frame-time work on the node: pooled render copies and arrays, geometry-hash skip, LOD-0-only collision, `CoarseShaderAo`, the region-encoding fix, a root-cause analysis ([streaming-rootcause.md](streaming-rootcause.md)), `AdaptiveDetail`, closed chunk meshes, incremental layout diff with deferred evictions. Node main thread at 50 m/s: 8.1 to 4.2 ms avg in the first round, 0.5 ms avg with adaptive detail in an optimized build. |
| 2.6 | Floating origin (`RebaseThreshold`, `OriginShifted`, `OriginOffset`): worlds far from the origin without float precision loss; a shift moves transforms only (about 1.1 ms on the demo terrain), nothing reloads or re-meshes. |
| 2.7 | Harness and docs: teleport, soak and draw-call runs, the measured tables. |

(Step numbers follow the phase 2 plan; the frame-time work was added between 2.5 and 2.6 after the root-cause analysis.)

**Known limitations**
- Level borders that move cause transient seam cracks: the seam walls follow a border one remesh behind, so 8 to 20 % of the frames of a flight have a few cracked pixels (crack test, `--scene=seams`).
- When `AdaptiveDetail` lifts the finest level, there is no level-0 collision bubble: nothing collides at level 0, and edits and raycasts see only the finest level that is shown, until the focus slows down.
- The Godot-side code (everything outside `addons/voxelkit/Core/`) is compiled as Debug when the game runs from the editor. The optimized numbers need an export, `Optimize` in the Debug configuration, or Core as its own assembly
  ([performance.md](performance.md#running-from-the-editor-optimized-add-on-code)).
- Streaming at 300 m/s without adaptive detail cannot keep levels 0 to 2 filled (they fill 1 to 6 s after stopping); with adaptive detail it is hole-free but coarse.
- A teleport of several kilometres shows holes for about 0.9 s ([streaming.md](streaming.md#measured), "Teleport"); a game that jumps can hide it behind a fade.

**Phase 3 gate (GPU far field): not warranted by the numbers.** The gate asked whether the far-field cost is dominated by draw calls or vertex count. `--scene=stream --drawcalls` hides one level at a
time in a settled terrain (9 levels, 16 000 chunks displayed of which 2 636 have geometry, view out to about 5 km in each direction, `Far` 12 km, four camera yaws, mean of one frame per yaw; chunks / regions are those with geometry) and reads the renderer's counters:

| Level | Chunks / regions | Draw calls | Primitives |
| --- | --- | --- | --- |
| 0 | 395 / 99 | 108 | 96 k |
| 1 | 328 / 71 | 83 | 81 k |
| 2 | 325 / 73 | 92 | 70 k |
| 3 | 375 / 79 | 69 | 79 k |
| 4 | 320 / 80 | 45 | 44 k |
| 5 | 317 / 60 | 23 | 31 k |
| 6 | 192 / 48 | 18 | 31 k |
| 7 | 192 / 48 | 18 | 27 k |
| 8 | 192 / 48 | 18 | 24 k |
| all | 2 636 / 606 | 472 | 482 k |

The whole 9-level scene is 472 draw calls and 482 k triangles, and the GPU render time of the viewport is 0.33 ms (0.26 to 0.48 over the four yaws; 640x360, dev machine, so this is the
geometry and draw-call part, not fill rate). Levels 5 to 8, which are the far field (about 160 m to 5 km), are 77 draw calls and 113 k triangles together. Each extra level adds about 18 draw calls and 25 k
triangles for twice the view distance. The cost that grows with the view is not drawing: it is generation and meshing on the workers (about 18 000 resident chunks, 90 to 100 MB of payload, a working set of
about 1 GB) and the main-thread upload, and both are bounded by the clipmap (chunks per level are constant). A GPU far field would replace cheap draws with a large new subsystem. Revisit the decision if
a game needs a view of 50 km or more with 3D structure (overhangs, caves seen from far away, where the clipmap's closed meshes have more triangles than this heightmap), or if the clipmap's resident
memory becomes the limit on a console-class target; adding clipmap levels (`VoxelTerrain.Levels`) is the cheaper first step.

**After phase 2: consumer requests.** Raised by a game that bakes static scenes with `GreedyMesher.Build` and
`Conversions.FillMesh`. All additive; output of existing paths unchanged.

- (Done: `VoxelSurfaceEncoder`, see docs/rendering.md.) Public, worker-thread-safe `MeshData` to surface encoder, so baking off the main thread does not pay `FillMesh`'s
  ~120 ns per vertex on the main thread. Needs a stable contract on top of the runtime-calibrated direct encoder
  (`RegionSurface` / `RegionSurfaceCompact`), with the array path as fallback.
- `VoxelWorld` per-region or per-chunk visibility as public API (today only node `Visible` / `Layers` and the internal
  cave-culling hooks).
- Custom material / shader override on `VoxelWorld` (and `VoxelTerrain`), compatible with the shader variants
  (`VOXEL_SHADER_AO_ARRAY`, `VOXEL_COMPACT`).
- Mesher option that separates the cull context from the AO context: emit faces on the box boundary while still reading
  AO from the neighbours outside the box.

### Compatibility rule

- **Public API is additive.** Existing types, members and signatures keep their meaning. New behavior comes with new
  members.
- **Anything that changes output is opt-in.** That covers vertex format, culling, LOD, storage layout and the
  streaming world. Defaults stay as they are, so the same code gives the same meshes, collision and save files.
- **Cache files stay readable.** New storage formats get a new version number, and old caches still load.
- Measure against the [baseline](performance.md#baseline-2026-12-20) before and after each change.
