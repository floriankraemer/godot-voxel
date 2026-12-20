# The `VoxelTerrain` node

`VoxelTerrain` (namespace `VoxelKit.Engine`) is the streaming counterpart of [`VoxelWorld`](voxel-world.md). `VoxelWorld` shows one
fixed-size volume that is fully resident. `VoxelTerrain` shows an unbounded world that your `IVoxelGenerator` produces on demand, around a
moving focus, with nine (by default) rings of level of detail: with 8 cm voxels the last ring ends near 10 km. It is opt-in and
additive: `VoxelWorld` and every existing API behave exactly as before. The mechanics are in [streaming.md](streaming.md).

`VoxelTerrain` is a `partial` `Node3D`. Terms: **level 0** is full resolution, level `n` has cells of `2^n` voxels. "Resident" means
loaded into memory.

## Scene contract

- **Placement.** Like `VoxelWorld`: simplest at the origin, identity rotation and scale 1. Voxel `(x, y, z)` has its low corner at world `(x, y, z) * VoxelSize`. The conversion methods and the picture follow the node's transform. Coordinates are signed; keep level-0 chunk `y` within +-2^23 (see [streaming.md](streaming.md#limits-of-the-packed-keys)).
- **No child nodes.** Rendering and level-0 collision use the servers directly. Colliders are on `CollisionLayer` with the `VoxelTerrain` attached as object, so a physics ray reports it as `collider`.
- **`Visible` and `Layers`.** Chunks are drawn through the `RenderingServer`, so the node's own `Visible` would not reach them; the node forwards it (`IsVisibleInTree()`, on `NotificationVisibilityChanged`) and applies `Layers` as the render layer mask. Colliders stay active when the node is hidden. Cave culling is separate from `Visible`.
- **Per frame** (`_Process`, priority 100): measure the focus velocity, `ResidencyManager.Update`, apply display events to the renderer (non-atomic during the first fill, atomic afterwards so a coarse-to-fine swap is one frame), queue level-0 collision of shown level-0 meshes (removed when the chunk hides), build colliders nearest first, re-run cave culling when needed.
- **Tree requirement.** The node must be in the tree to run. `Start` can be called earlier; streaming begins on `_EnterTree`. Leaving the tree stops streaming (edits are saved); entering again restarts it.
- **Threading.** Every member is main-thread only. The generator is called from worker threads.

## Minimal use

```csharp
var terrain = new VoxelTerrain { SavePath = "user://my_world" };
terrain.InitialDetailLoaded += () => GD.Print("detail loaded");
AddChild(terrain);
terrain.Start(new HeightmapGenerator(), palette, VoxelKit.Constants.WorldVoxelSize);
// the viewport's current Camera3D drives streaming
```

Full example: `demo/terrain/TerrainDemo.cs` (run `res://demo/terrain/terrain.tscn`: fly with WASD/QE, Shift = 10x, wheel = base speed, left click carves, F1 stats).

## Setup

| Member | Meaning |
| --- | --- |
| `Start(generator, palette, voxelSize, options = null)` | Starts (or restarts, saving first). Returns at once. `options` is a full `ResidencyOptions`; the node replaces its `VoxelSize`, `Store` (when `SavePath` is set), `ShaderAo`, `PackRender`, `CollisionSplit`, and `Connectivity` (when `OcclusionCulling`) with its own settings, and with options given `Levels`, `Radius`, `VerticalRadius`, `UpdateBudgetMs`, `MeshWorkers` are ignored. |
| `Stop()` | Stops, saves edits, frees every server object and worker. `Start` again to reuse the node. |
| `Save()` | Writes edited chunks and flushes the store (blocks until the IO thread is done). Runs automatically on `Stop`, leaving the tree and the window's close request. |
| `SavePath` | Directory of the edit store. `user://` and `res://` are globalized. Null or empty (default): edits are not saved. Only edited chunks are written; unedited chunks are regenerated. Read by `Start`. |
| `Focus` | `Node3D` whose position and velocity drive residency. Default null: the viewport's active `Camera3D`, else the node's origin. Velocity is measured between frames (smoothed; a step above 2000 m/s counts as a teleport and resets it). Live. |

