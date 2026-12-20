# Streaming terrain: root causes of the main-thread cost

Analysis of why `VoxelTerrain` costs more main-thread time than its targets (node p99 4 ms, max 8 ms) after three
optimisation rounds. Diagnosis only: the code changes in this step are counters, a per-frame trace and experiment
switches that are off by default. `VoxelWorld` output is unchanged (`run-perf.sh 1 --hash`: upload `eb9b98aed8b2b3d1`,
collision `c30e40f2b0572d69`; 384 core tests pass).

Setup for every number: dev machine (16 cores), `--scene=stream`, 30 s flight, 8 cm voxels, 9 levels, minimized window
(frame capped near 60 fps), default settings. "Node" is `VoxelTerrain._Process` plus the renderers' pre-draw upload.
Times are avg / p99 / max in ms. "Debug" is the assembly Godot builds by default; "optimized" is the same sources built
with `-p:Optimize=true` (what an exported game runs, see cause 2).

## Summary

| # | Root cause | Kind | Evidence (50 m/s, seams on) | Measured gain of the fix or experiment |
|---|---|---|---|---|
| 0 | Flat regions failed the encoding check, so all uploads used the array path (fixed, e74aa52) | bug | old check: 7.8 / 18.8 / 23.8, every one of 33 000 uploads on the array path | 5.38 / 12.02 / 30.69 with the fix (-31 % avg, -36 % p99) |
| 1 | The streamer keeps loading levels the focus outruns; the work per second is set by the speed, and every budget is used up in every frame | design | level 0 is crossed in 0.8 s, wanted 6 600 chunks/s, generated 4 900/s (Debug; 6 400/s optimized), 69 % of frames over 4 ms | finest level 2 at 50 m/s: 1.45 / 5.88 / 13.05 (-73 % avg, -51 % p99); finest level 4 at 300 m/s: 2.15 / 7.11 / 11.80 (from 4.77 / 14.13 / 33.03) |
| 2 | The harness (and a game run from the editor) executes a Debug assembly; `AggressiveOptimization` recovers only part of it | measurement and packaging | residency 2.17 ms Debug, 0.65 ms optimized; encode 27.6 ns/vertex Debug, 7.6 optimized | optimized build: 3.70 / 7.5 / 30 (-31 % avg, -38 % p99); with cause 1 fixed too: 0.61 / 3.20 / 8.18 at 50 m/s, 0.88 / 3.74 / 8.61 at 300 m/s |
| 3 | Seam walls are added by re-meshing displayed chunks when a level border moves; a chunk's mesh depends on its neighbours | design | 117 000 re-meshes for 64 000 chunks in 30 s; 57 000 change the picture, 37 000 of those are seam walls; 28 000 replacement uploads | chunks meshed closed (walls always, no neighbour or seam re-mesh): 4.33 / 10.8 / 33 in Debug (-20 % avg), 2.83 / 6.9 / 32 optimized (-24 %) |
| 4 | No frame budget across the three consumers, and every upload is marked atomic, so the upload budget never applies | design | atomic part of pre-draw: 2.25 of 2.26 ms; p99 frame = residency 4.6 + colliders 1.5 + uploads 5.0 at once | not run (needs the swap-unit queue); bounds p99 near the budget |
| 5 | Residency rescans whole boxes on every recentre, polls all pending swaps, evicts inside swaps | design | recentre in 41 % of frames (99 % at 300 m/s); Layout 0.62 / 2.86 / 4.86, Display 0.58 / 2.07, 374 to 773 evictions in the p99 frames | two eviction experiments: no gain and a loss (see experiments); incremental diff not run |
| 6 | A region is re-encoded and re-uploaded whole for every member change, on the main thread | design | 2.06 vertices encoded per vertex shown; encode 43 % and occupancy fill 20 % of pre-draw in Debug | assembling the same bytes from per-chunk blobs: 236 ms instead of 1 953 ms per 30 s in Debug (-0.95 ms/frame); about -0.2 ms/frame optimized |
| 7 | Steady allocation on the main thread (131 MB per 30 s) | implementation | 5 collections per flight, pauses of 6 to 33 ms; every max frame is one of them | with cause 1 fixed: 69 MB, 1 to 3 collections, frame max 18 ms; pooling fix not run |
| 8 | Colliders are built by Jolt on the main thread and take their own 1.5 ms when behind | design | 132 µs per build, 0.78 ms/frame in Debug, 1.52 ms/frame optimized (the largest part there) | reordering the body calls: no gain; gone with cause 1 (no level 0 at speed) |

The first two causes explain why three rounds stalled: the rounds optimised the unit cost of work that should not be
done at that speed, measured in a build that is 1.5 to 2.4 times slower than what ships, and the second and third
rounds measured seams with the array path active (cause 0).

## 1. Baseline on perf/phase2 (with e74aa52)

Median of 3 runs, Debug build:

| | node, 50 m/s | node, 300 m/s | documented in round 3 (50 / 300 m/s) |
|---|---|---|---|
| seams on (default) | 5.38 / 12.02 / 30.69 | 4.77 / 14.13 / 33.03 | 7.9 / 19.6 / 24.6 and 6.9 / 22.6 / 35.1 |
| seams off | 4.08 / 9.79 / 38.61 | 3.55 / 12.39 / 21.76 | 4.1 / 9.7 / 37.7 and 3.6 / 12.6 / 23.6 |

Parts, median of 3:

