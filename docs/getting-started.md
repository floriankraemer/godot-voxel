# Getting started

This page gets a minimal VoxelKit scene running. It builds everything in code. You do not need to create a scene in the
editor beyond an empty root node, and you do not need any imported art.

## Requirements

| Item | Requirement |
| --- | --- |
| Engine | Godot 4.8, .NET edition. VoxelKit was tested with Godot 4.8 (.NET). |
| .NET | `net10.0`. |
| Godot SDK | `Godot.NET.Sdk` at the same version as your editor. The demo project uses `Godot.NET.Sdk/4.8.0-rc.2`. |
| Renderer | The demo project uses Forward+ (`project.godot`). Other renderers were not tested for this library. |
| Physics | The demo uses Jolt (`project.godot`). Other 3D physics engines were not tested for this library. |
| Language | C#. VoxelKit has no GDScript API. |

VoxelKit adds no engine module, no GDExtension and no native library. It is plain C# compiled into your game assembly,
plus three shader files.

## Installation

1. Copy the folder `addons/voxelkit` from this repository into your project so that it sits at exactly
   `res://addons/voxelkit`. The path must match. The shader paths are fixed strings in the code:
   `res://addons/voxelkit/shaders/voxel.gdshader` and `res://addons/voxelkit/shaders/voxel_shader_ao.gdshader`.
   A different location gives missing shaders and no visible voxels.
2. Keep the `.uid` files that sit next to the `.cs` and `.gdshader` files. Godot uses them to identify resources.
   Godot recreates them if they are missing.
3. Enable unsafe code in your game's `.csproj` (see below).
4. Optional: enable the plugin in *Project > Project Settings > Plugins*. The plugin registers nothing. It only makes
   the add-on show in the list. Every object is created from code.

The folder contains:

| Path | Content |
| --- | --- |
| `addons/voxelkit/Core/**` | Engine-independent core, namespace `VoxelKit`. Uses `System.Numerics` only. |
| `addons/voxelkit/*.cs` | Godot side, namespace `VoxelKit.Engine`. |
| `addons/voxelkit/shaders/` | `voxel.gdshader`, `voxel.gdshaderinc`, `voxel_shader_ao.gdshader`, `voxel_shader_ao_array.gdshader` (world regions in shader-AO mode). |
| `addons/voxelkit/plugin.cfg`, `VoxelKitPlugin.cs` | Optional editor plugin entry. |

The Godot C# build compiles every `.cs` file under the project folder into the game assembly. Core and Godot side are
therefore compiled together with your code. Do not also add the Core files to a second project in the same assembly.

## The `.csproj` change

The Godot-generated project file of your game must allow unsafe code. The mesher uses pointers.

```xml
<PropertyGroup>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
</PropertyGroup>
```

Nothing else in the project file needs to change. `Nullable` and `ImplicitUsings` are normally already set by Godot.

Without this setting, the build reports compile errors about pointers used outside an unsafe context. The errors come
from `MesherContext` in `Core/Meshing/GreedyMesher.cs`.

## Name clashes

Two names clash when you write `using Godot;` and `using VoxelKit;` in the same file:

- `Noise`: `VoxelKit.Noise` and `Godot.Noise` both exist. Write `VoxelKit.Noise` explicitly.
- `Vector3`: `System.Numerics.Vector3` (the Core type) and `Godot.Vector3` (the Godot type). Core APIs take
  `System.Numerics` types. Do not add `using System.Numerics;` to a file that also uses Godot. Write
  `System.Numerics.Vector3` where you need the Core type, or convert with `Conversions`.

The snippets on these pages use `Godot.Vector3` unless they say otherwise. Snippets that use Core types either qualify
the name or use `System.Numerics` alone.

## A minimal scene in code

The example below creates a palette, a small volume, a `VoxelWorld` node, a light and a camera. It waits for the world
to be ready, then carves a hole. Attach the script to an empty `Node3D` root in any scene, or make it the root of
`main_scene`.

