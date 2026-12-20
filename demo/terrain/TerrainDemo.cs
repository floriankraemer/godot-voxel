using System.Text;
using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// Streaming terrain demo (<c>res://demo/terrain/terrain.tscn</c>): a <see cref="VoxelTerrain"/> over a hilly heightmap with nine
/// LOD rings out to about 10 km. Controls: right mouse button + mouse to look, WASD / Q / E to fly (Shift = 10x speed, mouse wheel
/// changes the base speed), left click to carve (a 1 m crater, saved in user://voxelkit_terrain_demo), F1 stats overlay, Esc to quit.
/// User args: <c>--nosave</c> (do not persist edits).
/// </summary>
public partial class TerrainDemo : Node3D
{
    private VoxelTerrain _terrain = null!;
    private DebrisSystem _debris = null!;
    private Camera3D _camera = null!;
    private Label _hud = null!;
    private float _yaw = -0.8f, _pitch = -0.25f, _speed = 20f;
    private bool _showStats;

    public override void _Ready()
    {
        bool save = !OS.GetCmdlineUserArgs().Contains("--nosave");
        var gen = TerrainWorld.CreateGenerator();

        _terrain = new VoxelTerrain { Name = "VoxelTerrain", SavePath = save ? "user://voxelkit_terrain_demo" : null, OcclusionCulling = false };
        _debris = new DebrisSystem { Name = "Debris", Terrain = _terrain };
        _terrain.Debris = _debris;
        AddChild(_terrain);
        AddChild(_debris);

        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-45, -35, 0), ShadowEnabled = true, LightEnergy = 1.1f, DirectionalShadowMaxDistance = 150f });
        AddChild(new WorldEnvironment
        {
            Environment = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Sky,
                Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() },
                AmbientLightSource = Godot.Environment.AmbientSource.Sky,
                TonemapMode = Godot.Environment.ToneMapper.Filmic,
                FogEnabled = true,
                FogLightColor = new Color(0.72f, 0.80f, 0.90f),
                FogDensity = 0.00015f,
            },
        });

        float gy = TerrainWorld.GroundY(gen, 0, 0);
        _camera = new Camera3D { Position = new Vector3(0, gy + 6f, 0), Near = 0.2f, Far = 12000f };
        AddChild(_camera);
        _hud = new Label { Position = new Vector2(12, 8) };
        var layer = new CanvasLayer();
        layer.AddChild(_hud);
        AddChild(layer);

        _terrain.InitialDetailLoaded += () => GD.Print("VoxelKit terrain demo: initial detail loaded");
        _terrain.Start(gen, TerrainWorld.CreatePalette(), TerrainWorld.VoxelSize);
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
            if (b.ButtonIndex == MouseButton.Left) CarveAtCursor(b.Position);
            else if (b.ButtonIndex == MouseButton.WheelUp) _speed = MathF.Min(_speed * 1.25f, 2000f);
            else if (b.ButtonIndex == MouseButton.WheelDown) _speed = MathF.Max(_speed / 1.25f, 1f);
        }
        else if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.F1) _showStats = !_showStats;
            else if (k.Keycode == Key.Escape) GetTree().Quit();
        }
    }

    private void CarveAtCursor(Vector2 screen)
    {
        var from = _camera.ProjectRayOrigin(screen);
        var to = from + _camera.ProjectRayNormal(screen) * 150f;
        if (!_terrain.RaycastVoxels(from, to, out var hit)) return;
        _terrain.Carve(hit.Point, 1.0f, 200, (from - hit.Point).Normalized() * 3f);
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
        float speed = Input.IsKeyPressed(Key.Shift) ? _speed * 10f : _speed;
        if (dir != Vector3.Zero) _camera.Position += dir.Normalized() * speed * (float)delta;

        var sb = new StringBuilder();
        sb.Append($"FPS {Engine.GetFramesPerSecond()} | speed {speed:0} m/s | ").Append(_terrain.IsInitialDetailLoaded ? "detail loaded" : "loading...");
        sb.Append($" | debris {_debris.LiveBodies} bodies, {_debris.LiveCrumbs} crumbs\n");
        sb.Append("RMB look, WASD/QE fly, Shift x10, wheel speed, LMB carve, F1 stats, Esc quit");
        if (_showStats && _terrain.GetStreamStats() is { } st)
        {
            sb.Append($"\nresident {string.Join("/", st.Resident)} (total {st.Resident.Sum()})");
            sb.Append($"\ndisplayed {string.Join("/", st.Displayed)}");
            var (chunks, regions) = _terrain.RenderCounts;
            sb.Append($"\nrequested {st.Requested} generating {st.Generating} meshing {st.MeshPending} waiting-to-show {st.WaitingToShow} evict backlog {st.EvictBacklog}");
            sb.Append($"\nshown chunks {chunks}, draw instances {regions}, colliders {_terrain.ColliderCount}, payload {st.PayloadBytes / 1048576.0:0.0} MB");
        }
        _hud.Text = sb.ToString();
    }
}