| | residency update | events and chunk copies | colliders | pre-draw upload | frames over 4 ms / 8 ms |
|---|---|---|---|---|---|
| seams on, 50 m/s | 2.17 / 5.36 / 7.06 | 0.17 / 0.49 / 14.28 | 0.78 / 2.77 / 3.57 | 2.26 / 6.04 / 16.50 | 69 % / 13.6 % |
| seams off, 50 m/s | 1.40 / 3.52 / 5.94 | 0.15 / 0.49 / 31.54 | 1.15 / 2.88 / 4.22 | 1.38 / 4.88 / 7.24 | 45 % / 3.5 % |
| seams on, 300 m/s | 2.66 / 8.37 / 12.44 | 0.12 / 0.50 / 24.01 | 0 | 1.95 / 6.89 / 15.57 | 50 % / 13.8 % |
| seams off, 300 m/s | 2.22 / 5.85 / 10.77 | 0.08 / 0.48 / 13.64 | 0 | 1.26 / 6.36 / 9.55 | 30 % / 7.7 % |

Frame time: 16.67 avg, 17.5 to 17.9 p99 in every run; max 32 to 46 ms (one collection, cause 7), 21 to 24 ms for
seams off at 300 m/s. Holes: 0 in every run.

**Direct encoding.** `RegionSurface.FastPath` is true at flight start and at flight end in all 12 runs, and 0 of about
33 500 (seams on) or 16 900 (seams off) uploads went through `MeshAddSurfaceFromArrays`. The harness now prints both
lines ("flight start: direct encoding ..." and "flight end: ... of them through the array path N").

**What e74aa52 changed.** `--exp=strictaabb` restores the old bounds comparison:

| | node | array-path uploads |
|---|---|---|
| seams on, 50 m/s, old check (2 runs) | 7.72 / 18.24 / 24.27 and 7.83 / 19.28 / 23.33 | all (33 606 and 33 331) |
| seams on, 300 m/s, old check | 6.74 / 23.29 / 30.18 | all (26 413) |
| seams off, 50 m/s, old check | 4.03 / 9.75 / 35.70 | 0 |
| seams off, 50 m/s, array path forced (`--exp=slowpath`) | 5.46 / 16.03 / 22.23 | all (17 002) |

With seams on the warning fires before the flight starts, on a flat region of 5.12 x 0 x 5.12 m (a wall-only or
flat-top region is common once seam walls exist), and it reproduces the round-3 figures. With seams off no flat region
is among the first three verified uploads and the path stays on. So:

- e74aa52 alone is worth 2.4 ms avg and 6.8 ms p99 at 50 m/s with seams on, 2.0 and 9.2 ms at 300 m/s; nothing with
  seams off. The array path costs about 146 µs more per upload.
- The round-3 statement that seams "roughly double node time" was this bug. Seams cost 1.3 ms avg and 2.2 ms p99 at
  50 m/s in Debug (more in an optimized build, see cause 3).
- `RegionSurfaceCompact` had the same defect, because it calls the same `RegionSurface.Compare`. With `--compact=1`
  and the old check every upload used the array path and allocated 1 458 MB per 30 s (31 gen0 collections); with the
  fix the compact path stays on (0 array uploads, 4.97 / 11.00 / 29.39).

## 2. Instrumentation

- `VoxelKitStats`: ticks inside each server call of the region renderer (`SrvMeshAddTicks`, `SrvMeshClearTicks`,
  `SrvTexTicks`, `SrvInstTicks`, `SrvFreeTicks`, `SrvMeshMiscTicks`), native array creation (`SurfaceVariantTicks`),
  occupancy fill (`AoFillTicks`), counts of shows, first shows, hides, chunks per rebuilt region, array-path uploads,
  and collider time spent adding the shape of a new body.
- `SparseVolume` records why a chunk is dirty (own install, face neighbour installed or evicted, edge or corner neighbour
  installed or evicted, seam mask, edit); `ResidencyManager` counts re-mesh requests and re-mesh results by cause, and
  whether the result drew the same geometry or stayed empty.
- `StreamTest`: `--csv=path` writes one row per flight frame (63 columns: the parts, residency phases with `--profile`,
  counts, server-call times, GC pause, the time from the end of pre-draw to `frame_post_draw`). `--exp=a,b` set the
  experiment switches listed in section 5 (removed).
- (Deleted in the follow-up, section 6 item 8: the experiment switches were `internal static` fields named `Exp*` or `Debug*` in `ResidencyManager`, `ClipmapLayout`,
  `RegionSurface`, `ChunkColliders`. They existed to reproduce the numbers here.)

## 3. Cost model of a frame (seams on, 50 m/s, Debug)

Work per frame, mean over a flight: 83 chunks installed (79 generated, 3.6 uniform), 83 evicted, 119 meshes requested,
94 meshes accepted (35 first meshes, 5 replacing a mesh that waits, 54 replacing a displayed one), 70 display events,
38 chunk copies into the renderer (16 800 vertices) and 22 hides, 9 same-geometry skips, 18.5 regions rebuilt
(81 chunks, 34 600 vertices encoded), 19 occupancy layers written, 4 regions created, 4 freed, 5.7 colliders built.

Unit costs:

| Unit | Debug | Optimized |
|---|---|---|
| region rebuild, all of it | 120 µs | 62 µs |
| - encode loop | 27.6 ns/vertex (52 µs) | 7.6 ns/vertex (14 µs) |
| - native arrays for the surface dictionary | 6.9 µs | 6.3 µs |
| - `MeshAddSurface` | 20.2 µs | 20.1 µs |
| - `MeshClear` | 5.4 µs | 5.6 µs |
| - occupancy fill (46 KB layer, 9 248 row copies) | 23.2 µs | 5.2 µs |
| - `Image.SetData` + `Texture2DUpdate` | 6.8 µs | 5.9 µs |
| - create mesh instance (new region) / free (emptied region) | 3.4 / 13.9 µs | 3.0 / 14.8 µs |
| chunk copy (`CopyFrom`) | 2.7 µs | 2.8 µs |
| collider build | 132 µs | 120 µs |
| eviction (regression over frames) | 5.3 µs | 2.1 µs |
| residency update, part that does not scale with counts | 1.6 ms | 0.3 ms |

