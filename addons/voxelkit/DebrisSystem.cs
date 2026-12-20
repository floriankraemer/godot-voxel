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

    /// <summary>The streaming terrain crumbs collide with, instead of <see cref="World"/> (through <see cref="VoxelTerrain.IsSolidAt(Vector3)"/>:
    /// resident level-0 chunks only). Ignored when <see cref="World"/> is set.</summary>
    public VoxelTerrain? Terrain { get; set; }

    private static bool SolidAt(VoxelWorld? w, VoxelTerrain? t, Vector3 p, in Transform3D inv) =>
        w != null ? w.IsSolidAt(p, inv) : t!.IsSolidAt(p, inv);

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
    private const int MinTier = 64;
    private const float AabbMargin = 4f;   // slack added around the live crumbs
    private const float AabbShrinkSlack = 48f; // re-fit when the box is this much larger than needed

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
    private float[] _buf = Array.Empty<float>();    // all slots (MaxCrumbs)
    private float[] _upload = Array.Empty<float>();  // prefix copy handed to the MultiMesh (capacity tier)
    private int _tier;                               // MultiMesh instance count currently allocated
    private Aabb _aabb;
    private bool _aabbSet;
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

        _tier = Math.Min(n, MinTier);
        _upload = new float[_tier * FloatsPerInstance];
        _mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            Mesh = box,
            InstanceCount = _tier,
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
        _mm.Buffer = _upload;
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
        Array.Clear(_upload, 0, _upload.Length);
        _head = 0;
        _high = 0;
        _alive = 0;
        _dirty = false;
        _mm!.VisibleInstanceCount = 0;
        _mm.Buffer = _upload;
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
            Upload();
        }
    }

    /// <summary>Uploads only the used prefix of the crumb buffer, in a power-of-two sized MultiMesh (the engine
    /// takes the whole buffer at once, so the MultiMesh itself is kept just big enough), and fits the culling box.</summary>
    private void Upload()
    {
        while (_high > 0 && _crumbs[_high - 1].State == Dead) _high--;

        int want = MinTier;
        while (want < _high) want <<= 1;
        want = Math.Min(want, _crumbs.Length);
        // Grow at once, shrink only when well below (avoids reallocating the MultiMesh back and forth).
        if (want > _tier || want * 4 <= _tier)
        {
            _tier = want;
            _upload = new float[_tier * FloatsPerInstance];
            _mm!.InstanceCount = _tier;
        }
        int count = Math.Min(_high, _tier);
        Array.Copy(_buf, _upload, _tier * FloatsPerInstance);
        _mm!.VisibleInstanceCount = count;
        _mm.Buffer = _upload;
        FitAabb(count);
    }

    private void FitAabb(int count)
    {
        if (count == 0) return;
        Vector3 lo = new(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
        float maxSize = 0f;
        for (int i = 0; i < count; i++)
        {
            ref Crumb c = ref _crumbs[i];
            if (c.State == Dead) continue;
            Vector3 p = c.Pos;
            if (p.X < lo.X) lo.X = p.X;
            if (p.Y < lo.Y) lo.Y = p.Y;
            if (p.Z < lo.Z) lo.Z = p.Z;
            if (p.X > hi.X) hi.X = p.X;
            if (p.Y > hi.Y) hi.Y = p.Y;
            if (p.Z > hi.Z) hi.Z = p.Z;
            if (c.Size > maxSize) maxSize = c.Size;
        }
        if (lo.X > hi.X) return; // nothing alive
        float m = AabbMargin + maxSize;
        var need = new Aabb(lo - new Vector3(m, m, m), (hi - lo) + new Vector3(2f * m, 2f * m, 2f * m));
        if (_aabbSet && _aabb.Encloses(need))
        {
            Vector3 slack = _aabb.Size - need.Size;
            if (slack.X < AabbShrinkSlack && slack.Y < AabbShrinkSlack && slack.Z < AabbShrinkSlack) return;
        }
        // Pad the new box so small movements do not re-set it every frame.
        _aabb = need.Grow(AabbMargin * 2f);
        _aabbSet = true;
        _mmi!.CustomAabb = _aabb;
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
        VoxelTerrain? terrain = world == null ? Terrain : null;
        // One engine transform lookup per frame instead of one per probe; the node cannot move mid-loop.
        Transform3D inv = world != null ? world.WorldToGridTransform() : terrain != null ? terrain.WorldToGridTransform() : Transform3D.Identity;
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
                if (world == null && terrain == null)
                {
                    p += v * h;
                    continue;
                }
                float nx = p.X + v.X * h;
                if (SolidAt(world, terrain, new Vector3(nx, p.Y, p.Z), inv)) v.X *= -Bounce; else p.X = nx;

                float ny = p.Y + v.Y * h;
                float probeY = ny + (v.Y < 0f ? -half : half);
                if (SolidAt(world, terrain, new Vector3(p.X, probeY, p.Z), inv))
                {
                    if (v.Y < 0f) floor = true;
                    v.Y *= -Bounce;
                    v.X *= GroundFriction;
                    v.Z *= GroundFriction;
                }
                else p.Y = ny;

                float nz = p.Z + v.Z * h;
                if (SolidAt(world, terrain, new Vector3(p.X, p.Y, nz), inv)) v.Z *= -Bounce; else p.Z = nz;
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

    /// <summary>Moves every live crumb and body by <paramref name="shift"/> (world space; the crumbs live in this node's frame, which is
    /// expected to be the world frame, as for the rest of the system). <see cref="VoxelTerrain"/> calls it with <c>-delta</c> when its floating
    /// origin shifts and <see cref="VoxelTerrain.Debris"/> is set; call it yourself otherwise.</summary>
    public void ShiftWorld(Vector3 shift)
    {
        for (int i = 0; i < _high; i++)
        {
            ref Crumb c = ref _crumbs[i];
            if (c.State == Dead) continue;
            c.Pos += shift;
            float fade = c.State == Resting && c.Timer > CrumbRestSeconds ? 1f - (c.Timer - CrumbRestSeconds) / FadeSeconds : 1f;
            WriteTransform(i, c.Pos, c.Size * MathF.Max(0f, fade));
        }
        for (int i = 0; i < _bodies.Count; i++)
        {
            var body = _bodies[i].Body;
            if (IsLive(body) && body.IsInsideTree()) body.GlobalPosition += shift;
        }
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
