using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// Per-chunk visibility and material override check for <see cref="VoxelWorld"/> (<c>--chunkvistest</c> of the perf scene).
/// Captures the viewport in each state and compares bytes. Prints <c>VIS | PASS ...</c> / <c>VIS | FAIL ...</c> lines and quits.
/// </summary>
public partial class ChunkVisTest : Node3D
{
    private const float Vs = VoxelKit.Bench.BenchScene.VoxelSize;
    private static readonly Int3 BoxMin = new(160, 0, 160), BoxMax = new(223, 127, 223); // chunks 5..6 in x and z, every y
    private readonly List<string> _failures = new();
    private readonly VoxelPalette _pal = VoxelKit.Bench.BenchScene.CreatePalette();
    private Node3D _parent = null!;
    private int _checks;

    public override void _Ready()
    {
        AddChild(new DirectionalLight3D { RotationDegrees = new Vector3(-55, -35, 0), ShadowEnabled = true });
        AddChild(new WorldEnvironment { Environment = new Godot.Environment { BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(0.55f, 0.7f, 0.9f) } });
        var cam = new Camera3D { Position = new Vector3(15, 14, 15), Far = 200f, CullMask = 1 };
        AddChild(cam);
        cam.LookAt(new Vector3(15.01f, 3, 15.01f));
        _parent = new Node3D();
        AddChild(_parent);
        _ = Run();
    }

    private async Task Run()
    {
        try { await Tests(); }
        catch (Exception e) { _failures.Add("exception " + e); }
        GD.Print(_failures.Count == 0 ? $"VIS | PASS chunkvis+override ({_checks} checks)" : "VIS | FAIL " + string.Join("; ", _failures));
        GetTree().Quit(_failures.Count == 0 ? 0 : 1);
    }

    private async Task Frames(int n) { for (int i = 0; i < n; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); }

    private static VoxelVolume NewVolume(bool clearBox = false)
    {
        var v = VoxelKit.Bench.BenchScene.CreateVolume();
        VoxelKit.Bench.BenchScene.Build(v);
        if (clearBox) v.FillBox(BoxMin, new Int3(BoxMax.X + 1, BoxMax.Y + 1, BoxMax.Z + 1), 0);
        return v;
    }

    private async Task<VoxelWorld> NewWorld(VoxelVolume vol, Action<VoxelWorld>? setup = null)
    {
        var w = new VoxelWorld();
        setup?.Invoke(w);
        _parent.AddChild(w);
        w.Load(vol, _pal, Vs);
        while (!w.IsLoaded) await Frames(1);
        await Frames(60);
        return w;
    }