The frames (mean of the frames in the percentile window of one run; phases from a `--profile` run):

| | p50 | p99 | worst without a collection | worst |
|---|---|---|---|---|
| node | 4.93 | 11.55 | 16.78 | 20.6 to 34.1 |
| residency | 1.98 (Layout 0.36, Display 0.42, MeshRequest 0.40, Install 0.36) | 4.64 (Layout 1.94, Display 1.69, Evict 0.86) | 7.06 | |
| - installs / evictions / mesh requests | 100 / 52 / 139 | 9 / 374 / 115 | 4 / 773 / 189 | |
| events and copies | 0.14 (37 shows, 19 hides) | 0.37 (75 shows, 69 hides) | 0.52 | 14 to 28 (collection pause) |
| colliders | 0.69 (5.2 built) | 1.53 (8.1 built, 21 pending) | 2.83 | 16.0 (13.3 pause) |
| pre-draw | 2.11 | 5.01 | 6.37 | |
| - regions / chunks / vertices | 18.3 / 81 / 32 500 | 34.9 / 158 / 89 300 | 41 / 199 / 130 300 | |
| - encode (of it native arrays) | 1.02 (0.12) | 2.54 (0.25) | 3.43 (0.30) | |
| - occupancy fill / texture update | 0.45 / 0.12 | 0.75 / 0.22 | 0.88 / 0.23 | |
| - `MeshAddSurface` / `MeshClear` / frees | 0.32 / 0.08 / 0.05 | 1.05 / 0.12 / 0.19 | 1.24 / 0.15 / 0.31 | |

- The median frame is not a quiet frame: all three consumers work in it, because the backlog never empties (cause 1).
- The p99 frame is the frame after a recentre: the layout diff "runs to completion when a frame old", the swap that
  follows hides a whole slab (hundreds of chunks evicted inside the Display phase) and its uploads are all atomic.
- Every max frame is a .NET collection (6 to 33 ms) landing in whatever runs then, mostly event application.

**Server calls.** Inside `RenderingServer` calls: 1 195 ms per 30 s (add 682, texture 233, clear 143, free 101, instance 25,
material 11) = 0.66 ms/frame, 29 % of pre-draw in Debug and 56 % in the optimized build, where our own code shrinks and
the calls do not. `PhysicsServer3D` (colliders): 0.78 ms/frame. No call is slow on its own; the cost is the count.

**After the calls.** The time from the end of pre-draw to `frame_post_draw` averages 11 ms, but that includes the wait for
the 60 fps cap of the minimized window (frame = node + draw + 0.3 ms). Its floor is the engine's real work: 0.7 to 1.7 ms
in frames with 20 to 50 region rebuilds, the same as in frames with 5 to 10. So there is no hidden engine-side cost that
grows with the uploads, within what a capped harness can resolve. An uncapped (visible) window would be needed to split
that floor further.

## 4. Root causes

### 0. Bug: flat regions switched the direct encoding off (fixed in e74aa52)

See section 1. Remaining weakness: the path is global and a failure is one warning line. Follow-up: make
`run-perf.sh` fail on the warning or on `SrvSlowPathAdds > 0`, and keep the two harness lines.

### 1. Overload: levels the focus outruns are still streamed (design)

*Evidence.* Level n is a box of +-8 chunks = +-20.5 m x 2^n. At 52 m/s the focus crosses level 0 in 0.8 s and level 1 in
1.6 s; level 0 recentres 12.5 times per second, each time wanting 256 new chunks. Wanted: about 3 300 chunks/s for level
0, 1 650 for level 1, 6 600 in all. Generated: 4 900/s, with 128 jobs in flight in every frame and 1 600 to 2 100
requests waiting at the end of the flight. Level-0 coverage is 0.40. At 300 m/s levels 0 to 2 show nothing (coverage
0.00, 0.00, 0.01) but are still requested, generated, installed and evicted (38 + 20 installs and 60 evictions per
frame), and level 0 recentres in 90 % of the frames. Because the backlog never empties, the residency update (budget
1.5 ms), the colliders (2 per frame plus 1.5 ms when more than 16 wait) and the uploads each use their full allowance in
every frame: 69 % of frames are over 4 ms. In the optimized build the workers are faster too (6 400 chunks generated per
second, level-0 coverage 0.90 at 50 m/s), so at 50 m/s the streamer keeps up, and the main thread then pays for all of
it: 48 chunk copies, 21 region rebuilds and 12.6 colliders per frame. Either way the work per second is set by how many
levels the focus sweeps through, and the finest levels are the most expensive and the least seen.

*Experiment* (`--exp=minlevelN`: levels below N are not displayed or requested, level N has no hole):

| | node | residency | pre-draw | allocated, collections | frame max |
|---|---|---|---|---|---|
| 50 m/s, all levels | 5.38 / 12.02 / 30.69 | 2.17 / 5.36 | 2.26 / 6.04 | 165 MB, 5 gen0 + 1 gen2 | 33 to 37 |
| 50 m/s, finest level 1 | 2.83 / 7.48 / 14.11 | 1.23 / 3.54 | 1.50 / 4.61 | 107 MB, 3 | 24 |
| 50 m/s, finest level 2 (3 runs) | 1.45 / 5.88 / 13.05, 1.46 / 5.60 / 9.24, 1.48 / 5.84 / 15.13 | 0.63 / 2.78 | 0.76 / 3.75 | 69 MB, 3 | 17.9 to 18.8 |
| 300 m/s, all levels | 4.77 / 14.13 / 33.03 | 2.66 / 8.37 | 1.95 / 6.89 | 194 MB, 5 gen0 + 2 gen2 | 33 to 46 |
| 300 m/s, finest level 4 (2 runs) | 2.15 / 7.11 / 11.80, 2.15 / 6.92 / 9.49 | 0.92 / 3.10 | 1.16 / 4.20 | 70 MB, 1 gen0, 0 gen2 | 18 to 21 |

