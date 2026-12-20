# VoxelKit for Godot

[![CI](https://github.com/floriankraemer/godot-voxel/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/floriankraemer/godot-voxel/actions/workflows/ci.yml)
[![Tests](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/floriankraemer/godot-voxel/badges/tests.json)](https://github.com/floriankraemer/godot-voxel/actions/workflows/ci.yml)
[![Core coverage](https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/floriankraemer/godot-voxel/badges/coverage.json)](https://github.com/floriankraemer/godot-voxel/actions/workflows/ci.yml)
[![codecov](https://codecov.io/gh/floriankraemer/godot-voxel/graph/badge.svg)](https://codecov.io/gh/floriankraemer/godot-voxel)
[![Quality Gate](https://sonarcloud.io/api/project_badges/measure?project=floriankraemer_godot-voxel&metric=alert_status)](https://sonarcloud.io/summary/new_code?id=floriankraemer_godot-voxel)
[![Maintainability](https://sonarcloud.io/api/project_badges/measure?project=floriankraemer_godot-voxel&metric=sqale_rating)](https://sonarcloud.io/summary/new_code?id=floriankraemer_godot-voxel)
[![Reliability](https://sonarcloud.io/api/project_badges/measure?project=floriankraemer_godot-voxel&metric=reliability_rating)](https://sonarcloud.io/summary/new_code?id=floriankraemer_godot-voxel)
[![Security](https://sonarcloud.io/api/project_badges/measure?project=floriankraemer_godot-voxel&metric=security_rating)](https://sonarcloud.io/summary/new_code?id=floriankraemer_godot-voxel)
[![CodeQL](https://github.com/floriankraemer/godot-voxel/actions/workflows/codeql.yml/badge.svg?branch=main)](https://github.com/floriankraemer/godot-voxel/actions/workflows/codeql.yml)
[![License](https://img.shields.io/github/license/floriankraemer/godot-voxel)](LICENSE)

Destructible voxel worlds for Godot 4 in C#. VoxelKit stores large worlds in chunks, meshes them with a greedy
mesher on worker threads, gives them collision, and lets you carve them at runtime. Loose pieces break off and fall as
rigid bodies, and small fragments fly off as debris.

It works with stock Godot .NET. There is no GDExtension or engine module: the add-on is plain C# that talks to
`RenderingServer` and `PhysicsServer3D` directly.

![Demo scene: terrain, a carved brick house and flying debris](docs/images/demo.png)

## Features

- **Chunked volumes.** 32³-voxel chunks, one byte per voxel (a material id). A chunk filled with a single material
  needs no storage, so empty air and solid ground cost almost nothing.
- **Greedy meshing on all cores.** Faces on the same plane merge into large quads. Meshing runs on a thread pool,
  nearest chunks first. Writers and the mesher threads share the data without locks.
- **Ambient occlusion.** Either baked into vertex colours, or computed in the shader from a small occupancy texture.
  The shader mode lets faces merge across AO changes and needs about 15 to 45 % fewer quads.
- **Few draw calls.** Chunks are drawn in render regions (2×2×2 chunks by default), one mesh and one instance per
  region.
- **Collision.** One static concave body per chunk, rebuilt within a per-frame budget. Physics rays that hit the world
  report the `VoxelWorld` node.
- **Destruction.** Sphere and capsule carving with per-material hardness, so some materials resist weak edits and
  some cannot be destroyed at all. Pieces that lose support are detached by flood fill and become `VoxelBody`
  rigid bodies.
- **Debris.** Thousands of crumb cubes in a single MultiMesh plus capped rigid debris bodies, recycled
  automatically.
- **Queries.** Exact voxel raycasts that do not depend on physics, solid-length measurement along a segment, and
  lookups by point or by physics hit.
- **World building helpers.** Stamps (box, hollow box, cylinder, sphere, ellipsoid, wedge, stairs, pipe, arch, blit),
  detail passes (bricks, panel seams, rivets, weathering, grime, rubble) and value/fBm noise.
- **I/O.** A fast binary volume cache, and MagicaVoxel `.vox` import and export.
- **Engine-independent core.** Everything except rendering, physics and nodes lives in `addons/voxelkit/Core` and uses
  only `System.Numerics`, so you can generate or process worlds in tools, servers and tests without Godot.

## Requirements

- Godot 4.8 .NET (tested with 4.8 rc2). Earlier 4.x versions may work but are not tested.
- .NET 10 SDK (`net10.0`).

## Installation

1. Copy `addons/voxelkit` into your project so that it sits at `res://addons/voxelkit`. Keep that path: the shaders
   are loaded from it.
2. Allow unsafe code in your game's `.csproj`, because the mesher uses pointers on hot paths:

   ```xml
   <PropertyGroup>
     <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
   </PropertyGroup>
   ```

3. Build. The Godot C# SDK compiles the add-on, including `Core/`, into your game's assembly.

Enabling the editor plugin under *Project Settings > Plugins* is optional. VoxelKit registers no custom nodes;
everything is created from code.

## Quick start

```csharp
using Godot;
using VoxelKit;
using VoxelKit.Engine;

public partial class World : Node3D
{
    public override void _Ready()
    {
        // Materials. Id 0 is always empty; Add returns the next id (1, 2, ...).
        var palette = new VoxelPalette();
        byte bedrock = palette.Add(new VoxelMaterial(0x26262BFF, 1.0f, 0f, 0f, MatClass.Bedrock, Constants.Indestructible));
        byte stone = palette.Add(new VoxelMaterial(0x7D7A75FF, 0.85f, 0f, 0f, MatClass.Stone, 60));

        // A 4 x 2 x 4 chunk volume (128 x 64 x 128 voxels, 10.2 x 5.1 x 10.2 m at 8 cm per voxel).
        var volume = new VoxelVolume(new Int3(4, 2, 4));
        volume.FillBox(Int3.Zero, new Int3(128, 2, 128), bedrock);
        volume.FillBox(new Int3(0, 2, 0), new Int3(128, 20, 128), stone);
        Stamps.Sphere(volume, new System.Numerics.Vector3(64, 20, 64), 12f, stone);

        // The world node meshes the volume, builds colliders and handles edits.
        var world = new VoxelWorld();
        var debris = new DebrisSystem { World = world };
        world.Debris = debris;
        AddChild(world);
        AddChild(debris);
        world.Load(volume, palette, Constants.WorldVoxelSize);

        world.Loaded += () =>
        {
            // Blow a 1 m hole into the hill with edit power 100. Stone (hardness 60) gives way; bedrock never does.
            world.Carve(world.VoxelToWorld(new Int3(64, 30, 64)), 1.0f, 100);
        };

        AddChild(new Camera3D { Position = new Vector3(5, 6, 16) });
        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-50, -30, 0) });
    }
}
```

For a complete scene with a fly camera, click-to-carve and an AO toggle, see [`demo/Demo.cs`](demo/Demo.cs).

## Documentation

The full guide is in [`docs/`](docs/README.md):

- [Getting started](docs/getting-started.md)
- [Concepts](docs/concepts.md): materials, hardness, chunks, coordinates
- [Building worlds](docs/building-worlds.md): stamps, detail passes, noise, caching, `.vox` files
- [The VoxelWorld node](docs/voxel-world.md): loading, queries, raycasts, carving, events, collision
- [Destruction and debris](docs/destruction-and-debris.md)
- [Rendering](docs/rendering.md): greedy meshing, ambient occlusion modes, render regions, model meshes
- [Using the meshing core directly](docs/meshing-core.md)
- [Performance](docs/performance.md)
- [Performance research](docs/research.md): techniques from the literature and the planned roadmap
- [Troubleshooting](docs/troubleshooting.md)

## Repository layout

| Path | What it is |
|---|---|
| `addons/voxelkit/` | The add-on: copy this folder into your project. |
| `addons/voxelkit/Core/` | Engine-independent core (namespace `VoxelKit`): volumes, palette, meshing, edits, building, I/O. |
| `addons/voxelkit/*.cs` | Godot side (namespace `VoxelKit.Engine`): `VoxelWorld`, `DebrisSystem`, `VoxelBody`, rendering and collision. |
| `addons/voxelkit/shaders/` | The voxel shader, with baked and shader-computed AO variants. |
| `demo/` | A runnable demo scene. Open the repository folder in Godot to try it. |
| `src/VoxelKit.Core/` | A plain .NET project that compiles `addons/voxelkit/Core` without Godot. |
| `tests/VoxelKit.Core.Tests/` | xUnit tests for the core. |
| `tools/VoxelKit.Bench/` | Benchmark: world build, meshing throughput, cache, carve and remesh latency. |
| `docs/` | Documentation. |

## Building and testing

```sh
dotnet build VoxelKit.sln
dotnet test tests/VoxelKit.Core.Tests
dotnet run -c Release --project tools/VoxelKit.Bench -- --quick
```

To run the demo, open the repository folder in Godot 4.8 .NET and press Play.

## Using the core without Godot

Reference `src/VoxelKit.Core/VoxelKit.Core.csproj` from any .NET project, or copy `addons/voxelkit/Core` into it. The
core only needs `System.Numerics`, so you can generate worlds, save them with `VolumeCache` and mesh them with
`GreedyMesher` in command-line tools, dedicated servers or tests.

## License

MIT. Copyright (c) 2026 Florian Krämer. See [LICENSE](LICENSE).
