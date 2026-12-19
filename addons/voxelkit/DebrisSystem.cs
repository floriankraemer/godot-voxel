using Godot;

namespace VoxelKit.Engine;

/// <summary>
/// Everything that flies off when voxels break: small "crumbs" (single cubes in one MultiMesh, moved on the CPU,
/// colliding only with the voxel world) and larger rigid <see cref="VoxelBody"/> pieces.
///
/// Caps: at most <see cref="MaxBodies"/> bodies (the oldest is removed to make room; each lives
/// <see cref="BodySeconds"/> and then shrinks away) and at most <see cref="MaxCrumbs"/> crumbs (the oldest are
/// recycled; a crumb at rest fades after <see cref="CrumbRestSeconds"/>). Spawning never fails loudly: over the cap it
/// recycles, so callers need no checks.
///
/// "Grid space" in the parameters below means metres measured from the low corner of a grid's voxel (0, 0, 0), as
/// for <see cref="VoxelBody.GridToWorld"/>. For the voxel world, grid space to world is the world node's global
/// transform.
/// Main thread only. One instance per world, typically a sibling of the <see cref="VoxelWorld"/>.
/// </summary>
public partial class DebrisSystem : Node3D
{
    /// <summary>Cap on live debris bodies. Default 24.</summary>
    public int MaxBodies { get; set; } = 24;
    /// <summary>Cap on live crumbs. Default 4096. Set before the node enters the tree.</summary>
    public int MaxCrumbs { get; set; } = 4096;
    /// <summary>Lifetime of a debris body in seconds. Default 12.</summary>
    public float BodySeconds { get; set; } = 12f;
    /// <summary>Seconds a resting crumb stays before fading. Default 6.</summary>
    public float CrumbRestSeconds { get; set; } = 6f;
    /// <summary>A grid with fewer solid voxels than this is turned into crumbs instead of a body. Default 12.</summary>
    public int MinBodyVoxels { get; set; } = 12;
    /// <summary>Physics layer bits of debris bodies. Default 16 (layer 5).</summary>
    public uint BodyLayer { get; set; } = 16;
    /// <summary>Physics mask bits of debris bodies. Default 1 (layer 1, where <see cref="VoxelWorld.CollisionLayer"/>
    /// puts the world by default): debris rests on the world and passes through everything else.</summary>
    public uint BodyMask { get; set; } = 1;

    /// <summary>Most crumbs that may be spawned per rendered frame; the rest of a burst is dropped.</summary>
    public int CrumbSpawnBudgetPerFrame { get; set; } = 1200;

    /// <summary>The world crumbs collide with (through <see cref="VoxelWorld.IsSolidAt"/>). Optional: without it
    /// crumbs fall through. Set by whoever creates both nodes.</summary>
    public VoxelWorld? World { get; set; }

    // ---- tuning (private) ----
    private const float Gravity = 9.8f;
    private const float Bounce = 0.35f;
    private const float GroundFriction = 0.6f;
    private const float RestSpeedSq = 0.35f * 0.35f;
    private const float FadeSeconds = 1f;
    private const float MaxFlightSeconds = 8f;
    private const float BodyShrinkSeconds = 1f;
    private const float MaxStep = 0.04f;
    private const float MaxDelta = 0.05f;
    private const int MaxSubsteps = 4;
    private const int FloatsPerInstance = 16; // 12 transform + 4 colour

    private const byte Dead = 0, Moving = 1, Resting = 2;

    private struct Crumb
    {
        public Vector3 Pos, Vel;
        public float Size;
        public float Timer; // flight age while Moving, rest time while Resting
        public byte State;
    }

    private struct BodyEntry
    {
        public VoxelBody Body;
        public float Age;
    }

    private Crumb[] _crumbs = Array.Empty<Crumb>();
    private float[] _buf = Array.Empty<float>();
    private MultiMesh? _mm;
    private MultiMeshInstance3D? _mmi;
    private int _head;      // next ring slot to write
    private int _high;      // highest slot index used + 1
    private int _alive;
    private bool _dirty;
    private int _spawnedThisFrame;
    private bool _inited;
    private readonly Random _rng = new(12345);
    private readonly List<BodyEntry> _bodies = new();
    private PhysicsMaterial? _bodyMaterial;

    /// <summary>Debris bodies currently alive.</summary>
    public int LiveBodies
    {
        get
        {
            int n = 0;
            for (int i = 0; i < _bodies.Count; i++)
                if (IsLive(_bodies[i].Body)) n++;
            return n;
        }
    }