With finest level 2 nothing is pending at the end of the flight, coverage of level 2 is 0.98 and the median frame costs
0.75 ms. 0 holes in every run.

*Fix.* A speed-dependent finest level in `ClipmapLayout` / `ResidencyManager`: the finest level whose half extent the
focus needs at least `T` seconds to cross (`RadiusH * 32 * 2^n * VoxelSize >= speed * T`, `T` about 1.5 to 2 s:
level 0 up to about 12 m/s, level 2 at 50 m/s, level 4 or 5 at 300 m/s). Raise it at once when the speed rises, lower it
after the speed has been below the threshold for about 0.5 s. Levels below it: not desired, not requested, their records
evicted; the finest level has no hole. When it drops again the existing parent-to-children swap brings the finer levels
back (0.2 to 0.9 s, as after a stop today). Expose it as an option (`ResidencyOptions`, a `VoxelTerrain` property);
`T = 0` keeps today's behaviour.

*Risk.* No level 0 means no colliders, no edits and no voxel queries under a fast focus (at 300 m/s that is already the
case; at 50 m/s level 0 trails with 40 % coverage). A game that needs collision at speed needs a small level-0 bubble
without rendering, which is a separate feature. The experiment switch is static and applied from the start; the real
change has to handle the transition (seam masks of the new finest level, 2:1 balance, the no-hole rule) and needs the
layout tests extended to a changing finest level.

*Verify.* Stream harness at 50 and 300 m/s: node avg at or below 1.5 and 2.2 ms in Debug, requests waiting near 0,
0 holes; `--scene=seams --fly=50`; stop after a fast flight and check the fill latency of levels 0 to 2.

### 2. Debug code generation (measurement condition, packaging)

*Evidence.* The demo project, like any Godot C# project run from the editor, is compiled without optimisation, and the
add-on's sources are part of that assembly. Hot loops carry `AggressiveOptimization`, but that recovers only part: the
encode loop runs at 27.6 ns/vertex in Debug and 7.6 in the optimized build, the occupancy fill at 23 and 5 µs, and the
residency update, most of which is not attributed, at 2.17 and 0.65 ms.

| Optimized build (`dotnet build --no-incremental -p:Optimize=true`) | node | residency | colliders | pre-draw |
|---|---|---|---|---|
| seams on, 50 m/s (2 runs) | 3.73 / 7.78 / 31.14, 3.67 / 7.19 / 28.93 | 0.65 / 1.66 / 2.2 | 1.52 / 2.8 | 1.30 / 3.5 |
| seams off, 50 m/s | 2.50 / 5.09 / 40.54 | 0.50 / 1.20 | 1.15 / 2.68 | 0.69 / 2.02 |
| seams on, 300 m/s | 3.37 / 7.97 / 14.50 | 1.58 / 2.84 | 0 | 1.62 / 4.98 |
| seams off, 300 m/s | 2.65 / 6.01 / 11.10 | 1.35 / 2.71 | 0 | 1.18 / 3.53 |
| seams on, 50 m/s, finest level 2 | 0.61 / 3.20 / 8.18 | 0.19 / 0.94 | 0 | 0.37 / 2.39 |
| seams on, 300 m/s, finest level 4 | 0.88 / 3.74 / 8.61 | 0.29 / 1.31 | 0 | 0.52 / 2.63 |

Residency phases, optimized, 50 m/s: Layout 0.20 / 0.66, Display 0.16 / 0.68, Evict 0.10 / 0.48, Install 0.10 / 0.21,
MeshRequest 0.10 / 0.22. The two last rows meet the p99 target and are at the max target, with no other change.
Conditions: the optimized-build runs (this table and the optimized rows of section 5) were taken while another Godot game
was running on the machine; the Debug baseline was not. Two Debug control runs under the same load gave 5.45 / 11.84 /
27.03 and 5.68 / 12.71 / 37.03 against the quiet 5.38 / 12.02 / 30.69, so the load adds 1 to 6 % and the optimized figures
are, if anything, slightly high. They were not repeated on a quiet machine.

(One optimized seams-off run was discarded: the window was not throttled for part of it, it rendered 3 106 frames
instead of 1 800 and its per-frame figures are diluted. Every other run here has 1 798 to 1 802 frames; check the frame
count before comparing runs.)

Note that the plain `-p:Optimize=true` does nothing on an up-to-date project (MSBuild compares file times, not
properties): it needs `--no-incremental`. The first attempt here measured the Debug assembly again.

*Fix.* (a) Judge targets on the optimized build: give `run-perf.sh` a switch that builds with `--no-incremental
-p:Optimize=true` (and rebuilds Debug afterwards), and report both. (b) For games run from the editor, ship the add-on's
code optimized: a prebuilt Release assembly for `Core` (it has no engine types) referenced by the game project is the
smallest step; the Godot-side files could follow. (c) Until then, extend `AggressiveOptimization` to the residency
methods the layout scan calls (`UpdateSeam`, `NeededSeams`, `ClipmapLayout.SeamMask`, `InFootprint`, `InHole`,
`SparseVolume.Commit` / `EvictChunk` / `GatherRange`), knowing it gives less than the real thing.

*Risk.* (b) changes how the add-on is installed (a DLL next to sources); it is additive if the source layout stays valid.
Stepping through add-on code in a game's debugger gets harder.

### 3. Seam walls by re-meshing; meshes depend on neighbours (design)

