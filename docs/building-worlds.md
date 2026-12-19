# Building worlds and models

This page covers how voxel content is written: single voxels, box fills, stamps, detail passes, noise, prefabs made
from grids, generated terrain, caching and `.vox` files. All of it works on `IVoxelAccess`, so the same code writes
into a `VoxelVolume` (a world) or a `VoxelGrid` (a model or prefab).

Writes on this page are **raw**. They overwrite whatever is there and ignore hardness. Hardness only applies to carving
(see [destruction-and-debris.md](destruction-and-debris.md)).

## Writing single voxels

```csharp
using VoxelKit;

var volume = new VoxelVolume(new Int3(4, 4, 4));
volume.Set(10, 20, 30, 3);            // one voxel; ignored if outside the volume
byte id = volume.Get(10, 20, 30);     // 0 outside the volume

var grid = new VoxelGrid(16, 16, 16);
grid.Set(1, 2, 3, 7);
```

- `Set` does nothing when the id is unchanged, and ignores coordinates outside the box.
- `Get` returns 0 outside the box.
- Both never throw.
- On a `VoxelVolume`, `Set` also marks the affected chunks dirty. See [meshing-core.md](meshing-core.md#dirty-tracking).

Single-voxel writes are fine for a few thousand voxels. For large shapes use box fills and stamps. They fill whole
chunks at a time.

## Box fills

`VoxelVolume.FillBox` fills the half-open box `[min, maxExclusive)` with one id. It clamps to the volume.

```csharp
volume.FillBox(new Int3(0, 0, 0), new Int3(256, 2, 256), 1);   // a floor 2 voxels thick
volume.FillBox(new Int3(0, 0, 0), new Int3(256, 2, 256), 0);   // clears that floor
```

`FillBox` is cheap. A chunk that is fully covered becomes uniform and no array is allocated. A chunk that is already
uniform with the same id is not touched. A chunk in which the fill changes nothing marks nothing dirty.

For a `VoxelGrid` use `Stamps.Box`, which works on any `IVoxelAccess`.

## Stamps

`Stamps` is a static class of solid primitives. Every stamp takes an `IVoxelAccess` as its first argument.

Rules shared by all stamps:

- Units are voxels of the target.
- Integer boxes are half-open: `[min, maxExclusive)`.
- Float shapes include a voxel when the voxel's **centre** (integer + 0.5) lies inside the shape.
- Writes are raw and overwrite. Passing id `0` clears, which is how you cut doors, windows and trenches.
- Anything outside the target is clipped silently.
- Deterministic: the same call always writes the same voxels.
- On a `VoxelVolume`, most stamps fill runs of voxels with `FillBox`, so whole chunks can become uniform. `Pipe`,
  `Replace` and `Blit` write voxel by voxel. `Replace` walks the volume chunk by chunk and skips chunks that cannot
  match.

### Box, HollowBox

```csharp
Stamps.Box(target, min, max, id);                  // solid box
Stamps.HollowBox(target, min, max, wall, id);      // only the shell, 'wall' voxels thick on all six sides
```

| Stamp | Signature | Behaviour |
| --- | --- | --- |
| `Box` | `void Box(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte id)` | Fills the box. |
| `HollowBox` | `void HollowBox(IVoxelAccess t, Int3 min, Int3 maxExclusive, int wall, byte id)` | Fills the shell. Interior is left as it was. `wall <= 0` does nothing. If the box is too small for a cavity (any size `<= 2 * wall`), the whole box is filled solid. |

To clear a room, first `Box` with id 0, then `HollowBox` the walls, or cut openings with more `Box` calls at 0.

### Cylinder

```csharp
Stamps.Cylinder(t, new System.Numerics.Vector3(170.5f, 12f, 150.5f), 9f, 70, Axis.Y, concrete);
```

`void Cylinder(IVoxelAccess t, Vector3 baseCenter, float radius, int length, Axis axis, byte id)`

- `baseCenter` is the centre of the low end cap, in voxel units, in `System.Numerics`.
- The cylinder extends `length` voxels in the positive direction of `axis`.
- `radius` is in voxels. A voxel is inside when its centre is within the radius of the axis.
- Nothing is written when `length <= 0` or `radius <= 0`.

Note the `.5` in the example: the centre of voxel 170 is at 170.5. Use the `.5` when you want the cylinder centred on a
voxel.

### Sphere and Ellipsoid

```csharp
Stamps.Sphere(t, center, radius, id);                    // System.Numerics.Vector3 center, radius in voxels
Stamps.Ellipsoid(t, center, new Vector3(4f, 2f, 3f), id); // radii per axis
```

| Stamp | Signature |
| --- | --- |
| `Sphere` | `void Sphere(IVoxelAccess t, Vector3 center, float radius, byte id)` |
| `Ellipsoid` | `void Ellipsoid(IVoxelAccess t, Vector3 center, Vector3 radii, byte id)` |

Radii must be above 0 in every axis, or nothing is written. The stamp only visits the bounding box that is inside the
target.

### Wedge

`void Wedge(IVoxelAccess t, Int3 min, Int3 maxExclusive, Dir rise, byte id)`

A ramp that fills the box. Solid lies below a straight slope. The slope is full height on the side the box faces in
`rise` and zero height on the opposite side. For example, `Dir.PosX` gives full height at `+X`.

### Stairs

`void Stairs(IVoxelAccess t, Int3 min, Int3 maxExclusive, Dir rise, int stepHeight, byte id)`

Solid stairs that climb in direction `rise`. Each step is `stepHeight` voxels high (at least 1). The tread depth comes
from the box length, so the last step reaches the full height of the box. The number of steps is
`ceil(height / stepHeight)`, and never more than the run length.

### Pipe

`void Pipe(IVoxelAccess t, Vector3 a, Vector3 b, float outerRadius, float innerRadius, byte id)`

A tube between two points, with round end caps. The endpoints and radii are in voxels.

- `innerRadius` 0 gives a solid rod. Use it for limbs, cables, rails and barrels.
- A positive `innerRadius` gives a hollow tube. The bore is not written, so it keeps whatever was there.
- `outerRadius <= 0` does nothing.

### Arch

`void Arch(IVoxelAccess t, Int3 min, Int3 maxExclusive, Axis through, int crown, byte id)`

Fills the box and then cuts an arched opening through it. The opening runs through the box along `through` (`Axis.X` or
`Axis.Z`). It spans the full width of the box across that axis, with straight sides and a semicircular top. The top of
the arch touches the top of the box minus `crown` voxels. The opening is cleared to 0.

```csharp
// A 14 x 20 x 3 wall with a doorway that runs along Z.
Stamps.Arch(t, new Int3(78, 14, 60), new Int3(92, 34, 63), Axis.Z, crown: 2, id: brick);
```

### Replace

`void Replace(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte from, byte to)`

Changes every voxel in the box that equals `from` into `to`.

- `from == 0` fills only empty space with `to`.
- `to == 0` removes one material.

### Blit (copying a grid)

`void Blit(IVoxelAccess t, Int3 at, VoxelGrid source, int quarterTurnsY = 0, bool copyEmpty = false)`

Copies a `VoxelGrid` into the target. Voxel `(0, 0, 0)` of the grid lands at `at`.

- Empty source voxels are skipped, unless `copyEmpty` is true. With `copyEmpty`, they overwrite the target with 0.
- `quarterTurnsY` rotates the grid about +Y by that many quarter turns before placing. The value is taken modulo 4.
  For one quarter turn, a source voxel `(x, y, z)` lands at `(z, y, sx - 1 - x)` relative to `at`, where `sx` is the
  source's X size. The rotated grid's X size is then the source's Z size, and its Z size is the source's X size.
- The rotated grid's low corner always lands at `at`.

```csharp
var door = new VoxelGrid(4, 8, 1);
// ... fill door ...
Stamps.Blit(volume, new Int3(40, 2, 60), door, quarterTurnsY: 1);
```

## Detail passes

`Detail` contains passes that add surface character to flat stamped shapes: brickwork, panel joints, rivets, weathering,
dirt and rubble. Each pass works on a box and on one target material.

Rules shared by all passes:

- The pass works inside `[min, maxExclusive)`. It never writes outside it.
- `target` selects the voxels the pass may change: only voxels whose id equals `target`. `target == 0` means "any solid
  voxel".
- Only `Weather` removes voxels. Only `Rubble` adds voxels. The other passes swap one solid id for another. Walkable
  space therefore changes only through `Weather` and `Rubble`.
- Writes are raw and ignore hardness. Do not run a pass over an indestructible material that could swap it for a
  destructible one. Decorate bedrock and boundary walls with indestructible shades only.
- Deterministic for a given seed. The result does not depend on call order elsewhere.
- A **surface voxel** is a solid voxel with at least one empty 6-neighbour. Outside the volume counts as solid, so world
  edges are never chipped or seamed.

| Pass | Signature | What it does |
| --- | --- | --- |
| `Bricks` | `void Bricks(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte target, ReadOnlySpan<byte> brickShades, byte mortar, int brickLength, int brickHeight, int seed)` | Running-bond brickwork. |
| `PanelSeams` | `void PanelSeams(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte target, byte seam, int panelWidth, int panelHeight, int seed)` | Panel joints on surface voxels. |
| `Rivets` | `void Rivets(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte target, byte rivet, int spacing, int seed)` | Rivet heads on a grid of surface voxels. |
| `Weather` | `void Weather(IVoxelAccess t, Int3 min, Int3 maxExclusive, byte target, float amount, int seed)` | Chips convex edges and corners. |
| `Grime` | `void Grime(IVoxelAccess t, Int3 min, Int3 maxExclusive, ReadOnlySpan<byte> ramp, float coverage, float noiseScale, int maxSteps, int seed)` | Dirt and colour variation along a shade ramp. |
| `Rubble` | `void Rubble(IVoxelAccess t, Int3 min, Int3 maxExclusive, ReadOnlySpan<byte> materials, float density, int maxPile, int seed)` | Loose piles on floors. |

### Bricks

- `brickLength` is the brick length along the wall's horizontal run, in voxels (at least 2).
- `brickHeight` is the course height including a one-voxel joint, in voxels (at least 2).
- Every other course is offset by half a brick.
- Horizontal joints are the top voxel row of each course. Vertical joints fall every `brickLength` voxels.
- Joint voxels become `mortar`.
- Each brick gets one id from `brickShades`, chosen by hash.
- The pattern is computed in 3D from voxel positions. It is continuous around corners and through the wall's thickness.
- If `brickShades` is empty, brick voxels are left unchanged. Only mortar is written.

```csharp
byte[] shades = [brickA, brickB, brickC];
Detail.Bricks(volume, min, max, target: brick, brickShades: shades, mortar: mortar,
    brickLength: 6, brickHeight: 3, seed: 7);
```

### PanelSeams

Draws one-voxel seams on surface voxels of `target`. A seam line falls every `panelWidth` voxels horizontally and every
`panelHeight` vertically. On walls the grid uses the horizontal run and the height. On floors and ceilings it uses X and
Z. The seed shifts the grid origin.

### Rivets

Replaces surface voxels of `target` with `rivet` on a grid of the given `spacing` (at least 2). About 12 percent of the
grid candidates are dropped by hash, so the rivets are not perfectly regular. Rivets replace voxels. They do not
protrude.

### Weather

Removes surface voxels that have empty neighbours on at least two different axes. These are convex edges and corners.
Flat faces and concave corners are never touched, so walls do not get holes. `amount` (0 to 1) is the chance per
candidate, modulated by noise so that damage comes in patches. An `amount` of 0 or less does nothing.

### Grime

`ramp` lists material ids of one family, from lightest to darkest. Example: four shades of the same brick.

- A voxel whose id is `ramp[i]` moves towards the dark end by 0 to `maxSteps` places.
- The move follows smooth noise of wavelength `noiseScale` voxels. The vertical axis is stretched so that dirt runs in
  streaks down walls.
- `coverage` (0 to 1) is the fraction of voxels that change at all.
- The pass works through the full thickness of the box, not only the surface.
- Ids that are not in the ramp are left alone.

### Rubble

Starts piles on empty cells that sit directly on a solid voxel. Each start chooses a height of 1 to `maxPile` voxels.
The pile is a rough cone, one column per cell around the start. Pile voxels are chosen from `materials` by hash.
`density` (0 to 1) is the fraction of floor cells that start a pile. Piles never start on other piles, and a solid cell is
never filled.

## Noise

`VoxelKit.Noise` has deterministic hash and value noise. All functions are pure. They give the same output on any
thread. In a file that also uses `Godot`, write `VoxelKit.Noise` (Godot has its own `Noise` class).

| Member | Signature | Result |
| --- | --- | --- |
| `Hash` | `uint Hash(int x, int y, int z, int seed)` | Well-mixed 32-bit hash of a lattice point. |
| `Hash01` | `float Hash01(int x, int y, int z, int seed)` | `Hash` mapped to [0, 1). |
| `Value` | `float Value(float x, float y, float z, int seed)` | Smooth 3D value noise in [0, 1], lattice spacing 1. Divide the inputs by your wavelength. |
| `Fbm` | `float Fbm(float x, float y, float z, int octaves, int seed)` | Fractal sum of `Value` over `octaves` octaves (lacunarity 2, gain 0.5), normalised to [0, 1]. `octaves < 1` is treated as 1. |

The octaves use seeds `seed + i * 1013`, so one seed gives different octaves.

## Generating terrain

A common approach: a noise heightfield on top of a bedrock floor. This is the pattern the demo uses.

```csharp
using VoxelKit;

public static class Terrain
{
    private const byte Bedrock = 1, Dirt = 2, Grass = 3, Rock = 4;

    public static VoxelVolume Build()
    {
        var v = new VoxelVolume(new Int3(8, 3, 8));   // 256 x 96 x 256 voxels, 20.5 x 7.7 x 20.5 m at 0.08 m
        Int3 size = v.Size;

        // Indestructible floor: two layers of bedrock across the whole footprint.
        v.FillBox(Int3.Zero, new Int3(size.X, 2, size.Z), Bedrock);

        for (int z = 0; z < size.Z; z++)
        for (int x = 0; x < size.X; x++)
        {
            float n = VoxelKit.Noise.Fbm(x * 0.015f, 0f, z * 0.015f, 4, 42);
            int height = 10 + (int)(n * 24f);
            bool rock = VoxelKit.Noise.Fbm(x * 0.06f, 5f, z * 0.06f, 2, 43) > 0.63f;
            for (int y = 2; y < height; y++)
                v.Set(x, y, z, rock ? Rock : y == height - 1 ? Grass : Dirt);
        }

        // Stamps go on top.
        Stamps.HollowBox(v, new Int3(60, 14, 60), new Int3(110, 50, 100), 3, Rock);
        return v;
    }
}
```

Notes:

- The floor uses the bedrock id. Bedrock must have hardness 255 in the palette for the floor to be indestructible. The
  palette, not the id, decides that.
- Per-voxel `Set` is fine for a surface pass. For large flat fills use `FillBox`.
- `Compact()` after the build releases chunks that ended up holding one id. `VoxelWorld.Load` calls `ClearDirty`,
  which also releases them, but it does not reach every chunk. Call `Compact()` yourself if the build wrote voxel by
  voxel.

## Models and prefabs with `VoxelGrid`

A model is a `VoxelGrid` (or several, one per part). Build the grid with stamps and detail passes, then copy it into a
volume with `Blit`, or show it as a mesh with `Conversions` (see [rendering.md](rendering.md#standalone-meshes)).

```csharp
using System.Numerics;
using VoxelKit;

var palette = new VoxelPalette();
byte steel = palette.Add(new VoxelMaterial(VoxelMaterial.Pack(0x6E, 0x78, 0x84), 0.35f, 1f, 0f, MatClass.Metal, 120));

var barrel = new VoxelGrid(12, 16, 12);
Stamps.Cylinder(barrel, new Vector3(6f, 0f, 6f), 5.5f, 16, Axis.Y, steel);
Stamps.Cylinder(barrel, new Vector3(6f, 0f, 6f), 4.5f, 16, Axis.Y, 0);  // hollow it: id 0 cuts the bore
```

Patterns for prefabs:

- Keep the grid's origin at a meaningful point, for example the bottom centre. Carry that point along when you place
  the grid.
- Use `Blit`'s `quarterTurnsY` to place the same prefab in four orientations.
- A grid's own `Size` is its bounding box. Empty space around solid voxels still counts. Trim unused space by building
  a smaller grid.
- Use `copyEmpty: false` (the default) so the prefab does not erase what is already in the world.

## Caching builds with `VolumeCache`

Building a large world takes seconds. `VolumeCache` saves a built volume to a stream and loads it back. Loading is much
faster than rebuilding.

```csharp
using VoxelKit;

const ulong ContentHash = 0x5EED0001_0002UL; // change this whenever the generator or the palette changes

VoxelVolume? cached = null;
string path = Godot.ProjectSettings.GlobalizePath("user://terrain.vxvc");
if (System.IO.File.Exists(path))
{
    using var input = System.IO.File.OpenRead(path);
    cached = VolumeCache.Load(input, ContentHash);   // null when the file is wrong, old or corrupt
}

VoxelVolume volume = cached ?? Terrain.Build();
if (cached == null)
{
    using var output = System.IO.File.Create(path);
    VolumeCache.Save(output, volume, ContentHash);
}
```

Details:

- `Save(Stream s, VoxelVolume v, ulong contentHash)` writes the volume. The stream is left open. Dispose it yourself.
- `Load(Stream s, ulong expectedHash)` returns a volume, or `null`. It never throws. It returns `null` for a wrong magic
  number, a different `FormatVersion`, a different content hash, or truncated or corrupt data. The caller then rebuilds.
- The returned volume has an empty dirty set. Pass it to `VoxelWorld.Load` as usual.
- The content hash is yours. It must change whenever the generator, its parameters, or the palette ids change. The
  cache stores voxels only, not the palette. A stale hash means stale voxels.
- `VolumeCache.FormatVersion` is `1`. The benchmark's scene uses a hash made of a scene version and a seed.
- File layout (little endian): a 32-byte uncompressed header (magic `VXVC`, format version, content hash, size in
  chunks, chunk count), then a Deflate stream. Each chunk starts with a tag: 0 = uniform (one id byte), 1 = run-length
  encoded, 2 = raw 32 768 bytes. A raw chunk is used when run-length encoding would not be smaller.

## `.vox` files with `VoxFile`

`VoxFile` reads and writes MagicaVoxel `.vox` files. Use it to bring models in from a voxel editor, and to inspect
output while debugging.

```csharp
using VoxelKit;

VoxelGrid grid;
VoxelPalette palette;

// Read every model in the file. All models share one palette instance.
using (var input = System.IO.File.OpenRead("models/crate.vox"))
{
    List<(VoxelGrid Grid, VoxelPalette Palette)> models = VoxFile.Read(input);
    (grid, palette) = models[0];
}

// Write one model.
using (var output = System.IO.File.Create("out/crate.vox"))
{
    VoxFile.Write(output, grid, palette);
}
```

Facts from the source:

- `Read` throws `InvalidDataException` for a bad header, a bad chunk length, or a model larger than 256 voxels on any axis.
  It reads `SIZE`, `XYZI` and `RGBA` chunks. Other chunks are skipped.
- **Axes.** `.vox` is Z-up. The file's `Z` becomes the grid's `Y`, and the file's `Y` becomes the grid's `Z`. Both
  directions do the swap.
- **Palette on read.** File colour index `i` (1 to 255) becomes material id `i`. Each material gets the file's colour,
  roughness 0.8, metallic 0, emission 0, class `Stone` and hardness 100. Without an `RGBA` chunk, every colour is
  mid-grey `0x808080FF`. Change the hardness and class after reading if you need other values.
- **Palette on write.** The palette's colours go to the `RGBA` chunk. Ids 1 to 255 are written. Id 0 is not used.
- `Write` throws `ArgumentException` when a dimension is larger than 256.
- `Write` writes one model. It does not write several models into one file.
- `Read` returns one tuple per `XYZI` chunk, in file order. A model with no voxels still gives a tuple.
