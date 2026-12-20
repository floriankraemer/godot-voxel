using System.Globalization;
using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// LOD seam crack test (<c>--scene=seams</c> of the perf scene, see docs/streaming.md "Seams"): a <see cref="VoxelTerrain"/> over a
/// steep, high amplitude heightmap, rendered against a pure magenta background without fog. The camera stands still and turns
/// through 8 yaws x 4 pitch/height poses so that every level border is seen at grazing angles and from below the horizon.
/// Heightmap terrain has no overhangs, so in every pixel column everything below the first run of 4 terrain pixels must be terrain:
/// a magenta pixel there is a crack (seen through the surface). Connected groups of such pixels are counted; groups of 1-2 pixels
/// are reported separately as sparkles (T-junction rounding along quad edges, not seams). User args: --seed=N, --seams=0|1 (default 1),
/// --screenshot=path (saves the worst poses as path.seamN.png), --sparkle=N (largest group still counted as sparkle, default 2).
/// </summary>
public partial class SeamTest : Node3D
{
    private VoxelTerrain _terrain = null!;
    private Camera3D _cam = null!;
    private HeightmapGenerator _gen = null!;
    private string? _shot;
    private bool _seams = true, _closed = true, _adaptive;
    private int _sparkleMax = 2;
    private float _flySpeed;
    private bool _flying;
    private float _flyT;
    private readonly List<int> _fly = new();
    private int _frame, _pose, _wait;
    private bool _loaded;
    private Vector3 _origin;
    private int _settleFrames;
    private readonly List<(string Name, int Cracks, int Groups, int Sparkles)> _res = new();
    private readonly List<(int Cracks, string Name, Image Img)> _worst = new();
    private static readonly (float Height, float Pitch)[] Rigs = { (2f, -2f), (2f, -20f), (30f, -30f), (80f, -45f) };

