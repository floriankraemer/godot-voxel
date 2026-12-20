# VoxelKit documentation

VoxelKit is a voxel engine for Godot 4 (.NET, C#). It stores voxel volumes in chunks, meshes them on worker threads,
carves them with hardness rules, detaches unsupported pieces as debris, and draws them through the RenderingServer.
The engine core does not depend on Godot. The Godot layer is a thin set of nodes and helpers on top of it.

Read the pages in this order if you are new to the library. Each page can also be read on its own.

| Page | What it covers |
| --- | --- |
| [getting-started.md](getting-started.md) | Requirements, installation, the `.csproj` change, a minimal scene built in code, the first carve. |
| [concepts.md](concepts.md) | Voxels, material ids, the palette, hardness and power, chunks, volumes and grids, coordinate systems, voxel size, memory. |
| [building-worlds.md](building-worlds.md) | Writing voxels, stamps (every primitive), detail passes, noise, prefabs with grids and `Blit`, generating terrain, caching with `VolumeCache`, `.vox` files with `VoxFile`. |
| [voxel-world.md](voxel-world.md) | The `VoxelWorld` node in depth: scene contract, loading, every property, queries, carving, events, collision, edit timing, threading. |
| [streaming.md](streaming.md) | Opt-in streaming worlds: generator contract, sparse chunk store, persistence, residency and LOD, editing far from the origin, the `VoxelTerrain` node's internals and harness. |
| [streaming-rootcause.md](streaming-rootcause.md) | Why `VoxelTerrain` misses its main-thread targets: measured baseline, per-frame cost model, ranked root causes with experiments, and the plan that follows from them. |
| [voxel-terrain.md](voxel-terrain.md) | The `VoxelTerrain` node (streaming, level of detail, edits that persist): setup, settings, queries, carving, differences from `VoxelWorld`. |
| [destruction-and-debris.md](destruction-and-debris.md) | `VoxelEdit`, island detachment, `DebrisSystem` (crumbs and bodies, caps, layers), `VoxelBody`, `BoxDecomposer`. |
| [rendering.md](rendering.md) | Greedy meshing, baked and shader ambient occlusion, render regions, the shared material and its uniforms, standalone meshes with `Conversions`, the `MeshData` layout. |
| [meshing-core.md](meshing-core.md) | Using `GreedyMesher`, `MeshScheduler` and `MeshData` directly, with or without Godot. Threading model, the per-chunk version lock, dirty tracking. |
| [performance.md](performance.md) | Frame budgets and knobs, `VoxelKitStats`, the benchmark tool, memory figures from the source, tips. |
| [troubleshooting.md](troubleshooting.md) | Common problems and their fixes. |

Related files in the repository:

- `demo/Demo.cs` is a complete example scene. Open the repository in Godot 4.8 (.NET) and run `res://demo/demo.tscn`.
- `tests/VoxelKit.Core.Tests` contains unit tests. They also show correct API use.
- `tools/VoxelKit.Bench` is the benchmark program.
