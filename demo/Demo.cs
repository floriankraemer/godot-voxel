using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// Minimal VoxelKit scene, built entirely in code: a noise terrain with a few stamped buildings, a fly camera and
/// click-to-carve. Controls: right mouse button + mouse to look, WASD / Q / E to fly (Shift = fast), left click to
/// carve, middle click to carve a tunnel, Tab to toggle shader AO (reloads the world), Esc to quit.
/// </summary>
public partial class Demo : Node3D
{
    private const float VoxelSize = Constants.WorldVoxelSize; // 8 cm

    private const byte Bedrock = 1, Dirt = 2, Grass = 3, Rock = 4, Concrete = 5, Brick = 6, Metal = 7;

    private VoxelWorld _world = null!;
    private DebrisSystem _debris = null!;
    private Camera3D _camera = null!;
    private Label _hud = null!;
    private VoxelPalette _palette = null!;
    private float _yaw = -2.36f, _pitch = -0.42f;

    public override void _Ready()
    {
        _palette = CreatePalette();

        _world = new VoxelWorld { Name = "VoxelWorld" };
        _debris = new DebrisSystem { Name = "Debris" };
        _world.Debris = _debris;
        _debris.World = _world;
        AddChild(_world);
        AddChild(_debris);

        AddChild(new DirectionalLight3D
        {
            RotationDegrees = new Vector3(-55, -35, 0),
            ShadowEnabled = true,
            LightEnergy = 1.1f,
        });
        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            TonemapMode = Godot.Environment.ToneMapper.Filmic,
        };
        AddChild(new WorldEnvironment { Environment = env });

        _camera = new Camera3D { Position = new Vector3(-3, 9, -3), Far = 400f };
        AddChild(_camera);
        _hud = new Label { Position = new Vector2(12, 8) };
        var layer = new CanvasLayer();
        layer.AddChild(_hud);
        AddChild(layer);