*Evidence.* Installing or evicting a chunk marks its 26 neighbours dirty, and a level border that moves sets a wall bit on
the chunks along it, which bumps their version and re-meshes them. Re-mesh results during a flight (117 000 for 64 000
chunks meshed), by cause:

| Cause | Results | Same geometry | Empty before and after | Changed the picture |
|---|---|---|---|---|
| seam mask | 34 900 | 600 | 1 300 | 33 000 |
| face (and edge) neighbour installed | 27 300 | 2 400 | 16 000 | 8 900 |
| face (and edge) neighbour evicted | 23 900 | 11 500 | 9 100 | 3 300 |
| only edge or corner neighbours installed | 16 700 | 4 000 | 10 500 | 2 300 |
| became wanted again and others | 5 500 | 0 | 300 | 5 200 |
| only edge or corner neighbours evicted | 3 200 | 2 100 | 1 000 | 100 |
| seam mask together with a neighbour change | 3 900 | 100 | 200 | 3 600 |

Half of the re-meshes (59 000) change nothing: the geometry hash catches them on the main thread, so they cost worker
time, not frame time (`--exp=noevict,faceonly` skips most of them: meshes accepted 174 000 to 128 000, node unchanged at
5.3 / 12.5). The other half (57 000) reaches the renderer, and 64 % of that is seam walls. (Rows with a cause that cannot
change geometry but did, such as edge neighbours only, are requests folded into a job that also saw another change.) In the renderer: 40 400 first shows
(14.1 M vertices) and 28 000 replacement shows (16.4 M vertices), 33 500 region rebuilds, 62.7 M vertices encoded. Level-0
replacements also rebuild colliders. The layout scan evaluates the seam mask of every wanted chunk of the box on every
recentre: Layout is 0.62 / 2.86 ms with seams and 0.29 / 0.89 without.

In the optimized build the gap is the same in absolute terms: seams on 3.70 / 7.5, seams off 2.50 / 5.09 (1.2 ms avg,
2.4 ms p99, a third of the node time).

*Experiments.*

| | node (Debug) | pre-draw | replacement shows | region rebuilds | meshes accepted | vertices at first show |
|---|---|---|---|---|---|---|
| baseline | 5.38 / 12.02 / 30.69 | 2.26 / 6.04 | 28 000 | 33 500 | 174 000 | 14.2 M |
| `openmissing`: a face toward a chunk that is not resident gets a wall; no re-mesh when a neighbour arrives or leaves; seam re-mesh kept | 5.00 / 11.66 / 35.62, 5.06 / 11.83 / 35.41 | 1.96 / 5.8 | 21 000 | 30 300 | 153 000 | 14.5 M |
| `closed`: chunks that are not uniform always get walls on all six faces; no neighbour or seam re-mesh for them | 4.33 / 11.04 / 31.32, 4.33 / 10.46 / 34.76 | 1.53 / 5.4 | 2 500 | 23 300 | 133 000 | 16.9 M (+19 %) |
| seams off (cracks) | 4.08 / 9.79 / 38.61 | 1.38 / 4.88 | | 16 900 | 153 000 | |

Closed meshing gives crack-free borders for 0.25 ms more than no seams at all, where today's walls cost 1.3 ms.
Optimized build: `closed` 2.81 / 6.72 / 33.51 and 2.85 / 7.00 / 30.72, against 3.70 / 7.5 with today's walls and
2.50 / 5.09 without seams (residency 0.61, colliders 1.09, pre-draw 0.96).

*Fix.* For streaming volumes make the mesh of a chunk a function of the chunk alone: the mesher always emits the border
walls of a chunk that is not uniform (`GreedyMesher` already does this for the faces in `OpenFaces`). Then
`SetOpenFaces`, `UpdateSeam` in the layout scan, `PokeAcross` and the neighbour dirtying on install and evict are not
needed for geometry, and `MeshNeighbourWaitSeconds` can go. What still depends on neighbours is the shader-AO occupancy
border: refresh it with an occupancy-only job at low priority (the renderer already handles "same geometry, new
occupancy" with a texture write). Uniform solid chunks keep today's exact faces and seam mask (they are cheap and rarely
drawn). Edits keep dirtying neighbours. Second step, if the 19 % matters: put the six walls in their own index ranges
and let the region encode leave out the walls between two displayed chunks of one level.

*Risk.* 19 % more vertices in the surface chunks (buried quads, never visible from outside the terrain; the GPU sits at
0.4 to 0.6 ms). Coincident, opposite-facing walls of neighbours lie inside solid ground. A camera inside the terrain sees
them. `VoxelWorld` is not touched (`IChunkSource.OpenFaces` defaults to 0, `MissingNeighbor` is per volume). The experiment
does not refresh occupancy, so its AO at chunk borders is wrong; the pictures were not compared.

*Verify.* `--scene=seams` (0 cracks, balance), stream harness (meshes accepted close to chunks meshed, replacement shows
near 0), a screenshot diff of AO at chunk borders against today.

### 4. No frame budget, and every upload is atomic (design)

*Evidence.* Three consumers run one after the other with their own rules: the residency update (1.5 ms, but the layout
diff completes regardless once it is a frame old, the display evaluation is not sliced and evicts inline), the colliders
(2 per frame, plus 1.5 ms when more than 16 wait: p99 2.8 ms) and the uploads (`PlayBudgetMs` 4 ms). In play
`ApplyEvents(atomic: true)` marks every touched region atomic, so the upload budget never applies: the atomic part is
2.25 of 2.26 ms on average and 6.03 of 6.04 at p99. A plain re-mesh of a displayed chunk needs no atomicity, and a swap
only needs it within its own group (one parent and its children). The p99 frame is the three maxima together
(4.6 + 1.5 + 5.0 ms).

