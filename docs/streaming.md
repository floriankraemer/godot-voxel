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