    /// <summary>Crumbs currently alive.</summary>
    public int LiveCrumbs => _alive;

    public override void _Ready() => EnsureInit();

    private void EnsureInit()
    {
        if (_inited) return;
        _inited = true;
        int n = Math.Max(1, MaxCrumbs);
        _crumbs = new Crumb[n];
        _buf = new float[n * FloatsPerInstance];

        var box = new BoxMesh { Size = Vector3.One };
        var mat = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            VertexColorIsSrgb = true,
            Roughness = 0.9f,
        };
        box.Material = mat;

        _mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = box,
            InstanceCount = n,
            VisibleInstanceCount = 0,
        };
        _mmi = new MultiMeshInstance3D
        {
            Name = "Crumbs",
            Multimesh = _mm,
            TopLevel = true,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(new Vector3(-2000, -2000, -2000), new Vector3(4000, 4000, 4000)),
        };
        AddChild(_mmi);
        _mmi.GlobalTransform = Transform3D.Identity;
        _mm.Buffer = _buf;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Spawning

    /// <summary>
    /// Spawns one crumb per entry of <see cref="EditResult.Samples"/>, at the voxel's position, coloured by its
    /// material, sized <paramref name="voxelSize"/>. Each gets <paramref name="impulse"/> (a velocity in m/s, world
    /// space) plus a random scatter. Does nothing for an empty result.
    /// </summary>
    /// <param name="r">The edit whose samples become crumbs. Sample positions are voxel coordinates of the edited grid.</param>
    /// <param name="gridToWorld">Grid space to world for the edited grid.</param>
    /// <param name="voxelSize">Voxel edge of the edited grid in metres.</param>
    /// <param name="pal">Palette for the colours.</param>
    /// <param name="impulse">Base velocity for the crumbs.</param>
    public void SpawnCrumbs(EditResult r, Transform3D gridToWorld, float voxelSize, VoxelPalette pal, Vector3 impulse)
    {
        if (r == null || !r.Any || r.Samples.Count == 0) return;
        EnsureInit();

        int n = r.Samples.Count;
        // Each sample stands for Removed / n voxels: add a few smaller extra crumbs per sample for big edits.
        int perSample = Math.Clamp(r.Removed / (n * 2), 1, 4);
        for (int i = 0; i < n; i++)
        {
            RemovedVoxel s = r.Samples[i];
            Vector3 centre = new Vector3(s.Pos.X + 0.5f, s.Pos.Y + 0.5f, s.Pos.Z + 0.5f) * voxelSize;
            Color col = Conversions.ColorOf(pal, s.Material);
            for (int k = 0; k < perSample; k++)
            {
                if (_spawnedThisFrame >= CrumbSpawnBudgetPerFrame) return;
                Vector3 local = centre;
                float size = voxelSize;
                if (k > 0)
                {
                    local += new Vector3(Rand(-0.4f, 0.4f), Rand(-0.4f, 0.4f), Rand(-0.4f, 0.4f)) * voxelSize;
                    size = voxelSize * 0.6f;
                }
                Vector3 vel = impulse + Scatter(2.2f);
                AddCrumb(gridToWorld * local, vel, size, col);
            }
        }
    }

    /// <summary>
    /// Turns a whole grid into crumbs (disintegration, a body bursting apart): up to <paramref name="maxCrumbs"/> of
    /// its solid voxels, evenly sampled, thrown outwards from the grid centre at <paramref name="burstSpeed"/> m/s plus
    /// <paramref name="impulse"/>. Does not modify the grid.
    /// </summary>
    public void SpawnCrumbsFromGrid(VoxelGrid g, Transform3D gridToWorld, float voxelSize, VoxelPalette pal, Vector3 impulse,
        float burstSpeed = 3f, int maxCrumbs = 256)
    {
        if (g == null || maxCrumbs <= 0) return;
        EnsureInit();
        int solid = g.SolidCount;
        if (solid <= 0) return;

        Int3 size = g.Size;
        Vector3 gridCentre = new Vector3(size.X, size.Y, size.Z) * (0.5f * voxelSize);
        Basis basis = gridToWorld.Basis;
        float step = MathF.Max(1f, solid / (float)maxCrumbs);
        float nextPick = 0f;
        int seen = 0;
        int idx = 0;
        ReadOnlySpan<byte> d = g.Data;
        for (int z = 0; z < size.Z; z++)
            for (int y = 0; y < size.Y; y++)
                for (int x = 0; x < size.X; x++, idx++)
                {
                    byte m = d[idx];
                    if (m == 0) continue;
                    if (seen++ < nextPick) continue;
                    nextPick += step;
                    if (_spawnedThisFrame >= CrumbSpawnBudgetPerFrame) return;

                    Vector3 local = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * voxelSize;
                    Vector3 dir = basis * (local - gridCentre);
                    float len = dir.Length();
                    dir = len > 1e-4f ? dir / len : Scatter(1f);
                    Vector3 vel = impulse + dir * (burstSpeed * Rand(0.6f, 1.2f)) + Scatter(0.6f);
                    AddCrumb(gridToWorld * local, vel, voxelSize, Conversions.ColorOf(pal, m));
                }
    }

    /// <summary>
    /// Spawns a rigid body for a loose piece. <paramref name="xf"/> is the grid-space-to-world transform of the piece
    /// (where its low corner and axes are), <paramref name="velocity"/> its initial linear velocity. The body is a
    /// child of this node, on <see cref="BodyLayer"/>, counted against <see cref="MaxBodies"/> and removed after
    /// <see cref="BodySeconds"/>. Takes ownership of <paramref name="g"/>.
    /// Returns null when the grid has fewer than <see cref="MinBodyVoxels"/> solid voxels; it is then spawned as
    /// crumbs instead.
    /// </summary>
    public VoxelBody? SpawnBody(VoxelGrid g, VoxelPalette pal, float voxelSize, Transform3D xf, Vector3 velocity)
    {
        EnsureInit();
        g.RecountSolid();
        if (g.SolidCount < MinBodyVoxels)
        {
            SpawnCrumbsFromGrid(g, xf, voxelSize, pal, velocity, 2f, 64);
            return null;
        }

        PruneBodies();
        int cap = Math.Max(1, MaxBodies);
        while (_bodies.Count >= cap) RemoveBodyAt(0);

        _bodyMaterial ??= new PhysicsMaterial { Friction = 0.8f, Bounce = 0.1f };
        var body = new VoxelBody
        {
            Name = "DebrisBody",
            Debris = this,
            CollisionLayer = BodyLayer,
            CollisionMask = BodyMask,
            CanSleep = true,
            PhysicsMaterialOverride = _bodyMaterial,
            LinearDamp = 0.1f,
            AngularDamp = 0.4f,
        };
        body.Setup(g, pal, voxelSize);
        AddChild(body);
        body.SetGridTransform(xf);
        body.LinearVelocity = velocity;
        _bodies.Add(new BodyEntry { Body = body, Age = 0f });
        return body;
    }

    /// <summary>Removes every body and crumb at once (for example when the world is reloaded).</summary>
    public void Clear()
    {
        for (int i = _bodies.Count - 1; i >= 0; i--) RemoveBodyAt(i);
        if (!_inited) return;
        Array.Clear(_crumbs, 0, _crumbs.Length);
        Array.Clear(_buf, 0, _buf.Length);
        _head = 0;
        _high = 0;
        _alive = 0;
        _dirty = false;
        _mm!.VisibleInstanceCount = 0;
        _mm.Buffer = _buf;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Per-frame update

    public override void _Process(double delta)
    {
        _spawnedThisFrame = 0;
        float dt = MathF.Min((float)delta, MaxDelta);
        UpdateBodies(dt);
        if (!_inited) return;
        UpdateCrumbs(dt);
        if (_dirty)
        {
            _dirty = false;
            _mm!.VisibleInstanceCount = _high;
            _mm.Buffer = _buf; // the one buffer upload of the frame
        }
    }

    private void UpdateBodies(float dt)
    {
        for (int i = _bodies.Count - 1; i >= 0; i--)
        {
            BodyEntry e = _bodies[i];
            if (!IsLive(e.Body))
            {
                _bodies.RemoveAt(i);
                continue;
            }
            e.Age += dt;
            if (e.Age >= BodySeconds)
            {
                RemoveBodyAt(i);
                continue;
            }
            float left = BodySeconds - e.Age;
            if (left < BodyShrinkSeconds) e.Body.SetVisualScale(MathF.Max(0.01f, left / BodyShrinkSeconds));
            _bodies[i] = e;
        }
    }

    private void UpdateCrumbs(float dt)
    {
        VoxelWorld? world = World;
        float rest = CrumbRestSeconds;
        for (int i = 0; i < _high; i++)
        {
            ref Crumb c = ref _crumbs[i];
            byte state = c.State;
            if (state == Dead) continue;

            if (state == Resting)
            {
                c.Timer += dt;
                if (c.Timer <= rest) continue; // asleep: no work at all
                float f = (c.Timer - rest) / FadeSeconds;
                if (f >= 1f)
                {
                    Kill(i);
                    continue;
                }
                WriteTransform(i, c.Pos, c.Size * (1f - f));
                continue;
            }

            // Moving.
            c.Timer += dt;
            c.Vel.Y -= Gravity * dt;
            float speed = c.Vel.Length();
            int steps = Math.Clamp((int)MathF.Ceiling(speed * dt / MaxStep), 1, MaxSubsteps);
            float h = dt / steps;
            float half = c.Size * 0.5f;
            bool floor = false;
            Vector3 p = c.Pos;
            Vector3 v = c.Vel;
            for (int s = 0; s < steps; s++)
            {
                if (world == null)
                {
                    p += v * h;
                    continue;
                }
                float nx = p.X + v.X * h;
                if (world.IsSolidAt(new Vector3(nx, p.Y, p.Z))) v.X *= -Bounce; else p.X = nx;

                float ny = p.Y + v.Y * h;
                float probeY = ny + (v.Y < 0f ? -half : half);
                if (world.IsSolidAt(new Vector3(p.X, probeY, p.Z)))
                {
                    if (v.Y < 0f) floor = true;
                    v.Y *= -Bounce;
                    v.X *= GroundFriction;
                    v.Z *= GroundFriction;
                }
                else p.Y = ny;

                float nz = p.Z + v.Z * h;
                if (world.IsSolidAt(new Vector3(p.X, p.Y, nz))) v.Z *= -Bounce; else p.Z = nz;
            }
            c.Pos = p;
            c.Vel = v;

            if (floor && v.LengthSquared() < RestSpeedSq)
            {
                c.Vel = Vector3.Zero;
                c.State = Resting;
                c.Timer = 0f;
            }
            else if (c.Timer > MaxFlightSeconds)
            {
                Kill(i);
                continue;
            }
            WriteTransform(i, p, c.Size);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Helpers

    private void AddCrumb(Vector3 pos, Vector3 vel, float size, Color col)
    {
        int i = _head;
        _head = (_head + 1) % _crumbs.Length;
        if (_high <= i) _high = i + 1;
        ref Crumb c = ref _crumbs[i];
        if (c.State == Dead) _alive++;
        c.Pos = pos;
        c.Vel = vel;
        c.Size = size;
        c.Timer = 0f;
        c.State = Moving;
        _spawnedThisFrame++;

        float shade = 0.9f + Rand(0f, 0.2f);
        int b = i * FloatsPerInstance;
        _buf[b + 12] = Math.Min(1f, col.R * shade);
        _buf[b + 13] = Math.Min(1f, col.G * shade);
        _buf[b + 14] = Math.Min(1f, col.B * shade);
        _buf[b + 15] = 1f;
        WriteTransform(i, pos, size);
    }

    private void Kill(int i)
    {
        ref Crumb c = ref _crumbs[i];
        if (c.State != Dead) _alive--;
        c.State = Dead;
        WriteTransform(i, c.Pos, 0f);
    }

    private void WriteTransform(int i, Vector3 p, float scale)
    {
        int b = i * FloatsPerInstance;
        float[] f = _buf;
        f[b] = scale; f[b + 1] = 0f; f[b + 2] = 0f; f[b + 3] = p.X;
        f[b + 4] = 0f; f[b + 5] = scale; f[b + 6] = 0f; f[b + 7] = p.Y;
        f[b + 8] = 0f; f[b + 9] = 0f; f[b + 10] = scale; f[b + 11] = p.Z;
        _dirty = true;
    }

    private static bool IsLive(VoxelBody? b) =>
        b != null && GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion();

    private void PruneBodies()
    {
        for (int i = _bodies.Count - 1; i >= 0; i--)
            if (!IsLive(_bodies[i].Body)) _bodies.RemoveAt(i);
    }

    private void RemoveBodyAt(int i)
    {
        VoxelBody b = _bodies[i].Body;
        _bodies.RemoveAt(i);
        if (IsLive(b)) b.QueueFree();
    }

    private float Rand(float lo, float hi) => lo + (float)_rng.NextDouble() * (hi - lo);

    private Vector3 Scatter(float magnitude)
    {
        // Random point in the unit ball by rejection (bounded retries, no allocation).
        for (int t = 0; t < 6; t++)
        {
            var v = new Vector3(Rand(-1f, 1f), Rand(-1f, 1f), Rand(-1f, 1f));
            if (v.LengthSquared() <= 1f) return v * magnitude;
        }
        return new Vector3(0f, magnitude * 0.5f, 0f);
    }
}