        _world.Loaded += () => GD.Print($"VoxelKit demo: world loaded ({_world.Volume!.NonEmptyChunks().Count()} chunks)");
        LoadWorld();
    }

    private void LoadWorld()
    {
        var volume = new VoxelVolume(new Int3(8, 3, 8)); // 256 x 96 x 256 voxels = 20.5 x 7.7 x 20.5 m
        BuildTerrain(volume);
        _debris.Clear();
        _world.Load(volume, _palette, VoxelSize);
    }

    private static VoxelPalette CreatePalette()
    {
        var p = new VoxelPalette(); // id 0 is always empty
        p.Add(new VoxelMaterial(0x26262BFF, 1.0f, 0f, 0f, MatClass.Bedrock, Constants.Indestructible));
        p.Add(new VoxelMaterial(0x6B4F36FF, 0.95f, 0f, 0f, MatClass.Stone, 20));
        p.Add(new VoxelMaterial(0x4E8A35FF, 0.9f, 0f, 0f, MatClass.Plant, 10));
        p.Add(new VoxelMaterial(0x7D7A75FF, 0.85f, 0f, 0f, MatClass.Stone, 90));
        p.Add(new VoxelMaterial(0xB0ACA4FF, 0.8f, 0f, 0f, MatClass.Concrete, 60));
        p.Add(new VoxelMaterial(0x9C4A32FF, 0.85f, 0f, 0f, MatClass.Concrete, 40));
        p.Add(new VoxelMaterial(0x6E7884FF, 0.35f, 1f, 0f, MatClass.Metal, 120));
        return p;
    }

    private static void BuildTerrain(VoxelVolume v)
    {
        var size = v.Size;
        v.FillBox(Int3.Zero, new Int3(size.X, 2, size.Z), Bedrock);
        for (int z = 0; z < size.Z; z++)
        for (int x = 0; x < size.X; x++)
        {
            float n = VoxelKit.Noise.Fbm(x * 0.015f, 0f, z * 0.015f, 4, 42);
            int h = 10 + (int)(n * 24f);
            bool rock = VoxelKit.Noise.Fbm(x * 0.06f, 5f, z * 0.06f, 2, 43) > 0.63f;
            for (int y = 2; y < h; y++)
                v.Set(x, y, z, rock ? Rock : y == h - 1 ? Grass : Dirt);
        }

        // A brick house with a doorway, a concrete tower and a metal pipe between them.
        Stamps.HollowBox(v, new Int3(60, 14, 60), new Int3(110, 50, 100), 3, Brick);
        Stamps.Arch(v, new Int3(78, 14, 60), new Int3(92, 34, 63), Axis.Z, 2, Brick);
        Stamps.Box(v, new Int3(58, 50, 58), new Int3(112, 53, 102), Metal);
        Stamps.Cylinder(v, new System.Numerics.Vector3(170.5f, 12, 150.5f), 9f, 70, Axis.Y, Concrete);
        Stamps.Pipe(v, new System.Numerics.Vector3(110, 40, 80), new System.Numerics.Vector3(162, 60, 146), 3.5f, 2f, Metal);
    }

    public override void _UnhandledInput(InputEvent e)
    {
        if (e is InputEventMouseMotion m && Input.IsMouseButtonPressed(MouseButton.Right))
        {
            _yaw -= m.Relative.X * 0.004f;
            _pitch = Mathf.Clamp(_pitch - m.Relative.Y * 0.004f, -1.5f, 1.5f);
        }
        else if (e is InputEventMouseButton b && b.Pressed)
        {
            if (b.ButtonIndex == MouseButton.Left) CarveAtCursor(b.Position, tunnel: false);
            else if (b.ButtonIndex == MouseButton.Middle) CarveAtCursor(b.Position, tunnel: true);
        }
        else if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.Tab)
            {
                _world.ShaderAo = !_world.ShaderAo;
                LoadWorld();
            }
            else if (k.Keycode == Key.Escape) GetTree().Quit();
        }
    }

    private void CarveAtCursor(Vector2 screen, bool tunnel)
    {
        var from = _camera.ProjectRayOrigin(screen);
        var to = from + _camera.ProjectRayNormal(screen) * 200f;
        if (!_world.RaycastVoxels(from, to, out var hit)) return;
        if (tunnel)
            _world.CarveLine(hit.Point, hit.Point + (to - from).Normalized() * 4f, 0.6f, 200);
        else
            _world.Carve(hit.Point, 1.0f, 200, (from - hit.Point).Normalized() * 3f);
    }

    public override void _Process(double delta)
    {
        _camera.Basis = Basis.FromEuler(new Vector3(_pitch, _yaw, 0));
        var dir = Vector3.Zero;
        if (Input.IsKeyPressed(Key.W)) dir -= _camera.Basis.Z;
        if (Input.IsKeyPressed(Key.S)) dir += _camera.Basis.Z;
        if (Input.IsKeyPressed(Key.A)) dir -= _camera.Basis.X;
        if (Input.IsKeyPressed(Key.D)) dir += _camera.Basis.X;
        if (Input.IsKeyPressed(Key.E)) dir += Vector3.Up;
        if (Input.IsKeyPressed(Key.Q)) dir -= Vector3.Up;
        float speed = Input.IsKeyPressed(Key.Shift) ? 16f : 5f;
        if (dir != Vector3.Zero) _camera.Position += dir.Normalized() * speed * (float)delta;

        _hud.Text = _world.IsLoaded
            ? $"FPS {Engine.GetFramesPerSecond()} | shader AO {(_world.ShaderAo ? "on" : "off")} (Tab) | pending chunks {_world.PendingChunks} | debris {_debris.LiveBodies} bodies, {_debris.LiveCrumbs} crumbs\n" +
              "RMB look, WASD/QE fly, Shift fast, LMB carve, MMB tunnel, Esc quit"
            : $"Loading {_world.LoadProgress:P0}";
    }
}