With cause 1 fixed the p99 frames are swap bursts: the workers deliver a slab's meshes within a few frames (47 first
meshes and 78 replacements in a frame), 23 to 29 regions are rebuilt at once (2.3 to 3.7 ms).

*Fix.* (a) Swap units: `EvaluateDisplay` releases whole units (parent plus children; a replacement; a lone show or hide)
from a ready queue until the frame's allowance of units or vertices is used; units not released stay as they are (the
parent stays displayed, no hole). The ready queue must be event driven (per parent: children wanted and children meshed,
updated in `AcceptMesh`, `MakeWanted`, `MakeUnwanted`), not a rescan: the rescan is what made the round-2 attempt slower.
(b) One budget per frame owned by `VoxelTerrain`, handed down: residency first, then uploads (at least one unit), then
colliders (at least one). (c) The layout diff stays sliced, with the starvation guard as a bound on frames rather than a
run to completion.

*Expected.* p99 near the frame budget plus one unit (a unit is one region rebuild of about 0.06 to 0.12 ms plus the
parent's region); avg unchanged. *Risk.* Longer fill under overload, parents visible longer. *Verify.* CSV trace: p99
and max of `pre_ms` and `res_ms` against the budget; holes 0; seams test.

### 5. Residency: whole-box rescans, polling, inline evictions (design)

*Evidence.* A recentre moves a box by 2 chunks on one axis, but the diff rescans the 2 048 cells of that level and of the
next one (dictionary lookup, hole test, seam mask each), then walks every record of the level for the ones outside. At
50 m/s 41 % of the frames have a recentre, at 300 m/s 99 %. Layout: 0.62 / 2.86 / 4.86 ms at 50 m/s, 1.22 / 4.61 / 6.68 at
300 m/s (Debug). `EvaluateDisplay` copies and walks all obsolete and all pending chunks whenever anything changed: 0.58 /
2.07 / 3.09 (12 ms max at 300 m/s). Evictions cost 5.3 µs each (27 lookups, version bumps and dirty marks around the
chunk) and happen in bursts inside the swap: 374 to 773 in the p99 and worst frames.

*Experiments.* `evictcap48` (limit the forced part of `DrainEvictions`): no change, the bursts are not from there.
`evictcap48` plus deferring the evictions of a swap to that queue: worse (5.72 / 16.2; Layout 1.55 / 9.6 / 21.7), because
48 per frame is below the inflow of 83, the backlog grows and the "records outside the box" pass walks all of it.

*Fix.* Incremental diff: only the slabs that entered or left the box and the hole, and the ring next to them. No pass over
all records: the leaving slab is known. Deferred evictions with a time allowance above the inflow. With cause 3 fixed the
seam work in the scan and the neighbour bumps of an eviction disappear. *Expected.* Layout to about a quarter (2 slabs of
128 chunks per level instead of 2 048 cells plus all records); the optimized build already has Layout at 0.20 / 0.66.
*Verify.* `--profile` phases, the residency bench (`VoxelKit.Bench --residency`), existing no-hole tests.

### 6. Regions are re-encoded whole, on the main thread (design)

*Evidence.* A rebuilt region has 4.4 chunks of which 2 changed, so 2.06 vertices are encoded per vertex shown. In Debug
the encode loop is 43 % of pre-draw (1 715 ms per 30 s) and the occupancy fill 20 % (800 ms: the layer is cleared and
all chunks' rows rewritten). `--exp=shadowcopy` times what assembling the same buffers from per-chunk byte blobs would
cost (one copy per stream per chunk and a vectorised index rebase): 236 ms per 30 s against 1 953 ms for the encode loop
in the same run.

*Fix.* The worker that packs a mesh (`PackRender`) writes the chunk's position, normal and attribute bytes in the server
layout (the region-relative offset follows from the chunk coordinate; the calibration tables are read-only after
`Calibrate`), and the region rebuild copies blobs and rebases indices. Occupancy: keep the region's layer buffer and
rewrite only the changed chunks' rows. *Expected.* Debug: -0.95 ms/frame of encode and about -0.3 of fill at today's
load. Optimized: about -0.2 ms/frame. Less after causes 1 and 3 remove most rebuilds, so this comes late. *Risk.* About
29 more bytes per displayed vertex of CPU memory (about 40 MB); the `VoxelWorld` hash gate must stay identical (same
bytes, made earlier).

### 7. Allocation and collections (implementation)

*Evidence.* 164 to 167 MB per 30 s, 131 MB of it on the main thread: 107 to 109 MB while applying events, 17 MB in
pre-draw, 5 to 6 MB colliders, 1 MB residency. Sampled by type: `uint[]` 36 MB, `int[]` 30 MB, `Godot.Vector3[]` 23 MB,
`byte[]` 19 MB, `ushort[]` 8 MB (chunk copies and collider face buffers), `Disposer` and `WeakReference` 19 MB (one per
native array handed to a server). 5 gen0/gen1 collections and 1 gen2 per flight, 48 to 55 ms of pause in total, single
pauses of 6 to 33 ms. Every max frame of every unshed run is one of them. The copy pool reuses objects last in, first
out, and a copy keeps arrays sized for what it held before, so a small copy that gets a large chunk reallocates four
arrays.

*Fix.* Pool the arrays by size class (rent on `CopyFrom`, return on `Remove` and on replacement) instead of pooling
copies with whatever arrays they have; same for collider face buffers (the current search looks at 16 buffers). The
round-3 attempt pooled only arrays a copy had outgrown, which are never the size the next request needs. If cause 6 is
done, the blobs replace these arrays and need the same scheme. *Expected.* 1 collection or none per flight; max frame =
the work (13 to 18 ms today, near 8 with causes 1 and 2). With cause 1 fixed the allocation is already 69 MB.

### 8. Colliders (design)

*Evidence.* 10 600 builds per 30 s at 132 µs (Debug) or 120 µs (optimized), nearly all inside Jolt (`ShapeSetData` 47 µs
when a shape is replaced, `BodyAddShape` about 125 µs for a new body, which is where the mesh shape is built). 0.78 ms per
frame in Debug; 1.52 ms in the optimized build, where residency delivers more level-0 chunks and the 1.5 ms catch-up
allowance is used in most frames: there it is the largest part of the node. 2 800 to 9 000 queued builds per flight are
skipped as identical. Seam and neighbour re-meshes of level-0 chunks rebuild their collider (closed meshing: 10 500 to
8 300 builds).

*Experiment.* `spacelast` (the body enters the space after its shape and transform are set): no change (1.15 ms/frame,
163 µs per build with and without).

*Fix.* Under the frame budget of cause 4; cause 1 removes them at speed; cause 3 removes the rebuilds. What remains is
Jolt's build time, which only `physics/3d/run_on_separate_thread` moves off the main thread (documented in
performance.md).

## 5. Experiments run

All Debug unless stated; node avg / p99 / max.

| Switch | Run | Result |
|---|---|---|
| (none) | seams on 50 m/s, median of 3 | 5.38 / 12.02 / 30.69 |
| `strictaabb` | seams on, 50 m/s, 2 runs | 7.72 / 18.24 / 24.27, 7.83 / 19.28 / 23.33 |
| `strictaabb` | seams on 300 m/s; seams off 50 m/s | 6.74 / 23.29 / 30.18; 4.03 / 9.75 / 35.70 (bug does not fire) |
| `slowpath` | seams off, 50 m/s | 5.46 / 16.03 / 22.23 |
| `--compact=1` | with fix; with `strictaabb` | 4.97 / 11.00 / 29.39; 5.29 / 12.56 / 22.55 and 1 458 MB allocated |
| `closed` | 2 runs | 4.33 / 11.04 / 31.32, 4.33 / 10.46 / 34.76 |
| `openmissing` | 2 runs | 5.00 / 11.66 / 35.62, 5.06 / 11.83 / 35.41 |
| `noevict,faceonly` | 2 runs | 5.37 / 12.90 / 41.86, 5.23 / 12.16 / 35.88 (worker load -27 %) |
| `evictcap48` | drain floor only, 2 runs | 5.39 / 12.46 / 35.27, 5.49 / 12.21 / 31.77 |
| `evictcap48` | with swap evictions deferred, 2 runs | 5.73 / 16.53 / 42.40, 5.71 / 15.96 / 25.85 (worse) |
| `spacelast` | seams off, 2 runs | 4.05 / 9.78 / 38.67, 4.06 / 9.78 / 39.01 (no change) |
| `shadowcopy` | 1 run | blob assembly 236 ms against encode loop 1 953 ms |
| `minlevel2` | 50 m/s, 3 runs | 1.45 / 5.88 / 13.05, 1.46 / 5.60 / 9.24, 1.48 / 5.84 / 15.13 |
| `minlevel1` | 50 m/s | 2.83 / 7.48 / 14.11 |
| `minlevel4` | 300 m/s, 2 runs | 2.15 / 7.11 / 11.80, 2.15 / 6.92 / 9.49 |
| `minlevel2,openmissing` | 50 m/s | 1.30 / 5.41 / 10.87 |
| (none), other game running | seams on 50 m/s, 2 control runs | 5.45 / 11.84 / 27.03, 5.68 / 12.71 / 37.03 |
| optimized build | seams on 50 m/s, 2 runs | 3.73 / 7.78 / 31.14, 3.67 / 7.19 / 28.93 |
| optimized build | seams off 50 m/s; seams on 300 m/s; seams off 300 m/s | 2.50 / 5.09 / 40.54; 3.37 / 7.97 / 14.50; 2.65 / 6.01 / 11.10 |
| optimized, `minlevel2` | 50 m/s | 0.61 / 3.20 / 8.18 |
| optimized, `minlevel4` | 300 m/s | 0.88 / 3.74 / 8.61 |
| optimized, `closed` | 50 m/s, 2 runs | 2.81 / 6.72 / 33.51, 2.85 / 7.00 / 30.72 |
| optimized, `minlevel2,closed` | 50 m/s | 0.49 / 2.91 / 11.61 |
| optimized, `minlevel4,closed` | 300 m/s | 0.66 / 3.00 / 8.72 |

Not explained: in two of the finest-level runs one frame spent 7 and 15 ms in pre-draw with no dirty region, no
collection and no event. Probably the main thread losing the CPU (minimized window, 18 worker threads); recording thread
CPU time per part, as the residency bench does, would settle it. Occupancy page growth (a texture array is recreated
with twice the layers) shows as single frames with 2.8 to 4.5 ms in `Texture2DUpdate`; reserving the page from the
layout's region count would remove them.

## 6. Plan for the follow-up

In this order; each step is measured with the stream harness in both builds, and with `--csv` for p99.

1. **Harness. DONE** (`OPT=1 tools/perf/run-perf.sh`, `NOBUILD=1`, fails on the array-path warning). Optimized-build switch for `run-perf.sh` (`--no-incremental -p:Optimize=true`, Debug rebuilt after); fail
   on the array-path warning. Report Debug and optimized side by side from now on.
2. **Speed-dependent finest level** (cause 1). **DONE** as opt-in `VoxelTerrain.AdaptiveDetail` (docs/streaming.md "Adaptive detail (measured)"). Largest gain, small code, mostly `ClipmapLayout` and the layout diff;
   decide the default `T` and what collision at speed should do.
3. **Closed chunk meshes for streaming** (cause 3). **DONE, adopted** after the screenshot check (docs/streaming.md "Closed chunk meshes"); the AO-refreshing re-meshes stay (same geometry, texture write), so the gain is -10 to -20 % node time, less than the experiment. Removes the seam and neighbour re-meshes, the seam work in the layout
   scan and the neighbour bumps; add the occupancy-only refresh.
4. **Swap units and one frame budget** (cause 4) **DONE except as a default**: incremental layout diff and deferred evictions are in and on (-23 % / -49 % residency update avg / p99 in Debug); the swap-unit budget exists (`DisplayBudget`, `FrameBudgetMs`) but did not pay (docs/streaming.md "Incremental layout diff, deferred evictions, frame budget"), so it is off, with deferred evictions and an incremental layout diff (cause 5). This
   is what bounds p99 and max.
5. **Array pooling by size class** (cause 7) **DONE** (`SizeClassPool<T>`: allocation per flight 180 to 102 MB, 0 collections after warm-up), to remove the collections that set every max frame.
6. **Optimized add-on code for editor runs** (cause 2 b) **DONE** (Core as its own optimized assembly: Debug node 5.4 to 3.9 ms; `Optimize` in the game's Debug config; more `AggressiveOptimization` measured no gain; docs/performance.md "Running from the editor"), if games are expected to hit the targets when run from the
   editor.
7. **Worker-side final encoding and partial occupancy fill** (cause 6), only if rebuilds still matter after 2 to 4.
8. Delete the `Exp*` switches used here as their fixes land. **DONE**: `ExpMinLevel` became `ClipmapLayout.MinLevel`, `closed` / `openmissing` became `ClosedChunks`, the others (`strictaabb`, `slowpath`, `shadowcopy`, `noevict`, `faceonly`, `evictcap`, `spacelast`) and `--exp=` are gone from the code. Kept: the re-mesh counters by cause (`ResidencyManager.DebugRemesh*`), the per-frame CSV trace, the `VoxelKitStats` server-call timers and the hole-sample breakdown.

Measured so far on the way there, as experiments: steps 1 and 2 give 0.61 / 3.20 / 8.18 at 50 m/s and 0.88 / 3.74 / 8.61
at 300 m/s; with step 3 as well 0.49 / 2.91 / 11.61 and 0.66 / 3.00 / 8.72 (the 11.61 is a collection pause, step 5).
Targets: p99 4, max 8.

## 7. Status after the follow-up

Done in the order of section 6 (details and measurements in [streaming.md](streaming.md): "Adaptive detail", "Closed chunk meshes", "Incremental layout diff, deferred evictions, frame budget", "Size-class array pooling"; [performance.md](performance.md) "Running from the editor"):
1 harness (`OPT=1`, `NOBUILD=1`, `BUILD_ARGS`, fails on the array-path fallback), 2 `VoxelTerrain.AdaptiveDetail` (opt-in), 3 closed chunk meshes (adopted, `ClosedChunks`, after the screenshot check), 4 incremental layout diff and deferred evictions (in), swap-unit frame budget (built, measured, off), 5 size-class pooling, 6 Core as its own optimized assembly (documented, demo switch), 8 experiment switches deleted. 7 (worker-side final encoding) was not needed: with the other steps the region encode is about 0.2 ms per frame in an optimized build.

Final numbers, 30 s flight, 8 cm voxels, 9 levels, seams on, closed meshes, node avg / p99 / max ms, holes, GC collections after the first 10 s (gen0 / gen2). Debug is the assembly Godot builds from the editor, optimized is `-p:Optimize=true` (what an exported game runs). Targets: p99 4, max 8, ~0 collections after warm-up, 0 holes.

| | Debug | optimized |
|---|---|---|
| 50 m/s, AdaptiveDetail off | 5.62 / 12.09 / 28.7, 0 holes, 1 / 0 | 2.94 / 6.13 / 29.6, 0 holes, 2 / 1 |
| 50 m/s, AdaptiveDetail on | 1.23 / 5.84 / 8.53, 0 holes, 0 / 0 | **0.52 / 2.86 / 6.82**, 0 holes, 0 / 0 |
| 300 m/s, AdaptiveDetail off | 4.91 / 13.20 / 22.6, 0 holes, 2 / 1 | 2.99 / 7.33 / 21.6, 239 hole samples (level-8 chunks at the 4 km probe ring, not yet shown), 3 / 1 |
| 300 m/s, AdaptiveDetail on | 0.89 / 6.37 / 13.8, 0 holes, 2 / 1 | **0.34 to 0.36 / 2.73 / 10.2 to 18.5**, 0 holes, 0 / 0 |

For comparison, the start of this follow-up (Debug 50 m/s: 5.38 / 12.02 / 30.7; 300 m/s: 4.77 / 14.13 / 33.0; optimized 50 m/s 3.80 / 7.28 / 31.3). With adaptive detail the optimized build meets the targets at p99 (2.7 to 2.9 ms) and, at 50 m/s, at max (6.8 ms); at 300 m/s the max is one collection or level-switch burst (10 to 18 ms). Without it the optimized p99 is 6.1 to 7.3 ms: the streamer then has to build everything the focus sweeps, and nothing short of dropping the finest levels bounded that (the swap-unit budget did not). Static seam test: 0 crack pixels; crack test in flight (`--scene=seams --fly=N`) still shows transient cracks in 8 to 20 % of frames (open meshes: 10 to 25 %). In the optimized build at 300 m/s without adaptive detail holes remain at the outermost ring (a level-8 chunk wanted, loaded and not meshed yet), with open and closed meshes alike.

What is left: the p99 of the always-everything mode (colliders 1.1 ms at 12 builds per frame, region uploads, level-8 meshing lag at the leading edge); the region encode could be done by the workers (step 7); the Godot-side upload code is still Debug in the editor (only Core can be split off); transient seam cracks while a border moves; a game that needs collision at speed needs a small level-0 bubble without rendering (separate feature).

