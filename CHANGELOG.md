# Changelog

## Unreleased

Performance work, phases 1 and 2 (phase 1: `VoxelWorld` and the mesher; phase 2: streaming level-of-detail terrain). See [docs/research.md](docs/research.md) for the background and
[docs/performance.md](docs/performance.md) for the measurements. Existing projects get identical output: every
change below is either internal (same meshes, same pixels, same collision) or behind a new setting that is off by
default.

### Fixed
- `VoxelWorld` now honours `Visible` (its own or a parent's): hiding the node hides the world's chunks. Before, they stayed
  drawn because they are RenderingServer instances, not child nodes. New `VoxelWorld.Layers` sets their render layers.
- `ResidencyManager.DisplayBudget`: when a parent-to-children swap was held back by the budget, the parent was still shown as a "chunk over nothing", overlapping its children for a frame and bypassing the budget in bulk. The parent now waits for its swap.

### Faster, same output (phase 1)
- Render meshes are packed on the mesh worker threads instead of the main thread (chunk copy about 0.26 to 0.02 ms per
  1 m carve).
- Region re-uploads reuse their buffers, dictionary and AO image: main-thread garbage per carve fell from about
  660 KiB to about 120 KiB, with no gen0 collections in a 200-carve run.
- Edited chunks get their own mesh until they have been idle for 2 s, so repeated edits re-upload one chunk instead of
  the whole region (`VoxelWorld.HotChunks`, on by default; turn it off if draw calls matter more while editing).
- Shader-AO mode draws all regions with one shared material per texture-array page. Changes to `variation` and
  `ao_albedo` on `Conversions.SharedMaterial` now reach the world while it runs.
- Collision face buffers are pooled, the shape data dictionary is reused, identical collision rebuilds are skipped, and
  collider build order is re-sorted only when the camera enters another chunk.
- Queued remesh jobs are re-ranked when the camera enters another chunk (near chunks after a camera jump: 17 to 2 ms).
- Debris crumbs read the world transform once per frame, upload only the used part of the MultiMesh, and get a fitted
  culling box instead of a fixed 4 km one.

### New, opt-in (phase 1, off by default)
- `VoxelWorld.CompactVertices`: 16-byte world vertices (was 36) with material values from a palette texture; same
  pixels. Projects with custom world shaders keep it off or use the new `VOXEL_COMPACT` define.
- `VoxelWorld.OcclusionCulling`: cave culling. Regions the camera cannot see through open space are drawn into shadow
  maps only. In tunnels this cut drawn primitives from about 600k to 10k in the test scene.
- `VoxelWorld.CollisionSubdivision` (1, 2 or 4): sub-chunk collision shapes so small edits rebuild less collision.
- Documented: Godot's `physics/3d/run_on_separate_thread` moves collider builds off the main thread (about 50 times
  less main-thread collider time). VoxelKit does not change the setting.

### Streaming terrain (phase 2, new node, opt-in)
`VoxelWorld` is unchanged (same upload and collision hashes). Everything in the three streaming sections is new API or behind a setting that is off by default.

- `VoxelTerrain`: streaming, level-of-detail terrain from your `IVoxelGenerator`, 9 clipmap levels out to about 10 km, level-0 collision, carving with debris and islands,
  optional cave culling, edits persisted to a save directory. See docs/voxel-terrain.md.
- `DebrisSystem.Terrain` (crumbs collide with a `VoxelTerrain`); `VoxelTerrain.LodSeams` (default on: border walls between levels, crack test scene 114 k to 0 px);
  `ShaderAo`, `CoarseShaderAo` (default on, per-level shader AO), `CoarseRegionShift` (default 1), `ClosedChunks` (default on, see below).
- Core building blocks, engine independent: `IVoxelGenerator` and the SIMD `HeightmapGenerator`; `IChunkSource` (coordinate-keyed chunk loading for `MeshScheduler`, `Islands` with
  negative coordinates); `SparseVolume` (sparse unbounded chunk store, paletted and bit-packed payloads, lock-free reads) with epoch-reclaimed buffer pools; `ClipmapLayout`,
  `ResidencyManager`, `ResidencyOptions`, `LodDownsample` (residency, generator jobs, time-sliced `Update`, off-thread packing and re-derive, keyed mesh reprioritizing, display events for
  a renderer; near-zero steady-state allocation on all threads); `ChunkRegionStore` (persistent region files for edited chunks, coarse levels cached); `IVoxelBounds` clipping and edit
  plumbing for unbounded worlds.
