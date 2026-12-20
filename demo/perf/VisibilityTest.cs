using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// Visibility check for <see cref="VoxelWorld"/> (<c>--visibilitytest</c> of the perf scene). The world's chunks are
/// RenderingServer instances, not child nodes, so the node's <c>Visible</c> (its own or a parent's) and
/// <see cref="VoxelWorld.Layers"/> must be forwarded explicitly. Captures the viewport in each state and compares bytes:
/// hidden, parent hidden, other layer and "loaded while hidden" must equal the empty scene; restored states must equal
/// the visible one. Prints <c>VIS | PASS</c> or <c>VIS | FAIL ...</c> and quits.
/// </summary>
public partial class VisibilityTest : Node3D
{
    private Node3D _parent = null!;
    private VoxelWorld _world = null!;
    private VoxelVolume _volume = null!;
    private VoxelPalette _pal = null!;
    private byte[]? _empty, _visible;
    private int _step, _wait;
    private readonly List<string> _failures = new();

    public override void _Ready()
    {
        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-55, -35, 0), ShadowEnabled = true });
        AddChild(new WorldEnvironment { Environment = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0.55f, 0.7f, 0.9f) } });
        var cam = new Camera3D { Position = new Vector3(15, 14, 15), Far = 200f, CullMask = 1 };
        AddChild(cam);
        cam.LookAt(new Vector3(15.01f, 3, 15.01f));
        _parent = new Node3D { Name = "Parent" };
        AddChild(_parent);
        _world = new VoxelWorld { Name = "VoxelWorld" };
        _parent.AddChild(_world);
        _volume = VoxelKit.Bench.BenchScene.CreateVolume();
        VoxelKit.Bench.BenchScene.Build(_volume);
        _pal = VoxelKit.Bench.BenchScene.CreatePalette();
    }

    public override void _Process(double delta)
    {
        if (_wait > 0) { _wait--; return; }
        switch (_step++)
        {
            case 0: _wait = 10; break;
            case 1:
                _empty = Capture();
                _world.Load(_volume, _pal, VoxelKit.Bench.BenchScene.VoxelSize);
                break;
            case 2:
                if (!_world.IsLoaded) { _step--; return; }
                _wait = 60;
                break;
            case 3:
                _visible = Capture();
                if (Same(_visible, _empty)) _failures.Add("visible world renders nothing");
                _world.Visible = false;
                _wait = 5;
                break;
            case 4:
                Expect("Visible = false", _empty);
                _world.Visible = true;
                _parent.Visible = false;
                _wait = 5;
                break;
            case 5:
                Expect("parent Visible = false", _empty);
                _parent.Visible = true;
                _wait = 5;
                break;
            case 6:
                Expect("parent shown again", _visible);
                _world.Layers = 2; // the camera's cull mask is 1
                _wait = 5;
                break;
            case 7:
                Expect("Layers = 2", _empty);
                _world.Layers = 1;
                _wait = 5;
                break;
            case 8:
                Expect("Layers = 1 again", _visible);
                _world.Visible = false;
                _world.Load(_volume, _pal, VoxelKit.Bench.BenchScene.VoxelSize); // a new pass while hidden
                break;
            case 9:
                if (!_world.IsLoaded) { _step--; return; }
                _wait = 60;
                break;
            case 10:
                Expect("loaded while hidden", _empty);
                _world.Visible = true;
                _wait = 5;
                break;
            case 11:
                Expect("shown after loading hidden", _visible);
                GD.Print(_failures.Count == 0 ? "VIS | PASS" : "VIS | FAIL " + string.Join("; ", _failures));
                GetTree().Quit(_failures.Count == 0 ? 0 : 1);
                break;
        }
    }

    private void Expect(string what, byte[]? reference)
    {
        if (!Same(Capture(), reference)) _failures.Add(what);
    }

    private byte[] Capture() => GetViewport().GetTexture().GetImage().GetData();

    private static bool Same(byte[]? a, byte[]? b) => a != null && b != null && a.AsSpan().SequenceEqual(b);
}