    public override void _Ready()
    {
        foreach (var a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--screenshot=")) _shot = a[13..];
            else if (a.StartsWith("--seams=")) _seams = a[8..] != "0";
            else if (a.StartsWith("--closed=")) _closed = a[9..] != "0";
            else if (a.StartsWith("--adaptive=")) _adaptive = a[11..] != "0";
            else if (a.StartsWith("--fly=")) _flySpeed = float.Parse(a[6..], CultureInfo.InvariantCulture);
            else if (a.StartsWith("--sparkle=")) _sparkleMax = int.Parse(a[10..], CultureInfo.InvariantCulture);
        }
        _gen = CreateGenerator();
        _terrain = new VoxelTerrain { Name = "VoxelTerrain", ShaderAo = true, LodSeams = _seams, ClosedChunks = _closed, AdaptiveDetail = _adaptive };
        AddChild(_terrain);
        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-45, -35, 0), ShadowEnabled = true, DirectionalShadowMaxDistance = 150f });
        AddChild(new WorldEnvironment
        {
            Environment = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Color,
                BackgroundColor = new Color(1f, 0f, 1f),
                AmbientLightSource = Godot.Environment.AmbientSource.Color,
                AmbientLightColor = new Color(0.8f, 0.85f, 1f),
                AmbientLightEnergy = 0.6f,
            },
        });
        _origin = new Vector3(0, TerrainWorld.GroundY(_gen, 0, 0), 0);
        _cam = new Camera3D { Position = _origin + Vector3.Up * 2f, Near = 0.2f, Far = 12000f };
        AddChild(_cam);
        _terrain.InitialDetailLoaded += () => _loaded = true;
        _terrain.Start(_gen, TerrainWorld.CreatePalette(), TerrainWorld.VoxelSize);
        GD.Print($"SEAM | start: steep terrain, magenta background, {8 * Rigs.Length} poses");
    }

    /// <summary>Steep: +-120 m over a 160 m wavelength with detail down to a metre; cliffs and thin ridges at every scale.</summary>
    public static HeightmapGenerator CreateGenerator() => new()
    {
        BaseHeight = 1500f,
        Amplitude = 1500f,
        Frequency = 1f / 2000f,
        Octaves = 8,
    };

    public override void _Process(double delta)
    {
        _frame++;
        if (!_loaded) { if (_frame > 60 * 120) { GD.Print("SEAM | initial detail not reached"); GetTree().Quit(); } return; }
        if (_flying) { Fly((float)delta); return; }
        if (_terrain.PendingChunks > 0 || _terrain.Residency is { Settled: false }) { _settleFrames = 0; return; }
        if (++_settleFrames < 20) return;
        if (_pose == 0 && _wait == 0) { ReportMesh(); CheckBalance(); }
        if (_pose >= 8 * Rigs.Length)
        {
            if (_flySpeed > 0) { _flying = true; _cam.Position = _origin + Vector3.Up * 2f; _cam.Rotation = new Vector3(Mathf.DegToRad(-12f), 0, 0); return; }
            Finish();
            return;
        }
        if (_wait == 0)
        {
            int yawI = _pose % 8, rigI = _pose / 8;
            var (h, pitch) = Rigs[rigI];
            _cam.Position = new Vector3(_origin.X, _origin.Y + h, _origin.Z);
            _cam.Rotation = new Vector3(Mathf.DegToRad(pitch), Mathf.DegToRad(yawI * 45f), 0);
            _wait = 3;
            return;
        }
        if (--_wait > 0) return;
        Capture();
        _pose++;
    }

    /// <summary>2:1 balance: any two face-adjacent displayed chunks differ by at most one level.</summary>
    private void CheckBalance()
    {
        var rm = _terrain.Residency!;
        var shown = new HashSet<(int, Int3)>();
        rm.ForEachDisplayed((lod, c) => shown.Add((lod, c)));
        int levels = _terrain.Levels, bad = 0, checkedFaces = 0;
        foreach (var (lod, c) in shown)
        {
            for (int i = 0; i < 6; i++)
            {
                int sgn = (i & 1) == 0 ? 1 : -1;
                // lod-0 voxel position just across the face, at the chunk's face centre
                long size = 32L << lod;
                long cx = ((long)c.X * size) + size / 2, cy = ((long)c.Y * size) + size / 2, cz = ((long)c.Z * size) + size / 2;
                long off = size / 2 + 1;
                if (i >> 1 == 0) cx += sgn * off; else if (i >> 1 == 1) cy += sgn * off; else cz += sgn * off;
                for (int m = 0; m < levels; m++)
                {
                    if (!shown.Contains((m, ClipmapLayout.ChunkOfVoxel(cx, cy, cz, m)))) continue;
                    checkedFaces++;
                    if (Math.Abs(m - lod) > 1) bad++;
                    break;
                }
            }
        }
        GD.Print($"SEAM | balance 2:1: {checkedFaces} face probes, {bad} violations");
    }

    private bool _meshReported;
    private void ReportMesh()
    {
        if (_meshReported) return;
        _meshReported = true;
        var st = _terrain.GetStreamStats()!;
        GD.Print($"SEAM | meshed: displayed {string.Join("/", st.Displayed)} total {st.Displayed.Sum()} chunks; renderer chunks/regions {_terrain.RenderCounts}");
    }

    private static bool IsMagenta(byte[] d, int i) => d[i] > 240 && d[i + 1] < 16 && d[i + 2] > 240;

    private long _prims, _calls;

    /// <summary>--fly=speed: fly 20 s straight along +x at that speed (m/s), 2 m above the ground, counting cracks in every 5th frame
    /// (transient cracks while the chunks next to a moved level border wait for their new mesh).</summary>
    private void Fly(float dt)
    {
        _flyT += dt;
        _frame++;
        var p = _cam.Position;
        p.X += _flySpeed * dt;
        p.Y = TerrainWorld.GroundY(_gen, p.X, p.Z) + 2f;
        _cam.Position = p;
        if (_frame % 5 == 0) Capture();
        if (_flyT >= 20f)
        {
            _fly.Sort();
            int bad = _fly.Count(c => c > 0);
            GD.Print($"SEAM | flight {_flySpeed} m/s: {_fly.Count} frames analysed, {bad} with cracks, crack px avg {_fly.Average():0.0} p99 {_fly[(int)(_fly.Count * 0.99)]} max {_fly[^1]}");
            if (_terrain.Residency is { } rm) GD.Print($"SEAM | flight meshes accepted {rm.GetStats().MeshesAccepted}, border remeshes {rm.SeamMaskChanges}");
            Finish();
        }
    }

    private void Capture()
    {
        _prims += (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalPrimitivesInFrame);
        _calls += (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalDrawCallsInFrame);
        var img = GetViewport().GetTexture().GetImage();
        if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
        int w = img.GetWidth(), h = img.GetHeight();
        var d = img.GetData();
        var crack = new bool[w * h];
        for (int x = 0; x < w; x++)
        {
            int top = -1;      // first row of a terrain run of 4 pixels (a lone pixel on the silhouette is no ceiling)
            for (int y = 0; y + 3 < h; y++)
            {
                if (IsMagenta(d, (y * w + x) * 4) || IsMagenta(d, ((y + 1) * w + x) * 4) || IsMagenta(d, ((y + 2) * w + x) * 4) || IsMagenta(d, ((y + 3) * w + x) * 4)) continue;
                top = y; break;
            }
            if (top < 0) continue;
            for (int y = top + 1; y < h; y++) if (IsMagenta(d, (y * w + x) * 4)) crack[y * w + x] = true;
        }
        // connected groups (4-neighbourhood)
        int cracks = 0, groups = 0, sparkles = 0;
        var stack = new Stack<int>();
        var seen = new bool[w * h];
        for (int i = 0; i < crack.Length; i++)
        {
            if (!crack[i] || seen[i]) continue;
            int size = 0;
            stack.Push(i); seen[i] = true;
            while (stack.Count > 0)
            {
                int p = stack.Pop(); size++;
                int px = p % w, py = p / w;
                if (px > 0 && crack[p - 1] && !seen[p - 1]) { seen[p - 1] = true; stack.Push(p - 1); }
                if (px < w - 1 && crack[p + 1] && !seen[p + 1]) { seen[p + 1] = true; stack.Push(p + 1); }
                if (py > 0 && crack[p - w] && !seen[p - w]) { seen[p - w] = true; stack.Push(p - w); }
                if (py < h - 1 && crack[p + w] && !seen[p + w]) { seen[p + w] = true; stack.Push(p + w); }
            }
            if (size <= _sparkleMax) sparkles += size; else { cracks += size; groups++; }
        }
        if (_flying) { _fly.Add(cracks); return; }
        var (rh, rp) = Rigs[_pose / 8];
        string name = $"yaw{(_pose % 8) * 45}_h{rh:0}_p{rp:0}";
        _res.Add((name, cracks, groups, sparkles));
        GD.Print($"SEAM | pose {name}: crack px {cracks} in {groups} groups, sparkle px {sparkles}");
        if (_shot != null)
        {
            // saved copy: crack pixels in cyan, grown by 2 px so they show
            for (int i = 0; i < crack.Length; i++)
            {
                if (!crack[i]) continue;
                for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++)
                {
                    int px = i % w + dx, py = i / w + dy;
                    if (px >= 0 && px < w && py >= 0 && py < h && !crack[py * w + px]) img.SetPixel(px, py, new Color(0f, 1f, 1f));
                }
            }
            _worst.Add((cracks, name, img));
            _worst.Sort((a, b) => b.Cracks.CompareTo(a.Cracks));
            if (_worst.Count > 4) _worst.RemoveAt(4);
        }
    }

    private void Finish()
    {
        int total = _res.Sum(r => r.Cracks), groups = _res.Sum(r => r.Groups), sp = _res.Sum(r => r.Sparkles);
        int bad = _res.Count(r => r.Cracks > 0);
        GD.Print($"SEAM | TOTAL crack px {total} in {groups} groups over {bad}/{_res.Count} poses; sparkle px {sp}");
        GD.Print($"SEAM | rendered primitives over all poses {_prims} (incl. shadow passes), draw calls {_calls}");
        if (_terrain.Residency is { } rm) GD.Print($"SEAM | meshes accepted {rm.GetStats().MeshesAccepted}");
        if (_shot != null)
            for (int i = 0; i < _worst.Count; i++) { _worst[i].Img.SavePng($"{_shot}.seam{i}.png"); GD.Print($"SEAM | screenshot seam{i} = {_worst[i].Name} ({_worst[i].Cracks} px)"); }
        _terrain.Stop();
        GetTree().Quit();
    }
}