- Options added to existing Core types: `ResidencyOptions.ShaderAo/PackRender/CollisionSplit/MaxCollisionLevel/ClosedChunks/GeometryHash/PersistCoarseLevels`,
  `MeshScheduler.CollisionFilter` / `GeometryHash` (hash of the drawn geometry so a renderer can skip an unchanged re-mesh), `IChunkSource.OpenFacesAoSplit`, `ChunkColliders.PoolCapacity`.
  `VoxelKitStats.Terrain*` counters; `SparseVolume` edit bounds are cached instead of scanning the chunk table per edit call.

### Streaming frame time (phase 2, same output)
- Main-thread and GC work of the node at 50 m/s fell from 8.1 to 4.2 ms on average (p99 21.6 to 10.4 ms; at 300 m/s 8.3 to 3.7 ms, p99 28.9 to 12.8 ms), allocation from 1.1 GB to 126 MB
  per 30 s, gen0 collections from 20 to 4 (pooled render copies, LOD-0-only collision, geometry-hash skip of unchanged re-meshes). Details and rejected ideas in docs/streaming.md, "Harness".
- Fix: region encoding verification rejected flat regions (the engine pads a zero-thickness AABB), which silently disabled the direct encoding path (worth 2.4 ms avg at 50 m/s with seams).
- `ClosedChunks` (default true on the node, Core `ResidencyOptions.ClosedChunks`): streamed chunks are meshed with walls on all six faces, so a neighbour arriving or a level border moving
  no longer re-uploads meshes (replacement uploads 27 100 to 2 500 per 30 s flight); AO unchanged (screenshot diff: 0.006 % of pixels with shader AO). Optimized build, 50 m/s: node avg
  4.2 to 3.3 ms. Set false for the previous output.
- Residency: the layout diff after a recentre touches only the slabs that moved (was: every cell of the level and every record), evictions of hidden chunks are deferred to the update
  budget. Debug build, 50 m/s: residency update 2.4 / 6.1 ms (avg / p99) to 1.9 / 3.3 ms.
- Chunk copies and collider face buffers rent their arrays from a size-class pool (main-thread allocation of a 30 s flight 140 to 63 MB, no collections after warm-up).
- Documented ways to run the add-on optimized from the editor (docs/performance.md "Running from the editor"): `Optimize` in the Debug configuration, or `src/VoxelKit.Core` referenced as
  its own assembly (the demo: `-p:VoxelKitCoreAssembly=true`; streaming node time in a Debug build 5.4 to 3.9 ms).

### Streaming, opt-in (phase 2, off by default)
- `VoxelTerrain.AdaptiveDetail` / `AdaptiveDetailSeconds` (Core: `ResidencyOptions.FinestLevelSeconds`, `FinestLevelPolicy`, `ClipmapLayout.MinLevel`): a fast focus drops the finest LOD
  levels and brings them back when it slows down. Node time at 50 m/s with seams, optimized build: 4.2 to 0.7 ms avg, 8.6 to 3.5 ms p99. Costs level-0 collision, edits and raycasts
  while the focus is fast: see docs/voxel-terrain.md.
- `VoxelTerrain.RebaseThreshold` (metres, default 0 = off): floating origin for worlds far from the origin. The node keeps an integer origin offset and shifts it in steps of 64 voxels when
  the focus is farther than the threshold; render instances and collider bodies are moved (about 1 ms with a full residency), nothing is regenerated or remeshed, the Core and the saved
  data stay in absolute voxel coordinates. The game moves its own nodes by `-delta` in the new `OriginShifted(Vector3 delta)` event; `OriginOffset`, `OriginVoxels` and `ShiftCount`
  expose the state; `DebrisSystem.ShiftWorld(Vector3)` shifts crumbs and bodies (called by the terrain for its `Debris`). See docs/streaming.md "Floating origin". With the default 0 the
  output and behaviour are unchanged (upload and collision hashes verified).
