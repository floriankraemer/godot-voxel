using System.Globalization;
using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// LOD rendering check (<c>--lodtest</c> of the perf scene, see docs/rendering.md "LOD rendering internals"): the same
/// 256 x 256 voxel patch of <see cref="HeightmapGenerator"/> terrain is generated at LOD 0, 1, 2 and 3 (cells of 1, 2, 4,
/// 8 voxels), meshed with a <see cref="MeshScheduler"/> and shown side by side, each patch by its own
/// <c>ChunkLodRenderer</c> placed 24 m apart. Without the residency manager and without a node: only the renderer's
/// contract is exercised. User args: --ao=0|1 (shader AO, default 1), --compact=1, --cam=x,y,z,lx,ly,lz, --screenshot=path (writes
/// path.lod.png, then path.hidden.png with SetVisible(false), path.layer.png with a layer mask the camera does not see,
/// path.shown.png after restoring both), --nocast (levels 1+ cast no shadows).
/// </summary>
public partial class LodTest : Node3D
{
    private const float Vs = 0.08f;
    private const int Levels = 4;
    private bool _shaderAo = true, _compact, _noCast;
    private string? _shot;
    private float[]? _camArgs;
    private readonly ChunkLodRenderer?[] _r = new ChunkLodRenderer?[Levels];
    private readonly MeshScheduler?[] _sched = new MeshScheduler?[Levels];
    private readonly int[] _expect = new int[Levels];
    private readonly int[] _got = new int[Levels];
    private int _frame, _step;
    private Camera3D _cam = null!;
    private VoxelPalette _pal = null!;

    public override void _Ready()
    {
        foreach (var a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--ao=")) _shaderAo = a[5..] != "0";
            else if (a == "--compact=1") _compact = true;
            else if (a == "--nocast") _noCast = true;
            else if (a.StartsWith("--screenshot=")) _shot = a[13..];
            else if (a.StartsWith("--cam=")) _camArgs = a[6..].Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        }
        _pal = VoxelKit.Bench.BenchScene.CreatePalette();
        var scenario = GetWorld3D().Scenario;
        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-50, -30, 0), ShadowEnabled = true, DirectionalShadowMaxDistance = 200f });
        AddChild(new WorldEnvironment { Environment = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0.55f, 0.7f, 0.9f), AmbientLightSource = Godot.Environment.AmbientSource.Color, AmbientLightColor = new Color(0.8f, 0.85f, 1f), AmbientLightEnergy = 0.6f } });
        _cam = new Camera3D { Position = new Vector3(44, 26, 62), CullMask = 1, Far = 400f };
        AddChild(_cam);
        if (_camArgs is { Length: 6 }) { _cam.Position = new Vector3(_camArgs[0], _camArgs[1], _camArgs[2]); _cam.LookAt(new Vector3(_camArgs[3], _camArgs[4], _camArgs[5])); }
        else _cam.LookAt(new Vector3(44, 2, 8));

        var gen = new HeightmapGenerator();
        var buf = new byte[VoxelVolume.ChunkVolume];
        for (int n = 0; n < Levels; n++)
        {
            int w = 8 >> n, h = (5 + (1 << n) - 1) >> n;
            var vol = new VoxelVolume(new Int3(w, h, w));
            for (int z = 0; z < w; z++) for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
            {
                gen.Generate(new Int3(x, y, z), n, buf);
                vol.WriteChunk(new Int3(x, y, z), buf);
            }
            var s = new MeshScheduler(vol, _pal, Vs, 2, _shaderAo) { PackRender = true };
            _sched[n] = s;
            var r = new ChunkLodRenderer(scenario, Vs, Levels, _shaderAo, _compact ? _pal : null);
            r.SetWorldTransform(new Transform3D(Basis.Identity, new Vector3(n * 24f, 0, 0)));
            if (_noCast && n > 0) r.SetCastShadowsFrom(1, false);
            _r[n] = r;
            for (int z = 0; z < w; z++) for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { s.Request(new Int3(x, y, z), 0); _expect[n]++; }
        }
    }

    public override void _Process(double delta)
    {
        _frame++;
        if (_step == 0)
        {
            bool all = true;
            for (int n = 0; n < Levels; n++)
            {
                var s = _sched[n]!;
                while (s.TryTakeResult(out var chunk, out var data))
                {
                    _r[n]!.Show(chunk, n, data);
                    s.Return(data);
                    _got[n]++;
                }
                if (s.Pending != 0) all = false;
            }
            if (all) { _step = 1; _frame = 0; }
            return;
        }
        if (_frame < 30) return;
        _frame = 0;
        switch (_step)
        {
            case 1:
                GD.Print($"LOD | shaderAo={_shaderAo} compact={_compact} chunks shown {string.Join("/", _r.Select(r => r!.Count))} regions {string.Join("/", _r.Select(r => r!.RegionCount))}");
                Shot("lod");
                foreach (var r in _r) r!.SetVisible(false);
                break;
            case 2:
                Shot("hidden");
                foreach (var r in _r) { r!.SetVisible(true); r.SetLayerMask(2); }
                break;
            case 3:
                Shot("layer");
                foreach (var r in _r) r!.SetLayerMask(1);
                break;
            case 4:
                Shot("shown");
                foreach (var r in _r) r!.Dispose();
                foreach (var s in _sched) s!.Dispose();
                GetTree().Quit();
                break;
        }
        _step++;
    }

    private void Shot(string tag)
    {
        if (_shot == null) return;
        var img = GetViewport().GetTexture().GetImage();
        img.SavePng($"{_shot}.{tag}.png");
        GD.Print($"LOD | screenshot {tag} {img.GetWidth()}x{img.GetHeight()}");
    }
}
