using Godot;

namespace VoxelKit.Engine;

/// <summary>
/// A rigid body made of voxels: a fallen piece of wall, a severed limb, an armour plate, a crate, a fuel drum.
/// Shows the grid with the shared voxel material and collides with up to 12 boxes from <see cref="BoxDecomposer"/>.
///
/// Frames: the body's origin is the centre of mass of the solid voxels at <see cref="Setup"/> time. "Grid space" is
/// metres measured from the low corner of the grid's voxel (0, 0, 0) along the grid axes; <see cref="GridToWorld"/>
/// maps it to world space. Voxel (i, j, k) has its centre at grid-space ((i, j, k) + 0.5) * VoxelSize.
///
/// Collision layers: <see cref="Setup"/> does not touch CollisionLayer or CollisionMask. Whoever creates the body
/// sets them (debris and props use different layers).
/// Main thread only.
/// </summary>
public partial class VoxelBody : RigidBody3D
{
    /// <summary>Mass of one cubic metre of voxel material, in kg.</summary>
    private const float DensityKgPerM3 = 1500f;
    private const float MinMass = 0.05f;
    private const int MaxBoxes = 12;

    private VoxelGrid? _grid;
    private VoxelPalette? _palette;
    private float _voxelSize = Constants.WorldVoxelSize;

    /// <summary>Grid-space position (metres) of the body origin: the solid centroid at Setup time.</summary>
    private Vector3 _origin;
    private ArrayMesh? _mesh;
    private MeshInstance3D? _meshInstance;
    private readonly List<CollisionShape3D> _shapes = new();

    private bool _hasPending;
    private Transform3D _pendingGlobal;

    /// <summary>The body's voxels; null before <see cref="Setup"/>. The body owns the grid from then on.</summary>
    public VoxelGrid? Grid => _grid;

    /// <summary>The palette given to <see cref="Setup"/>.</summary>
    public VoxelPalette? Palette => _palette;

    /// <summary>Voxel edge in metres.</summary>
    public float VoxelSize => _voxelSize;

    /// <summary>Optional crumb sink for <see cref="CarveLocal"/>. <see cref="DebrisSystem.SpawnBody"/> sets it.</summary>
    public DebrisSystem? Debris { get; set; }

    /// <summary>
    /// Builds mesh, colliders and mass (proportional to the solid voxel count and voxel volume) from a grid. May be
    /// called before or after the body enters the tree, and again later to replace the grid. Takes ownership of
    /// <paramref name="grid"/>. Position the body afterwards with <see cref="SetGridTransform"/>.
    /// </summary>
    public void Setup(VoxelGrid grid, VoxelPalette pal, float voxelSize)
    {
        _grid = grid;
        _palette = pal;
        _voxelSize = voxelSize;
        grid.RecountSolid();
        if (grid.SolidCount == 0)
        {
            if (IsInsideTree()) QueueFree();
            return;
        }
        _origin = Centroid(grid, voxelSize);
        Rebuild();
    }

    /// <summary>Maps grid space (metres from the grid's low corner) to world space.</summary>
    public Transform3D GridToWorld
    {
        get
        {
            Transform3D body = _hasPending ? _pendingGlobal : (IsInsideTree() ? GlobalTransform : Transform);
            return body * new Transform3D(Basis.Identity, -_origin);
        }
    }

    /// <summary>
    /// Moves the body so that its grid's low corner and axes coincide with <paramref name="gridToWorld"/>. This is how
    /// a body is placed exactly where its voxels were: for a world island pass
    /// <c>new Transform3D(Basis.Identity, world.VoxelCornerToWorld(island.Origin))</c>. Works before the body is in
    /// the tree (it then takes effect on entering).
    /// </summary>
    public void SetGridTransform(Transform3D gridToWorld)
    {
        Transform3D body = gridToWorld * new Transform3D(Basis.Identity, _origin);
        if (IsInsideTree())
        {
            GlobalTransform = body;
            _hasPending = false;
        }
        else
        {
            _pendingGlobal = body;
            _hasPending = true;
            Transform = body;
        }
    }

    public override void _EnterTree()
    {
        if (_hasPending)
        {
            GlobalTransform = _pendingGlobal;
            _hasPending = false;
        }
    }