    private async Task<byte[]> Shot(int wait = 5) { await Frames(wait); return GetViewport().GetTexture().GetImage().GetData(); }
    private static bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);
    private static int Diff(byte[] a, byte[] b) { int n = 0; for (int i = 0; i + 3 < a.Length; i += 4) if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2]) n++; return n; }
    private void Ok(bool cond, string what) { _checks++; if (!cond) _failures.Add(what); }
    private async Task Free(VoxelWorld w) { w.QueueFree(); await Frames(3); }

    private async Task Tests()
    {
        await Frames(10);
        var empty = await Shot();

        // ---------------- chunk visibility
        var world = await NewWorld(NewVolume());
        var vis = await Shot();
        Ok(!Same(vis, empty), "visible world renders nothing");

        world.SetVisibleBox(BoxMin, BoxMax, false);
        var hid = await Shot();
        int dHid = Diff(hid, vis);
        Ok(dHid > 500, $"hiding the box changes nothing visible ({dHid} px)");
        Ok(world.HiddenChunkCount == 16, $"hidden chunk count {world.HiddenChunkCount} != 16");
        Ok(!world.IsChunkVisible(new Int3(5, 1, 5)) && world.IsChunkVisible(new Int3(4, 1, 4)), "IsChunkVisible");

        world.ShowAllChunks();
        Ok(Same(await Shot(), vis), "ShowAllChunks does not restore the picture byte for byte");
        world.SetVisibleBox(BoxMin, BoxMax, false);
        world.SetVisibleBox(BoxMin, BoxMax, true);
        Ok(Same(await Shot(), vis), "SetVisibleBox(true) does not restore the picture");

        // node visibility combines: hidden + node hidden = nothing; node shown = still hidden chunks
        world.SetVisibleBox(BoxMin, BoxMax, false);
        world.Visible = false;
        Ok(Same(await Shot(), empty), "node hidden + chunks hidden draws something");
        world.Visible = true;
        Ok(Same(await Shot(), hid), "node shown again must keep the chunks hidden");

        // Load keeps the state
        world.Load(NewVolume(), _pal, Vs);
        while (!world.IsLoaded) await Frames(1);
        Ok(Same(await Shot(60), hid), "hidden state not kept across Load");
        Ok(world.HiddenChunkCount == 16, "hidden count lost across Load");

        // carve inside hidden chunks (hot chunk path) stays hidden, then merges back hidden
        ChunkRenderer.HotIdleSeconds = 0.3;
        var center = new Vector3(15.36f, 0, 15.36f);
        float top = 0;
        for (float y = 9.9f; y > 0; y -= Vs) if (world.IsSolidAt(new Vector3(center.X, y, center.Z))) { top = y; break; }
        Ok(top > 0, "no solid voxel under the box center");
        world.Carve(new Vector3(center.X, top, center.Z), 0.5f, 200, spawnDebris: false);
        Ok(Same(await Shot(10), hid), "carve inside hidden chunks changed the picture (hot chunk)");
        await Frames(120); // hot chunks merge back (idle 0.3 s)
        Ok(Same(await Shot(), hid), "after the hot chunks merged back a carved hidden chunk shows");
        world.ShowAllChunks();
        var carved = await Shot();
        Ok(!Same(carved, vis) && !Same(carved, hid), "unhiding after the carve shows no carve");
        world.SetVisibleBox(BoxMin, BoxMax, false);
        Ok(Same(await Shot(), hid), "hiding the carved (merged) chunks does not give the hidden picture");
        world.ShowAllChunks();
        world.Carve(new Vector3(center.X, top - 0.3f, center.Z), 0.3f, 200, spawnDebris: false); // hot again
        await Frames(3);
        var carved2 = await Shot();
        world.SetChunkVisible(new Int3(5, 1, 5), false);
        world.SetVisibleBox(BoxMin, BoxMax, false); // hide while hot
        Ok(Same(await Shot(), hid), "hiding hot chunks does not give the hidden picture");
        world.ShowAllChunks();
        Ok(Same(await Shot(), carved2), "unhiding hot chunks does not restore the carved picture");
        ChunkRenderer.HotIdleSeconds = 2.0;

        // reference: the same voxels removed from the volume (approximate: the walls of the hole and AO at its rim differ)
        await Free(world);
        var removed = await NewWorld(NewVolume(clearBox: true));
        var rem = await Shot();
        await Free(removed);
        world = await NewWorld(NewVolume());
        world.SetVisibleBox(BoxMin, BoxMax, false);
        var hid2 = await Shot();
        int dRem = Diff(hid2, rem);
        GD.Print($"VIS | chunkvis: hidden vs visible {dHid} px, hidden vs voxels removed {dRem} px");
        Ok(dRem < dHid / 3, $"hidden picture too far from the removed-voxels picture ({dRem} vs {dHid})");
        await Free(world);

        // with cave culling
        world = await NewWorld(NewVolume(), w => w.OcclusionCulling = true);
        var visC = await Shot();
        world.SetVisibleBox(BoxMin, BoxMax, false);
        var hidC = await Shot();
        Ok(!Same(visC, hidC), "hidden box changes nothing with OcclusionCulling");
        Ok(Same(hidC, hid2), "OcclusionCulling changes the hidden picture");
        world.ShowAllChunks();
        Ok(Same(await Shot(), visC), "OcclusionCulling: unhide does not restore");
        await Free(world);

        // pre-hidden before the first Load
        var pre = new VoxelWorld();
        _parent.AddChild(pre);
        pre.SetVisibleBox(BoxMin, BoxMax, false);
        pre.Load(NewVolume(), _pal, Vs);
        while (!pre.IsLoaded) await Frames(1);
        Ok(Same(await Shot(60), hid2), "chunks hidden before Load are drawn");
        await Free(pre);

        // ---------------- material override
        await OverrideTests("shader AO", w => { }, "res://addons/voxelkit/shaders/voxel_shader_ao_array.gdshader");
        await OverrideTests("baked AO", w => w.ShaderAo = false, "res://addons/voxelkit/shaders/voxel.gdshader");
        await OverrideTests("compact + shader AO", w => w.CompactVertices = true, "res://addons/voxelkit/shaders/voxel_compact_shader_ao_array.gdshader");
        await OverrideTests("compact + baked AO", w => { w.CompactVertices = true; w.ShaderAo = false; }, "res://addons/voxelkit/shaders/voxel_compact.gdshader");
        await TerrainTest();
    }

    private async Task TerrainTest()
    {
        var gen = SeamTest.CreateGenerator();
        var cam = new Camera3D { Near = 0.1f, Far = 12000f, Current = true };
        float gy = TerrainWorld.GroundY(gen, 0, 0);
        AddChild(cam);
        cam.Position = new Vector3(0, gy + 6f, 0);
        cam.LookAt(new Vector3(40f, TerrainWorld.GroundY(gen, 40f, 20f), 20f));
        var t = new VoxelTerrain { Name = "VoxelTerrain" };
        AddChild(t);
        bool loaded = false;
        t.InitialDetailLoaded += () => loaded = true;
        t.Start(gen, TerrainWorld.CreatePalette(), TerrainWorld.VoxelSize);
        for (int f = 0; !loaded && f < 60 * 120; f++) await Frames(1);
        for (int f = 0; (t.PendingChunks > 0 || t.Residency is { Settled: false }) && f < 600; f++) await Frames(1);
        await Frames(60);
        var baseline = await Shot();
        t.MaterialOverride = new ShaderMaterial { Shader = new Shader { Code = "shader_type spatial; render_mode unshaded; void fragment() { ALBEDO = vec3(1.0, 0.0, 0.0); }" } };
        Ok(!Same(await Shot(), baseline), "terrain: red override does not change the picture");
        t.MaterialOverride = null;
        Ok(Same(await Shot(), baseline), "terrain: null does not restore the picture");
        t.MaterialOverride = new ShaderMaterial { Shader = GD.Load<Shader>("res://addons/voxelkit/shaders/voxel_shader_ao_array.gdshader") };
        Ok(Same(await Shot(), baseline), "terrain: the stock shader as override is not identical");
        t.MaterialOverride = null;
        t.QueueFree();
        cam.QueueFree();
        await Frames(3);
        GD.Print("VIS | override terrain done");
    }

    private async Task OverrideTests(string name, Action<VoxelWorld> setup, string stockShader)
    {
        var world = await NewWorld(NewVolume(), setup);
        var baseline = await Shot();
        var red = new ShaderMaterial { Shader = new Shader { Code = "shader_type spatial; render_mode unshaded; void fragment() { ALBEDO = vec3(1.0, 0.0, 0.0); }" } };
        world.MaterialOverride = red;
        var shotRed = await Shot();
        bool redApplies = !name.StartsWith("compact"); // an override without voxel_palette is refused with CompactVertices (warning expected)
        Ok(redApplies ? !Same(shotRed, baseline) : Same(shotRed, baseline), $"{name}: red override " + (redApplies ? "does not change the picture" : "must be refused"));
        world.MaterialOverride = null;
        Ok(Same(await Shot(), baseline), $"{name}: null does not restore the picture");

        var stock = new ShaderMaterial { Shader = GD.Load<Shader>(stockShader) };
        world.MaterialOverride = stock;
        Ok(Same(await Shot(), baseline), $"{name}: the stock shader as override is not identical");
        stock.SetShaderParameter("variation", 0.3f);
        var strong = await Shot();
        Ok(!Same(strong, baseline), $"{name}: a live parameter change does not reach the chunks");
        stock.SetShaderParameter("variation", 0.06f);
        Ok(Same(await Shot(), baseline), $"{name}: parameter reset does not restore");

        // carve under an override: the new/hot instances get the override too
        world.MaterialOverride = red;
        if (redApplies)
        {
            await Shot();
            world.Carve(new Vector3(15.36f, 3.5f, 15.36f), 0.8f, 200, spawnDebris: false);
            var redCarved = await Shot(10);
            world.MaterialOverride = null;
            var plainCarved = await Shot();
            Ok(!Same(redCarved, plainCarved), $"{name}: hot/rebuilt chunks lose the override");
        }
        await Free(world);
        GD.Print($"VIS | override {name} done");
    }
}