- `ResidencyManager.DisplayBudget` / `VoxelTerrain.FrameBudgetMs` (default off): releases swaps, new chunks and replacement meshes in units under a vertex budget per update. Measured as
  not worth it (docs/streaming.md).

### New API (additive)
- `VoxelSurfaceEncoder` / `EncodedSurface` / `SurfaceTarget`: worker-thread-safe `MeshData` to surface encoder; the main thread only calls `AddTo(Rid)` (about 15 ns per vertex instead of about 100 for `FillMesh`) or `AddTo(ArrayMesh)`. Same surface as `FillMesh`; falls back to arrays when the direct format is not calibrated or unsupported. See docs/rendering.md.
- `GreedyMesher.Build(..., BoxFaces closedFaces, ...)` and `BoxFaces` flags: close chosen sides of a meshed box with walls (outside counts as empty for culling) while baked AO still reads the real neighbours, so the walls match a seamless mesh. Collision follows the walls. `BoxFaces.None` is byte-identical to the existing overload; see docs/meshing-core.md.
- `VoxelWorld`: `HotChunks`, `CompactVertices`, `OcclusionCulling`, `CollisionSubdivision`.
- `MeshScheduler`: `PackRender`, `CollisionSplit`, `Connectivity`, `Reprioritize`, static `PriorityOf`.
- `MeshData`: packed render form, grouped collision cells, chunk connectivity.
- Core: `ChunkConnectivity`, `CaveCuller`.
- Streaming (phase 2): `VoxelTerrain`, `IVoxelGenerator`, `HeightmapGenerator`, `IChunkSource`, `SparseVolume`, `ClipmapLayout`, `ClipmapOptions`, `FinestLevelPolicy`, `ResidencyManager`,
  `ResidencyOptions`, `ResidencyStats`, `DisplayEvent`, `LodDownsample`, `ChunkRegionStore`, `GenerationWorkers`; `VoxelTerrain` settings `Levels`, `Radius`, `VerticalRadius`, `LodSeams`,
  `ClosedChunks`, `CoarseShaderAo`, `CoarseRegionShift`, `AdaptiveDetail`, `RebaseThreshold`, `FrameBudgetMs`, `SavePath` and events `InitialDetailLoaded`, `Carved`, `OriginShifted`.
- `VoxelWorld`: per-chunk visibility `SetChunkVisible`, `IsChunkVisible`, `SetVisibleBox`, `ShowAllChunks`, `HiddenChunkCount` (hidden chunks are left out of their region surface: not drawn, no shadow, collision unchanged; survives edits, hot chunks and `Load`).
- `VoxelWorld.MaterialOverride` and `VoxelTerrain.MaterialOverride`: draw the chunks with your own material, live, compatible with shader AO, baked AO and compact vertices; null (default) is the stock output. See [docs/voxel-world.md](docs/voxel-world.md#material-override).
- Shader include: `VOXEL_SHADER_AO_ARRAY` and `VOXEL_COMPACT` defines. Without them `voxel.gdshaderinc` compiles as
  before.

### Tooling
- In-engine perf harness (`demo/perf`, `tools/perf/run-perf.sh`) with upload and collision hashes, verify mode,
  deterministic screenshots and `tools/perf/pngdiff.py`.
- Bench rows for allocation per carve, allocation per mesh result, edit throughput and remesh reprioritizing.
- `ArchitectureTests` keep `addons/voxelkit/Core` free of Godot types.
- Streaming harness (`--scene=stream`, docs/streaming.md "Harness"): flight at a set speed with frame and node time, holes, GC and memory; `--adaptive`, `--closed`, `--seams`,
  `--csv` / `--trace` / `--profile` diagnostics; `--rebasetest` / `--rebase` (floating origin); `--teleport` (catch-up after a 200 m and a 5 km jump); `--soak` (memory plateau over a
  long loop flight); `--drawcalls` (draw calls, primitives and GPU time per level); `--scene=seams` (LOD crack test). `tools/perf/run-perf.sh`: `OPT=1` (optimized demo build, fails when the
  direct encoding fell back to the array path), `NOBUILD=1`, `BUILD_ARGS`.
