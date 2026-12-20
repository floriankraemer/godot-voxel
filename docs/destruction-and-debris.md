# Destruction and debris

This page covers the destruction pipeline: removing voxels with hardness rules (`VoxelEdit`), finding pieces that lost
their support (`Islands`), throwing the removed material into the scene (`DebrisSystem`, crumbs and bodies), and
dynamic voxel objects (`VoxelBody`). `BoxDecomposer` turns a grid into a few collision boxes and is covered at the end.

Most of this runs for you when you call `VoxelWorld.Carve`. Use the lower-level types directly when you work on a
`VoxelGrid` (for example a prop), or when you want a different pipeline.

## Pipeline at a glance

```
Carve (world, metres)
  -> VoxelEdit.CarveSphere / CarveCapsule     removes carvable voxels, returns EditResult (counts, bounds, samples)
  -> Islands.DetachFloating                    cuts unsupported pieces out of the volume, returns VoxelIsland list
  -> DebrisSystem.SpawnCrumbs                  removed samples become crumbs (only with Debris set)
  -> DebrisSystem.SpawnBody per island         pieces become VoxelBody nodes (or crumbs when tiny)
  -> Carved event
```

## VoxelEdit

`VoxelEdit` (namespace `VoxelKit`) is the destructive edit for any `IVoxelAccess`. A voxel is removed only when
`VoxelPalette.CanCarve(id, power)` is true:

> not empty, hardness is not 255, and `power >= hardness`.

