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

**Coordinates.** `Size` is `int.MaxValue` per axis. Voxel coordinates are absolute and signed. `Stamps` and `VoxelEdit`
clip to `0..Size-1`, so they reach non-negative space only; edit negative space with `Get`/`Set` loops until a ranged
helper exists. `ResidentBounds` gives the box of loaded chunks.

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

**What limits the tail.** The long frames of the old numbers (one 15 to 19 ms spike at 50 m/s) were not work in `Update`: the thread had
used 2 to 6 M cycles (about 1 ms) while 12 to 17 ms passed. They are GC pauses (gen0 and gen1 collections of 7 to 15 ms,
1 to 2% of the frames; the mesher decodes a 32 KB array per resident chunk it reads and the heap holds 20 000 live chunks) and
OS descheduling (the control spin overshoots by up to 9 ms on a busy desktop). With the default GC settings p99 is therefore a
GC pause. Settings that remove most of it, in the game's runtime config: `System.GC.Concurrent=false` and a larger gen0 budget
(`DOTNET_GCgen0size=0x10000000`, or `GCgen0size` in `runtimeconfig.json`). On the test machine this gives p99 1.4 ms at 50 m/s and 2.9 ms at 300 m/s;
the worst frame stays at one GC or scheduler hiccup.

**Measured** (`dotnet run -c Release --project tools/VoxelKit.Bench -- --residency`, 16 cores, `HeightmapGenerator`, 0.08 m voxels,
9 levels, 3700 frames at 60 Hz; before = Phase 2.3a, after = this change, default GC / tuned GC):

| | before | after (default GC) | after (concurrent GC off, gen0 256 MB) |
|---|---|---|---|
| Update median, 50 m/s | 0.68 ms | 0.35 ms | 0.36 ms |
| Update p99 / max, 50 m/s | 7.2 / 15 ms | 6.2 / 12 ms | 1.4 / 25 ms |
| Update median, 300 m/s | 2.03 ms | 1.58 ms | 1.59 ms |
| Update p99 / max, 300 m/s | 9.8 / 19 ms | 9.4 / 16 ms | 2.9 / 34 ms |
| Cold start to full display | 567 to 610 ms | 590 to 660 ms (run to run noise) | 587 ms |
| Remeshes per chunk, 50 / 300 m/s | 2.49 / 1.56 | 2.14 / 1.66 | 2.14 / 1.65 |
| Main-thread allocation per Update, 50 / 300 m/s | 130 / 224 KB | 23 / 121 KB | |

Resident chunks at 300 m/s stay about 19 000. A stationary `Update` is about 1 us.
9 levels): cold start to full display of a stationary focus 165 to 185 ms (16 384 chunks, 2048 at level 0 and 1792 on each
