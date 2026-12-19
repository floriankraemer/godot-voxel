# Concepts

This page defines the terms used in the rest of the documentation. Read it before the building, world and destruction
pages.

## Voxels

A voxel is a cube of the world. Every voxel holds one byte, its **material id**. A voxel is either empty (id 0) or
solid (id 1 to 255). VoxelKit has no other per-voxel data: no density, no orientation, no colour per voxel. Colour,
emission, roughness, metallic and hardness come from the material the id points to.

All voxels of a volume have the same edge length, the **voxel size**, given in metres. See [Voxel size](#voxel-size).

A voxel's position is an integer triple `(x, y, z)`. The voxel at `(0, 0, 0)` is the lowest corner of the volume.

## Material ids

| Id | Meaning |
| --- | --- |
| `0` | Empty. `Constants.EmptyId`. Never defined in a palette. Reads outside a volume or grid also return 0. |
| `1` to `255` | A material from a `VoxelPalette`. There are at most 255 materials per palette. |

Material ids are plain bytes. VoxelKit never stores a material id above 255 and never combines ids.

## The palette

`VoxelPalette` maps material ids to materials. One palette is shared by a world, its meshes, its debris and its
bodies. The same ids must mean the same thing everywhere.

```csharp
using VoxelKit;

var palette = new VoxelPalette();

// Add returns the next free id: 1, then 2, then 3, ...
byte stone = palette.Add(new VoxelMaterial(
    VoxelMaterial.Pack(0x7D, 0x7A, 0x75),
    Roughness: 0.85f, Metallic: 0f, Emission: 0f,
    MatClass.Stone, Hardness: 90));

// Set defines or replaces an id you choose. Use it when ids are named constants.
const byte Lamp = 10;
palette.Set(Lamp, new VoxelMaterial(VoxelMaterial.Pack(0xFF, 0xD0, 0x80), 0.4f, 0f, 6f, MatClass.Glass, Hardness: 5));
```

### `VoxelPalette` members

| Member | Signature | Behaviour |
| --- | --- | --- |
| `Count` | `int Count { get; }` | Highest id in use plus one. A new palette has `Count` 1 (only id 0 is in use). |
| `Add` | `byte Add(VoxelMaterial m)` | Stores the material at the next free id and returns that id. The first call returns 1. Throws `InvalidOperationException` when all 255 ids are used. |
| `Set` | `void Set(byte id, VoxelMaterial m)` | Stores the material at `id`. Throws `ArgumentOutOfRangeException` for `id == 0`. Raises `Count` when `id >= Count`. |
| indexer | `ref readonly VoxelMaterial this[byte id]` | Reads the material for an id. |
| `Materials` | `ReadOnlySpan<VoxelMaterial> Materials { get; }` | All 256 slots, indexed by id. |
| `CanCarve` | `bool CanCarve(byte id, byte power)` | The single destruction rule. See [Hardness and power](#hardness-and-power). |

Threading: fill the palette on one thread before it is passed to a volume, mesher, scheduler or world. After that it is
read-only and may be read from any thread.

### Undefined ids

Ids you never set are not an error. They read as `VoxelPalette.Undefined`: bright magenta (`0xFF00FFFF`), roughness 1,
class `MatClass.Stone`, hardness 0. The colour makes a forgotten id easy to spot; the hardness means any carve removes
it. `palette.IsDefined(id)` tells you whether an id was given a material with `Add` or `Set` (id 0 counts as defined).
Define every id you write into a volume.

### `VoxelMaterial`

`VoxelMaterial` is a record struct with six fields, in this order:

| Field | Type | Meaning |
| --- | --- | --- |
| `Rgba` | `uint` | Albedo as `0xRRGGBBAA`: red in the highest byte. Alpha is not used and should be `0xFF`. |
| `Roughness` | `float` | 0 (mirror) to 1 (matte). The shader clamps the value to at least 0.04. |
| `Metallic` | `float` | Usually 0 or 1. Values between are allowed. Clamped to 0 to 1 in the shader. |
| `Emission` | `float` | Glow as a multiplier on the albedo. 0 = none, 1 = a lit sign, 4 and above = a bright lamp or molten metal (from the source comments). |
| `Class` | `MatClass` | Material family. See below. |
| `Hardness` | `byte` | Edit resistance. 255 is indestructible. |

Helpers:

| Member | Meaning |
| --- | --- |
| `R`, `G`, `B`, `A` | Byte components of `Rgba`. |
| `static uint Pack(byte r, byte g, byte b, byte a = 255)` | Builds an `Rgba` value. |

The palette colour is sRGB. The shader converts it to linear space.

### `MatClass`

| Value | Use |
| --- | --- |
| `Empty` | Used only for id 0. |
| `Stone`, `Concrete`, `Metal`, `Wood`, `Flesh`, `Bone`, `Glass`, `Plant` | Material families. Used for impact sounds and particle choice in the game layer. VoxelKit itself stores the value but does not act on most of them. |
| `Bedrock` | Anchors. An island that touches a bedrock voxel stays in place. See [destruction-and-debris.md](destruction-and-debris.md#islands). |

`MatClass` does not decide destructibility. Hardness does.

## Hardness and power

Every carve has a **power** (a byte, 0 to 255). Every material has a **hardness** (a byte, 0 to 255). The rule, from
`VoxelPalette.CanCarve`:

> A solid voxel with id `id` is removed by a carve of power `p` when `hardness(id) != 255` and `p >= hardness(id)`.

Consequences:

- Hardness 0 is removed by every power, including 0.
- Hardness 255 (`Constants.Indestructible`) is never removed, whatever the power. Power 255 does not remove it.
- A power of 200 removes every material up to hardness 200 and leaves the rest. Choose a power per effect or per
  effect and keep the scale the same across the game.

Carving writes through `VoxelEdit`, which checks this rule. Raw writes (`Set`, `FillBox`, `Stamps`) ignore hardness.
See [building-worlds.md](building-worlds.md) and [destruction-and-debris.md](destruction-and-debris.md).

## Volumes and grids

VoxelKit has two storage types. Both implement `IVoxelAccess`.

| Type | Storage | Use for | Size |
| --- | --- | --- | --- |
| `VoxelVolume` | Chunked: 32 x 32 x 32 blocks, allocated on demand. | The world, large terrain, anything that is edited a lot. | Set in chunks. Each axis can be large. |
| `VoxelGrid` | One dense byte array. | Models, props, prefabs, debris pieces, islands, .vox files. | Set in voxels. Each dimension at least 1. |

A `VoxelGrid` of 16 x 16 x 16 voxels uses 4096 bytes. Its size is its size; no chunking happens.

A `VoxelVolume` is made of chunks. Each chunk is either:

- **uniform**: one id everywhere, stored as one byte, no array; or
- **expanded**: a 32 KB array of 32 768 ids, created by the first write that makes the chunk non-uniform.

Uniform chunks are what makes large empty or filled volumes cheap. See [Memory](#memory).

### `IVoxelAccess`

```csharp
public interface IVoxelAccess
{
    Int3 Size { get; }                     // valid coordinates: 0 .. Size - 1 on each axis
    byte Get(int x, int y, int z);         // 0 outside the box; never throws
    void Set(int x, int y, int z, byte id); // ignored outside the box; never throws; raw write
}
```

`Stamps`, `Detail`, `VoxelEdit`, `GreedyMesher` and `VolumeCache` work on `IVoxelAccess`. You can write your own
implementation, for example a procedural source that computes voxels on demand. Keep `Get` and `Set` cheap, because
the mesher and the stamps call them per voxel.

### `VoxelGrid` members

| Member | Signature | Notes |
| --- | --- | --- |
| constructor | `VoxelGrid(int sx, int sy, int sz)` | Throws `ArgumentOutOfRangeException` when a dimension is below 1. |
| `Size` | `Int3 Size { get; }` | Dimensions. |
| `Data` | `Span<byte> Data { get; }` | Raw voxels. Index = `x + Size.X * (y + Size.Y * z)`. |
| `SolidCount` | `int SolidCount { get; }` | Non-empty voxels. Kept up to date by `Set`. |
| `Index` | `int Index(int x, int y, int z)` | Index into `Data` for an in-range coordinate. No bounds check. |
| `InBounds` | `bool InBounds(int x, int y, int z)` | True when the coordinate lies inside. |
| `Get` | `byte Get(int x, int y, int z)` | 0 outside. |
| `Set` | `void Set(int x, int y, int z, byte id)` | Ignored outside. Keeps `SolidCount`. |
| `RecountSolid` | `void RecountSolid()` | Recomputes `SolidCount`. Call it after writing through `Data`. |
| `Clone` | `VoxelGrid Clone()` | Deep copy, including `SolidCount`. |

Writing through `Data` bypasses `SolidCount`. Call `RecountSolid()` afterwards. `BoxDecomposer` does not rely on the
count. `DebrisSystem.SpawnBody` and `VoxelBody.Setup` call `RecountSolid()` themselves.

### `VoxelVolume` members

The full API is in [building-worlds.md](building-worlds.md) (writing) and [meshing-core.md](meshing-core.md) (dirty
set and versions). The most used members:

| Member | Signature | Notes |
| --- | --- | --- |
| constructor | `VoxelVolume(Int3 sizeInChunks)` | Each component at least 1. The total chunk count is at most 2^24. |
| `SizeInChunks` | `Int3 { get; }` | Size in chunks. |
| `Size` | `Int3 { get; }` | Size in voxels: `SizeInChunks * 32`. |
| `ChunkSize` | `const int ChunkSize = 32` | Voxels per chunk edge. |
| `ChunkVolume` | `const int ChunkVolume = 32768` | Voxels per chunk. |
| `Get`, `Set`, `IsSolid` | see `IVoxelAccess` | `IsSolid` is `Get != 0`. |
| `FillBox` | `void FillBox(Int3 min, Int3 maxExclusive, byte id)` | Fast box fill. Whole chunks become uniform. |
| `ExpandedChunkCount` | `int { get; }` | Number of chunks that hold a 32 KB array. |
| `Compact` | `int Compact()` | Releases arrays of chunks that turned out to hold one id. Returns how many. |

## Chunks

A chunk is a cube of 32 x 32 x 32 voxels. Chunk `(cx, cy, cz)` covers voxels `cx*32 .. cx*32+31` on X, and the same on
Y and Z.

| Concept | Range |
| --- | --- |
| Voxel coordinate | `0 .. Size - 1` |
| Chunk coordinate | `0 .. SizeInChunks - 1` |
| Chunk of a voxel | `voxel >> 5` on each axis (divide by 32, rounding down) |

Chunks are the unit of meshing, rendering and collision in VoxelKit. A carve dirties the chunks it touches. Each dirty
chunk is remeshed and gets a new collider. See [rendering.md](rendering.md) and [voxel-world.md](voxel-world.md).

A voxel on the border of a chunk belongs to that chunk. The mesh of a chunk also reads one voxel into each neighbour,
so the faces on a shared wall are culled correctly. A change on a border voxel therefore dirties the neighbour too.

## Coordinate systems

There are three coordinate systems. Each is a different kind of number.

| System | Unit | Origin | Used by |
| --- | --- | --- | --- |
| Voxel | integer voxels | low corner of the volume or grid | `Get`, `Set`, `Stamps`, `Detail`, `VoxelEdit` centres (in voxels), `EditResult`, `VoxelIsland.Origin`, `BoxDecomposer` |
| Chunk | integer chunks | low corner of the volume | `NonEmptyChunks`, `TryDequeueDirty`, `MeshScheduler.Request`, `ChunkVersion` |
| World | metres | the origin of the `VoxelWorld` node's transform | `VoxelWorld.Carve`, `RaycastVoxels`, `IsSolidAt`, physics, `DebrisSystem`, `VoxelBody` |

Conversions:

- Voxel to chunk: `chunk = voxel >> 5`.
- Voxel to metres in grid space: a voxel's low corner is at `voxel * voxelSize`; its centre is at
  `(voxel + 0.5) * voxelSize`.
- Metres in grid space to world: apply the node's transform. VoxelKit's world node is at the origin with identity
  rotation by default, so the two coincide.
- World to voxel: `VoxelWorld.WorldToVoxel` applies the inverse node transform, divides by the voxel size and floors.

### Axis convention

VoxelKit uses Godot's convention everywhere: **+X is right, +Y is up, +Z is back**. Forward is -Z.

`Axis` (`X`, `Y`, `Z`) names a principal axis. `Dir` (`PosX`, `NegX`, `PosZ`, `NegZ`) names a horizontal direction. Use
`VoxelKit.Axis` and `VoxelKit.Dir` in code that also uses Godot, to avoid any name clash.

Two sources use a different convention:

- `.vox` files (MagicaVoxel) are Z-up. `VoxFile` swaps Y and Z when it reads or writes. A file's Z becomes the grid's Y.

Mesh vertex data has its own byte layout, which differs from the palette's `0xRRGGBBAA` order. See
[rendering.md](rendering.md#the-meshdata-layout).

## Voxel size

Every volume, grid, mesh and world has a voxel size in metres. VoxelKit does not fix one size. It only provides two
suggestions in `VoxelKit.Constants`:

| Constant | Value | Use |
| --- | --- | --- |
| `Constants.WorldVoxelSize` | 0.08 m | Default for the world. Also the default parameter for `Conversions.FillMesh` (2 arguments). |
| `Constants.CharacterVoxelSize` | 0.04 m | Suggested for small, detailed models such as characters and held items. |

Rules to keep in mind:

- Each world, debris piece and standalone mesh has its own size. Pass the size explicitly everywhere.
- A `VoxelBody` or `DebrisSystem` spawned from a world uses the world's size. Use the same size for the models you
  place in the world.
- The bigger the voxel, the fewer voxels per metre and the cheaper the world. The smaller the voxel, the finer the
  detail and the higher the cost. A 0.08 m voxel gives 12.5 voxels per metre.

Voxel size also sets the scale of the carve radius. `VoxelWorld.Carve` takes metres, not voxels. `VoxelEdit` takes
voxels.

## Memory

Figures from the source and from simple arithmetic:

| Object | Memory |
| --- | --- |
| `VoxelGrid` | `sx * sy * sz` bytes. A 32-voxel cube is 32 KB. |
| Uniform chunk | No voxel array. The chunk stores one byte. |
| Expanded chunk | 32 768 bytes of voxels, plus about 22 bytes of bookkeeping (from the field types of `VoxelVolume`). |
| Volume bookkeeping | About 22 bytes per chunk slot, whether the chunk is expanded or not, plus the dirty stack. |
| Mesh copy kept for rendering | About 11 bytes per render vertex (source comment in `RegionSurface`). A world with 1.9 M render vertices keeps about 21 MB. |
| Shader-AO occupancy per chunk on the CPU | 5 780 bytes (34 x 34 x 5). |
| Shader-AO texture per region of 2 x 2 x 2 chunks | About 46 KB of video memory (source comment in `ChunkRenderer`). |
| Mesher scratch per thread | About 70 KB, allocated once (source comment in `GreedyMesher`). |

Two rules follow:

1. **Filling is cheap, painting is not.** A large box fill with `FillBox` turns whole chunks uniform. A voxel-by-voxel
   pattern expands every chunk it touches.
2. **Call `Compact()` after a build.** A volume built voxel by voxel can end up with chunks that hold one id. `Compact`
   releases those arrays. `ClearDirty` also does this for the chunks in the dirty set. `VoxelWorld.Load` calls
   `ClearDirty`.

## Next steps

- [building-worlds.md](building-worlds.md): how to write voxels into a volume or grid.
- [voxel-world.md](voxel-world.md): how to show a volume.
