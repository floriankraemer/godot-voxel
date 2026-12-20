using System.Diagnostics;
using Godot;
using VoxelKit;
using VoxelKit.Engine;

namespace VoxelKitDemo;

/// <summary>
/// Equivalence and cost check of <see cref="VoxelSurfaceEncoder"/> (<c>--encodertest</c> of the perf scene). Meshes boxes of the
/// bench scene with <c>GreedyMesher.Build</c>, builds the surface with <c>Conversions.FillMesh</c> and with
/// <c>Encode</c> + <c>AddTo</c> (Rid direct, Rid before calibration = array fallback, ArrayMesh target, encodes running
/// concurrently on worker threads) and compares the arrays the engine reports for each, and the bounds.
/// Prints <c>ENC | PASS</c> or <c>ENC | FAIL ...</c> and the timings, and quits.
/// </summary>
public partial class EncoderTest : Node
{
    private static readonly Int3[][] Boxes =
    [
        [new Int3(0, 0, 0), new Int3(32, 32, 32)],
        [new Int3(64, 0, 96), new Int3(40, 64, 24)],
        [new Int3(160, 0, 160), new Int3(32, 32, 32)],
        [new Int3(0, 0, 0), new Int3(384, 128, 384)],   // the whole scene: 32-bit indices
    ];

    public override void _Ready() => CallDeferred(nameof(Run));

    private void Run()
    {
        var fails = new List<string>();
        var vol = VoxelKit.Bench.BenchScene.CreateVolume();
        VoxelKit.Bench.BenchScene.Build(vol);
        var pal = VoxelKit.Bench.BenchScene.CreatePalette();
        float vs = VoxelKit.Bench.BenchScene.VoxelSize;
        var datas = new List<MeshData>();
        foreach (var b in Boxes)
        {
            var md = new MeshData();
            GreedyMesher.Build(vol, b[0], b[1], pal, vs, md, false);
            datas.Add(md);
        }
        var off = new Vector3(1.25f, -3.5f, 7.125f);
        GD.Print($"ENC | meshes: {string.Join(", ", datas.Select(d => d.VertexCount + "v"))}");

        // 1. before calibration, on a worker: array fallback, still correct
        Debug.Assert(!VoxelSurfaceEncoder.DirectAvailable);
        var early = Task.Run(() => VoxelSurfaceEncoder.Encode(datas[0], off, vs)).Result;
        if (early.IsDirect) fails.Add("encode before Initialize produced direct data");
        var rid0 = RenderingServer.MeshCreate();
        early.AddTo(rid0);
        Check(fails, "fallback(before init)", Reference(datas[0], off, vs), RidArrays(rid0), RidAabb(rid0));
        RenderingServer.FreeRid(rid0);

        bool direct = VoxelSurfaceEncoder.Initialize();
        GD.Print($"ENC | direct encoding available: {direct}");
        if (!direct) fails.Add("direct encoding not available");

        // 2. every box, three routes, encodes run concurrently on workers
        var tasks = new List<Task<(EncodedSurface rid, EncodedSurface arr)>>();
        for (int round = 0; round < 3; round++)
            foreach (var d in datas)
            {
                var dd = d;
                tasks.Add(Task.Run(() => (VoxelSurfaceEncoder.Encode(dd, off, vs, SurfaceTarget.Rid), VoxelSurfaceEncoder.Encode(dd, off, vs, SurfaceTarget.ArrayMesh))));
            }
        Task.WaitAll(tasks.ToArray());
        for (int t = 0; t < tasks.Count; t++)
        {
            var d = datas[t % datas.Count];
            var (er, ea) = tasks[t].Result;
            if (direct && !er.IsDirect) fails.Add($"box {t % datas.Count}: not direct");
            var reference = Reference(d, off, vs);
            var rid = RenderingServer.MeshCreate();
            er.AddTo(rid, Conversions.SharedMaterial.GetRid());
            Check(fails, $"box {t % datas.Count} rid", reference, RidArrays(rid), RidAabb(rid));
            RenderingServer.FreeRid(rid);
            var am = new ArrayMesh();
            ea.FillMesh(am);
            Check(fails, $"box {t % datas.Count} arraymesh", reference, am.SurfaceGetArrays(0), am.GetAabb());
            if (am.SurfaceGetMaterial(0) != Conversions.SharedMaterial) fails.Add("material not the shared one");
            // reuse
            var again = VoxelSurfaceEncoder.Encode(d, off, vs, SurfaceTarget.Rid, er);
            var rid2 = RenderingServer.MeshCreate();
            again.AddTo(rid2);
            Check(fails, $"box {t % datas.Count} reuse", reference, RidArrays(rid2), RidAabb(rid2));
            RenderingServer.FreeRid(rid2);
        }
        // empty
        var empty = VoxelSurfaceEncoder.Encode(new MeshData(), off, vs);
        var ridE = RenderingServer.MeshCreate();
        empty.AddTo(ridE);
        if (!empty.IsEmpty || RenderingServer.MeshGetSurfaceCount(ridE) != 0) fails.Add("empty data added a surface");
        RenderingServer.FreeRid(ridE);
        try { VoxelSurfaceEncoder.Encode(datas[0], off, vs).AddTo(new ArrayMesh()); fails.Add("direct AddTo(ArrayMesh) did not throw"); } catch (InvalidOperationException) { }

        // 3. timings on the large box
        var big = datas[3];
        int n = big.VertexCount;
        const int reps = 8;
        var sw = new Stopwatch();
        var mesh = new ArrayMesh();
        Conversions.FillMesh(mesh, big, off, vs); // warm
        sw.Restart();
        for (int i = 0; i < reps; i++) Conversions.FillMesh(mesh, big, off, vs);
        double fill = sw.Elapsed.TotalMilliseconds / reps;
        var e1 = VoxelSurfaceEncoder.Encode(big, off, vs);
        sw.Restart();
        for (int i = 0; i < reps; i++) e1 = VoxelSurfaceEncoder.Encode(big, off, vs, SurfaceTarget.Rid, e1);
        double encRid = sw.Elapsed.TotalMilliseconds / reps;
        var e2 = VoxelSurfaceEncoder.Encode(big, off, vs, SurfaceTarget.ArrayMesh);
        sw.Restart();
        for (int i = 0; i < reps; i++) e2 = VoxelSurfaceEncoder.Encode(big, off, vs, SurfaceTarget.ArrayMesh, e2);
        double encArr = sw.Elapsed.TotalMilliseconds / reps;
        var r = RenderingServer.MeshCreate();
        e1.AddTo(r); RenderingServer.MeshClear(r);
        sw.Restart();
        for (int i = 0; i < reps; i++) { e1.AddTo(r); RenderingServer.MeshClear(r); }
        double addRid = sw.Elapsed.TotalMilliseconds / reps;
        sw.Restart();
        for (int i = 0; i < reps; i++) e2.FillMesh(mesh);
        double addArr = sw.Elapsed.TotalMilliseconds / reps;
        RenderingServer.FreeRid(r);
        double ns(double ms) => ms * 1e6 / n;
        GD.Print($"ENC | timing over {n} vertices ({reps} reps): main FillMesh {ns(fill):F1} ns/v | main AddTo(Rid) {ns(addRid):F1} ns/v | main AddTo(ArrayMesh) {ns(addArr):F1} ns/v | worker Encode(Rid) {ns(encRid):F1} ns/v | worker Encode(ArrayMesh) {ns(encArr):F1} ns/v");

        foreach (var f in fails) GD.Print("ENC | FAIL " + f);
        GD.Print(fails.Count == 0 ? "ENC | PASS" : $"ENC | FAIL {fails.Count} problems");
        GetTree().Quit(fails.Count == 0 ? 0 : 1);
    }