```csharp
using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace MyGame;

public partial class VoxelDemoScene : Node3D
{
    private VoxelWorld _world = null!;
    private Camera3D _camera = null!;

    public override void _Ready()
    {
        // 1. Palette. Material id 0 is always "empty". Add returns ids 1, 2, 3, ...
        var palette = new VoxelPalette();
        byte grass = palette.Add(new VoxelMaterial(
            VoxelMaterial.Pack(0x4E, 0x8A, 0x35), Roughness: 0.9f, Metallic: 0f, Emission: 0f,
            MatClass.Plant, Hardness: 10));
        byte rock = palette.Add(new VoxelMaterial(
            VoxelMaterial.Pack(0x7D, 0x7A, 0x75), 0.85f, 0f, 0f, MatClass.Stone, Hardness: 90));
        byte bedrock = palette.Add(new VoxelMaterial(
            VoxelMaterial.Pack(0x26, 0x26, 0x2B), 1.0f, 0f, 0f, MatClass.Bedrock, VoxelKit.Constants.Indestructible));

        // 2. Volume: 4 x 2 x 4 chunks = 128 x 64 x 128 voxels = 10.24 x 5.12 x 10.24 m at 0.08 m per voxel.
        var volume = new VoxelVolume(new Int3(4, 2, 4));
        Int3 size = volume.Size;
        volume.FillBox(Int3.Zero, new Int3(size.X, 2, size.Z), bedrock);           // bottom layers, indestructible
        volume.FillBox(new Int3(8, 2, 8), new Int3(size.X - 8, 8, size.Z - 8), rock); // a slab
        volume.FillBox(new Int3(20, 8, 20), new Int3(40, 20, 40), grass);           // a block on top

        // 3. The world node. Load starts meshing; it returns at once.
        _world = new VoxelWorld { Name = "VoxelWorld" };
        _world.Loaded += OnLoaded;
        AddChild(_world);
        _world.Load(volume, palette, VoxelKit.Constants.WorldVoxelSize);

        // 4. Light and camera. Without a light the world is black; without a current camera nothing is drawn.
        AddChild(new DirectionalLight3D
        {
            RotationDegrees = new Vector3(-55f, -35f, 0f),
            ShadowEnabled = true,
        });
        _camera = new Camera3D { Position = new Vector3(5f, 4f, 14f), Current = true };
        AddChild(_camera);
        _camera.LookAt(new Vector3(2.5f, 0.5f, 2.5f));
    }

    private void OnLoaded()
    {
        GD.Print($"World loaded: {_world.Volume!.NonEmptyChunks().Count()} non-empty chunks.");

        // 5. First carve. Power 200 removes every voxel whose hardness is 200 or less.
        // Bedrock (hardness 255) is never removed. The centre (2.4, 1.2, 2.4) m is inside the block.
        EditResult result = _world.Carve(new Vector3(2.4f, 1.2f, 2.4f), 0.5f, 200);
        GD.Print($"Carve removed {result.Removed} voxels.");
    }
}
```

What happens at run time:

1. `Load` stores the volume, takes its dirty set, and asks the scheduler to mesh every non-empty chunk. Nothing is
   drawn yet. The meshing happens on worker threads. The main thread applies finished meshes over the next frames.
2. When every chunk has its mesh and collider, `Loaded` fires once. `IsLoaded` becomes true.
3. `Carve` changes the voxel data at once. The picture and the collider follow within about two frames.

`Load` may be called before or after `AddChild`. If the node is outside the tree, the pass starts when the node enters
the tree.

## First carve from the mouse

To carve where the camera looks, cast a ray through the voxels and carve at the first solid voxel. This uses the
camera from the example above.

```csharp
public override void _UnhandledInput(InputEvent e)
{
    if (e is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } button) return;
    if (!_world.IsLoaded) return;

    Vector2 screen = button.Position;
    Vector3 from = _camera.ProjectRayOrigin(screen);
    Vector3 to = from + _camera.ProjectRayNormal(screen) * 100f;

    if (_world.RaycastVoxels(from, to, out VoxelRayHit hit))
    {
        // Carve 0.6 m around the hit point. Power 200 removes hardness up to 200.
        _world.Carve(hit.Point, 0.6f, 200);
    }
}
```

`RaycastVoxels` walks the voxel grid. It does not use physics, so it always sees the current voxels. See
[voxel-world.md](voxel-world.md#queries) for details.

## Physics for characters

The world has collision by default. Each non-empty chunk gets a static concave collider on physics layer 1
(`VoxelWorld.CollisionLayer`, default `1`). A character body with its mask set to layer 1 stands on the terrain.

```csharp
// Stand on the world: a CharacterBody3D or RigidBody3D with CollisionMask including bit 1 (layer 1).
var body = new CharacterBody3D { CollisionMask = 1 };
```

Do not wait for physics before you start the world. Check `IsLoaded` first if a character should not fall through
terrain that is still building.

## Running the demo

The repository is also a Godot project:

1. Open the repository folder in Godot 4.8 (.NET).
2. Build the solution once (*Build > Build Solution*, or `dotnet build VoxelKit.sln`).
3. Run. The main scene is `res://demo/demo.tscn`.

Controls: right mouse button and mouse to look, WASD, Q and E to fly, Shift for speed, left click to carve, middle
click to carve a tunnel, Tab to switch shader AO on and off (this reloads the world), Escape to quit.

## Next steps

- [concepts.md](concepts.md): what a voxel, a chunk and a palette are, and the coordinate system.
- [building-worlds.md](building-worlds.md): write terrain and models.
- [voxel-world.md](voxel-world.md): every property and method of the world node.