See [concepts.md](concepts.md#hardness-and-power) for the rule in detail.

| Method | Signature | Shape |
| --- | --- | --- |
| `CarveSphere` | `EditResult CarveSphere(IVoxelAccess t, VoxelPalette pal, System.Numerics.Vector3 centerVoxels, float radiusVoxels, byte power)` | Sphere. Centre and radius in voxels of `t`. |
| `CarveCapsule` | `EditResult CarveCapsule(IVoxelAccess t, VoxelPalette pal, System.Numerics.Vector3 a, System.Numerics.Vector3 b, float radiusVoxels, byte power)` | Capsule: all points within the radius of the segment `a`-`b`. If `a == b` it is a sphere. |

Rules:

- All positions and radii are in voxel units of the target. A voxel is inside a shape when its **centre** (integer
  + 0.5) is inside it.
- Each call returns a new `EditResult`. When nothing was removed, `Removed` is 0 and `Min`, `Max` are not meaningful.
- Non-finite centres and non-positive radii do nothing.
- The palette must have at least one carvable id for the power, or nothing happens.
- Only voxels inside the shape are read. The capsule computes each row's x interval analytically. A long thin capsule does
  not pay for its whole bounding box.
- Samples are chosen by reservoir sampling, so they are a uniform random subset of the removed voxels. The generator is
  seeded from the call's arguments, so the same edit on the same data gives the same samples.

```csharp
using System.Numerics;
using VoxelKit;

var grid = new VoxelGrid(24, 24, 24);
// ... fill the grid ...

EditResult r = VoxelEdit.CarveSphere(grid, palette, new Vector3(12f, 12f, 12f), radiusVoxels: 4f, power: 120);
if (r.Any)
{
    Console.WriteLine($"Removed {r.Removed} voxels, bounds {r.Min} to {r.Max}, {r.Samples.Count} samples.");
}
```

### EditResult

| Member | Type | Meaning |
| --- | --- | --- |
| `Removed` | `int` | Voxels removed. 0 means nothing changed. |
| `Min`, `Max` | `Int3` | Inclusive bounds, in the target's voxel coordinates, of every removed voxel. |
| `Samples` | `List<RemovedVoxel>` | Up to `EditResult.MaxSamples` (256) removed voxels. Each is `RemovedVoxel(Int3 Pos, byte Material)`. |
| `Any` | `bool` | True when at least one voxel was removed. |
| `EditResult.MaxSamples` | `const int` | 256. |

`Samples` is a subset of the removed voxels. Use it for effects. Do not use it to count voxels. Use `Removed` for that.

## Islands

`Islands` finds connected groups of voxels that lost their support and cuts them out of a `VoxelVolume`. It works only
on volumes, not on grids.

| Method | Signature |
| --- | --- |
| `DetachFloating` | `List<VoxelIsland> DetachFloating(VoxelVolume v, Int3 editMin, Int3 editMax, int maxVoxels = 20000, int anchorY = 2)` |
| `DetachFloating` | `List<VoxelIsland> DetachFloating(VoxelVolume v, VoxelPalette pal, Int3 editMin, Int3 editMax, int maxVoxels = 20000, int anchorY = 2)` |

Pass the `EditResult.Min` and `Max` of the carve as `editMin` and `editMax`. Call the function **after** the edit.

### What counts as anchored

The search starts from every solid voxel in the edit box expanded by one voxel. It flood-fills (6-connected) the
component of each one. A component is **anchored**, and stays in place, when any of these is true:

1. It has a voxel with `y <= anchorY`. The default `anchorY` is 2, so the bottom three layers are ground.
2. It has a voxel whose material class is `MatClass.Bedrock` or whose hardness is 255. Only the overload with a palette
   sees these. The overload without a palette cannot see them.
3. It grows past `maxVoxels`. Such a piece is too big to simulate, so it is kept.
4. It touches a component that was already found anchored earlier in the same call.

A component that is none of these is **floating**. The function removes its voxels from the volume with raw writes,
which mark the chunks dirty, and returns it.

Each returned `VoxelIsland` contains:

| Member | Type | Meaning |
| --- | --- | --- |
| `Grid` | `VoxelGrid` | The detached voxels in a tight grid. Owned by the caller. |
| `Origin` | `Int3` | Volume voxel coordinate of the grid's voxel `(0, 0, 0)`. |

The constructor is `VoxelIsland(VoxelGrid grid, Int3 origin)`.

Cost: each fill visits at most `maxVoxels + 1` voxels. Visited voxels are remembered for the whole call. A fill that
meets an earlier anchored fill stops at once. Scratch buffers are per thread and reused.

### Example

```csharp
EditResult r = VoxelEdit.CarveSphere(volume, palette, centre, 6f, 200);
if (r.Any)
{
    List<VoxelIsland> pieces = Islands.DetachFloating(volume, palette, r.Min, r.Max, maxVoxels: 20000);
    foreach (VoxelIsland piece in pieces)
    {
        // piece.Grid is a tight VoxelGrid; piece.Origin is where it sat in the volume.
    }
}
```

`VoxelWorld.Carve` does this for you. It uses the palette overload and `IslandMaxVoxels` as `maxVoxels`.

### Anchor height

Advanced: `Islands.DetachFloating(volume, palette, min, max, maxVoxels, anchorY, IslandAnchorRule? rule)` replaces the
`y <= anchorY` test with your own `(x, y, z) => bool` (material anchors still apply), and
`Islands.DetachFloatingWorld(IIslandWorld world, palette?, min, max, ...)` runs the same search on any world with a
coordinate box that may be negative (`IIslandWorld.Min`/`MaxExclusive`, each component within +-1 048 576). Existing calls
behave as before.

`anchorY` is a parameter of `Islands`. `VoxelWorld` does not expose it. The world always uses 2. If your ground is higher
than three voxels, or your world has no ground at the bottom, use `Islands` directly with a different `anchorY`.

## DebrisSystem

`DebrisSystem` (namespace `VoxelKit.Engine`) is a `Node3D` that shows the material thrown off by destruction. It has
two kinds of debris:

| Kind | What it is | Physics | Drawing |
| --- | --- | --- | --- |
| **Crumb** | A single small cube. | Moved on the CPU. Collides only with the voxel world, through `VoxelWorld.IsSolidAt`. No bodies. | One `MultiMesh` for all crumbs. |
| **Body** | A `VoxelBody`: a rigid piece made of voxels. | A `RigidBody3D` with box colliders. Collides with the world and other bodies on its layers. | A `MeshInstance3D` with the shared voxel material. |

Put one `DebrisSystem` next to the `VoxelWorld`, as siblings, and link them:

```csharp
var world = new VoxelWorld();
var debris = new DebrisSystem();
world.Debris = debris;   // the world sends carve debris here
debris.World = world;    // crumbs collide with this world
AddChild(world);
AddChild(debris);
```

Debris is optional. Without `world.Debris`, carves spawn nothing, and detached pieces are removed. Without `debris.World`,
crumbs fall through the terrain.

### Settings

All settings are properties with the defaults shown.

| Property | Type | Default | Meaning |
| --- | --- | --- | --- |
| `MaxBodies` | `int` | `24` | Cap on live bodies. When the cap is reached, the oldest body is removed to make room. |
| `MaxCrumbs` | `int` | `4096` | Cap on live crumbs. The crumb buffer is allocated on first use, so set this before the node enters the tree. Later changes have no effect. |
| `BodySeconds` | `float` | `12` | Lifetime of a body. Its visual scale shrinks to zero during the last second. |
| `CrumbRestSeconds` | `float` | `6` | Seconds a resting crumb stays before it fades. |
| `MinBodyVoxels` | `int` | `12` | A grid with fewer solid voxels becomes crumbs instead of a body. |
| `BodyLayer` | `uint` | `16` (layer 5) | Physics layer bits of bodies. |
| `BodyMask` | `uint` | `1` (layer 1) | Physics mask bits of bodies. Layer 1 is where `VoxelWorld.CollisionLayer` puts the world by default. Bodies rest on the world and pass through other layers. |
| `CrumbSpawnBudgetPerFrame` | `int` | `1200` | Crumbs that may be spawned in one rendered frame. The rest of a burst is dropped. |
| `World` | `VoxelWorld?` | `null` | The world crumbs collide with. |

Read-only properties:

| Property | Type | Meaning |
| --- | --- | --- |
| `LiveBodies` | `int` | Bodies alive now. |
| `LiveCrumbs` | `int` | Crumbs alive now. |

### Spawning methods

| Method | Signature | Use |
| --- | --- | --- |
| `SpawnCrumbs` | `void SpawnCrumbs(EditResult r, Transform3D gridToWorld, float voxelSize, VoxelPalette pal, Vector3 impulse)` | Crumbs from an edit's samples. Each sample is one crumb at its voxel, coloured by its material. Large edits add up to three smaller extra crumbs per sample. |
| `SpawnCrumbsFromGrid` | `void SpawnCrumbsFromGrid(VoxelGrid g, Transform3D gridToWorld, float voxelSize, VoxelPalette pal, Vector3 impulse, float burstSpeed = 3f, int maxCrumbs = 256)` | A whole grid turned into crumbs, evenly sampled, thrown outwards from the grid centre at `burstSpeed` m/s plus `impulse`. The grid is not modified. |
| `SpawnBody` | `VoxelBody? SpawnBody(VoxelGrid g, VoxelPalette pal, float voxelSize, Transform3D xf, Vector3 velocity)` | A body for a loose piece. Takes ownership of `g`. Returns null when the grid has fewer than `MinBodyVoxels` solid voxels, and then spawns crumbs instead (up to 64, burst 2 m/s). |
| `Clear` | `void Clear()` | Removes every body and crumb at once. Call it when the world is reloaded. |

Parameter notes:

- `gridToWorld` (and `xf`) maps grid space to world space. Grid space is metres measured from the grid's voxel `(0, 0, 0)`
  corner. For a world island, use `new Transform3D(Basis.Identity, world.VoxelCornerToWorld(island.Origin))`, or let
  `VoxelWorld.Carve` do it.
- `impulse` and `velocity` are world-space metres per second.
- `voxelSize` is the voxel edge in metres of the grid.

Spawning never fails loudly. Over the caps, the oldest crumbs and bodies are recycled, so callers need no checks.

### Crumb behaviour

Crumbs are updated in `_Process` on the CPU:

- Gravity is 9.8 m/s². Each step is at most 0.04 m, with at most four sub-steps per frame.
- A crumb that hits a solid voxel reverses that axis velocity and loses 65 percent of it (bounce 0.35). On the floor,
  horizontal speed is multiplied by 0.6 (ground friction).
- A crumb whose speed drops below 0.35 m/s on the floor is at rest.
- A resting crumb fades out after `CrumbRestSeconds` over one second.
- A crumb in flight for more than 8 seconds is removed.
- The frame's time step is clamped to 0.05 s.
- Random scatter uses a fixed seed, so the same sequence of spawns gives the same scatter.

Crumbs are drawn with a `StandardMaterial3D` that uses vertex colour. They do not use the voxel shader, so they have no
ambient occlusion and no per-voxel variation.

### Body behaviour

Bodies are `VoxelBody` nodes. They are children of the debris system. Each one:

- lives for `BodySeconds`, then is removed. During the last second it shrinks,
- counts against `MaxBodies`,
- is created with a physics material of friction 0.8 and bounce 0.1, linear damping 0.1, angular damping 0.4, and
  `CanSleep` on.

## VoxelBody

`VoxelBody` (namespace `VoxelKit.Engine`) is a rigid body made of voxels: a fallen wall piece, a severed limb, an armour
plate, a crate. It derives from `RigidBody3D`, so you can use any `RigidBody3D` setting on it.

It shows its grid with the shared voxel material (see [rendering.md](rendering.md#the-shared-material-and-its-uniforms)).
It collides with up to 12 boxes from `BoxDecomposer`.

### Frames

- The body origin is the centre of mass of the solid voxels at `Setup` time. Call this point the centroid.
- "Grid space" is metres from the grid's voxel `(0, 0, 0)` corner, along the grid axes.
- Voxel `(i, j, k)` has its centre at grid space `((i, j, k) + 0.5) * VoxelSize`.
- `GridToWorld` maps grid space to world space. It equals the body transform times a translation by minus the centroid.

### Members

| Member | Signature | Notes |
| --- | --- | --- |
| `Setup` | `void Setup(VoxelGrid grid, VoxelPalette pal, float voxelSize)` | Builds the mesh, colliders and mass from the grid. May be called before or after the body enters the tree, and again later to replace the grid. Takes ownership of `grid`. If the grid is empty and the body is in the tree, the body frees itself. |
| `SetGridTransform` | `void SetGridTransform(Transform3D gridToWorld)` | Places the body so that its grid's low corner and axes coincide with `gridToWorld`. Works before the body is in the tree. |
| `GridToWorld` | `Transform3D GridToWorld { get; }` | Grid space to world space, as above. |
| `CarveLocal` | `EditResult CarveLocal(Vector3 world, float radiusMeters, byte power)` | Removes carvable voxels within the radius of a world point, rebuilds the mesh, colliders and mass. Removed voxels become crumbs when `Debris` is set. The body frees itself when no solid voxel is left. Does not split the body into pieces. |
| `SetVisualScale` | `void SetVisualScale(float s)` | Scales the visible mesh about the origin. Colliders are unchanged. Used for the shrink at the end of a body's life. |
| `Grid` | `VoxelGrid? { get; }` | The body's voxels. The body owns the grid after `Setup`. |
| `Palette` | `VoxelPalette? { get; }` | The palette given to `Setup`. |
| `VoxelSize` | `float { get; }` | Voxel edge in metres. |
| `Debris` | `DebrisSystem? { get; set; }` | Crumb sink for `CarveLocal`. `SpawnBody` sets it. |

Mass: `max(0.05 kg, solid voxels * voxelSize³ * 1500 kg/m³)`. The centre of mass is the solid centroid relative to the body
origin.

Colliders: one `BoxShape3D` per box from `BoxDecomposer.Decompose(grid, 12)`. Replaced on every rebuild.

Collision layers: `Setup` does not change `CollisionLayer` or `CollisionMask`. Whoever creates the body sets them. The
debris system sets `BodyLayer` and `BodyMask`.

### A standalone body

```csharp
var grid = new VoxelGrid(10, 6, 10);
// ... fill the grid ...

var body = new VoxelBody
{
    CollisionLayer = 1u << 4,   // layer 5
    CollisionMask = 1u,         // layer 1: the world
    CanSleep = true,
};
body.Setup(grid, palette, VoxelKit.Constants.WorldVoxelSize);
AddChild(body);                                                   // Setup before AddChild is fine
body.SetGridTransform(new Transform3D(Basis.Identity, new Vector3(4f, 3f, 4f)));
```

## BoxDecomposer

`BoxDecomposer.Decompose` approximates a grid's solid voxels with a few axis-aligned boxes. The result suits physics
colliders. It is used by `VoxelBody`.

```csharp
List<(Int3 Min, Int3 Size)> boxes = BoxDecomposer.Decompose(grid, maxBoxes: 12);
```

Method: a greedy scan-order merge. The first unclaimed solid voxel in z, y, x order starts a box. The box grows along x,
then y, then z, while every voxel it would take is solid and unclaimed. The boxes are sorted by volume, largest first.

Guarantees:

- While fewer than `maxBoxes` boxes exist, each box contains only solid voxels, and no voxel is in two boxes. The cover is
  exact.
- When the exact cover needs more than `maxBoxes` boxes, the first `maxBoxes - 1` are kept. The rest are replaced by one
  bounding box of the remaining voxels. That box may include empty space and may overlap the kept boxes.
- `Min` is the low corner in grid voxels. `Size` is the extent in voxels. The box covers `[Min, Min + Size)`.
- An empty grid returns an empty list. The grid is not modified.
- A `maxBoxes` below 1 is treated as 1. That gives one bounding box of all solid content.
- Cost: O(grid volume) plus the growth checks. The claimed-voxel buffer is per thread and reused.

## Behaviour summary

- Anchoring. `Islands` anchors any piece with a voxel at `y <= anchorY`. `VoxelWorld` always uses `anchorY` 2.
- Detached pieces without debris. `VoxelWorld.Carve` removes detached pieces from the volume even when no `DebrisSystem`
  is set. They then vanish. Set `Debris` if you want them to fall.
- Islands and `Removed`. The `Removed` count of the returned `EditResult` covers the shape only. The `Carved` event
  count includes island voxels.

## Next steps

- [voxel-world.md](voxel-world.md#carving): the carve methods on the world node.
- [rendering.md](rendering.md): how debris and bodies are drawn.
- [performance.md](performance.md): caps and budgets for destruction.
