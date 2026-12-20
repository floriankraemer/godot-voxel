# Streaming

## Generator

`IVoxelGenerator` (in `Core/Streaming`, engine-independent) is the game-supplied terrain source for streaming worlds.

```csharp
public interface IVoxelGenerator
{
    void Generate(Int3 chunk, int lod, Span<byte> dst);
    bool TryGetUniform(Int3 chunk, int lod, out byte id) { id = 0; return false; } // default: never uniform
}
```

**Contract**

- `dst` holds 32768 ids, index `x | y << 5 | z << 10` (same as a `VoxelVolume` chunk). Negative chunk coordinates are valid.
- At LOD `L` the cell size is `s = 2^L` voxels. Cell `(x,y,z)` of chunk `c` covers world voxels `c*32*s + (x,y,z)*s` to `+s-1`.
- **Sample point:** each cell is the world function sampled at one point, not an average: the cell's min corner for `L = 0`, the min corner `+ s/2` (cell centre) for `L > 0`. A coarse cell therefore equals the fine voxel at its sample point, and coarse and fine terrain agree there.
- **Threading:** called concurrently from worker threads. Implementations must be pure and deterministic for `(chunk, lod)`, with no shared mutable state.
- `TryGetUniform` is a fast skip for sky or deep rock. It must never return true when `Generate` would produce anything else; returning false for a uniform chunk is fine.

**Sample generator: `HeightmapGenerator`**

Immutable and thread-safe. Surface height `S(x,z) = floor(BaseHeight + (2*fbm - 1) * Amplitude)` from 2D fractal value noise (lacunarity 2, gain 0.5). Layers: `y < BedrockLayers` bedrock, `y > S` air, `y == S` grass, next `DirtDepth` voxels dirt, stone below.

| Property | Default | Meaning |
|---|---|---|
| `Seed` | 1337 | noise seed |
| `BaseHeight` | 64 | mean surface, voxels |
| `Amplitude` | 48 | surface within ± this |
| `Octaves` | 5 | fBm octaves (1..16) |
| `Frequency` | 1/256 | cycles per voxel |
| `BedrockLayers` / `DirtDepth` | 2 / 3 | layer thickness |
| `Bedrock`/`Stone`/`Dirt`/`Grass` | 1/2/3/4 | palette ids |

Heights for a chunk's 32×32 columns are computed once, 8 columns at a time with `Vector256<float>` (scalar fallback, bit-identical results), then rows are filled with span fills. `TryGetUniform` uses the conservative bound `BaseHeight ± Amplitude` to answer all-air, all-stone and all-bedrock chunks.

## Sparse store: `SparseVolume`

`SparseVolume` (Core, `Core/Streaming`) is one level of detail's chunk store for a streamed world: an unbounded set of
32³ chunks addressed by signed chunk coordinates. The residency manager creates one per LOD level. It implements
`IVoxelAccess` and `IChunkSource`, so `MeshScheduler` meshes it like a `VoxelVolume`. `VoxelVolume` and `VoxelWorld` are untouched.

| Member | Thread | Meaning |
|---|---|---|
| `InstallChunk(Int3, ReadOnlySpan<byte>)` | writer | install or replace; 32768 ids in generator layout; one id throughout becomes uniform |
| `InstallUniform(Int3, byte)` | writer | install a chunk of one id (sky = 0) |
| `EvictChunk(Int3)` | writer | remove; remembers the version |
| `Set(x, y, z, id)` | writer | edit at an absolute signed voxel; ignored when the chunk is not resident |
| `TryDequeueDirty`, `DirtyCount` | writer | chunks whose mesh is out of date (installs, evicts and edits mark the chunk and its resident neighbours) |
| `TrimDecoded(maxAgeTicks)` | writer | drops decoded arrays not read for that many calls |
| `Get`, `ChunkRaw`, `ChunkVersion`, `IsResident` | any | lock-free reads |
| `ResidentChunks()`, `ResidentBounds`, `ReadChunk`, `GetStats()` | writer | enumeration, saving, memory |

**Missing chunks.** `new SparseVolume(MissingNeighbor.Air | Solid)`. A chunk that is not resident reads as empty (`Air`,
default, like the outside of a `VoxelVolume`) or as one solid id (`Solid`). For terrain streaming use `Solid`: a chunk
next to an unloaded neighbour then draws no wall toward it, so no geometry is built that the neighbour's arrival
invalidates. The price: install uniform-air chunks (`InstallUniform(c, 0)`) for sky, or the surface chunks at the top of
the loaded region lose their top faces. With `Air` the border faces are drawn and rebuilt when the neighbour arrives.
`Get` returns 0 for a missing chunk in both modes. A mesh result for a chunk evicted while its job ran can still be
delivered; drop results for non-resident chunks.

**Coordinates.** `Size` is `int.MaxValue` per axis. Voxel coordinates are absolute and signed. `Stamps` and `VoxelEdit` clip to the
box of the resident chunks (`IVoxelBounds`, negative coordinates included), so a write into a chunk that is not resident is a no-op
(see Editing and persistence). `ResidentBounds` gives the box of loaded chunks in chunk coordinates.

**Concurrency design.** The writer thread changes the store; mesher threads read without locks.

- *Table.* Open addressing over `Slot` references (the slot holds its coordinate: a probe is one reference read and
  three compares, nothing boxed). Buckets change with single volatile stores. A resize builds a new table and publishes it
  with one volatile store; the old one is never written again, so a reader holding it sees a consistent older picture.
- *Slots and payloads.* A slot is never reused. Its data is one `Payload` object (uniform id, packed form, or array)
  replaced as a whole. Only array voxels (edits) and the solid count change in place. A decoded array made by any thread
  is published with a compare-exchange, so all threads share one.
- *Sequence lock.* The same odd/even protocol as `VoxelVolume` ([meshing-core.md](meshing-core.md)). Install and evict
  write the 3×3×3 neighbourhood: odd before, even after, with the table change (insert, remove, resize) inside the window.
  So a reader with a stale table (without a new neighbour, or with an evicted one) fails the version check.
- *Per-coordinate monotonic versions.* An evicted chunk's last version goes into a side table (capped by
  `MaxEvictedVersions`; on overflow the table is cleared and a floor above all dropped versions is kept). A reinstalled
  slot starts above it, so a mesh job from before the eviction can never match (no ABA). A non-resident chunk reads
  version 0; resident versions are at least 2.

**Payload at rest.** Palette plus bit-packed indices (`PackedChunk`): 1 bit (2 ids), 2 bits (3-4), 4 bits (5-16), in whole
bytes so an index never straddles one; one id = uniform (0 bits, no array); more than 16 ids = the plain array (8 bits).

Three designs were measured (4608 generated chunks from `HeightmapGenerator`, LOD 0-3, 24×24 columns per level, 1141 of them
uniform, release build, 16 cores):

| | Memory, 4608 chunks | Per non-uniform chunk | Cost |
|---|---|---|---|
| (a) plain arrays | 109 MB | 32.2 KB | install 5.4 us |
| (b) packed at rest, decoded on first read | 28 MB (136 MB if every chunk is decoded) | 8.3 KB | install 24 us, decode 15 us per chunk |
| (c) mesher reads packed | like (b) | | needs a second mesher input path |

