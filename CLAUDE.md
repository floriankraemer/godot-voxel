# VoxelKit

Destructible voxel engine add-on for Godot 4.8 C# (.NET 10).

## Layout
- `addons/voxelkit/Core/` — engine-independent core (storage, meshing, edits, IO). Built standalone by `src/VoxelKit.Core/VoxelKit.Core.csproj`.
- `addons/voxelkit/*.cs`, `addons/voxelkit/shaders/` — Godot side (nodes, RenderingServer/PhysicsServer3D upload).
- `tests/VoxelKit.Core.Tests` (xunit), `tools/VoxelKit.Bench`, `demo/`, `docs/`.

## Rules
- **Core stays engine-independent.** Nothing under `addons/voxelkit/Core/` may use Godot (or any engine) types: use `System.Numerics`, plain arrays, spans. Engine glue goes in `addons/voxelkit/*.cs`. Enforced by `tests/VoxelKit.Core.Tests/ArchitectureTests.cs`. New features (streaming, LOD, culling logic) put their logic in Core and only rendering/physics calls on the Godot side.
- **Backward compatible.** Games already use VoxelKit: public API changes are additive only; anything that changes output (vertex format, culling, LOD, storage) is opt-in until a major version. Documented shaders (`voxel.gdshaderinc`) must compile and render exactly as before for existing includers: new variants go behind a new `#define` (e.g. `VOXEL_SHADER_AO_ARRAY`, `VOXEL_COMPACT`) with their own wrapper `.gdshader` file.
- Perf changes need numbers: run the bench before and after.

## Commands
- Build: `dotnet build VoxelKit.sln` and `dotnet build VoxelKitDemo.csproj`
- Test: `dotnet test tests/VoxelKit.Core.Tests`
- Bench: `dotnet run -c Release --project tools/VoxelKit.Bench -- --quick`
