using System.Numerics;

namespace VoxelKit;

/// <summary>Constants shared by every VoxelKit user.</summary>
public static class Constants
{
    /// <summary>Default edge length of a world voxel in metres. Any size works: pass your own to the APIs that take one.</summary>
    public const float WorldVoxelSize = 0.08f;
    /// <summary>Suggested edge length in metres for small, detailed models (characters, held items, props).</summary>
    public const float CharacterVoxelSize = 0.04f;
    /// <summary>Voxels per chunk edge. Same value as <see cref="VoxelVolume.ChunkSize"/>.</summary>
    public const int ChunkSize = 32;
    /// <summary>Material id of an empty voxel.</summary>
    public const byte EmptyId = 0;
    /// <summary>Hardness value that no edit can remove, whatever its power.</summary>
    public const byte Indestructible = 255;
}

/// <summary>
/// Integer 3D coordinate or size. Used for voxel positions, chunk indices and box extents.
/// Axis convention everywhere in VoxelKit: +X right, +Y up, +Z back (Godot's convention, forward is -Z).
/// </summary>
public readonly record struct Int3(int X, int Y, int Z)
{
    public static readonly Int3 Zero = new(0, 0, 0);
    public static readonly Int3 One = new(1, 1, 1);

    public static Int3 operator +(Int3 a, Int3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Int3 operator -(Int3 a, Int3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Int3 operator *(Int3 a, int s) => new(a.X * s, a.Y * s, a.Z * s);
    public static Int3 operator -(Int3 a) => new(-a.X, -a.Y, -a.Z);

    /// <summary>Component-wise minimum.</summary>
    public static Int3 Min(Int3 a, Int3 b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
    /// <summary>Component-wise maximum.</summary>
    public static Int3 Max(Int3 a, Int3 b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
    /// <summary>Component-wise floor of a float vector (the voxel that contains a point given in voxel units).</summary>
    public static Int3 Floor(Vector3 v) => new((int)MathF.Floor(v.X), (int)MathF.Floor(v.Y), (int)MathF.Floor(v.Z));

    /// <summary>The same values as floats.</summary>
    public Vector3 ToVector3() => new(X, Y, Z);
    /// <summary>X * Y * Z as a long (voxel count of a box of this size).</summary>
    public long Volume => (long)X * Y * Z;

    public override string ToString() => $"({X}, {Y}, {Z})";
}

/// <summary>A principal axis.</summary>
public enum Axis : byte { X, Y, Z }

/// <summary>A horizontal direction. Used by ramps, stairs and other oriented stamps.</summary>
public enum Dir : byte { PosX, NegX, PosZ, NegZ }

/// <summary>
/// Coarse material family. Drives impact sound and particle choice and the anchoring rule of
/// <see cref="Islands"/> (a <see cref="Bedrock"/> voxel anchors everything connected to it).
/// It does not decide destructibility: that is <see cref="VoxelMaterial.Hardness"/>.
/// </summary>
public enum MatClass : byte { Empty, Stone, Concrete, Metal, Wood, Flesh, Bone, Glass, Plant, Bedrock }

/// <summary>
/// One palette entry.
/// </summary>
/// <param name="Rgba">Albedo packed as 0xRRGGBBAA (red in the highest byte). Alpha is unused and should be 0xFF.
/// Build it with <see cref="Pack"/> or from a hex literal: <c>0xB04A32FF</c>.</param>
/// <param name="Roughness">0 (mirror) to 1 (matte).</param>
/// <param name="Metallic">0 or 1 in practice; values between are allowed.</param>
/// <param name="Emission">Glow strength as a multiplier on the albedo colour. 0 = none, 1 = lit sign, 4 and above = bright lamp or molten metal.</param>
/// <param name="Class">Material family, see <see cref="MatClass"/>.</param>
/// <param name="Hardness">Edit resistance. An edit with power p removes the voxel when <c>Hardness != 255 &amp;&amp; p &gt;= Hardness</c>.
/// 255 is indestructible. See <see cref="VoxelPalette.CanCarve"/>.</param>
public readonly record struct VoxelMaterial(uint Rgba, float Roughness, float Metallic, float Emission, MatClass Class, byte Hardness)
{
    public byte R => (byte)(Rgba >> 24);
    public byte G => (byte)(Rgba >> 16);
    public byte B => (byte)(Rgba >> 8);
    public byte A => (byte)Rgba;

    /// <summary>Packs four bytes into the 0xRRGGBBAA layout used by <see cref="Rgba"/>.</summary>
    public static uint Pack(byte r, byte g, byte b, byte a = 255) => ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;
}

/// <summary>
/// Read and write access to a box of voxels. Implemented by <see cref="VoxelGrid"/> (small, dense) and
/// <see cref="VoxelVolume"/> (large, chunked). Stamps, detail passes, edits and the mesher work on this interface.
/// </summary>
public interface IVoxelAccess
{
    /// <summary>Size in voxels. Valid coordinates are 0 to Size - 1 on each axis.</summary>
    Int3 Size { get; }
    /// <summary>Material id at a voxel. Returns 0 (empty) for any coordinate outside the box; never throws.</summary>
    byte Get(int x, int y, int z);
    /// <summary>Writes a material id. A coordinate outside the box is ignored; never throws.
    /// This is a raw write: it does not check hardness. Destruction that respects hardness goes through <see cref="VoxelEdit"/>.</summary>
    void Set(int x, int y, int z, byte id);
}

/// <summary>One voxel taken out by an edit: where it was (target voxel coordinates) and what it was made of.</summary>
public readonly record struct RemovedVoxel(Int3 Pos, byte Material);

/// <summary>
/// Outcome of one carve. A fresh instance is returned by every edit call; the caller may keep it.
/// </summary>
public sealed class EditResult
{
    /// <summary>Upper bound for <see cref="Samples"/>.</summary>
    public const int MaxSamples = 256;

    /// <summary>Number of voxels removed. 0 means nothing changed and <see cref="Min"/>/<see cref="Max"/> are meaningless.</summary>
    public int Removed;
    /// <summary>Inclusive bounds, in the target's voxel coordinates, of every voxel that changed.</summary>
    public Int3 Min, Max;
    /// <summary>A uniform random subset (reservoir sample) of the removed voxels, at most <see cref="MaxSamples"/>, used to spawn crumbs.</summary>
    public List<RemovedVoxel> Samples = new();

    /// <summary>True when at least one voxel was removed.</summary>
    public bool Any => Removed > 0;
}

/// <summary>A connected group of voxels that lost its support and was cut out of a volume.</summary>
public sealed class VoxelIsland
{
    /// <summary>The detached voxels, tightly bounded.</summary>
    public VoxelGrid Grid;
    /// <summary>Volume voxel coordinate of the grid's voxel (0, 0, 0).</summary>
    public Int3 Origin;

    public VoxelIsland(VoxelGrid grid, Int3 origin)
    {
        Grid = grid;
        Origin = origin;
    }
}

/// <summary>
/// Optional addition to <see cref="IVoxelAccess"/> for targets whose valid voxels are not simply 0 to <see cref="IVoxelAccess.Size"/>:
/// the box [<see cref="Min"/>, <see cref="MaxExclusive"/>) is where <see cref="VoxelEdit"/> and <see cref="Stamps"/> read and write
/// (anything outside is clipped). <see cref="VoxelVolume"/> reports (0, 0, 0) to <see cref="IVoxelAccess.Size"/>, so nothing changes
/// for it; <see cref="SparseVolume"/> reports the box of its resident chunks and may have negative coordinates. A target that does
/// not implement it is clipped to 0 to Size as before.
/// </summary>
public interface IVoxelBounds
{
    /// <summary>Lowest voxel coordinate, inclusive.</summary>
    Int3 Min { get; }
    /// <summary>One past the highest voxel coordinate, exclusive.</summary>
    Int3 MaxExclusive { get; }
}
