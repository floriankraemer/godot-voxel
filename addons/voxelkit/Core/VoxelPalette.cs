namespace VoxelKit;

/// <summary>
/// Up to 255 materials addressed by a byte id. Id 0 is reserved for "empty" and always returns the default material
/// (<see cref="MatClass.Empty"/>, hardness 0).
/// Threading: fill the palette once on one thread before it is handed to a mesher, scheduler or world; after that it is
/// read-only and may be read from any thread.
/// </summary>
public sealed class VoxelPalette
{
    private readonly VoxelMaterial[] _materials = new VoxelMaterial[256];
    private int _count = 1;

    /// <summary>Highest id in use plus one (so ids 1 to Count - 1 may be defined). 1 for a new palette.</summary>
    public int Count => _count;

    /// <summary>Appends a material and returns its id (the first call returns 1). Throws when all 255 ids are used.</summary>
    public byte Add(VoxelMaterial m)
    {
        if (_count >= 256) throw new InvalidOperationException("VoxelPalette is full (255 materials).");
        _materials[_count] = m;
        return (byte)_count++;
    }

    /// <summary>Defines or replaces the material at a given id (1 to 255). Used when ids are named constants.</summary>
    public void Set(byte id, VoxelMaterial m)
    {
        if (id == 0) throw new ArgumentOutOfRangeException(nameof(id), "Material id 0 is reserved for empty.");
        _materials[id] = m;
        if (id >= _count) _count = id + 1;
    }

    /// <summary>The material for an id. Undefined ids return the default material.</summary>
    public ref readonly VoxelMaterial this[byte id] => ref _materials[id];

    /// <summary>All 256 slots, indexed by id.</summary>
    public ReadOnlySpan<VoxelMaterial> Materials => _materials;

    /// <summary>
    /// The one destruction rule: a voxel with this id is removed by an edit of the given power when it is not empty,
    /// its hardness is not 255, and <paramref name="power"/> is at least its hardness.
    /// </summary>
    public bool CanCarve(byte id, byte power)
    {
        if (id == 0) return false;
        byte hardness = _materials[id].Hardness;
        return hardness != Constants.Indestructible && power >= hardness;
    }
}
