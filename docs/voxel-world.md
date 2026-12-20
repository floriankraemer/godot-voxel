# The `VoxelWorld` node

`VoxelWorld` (namespace `VoxelKit.Engine`) shows a `VoxelVolume` in the scene, gives it collision, and applies edits to
it. It is the main node of the library. This page covers it in depth. For the terms used here, see
[concepts.md](concepts.md).

`VoxelWorld` is a `Node3D`. It is also `partial`, so you can extend it. See [Subclassing](#subclassing).

## Scene contract

- **Placement.** Place the node at the origin with identity rotation and scale 1. Then voxel `(x, y, z)` has its low
  corner at world `(x, y, z) * VoxelSize`. The conversion methods honour the node's transform in any case, and the
  picture and colliders follow the node when it moves. See [Moving the node](#moving-the-node).
- **No child nodes for the terrain.** Rendering uses the `RenderingServer` directly: one server instance per render
  region and one `PhysicsServer3D` static body per non-empty chunk. Nothing appears in the scene tree below the node.
- **Collision attachment.** Each chunk body sits on `CollisionLayer` (default layer 1) and has the `VoxelWorld` attached
  as its object. A physics ray that hits the terrain reports the `VoxelWorld` as its collider. A `PhysicsDirectSpaceState3D`
  ray result can therefore be checked with `result["collider"].As<VoxelWorld>()`.
- **Per frame.** In `_Process`, the node:
  1. moves every dirty chunk into the mesh scheduler, nearest to the active camera first;
  2. applies finished meshes until the apply budget (`ApplyBudgetMs`) is used. At least one mesh is applied per frame;
  3. rebuilds at most `MaxCollidersPerFrame` chunk colliders (nearest first), once loaded.
  The node uses `ProcessPriority` 100, so it runs late in the frame.
- **Camera.** The nearest-first order uses the viewport's current `Camera3D`. Without one, the node's own origin is used.
- **Tree requirement.** The node must be in the scene tree to draw. It needs a `World3D` to draw into and a physics
  space for colliders. `Load` can be called before the node is in the tree. The pass then starts on `_EnterTree`.

## Minimal use

```csharp
var world = new VoxelWorld();
world.Loaded += () => GD.Print("ready");
AddChild(world);
world.Load(volume, palette, VoxelKit.Constants.WorldVoxelSize);
```

Full example: [getting-started.md](getting-started.md).

## Loading and progress

### `Load`

```csharp
public void Load(VoxelVolume volume, VoxelPalette palette, float voxelSize)
```

- Takes the volume and palette. The world keeps them. Do not write to either from another thread after this call.
- Clears the volume's dirty set, then requests a mesh for every chunk from `NonEmptyChunks()`.
- Returns at once. Meshing happens over the following frames. Watch `IsLoaded`, `LoadProgress` or the `Loaded` event.
- Calling `Load` again tears the previous pass down. It frees its server objects and its worker threads. The old
  volume is no longer shown. Debris from the old world is **not** removed. Call `DebrisSystem.Clear()` yourself.
- `voxelSize` is the voxel edge in metres. It is used for every conversion and for the mesh.

### Load state

| Member | Type | Meaning |
| --- | --- | --- |
| `IsLoaded` | `bool` | True once every chunk of the initial pass has its mesh and its collider. Use it before standing things on the world. Named `IsLoaded` because `Node` already has a `Ready` event. |
| `LoadProgress` | `float` | 0 to 1, for a loading bar. 0 before `Load` and before the pass starts. 1 once loaded. Computed from how many initial chunks still lack a collider. |
| `Loaded` | `event Action?` | Raised once per pass, on the frame `IsLoaded` becomes true. Calling `Load` again raises it again later. |

Things that work before `IsLoaded`:

- `Carve`, `CarveLine` and the queries. They read the volume directly.
- Placing debris. It falls on whatever is there.

Things that need `IsLoaded`:

- Standing still on the terrain. Physics colliders may not exist yet. Under the initial budget, the first
  colliders appear within a few frames. Wait for `IsLoaded` for a guaranteed result.

### `Volume`, `Palette`, `VoxelSize`

| Member | Type | Notes |
| --- | --- | --- |
| `Volume` | `VoxelVolume?` | The volume being shown. Null before `Load`. Read freely. Write only through the carve methods. Raw writes are allowed and are picked up through the dirty set, but they skip debris, islands and `Carved`. |
| `Palette` | `VoxelPalette?` | The palette given to `Load`. Null before. |
| `VoxelSize` | `float` | The voxel edge in metres. Default `Constants.WorldVoxelSize` (0.08) before `Load`. |

### Progress and pending work

`PendingChunks` (`int`, read-only) is the number of chunks that are waiting for a mesh or a collider, plus the chunks
still in the volume's dirty set. Zero means the picture and the physics match the voxel data.

## Properties

All properties are read and written on the main thread.

| Property | Type | Default | Read when | Meaning |
| --- | --- | --- | --- | --- |
| `ShaderAo` | `bool` | `true` | at the start of a pass (`Load`, or entering the tree) | Ambient occlusion mode for the world's chunks. `true`: computed per fragment in the shader. `false`: baked into vertex colours. See [rendering.md](rendering.md#ambient-occlusion). Only the world uses this. Bodies, debris and models always bake AO. |
| `Layers` | `uint` | `1` | live | Render layers of the world's chunks (`VisualInstance3D.Layers`): cameras and lights with a cull mask see the world only on these layers. |
| `MaterialOverride` | `Material?` | `null` | live | Draws the world's chunks with your material instead of the stock one (null = stock, output unchanged). See [Material override](#material-override). |
| `RenderRegionShift` | `int` | `1` | at the start of a pass | Chunks per render region edge as a power of two, clamped to 0 to 3. `1` gives regions of 2 x 2 x 2 chunks. `0` draws every chunk on its own. See [rendering.md](rendering.md#render-regions). |
| `HotChunks` | `bool` | `true` | at the start of a pass | A chunk of an uploaded render region that is edited gets its own mesh and draw call, so repeated edits re-encode only that chunk (about 0.7 ms per carve instead of re-uploading whole regions); it merges back after 2 s without edits. Trade-off: up to one extra draw call (every pass, shadows included) per recently edited chunk, about 240 at the peak of the 200-carve bench. `false`: every edit re-uploads the whole region, no extra draw calls, costlier edits. Pixels are the same either way. See [rendering.md](rendering.md#render-regions). |
| `CompactVertices` | `bool` | `false` | at the start of a pass | Opt-in. Uploads the world's render meshes with 16 bytes per vertex instead of 36 (position plus one packed value: palette id, baked AO, face axis), about 15 % less main-thread time per carve in the harness and 55 % less vertex memory. The picture is pixel-identical. Uses the shaders `voxel_compact.gdshader` / `voxel_compact_shader_ao_array.gdshader`, so a game that replaces the world's material or shader must leave it `false` (or build its shader on `voxel.gdshaderinc` with `#define VOXEL_COMPACT`). See [rendering.md](rendering.md#compact-vertices-opt-in). |
| `OcclusionCulling` | `bool` | `false` | at the start of a pass | Opt-in cave / visibility culling. Chunks no view ray from the camera's chunk can reach are not drawn in the camera pass (they still cast shadows). The picture is the same; hidden geometry is skipped. Costs a flood fill per meshed chunk on the workers and a sub-millisecond search when the camera changes chunk or a chunk's openness changes. **One camera only** (the instances are shared by all viewports). See [rendering.md](rendering.md#cave-culling-opt-in). |
| `ApplyBudgetMs` | `double` | `4.0` | every frame, after the initial pass | Main-thread milliseconds per frame for applying finished meshes and re-uploading render regions. At least one mesh is applied per frame whatever the budget. |
| `MaxCollidersPerFrame` | `int` | `2` | every frame, after the initial pass | Chunk colliders rebuilt per frame at most, nearest to the camera first. |
| `CollisionSubdivision` | `int` | `1` | at the start of a pass | Opt-in. `1`: one concave shape per chunk (as before). `2` or `4`: up to 8 or 64 shapes per chunk body, one per 16- or 8-voxel cell; an edit rebuilds only the cells whose triangles changed. Collision quads are then merged within a cell, so the triangle list differs from `1`; the surface is identical. `GetCollisionFaces` still returns every triangle. See [performance.md](performance.md#collider-cost-profiled). |
| `IslandMaxVoxels` | `int` | `20000` | at each carve | A connected piece larger than this many voxels is treated as supported and stays in place. See [destruction-and-debris.md](destruction-and-debris.md#islands). |
| `MeshWorkers` | `int` | `0` | at the start of a pass | Mesh worker threads. `0` means processor count minus 2, at least 1. |
| `CollisionLayer` | `uint` | `1` | at the start of a pass | Physics layer bits of the chunk bodies. Set before `Load`. The collision mask of chunk bodies is 0: they detect nothing. |
| `Debris` | `DebrisSystem?` | `null` | at each carve | Where carves send their debris. Without it, carving spawns nothing. Removed voxels and islands simply vanish. |

Two rules:

- Hiding the node or one of its parents (`Visible = false`) hides the world's chunks; they are RenderingServer instances, so the node forwards its visibility to them. Collision stays active while hidden, as for any hidden node.
- Set `ShaderAo`, `RenderRegionShift`, `HotChunks`, `CompactVertices` and `OcclusionCulling` before `Load`. They are read when a pass starts. Changing them later has no
  effect until the next `Load` or the next time the node enters the tree. The demo does this when you press Tab.
- `ApplyBudgetMs`, `MaxCollidersPerFrame` and `IslandMaxVoxels` take effect at once.

Edit-heavy games: turn on the project setting `physics/3d/run_on_separate_thread` (not changed by VoxelKit). Collider rebuilds then cost the main thread about 50 times less (3 ms instead of 180 ms for 200 carves in the harness); see [performance.md](performance.md#threaded-physics-physics3drun_on_separate_thread) for the caveats (direct space queries only in `_PhysicsProcess`).

### What changes during the initial pass

The source uses different budgets during the initial pass (until `IsLoaded` is true). The region budget follows the
renderer's own load phase, which ends after ten frames in a row with no dirty region. Both are constants in the source:

| Budget | During the initial pass | After the initial pass |
| --- | --- | --- |
| Mesh apply time per frame | 12 ms | `ApplyBudgetMs` (4 ms) |
| Mesh apply plus collider time per frame | Colliders may run until 14 ms after the mesh step starts. No count limit. | Colliders: `MaxCollidersPerFrame` (2) |
| Region re-upload per frame (renderer) | 8 ms, while the renderer's load phase lasts | `ApplyBudgetMs`, less the time spent applying meshes in the same frame, at least one region |

These values are constants in the source. They are not properties.

## Per-chunk visibility

```csharp
world.SetChunkVisible(new Int3(5, 1, 5), false);                 // chunk coordinates
world.SetVisibleBox(new Int3(160, 0, 160), new Int3(223, 127, 223), false); // voxel box, inclusive
bool shown = world.IsChunkVisible(new Int3(5, 1, 5));
world.ShowAllChunks();
int n = world.HiddenChunkCount;
```

Hides chunks without touching the volume, for example the ceiling or the rooms above the one the player is in. Semantics:

- **Hidden = not drawn in any pass and no shadow.** The chunk's geometry is left out of its render region's surface when the region is re-encoded, so the GPU never sees it. A hot chunk (one edited recently, with its own instance) has its instance switched off.
- **Combination.** A chunk is drawn when the node is visible (`Visible`, parents included) *and* its layer matches (`Layers`) *and* it is not hidden here. With `OcclusionCulling`, a culled chunk is drawn shadows-only; a hidden chunk is never drawn, so it is not drawn shadows-only either.
- **Granularity.** `SetVisibleBox` works on whole chunks (32 voxels): every chunk the box touches is hidden or shown. Render regions (2x2x2 chunks, `RenderRegionShift`) are an internal batching unit and not part of the API.
- **Cost.** The first hide in a region re-encodes that region once (about 0.15 to 0.3 ms per region of the harness scene), in the next pre-draw and regardless of the frame budget, so it shows in the same frame. A box over many chunks re-encodes each region once, not once per chunk. Showing is the same cost. Hiding a hot chunk is a single server call. The vertex memory of hidden chunks stays on the CPU (so showing is instant) but not on the GPU. Hiding costs no draw calls and saves them (a region with every chunk hidden has no instance).
- **Unchanged by hiding:** collision (colliders stay; use a separate mechanism if the player must not hit hidden walls), `IsSolidAt`, raycasts, carving (carving into hidden chunks works, stays hidden, and shows when unhidden), debris, and the ambient occlusion of the visible neighbours (the hidden chunk's occupancy still feeds it, so the hole shows the same shading it would have as part of the world).
- **Survives** re-meshing (carves, a neighbour arriving), hot chunk promotion and merge-back, region rebuilds, and `Load`: the hidden set belongs to the node like `Layers` and `Visible`, so you can hide chunks before the first `Load`. A new level with other geometry at the same coordinates would start partly hidden: call `ShowAllChunks()` before `Load` then.
- A chunk that is empty or outside the volume can be hidden too (it is just remembered).
- `VoxelTerrain` has no equivalent yet (its chunks come and go with streaming).

## Material override

`MaterialOverride` replaces the material the world's chunks are drawn with. It is applied live to the chunks that exist and to every later one (new regions, hot chunks, rebuilds); `null` goes back to the stock look, byte-identical to never having set it. Collision is unaffected.

VoxelKit never modifies your material. For a `ShaderMaterial` it makes one internal copy per ambient-occlusion texture page (usually one) that shares your shader, copies your parameter values into the copies every frame (only changes cost anything), and fills in the uniforms it owns. Any other material type (`StandardMaterial3D`, ...) is used as it is.

What the override must be compatible with, by world mode:

| World mode | Shader must | VoxelKit supplies |
| --- | --- | --- |
| `ShaderAo = true` (default) | `#include "res://addons/voxelkit/shaders/voxel.gdshaderinc"` after `#define VOXEL_SHADER_AO_ARRAY` (copy `voxel_shader_ao_array.gdshader`) | uniform `ao_occupancy`, instance uniform `region_layer` |
| `ShaderAo = false` | include the file with no define (copy `voxel.gdshader`), or any shader/`StandardMaterial3D` that reads the vertex colour | nothing |
| `CompactVertices = true` | add `#define VOXEL_COMPACT` (copy `voxel_compact.gdshader` or `voxel_compact_shader_ao_array.gdshader`); a `ShaderMaterial` is required | uniforms `voxel_palette`, `voxel_size`, `voxel_axis_normal` (plus the above) |

Rules:

- `variation` and `ao_albedo` are ordinary uniforms of the include: set them on your material. The values of the stock `SharedMaterial` are not copied to an override.
- Setting the property to a material whose shader has not got the uniform the mode needs gives a warning once: a shader-AO world with an override that has no `ao_occupancy` draws without AO; a baked-AO world with an override that declares `ao_occupancy`, or a compact world with a material without `voxel_palette`, is not applied (the stock material stays) because it could not render correctly.
- A plain unshaded shader (for example a flat debug colour that ignores the vertex streams) is fine in the non-compact modes.
- Changing the `Shader` of your `ShaderMaterial` later is picked up the next frame; `next_pass` and `render_priority` are copied when the copy is made (re-assign the property after changing them).
- Instance uniforms other than `region_layer` are not available (the instances are shared by regions).

A shader file that changes the look of the stock shader, for a shader-AO world:

```glsl
shader_type spatial;
render_mode cull_back, diffuse_burley, specular_schlick_ggx;
#define VOXEL_SHADER_AO_ARRAY
#include "res://addons/voxelkit/shaders/voxel.gdshaderinc"
```

(this is `voxel_shader_ao_array.gdshader` itself; put your own `uniform`s before the include and your own code after it, or copy the include to edit it.)

```csharp
world.MaterialOverride = new ShaderMaterial { Shader = GD.Load<Shader>("res://my_voxel.gdshader") };
```

## Queries

All queries read the current voxel data. They do not use physics. A carve is visible to them at once.

| Method | Signature | Result |
| --- | --- | --- |
| `WorldToVoxel` | `Int3 WorldToVoxel(Vector3 world)` | The voxel that contains a world point. May lie outside the volume. |
| `VoxelToWorld` | `Vector3 VoxelToWorld(Int3 voxel)` | World position of a voxel's **centre**. |
| `VoxelCornerToWorld` | `Vector3 VoxelCornerToWorld(Int3 voxel)` | World position of a voxel's **low corner**. An island's grid corner is at this point for its `Origin`. |
| `IsSolidAt` | `bool IsSolidAt(Vector3 world)` | True when the point lies in a solid voxel. False outside the volume and before `Load`. |
| `MaterialAt` | `byte MaterialAt(Vector3 world)` | Material id at a world point. 0 when empty, outside or before `Load`. |
| `TryGetHitVoxel` | `bool TryGetHitVoxel(Vector3 hitPoint, Vector3 hitNormal, out Int3 voxel, out byte material)` | Maps a physics hit to the voxel that was struck. Steps half a voxel from the hit point against the normal and reads that voxel. Returns false when that voxel is empty, which means the collider was stale. |
| `RaycastVoxels` | `bool RaycastVoxels(Vector3 from, Vector3 to, out VoxelRayHit hit)` | Walks the voxel grid from `from` to `to` (world space) and reports the first solid voxel entered. |
| `SolidLength` | `float SolidLength(Vector3 from, Vector3 to)` | Metres of solid material along the segment. Gaps are not counted. 0 when the segment touches nothing. |
| `GetCollisionFaces` | `Vector3[] GetCollisionFaces(Aabb worldBounds)` | World-space collision triangles of every chunk whose bounds intersect `worldBounds`. Three vertices per triangle. Allocates a new array. For baking only, never per frame. |
| `GetWorldBounds` | `Aabb GetWorldBounds()` | World-space bounds of the whole volume. |

### `VoxelRayHit`

`RaycastVoxels` fills a `VoxelRayHit` struct:

| Field | Type | Meaning |
| --- | --- | --- |
| `Point` | `Vector3` | World position where the ray enters the solid voxel. |
| `Normal` | `Vector3` | Unit normal of the face that was entered, in world space. Axis-aligned for a node with no rotation. |
| `Voxel` | `Int3` | The solid voxel. |
| `Material` | `byte` | Its material id. |
| `Distance` | `float` | Metres from `from` to `Point`. |

Behaviour:

- A ray that starts inside a solid voxel reports that voxel with `Distance` 0, `Point` equal to `from`, and a normal
  that opposes the ray.
- A ray that never reaches a solid voxel before `to` returns false.
- A ray of zero length returns false when the start point is empty, and reports a hit when it is inside a solid voxel.

Use `RaycastVoxels` for line of sight, wall thickness, and for projectiles that must not tunnel through a wall whose
collider is being rebuilt. It sees only the world, not bodies, debris or characters.

```csharp
if (_world.RaycastVoxels(eye, target, out VoxelRayHit hit))
{
    // Something solid lies between eye and target at hit.Distance metres.
}
```

### `SolidLength`

Use it for penetration checks. For example, the thickness of a wall between two points:

```csharp
float thickness = _world.SolidLength(a, b); // metres of solid along the segment
```

## Coordinate conversion

The conversions honour the node's transform:

```csharp
Int3 voxel = _world.WorldToVoxel(hitPoint);
Vector3 centre = _world.VoxelToWorld(voxel);       // centre of the voxel, world space
Vector3 corner = _world.VoxelCornerToWorld(voxel); // low corner of the voxel, world space
```

`VoxelToWorld` is `Xf * ((voxel + 0.5) * VoxelSize)`. `VoxelCornerToWorld` is `Xf * (voxel * VoxelSize)`. `WorldToVoxel`
applies the inverse transform, divides by `VoxelSize`, and floors.

The conversions read the node's `GlobalTransform` once it is in the tree, and its `Transform` before that.

## Carving

Carving removes voxels, detaches unsupported pieces, and spawns debris. It is the only destruction path that respects
hardness.

### Overloads

| Method | Signature | Notes |
| --- | --- | --- |
| `Carve` | `EditResult Carve(Vector3 world, float radiusMeters, byte power, bool spawnDebris = true)` | Sphere at a world point. |
| `Carve` | `EditResult Carve(Vector3 world, float radiusMeters, byte power, Vector3 debrisVelocity)` | Sphere, with crumbs starting at `debrisVelocity` (m/s, world space). Always spawns debris. |
| `CarveLine` | `EditResult CarveLine(Vector3 from, Vector3 to, float radiusMeters, byte power, bool spawnDebris = true)` | Capsule (a tube with round ends) from `from` to `to`. |

Notes on the overloads:

- A call `Carve(p, r, 200)` uses the first overload with `spawnDebris` true.
- A call `Carve(p, r, 200, someVector3)` picks the velocity overload.
- The power is a `byte`. An integer constant such as `200` converts implicitly.

### What a carve does

In this order:

1. The sphere or capsule is converted to voxel space. The radius is divided by `VoxelSize`. Under a node that is
   rotated or uniformly scaled, the radius is in grid metres (the node's local frame), so keep the node at scale 1.
2. `VoxelEdit` removes every carvable voxel whose centre lies inside the shape. A voxel is carvable when
   `VoxelPalette.CanCarve(id, power)` is true. See [concepts.md](concepts.md#hardness-and-power).
3. `Islands.DetachFloating` finds connected pieces that lost their support. Each such piece is removed from the volume.
4. Crumbs. If `spawnDebris` is true and `Debris` is set, the sampled removed voxels (at most 256 samples) become crumbs.
   Each sample makes one crumb, and up to three smaller extra crumbs for a large edit. The velocity argument becomes
   their base velocity. The debris system caps the number of crumbs per frame.
5. Bodies. Each detached piece becomes a `VoxelBody` at its place, with a share (25 percent) of `debrisVelocity`. If
   `Debris` is null or `spawnDebris` is false, the pieces are removed and nothing is spawned.
6. `Carved` is raised when at least one voxel was removed.

The returned `EditResult` covers the shape only. Its `Min`, `Max` and `Samples` are in volume voxel coordinates.
Islands are not in its counts. `Removed` counts the shape's voxels only; the `Carved` event count includes islands.

If the world is not loaded, every carve returns an empty result.

### Choosing a power

`power` is compared with each material's hardness. Pick one scale for the whole game. For example:

| Power | Removes |
| --- | --- |
| 0 | Hardness 0 only. Usually nothing you care about. |
| 20 | Soft materials such as earth and plants. |
| 60 to 120 | Stone, concrete and metal, depending on the palette. |
| 200 | Almost every material. Never bedrock. |
| 255 | Everything except hardness 255. |

The numbers are examples. Hardness values belong to your palette.

### The returned `EditResult`

| Member | Type | Meaning |
| --- | --- | --- |
| `Removed` | `int` | Voxels removed by the shape. |
| `Min`, `Max` | `Int3` | Inclusive bounds of the changed voxels. Meaningful only when `Any` is true. |
| `Samples` | `List<RemovedVoxel>` | At most 256 removed voxels, sampled. Used to spawn crumbs. |
| `Any` | `bool` | True when at least one voxel was removed. |

## Events

| Event | Signature | When |
| --- | --- | --- |
| `Loaded` | `event Action?` | Once per pass, when `IsLoaded` becomes true. |
| `Carved` | `event Action<Aabb, int>?` | After every carve that removed at least one voxel. The first argument is a world-space box, the second the number of voxels removed, islands included. |

```csharp
world.Carved += (Aabb bounds, int removed) =>
{
    // For example, rebake navigation for the changed region.
    GD.Print($"{removed} voxels changed in {bounds}");
};
```

Notes:

- The `Carved` box is the changed voxel box (sphere and detached islands) transformed into world space as a whole,
  so it encloses the change for a rotated or scaled node too.
- `Carved` is not raised for raw writes through `Volume`.
- Handlers run on the main thread, inside the carve call.

## Collision

### Layers and masks

- Chunk bodies are static. Their collision layer is `CollisionLayer` (default 1). Their mask is 0.
- A physics body that should stand on the terrain must have a mask that includes that layer.
- The shape is a concave polygon built from the chunk's collision triangles. Back faces collide too (`backface_collision`).
- A chunk with no solid voxels has no body.

The demo project names layer 1 "World" and layer 5 "Debris" in `project.godot`.

### Edit timing

An edit changes the voxel data at once:

| Immediately | Within about two frames (normally) |
| --- | --- |
| `IsSolidAt`, `MaterialAt`, `RaycastVoxels`, `SolidLength`, `TryGetHitVoxel` | The picture (mesh) of the changed chunks. |
| `Volume.Get`, `Volume.IsSolid` | The physics collider of the changed chunks. |
| Crumb and debris collision with `DebrisSystem.World` (it uses `IsSolidAt`) | Physics rays and bodies against the terrain. |

Until the collider is rebuilt, physics rays hit the old surface. Use `RaycastVoxels` when the answer must match the
data.

`PendingChunks` tells you when everything has caught up.

### Navigation baking

Chunk colliders are server objects with no nodes. A scene-tree parse finds nothing. Use `GetCollisionFaces` instead:

```csharp
Vector3[] faces = _world.GetCollisionFaces(_world.GetWorldBounds());
// Three vertices per triangle, world space. Feed them to your navigation baker.
```

The faces reflect the colliders as built. An edit from the last frame or two may be missing. Wait for
`PendingChunks == 0` before baking. Use `Carved` to know when to bake again.

## Threading

Every member of `VoxelWorld` is **main-thread only**.

- Call `Load`, `Carve`, the queries and the properties on the main thread.
- The volume and palette you pass to `Load` belong to the world. Do not write to them from another thread afterwards.
- The mesh workers run on their own threads. They read the volume through the lock-free scheme described in
  [meshing-core.md](meshing-core.md#threading-model). You do not need to coordinate with them.
- Do not call `Dispose` on the internal scheduler. The node does this in `Teardown`.

## Moving the node

Every frame, in `_Process`, the world compares its global transform with the last one. When it changed, it moves all
render regions (before the next draw) and all chunk bodies to the new transform. A moved, rotated or scaled world
therefore looks and collides in the right place from the next frame on.

Notes:

- Chunk bodies are static and are teleported, not moved with velocity. Bodies resting on the world are not carried along.
- Between the move and the world's next `_Process`, physics still sees the old place.
- Moving costs one server call per region and per chunk body on the frame of the move. Avoid moving a large world every
  frame.

## Lifecycle

| Event | What the node does |
| --- | --- |
| `_Ready` | Sets `ProcessPriority` to 100 and enables processing. |
| `_EnterTree` | Starts a pass when a volume is set and no pass is running. |
| `_ExitTree` | Tears the pass down: frees the mesh workers, the server meshes and the collider bodies. |
| `Load` | Tears down any previous pass, then starts a new one when the node is in the tree. |

When the node leaves the tree and comes back, the pass starts again from the same volume. Its chunks are requested
again, and the `Loaded` event fires again.

## Subclassing

`VoxelWorld` is `partial` and not sealed. The node's lifecycle methods (`_Ready`, `_EnterTree`, `_ExitTree`,
`_Process`) hold the logic of the node. If you override one of them, call `base` first. Otherwise meshing, rendering or
collision stop.

## Full API summary

| Kind | Members |
| --- | --- |
| Settings | `ShaderAo`, `Layers`, `MaterialOverride`, `RenderRegionShift`, `HotChunks`, `CompactVertices`, `OcclusionCulling`, `ApplyBudgetMs`, `MaxCollidersPerFrame`, `IslandMaxVoxels`, `MeshWorkers`, `CollisionLayer`, `Debris` |
| State | `Volume`, `Palette`, `VoxelSize`, `IsLoaded`, `LoadProgress`, `PendingChunks` |
| Lifecycle | `Load(VoxelVolume, VoxelPalette, float)` |
| Visibility | `SetChunkVisible`, `IsChunkVisible`, `SetVisibleBox`, `ShowAllChunks`, `HiddenChunkCount` |
| Events | `Loaded`, `Carved` |
| Coordinates | `WorldToVoxel`, `VoxelToWorld`, `VoxelCornerToWorld` |
| Queries | `IsSolidAt`, `MaterialAt`, `TryGetHitVoxel`, `RaycastVoxels`, `SolidLength` |
| Edits | `Carve` (2 overloads), `CarveLine` |
| Collision and bounds | `GetCollisionFaces`, `GetWorldBounds` |
| Types | `VoxelRayHit` (struct, namespace `VoxelKit.Engine`) |