    /// <summary>
    /// Removes carvable voxels within <paramref name="radiusMeters"/> of a world point, then rebuilds mesh, colliders
    /// and mass. Removed voxels become crumbs when <see cref="Debris"/> is set. The body frees itself when no solid
    /// voxel is left. The result is in grid voxel coordinates. Does not split the body into pieces.
    /// </summary>
    public EditResult CarveLocal(Vector3 world, float radiusMeters, byte power)
    {
        if (_grid == null || _palette == null) return new EditResult();

        Transform3D gridToWorld = GridToWorld;
        Vector3 local = gridToWorld.AffineInverse() * world;
        float inv = 1f / _voxelSize;
        var center = new System.Numerics.Vector3(local.X * inv, local.Y * inv, local.Z * inv);
        EditResult r = VoxelEdit.CarveSphere(_grid, _palette, center, radiusMeters * inv, power);
        if (!r.Any) return r;

        Debris?.SpawnCrumbs(r, gridToWorld, _voxelSize, _palette, LinearVelocity);

        _grid.RecountSolid();
        if (_grid.SolidCount == 0)
        {
            ClearShapes();
            _mesh?.ClearSurfaces();
            QueueFree();
            return r;
        }
        Rebuild();
        return r;
    }

    /// <summary>Scales the visible mesh about the body origin (used for the shrink-out). Colliders are unchanged.</summary>
    public void SetVisualScale(float s)
    {
        if (_meshInstance != null) _meshInstance.Scale = Vector3.One * s;
    }

    // ---------------------------------------------------------------------------------------------------------

    private void Rebuild()
    {
        VoxelGrid grid = _grid!;
        VoxelPalette pal = _palette!;
        float vs = _voxelSize;

        // Mesh: the grid point _origin ends up at the mesh origin, which is the body origin.
        if (_mesh == null) _mesh = new ArrayMesh();
        Conversions.RebuildMesh(_mesh, grid, pal, vs, _origin / vs);
        if (_meshInstance == null)
        {
            _meshInstance = new MeshInstance3D { Name = "Mesh", Mesh = _mesh };
            AddChild(_meshInstance);
        }

        // Colliders.
        ClearShapes();
        List<(Int3 Min, Int3 Size)> boxes = BoxDecomposer.Decompose(grid, MaxBoxes);
        for (int i = 0; i < boxes.Count; i++)
        {
            (Int3 min, Int3 size) = boxes[i];
            var extent = new Vector3(size.X, size.Y, size.Z) * vs;
            var centre = new Vector3(min.X + size.X * 0.5f, min.Y + size.Y * 0.5f, min.Z + size.Z * 0.5f) * vs - _origin;
            var cs = new CollisionShape3D { Shape = new BoxShape3D { Size = extent }, Position = centre };
            AddChild(cs);
            _shapes.Add(cs);
        }

        // Mass and centre of mass (relative to the fixed body origin).
        Mass = MathF.Max(MinMass, grid.SolidCount * vs * vs * vs * DensityKgPerM3);
        CenterOfMassMode = CenterOfMassModeEnum.Custom;
        CenterOfMass = Centroid(grid, vs) - _origin;
        CanSleep = true;
    }

    private void ClearShapes()
    {
        for (int i = 0; i < _shapes.Count; i++)
        {
            CollisionShape3D cs = _shapes[i];
            if (!GodotObject.IsInstanceValid(cs)) continue;
            RemoveChild(cs);
            cs.QueueFree();
        }
        _shapes.Clear();
    }

    /// <summary>Centroid of the solid voxel centres in grid-space metres.</summary>
    private static Vector3 Centroid(VoxelGrid g, float vs)
    {
        Int3 sz = g.Size;
        ReadOnlySpan<byte> d = g.Data;
        double sx = 0, sy = 0, sz2 = 0;
        long n = 0;
        int i = 0;
        for (int z = 0; z < sz.Z; z++)
            for (int y = 0; y < sz.Y; y++)
                for (int x = 0; x < sz.X; x++, i++)
                {
                    if (d[i] == 0) continue;
                    sx += x; sy += y; sz2 += z;
                    n++;
                }
        if (n == 0) return new Vector3(sz.X, sz.Y, sz.Z) * (0.5f * vs);
        double inv = 1.0 / n;
        return new Vector3((float)((sx * inv + 0.5) * vs), (float)((sy * inv + 0.5) * vs), (float)((sz2 * inv + 0.5) * vs));
    }
}