    private static Godot.Collections.Array Reference(MeshData d, Vector3 off, float vs)
    {
        var m = new ArrayMesh();
        Conversions.FillMesh(m, d, off, vs);
        _refAabb = m.GetAabb();
        return m.SurfaceGetArrays(0);
    }
    private static Aabb _refAabb;
    private static float MaxAbs(Vector3 v) => Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z)));

    private static Godot.Collections.Array RidArrays(Rid r) => RenderingServer.MeshSurfaceGetArrays(r, 0);
    private static Aabb RidAabb(Rid r) => RenderingServer.MeshGetSurface(r, 0)["aabb"].AsAabb();

    private static void Check(List<string> fails, string what, Godot.Collections.Array reference, Godot.Collections.Array got, Aabb aabb)
    {
        int before = fails.Count;
        for (int k = 0; k < (int)Mesh.ArrayType.Max; k++)
        {
            var a = reference[k]; var b = got[k];
            if (k is not ((int)Mesh.ArrayType.Vertex or (int)Mesh.ArrayType.Normal or (int)Mesh.ArrayType.Color or (int)Mesh.ArrayType.TexUV or (int)Mesh.ArrayType.TexUV2 or (int)Mesh.ArrayType.Index)) continue;
            bool same = k switch
            {
                (int)Mesh.ArrayType.Vertex or (int)Mesh.ArrayType.Normal => a.AsVector3Array().AsSpan().SequenceEqual(b.AsVector3Array()),
                (int)Mesh.ArrayType.Color => a.AsColorArray().AsSpan().SequenceEqual(b.AsColorArray()),
                (int)Mesh.ArrayType.TexUV or (int)Mesh.ArrayType.TexUV2 => a.AsVector2Array().AsSpan().SequenceEqual(b.AsVector2Array()),
                (int)Mesh.ArrayType.Index => a.AsInt32Array().AsSpan().SequenceEqual(b.AsInt32Array()),
                _ => true,
            };
            if (!same) fails.Add($"{what}: array {k} differs");
        }
        // bounds: exact is wanted; report the difference
        var s = _refAabb;
        if (s.Position != aabb.Position || s.Size != aabb.Size)
        {
            float diff = Math.Max(MaxAbs(s.Position - aabb.Position), MaxAbs(s.Size - aabb.Size));
            if (diff > 1e-4f) fails.Add($"{what}: aabb {s} vs {aabb}");
            else GD.Print($"ENC | note {what}: aabb differs by {diff}");
        }
        if (fails.Count == before) GD.Print($"ENC | ok {what}");
    }
}
