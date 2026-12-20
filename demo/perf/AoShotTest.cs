using System.Globalization;
using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// Deterministic stills of a <see cref="VoxelTerrain"/> for pixel comparisons (<c>--scene=aoshots</c>, compare with tools/perf/pngdiff.py): the steep seam-test terrain, a still camera
/// teleported through poses at chunk borders (2.56 m grid, level 0 close-ups) and at level borders, each captured after streaming has settled.
/// User args: --out=prefix (writes prefix.poseN.png), --ao=0|1 (shader AO, default 1), --closed=0|1, --seams=0|1.
/// </summary>
public partial class AoShotTest : Node3D
{
    private VoxelTerrain _terrain = null!;
    private Camera3D _cam = null!;
    private HeightmapGenerator _gen = null!;
    private string _out = "aoshot";
    private bool _ao = true, _closed = true, _seams = true;
    private int _pose, _settle, _frame;
    private bool _loaded;
    private (Vector3 Pos, Vector3 Target)[] _poses = [];

    public override void _Ready()
    {
        foreach (var a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--out=")) _out = a[6..];
            else if (a.StartsWith("--ao=")) _ao = a[5..] != "0";
            else if (a.StartsWith("--closed=")) _closed = a[9..] != "0";
            else if (a.StartsWith("--seams=")) _seams = a[8..] != "0";
        }
        _gen = SeamTest.CreateGenerator();
        _terrain = new VoxelTerrain { Name = "VoxelTerrain", ShaderAo = _ao, LodSeams = _seams, ClosedChunks = _closed };
        AddChild(_terrain);
        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-45, -35, 0), ShadowEnabled = true, DirectionalShadowMaxDistance = 150f });
        AddChild(new WorldEnvironment
        {
            Environment = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Color,
                BackgroundColor = new Color(0.55f, 0.7f, 0.9f),
                AmbientLightSource = Godot.Environment.AmbientSource.Color,
                AmbientLightColor = new Color(0.8f, 0.85f, 1f),
                AmbientLightEnergy = 0.6f,
            },
        });
        float G(float x, float z) => TerrainWorld.GroundY(_gen, x, z);
        const float C = 2.56f;
        var list = new List<(Vector3, Vector3)>();
        // close-ups at level-0 chunk borders: 2.5 m from a border point, 1 m above the ground there, looking at the ground on the border
        for (int i = 0; i < 12; i++)
        {
            float bx = C * (i * 3 - 14), bz = C * (7 - i * 2);
            float ang = i * 0.9f;
            float px = bx + MathF.Cos(ang) * 2.5f, pz = bz + MathF.Sin(ang) * 2.5f;
            list.Add((new Vector3(px, G(px, pz) + 1.0f, pz), new Vector3(bx, G(bx, bz), bz)));
        }
        // level borders: from 6 m up, looking at the ground at the edge of level 0 (20.5 m), level 1 (41 m) and level 2 (82 m), several directions
        float[] edges = { 20.48f, 40.96f, 81.92f };
        int k = 0;
        foreach (float e in edges)
            for (int d = 0; d < 3; d++)
            {
                float a = (d * 2.1f + k++) * 0.7f;
                float tx = MathF.Cos(a) * e, tz = MathF.Sin(a) * e;
                list.Add((new Vector3(0, G(0, 0) + 6f, 0), new Vector3(tx, G(tx, tz), tz)));
            }
        _poses = list.ToArray();
        _cam = new Camera3D { Near = 0.1f, Far = 12000f, Position = _poses[0].Pos };
        AddChild(_cam);
        _cam.LookAt(_poses[0].Target);
        _terrain.InitialDetailLoaded += () => _loaded = true;
        _terrain.Start(_gen, TerrainWorld.CreatePalette(), TerrainWorld.VoxelSize);
        GD.Print($"AOSHOT | start: {_poses.Length} poses, shaderAo={_ao} closed={_closed} seams={_seams}");
    }

    public override void _Process(double delta)
    {
        _frame++;
        if (!_loaded) { if (_frame > 60 * 120) { GD.Print("AOSHOT | initial detail not reached"); GetTree().Quit(); } return; }
        if (_terrain.PendingChunks > 0 || _terrain.Residency is { Settled: false }) { _settle = 0; return; }
        if (++_settle < 45) return;
        var img = GetViewport().GetTexture().GetImage();
        img.SavePng($"{_out}.pose{_pose:00}.png");
        _pose++;
        _settle = 0;
        if (_pose >= _poses.Length)
        {
            GD.Print($"AOSHOT | wrote {_pose} stills to {_out}.poseNN.png ({img.GetWidth()}x{img.GetHeight()})");
            _terrain.Stop();
            GetTree().Quit();
            return;
        }
        _cam.Position = _poses[_pose].Pos;
        _cam.LookAt(_poses[_pose].Target);
    }
}