Chosen: (b). The 32 KB-array `ChunkRaw` contract stays; a packed chunk decodes on the first read from any thread, and the
array stays with the chunk until `TrimDecoded` drops it (call it once per frame or second with an age of a few
seconds' worth of ticks). Edited chunks keep their array and are packed again on trim. Mesh throughput on LOD 0 terrain
(2304 chunks): `VoxelVolume` 448k chunks/s, `SparseVolume` warm 317k, cold (every array decoded in the pass) 205k. `Get`:
14.5 ns (2.7 ns for `VoxelVolume`); `Set` on a decoded chunk: 96 ns. `new SparseVolume(packed: false)` selects (a).

## Persistence: `ChunkRegionStore`

Streaming worlds regenerate unedited chunks, so only **edited** chunks are saved. `ChunkRegionStore` (Core, `Core/IO/`, no Godot types) keeps them in region files. It is opt-in and does not touch `VolumeCache` or `SparseVolume`.

```csharp
using var store = new ChunkRegionStore("/absolute/dir");   // Godot: ProjectSettings.GlobalizePath("user://world")
store.Save(chunk, data32768);
if (store.TryLoad(chunk, dst32768)) { /* use saved chunk */ } else { /* generate */ }
store.Delete(chunk);      // edit restored the generated state
store.Flush();            // fsync
```

**Files.** One file per region of 16 x 16 x 16 LOD-0 chunks (`RegionSize`, 1..32), named `r.{x}.{y}.{z}.vkr` with signed region coordinates (floor division of the chunk coordinate), in the directory you pass. Pass an absolute, globalized path, not `user://`. Save games: copy the directory. `.tmp` files are leftovers of an interrupted compaction and are deleted at open; `.corrupt` files are region files with an unusable header, moved aside.

**Format (version 1, little endian).** 16 byte header: magic `VKR1`, format version, region size. Then an append-only log of records: 16 byte record header (magic, local chunk index, tag, payload length, CRC-32 of header and payload) and the payload. A later record for a chunk supersedes earlier ones; tag `0xFF` is a delete. The index is rebuilt at open by walking record headers. Payload encodings: uniform (1 byte), run-length, palette (2..16 ids, 1/2/4 bits per voxel, like `PackedChunk`), raw; the smallest wins, then Deflate (fastest) is kept when 10% smaller or better.

**Size and speed** (bench, heightmap terrain chunks edited by 1 m carves, 67 chunks, this machine): Deflate on: 1170 bytes/chunk, save 94 us, load 26 us. Deflate off: 3671 bytes/chunk, save 94 us, load 14 us. Raw is 32768. Deflate is the default (`Deflate = false` trades 3x disk for 2x faster loads). Byte figures include superseded records, so they are an upper bound.

**Thread contract.** All members may be called from any thread. One lock serialises file access; encoding, decoding and CRC checks run outside it. A concurrent Save and TryLoad of one chunk return the old or the new data, never a mix. Intended use: one IO worker, with the main thread only handing it work. `Save` can throw `IOException` (disk full); load never throws for bad data.

**Durability.** A record is one positional write, so a crash tears at most the last record of a file; at open it fails its length/CRC check and is cut off, everything before it stays readable. A corrupt record in the middle is skipped by resyncing on the next CRC-valid record; a record whose CRC fails at load counts as missing (`TryLoad` returns false) and is reported through `Log`. Compaction runs when more than half of a file is superseded data (and at least 64 KiB): live records are written to `.tmp`, flushed, then atomically moved over the region file. Without `Flush()` data survives a process crash but not necessarily power loss. Up to `MaxOpenRegions` (16) region files are kept open, least recently used closed first.

## Residency and LOD

`ResidencyManager` (Core, `Core/Streaming`, no Godot types) turns a moving focus into a stream of "show this mesh / hide that
chunk" events. A renderer node (later step) only uploads what it is told.

```csharp
var res = new ResidencyManager(generator, palette, new ResidencyOptions { VoxelSize = 0.08f });
// every frame, main thread:
res.Update(cameraPosition, cameraVelocity, delta);
foreach (var e in res.Events)
    if (e.Show) Upload(e.Lod, e.Chunk, e.Mesh!);   // mesh valid until the next Update; replaces a shown chunk's mesh
    else Remove(e.Lod, e.Chunk);
```

**Clipmap.** Level n has cells of 2^n voxels, so a chunk covers 32 * 2^n voxels. Every level shows a box of +-8 chunks
horizontally and +-4 vertically (`ClipmapOptions`, 9 levels by default) minus a hole where the next finer level shows. Box
centres are always even, so the hole is made of whole coarse chunks and the 8 children of a chunk tile it exactly. A level
may only be centred where the finer box, halved, is at least one chunk inside it (`|c(n) - c(n-1)/2| <= R/2 - 1`); the
shell is therefore at least one chunk thick everywhere, and **two face-adjacent chunks never differ by more than one level**
(`ClipmapLayout.FacesBalanced`, tested for random and walked foci). Hysteresis: a level keeps its centre while the focus
is within 1.5 of its own chunks of it; level 0 recentres every 2 chunks of travel at the earliest, level n every 2 * 2^n.

**Residency states** per (chunk, level): Requested, Generating, Installed, Meshed, Displayed, Evicting. Chunks that move into a
hole stay resident (not meshed) until they leave the box, so the trailing edge does not regenerate them. Priority is coarse
levels first (no holes at the horizon), then distance from `focus + velocity * LeadSeconds` (clamped to `MaxLeadMetres`),
with an aging boost. Per-Update budgets: `MaxUniformPerUpdate`, `MaxInstallsPerUpdate`, `MaxGeneratorJobs` in flight,
`MaxMeshRequestsPerUpdate`, and the time budget `UpdateBudgetMs` (see Frame budget).

**Uniform chunks** (`IVoxelGenerator.TryGetUniform`) are installed on the main thread without a job; the stores use
`MissingNeighbor.Solid`, so sky chunks are installed as uniform air and a missing neighbour (a hole, the outer edge) adds no
border faces. Air chunks are never meshed.

**Stale results.** Each request has a generation number. A generator result is installed only if its record still exists
with that number and is still Generating (`StaleGenerationsDropped` counts the rest). A finished mesh is accepted only if the
chunk is still resident, has a mesh pending and is wanted: `SparseVolume` reports version 0 for an evicted chunk, so the
scheduler still delivers the mesh of a chunk that was evicted during the job, and it is dropped here (`StaleMeshesDropped`).

**No holes.** A displayed chunk that is no longer wanted stays until everything that replaces it is ready: all wanted finer
chunks inside it are meshed (then it is hidden and they are shown in the same Update), or the wanted coarser chunk that covers it
is meshed. Chunks that leave the outermost level are hidden at once. The tests fly and teleport a focus with delayed,
out-of-order generation and meshing and check after every Update that displayed chunks never overlap and no sample point
that was covered and is still inside the outermost level becomes uncovered.

**Execution.** One `MeshScheduler` serves all levels: the levels are presented as one `IChunkSource` with key
`(x, y + lod * 2^24, z)` (mesh output is chunk-local, so the offset never reaches it), which gives one worker set and one
priority order instead of nine thread sets. Generator jobs run on a small `GenerationWorkers` pool (2 threads by default,
or your own `IGenerationExecutor`); the manager keeps the waiting jobs in per-level priority lists and only posts
`MaxGeneratorJobs` at a time. A shared lane inside the mesher workers was rejected: it puts generator code (and a slow
generator) into the mesher's hot loop and its priority heap. Mesh positions are chunk-local at the base voxel size: place a
level-n chunk at `chunk * 32 * 2^n * VoxelSize` and scale it by 2^n.

**Edits.** Edit `res.Volume(0)` (dirty chunks are remeshed automatically), then `res.NotifyEdited(lod0Chunk)`. Ancestors are
re-derived lazily, lowest level first, `MaxRederivePerUpdate` per Update: each resident child is downsampled into its octant of
the parent by `LodDownsample` (a parent cell is solid when at least 2 of its 8 child cells are solid; its material is the most
common solid child material, ties to the lowest id); octants without a resident child keep the parent's data, taken from the
generator (in the re-derive job on the executor) when the parent was not resident. A parent that is evicted later is regenerated without
the edit until the persistence step feeds saved children back in.

**Frame budget.** `ResidencyOptions.UpdateBudgetMs` (default 1.5, 0 = unlimited) bounds the work of one `Update`. The stages stop at a share
of the budget and resume next frame: the layout diff (35%; scans each recentred level's box in slices, then the records outside
it; a diff that is already a frame old runs to completion, so it cannot starve), installs and uniform probes (60%), mesh requests
(85%; one batched `MeshScheduler.RequestBatch` call under a single lock). Every stage makes some progress per `Update`, so a tiny
budget only slows streaming down. Display decisions wait until the layout diff is complete (a half-applied diff could show a
coarse chunk next to its still-displayed children); the swap evaluation itself is atomic and not sliced, and over budget it
waits at most one `Update`. **Eviction** is queued by the layout diff and drained last, with the time that is left but at least
`16 + backlog / 4` per `Update`, so the backlog shrinks geometrically and memory stays bounded. `SparseVolume.Reserve` pre-sizes each
level's table from the layout (no growth on a hot frame).

**Off the main thread.** A generator job packs its chunk (`SparseVolume.Prepare`: uniform detection, palette and bit packing)
and the main thread only publishes it (`InstallPrepared`). Re-deriving a parent after `NotifyEdited` is a job on the same
executor (generate the parent if it is not resident, downsample the resident children, pack); the main thread publishes the
result if the parent is still the one the job started from, otherwise the chunk is derived again. One job per chunk at a time, and a
level starts only when the levels below are done, as before. **This changes when an edit's ancestors update**: they appear after the
job has run, so a test or a game that wants them synchronously pumps `Update` until `Settled`.

**Mesh priority.** When the focus crosses a level-0 chunk the manager calls `MeshScheduler.Reprioritize(Func<Int3,int>)`, so queued mesh
jobs follow the camera (the keyed overload is for sources whose keys are not plain chunk coordinates). Mesher worker threads run
below normal priority, like the generator threads.

**Neighbours before the first mesh.** A chunk that has never been meshed waits while a face neighbour of its level is still
requested or generating (`MeshNeighbourWaitSeconds`, default 0.25 s, 0 = off), instead of being meshed again when each neighbour arrives.
Measured: about 20% fewer mesh jobs at 50 m/s, no change in the displayed count; at 300 m/s generation is the limit and the rule
neither helps nor hurts.

**Profiling.** `ResidencyOptions.ProfilePhases` makes `ResidencyManager.PhaseTicks` report Stopwatch ticks per `ResidencyPhase`
(Layout, Evict, Sort, Uniform, Dispatch, Install, Rederive, MeshRequest, TakeMeshes, Display; Sort and Evict are also part of
the phase that called them). `dotnet run -c Release --project tools/VoxelKit.Bench -- --residency` prints the split of the p50,
p99 and five worst frames, with thread CPU cycles, GC pause and allocation of each, and a 500 us spin as a control for OS jitter.
`ResidencyStats` also has `MeshesAccepted`, `ChunksMeshed` (their ratio is remeshes per chunk), `StaleMeshes`, `WaitingToShow`,
`Obsolete`, `EvictBacklog`, `WaitingForNeighbours`.

**What limited the tail, and the fix.** The long frames of the old numbers (12 to 17 ms at p99/max) were not work in `Update`: the
thread had used 2 to 6 M cycles while 12 to 17 ms passed. They were GC pauses. A collection stops every thread, so garbage made on
a worker hurts the game frame as much as garbage made on the main thread, and the streaming threads made 3 GB a minute: the mesher
decoded a fresh 32 KB array for every chunk it read, the generator jobs allocated 4 to 16 KB of packed data per chunk, and the main
thread allocated a record, a table slot and a payload per chunk. All of that is now recycled (see *Allocation* below). With the
**default GC settings and no tuning** the steady state allocates 0 to 2 MB per 20 s, the 100 s runs below had no collection at all,
and the worst frames are the work itself. The old advice (`System.GC.Concurrent=false`, a larger gen0 budget) is no longer needed
and does not change the numbers noticeably. What remains is the one-time growth of the pools while the world fills (see below); a game
that wants that off its first minute can start streaming behind a loading screen and let it settle.

**Allocation.** Per thread and job, bytes allocated (`GC.GetAllocatedBytesForCurrentThread`, sampled around every job by
`StreamingAllocProbe`; the bench prints it; 62 s at 60 Hz, default settings):

| thread / job | 50 m/s before | 50 m/s after | 300 m/s before | 300 m/s after |
|---|---|---|---|---|
| generator: `Generate` | 0 | 0 | 0 | 0 |
| generator: pack (`Prepare`), per job | 7.1 KB | 54 B | 8.4 KB | 0 B |
| mesher: job, decode-on-read included | 6.8 KB (32.8 KB per decode) | 31 B | 3.0 KB (32.8 KB per decode) | 118 B (pool warm-up, see below) |
| main: `Update` | 23 KB | 0.07 KB | 117 KB | 1.4 KB |
| total allocated, 62 s | 3220 MB | 17 MB | 3537 MB | 110 MB |
| collections gen0 / gen1 / gen2 | 89 / 89 / 17 | 0 / 0 / 0 | 93 / 93 / 11 | 3 / 3 / 1 (all in the first 40 s; 0 in the last 20 s) |

What is recycled, and the rule that makes it safe:

- `ChunkBufferPool` (internal, one per manager, shared by the level stores) keeps the 32 KB decoded arrays, the `PackedChunk`s (by
  bit width), table slots, payload objects, the lookup tables and the prepared-chunk wrappers. Chunks of one id share one immutable
  payload per id. The manager's own records, generator and re-derive jobs (with their delegates and scratch chunks), the finished-job
  queues, the keyed `Reprioritize` delegate and the priority sort comparison are reused too, and `Update` contains no LINQ.
- **A buffer is never reused while a reader may hold it.** The writer only *retires* what it unlinks (evict, replace, trim, table
  rebuild), stamped with an epoch (one per `Update`). Mesher workers announce a read in a slot of their own
  (`IReadEpochSource.EnterRead/ExitRead`, around each load attempt and the completion check); a retired buffer is reused when every
  announced reader started after the retirement. Readers that take one value (`Get`, `ReadChunk`) re-validate instead: the value
  counts only if the table, slot and payload they read from are still the linked ones afterwards. The list of retired buffers is a
  plain array on the writer thread. `ChunkBufferPoolTests` hold an array across an eviction, race four readers against a churning
  writer (and fail when the epoch check is removed).
- A `SparseVolume` created by game code (the public constructors) allocates as before and never recycles, so arrays it returns from
  `ChunkRaw` stay valid; only the volumes a `ResidencyManager` owns recycle, and their `ChunkRaw` arrays are valid inside a reader's
  scope (which `MeshScheduler` provides).
- The manager keeps decoded arrays for the life of the chunk, as before (`TrimDecoded` is still available to game code that wants the
  memory back; it now returns the arrays to the pool).

What still allocates: the pools grow while the world fills (a resident chunk that has never been read yet needs a new 32 KB array;
mesh buffers of rare large chunks, 256 KB each at the worst, 390 of them in the first minute at 300 m/s), a payload when the
free list is empty, and a few bytes per frame (`_evicted` and list growth). After a minute of flight the steady-state allocation is
about 0.1 MB per 20 s at 50 m/s and 2 to 7 MB per 20 s at 300 m/s. Methods of the per-frame path are marked
`AggressiveOptimization`: tier-0 code made the first big layout diff a 13 ms frame.

**Measured** (`dotnet run -c Release --project tools/VoxelKit.Bench -- --residency`, 16 cores, `HeightmapGenerator`, 0.08 m voxels,
9 levels, 3700 frames at 60 Hz, default GC; `VK_FRAMES=9000 VK_SKIP=3000` measures 100 s after a 50 s warm-up; `VK_ALLOCTYPES=1`
lists the sampled allocations by type):

| | before | now (62 s) | now (100 s after 50 s warm-up) |
|---|---|---|---|
| Update median, 50 / 300 m/s | 0.35 / 1.57 ms | 0.36 / 1.67 ms | 0.32 / 1.69 ms |
| Update p99, 50 / 300 m/s | 6.2 / 9.4 ms | 1.5 / 2.4 ms | 1.1 / 2.4 ms |
| Update max, 50 / 300 m/s | 14.4 / 17.8 ms | 2.4 / 4.8 ms | 1.7 / 3.1 ms |
| control spin (500 us) overshoot max | 7.4 / 0.5 ms | 0.3 / 0.5 ms | 0.4 / 0.6 ms |
| gen0 / gen1 collections per run, 50 / 300 m/s | 89 / 93 | 0 / 3 | 0 / 0 |
| Cold start to full display | 590 to 660 ms | within noise | |
| Remeshes per chunk, 50 / 300 m/s | 2.14 / 1.66 | 2.14 / 1.66 | |

The p99 at 300 m/s (2.4 ms) is the work of the frame (budget 1.5 ms, median 1.7 ms: every stage still makes progress when over
budget), not a pause.

Resident chunks at 300 m/s stay about 19 000. A stationary `Update` is about 1 us.
9 levels): cold start to full display of a stationary focus 165 to 185 ms (16 384 chunks, 2048 at level 0 and 1792 on each

## Seams

Where two levels meet, the finer terrain and the coarser one sample the generator at different points, so their surfaces differ by up to a
few coarse cells and the missing wall between them shows the background (cracks; measured with `--scene=seams`: 114k crack pixels over 32 poses).
`ResidencyOptions.LodSeams` (`VoxelTerrain.LodSeams`, default true in the node, false in Core) fixes this with **border walls**:
`ClipmapLayout.SeamMask(level, chunk)` gives six bits for the faces whose neighbour is shown by another level (finer: in the hole;
coarser: outside the footprint). The mask goes into the chunk store (`SparseVolume.SetOpenFaces`, read by the mesher through
`IChunkSource.OpenFaces`, a default interface member, 0 for `VoxelVolume`), and `GreedyMesher` treats the neighbour across such a face as empty, so
the chunk gets a wall down through its solid voxels on that side. Both sides of a border get one: where the finer surface is higher its
wall closes the gap, where the coarser one is higher its wall does. The walls are buried in solid terrain elsewhere. Walls whose neighbours in the other level are uniform solid are
left out (deep underground), which keeps the extra meshed chunks to about +12 %.

*Changes.* A mask is set when a chunk installs and in the layout diff. A newly needed wall remeshes the chunk (the version bumps, the chunk is
dirty). A wall that is no longer needed is dropped at the chunk's next mesh anyway (a stale wall only adds buried faces). Chunks that are uniform solid
and arrive next to a border re-evaluate the chunks across it (`PokeAcross`). Crack-free again a few frames after a recentre.

*Cost.* Static view: +2.5 % primitives, +5 % draw calls, +11 % renderer chunks. Flying at 50 m/s: about 1400 border remeshes per second
(`ResidencyManager.SeamMaskChanges`). The wall collides like the chunk, but only level 0 has colliders and its border is far away. Turn `LodSeams` off to compare.

*Test.* `--scene=seams` renders against magenta without fog from 32 poses (8 yaws, heights 2, 2, 30, 80 m, grazing to 45 degrees down) and
counts magenta pixels below the first 4-pixel run of terrain in each column (heightmap terrain has no overhangs): connected groups of 3+ pixels are
cracks, 1-2 pixels are sparkles (T-junction rounding). `--seams=0|1`, `--fly=50` (cracks per frame while flying), `--screenshot=path` (worst poses, cracks in cyan).
It also checks the 2:1 balance (adjacent displayed chunks differ by at most one level).

## Editing and persistence

Everything `VoxelWorld` does near the camera works on the streamed LOD-0 store. All of it is main thread, additive, and off unless used.

**Unbounded edits.** `IVoxelBounds { Int3 Min; Int3 MaxExclusive }` (optional, next to `IVoxelAccess`) tells `VoxelEdit` and `Stamps` which box to clip to. `VoxelVolume` reports `0 .. Size`, so its results are byte-identical to before (tested with random shapes against the old path). `SparseVolume` reports the box of its resident chunks (cached: installs grow it, and a pass over the chunk table runs only on the first query after an eviction took a chunk off a face of the box, so repeated edit calls cost O(1)), so edits work at negative and far coordinates and a write into a chunk that is not resident is a no-op (nothing is removed there, the result's box covers only what changed). A target without the interface is clipped to `0 .. Size` as before.

**Through the manager.** `res.CarveSphere(centerVoxels, radius, power)`, `res.CarveCapsule(a, b, radius, power)` and `res.ApplyEdit(v => ...)` (any `VoxelEdit`/`Stamps` call) run on `Volume(0)` and mark the chunks of the changed box edited. After writing through `Volume(0)` yourself call `res.MarkEdited(minVoxel, maxVoxelInclusive)` (or the older `NotifyEdited(chunk)`, which now marks the chunk too). Marked chunks are remeshed through the normal budgeted dirty path, and their LOD ancestors are re-derived (`LodDownsample`) on a worker.

**Floating pieces.** `Islands.DetachFloatingSparse(sparse, palette, editMin, editMax, ...)` (or `res.DetachFloating`, which also marks the islands' chunks edited) is `DetachFloating` for a streamed world, over `SparseIslandWorld`. Search keys are relative to the search box, so coordinates anywhere in the int range work (the voxel cap is lowered if a component could leave the 2^20 range of the key; the default 20000 never is). Anchor rule: a voxel on a chunk face whose neighbouring chunk is not resident, or on the edge of the resident area, counts as anchored. A piece next to unloaded space is therefore never cut loose because its surroundings have not arrived; the price is that a piece that really floats right at the edge of the loaded area stays until the neighbour loads and the next edit. `anchorY` defaults to `int.MinValue` (no height anchor); pass `anchorRule` for a game rule. Bedrock and indestructible materials anchor as before.

**Persistence.** Set `ResidencyOptions.Store` to a `ChunkRegionStore` (the manager does not dispose it; `null`, the default, persists nothing).

- *Save.* When an edited chunk is evicted (or on `res.Flush()` / `Dispose`) its voxels are copied into a private 32 KB buffer on the main thread (one decode, about 15 us) and a pooled job writes it on the IO thread. The copy is the job's own, so buffer-pool epochs, eviction, recycling and further edits cannot touch it. Unedited chunks are never written.
- *Load.* A requested chunk is first looked up in the store (`Contains`, batched 256 per IO job; absent regions are cached so a miss costs a hash lookup). A saved chunk skips the uniform shortcut and the generator job reads it from the store instead (`TryLoad`, with the generator as fallback for an unreadable record). Saved data wins over the generator, also over sky chunks the generator calls uniform. The store lookup adds about one frame of latency to requests; with no store the request path is unchanged.
- *Ordering.* Saves and lookups go through one FIFO IO thread (`IoExecutor` may replace it, but must run jobs one at a time in order), so a chunk saved on eviction and requested again right after is found.
- *Coarse levels, the edited-parent cache.* A re-derived ancestor is marked edited too and saved under the key `(x, y + lod * 2^24, z)` (the same key shape as the mesh scheduler's), `PersistCoarseLevels` (default true). On reload an ancestor comes from the store first, so a far level keeps showing an edit after its children were evicted. A re-derive job that starts from a chunk that is not resident also starts from the store before the generator. Cost: one existence check per requested coarse chunk. With `PersistCoarseLevels = false` the limitation is: a coarse chunk whose children are not resident shows the generator's terrain, not the edit (loading an edited LOD-0 chunk then re-derives its ancestors from it instead).
- *Failure.* A failed save (disk full) is reported once on stderr and the edit stays only in memory; a corrupt record loads as missing. `res.PendingIo` counts jobs in flight and `Settled` includes them.

**Cave culling window.** `CaveCullerWindow(sizeInChunks, connectivity)` runs `CaveCuller` over a window of LOD-0 chunks centred on the viewer (or on an origin you give), asking `connectivity(chunk)` for each chunk instead of keeping a grid for the whole world. The search is the fixed-grid one on the window, so on the same data and window the visible sets are identical (tested); chunks outside the window are visible. Providers: `res.Connectivity` (turn on `ResidencyOptions.Connectivity`; unmeshed, empty or non-resident chunks are `AllConnected`, i.e. conservative; `res.ConnectivityRevision` changes when a chunk's connectivity does) or `new CaveCullerWindow(size, chunkSource)` which computes it from the voxels and caches per chunk version. `CaveCuller` itself is unchanged.


## Limits of the packed keys

The mesh scheduler, the coarse-level cache in the region store and the manager's level views address a chunk of level `lod` by the key
`(x, y + lod * 2^24, z)`. Level-0 chunk `y` must therefore stay within +-2^23 chunks (about +-21 000 km at 8 cm voxels; the horizontal axes
are plain ints). Level `n` coordinates are in level-`n` chunks, so they are smaller still. Nothing checks this at run time.

## The `VoxelTerrain` node

`VoxelTerrain` (Godot side, `addons/voxelkit/VoxelTerrain.cs`) wires the pieces above into a scene node: `ResidencyManager` for the
streaming and the display set, `ChunkLodRenderer` (one `ChunkRenderer` per level, regions of 2x2x2 chunks on every level, `CoarseRegionShift`)
for drawing, `ChunkColliders` for level 0, `CaveCullerWindow` for optional cave culling and `ChunkRegionStore` at `SavePath` for
edits. The API is in [voxel-terrain.md](voxel-terrain.md). Per frame it measures the focus velocity, calls `Update`, applies the
display events (atomically once the first fill is done, so a coarse-to-fine swap is one frame), queues the level-0 collision of
every shown level-0 mesh (and removes it when the chunk is hidden), builds colliders nearest first and re-runs the cave search
when the camera enters another chunk or connectivity changed (at most every 0.1 s).

Defaults the node picks for a 60 Hz game (it passes its own `ResidencyOptions` unless you give one): 128 generator jobs in flight
and 256 installs per update (the manager's 16 and 32 are fine for a loop that runs thousands of updates per second but cap a
60 fps game at 960 and 1920 chunks per second), generator workers = cores / 4 (2 to 6), `UpdateBudgetMs` 1.5.
`ResidencyOptions` gained `ShaderAo`, `PackRender`, `CollisionSplit`, `GeometryHash` and `MaxCollisionLevel`, which feed the mesh scheduler (defaults as before: no hash, collision on every level). The node sets `GeometryHash` and `MaxCollisionLevel = 0`.

### Floating origin (`RebaseThreshold`, opt-in)

At 10 km from the world origin a `float` has a spacing of about 1 mm (0.5 mm at 5 km): camera and body transforms, vertex positions after the
model-view multiply and physics contacts jitter, and anything a game keeps in `Vector3` degrades. `VoxelTerrain.RebaseThreshold` (metres, default **0 = off**,
which leaves behaviour and output exactly as before) moves the *engine's* origin instead: when the focus is farther than the threshold from the node's local
zero, the node shifts an internal integer origin `OriginVoxels` (an `Int3` of absolute level-0 voxels) toward the focus and subtracts it everywhere a Godot
world position is converted to or from a voxel position. The Core never sees it: the generator, the persistence keys, the residency manager, the meshers and
the edit code all keep working in absolute voxel and chunk coordinates, so a shift changes no key, requests nothing, evicts nothing and remeshes nothing.

**What moves in a shift.** Per level, `ChunkRenderer.RegionTransform` is recomputed (one `RenderingServer.InstanceSetTransform` per region instance, hot-chunk
instances included, in the next pre-draw), and every level-0 collider body gets a new transform (`PhysicsServer3D.BodySetState`, shapes untouched). The transform
of a chunk or region is computed as `((chunk * 32) << lod) - OriginVoxels` in `long` integers and only then converted to metres, so the position stays exact to
float rounding of a small number at any distance. Queries (`WorldToVoxel`, `IsSolidAt`, `MaterialAt`, `TryGetHitVoxel`, `RaycastVoxels`, `Carve`, `CarveLine`),
`VoxelToWorld`/`VoxelCornerToWorld`, the `Carved` bounds, the focus handed to the residency manager (`rel + origin` summed in `double`), the collider build order,
the cave-culling cell and the debris spawn frame add or subtract `OriginVoxels` the same way. `VoxelRayHit.Voxel` and `EditResult` stay in absolute voxel coordinates.

**Granularity: why 64 voxels.** The shift is a whole number of **2 level-0 chunks (64 voxels, 5.12 m at 8 cm)** per axis, rounded to the focus. That keeps the level-0 chunk grid,
the level-0 render regions (2 chunks) and the clipmap's even-coordinate ring alignment on the same lattice as before, and it is divisible by the 32-voxel chunk
that cave culling and the collider order use. It is deliberately *not* the coarsest level's region size (64 * 2^8 voxels = 1.3 km with 9 levels), although that would be
the safe choice if the maths were float: nothing on the coarse levels depends on the origin being aligned to them. A coarse region's instance position is
`(region origin in level-0 voxels) - OriginVoxels`, an exact integer for any origin; its vertices are region-local; the shader's AO/occupancy lookups work on the
region-local position (`v_pos`, `shader_ao`) and the occupancy texture is per region, so no shader value depends on the absolute position and **the look is unchanged**
(no instance or global uniform is needed, `voxel.gdshaderinc` is untouched). The clipmap ring alignment is a property of absolute chunk coordinates inside the Core
and never changes. A 1.3 km grain would make thresholds below that meaningless and would leave the focus up to 650 m from the origin right after a shift, which is
what rebasing is meant to avoid; 5 m costs nothing extra (the shift cost does not depend on the distance).

**Choosing a threshold.** The shift happens in the frame in which the focus is more than the threshold from the origin, and moves the origin to within 2.6 m of the focus.
A few hundred metres to 1 km is typical (float spacing at 1 km: 0.06 mm). Do not use values below about 20 m (it would shift every few frames for no gain).

#### What the game has to do

`event Action<Vector3> OriginShifted(delta)` is raised in `VoxelTerrain._Process` (node priority 100, after the other nodes' `_Process`), after the shift and before the
residency update and the pre-draw upload of that frame. **`delta` is the world-space distance the origin moved: every voxel of the terrain just moved by `-delta` in the
world.** To stay on the same spot of the terrain a game moves its own things by `-delta`: `player.GlobalPosition -= delta;` for the camera (or the `Focus` node: it is read again right
after the event), the character, every `RigidBody3D`, particle emitters, lights, nav agents and so on. `DebrisSystem` assigned to `VoxelTerrain.Debris` is shifted
by the node itself (`DebrisSystem.ShiftWorld`, crumbs and bodies). The event is raised synchronously from `_Process`, i.e. before the next physics step of the same frame, so handlers that
move bodies see them move together with the terrain colliders and there is no frame in which a body and the ground disagree. Moving a `RigidBody3D` by assigning `GlobalPosition` teleports it (contacts are
re-resolved next step; it keeps its velocity). Do not use `PhysicsServer3D` interpolation across the shift; call `ResetPhysicsInterpolation()` on shifted bodies and cameras if
you use physics interpolation. The visible camera must be moved in the same frame (the handler does it before the draw).

`OriginOffset` (`Vector3`, world metres) is the accumulated sum of all deltas and `OriginVoxels` (`Int3`) the same in voxels: *absolute position = current world position + `OriginOffset`*
(for a node with identity transform; with a rotation, the offset is rotated by the node's basis). Use them to save positions (`absolute = double(world) + OriginOffset`, in `double`) and to
restore them after loading (`world = absolute - OriginOffset`). `ShiftCount` counts the shifts. `Start` resets the origin to zero.

**Not covered.** Anything with its own absolute positions in float: navigation meshes baked from `GetCollisionFaces` (the faces are in the current world frame and go stale on a shift: re-bake or keep nav data
in absolute coordinates), `GpuParticles3D` that simulate in world space, `Decal`s, game data structures. Carve/edit coordinates are passed to the Core as `float` voxel coordinates with the origin added back
(`rel/voxelSize + OriginVoxels`): exact to 1/128 voxel up to 2^20 voxels (84 km at 8 cm); a sphere edit does not need more, and the residency manager's focus uses the same conversion.

#### Cost (measured, Debug assembly, other Godot processes running)

One shift with a full 9-level residency (about 2400 displayed chunks in 600 regions, 341 level-0 colliders, flat heightmap world, `--rebasetest`):
instance transforms **0.22 to 0.27 ms** (nine per-level passes in the pre-draw), collider bodies **0.82 to 0.86 ms** (2.5 us per body; scales with the number of level-0
colliders, so a cave-heavy view with 1000 bodies would take about 2.5 ms), together about 1.1 ms once per `RebaseThreshold` of travel, in one frame. That is below the 2 ms line
at which spreading or a parent transform per level would be worth the extra state, so a shift is done in one frame (physics bodies of one frame must not disagree anyway).
A 30 s flight at 50 m/s with `--rebase=300` (5 shifts): node main-thread avg/p99 1.25/5.76 ms against 1.29/6.32 ms with rebasing off, 0 holes both; the frames after a shift cost 1.8 to 5.8 ms
(normal streaming frames there are the same size). At 300 m/s over 9.6 km with `--rebase=1000` (10 shifts): 0 holes in 27 548 samples.

**Verification** (`--scene=stream --rebasetest --rebase=500`, optionally `--rebasepos=8000 --screenshot=prefix`): the camera stands at absolute (8000, y, 2400), the node is loaded and carved,
then a shift happens. Checks (all PASS): exactly one shift; **no change in `MeshesAccepted`, `ChunksMeshed`, `Requested`, `Generating`, `MeshPending`, per-level resident and displayed counts, records and collider count** across
120 frames after the shift (a stationary camera, so any change would be caused by the shift); `RaycastVoxels` hits the same absolute voxel and material and the same point to 0.007 mm (double); a physics ray hits
the same absolute point (0.006 mm) and agrees with the voxel ray to 0.001 mm; the earlier carve is still open at the same absolute spot; `WorldToVoxel` round-trips; a new carve after the shift agrees with `IsSolidAt` and the ray.
`--rebase=<m>` on a normal flight does the same with the camera following `_pos - OriginOffset`.

**Precision benefit** (same test, same absolute pose, 8 km from the origin): the camera node's float transform stores a 0.1 mm creep with a maximum error of **0.243 mm** unrebased (float spacing 0.49 mm), against
**0.0001 mm** after the shift. Physics-against-voxel surface height error (64 rays) is already tiny in both, 0.000 mm mean / 0.015 mm max before the shift and 0.001 / 0.002 mm after:
the colliders are exact at both distances, it is the *camera and game-side transforms* that degrade. Screenshots 640x360 at the same absolute pose, before and after the shift: 1205 of 230 400 pixels differ (0.5 %),
92 % of them by at most 4 of 255 levels and 37 by more than 60 (edge pixels of the terrain contours moving by one pixel); two renders without rebasing are identical (0 pixels), so the difference is the
rebased frame having less float error in the view and shadow matrices, not timing noise. `tools/perf/pngdiff.py before.png after.png` reproduces it.

### Harness

`sh tools/perf/run-perf.sh 1 --scene=stream --speed=50 --seconds=30` (also `--ao=0`, `--occlusion=1`, `--compact=1`, `--trace`,
`--screenshot=path`, `--selftest`) flies a camera 6 m above the demo heightmap along `(speed, 0, 0.3 speed)` after the initial detail is
loaded and prints frame ms (avg, p99, max), the main-thread ms of the node (residency update, event application, collider building and
**the renderers' pre-draw upload**, which runs after `_Process` and is the largest part), resident and displayed chunks per level, holes
(every 15 frames, 216 ground points on rings from 10 m to 4 km are looked up in the display set; a hole is a point the layout wants that no level
displays), GC counts and allocation, and, after the flight, how long each level takes to fill once the camera stops (seconds to 97 % of its
stationary count). `--selftest` checks raycast, carve, physics ray, and that an edit survives `Stop()` / `Start()`.

More flags: `--adaptive=1|<seconds>` (`VoxelTerrain.AdaptiveDetail`), `--closed=0|1` (`ClosedChunks`, default 1), `--frame-budget=ms` (`FrameBudgetMs`, default 0), `--csv=path` (one row of counters per flight frame), `--profile` (per-phase residency timers, worker job rates and allocation per job, region rebuilds per level, encode and
occupancy-texture time, the eight worst frames with their parts), `--alloc-types` (sampled allocations by type and every GC with its reason),
`--coarse-shift=N` (`CoarseRegionShift`), `--opt=name=value` (workers, genworkers, genjobs, installs, meshreq, lead, maxlead, budget, wait: the
node's own defaults with that one changed), `--gc-lowlat`.

Catch-up, memory and render-cost runs (see [Measured](#measured)): `--teleport` (settle, jump 199 m, settle, jump 5 029 m: time to hole-free ground and to full detail, node and frame ms and holes during
the catch-up), `--soak` with `--loop=R` (circle radius in metres, default 700; `--loop=0` flies straight), `--seconds=N` (default 180 with `--soak`) and `--soak-gc` (a full collection every 15 s for the live heap): samples every 3 s
resident chunks per level, `SparseVolume` payload, buffer-pool and size-class pool counters, render chunks and regions, managed heap, working set, private bytes and the rendering server's memory,
and prints first-30-s / last-30-s / max per metric; `--drawcalls` (a settled terrain: draw calls, primitives and GPU render time with each level hidden in turn, over four camera yaws).

Measured on the dev machine (16 cores, Debug build as Godot makes it, minimized window capped at about 60 fps, default settings, 8 cm voxels,
9 levels, hills of 130 m), median of 3 runs of 30 s each:

| | before, 50 m/s | after, 50 m/s | before, 300 m/s | after, 300 m/s |
|---|---|---|---|---|
| frame ms avg / p99 / max | 16.97 / 23.2 / 31.4 | 16.94 / 17.2 / 41.4 (1) | 17.36 / 30.7 / 40.9 | 16.94 / 17.2 / 23.6 |
| frames over 33 ms (of about 1750) | 0 | 1 (1) | 14 | 0 |
| node main thread avg / p99 / max ms (pre-draw upload included) | 8.10 / 21.6 / 29.8 | 4.23 / 10.4 / 38.8 (1) | 8.25 / 28.9 / 38.6 | 3.67 / 12.8 / 22.3 |
| of which pre-draw upload avg / p99 / max | 5.4 / 17.1 / 20.9 | 1.45 / 5.3 / 8.5 | 5.8 / 23.0 / 30.2 | 1.3 / 6.6 / 10.4 |
| gen0 GCs in 30 s (in the last 20 s) | 20 (13) | 4 (2) | 12 (9) | 2 (1) |
| allocated in 30 s, all threads | 1.11 GB | 126 MB | 590 MB | 146 MB |
| fill after stopping, levels 0 / 1 / 2 | 0.3 / 0.1 / 0.1 s | 0.2 / 0.1 / 0.1 s | 0.9 / 0.9 / 0.7 s | 0.9 / 0.9 / 0.9 s |
| holes | 0 of 25 400 | 0 of 25 400 | 0 of 24 900 | 0 of 25 300 |

(1) Every 50 m/s run has one blocking gen2 collection, a 30 to 35 ms pause in whichever frame allocates at that moment. With
`DOTNET_GCgen0size=0x10000000` (a 256 MB gen0 budget, an environment variable the game sets; a library cannot set it for the process) the same
flight has one collection in 30 s, frame max 25 ms and node max 24 ms.

At 300 m/s the camera crosses 117 level-0 chunks per second, so levels 0 to 2 stay empty while flying (in-flight coverage 0.00 / 0.00 / 0.01,
level 3 0.75, the rest 0.94 or more), with no holes and no collision; they fill within about 1 s of stopping (generation and meshing ran at
3900 and 7300 jobs per second on this machine). At 50 m/s level 0 trails the camera (coverage 0.85).

**Where the main-thread time went (before).** A 30 s flight at 50 m/s did 21 600 region rebuilds (101 M vertices encoded) in 5.4 ms per frame
of pre-draw work: 3.1 s encoding region surfaces (31 ns per vertex), 5.2 s writing occupancy textures (shader AO), the rest server calls. The AO write
was dominated by the 4x4x4-chunk regions of levels 1 and up (a 370 KB texture layer and 74 000 five-byte row copies per rebuild), and its scratch
buffer was reallocated (large object heap) whenever consecutive rebuilds came from regions of different sizes. The renderer's chunk copies
allocated 920 MB (every Show a new object with 5.8 KB of occupancy and four arrays), the mesh workers 180 MB, and every gen0 collection that
resulted froze the main thread for 10 to 20 ms: the eight worst frames of every run were GC frames or swap frames. Residency (`Update`) took 1.4 ms
at 50 m/s and 2.3 ms at 300 m/s (Layout 0.3 to 1.0, Display 0.5 to 0.65, Install 0.2, Evict 0.2 to 0.3), inside its 1.5 ms stage budget;
colliders 1.2 ms at 50 m/s (Jolt's BVH build, 5 to 7 builds per frame).

**What changed (measured one at a time, 50 m/s unless noted)**

| Change | Effect |
|---|---|
| `ResidencyOptions.MaxCollisionLevel` (the node sets 0): coarse levels are meshed without the collision merge (`MeshScheduler.CollisionFilter`) | less worker time and memory per coarse mesh; no collision data for levels that have no colliders |
| Renderer: pooled `ChunkMeshCopy` objects and their arrays (power-of-two sizes), packed arrays copied instead of swapped with the pooled mesh buffer, occupancy scratch grow-only, collider face buffers pooled (256, best fit) | main-thread allocation 926 MB to 160 MB, gen0 20 to 8 |
| Pooled mesh buffers keep their packed arrays at the class size (no reallocation per result) | worker allocation 180 MB to 30 MB, gen0 8 to 4 |
| `VoxelTerrain.CoarseRegionShift` default 1 (2x2x2 chunks on every level, was 4x4x4 above level 0) | pre-draw 5.4 to 2.9 ms, AO 5.2 s to 2.3 s, encode 3.1 s to 1.9 s; shift 0 gains 0.5 ms more and needs 16 000 instances |
| Occupancy rows copied with `ref` arithmetic and `AggressiveOptimization` on the hot encode and copy loops (the demo, like a normal Godot project, builds Debug) | AO 2.3 s to 0.8 s |
| `MeshScheduler.GeometryHash` (the node turns it on): a re-mesh whose geometry hash equals the shown one skips the region re-encode; if only the occupancy changed, the texture layer is rewritten and the surface kept | 21 000 of 77 000 re-meshes skipped (18 500 occupancy-only), rebuilds 27 300 to 17 000, pre-draw 2.0 to 1.4 ms |
| Tried: cap the vertices swapped per update and spread a burst over frames (parents stay displayed) | rejected: re-evaluating the pending swaps every frame cost more than it saved (Display phase 0.5 to 2.3 ms at a 60 000 vertex cap, node p99 10.8 to 14.5 ms, allocation 5x); it needs an explicit queue of swap units instead of a rescan |
| Tried: `MeshNeighbourWaitSeconds` 0.75 instead of 0.25 at 300 m/s | no effect (208 900 meshes accepted either way: re-meshes come from neighbours that arrive after the chunk is displayed) |
| Tried: `GCSettings.LatencyMode = SustainedLowLatency` | no effect on the gen2 pause |
| Not done: build the children's regions hidden and flip visibility | the children and parents share regions with already displayed neighbours, so a hidden staging copy needs a second surface per region and a mask for the parent chunk; pre-draw is 1.4 ms on average now, so it would remove one spike class (swap frames, 8 to 10 ms) but not the GC pauses or the collider frames |

**Against the targets.** Met: frame p99 17.2 ms at both speeds, frame max 23.6 ms at 300 m/s, fill of levels 0 to 2 in 0.9 s after stopping at 300 m/s,
0 holes. Not met: node main thread p99 10.4 / 12.8 ms (target 4) and max 38.8 / 22.3 ms (target 8), because the average alone is 3.7 to 4.2 ms
(residency 1.4 to 2.3, colliders 1.2, pre-draw 1.3 to 1.5, event copies 0.1 to 0.2) and chunk-boundary frames stack the parts (worst frames:
3 to 5 ms residency, 2 to 3 ms colliders and 5 to 8 ms pre-draw at once). Frame max at 50 m/s (41 ms) is one blocking gen2 collection per run,
caused by the allocation that remains (about 3 MB/s: chunk copies growing until the pools are warm, and at 300 m/s 75 MB per 30 s inside the
residency update). About 0 gen0 collections after warm-up is not reached: 1 to 2 in the last 20 s (was 9 to 13).

### Measured

All numbers of this section: the dev machine (16 cores, Windows), `tools/perf/run-perf.sh` (window minimized at 640x360, vsync off, about 60 fps cap), the demo terrain (8 cm voxels, 9 levels,
hills of 130 m), single 30 s runs unless stated. **Another Godot process (a game) was running on the machine during every run**, so absolute values carry a few tenths of a millisecond of noise and the
rare spikes in the max columns are partly that. "Debug" is the assembly as Godot builds it for the editor, "optimized" is `OPT=1` (what an export runs). Node ms = main-thread time of the `VoxelTerrain`
including the pre-draw upload (avg / p99 / max). Holes are the harness's wanted-but-not-displayed ground samples.

**Flight** (`--scene=stream --speed=S --adaptive=0|1`; closed chunks and seams on, the node's defaults):

| Build | Speed | Adaptive | Node ms avg / p99 / max | Frame ms p99 / max | Holes | Finest level shown |
|---|---|---|---|---|---|---|
| Debug | 50 m/s | off | 5.38 / 11.56 / 18.43 | 18.8 / 23.5 | 0 of 25 862 | 0 |
| Debug | 50 m/s | on | 1.20 / 5.80 / 8.96 | 17.8 / 18.8 | 0 of 25 862 | 2 |
| Debug | 300 m/s | off | 4.92 / 12.50 / 23.94 | 18.9 / 25.9 | 0 of 25 822 | 0 (levels 0 to 2 stay empty while flying) |
| Debug | 300 m/s | on | 0.83 / 6.32 / 13.03 | 17.6 / 19.2 | 0 of 25 857 | 5 |
| optimized | 50 m/s | off | 2.81 / 5.60 / 23.36 | 18.4 / 26.2 | 0 of 25 654 | 0 |
| optimized | 50 m/s | on | 0.49 / 2.67 / 9.85 | 17.9 / 24.1 | 0 of 25 910 | 2 |
| optimized | 300 m/s | off | 2.95 / 7.15 / 12.11 | 19.1 / 23.0 | 201 to 516 of about 25 600 (4 runs) (1) | 0 (levels 0 and 1 empty, level 2 at 0.37) |
| optimized | 300 m/s | on | 0.33 / 2.61 / 11.55 | 17.4 / 18.6 | 0 of 25 914 | 5 |

No frame over 33 ms in any run. After the camera stops, levels 0 to 2 are back within 1 s (Debug, 300 m/s non-adaptive) to 5.7 s (optimized, 300 m/s non-adaptive, a slower recovery because the queues were
longer), and with adaptive detail levels 0 and 1 (50 m/s) or 0 to 3 (300 m/s) fill in 1.1 to 1.8 s. (1) The optimized 300 m/s non-adaptive runs have 0.8 to 2 % holes: far chunks of levels 6 to 8 (1 to 4 km
ahead) that are installed and wait to be meshed while the camera crosses a level 8 chunk (655 m) every 2.2 s. The Debug build had none in two runs, and the optimized 100 m/s run has none. Adaptive detail
removes them. Not investigated further.

**Teleport** (`--scene=stream --teleport`, new): the harness settles at A, jumps the focus 199 m (190, 60), settles, then jumps 5 029 m (4 800, 1 500), settles. "Hole-free ground" is the first probe set
(24 rays, 10 m to 4 km, every second frame) in which no wanted ground sample lacks a displayed chunk of any level; "full detail" is the first one at which the residency is settled, the finest level is
shown again and no hole is left. Holes right after a teleport are expected: they are the coarse levels still loading. Times are from the jump, node ms is the main thread over the catch-up window.
Two runs per cell range, adaptive off and on gave the same values (a jump of more than 2 000 m/s is not a speed: velocity is zeroed, so the finest level is never lifted).

| Build | Jump | Hole-free ground | Full detail | Node ms avg / p99 / max in the window | Frame ms max | Probe sets with holes |
|---|---|---|---|---|---|---|
| Debug | 199 m | 66 to 67 ms | 1.76 to 1.80 s | 3.0 / 14.2 to 15.8 / 21.5 to 22.4 | 24 to 26 | 0 of 53 |
| Debug | 5 029 m | 0.97 to 1.00 s | 2.19 to 2.23 s | 4.4 to 4.8 / 18.3 to 22.2 / 71.7 to 78.4 | 78 to 88 | 27 to 28 of 63 to 64 (66 to 968 ms after the jump, up to 42 of about 215 samples) |
| optimized | 199 m | 67 ms | 1.63 s | 1.6 / 13.6 to 13.8 / 13.6 to 13.8 | 21 | 0 of 48 |
| optimized | 5 029 m | 0.90 to 0.97 s | 1.76 to 1.82 s | 2.3 to 2.4 / 9.8 to 10.2 / 40.6 to 42.0 | 47 to 49 | 25 to 27 of 51 to 53 (66 to 934 ms) |

After a 199 m jump the level 0 box (about 41 m wide) is empty at the target, but level 1 and up already show the ground, so there are no holes: the finest detail arrives 1.6 to 1.8 s later. After a 5 km
jump nothing is resident, so the sky-line shows after about 1 s and the full detail after 1.8 to 2.2 s. The worst main-thread frame of the 5 km jump (40 to 78 ms) is the frame in which the layout recentres
every level at once and the first mesh results arrive; hide it behind a fade or a loading frame if it matters. GC during the window: 4 to 5 gen0 and one gen2 collection (10 to 14 ms of pause) for the 5 km jump.

**Memory plateau** (`--scene=stream --soak [--loop=R|0] [--soak-gc] --seconds=N`, new): a 50 m/s flight on a circle of 700 m radius (a lap takes 88 s), optimized build, one sample every 3 s; "first 30 s"
and "last 30 s" are the means of the samples in those windows, 300 s run with a full collection every 15 s for the live heap:

| | start (settled) | first 30 s | last 30 s | max | last / first |
|---|---|---|---|---|---|
| resident chunks, all levels | 16 384 | 17 460 | 17 976 | 18 224 | 1.03 |
| chunk payload (`SparseVolume`) | 75 MB | 89 MB | 95 MB | 99 MB | 1.06 |
| live managed heap (after a full collection) | 165 MB | 193 MB | 254 MB | 255 MB | 1.32 |
| managed heap, uncollected (`GC.GetTotalMemory(false)`) | 165 MB | 217 MB | 261 MB | 267 MB | 1.20 |
| GC committed memory | | 236 MB | 335 MB | 344 MB | 1.42 |
| process working set | 864 MB | 923 MB | 1 010 MB | 1 016 MB | 1.09 |
| process private bytes | | 1 306 MB | 1 378 MB | 1 397 MB | 1.06 |

The resident count rises 11 % in the first 30 s (a moving focus keeps the hysteresis margin of every level resident, 16 384 settled to about 18 000) and is flat after that (max 18 224, 11.2 % above settled).
Payload follows it. Per level, resident and displayed chunks are within 3 % between the first and last 30 s. Render side: 2 706 to 2 762 chunks with geometry in 644 to 669 regions, video memory
204 to 212 MB, buffer memory 65 MB, colliders 285 to 273. The managed heap is the part that keeps moving: the live heap (after a full collection) rose from 165 to 244 MB in the first 60 s and then
creeps by about 0.05 MB/s (11 MB in the last 225 s of the 300 s loop). The pool counters are flat after about 100 s (the buffer pool has created 2 594 32 KB arrays in total over 180 s and reused
457 000; the size-class pools allocated 822 / 6 648 / 3 324 arrays of `Vector3` / `uint` / `ushort` and then stopped), and the working set peaks at 75 s (1 015 MB) and then decreases slightly, so
nothing grows per chunk or per frame, but the residual creep of the live heap was **not attributed** (candidates: pools still filling towards their caps, caches in the demo generator, JIT data).
A straight 360 s flight (18 km, optimized) behaves the same: resident 17 453 to 18 206 (max 18 432), payload 87 to 95 MB (max 102), live heap 164 MB at the start, 280 MB at 105 s, 295 MB at 360 s (again
about 0.06 MB/s after the first two minutes), working set 919 to 1 068 MB (1 043 MB at 105 s to 1 069 MB at 345 s). Two 180 s runs of the other variants agree (optimized straight and Debug loop:
resident ratio last/first 1.04 and 1.03, payload 1.10 and 1.04). At about 3 MB per minute of unexplained creep a multi-hour session would add a few hundred MB; a soak of that length has not been run.

### Adaptive detail (measured)

`VoxelTerrain.AdaptiveDetail` / `ResidencyOptions.FinestLevelSeconds` (see [voxel-terrain.md](voxel-terrain.md#adaptive-detail-fast-focus-drops-the-finest-levels), root cause 1 in [streaming-rootcause.md](streaming-rootcause.md)). `FinestLevelPolicy` (Core) picks the level from the speed with hysteresis; `ClipmapLayout.MinLevel` switches the levels below it off (no footprint, so nothing is wanted, displayed or kept) and gives the finest level no hole; the residency manager re-diffs only the levels between the old and the new finest level and skips the diff of switched-off levels afterwards. The display swap is the existing one: a displayed chunk stays until what replaces it is meshed (the coarser covering chunk when a level goes off, the finer children when it comes back). Tests: `FinestLevelPolicyTests`, `ClipmapLayoutTests.MinLevel_*`, `ResidencyManagerTests.AdaptiveFinestLevel_*` (random mesh delays, speed changes, no hole or overlap).

Stream harness `--adaptive=1` (or `--adaptive=<seconds>`), seams on, node avg / p99 / max ms, 0 holes in every run:

| | 50 m/s off | 50 m/s on | 300 m/s off | 300 m/s on |
|---|---|---|---|---|
| Debug | 5.62 / 12.66 / 31.56 | 1.54 / 5.78 / 12.54 | 4.90 / 14.65 / 37.31 | 1.11 / 5.61 / 23.44 |
| optimized | 4.17 / 8.60 / 55.68 | 0.67 / 3.47 / 8.90 | 4.02 / 10.40 / 44.57 | 0.47 / 3.19 / 13.63 |

Finest level during the flight: 2 at 50 m/s, 5 at 300 m/s (2 and 3 level switches). Fill after the camera stops: levels 0 and 1 in 1.1 s (50 m/s) and levels 0 to 3 in 1.7 s (300 m/s), the rest in 0.1 s.

### Closed chunk meshes (`ClosedChunks`, measured)

`ResidencyOptions.ClosedChunks` / `VoxelTerrain.ClosedChunks` (default **true** on the node; needs `LodSeams`; root cause 3 in [streaming-rootcause.md](streaming-rootcause.md)). Every chunk that is not uniform is meshed with a wall on all six faces (`LodChunkSource.OpenFaces` returns 63), so the geometry of a chunk is a function of the chunk alone: a neighbour arriving or leaving and a level border moving no longer change what a chunk draws (the faces between two solid chunks lie buried in the ground). Uniform solid chunks keep the exact walls of `SeamMask` (they need them where the other level is air, and are cheap). Ambient occlusion is untouched: `IChunkSource.OpenFacesAoSplit` (bit 6 of the mask, bits 8 to 13 = faces whose AO border is empty) makes the mesher keep a second copy of the padded solidity for AO and the shader-AO occupancy, with the border the level borders gave it, exactly as an open mesh sees it. A border or neighbour change still re-meshes the chunk (to refresh the AO), but the geometry hash is equal, so the renderer only writes the occupancy (shader AO) instead of re-encoding the region and rebuilding the collider; with baked AO the colours change as before.

Visual check (`--scene=aoshots`, `AoShotTest`: steep terrain, 21 deterministic 1280x720 stills, 12 at level-0 chunk borders 2.5 m from the border and 1 m above ground, 9 at the edges of levels 0, 1 and 2; compared with `tools/perf/pngdiff.py`; two runs of the same build differ in 1 pixel in total):

| | differing pixels, all 21 poses | by size | per pose |
|---|---|---|---|
| shader AO, closed vs open | 1 173 of 19.4 M (0.006 %) | 679 within 3/255, 17 within 10, 153 within 30, 307 within 100, 17 above | 3 to 117 |
| baked AO, closed vs open | 31 930 of 19.4 M (0.16 %) | 25 405 within 3/255, 6 246 within 10, 93 within 30, 173 within 100, 13 above | 533 to 3 569 |

The first closed implementation (AO border read from the real neighbours) differed along every level border by thin lines (up to 5 000 pixels per pose) and was changed to what is described above. In the final one the chunk-border close-ups show no visible difference; what remains are isolated single pixels at quad edges (T-junction rounding; some pixels show sky in the open mesh and ground in the closed one, a few the other way round) and, with baked AO, shifts of 1 to 3 of 255 in the gradient of a few quads. `--scene=seams`: 0 crack pixels in the static 32 poses with and without closed meshes (sparkle pixels 82 open, 10 closed); `--fly=50` 22 of 215 frames with transient cracks open, 18 of 227 closed; `--fly=300` 55 of 219 and 43 of 226.

Stream harness, seams on, node avg / p99 / max ms (`--closed=0|1`):

| | 50 m/s open | 50 m/s closed | 300 m/s open | 300 m/s closed |
|---|---|---|---|---|
| Debug | 5.48 / 12.15 / 41.33 | 4.94 / 12.95 / 29.54 | 4.90 / 14.65 / 37.31 | (not repeated) |
| optimized | 4.17 / 8.60 / 55.68 | 3.32 / 7.53 / 45.88 | 3.51 to 4.02 / 7.9 to 10.9 | 3.23 to 3.43 / 8.9 to 10.4 |
| optimized, adaptive | 0.67 / 3.47 / 8.90 | 0.61 / 3.31 / 11.26 | 0.47 / 3.19 / 13.63 | 0.27 / 2.80 / 12.64 |

Replacement shows fell from 27 100 to 2 500 per flight and chunk shows to half; vertices at first show are +14 % (surface chunks). The gain is smaller than the `closed` experiment's (which also skipped the AO-refreshing re-meshes and so had wrong AO at borders): the residency update (2.4 ms in Debug) is now the largest part and the next steps address it.

Holes: the 300 m/s optimized runs without adaptive detail show holes in some runs, with open and closed meshes alike (14 to 127 samples of 25 700); every one is a wanted level-8 chunk at the 4 km probe ring whose record is `Installed` (loaded, not meshed or shown yet): chunks entering the outermost level for the first time, which nothing covers. The harness now prints these (`hole samples by wanted level, state of its record and distance`). With adaptive detail on: 0.

### Incremental layout diff, deferred evictions, frame budget (measured)

Root causes 4 and 5 in [streaming-rootcause.md](streaming-rootcause.md).

**Incremental layout diff** (`ResidencyManager.ScheduleLayout`, `BuildWork`, `RunLayoutCore`; always on). Per level the manager keeps the wanted set its records were last reconciled with (box and hole) and the one the layout asks for now. A recentre queues only the differences as boxes: the slabs that entered or left the box, the slabs that entered or left the hole, and a one-cell ring around them for the seam masks. Each cell is brought in line by `ReconcileCell` (create, wake, make unwanted, queue for eviction). The old diff scanned all 2 048 cells of the level and then walked every record of it. A diff restarted by a new recentre keeps the boxes of the unfinished one (cells it already touched for a target that is gone); switching a level off (adaptive detail) is the same diff against an empty box. Test: `IncrementalLayoutDiff_ReachesTheExactDisplaySet_AfterRandomMovesAndTeleports` (random moves with restarts, teleports, adaptive and closed variants: the settled display set equals the layout's, nothing resident outside the boxes).

**Deferred evictions.** A chunk that leaves the display outside its box is queued and evicted with the time the update has left (floor of 16 + a quarter of the backlog per update) instead of inside the swap; this is what the earlier `evictcap48` experiment could not do, because the diff walked the whole backlog.

Stream harness, seams on, closed meshes, no adaptive detail, node avg / p99 / max ms (Debug: residency update avg / p99 in brackets; the optimized p99 is from `--csv` of the same run):

| | before | after |
|---|---|---|
| Debug, 50 m/s | 4.94 / 12.95 / 29.54 (residency 2.39 / 6.12) | 5.31 / 10.89 / 39.19 (residency 1.87 / 3.27) |
| optimized, 50 m/s | 3.32 / 7.53 / 45.88 | 2.89 / 5.75 / 38.53 |

(The Debug node average does not fall by the residency saving because the streamer now keeps up better and the renderer gets more to upload.) Layout phase optimized at 50 m/s: 0.20 ms avg (p99+ frames 0.38).

**Frame budget (`ResidencyManager.DisplayBudget`, `VoxelTerrain.FrameBudgetMs`, default off).** `DisplayBudget` caps the vertices of new meshes one `Update` puts into the event list: the work is released in units (a parent's hide with its children's shows, a chunk newly shown, a replacement mesh of a displayed chunk), nearest first, at least one unit per update, and what does not fit waits with the parent still displayed. Chunks that fill space nothing displays are never held back (a first version that did showed 1 200 holes at 300 m/s). Refinements that only add detail under a displayed coarser chunk are parked (up to 192) when the budget of the update is spent. The node derives the budget from the measured pre-draw cost per vertex and shortens the catch-up collider build. Tests: `DisplayBudget_*` (no hole, no overlap, bounded shows per update). Measured, optimized: 50 m/s 2.75 / 5.42 / 38.4 with the budget against 2.89 / 5.75 / 38.5 without (about -5 %); **300 m/s 3.75 / 10.08 against 2.94 / 6.84, with 950 MB allocated instead of 209 MB** (the backlog of parked meshes and held replacements drains the mesh buffer pool and every parked unit is scanned again each frame), and in a Debug build at 50 m/s a stall of 800 ms in `FreeRid` appeared in two runs. So the budget is off by default (`FrameBudgetMs` 0); the Core option stays for callers that want bounded events per update and is covered by tests. Adaptive detail is what bounds the work at speed.

### Size-class array pooling (measured)

Root cause 7. `SizeClassPool<T>` (Godot side, main thread only) keeps arrays by power-of-two length. A chunk copy (`ChunkMeshCopy`) rents the arrays its mesh needs and gives them all back when the chunk is hidden (`Release`), and the collider face buffers (`ChunkColliders.Rent`) come from the same pool; before, the pooled copy objects kept whatever arrays they had held, and a small copy that met a large chunk reallocated four arrays (the round-3 attempt only pooled arrays a copy had outgrown, which are never the size the next request needs). `VoxelWorld` uses the same copy class; its output hashes are unchanged.

Optimized build, seams and closed meshes on, 30 s flight (GCs and allocation after the first 10 s in brackets):

| | allocated, main thread | GC gen0 / gen2 | node max |
|---|---|---|---|
| 50 m/s, before | 180 MB, 140 MB | 5 / 1 (2 / 0 after warm-up) | 28 to 45 ms |
| 50 m/s, after | 102 MB, 63 MB | 2 / 0 (0 / 0) | 15 ms |
| 50 m/s adaptive, before / after | 57 / 24 MB | 3 / 1 -> 1 / 0 (0 / 0) | 8 -> 6.9 ms |
| 300 m/s adaptive, before / after | 38 / 13 MB | 2 / 0 -> 1 / 0 (0 / 0) | 14 -> 9.6 ms |

The remainder is Godot's own wrapper objects per native array handed to the servers (`Disposer`, `WeakReference`, about 17 bytes per call), the mesh workers' buffers and per-chunk region data.

### Frame-time round 3 (what was tried, what was kept)

Node main-thread ms (incl. pre-draw), median of 3, 30 s, same machine as above, after merging the LOD seam walls:

| | avg / p99 / max, 50 m/s | avg / p99 / max, 300 m/s |
|---|---|---|
| seams on (`LodSeams`, the default) | 7.9 / 19.6 / 24.6 | 6.9 / 22.6 / 35.1 |
| seams off | 4.1 / 9.7 / 37.7 | 3.6 / 12.6 / 23.6 |

Frame p99 with seams on 21.8 / 24.7 ms, off 18.3 / 18.6 ms; 0 holes in every run. The seams roughly double node time (border remeshes
each re-encode a region); the targets (p99 4 ms, max 8 ms) are not met either way.

**Correction (see [streaming-rootcause.md](streaming-rootcause.md)).** The "seams on" row was measured with the direct region encoding switched off
by a bug (a flat region failed the bounds check; fixed since). With the fix seams on is 5.38 / 12.02 / 30.69 at 50 m/s and 4.77 / 14.13 / 33.03 at
300 m/s: seams cost about 1.3 ms on average, not 3.8. That document also has the per-frame cost model, the ranked root causes and the experiments
(speed-dependent finest level, optimized build, closed chunk meshes) that the next steps are based on.

| Idea | Result |
|---|---|
| `VoxelTerrain.CoarseShaderAo = false` (levels above 0 mesh with baked AO, no occupancy texture; kept as an option, default true) | AO texture upload 493 to 131 ms per 30 s, but baked AO stops greedy merging on coarse levels: vertices encoded 35 M to 71 M, encode 1.2 to 2.3 s. Node avg 4.2 to 4.8 ms, p99 10.3 to 11.9 ms at 50 m/s. A net loss; the AO texture write is no longer the largest cost (0.5 s per 30 s now). |
| Chunk-copy pool by array size class; pooling arrays a copy outgrows | no change in allocation (events 75 to 70 MB per 30 s): arrays only ever grow, so outgrown ones are never reused. Reverted. The remaining allocation is copies' arrays growing as re-meshes get bigger (about 5 300 array allocations per 30 s) plus Godot's `Disposer` / `WeakReference` per server array. |
| Swap staging, one global frame budget, strictly budgeted colliders | not done in this round. |