## Settings

Read by `Start` unless marked live.

| Property | Default | Meaning |
| --- | --- | --- |
| `ShaderAo` | true | As `VoxelWorld.ShaderAo`. |
| `CoarseShaderAo` | true | With `ShaderAo`: false meshes levels above 0 with the mesher's baked AO (no occupancy texture). Measured a net loss, see streaming.md; off by default. |
| `CompactVertices` | false | As `VoxelWorld.CompactVertices` (all levels). |
| `OcclusionCulling` | false | Cave culling of level 0 over a `CaveCullerWindow` of (2R+1) x (2RV+1) x (2R+1) chunks around the camera. As `VoxelWorld`: culled chunks still cast shadows; assumes one camera. Coarse levels are never culled. |
| `HotChunks` | **false** | As `VoxelWorld.HotChunks` for level 0 (live). Default differs: the streamer remeshes chunks when neighbours arrive, which would look like edits and cost draw calls. |
| `CollisionLayer` | 1 | Physics layer bits of level-0 chunk bodies. |
| `MaxCollidersPerFrame` | 2 | Colliders built per frame, nearest first (live). While more than 8 times this are waiting, up to 1.5 ms per frame is spent on more. |
| `CollisionSubdivision` | 1 | 1, 2 or 4 sub-cells per chunk edge, as `VoxelWorld`. |
| `IslandMaxVoxels` | 20000 | Flood-fill cap for cut-loose pieces (live). |
| `MeshWorkers` | 0 | Mesh threads; 0 = cores - 2. |
| `Debris` | null | Where carves send debris. Also set `DebrisSystem.Terrain` so crumbs collide with the terrain (resident level 0 only). |
| `Levels` | 9 | Number of LOD levels, 1 to 24. |
| `Radius` | 8 | Horizontal half extent per level, in chunks of that level (even, at least 4). |
| `VerticalRadius` | 4 | Vertical half extent per level (even, at least 4). |
| `UpdateBudgetMs` | 1.5 | Main-thread budget of one residency update. |
| `ClosedChunks` | true | Chunks are meshed with walls on all six faces so neighbours and level borders never change their geometry; AO unchanged. See [streaming.md](streaming.md#closed-chunk-meshes-closedchunks-measured). Costs about 14 % more vertices in surface chunks (buried in the ground), more collision triangles at level 0 (buried walls), and a camera inside the terrain sees the walls. |
| `AdaptiveDetail`, `AdaptiveDetailSeconds` | false, 1.5 | Speed-dependent finest level, see [Adaptive detail](#adaptive-detail-fast-focus-drops-the-finest-levels). |
| `CoarseRegionShift` | 1 | Chunks per region edge of levels 1 and up as a power of two (0 to 3); level 0 always uses 2x2x2. Smaller regions make each re-upload cheaper (measured: 4x4x4 regions cost 2x the pre-draw time at 50 m/s) for more instances. |
| `ApplyBudgetMs` | 4 | Milliseconds per frame for non-atomic region uploads (live). |
| `CoarseShadows`, `CoarseLevel` | true, 1 | Whether levels `>= CoarseLevel` cast shadows (live). |
| `Layers` | 1 | Render layer mask (live). |
| `MaterialOverride` | null | Material drawn instead of the stock one on every LOD level (live; null = stock). Same rules as the world's [material override](voxel-world.md#material-override): include `voxel.gdshaderinc` with `VOXEL_SHADER_AO_ARRAY` (and `VOXEL_COMPACT` with `CompactVertices`). Each level keeps its own copy of the material. With `CoarseShaderAo = false` the coarse levels use baked AO, so an override that declares `ao_occupancy` applies to level 0 only (warning once per level); an override without it restyles all levels. |

Read-only: `FinestLevel`, `Palette`, `Generator`, `VoxelSize`, `Residency` (the `ResidencyManager`, for statistics), `IsRunning`, `IsInitialDetailLoaded`, `PendingChunks`, `ColliderCount`, `RenderCounts`, `CullCounts`, `GetStreamStats()`.

## Adaptive detail: fast focus drops the finest levels

`AdaptiveDetail = true` (default **false**; read by `Start`) makes the streamer stop feeding levels that the focus outruns. The finest level kept is the first one the focus needs at least `AdaptiveDetailSeconds` (default 1.5) to cross: a level's half extent is `Radius * 32 * VoxelSize * 2^n` (20.5 m * 2^n with the defaults), so level 0 stays up to 13.6 m/s, level 1 to 27, level 2 to 55, level 3 to 109, level 4 to 218, level 5 to 437 m/s. The speed is the node's smoothed focus velocity. The level **rises at once** when the speed rises; it **drops** (finer levels return) only when a finer level would serve the speed with a 25 % margin for 0.5 s without a break, so hovering around a threshold does not flip levels. `FinestLevel` tells the current one. Without it a 50 m/s flight crosses level 0 every 0.8 s and the streamer is always behind, which costs 5 to 6 ms of main thread per frame in a Debug assembly; with it 1.5 (measured, see [streaming.md](streaming.md#adaptive-detail-measured)).

**Gameplay trade-off: while a level is off there is nothing of it, in particular no level-0 collision, no edit or carve, no raycast hit, `IsSolidAt` is false and debris does not collide with the ground there.** Those exist only on resident level-0 chunks. The ground still draws, from the next coarser level (half the resolution per level of drop), and nothing opens a hole (a displayed chunk stays until what replaces it is meshed, in both directions). When the focus slows down the finer levels come back: level 0 about 1 to 2 s after a stop from 300 m/s (0.1 s for the coarse ones). A physics body that is inside level 0's region while it is off has no floor. Use it for flying cameras, vehicles and spectators; for a character that walks, jumps and digs, keep it off (speeds above 13 m/s with the default are above running anyway), or raise the speed at which level 0 goes by lowering `AdaptiveDetailSeconds` (0.5 keeps level 0 up to 41 m/s). With explicit `ResidencyOptions`, `FinestLevelSeconds` and `FinestLevelRelaxSeconds` are the Core settings behind it.

## Events

| Event | Meaning |
| --- | --- |
| `InitialDetailLoaded` | Once per `Start`, on the frame everything the first focus asked for is meshed, shown and has its collider (`IsInitialDetailLoaded`). Not "all levels everywhere" for ever after: streaming continues as the focus moves. |
| `OriginShifted(Vector3 delta)` | Only with `RebaseThreshold` > 0: after the floating origin shifted; move your nodes by `-delta` (see [Floating origin](#floating-origin)). |
| `Carved(Aabb world, int removed)` | After a carve that removed voxels; island voxels included. As `VoxelWorld.Carved`. |

## Coordinates and queries

`WorldToVoxel`, `VoxelToWorld` (voxel centre) and `VoxelCornerToWorld` work like `VoxelWorld`'s, for any point. The queries below see **resident level-0 chunks only**; elsewhere they report empty.

| Method | Notes |
| --- | --- |
| `IsSolidAt(Vector3 world)` | False outside resident level 0. |
| `MaterialAt(Vector3 world)` | 0 outside resident level 0. |
| `TryGetHitVoxel(point, normal, out voxel, out material)` | As `VoxelWorld`. |
| `RaycastVoxels(from, to, out VoxelRayHit hit)` | DDA as `VoxelWorld`, after clipping the segment to the box of resident level-0 chunks: terrain only drawn at coarser levels, or not loaded yet, is never hit (the ray passes through it). Exact and current with edits. |
| `GetCollisionFaces(Aabb)` | Level-0 collision triangles in world space; allocates; for baking. |

There is no `SolidLength`.

## Carving

`Carve(world, radius, power, spawnDebris = true)`, `Carve(world, radius, power, debrisVelocity)` and `CarveLine(from, to, radius, power, spawnDebris = true)` behave like `VoxelWorld`'s and return the sphere's `EditResult` in voxel coordinates, with these differences:

- Only resident level-0 chunks change. A carve entirely outside them is a no-op with an empty result; one at the edge changes only the resident part.
- The edit marks the chunks edited: they are saved (with `SavePath`) when evicted or on `Save`, and their coarser ancestors are re-derived within a few frames, so far levels show the edit later than level 0.
- Floating pieces: a voxel next to a chunk that is not resident, or on the edge of the resident area, counts as anchored. A piece that floats right at that edge stays until the neighbour loads and the next edit nearby. Bedrock and indestructible materials anchor as before. Pieces become `DebrisSystem` bodies as in `VoxelWorld`.
- Edits in distant (coarse-only) terrain are not supported.

## Floating origin

Opt-in: `RebaseThreshold` (metres, default 0 = off, live). When the focus is farther than that from the node's local zero the node shifts an internal origin (`OriginVoxels`, whole steps of 64 voxels = 5.12 m at 8 cm)
toward it, so that float positions of the camera, the player and the physics bodies stay small even 10 km from the generator's origin. The streaming, generator and saved data keep absolute voxel coordinates;
a shift only moves render instances and collider bodies (about 1 ms with a full residency, no regeneration or remeshing) and changes the world to voxel mapping used by `WorldToVoxel`, `IsSolidAt`, `MaterialAt`, `TryGetHitVoxel`, `RaycastVoxels`,
`Carve`, `CarveLine`, `VoxelToWorld`, `VoxelCornerToWorld` and the debris spawn frame. `VoxelRayHit.Voxel`, `EditResult` and `Residency` stay in absolute voxel coordinates.

```csharp
terrain.RebaseThreshold = 1000f;
terrain.OriginShifted += delta =>
{
    // every voxel moved by -delta in the world: move yours the same way, in this frame
    player.GlobalPosition -= delta;      // also the camera and the Focus node if they are not children of player
    foreach (var body in myRigidBodies) body.GlobalPosition -= delta;
};
// absolute position for saving: double precision from world + OriginOffset
Vector3 off = terrain.OriginOffset;
double ax = (double)player.GlobalPosition.X + off.X;
```

| Member | Meaning |
| --- | --- |
| `RebaseThreshold` | Distance in metres from the local zero that triggers a shift (0 = off). |
| `event Action<Vector3> OriginShifted(delta)` | Raised in the same `_Process`, before that frame's physics step and draw. `delta` = how far the origin moved in world space; the terrain moved by `-delta`; the game moves its nodes by `-delta`. |
| `OriginOffset` | Accumulated shift in world metres: absolute = world + `OriginOffset`. |
| `OriginVoxels` | The same in absolute voxels (`Int3`). `ShiftCount` counts shifts. |

`DebrisSystem` set as `Debris` shifts its crumbs and bodies itself (`DebrisSystem.ShiftWorld(Vector3)`). Everything the game positions in world space has to be shifted by the game, including rigid bodies, in the event handler, so no physics
step sees a body and the (teleported) terrain colliders apart. Collision faces from `GetCollisionFaces` are in the current frame. Details, the choice of the 64-voxel step, cost and the measured verification: [streaming.md](streaming.md#floating-origin-rebasethreshold-opt-in).

## Shared with and different from `VoxelWorld`

Shared Core code: meshing (`GreedyMesher`/`MeshScheduler`), `VoxelEdit`, island detection (sparse variant), `ChunkRegionStore`, `CaveCuller` search, `ChunkRenderer` (per level). The node itself duplicates `VoxelWorld`'s small pieces (DDA, `FinishCarve`) instead of sharing them, so `VoxelWorld` stays byte-identical. Not supported: `Load(VoxelVolume)`, `Volume`, `SolidLength`, `GetWorldBounds` (the world is unbounded), `RenderRegionShift`.

## Performance

See the table in [streaming.md](streaming.md#harness) (frame time, main-thread split including the pre-draw upload, GC, fill latency, holes at 50 and 300 m/s). The renderer upload runs after `_Process`: measure it too, it is most of the node's cost. The node defaults to more generator jobs and installs per update than `ResidencyOptions` does because it runs at 60 updates per second.
