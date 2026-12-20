# Meshing core: `GreedyMesher`, `MeshScheduler`, `MeshData`

The core (namespace `VoxelKit`) meshes voxels without Godot. You can use it in a console tool, a server, a test or any
engine. The `VoxelWorld` node is built on the same classes. Read [rendering.md](rendering.md#greedy-meshing) first for
what the mesher produces.

Everything on this page uses `System.Numerics` only.

## Using the core without Godot

Two ways:

1. **Reference the project.** `src/VoxelKit.Core/VoxelKit.Core.csproj` is a plain .NET library (`net10.0`, nullable and
   implicit usings on, unsafe blocks allowed). It links every file under `addons/voxelkit/Core/` and has no Godot
   reference. Add it as a project reference.
2. **Copy the Core folder.** Copy `addons/voxelkit/Core/` into your project. Enable `AllowUnsafeBlocks`. The Core
   namespace is `VoxelKit`; it does not need the Godot side.

The core needs `AllowUnsafeBlocks` because `GreedyMesher` uses pointers internally.

The core is engine-independent by rule: no file under `addons/voxelkit/Core/` may use Godot types. It uses
`System.Numerics` and plain arrays, so it also runs in plain .NET and could back an adapter for another .NET engine.
`tests/VoxelKit.Core.Tests/ArchitectureTests.cs` enforces this; engine glue belongs in `addons/voxelkit/*.cs`.

```xml
<PropertyGroup>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
</PropertyGroup>
```

## Meshing one grid

```csharp
using System.Numerics;
using VoxelKit;

var palette = new VoxelPalette();
byte steel = palette.Add(new VoxelMaterial(VoxelMaterial.Pack(0x6E, 0x78, 0x84), 0.35f, 1f, 0f, MatClass.Metal, 120));

var grid = new VoxelGrid(16, 16, 16);
Stamps.Sphere(grid, new Vector3(8f, 8f, 8f), 6f, steel);

var mesh = new MeshData();
GreedyMesher.Build(grid, Int3.Zero, grid.Size, palette, 0.08f, mesh, withCollision: true);

Console.WriteLine($"{mesh.VertexCount} vertices, {mesh.IndexCount / 3} triangles, " +
                  $"{mesh.CollisionVertexCount / 3} collision triangles.");
```

### `GreedyMesher.Build`

```csharp
public static void Build(IVoxelAccess src, Int3 min, Int3 size, VoxelPalette pal, float voxelSize,
    MeshData output, bool withCollision, bool bakeAo = true);
```

| Parameter | Meaning |
| --- | --- |
| `src` | The voxel source: a `VoxelGrid`, a `VoxelVolume`, or your own `IVoxelAccess`. |
| `min` | Low corner of the box to mesh, in voxels of `src`. |
| `size` | Extent of the box in voxels. A chunk is 32 x 32 x 32. A whole grid is its `Size`. |
| `pal` | The palette. Gives colour, emission, roughness and metallic. |
| `voxelSize` | Voxel edge in metres. Vertex positions are scaled by it. |
| `output` | Receives the mesh. Cleared first. |
| `withCollision` | Also fill `CollisionTris`. |
| `bakeAo` | `true` (default): bake AO into the vertex colours. `false`: every vertex gets AO 255 and faces merge by material alone. Use `false` only when your renderer computes AO itself. |

Behaviour:

- Only the part of the box that lies inside the source is meshed.
- Voxels outside the box are read through the source, as a one-voxel border. Outside the source they count as empty.
- Positions are in metres relative to the low corner of the meshed box.
- Empty output is valid. `IsEmpty` is then true and the counts are zero.
- Allocation: none beyond growing the output arrays. Each thread keeps one scratch block (about 70 KB) after its first call.

Threading:

- Safe to call from several threads at once, as long as each call has its own `output`.
- For a `VoxelGrid` the caller must not write to the grid during the call.
- For a `VoxelVolume` the writer may write during the call. The result may then mix old and new voxels. A direct caller must check the chunk version (see below) and build again when it changed.

### Closing a box: `BoxFaces`

```csharp
public static void Build(IVoxelAccess src, Int3 min, Int3 size, VoxelPalette pal, float voxelSize,
    MeshData output, bool withCollision, BoxFaces closedFaces, bool bakeAo = true, int collisionSplit = 1);
// [Flags] enum BoxFaces : byte { None, PosX = 1, NegX = 2, PosY = 4, NegY = 8, PosZ = 16, NegZ = 32, All = 63 }
GreedyMesher.Build(grid, boxMin, new Int3(32, 32, 32), pal, 0.1f, mesh, true, BoxFaces.All);
```

Meshing a box out of a bigger volume normally reads the one-voxel border through `src` for both culling and AO, so a box whose neighbours are solid has no faces on its sides. With `closedFaces` the two are separate:

- **Culling (walls):** for each side in the mask, voxels just outside the box count as empty. Solid voxels on that edge get a wall toward the outside, so the box mesh is closed there. Sides not in the mask behave as before.
- **AO:** always reads the real voxels outside the box. The wall faces and their neighbours get the AO a seamless larger mesh would give.
- **Collision:** follows the walls (boundary walls are in `CollisionTris`).
- **Occupancy:** `Build` does not produce `MeshData.Occupancy`; `MeshScheduler` does, and there `IChunkSource.OpenFacesAoSplit` is the equivalent (occupancy follows the AO context).
- `BoxFaces.None` gives output byte-identical to the overload without the parameter. A side of the box that lies outside `src` is empty anyway.
- Cost: only 32-cubed tiles that touch a closed side copy the 34 x 34 solidity masks (about 9 KB); the walls themselves add faces. Threading as for the plain overload.

### Meshing a volume chunk

```csharp
using VoxelKit;

var volume = new VoxelVolume(new Int3(4, 2, 4));
// ... write voxels ...

var chunk = new Int3(1, 0, 2);
Int3 min = chunk * VoxelVolume.ChunkSize;   // chunk low corner in voxels
var data = new MeshData();

for (;;)
{
    uint before = volume.ChunkVersion(chunk);
    if ((before & 1) != 0) continue;                          // a write to this chunk is in progress

    GreedyMesher.Build(volume, min, new Int3(32, 32, 32), palette, 0.08f, data, withCollision: true);

    if (volume.ChunkVersion(chunk) == before) break;          // nothing changed while meshing
}
```

The version check is the one the scheduler uses. See [Threading model](#threading-model).

### AO helper

```csharp
byte alpha = GreedyMesher.AoLevelToByte(2);  // 204; levels 0..3 map to 102, 153, 204, 255
```

## `MeshData`

`MeshData` is the output buffer. Its arrays are longer than the data, so always use the counts. The full field table is in
[rendering.md](rendering.md#the-meshdata-layout). The fields you use most are:

| Field | Count field | Content |
| --- | --- | --- |
| `Positions`, `Normals`, `Colors`, `Params`, `Metallic` | `VertexCount` | Per-vertex data. |
| `Indices` | `IndexCount` | Triangle list, clockwise from outside. Multiple of 3. |
| `CollisionTris` | `CollisionVertexCount` | Collision triangles, three vertices each. |
| `Occupancy`, `HasOccupancy` | — | Shader-AO data. Filled only by the scheduler in shader-AO mode. |

| `HasPacked`, `PackedPosNrm`, `PackedMat`, `PackedMatTable`, `PackedMin*`/`PackedMax*` | `VertexCount` | Opt-in packed render form (see below). Not filled unless asked for. |
| `Connectivity`, `HasConnectivity` | none | Opt-in (`MeshScheduler.Connectivity = true`, default false): 15-bit face-to-face connectivity of the chunk's empty voxels, also on empty results. See `ChunkConnectivity` and `CaveCuller`, and [rendering.md](rendering.md#cave-culling-opt-in). |

Reuse a `MeshData` to avoid allocation. `Clear()` sets the counts to zero and keeps the arrays.

Ownership: a `MeshData` you create is yours. One that you take from `MeshScheduler.TryTakeResult` belongs to you
until you give it back with `MeshScheduler.Return`. Do not use it afterwards.

### Packed render form

`MeshData.PackRender(voxelSize)` fills a compact form that a renderer can take without per-vertex work: positions rounded
to whole voxels and the dominant normal axis packed into one `uint` per vertex (`PackedPosNrm`), a per-vertex index into a
small table of distinct (emission, roughness, metallic) triples (`PackedMat`, `PackedMatTable`, `PackedMatCount`), and the
vertex bounds in voxels. `PackedOffGrid` reports vertices that were not on the voxel grid and were snapped. The ordinary
arrays are not changed. Set `MeshScheduler.PackRender = true` (default false, before the first `Request`) to have the
workers do it for every non-empty result, so `HasPacked` is true on what `TryTakeResult` gives. `VoxelWorld` turns it on.
A consumer that takes the packed arrays may swap them for its own; after that `HasPacked` is false again.

## `MeshScheduler`

`MeshScheduler` meshes the chunks of a `VoxelVolume` on background threads. The owner (one thread, normally the main
thread) requests chunks, takes finished meshes each frame, and gives back the buffers.

```csharp
public MeshScheduler(VoxelVolume volume, VoxelPalette pal, float voxelSize, int workers, bool shaderAo = false);
public MeshScheduler(IChunkSource source, VoxelPalette pal, float voxelSize, int workers, bool shaderAo = false);
```

The second constructor takes any [`IChunkSource`](#chunk-sources-ichunksource); the first is the same with a `VoxelVolume`.

| Method or member | Signature | Behaviour |
| --- | --- | --- |
| constructor | `MeshScheduler(VoxelVolume volume, VoxelPalette pal, float voxelSize, int workers, bool shaderAo = false)` | Starts `workers` background threads (at least 1). `shaderAo` makes results carry no baked AO and an occupancy block. |
| `Request` | `void Request(Int3 chunk, int priority)` | Queues a chunk. Lower `priority` is meshed sooner. Pass the squared distance to the camera, in chunk units. Re-requesting a queued chunk keeps one entry and takes the lower priority. A chunk the source reports out of bounds (`ChunkInBounds`) is ignored; chunk coordinates may be negative or large. Calls after `Dispose` are ignored. |
| `PriorityOf` | `static int PriorityOf(Int3 chunk, Vector3 cameraChunk)` | The priority `Request` expects: squared distance from the chunk centre to the camera (both in chunk units) times 64, clamped to 1e9. `VoxelWorld` uses it too. |
| `Reprioritize` | `void Reprioritize(Vector3 cameraChunk)` | Re-ranks every chunk that is still queued by its distance to `cameraChunk` (camera in chunk units). Chunks being meshed or finished are not touched; no job is added, dropped or duplicated. Call it when the camera moves to another chunk cell. O(queued) under the scheduler lock: about 0.1 ms for 8000 queued chunks. Replaces any priority passed to `Request` with `PriorityOf` (distance), so do not call it if you queue with custom priorities. Additive; `Request` is unchanged. |
| `TryTakeResult` | `bool TryTakeResult(out Int3 chunk, out MeshData data)` | Takes one finished mesh. Results come in the order they finished. When false is returned, `data` is null. |
| `Return` | `void Return(MeshData data)` | Gives a buffer back to the pool. Do not touch it afterwards. |
| `Pending` | `int Pending { get; }` | Chunks queued or being meshed, plus results not yet taken. Zero means idle and drained. |
| `Dispose` | `void Dispose()` | Stops the workers and waits for them. Safe to call twice. Results that were not taken are lost. |

Constants:

| Constant | Value | Meaning |
| --- | --- | --- |
| `ReadyMeshLimit` | 64 | Workers stop taking new chunks while this many non-empty results wait to be taken. |
| `ReadyByteLimit` | 48 MB | Workers also stop while the waiting results hold this many bytes of buffers. |
| `PoolByteBudget` | 64 MB | Upper bound for idle buffers kept for reuse. Buffers beyond it go to the garbage collector. |

### Loop

```csharp
using System.Numerics;
using VoxelKit;

using var sched = new MeshScheduler(volume, palette, 0.08f, workers: 4);

volume.ClearDirty();
foreach (Int3 c in volume.NonEmptyChunks())
    sched.Request(c, 0);

while (sched.Pending > 0)
{
    if (sched.TryTakeResult(out Int3 chunk, out MeshData data))
    {
        // Upload data (positions, indices, collision) somewhere.
        Console.WriteLine($"chunk {chunk}: {data.VertexCount} vertices");
        sched.Return(data);
    }
    else
    {
        Thread.Sleep(1);   // a real loop does other work here
    }
}
```

Incremental use (an edit every so often):

```csharp
// After an edit on the volume (on the same thread):
while (volume.TryDequeueDirty(out Int3 dirty))
    sched.Request(dirty, priority: 0);

// Every frame:
while (sched.TryTakeResult(out Int3 chunk, out MeshData data))
{
    Apply(chunk, data);
    sched.Return(data);
}
```

### Counting

- One result is delivered per chunk, not per call.
- Requests for a chunk that is queued, is being meshed, or has a finished result that still matches the volume are folded
  into that one result.
- A newer result replaces an older one that was not taken yet.
- Use `Pending`, not a count of calls, to tell when everything is done.

### Empty chunks

A chunk with no visible faces still yields a result. Its `IsEmpty` is true. Apply it anyway, so the owner can remove
the old mesh.

### Results that go stale

A result is delivered only when it matches the volume as of some moment after the last `Request` for that chunk. If the
chunk, or a neighbour's border that the chunk reads, changed while meshing, the result is dropped and the chunk is
meshed again automatically. You do not need to handle this.

## Threading model

The scheduler's workers never lock the volume, and the main thread never waits for a mesh.

### Per chunk, on the worker

1. The worker reads the chunk's `ChunkVersion`. An odd value means a write is in progress, so it spins and tries again.
2. It copies the chunk's ids and the solidity of its one-voxel border into private memory. This takes a few microseconds
   and about 40 KB.
3. It reads the version again. A different value means the copy may be torn, so it starts again at step 1.
4. It meshes from the private copy only. An edit during meshing cannot corrupt the mesh.
5. On completion, the scheduler compares the version under its lock. If the chunk or its border changed in the
   meantime, the mesh is discarded and the chunk goes back into the queue with its priority.

### The per-chunk version lock in `VoxelVolume`

Every write that changes a voxel raises the `ChunkVersion` of each chunk whose mesh depends on that voxel. That is the
chunk containing it, and each neighbour whose one-voxel border contains it.

- Before the data changes, the version becomes odd.
- After the data changes, the version becomes the next even value.

So an odd value means "a write to this chunk is in progress". The version grows by two per write. A bulk write may also
raise it for a chunk it left unchanged. A chunk outside the volume has version 0.

A reader notes the version, copies what it needs, and reads the version again. If the first value was even and the
second is equal, the copy is a consistent picture of the chunk and its border. The writer never waits for a reader and
takes no lock.

Rules for your own code:

- Only one thread may write to a `VoxelVolume` at a time. `Get`, `IsSolid` and `ChunkVersion` may be read from any thread
  while the writer writes. They return a value from before or after a write, never garbage.
- Everything else on a `VoxelVolume` is for the writer thread only: `Set`, `FillBox`, `WriteChunk`, `FillChunk`, the dirty
  set, `Compact`, `ClearDirty`.
- `VoxelGrid` is not thread-safe. Use one thread at a time.
- `VoxelPalette` is read-only after it is shared.

### Chunk sources (`IChunkSource`)

`IChunkSource` is the advanced seam that lets the mesher and the scheduler run on something other than a fixed
`VoxelVolume`, for example a sparse streamed store with unbounded and negative chunk coordinates. `VoxelVolume`
implements it over its flat arrays.

| Member | Meaning |
| --- | --- |
| `bool ChunkInBounds(Int3 chunk)` | False for chunks the source never holds; `Request` ignores them. Unbounded sources return true. |
| `byte[]? ChunkRaw(Int3 chunk, out byte uniform, out int solid)` | Lock-free read of a chunk: its 32768-byte id array, or null with the uniform id. A chunk the source does not hold is null, 0, 0 (empty). Read the array reference before the id. |
| `uint ChunkVersion(Int3 chunk)` | Volatile read of the chunk's sequence-lock counter (odd = a write is in progress). Same protocol as [the per-chunk version lock](#the-per-chunk-version-lock-in-voxelvolume): it must change after every write that affects the chunk or its 1-voxel border. |

Hot paths do not pay for the interface: `VoxelVolume` goes through a private struct wrapper, so the generic mesher
(`LoadChunk<TSrc>`) is specialised and inlined for it, and the scheduler picks that path when the source is a `VoxelVolume`.
Any other source is called through the interface, which costs a few calls per chunk next to a 30 us mesh.

Scheduler bookkeeping is keyed by chunk coordinate, not by an index into a fixed grid: one pooled `Job` record per chunk
that is queued, being meshed or holding an untaken result (state, priority, heap position, result, result version), a
`Dictionary<Int3, Job>`, a binary min-heap of jobs that stores each job's position, and a growable ring of jobs with a
result. A record is released when the chunk is idle with nothing waiting, so memory follows the chunks in flight, not the
world size, and a warm request allocates nothing. The dedupe, version-check, back-pressure and ordering rules above are
unchanged.

### Scheduler memory and buffers

- Buffers come in size classes. Class `k` holds `256 << k` vertices, `384 << k` indices and `384 << k` collision vertices,
  about `16 KB << k` in total. The largest class covers the worst case: a three-dimensional checkerboard of 393 216 vertices.
- A worker meshes into scratch arrays of its own, then copies the result into a pooled buffer of the fitting class.
- Once the pool has seen the sizes in use, meshing allocates nothing.
- Back-pressure: while `ReadyMeshLimit` or `ReadyByteLimit` is reached, workers pause. A slow consumer therefore bounds the
  memory held in results.
- A worker that throws does not stop the process. The chunk is delivered empty, and the first failure is written to
  `Console.Error`.

## Dirty tracking

`VoxelVolume` records which chunks changed. This is the dirty set.

| Member | Signature | Behaviour |
| --- | --- | --- |
| `TryDequeueDirty` | `bool TryDequeueDirty(out Int3 chunk)` | Takes one chunk out of the dirty set. A chunk written many times appears once. Order is unspecified. Returns false when empty. |
| `DirtyCount` | `int DirtyCount { get; }` | Number of chunks waiting. |
| `ClearDirty` | `void ClearDirty()` | Empties the set without reporting it. Also releases the array of each chunk in the set that holds one id (see `Compact`). Call it after a build, before the first full mesh pass. |
| `NonEmptyChunks` | `IEnumerable<Int3> NonEmptyChunks()` | Every chunk with at least one non-empty voxel, uniform solid chunks included. Use it for a full mesh pass. |
| `Compact` | `int Compact()` | Releases the array of every chunk whose voxels are all equal. Returns how many. Changes no voxel, no version and no dirty flag. Costs a scan, so call it after building, not per frame. |

Which writes mark what:

- `Set`: the containing chunk, and each neighbour whose one-voxel border contains the voxel.
- `FillBox`: per chunk, the filled part grown by one voxel. A chunk in which the fill changes nothing marks nothing.
- `WriteChunk` and `FillChunk`: the chunk and its neighbours.

Raw writes through `Set` and `FillBox` mark the dirty set. `Stamps` and `Detail` write this way too. `VoxelEdit` writes
this way as well. A world's carve works through the dirty set.

## Using the dirty set with the scheduler

The usual pattern, written out:

```csharp
// On the writer thread, once per frame or per batch of edits:
while (volume.TryDequeueDirty(out Int3 chunk))
    scheduler.Request(chunk, priority: PriorityFor(chunk));

// On the same thread, every frame:
while (scheduler.TryTakeResult(out Int3 c, out MeshData data))
{
    Upload(c, data);
    scheduler.Return(data);
}
```

Priority: any integer where lower is sooner. `VoxelWorld` uses the squared distance from the camera in chunk units,
multiplied by 64, clamped to a large value.

## Shutting down

Call `Dispose` on the scheduler before the volume goes away. It stops the workers and waits for them. Results not yet
taken are lost. The `using var` form does this at the end of a scope.

## Next steps

- [performance.md](performance.md): budgets, counters and the benchmark.
- [troubleshooting.md](troubleshooting.md): symptoms of threading mistakes and how to find them.
