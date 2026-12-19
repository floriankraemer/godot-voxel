# Troubleshooting

Each entry gives a symptom, the usual cause, and the fix. Entries are grouped by where the problem appears: the build,
the scene, the world, physics, edits, debris, and the core.

## Build

### Compile errors about pointers or unsafe code

**Symptom.** Errors such as "Pointers and fixed size buffers may only be used in an unsafe context" when building the
game, pointing into `Core/Meshing/GreedyMesher.cs`.

**Cause.** The game project does not allow unsafe code.

**Fix.** Add `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` to a `<PropertyGroup>` in the game's `.csproj`. See
[getting-started.md](getting-started.md#the-csproj-change).

### `Noise` is ambiguous

**Symptom.** `The call is ambiguous between VoxelKit.Noise and Godot.Noise`, or a similar error for `Noise.Fbm`.

**Fix.** Write `VoxelKit.Noise.Fbm(...)`. Use the same care with other names that exist in both namespaces.

### `Vector3` does not convert, or the wrong `Vector3` is used

**Symptom.** An error that `System.Numerics.Vector3` cannot be converted to `Godot.Vector3`. Or a call to a Core
method fails because a Godot vector was passed.

**Cause.** Core APIs take `System.Numerics` types. Godot APIs take `Godot` types. Both are named `Vector3`.

**Fix.** Use `System.Numerics.Vector3` for Core calls, or convert with `Conversions.ToNumerics` and `ToGodot`. Do not
add `using System.Numerics;` to a file that also uses Godot's `Vector3` unless you qualify every name.

### `Axis` or `Dir` is ambiguous

**Fix.** Write `VoxelKit.Axis.Y` and `VoxelKit.Dir.PosX` in files that use Godot.

### The solution builds, but the game shows no voxels and logs no error

See [Scene](#scene) below.

## Scene

### Shader not found, or voxels are drawn grey or wrong

**Symptom.** Errors that the shader resource `res://addons/voxelkit/shaders/...` cannot be loaded. Or the voxels draw
with a default material.

**Cause.** The add-on is not at `res://addons/voxelkit`. The shader paths are fixed strings in the code. The `.gdshaderinc`
include must sit next to the `.gdshader` files.

**Fix.** Copy the folder `addons/voxelkit` to exactly `res://addons/voxelkit`. Keep the `shaders/` folder with all three
files. Let Godot import the project again.

### Nothing is visible

Check in this order:

1. **Is the node in the tree?** A `VoxelWorld` that is never added with `AddChild` draws nothing.
2. **Is there a current camera?** Add a `Camera3D` and set `Current = true`. Without one, the viewport draws nothing.
3. **Is there a light?** Without a light, the world is dark. Add a `DirectionalLight3D`, or add a `WorldEnvironment` with
   an ambient light.
4. **Is the world loaded?** Check `IsLoaded` and `LoadProgress`. Meshing takes a few frames, and a large world can take
   longer.
5. **Are the voxels there?** Print `volume.NonEmptyChunks().Count()`. Zero means the volume is empty. Also check the
   material ids: an id with no palette entry has a zero-initialised material, which renders black with alpha 0.
6. **Is the camera inside the volume?** Walls can hide everything. Move the camera or use the world's bounds
   (`GetWorldBounds()`).
7. **Is the camera far clip too small?** The demo sets `Far = 400`. The default is larger, but a very large world may need
   more.

### Voxels appear black

**Cause.** The material id has no palette entry, or its `Rgba` is 0. An undefined id reads as black with alpha 0.

**Fix.** Define every id that you write into a volume, with `Add` or `Set`. Check the byte order: `Pack(r, g, b)` takes
red first.

### Shader parameter changes have no effect on the world

**Cause.** In shader-AO mode the world uses its own material per region. Each one copies `variation` and `ao_albedo`
from `Conversions.SharedMaterial` once, when it is created.

**Fix.** Set the uniforms on `SharedMaterial` before calling `Load`, or call `Load` again after changing them. See
[rendering.md](rendering.md#the-shared-material-and-its-uniforms).

### Changing `ShaderAo` or `RenderRegionShift` does nothing

**Cause.** Both are read when a pass starts.

**Fix.** Set them before `Load`, or call `Load` again after changing them. The demo calls `Load` again when Tab is pressed.

### The world moved and the physics is in the wrong place

**Cause.** Chunk colliders take the node's transform when they are built. Moving the node later does not move existing
colliders. The picture follows the node, so the two disagree.

**Fix.** Place the node before `Load`. Do not move, rotate or scale it while it shows a volume. If you must move it, call
`Load` again.

### Frames stutter during loading or after edits

See [performance.md](performance.md). The first things to check are `ApplyBudgetMs`, `MaxCollidersPerFrame`, the
number of carves per frame, and the size of your carve radii.

## World and loading

### `Loaded` never fires

**Cause.** `Load` was never called. Or the node is not in the tree or is not processing (for example
`ProcessMode` is disabled, or the node was freed).

**Fix.** Check that `Load` is called and the node is in the tree. `Loaded` fires once, on the first frame after the
initial pass completes. It also fires for an empty volume.

### `Loaded` fires again

**Cause.** `Load` was called again, or the node left the tree and came back. Each new pass raises the event again.

### Debris from the old world stays after `Load`

**Cause.** `Load` tears down the world but does not touch the debris system.

**Fix.** Call `DebrisSystem.Clear()` before or after `Load`. The demo does this before every load.

### `VolumeCache.Load` returns null

**Cause.** The magic number, the format version, the content hash, or the data does not match. The file may be
truncated or from an older version.

**Fix.** This is normal for a stale cache. Rebuild the volume and save it again. Change your content hash whenever the
generator or the palette changes.

### `VoxFile.Read` throws `InvalidDataException`

**Cause.** The file is not a MagicaVoxel file, a chunk length is wrong, or a model is larger than 256 voxels on an axis.

**Fix.** Check the file. Split a larger model into parts.

## Physics

### Physics rays hit the old surface right after a carve

**Cause.** The collider is rebuilt a frame or two after the edit. Until then, physics still sees the old shape.

**Fix.** Use `RaycastVoxels` when the answer must match the voxel data. It reads the volume at once. If you use a
physics ray, check `TryGetHitVoxel`: it returns false when the hit voxel is already empty, which means the collider was
stale. Or wait until `PendingChunks` is zero.

### A body or character falls through the terrain

Check in order:

1. **Is the world loaded?** Wait for `IsLoaded`. Colliders are built over several frames.
2. **Is the mask right?** The chunk bodies are on `CollisionLayer` (default layer 1). A body must have layer 1 in its
   mask (`CollisionMask` includes bit 1).
3. **Is the body in the tree and not frozen?**

### Physics ray does not report the world as collider

The chunk bodies carry the `VoxelWorld` as their object. A ray reports it as `collider` only when the ray's mask includes
`CollisionLayer`. Check the mask of the query.

### Debris bodies fall through the world

**Cause.** `DebrisSystem.BodyMask` must include the world's layer. The default is 1, which matches the world's default
`CollisionLayer`. A changed `CollisionLayer` on the world needs a matching `BodyMask`.

### Crumbs fall through the terrain

**Cause.** Crumbs collide only through `DebrisSystem.World`. It is not set.

**Fix.** Set `debris.World = world;`.

## Edits

### A carve removes nothing

Check:

1. **Power against hardness.** A voxel is removed when `power >= hardness` and hardness is not 255. Power 200 does not
   remove hardness 255 (bedrock, boundary walls).
2. **Is the world loaded?** A carve before `Load` returns an empty result.
3. **Are you aiming at solid voxels?** `RaycastVoxels` gives the first solid voxel. Print its `Material` and compare with
   the palette.
4. **Is the radius in metres?** `Carve` takes metres. A radius of 0 does nothing.

### Carved pieces disappear instead of falling

**Cause.** `world.Debris` is not set. Detached pieces are then removed from the volume without debris.

**Fix.** Create a `DebrisSystem`, set `world.Debris` and `debris.World`, and add both to the scene.

### The `Carved` box looks wrong on a rotated node

**Cause.** The event's box is built from the two corners of the changed area, transformed by the node. For a rotated
node it can miss part of the change.

**Fix.** Use the node at identity rotation. Otherwise, use `GetWorldBounds()` for the whole volume.

### Undefined materials are removed by any carve

**Cause.** An undefined id reads as hardness 0. Any power removes it.

**Fix.** Define every id that you write.

### Raw writes destroy bedrock or boundary walls

**Cause.** `Set`, `FillBox` and the stamps ignore hardness. Only `VoxelEdit` and `Carve` respect it.

**Fix.** Use `VoxelEdit` (or `Carve`) for destruction. Use raw writes for building.

## Threading

### Random crashes, exceptions or flickering meshes

**Cause.** Two threads write to a `VoxelVolume`, or to a `VoxelGrid`, at once. Or the palette was changed after it was
shared.

**Fix.** Make all writes on one thread. For a world, that is the main thread. Fill the palette before you pass it to a
world, a scheduler, or a mesher. Mesh workers read the volume safely, but they never write.

### "VoxelKit: meshing chunk (x, y, z) failed; it is shown empty"

**Cause.** A worker threw an exception while meshing. The chunk is delivered as empty, so it is invisible. The message
includes the exception.

**Fix.** Report the exception. It is a bug in the library or in a custom `IVoxelAccess` that throws.

### `MeshScheduler.Pending` never reaches zero

**Causes.**

- A loop writes a voxel in every frame, so the chunk is always dirty again.
- The owner does not call `TryTakeResult` in a loop, so results pile up and the workers pause.
- The owner never calls `Return` on taken buffers. This does not stop `Pending` but leaks pool memory.

**Fix.** Make the write pattern finite. Drain results every frame. Return every buffer.

## Core only

### A grid mesh is empty

**Cause.** The grid has no solid voxels. Also, a mesh covers only the part of the box that is inside the source.

**Fix.** Check `SolidCount` (or `RecountSolid()` after writing through `Data`).

### Faces appear along the edge of a meshed box

**Cause.** The mesher reads one voxel beyond the box from the source. A face is emitted where a solid voxel meets an
empty one. Voxels beyond the source count as empty. So a sub-box of a larger source shows faces wherever its neighbour is
empty, and shows none where the neighbour is solid.

**Fix.** Mesh from the source that holds the neighbours, as the world does for each chunk. Mesh a whole grid with its own
`Size` when you want its outer shell.

### `Set` or `Get` seems to do nothing

**Cause.** Coordinates outside the volume or grid are ignored. `Get` returns 0.

**Fix.** Check the bounds with `InBounds` (grids) or `Size`.

### `Islands.DetachFloating` returns nothing for a cut that should drop something

**Cause.** The piece is anchored. Anchors are: a voxel at `y <= 2`, a bedrock or hardness-255 voxel (with the palette
overload), or a piece bigger than `maxVoxels`.

**Fix.** Check the anchor rule in [destruction-and-debris.md](destruction-and-debris.md#what-counts-as-anchored).

### `VolumeCache.Save` output is not loaded back

**Cause.** The stream was not flushed or closed before the file was read. `Save` leaves the stream open.

**Fix.** Dispose the output stream after `Save`, then open the file for reading.

## Subclassing the world

### The world stops after a subclass change

**Cause.** A subclass overrides `_Ready`, `_EnterTree`, `_ExitTree` or `_Process` without calling `base`.

**Fix.** Call `base.<method>()` first in every override.

## Still stuck

Check the console. Then check the numbers: `VoxelKitStats` with `Enabled` set to true, and `PendingChunks`. The
benchmark (`tools/VoxelKit.Bench`) shows whether the core is fast on your machine. Compare the result with
[performance.md](performance.md).
