# Rendering

This page covers how voxels become triangles and pixels: greedy meshing, ambient occlusion (baked and in the shader),
render regions, the shared material and its uniforms, standalone meshes for models, and the layout of `MeshData`.

For the world node's rendering settings (`ShaderAo`, `RenderRegionShift`), see [voxel-world.md](voxel-world.md#properties).

## Greedy meshing

`GreedyMesher` (namespace `VoxelKit`) turns a box of voxels into quads. It works in the core and needs no Godot. The
mesh is:

- **Faces only where solid meets empty.** Internal faces are never emitted.
- **Merged.** Adjacent faces that have the same material and the same ambient occlusion (AO) become one quad. This
  greatly reduces the triangle count compared with one quad per voxel face.
- **Per tile.** The box is cut into tiles of at most 32 voxels per edge. Quads do not merge across tile boundaries.
  For a world chunk the tile is the chunk itself.
- **Read with a one-voxel border.** The mesher reads one voxel outside the box, for face culling and AO. Voxels outside
  the source count as empty, so the outer shell of a grid is always meshed.
- **Triangles wound clockwise from outside** (Godot's front face).

Quad diagonals are flipped by AO, which avoids an anisotropy artefact.

The collision mesh is a second merge. It ignores material and AO, so it is smaller. It is built only when asked
(`withCollision: true`). Worlds always ask for it. Standalone meshes do not.

## Ambient occlusion

Ambient occlusion darkens creases and corners. VoxelKit has two ways to do it. You choose one per world with
`VoxelWorld.ShaderAo`. Bodies, debris and models always use the baked method.

### Baked AO

Each face corner gets a level 0 to 3. The level comes from three voxels that touch the corner in the layer in front of
the face: two sides and the diagonal.

- If both sides are solid, the level is 0 (darkest).
- Otherwise the level is `3 - (side1 + side2 + corner)`.

The level is stored in the alpha byte of the per-vertex colour, as 102, 153, 204 or 255 (`GreedyMesher.AoLevelToByte`).
The alpha divided by 255 is the factor. The shader mixes it into the albedo with `ao_albedo` and into Godot's AO channel.

Trade-off: quads merge only where their AO matches. A flat wall with many corners gets many more quads than with shader
AO. Baked AO is the mode for models and bodies, where the render cost does not matter.

### Shader AO

In shader AO mode, the mesher does not bake AO. Every vertex gets AO 255 (open), so faces merge by material alone. The
mesh therefore has fewer quads. The shader computes the same corner rule per fragment:

- Each render region has a small R8 texture with the solidity of every voxel of its chunks, with a one-voxel border
  (`MeshData.Occupancy`).
- The fragment shader reads the solidity of the voxels around the face, applies the same rule, and interpolates bilinearly
  across the face.
- The occupancy textures of all regions are layers of one `Texture2DArray` (a "page", at most 256 layers; a bigger world
  gets more pages). All regions of a page, hot chunks included, draw with **one** material using
  `voxel_shader_ao_array.gdshader`; each instance names its layer through the instance uniform `region_layer`.
  `voxel_shader_ao.gdshader` is unchanged for projects that use it directly.

The source comment in `VoxelWorld.ShaderAo` reports 15 to 45 percent fewer quads on typical built scenes. That figure
was not re-measured for this documentation. Use the benchmark or your own scene to check it.

Costs:

- About 46 KB of video memory per region of 2 x 2 x 2 chunks (source comment in `ChunkRenderer`).
- The CPU keeps 5 780 bytes of occupancy per chunk (34 x 34 x 5 bytes).
- A region's texture is rewritten whenever the region is rebuilt.

### Choosing a mode

| Question | Baked AO (`ShaderAo = false`) | Shader AO (`ShaderAo = true`, the default) |
| --- | --- | --- |
| Quads | More, where corners differ. | Fewer. Faces merge by material. |
| Per-fragment cost | Low. | Higher: a few texture reads per fragment. |
| Memory | Lower. | About 46 KB of video memory per region, plus CPU occupancy. |
| Interpolation | Per corner, across the quad. | Bilinear across each face, from voxel solidity. |
| Which objects | World, bodies, debris, models. | World only. |

Set the mode before `Load`. It is read when a pass starts.

## Render regions

A world is not drawn chunk by chunk. Chunks are grouped into **regions** of `2^RenderRegionShift` chunks per edge.

- Default `RenderRegionShift = 1`: regions of 2 x 2 x 2 chunks.
- `0`: every chunk is its own region. More draw calls, smallest re-uploads.
- `3`: regions of up to 8 x 8 x 8 chunks. Fewer draw calls, larger re-uploads after an edit.

Each non-empty region has one server mesh and one server instance, created with `RenderingServer`. No scene nodes are
created.

How updates work:

1. A finished mesh from the scheduler is copied into a compact CPU copy of its chunk (about 11 bytes per vertex).
2. The region is marked dirty. Dirty regions are queued.
3. Just before the frame is drawn (`RenderingServer.FramePreDraw`), dirty regions are rebuilt. The budget is shared with
   mesh application. At least one region is rebuilt per frame.
4. The rebuild writes the server's surface format directly. If the format check fails, it falls back to the normal array
   path. This is internal and needs no setting.

A chunk applied in a frame is visible in that same frame.

**Hot chunks.** Re-encoding a whole region for a one-chunk edit is the main cost of repeated edits. So when a chunk of an
already uploaded region changes in play (not during the initial load), the renderer gives that chunk its own server mesh and
instance and takes it out of the region surface. The region is re-encoded once without it; every further edit of that chunk
only re-encodes the chunk. The hot chunk uses the region's transform and material, and its vertices are encoded with the same
region-relative offsets, so it looks the same (same vertices, same AO, shadows per instance). In shader-AO mode the region's
occupancy texture still covers hot chunks and is rewritten when one changes. A hot chunk that has not been edited for 2 s
(internal constant `ChunkRenderer.HotIdleSeconds`) is merged back into its region in a frame with nothing else to upload, one
region per frame, so the draw count returns to one instance per region. While you are editing, the instance count is higher:
up to one extra instance per recently edited chunk (about +170 after 200 random carves of the bench scene, back to 64 two
seconds after the last one). Nothing changes in the public API.

Vertex positions are relative to the region's origin. They stay on the voxel grid because region offsets are whole chunks.

## The shared material and its uniforms

Every voxel mesh uses one material, `Conversions.SharedMaterial`:

- A `ShaderMaterial` with `res://addons/voxelkit/shaders/voxel.gdshader`.
- Created on first use and shared. Its `ResourceName` is `VoxelKitShared`.
- Used by standalone meshes, bodies and debris, and by world chunks in baked AO mode.

Do not replace it. To draw a world or terrain with your own material use `VoxelWorld.MaterialOverride` / `VoxelTerrain.MaterialOverride` ([details](voxel-world.md#material-override)). You may set its shader parameters:

```csharp
Conversions.SharedMaterial.SetShaderParameter("variation", 0.10f);
Conversions.SharedMaterial.SetShaderParameter("ao_albedo", 0.35f);
```

### Uniforms

| Uniform | Type | Default | Range | Meaning |
| --- | --- | --- | --- | --- |
| `variation` | `float` | `0.06` | 0 to 0.3 | Strength of the per-voxel brightness variation. 0.05 is plus or minus 2.5 percent. |
| `ao_albedo` | `float` | `0.25` | 0 to 1 | How much of the AO also darkens the albedo. The rest goes through the AO channel, which only affects ambient light. |
| `ao_occupancy` | `sampler2DArray` | (set by the renderer) | — | Shader-AO mode only, in `voxel_shader_ao_array.gdshader`. One layer per render region. |
| `region_layer` | `instance uniform int` | `0` | — | Shader-AO mode only. Set by the renderer on each region and hot-chunk instance. |

In shader-AO mode the world's regions share a few materials of their own (one per page of up to 256 regions, so usually
one) instead of one each. The renderer copies `variation` and `ao_albedo` from `SharedMaterial` to them whenever they
change (checked once per frame), so **changes to these uniforms apply to the world at once**, also after `Load`. Earlier
versions copied them once when a region was created, so a later change reached only new regions. The values are copied,
not shared: replacing the shader or setting other uniforms on `SharedMaterial` does not affect the world.
Growing a page (it doubles when full, starting at about 8 MB of layers) re-creates the array from the CPU copies, about
8 ms per growth for the bench scene (2 growths while loading 64 regions).

### Vertex streams

The shader reads these vertex attributes (from `Conversions.MakeSurfaceArrays`):

| Attribute | Content |
| --- | --- |
| `COLOR.rgb` | Albedo, sRGB, 0 to 1. The shader converts it to linear space. |
| `COLOR.a` | Baked AO. 1 is open. Ignored in shader-AO mode. |
| `UV.x` | Emission strength. |
| `UV.y` | Roughness. Clamped to at least 0.04. |
| `UV2.x` | Metallic. Clamped to 0 to 1. |
| `UV2.y` | Voxel edge in metres. Sets the size of the per-voxel brightness cell. |

### Compact vertices (opt-in)

`VoxelWorld.CompactVertices = true` (default `false`) changes how the **world's** chunks are uploaded; nothing else
(bodies, debris, standalone meshes) is affected. The standard format is 36 bytes per vertex: position (12), octahedral
normal and tangent (4 + 4 in the engine's layout), `COLOR` (4), `UV` (8), `UV2` (8). The compact format is 16 bytes:

| Stream | Content |
| --- | --- |
| `VERTEX` | Region-local position in metres (3 floats, on the voxel grid), as before. |
| `CUSTOM0` | RGBA8 unorm, read as `value * 255`: `r` palette id, `g` baked AO (255 = open; unused in shader-AO mode), `b` face axis (0 to 5 = +X, -X, +Y, -Y, +Z, -Z), `a` 0. |

There is no normal stream. The shader rebuilds the normal from the axis, and reads albedo, emission, roughness and metallic
from a 256 x 2 RGBA32F palette texture (`voxel_palette`: texel (id, 0) = albedo rgb and emission, texel (id, 1) =
roughness and metallic), built from the world's `VoxelPalette` when the pass starts. The voxel edge is the uniform
`voxel_size`. The six normals are the values the engine's own normal stream decodes to (a few 1e-5 off the exact axes),
passed as the uniform array `voxel_axis_normal`, which makes the picture **pixel-identical** to the standard format
(checked with screenshots: 0 differing pixels, shader AO and baked AO, hot chunks on and off).

Shaders: `voxel_compact.gdshader` (baked AO) and `voxel_compact_shader_ao_array.gdshader` (shader AO, shared material per page),
both thin wrappers over `voxel.gdshaderinc` with `#define VOXEL_COMPACT`. Without that define the include file compiles
exactly as before, so existing shaders are unaffected.

**Custom shaders.** A game that gives the world's chunks its own material or shader reads the standard streams and must leave
`CompactVertices` off, or write its shader on `voxel.gdshaderinc` with `#define VOXEL_COMPACT` (and set `voxel_palette`,
`voxel_size`, `voxel_axis_normal` on its material; the renderer does this only for its own materials). The palette is read when the pass starts: a
material changed afterwards in the `VoxelPalette` does not reach compact meshes (the standard format has the same limit,
since colours are baked into the mesh).

The compact direct encoder (`RegionSurfaceCompact`) is calibrated against the engine the same way as the standard one and
falls back to the array path when the engine's layout differs. Rejected alternative: the engine's own attribute
compression (`ARRAY_FLAG_COMPRESS_ATTRIBUTES`): 24 bytes per vertex and not pixel-identical (positions are 16-bit
relative to the bounds; 6,651 pixels differed by up to 114 levels in the harness scene).

Measured on the 200-carve harness (Debug build, bench scene, mean of 3): see [performance.md](performance.md#compact-vertices).

### Cave culling (opt-in)

`VoxelWorld.OcclusionCulling = true` (default `false`) stops the camera pass from drawing chunks that no view ray can reach
from the camera's chunk: the tunnels behind a hillside, the rooms of a building the camera is not in. Nothing changes while it
is off: no extra work on the mesh workers, no extra calls, the same uploads (`--hash` still prints `eb9b98aed8b2b3d1` /
`c30e40f2b0572d69`).

**Connectivity (core).** While meshing a chunk, a worker also flood-fills the chunk's empty voxels (id 0) and records which
of the six faces each pocket touches: 15 bits, one per pair of faces (`ChunkConnectivity`, `MeshData.Connectivity`; opt-in on
the scheduler with `MeshScheduler.Connectivity`). The fill works on 32-voxel rows as bit masks (a run of empty voxels is filled
with one add and a few bit operations) and runs on the private copy the mesh is built from, so it always matches the mesh.
An empty chunk connects every pair, a solid one none. Only id 0 is see-through: the mesher draws every other id, glass
included, as an opaque surface.

**Search (core).** `CaveCuller` runs a breadth-first search over the chunk grid from the camera's chunk (Checchi's *Advanced Cave
Culling*, 2014). It steps from a chunk to a neighbour only if the faces the chunk was entered through connect to the exit face,
and never moves back toward the camera along an axis. The result is conservative: a chunk that a ray from anywhere in the camera's
chunk can reach is always in it; it may also contain chunks that are in fact hidden. Chunks not meshed yet count as fully open,
the camera's own chunk can be left through any face, and a camera outside the grid starts from the chunks of the grid faces it
looks at. Unit tests check this against exact ray traversal through random cave volumes.

The search does not depend on the view direction, so it runs only when the camera enters another chunk or a chunk's connectivity
changes (an edit that opens or seals a passage), not every frame. Hitchman's frustum clamp (2025) was left out on purpose: its
result is only valid for the current view, so turning the camera would pop chunks in until the next search, and the engine
already culls by frustum.

**Applying it.** A render region is drawn when any chunk of its surface is visible; a hot chunk by its own flag. Culled
instances are not hidden: they are switched to shadows-only (`InstanceGeometrySetCastShadowsSetting`), so a chunk the camera
cannot see still casts its shadow, for instance sunlight falling through a cave mouth onto the floor the camera looks at.
Hiding them (`InstanceSetVisible(false)`) would cut shadow passes as well but changes the picture: 4 of 8 cave poses differed by up to
374,000 pixels. Only instances whose state changes get a server call.

**Limits.**

- One camera. The instances belong to the world's scenario and are shared by every viewport: a second camera (split screen,
  mirror, minimap) would see the culling computed for the first. Leave the option off in such a game.
- Shadows are not culled, so the shadow passes cost what they did. The benefit is in the camera pass (draw calls, primitives, fragment work).
- Regions are 2 x 2 x 2 chunks by default: a region with one visible chunk is drawn whole. `RenderRegionShift = 0` culls per chunk, at the price of more draw calls.
- A tiny seam crack in a wall (float rounding between quads) shows whatever is behind it; with culling that is the sky colour instead of the far rock. In the cave harness 3 of 8 poses had exactly one such pixel.

Measured numbers: [performance.md](performance.md#cave-culling).

### Fragment behaviour

Per fragment, the shader:

- Finds the voxel the fragment belongs to (half a voxel inside the face) and derives a hash from it. The hash varies the
  brightness by `variation`, and tints it slightly, so neighbouring voxels differ a little.
- Mixes the baked or shader AO into the albedo by `ao_albedo`, and sets `AO` (with `AO_LIGHT_AFFECT` 0.4).
- Sets `ROUGHNESS` from `UV.y` (clamped), `METALLIC` from `UV2.x`, `SPECULAR` 0.5.
- Sets `EMISSION` to the albedo times the emission strength.

## Standalone meshes

`Conversions` (namespace `VoxelKit.Engine`) builds Godot meshes from voxels. Use it for models, held items, props and
anything you show without a `VoxelWorld`. It runs on the main thread. A part of a few thousand voxels takes about a
millisecond (source comment).

| Method | Signature | Use |
| --- | --- | --- |
| `BuildMesh` | `ArrayMesh BuildMesh(VoxelGrid grid, VoxelPalette palette, float voxelSize, Vector3 originVoxels = default)` | A new mesh of a grid, with the shared material. |
| `RebuildMesh` | `void RebuildMesh(ArrayMesh mesh, VoxelGrid grid, VoxelPalette palette, float voxelSize, Vector3 originVoxels = default)` | Replaces the contents of an existing mesh. Nodes that show it update. Use it after a carve. |
| `FillMesh` | `void FillMesh(ArrayMesh mesh, MeshData data, Vector3 offsetMeters = default)` | Fills a mesh from a `MeshData`. Uses `data.VoxelSize` (set by the mesher) for the shader, or 0.08 m when it is 0. |
| `FillMesh` | `void FillMesh(ArrayMesh mesh, MeshData data, Vector3 offsetMeters, float voxelSize)` | As above, with the voxel edge the shader should use. |
| `SharedMaterial` | `ShaderMaterial SharedMaterial { get; }` | The shared material. |

`originVoxels` is a point in voxels, and may be fractional. That grid point ends up at the mesh origin. Pass a model
part's joint as the origin so the part rotates about the joint. Without it, the grid's low corner is the origin.

```csharp
using Godot;
using VoxelKit;
using VoxelKit.Engine;

// A held item, 0.04 m voxels, pivoting about its handle at voxel (2, 0, 2).
var mesh = Conversions.BuildMesh(grid, palette, VoxelKit.Constants.CharacterVoxelSize, new Vector3(2f, 0f, 2f));
var instance = new MeshInstance3D { Mesh = mesh };
AddChild(instance);

// After a carve on the grid, refresh the same mesh:
Conversions.RebuildMesh(mesh, grid, palette, VoxelKit.Constants.CharacterVoxelSize, new Vector3(2f, 0f, 2f));
```

Notes:

- `BuildMesh` and `RebuildMesh` mesh the whole grid with baked AO and without collision.
- An empty grid gives a mesh with no surfaces. `FillMesh` clears the mesh and adds nothing.
- `FillMesh` does not keep a reference to the `MeshData`.
- `Conversions.ToColor(uint rgba)` converts a palette colour to a Godot `Color`. `ColorOf(palette, id)` gives the
  albedo of a material, for particles and UI.
- `Conversions.ToGodot` and `ToNumerics` convert between `System.Numerics` and Godot vectors and quaternions.
  `ToGodot(Int3)` and `ToGodotI(Int3)` convert integer coordinates. `ToInt3(Vector3I)` converts back.

### Encoding off the main thread: `VoxelSurfaceEncoder`

`FillMesh` costs about 100 ns per vertex on the main thread. A game that meshes on workers (`GreedyMesher.Build`) can do the
conversion there too and leave the main thread a cheap add. `VoxelSurfaceEncoder` (namespace `VoxelKit.Engine`) turns a
`MeshData` into an `EncodedSurface`; the result is the surface `FillMesh` would make (same vertices, indices, material
parameters and bounds).

| Member | Thread | Use |
| --- | --- | --- |
| `static bool VoxelSurfaceEncoder.Initialize()` | main | Calibrates the engine's surface format once (uploads one tiny mesh). Returns true when the direct encoding is available. Call it before starting workers. |
| `static bool DirectAvailable` | any | True after a successful `Initialize`. |
| `static EncodedSurface Encode(MeshData data, Vector3 offsetMeters, float voxelSize, SurfaceTarget target = Rid, EncodedSurface? reuse = null)` | any | Encodes the render part. No Godot objects, no RenderingServer calls; managed buffers only. Pass an old `EncodedSurface` as `reuse` to recycle its buffers. |
| `static EncodedSurface Encode(MeshData data, Vector3 offsetMeters = default, SurfaceTarget target = Rid)` | any | As `FillMesh(mesh, data, offset)`: uses `data.VoxelSize`. |
| `EncodedSurface.AddTo(Rid mesh, Rid material = default)` | main | Adds the surface to a RenderingServer mesh (and sets the material when given). Direct data costs a few memory copies (about 15 ns per vertex measured). |
| `EncodedSurface.AddTo(ArrayMesh mesh, Material? material = null)` | main | Adds the surface to an `ArrayMesh` (default material `Conversions.SharedMaterial`). Needs `SurfaceTarget.ArrayMesh` data. |
| `EncodedSurface.FillMesh(ArrayMesh mesh)` | main | Clears the mesh and adds the surface with the shared material, like `Conversions.FillMesh`. |
| `IsEmpty`, `IsDirect`, `Vertices`, `Indices`, `Aabb` | any | Inspect the result. An empty `MeshData` gives an empty surface; adding it does nothing. |

```csharp
VoxelSurfaceEncoder.Initialize();                       // main thread, once, before the workers start
// worker:
var md = new MeshData();
GreedyMesher.Build(volume, min, size, palette, voxelSize, md, withCollision: false);
var surface = VoxelSurfaceEncoder.Encode(md, offsetMeters, voxelSize);          // for a Rid mesh
// main thread:
var rid = RenderingServer.MeshCreate();
surface.AddTo(rid, Conversions.SharedMaterial.GetRid());
```

Contract:

- `Encode` is safe on any thread, also concurrently. Do not use one `EncodedSurface` from two threads at once. An encoded surface does not reference the `MeshData`, which can be reused at once.
- **Targets.** Godot cannot add a prebuilt surface to an `ArrayMesh`. `SurfaceTarget.Rid` (default) can use the engine's own vertex bytes (`IsDirect`), so the main thread only copies them (about 15 ns per vertex instead of about 100). For an `ArrayMesh` use `SurfaceTarget.ArrayMesh`: the worker prepares exact-size arrays and the main thread wraps them and lets the engine convert (about 75 ns per vertex). `AddTo(ArrayMesh)` on direct data throws `InvalidOperationException`; `AddTo(Rid)` accepts both.
- **Fallback.** If `Initialize` was not called yet, or calibration found the format unsupported (a warning is logged), or the data has a normal that is not one of the six axes, `Encode` still works: it prepares arrays (`IsDirect` is false) and `AddTo(Rid)` uses the array path. The result is the same, only slower.
- The format is learned from the engine at run time (the same calibration the chunk renderer uses), not hard-coded, so an engine update that changes it falls back instead of drawing garbage.
- Only the render surface is encoded: collision data stays in the `MeshData` (`MeshData.CollisionTris`, see `CopyCollisionFaces`).

Measured (dev machine, 448 k vertices, ns per vertex): `FillMesh` main 100 to 107; `AddTo(Rid)` main 14 to 19; `AddTo(ArrayMesh)` main 75 to 82; `Encode(Rid)` worker 33 (Debug) / 17 (optimized); `Encode(ArrayMesh)` worker 24 (Debug) / 9 (optimized).
`dotnet run`: `tools/perf/run-perf.sh 1 --encodertest` checks equality with `FillMesh` and prints `ENC | PASS`.

### Which voxel size to pass

`FillMesh` without a size uses `MeshData.VoxelSize`, which `GreedyMesher.Build` sets to the voxel size it was given.
It falls back to 0.08 m only for data that carries no size (0). Pass a size explicitly to override it. `BuildMesh` and `RebuildMesh`
always take the size you give them.

## The `MeshData` layout

`MeshData` (namespace `VoxelKit`) is what the mesher produces. The data is in arrays of which only the counts are valid.
Always use `VertexCount`, `IndexCount` and `CollisionVertexCount`, never `Length`.

| Field | Type | Content |
| --- | --- | --- |
| `Positions` | `System.Numerics.Vector3[]` | Vertex positions in metres, relative to the low corner of the meshed box. Voxel `v` has its low corner at `v * voxelSize`. |
| `Normals` | `Vector3[]` | Unit face normals, one per vertex. |
| `Colors` | `uint[]` | Per vertex, bytes in memory R, G, B, AO. The value is `R \| G << 8 \| B << 16 \| AO << 24`. AO 255 is open. This is **not** the palette's `0xRRGGBBAA` order. |
| `Params` | `Vector2[]` | Per vertex: `X` = emission strength, `Y` = roughness. |
| `Metallic` | `float[]` | Per vertex metallic, 0 to 1. |
| `Indices` | `int[]` | Triangle list into the vertex arrays. Clockwise from outside. |
| `CollisionTris` | `Vector3[]` | Collision triangles, three vertices each, merged without regard to material. Filled only when collision was requested. |
| `Occupancy` | `byte[]?` | Shader-AO mode only. Padded solidity, 34 x 34 rows of 5 bytes. Bit `(px & 7)` of byte `(pz * 34 + py) * 5 + (px >> 3)`, with padded coordinates `p = local + 1`. |
| `HasOccupancy` | `bool` | True when `Occupancy` belongs to this result. |
| `VertexCount`, `IndexCount`, `CollisionVertexCount` | `int` | Valid entries. `IndexCount` is a multiple of 3. |
| `IsEmpty` | `bool` | True when `IndexCount` is 0. |

Methods: `Clear()` (counts to zero, arrays kept), `EnsureVertexCapacity(int)`, `EnsureIndexCapacity(int)`,
`EnsureCollisionCapacity(int)`.

Constants: `OccupancyPad` = 34, `OccupancyRowBytes` = 5, `OccupancyBytes` = 34 x 34 x 5 = 5 780.

The Godot surface layout that `Conversions` builds from it: `Vertex` from `Positions`, `Normal`, `Color` (RGB albedo,
alpha = AO), `TexUV` (emission, roughness), `TexUV2` (metallic, voxel edge), and `Index`.

Ownership: an instance taken from `MeshScheduler.TryTakeResult` belongs to the caller until it is given back with
`MeshScheduler.Return`. A `MeshData` you create yourself is yours.

## LOD rendering internals

Internal (not used by `VoxelWorld`; for the streaming terrain node). `ChunkLodRenderer` keeps one `ChunkRenderer` per LOD level, created on first use, so a region only ever batches chunks of one level and each level has its own regions, materials and AO pages. A level-n chunk covers 2^n times the edge of a level-0 chunk. The meshes are the ones the residency manager produces: chunk-local at the *base* voxel size. The level's renderer scales its region instances by 2^n (`ChunkRenderer.ChunkTransform(chunk, xf, voxelSize, lod)`) and places region R at `R * regionChunks * 32 * voxelSize * 2^n`. Chunk coordinates are in units of the chunk's own level.

Why a transform scale rather than a coarser voxel size: the shaders work in model space. Shader AO (`shader_ao`), the per-voxel hash variation (`hash13` on the cell), compact vertices and the `voxel_size` uniform all see one coarse cell as one model-space voxel, so they run unchanged at every level (variation is per coarse cell, AO is computed from the level's own occupancy). Scale is a power of two, so positions stay exact. Normals stay unit length (uniform scale). Level 0 builds the same transform as before; `--hash` output of `VoxelWorld` is byte-identical.

Events: `Show(chunk, lod, mesh)` (replaces a shown chunk), `Hide(chunk, lod)` / `Remove` (the mesh is dropped; show it again with a new mesh), `ApplyEvents(residency.Events)`. Changes inside `BeginBatch`/`EndBatch` (which `ApplyEvents` does unless `atomic: false`) mark their regions *atomic*: the next `FramePreDraw` of every level uploads them outside the per-frame budget, so a parent chunk disappears in the same frame as its 8 children appear. The cost is that a large burst (initial load) is not spread over frames; pass `atomic: false` for those. Regions default to 2^3 chunks on level 0 and 4^3 above in the constructor (the node passes 2^3 everywhere, `CoarseRegionShift`; smaller regions mean less to re-encode and a smaller occupancy layer per change). Hot chunks are off above level 0.

Streaming churn costs, and what the renderer does about them: `ChunkMeshCopy` objects are pooled per renderer (returned on `Remove`, arrays sized to powers of two, so a pooled copy rarely grows again); with `MeshScheduler.GeometryHash` a re-mesh whose hash equals the shown copy's skips the copy and the region re-encode (a neighbour arrived but nothing drawn changed), and when only the shader-AO occupancy differs the region's texture layer is rewritten and its surface kept (the occupancy is part of the AO shader's input, not of the hash); the occupancy scratch buffer is grow-only and shared by renderers of different region sizes; `OnFramePreDraw` time (all levels) and its atomic part are in `VoxelKitStats.TerrainPreDrawTicks` / `TerrainAtomicTicks`.

Node-level hooks on `ChunkRenderer` / `ChunkLodRenderer`: `SetVisible(bool)` (`InstanceSetVisible`, all instances, present and created later; independent of cave culling, which only toggles shadows-only), `SetLayerMask(uint)` (`InstanceSetLayerMask`), `SetCastShadows(lod, bool)` / `SetCastShadowsFrom(lod, bool)` (default on for every level). Defaults make no extra server calls. `VoxelWorld` and `VoxelTerrain` forward their node visibility (`IsVisibleInTree()`, on `NotificationVisibilityChanged` and at pass start) and their `Layers` property through these hooks; `--visibilitytest` in the perf scene checks it.

Check: `run-perf.sh 1 --lodtest [--ao=0] [--compact=1] [--cam=x,y,z,lx,ly,lz] --screenshot=out/lod` renders one 256 x 256 voxel `HeightmapGenerator` patch at levels 0 to 3 side by side (24 m apart) and also tests visibility and layer hooks (`.hidden`, `.layer` and `.shown` shots; `.shown` equals `.lod`).

## Notes

- Shader-AO region materials follow `SharedMaterial`'s `variation` and `ao_albedo` live (see above).
- Crumbs from debris are drawn with a Godot `StandardMaterial3D`, not the voxel shader. See
  [destruction-and-debris.md](destruction-and-debris.md#crumb-behaviour).
- The region format check and its fallback are internal. They need no setting. `RegionSurface` is an internal class.

## Next steps

- [performance.md](performance.md): what these costs add up to, and the knobs.
- [meshing-core.md](meshing-core.md): using the mesher directly, without Godot.
