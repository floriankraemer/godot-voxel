using Godot;

namespace VoxelKit.Engine;

/// <summary>
/// Internal helper of <see cref="ChunkRenderer"/>: a user material (<c>VoxelWorld.MaterialOverride</c>) drawn instead of the stock
/// materials. A <see cref="ShaderMaterial"/> is never touched: the renderer makes one server material per shader-AO page (or one
/// in the other modes) from its shader, mirrors the user's parameters into them every frame (changes are detected, unchanged
/// values cost nothing on the server) and fills in the uniforms VoxelKit owns (<c>ao_occupancy</c>, <c>voxel_palette</c>,
/// <c>voxel_size</c>, <c>voxel_axis_normal</c>) where the shader declares them. Any other material (<c>StandardMaterial3D</c>, ...) is
/// used as it is. The instance uniform <c>region_layer</c> is set on every instance by the renderer, so it needs no handling here.
/// </summary>
internal sealed class ChunkMaterialOverride : IDisposable
{
    public static readonly StringName Occupancy = "ao_occupancy", Palette = "voxel_palette", VoxelSize = "voxel_size", AxisNormal = "voxel_axis_normal";

    public readonly Material Source;
    private readonly ShaderMaterial? _sm;
    private readonly Shader? _shader;
    private StringName[] _mirror = [];
    private Variant[] _last = [];
    private readonly Dictionary<int, Rid> _derived = new();

    /// <summary>The shader declares the uniform VoxelKit fills in for shader-AO worlds.</summary>
    public readonly bool HasOccupancy, HasPalette;

    public ChunkMaterialOverride(Material source)
    {
        Source = source;
        _sm = source as ShaderMaterial;
        _shader = _sm?.Shader;
        if (_sm == null || _shader == null) return;
        var names = new List<StringName>();
        foreach (var d in _shader.GetShaderUniformList())
        {
            string n = d.AsGodotDictionary()["name"].AsString();
            if (n == Occupancy) HasOccupancy = true;
            else if (n == Palette) HasPalette = true;
            else if (n == VoxelSize || n == AxisNormal) { }
            else names.Add(n);
        }
        _mirror = names.ToArray();
        _last = new Variant[_mirror.Length];
    }

    /// <summary>True when the material is a shader material with a shader (so the server materials are derived from it).</summary>
    public bool IsDerived => _sm != null && _shader != null;

    /// <summary>Whether the source is still usable (not freed, same shader as when this was made).</summary>
    public bool IsCurrent => GodotObject.IsInstanceValid(Source) && (_sm == null || (GodotObject.IsInstanceValid(_sm) && _sm.Shader == _shader));

    /// <summary>The server material to draw slot <paramref name="slot"/> (the shader-AO page; 0 otherwise) with.
    /// <paramref name="configure"/> sets the VoxelKit-owned uniforms on a newly derived material.</summary>
    public Rid Get(int slot, Action<Rid> configure)
    {
        if (!IsDerived) return Source.GetRid();
        if (_derived.TryGetValue(slot, out var rid)) return rid;
        rid = RenderingServer.MaterialCreate();
        RenderingServer.MaterialSetShader(rid, _shader!.GetRid());
        for (int i = 0; i < _mirror.Length; i++)
        {
            _last[i] = _sm!.GetShaderParameter(_mirror[i]);
            if (_last[i].VariantType != Variant.Type.Nil) RenderingServer.MaterialSetParam(rid, _mirror[i], _last[i]);
        }
        RenderingServer.MaterialSetRenderPriority(rid, _sm!.RenderPriority);
        if (_sm.NextPass != null) RenderingServer.MaterialSetNextPass(rid, _sm.NextPass.GetRid());
        configure(rid);
        _derived[slot] = rid;
        return rid;
    }

    /// <summary>Sets a VoxelKit-owned uniform on the derived material of a slot, if there is one.</summary>
    public void SetParam(int slot, StringName name, Variant value)
    {
        if (_derived.TryGetValue(slot, out var rid)) RenderingServer.MaterialSetParam(rid, name, value);
    }

    /// <summary>Copies parameters of the user's material that changed since the last call to the derived materials.</summary>
    public void Sync()
    {
        if (_derived.Count == 0 || _sm == null) return;
        for (int i = 0; i < _mirror.Length; i++)
        {
            var v = _sm.GetShaderParameter(_mirror[i]);
            if (Same(v, _last[i])) continue;
            _last[i] = v;
            foreach (var rid in _derived.Values) RenderingServer.MaterialSetParam(rid, _mirror[i], v);
        }
    }

    private static bool Same(Variant a, Variant b)
    {
        if (a.VariantType != b.VariantType) return false;
        if (a.VariantType == Variant.Type.Object) return a.AsGodotObject() == b.AsGodotObject();
        return a.Equals(b);
    }

    public void Dispose()
    {
        foreach (var rid in _derived.Values) if (rid.IsValid) RenderingServer.FreeRid(rid);
        _derived.Clear();
    }
}
