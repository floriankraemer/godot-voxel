namespace VoxelKit;

/// <summary>
/// Chooses the finest <see cref="ClipmapLayout"/> level from the speed of the focus (<see cref="ResidencyOptions.FinestLevelSeconds"/>).
/// Engine-independent, allocation-free.
///
/// <para>A level's box has a half extent of <c>RadiusH * 32 * VoxelSize * 2^n</c> metres, and the focus crosses it in
/// <c>extent / speed</c> seconds. The finest level kept is the first one the focus needs at least
/// <see cref="Seconds"/> to cross (<c>extent(n) &gt;= speed * Seconds</c>): finer levels would be generated, meshed and evicted
/// again before they are ever looked at, and they are the most expensive chunks. With the defaults (8 cm voxels, radius 8,
/// 1.5 s): level 0 up to 13.6 m/s, level 1 up to 27 m/s, level 2 up to 55 m/s, level 3 up to 109 m/s, level 4 up to 218 m/s,
/// level 5 up to 437 m/s.</para>
///
/// <para><b>Hysteresis.</b> A faster focus raises the level at once. The level only drops again when the speed would be
/// served by a finer level with a margin (<see cref="RelaxMargin"/>: the finer level's extent must exceed the need by 25 %)
/// for <see cref="RelaxSeconds"/> without a break; it then drops to the level the speed needs. A focus that hovers around a threshold
/// does not flip the level.</para>
/// </summary>
public sealed class FinestLevelPolicy
{
    private readonly double _extent0;
    private readonly int _levels;
    private float _relaxTimer;

    /// <summary>Seconds the focus needs to cross the finest level's half extent at least.</summary>
    public float Seconds { get; }
    /// <summary>Seconds the speed has to stay low enough for a finer level before it is switched on again (default 0.5).</summary>
    public float RelaxSeconds { get; }
    /// <summary>A finer level is brought back when its extent is at least this factor times what the speed needs, as a ratio of extent to need (default 1.25).</summary>
    public float RelaxMargin { get; }
    /// <summary>The current finest level.</summary>
    public int Level { get; private set; }

    /// <param name="halfExtent0Metres">Half extent of level 0's box in metres (<c>RadiusH * 32 * VoxelSize</c>).</param>
    /// <param name="levels">Number of levels of the layout.</param>
    /// <param name="seconds">Seconds to cross the finest level (see the class remarks). 0 or less keeps level 0.</param>
    /// <param name="relaxSeconds">Seconds of low speed before a finer level returns.</param>
    /// <param name="relaxMargin">Margin of a finer level over the need before it returns, 1 or more.</param>
    public FinestLevelPolicy(double halfExtent0Metres, int levels, float seconds, float relaxSeconds = 0.5f, float relaxMargin = 1.25f)
    {
        _extent0 = Math.Max(1e-6, halfExtent0Metres);
        _levels = Math.Max(1, levels);
        Seconds = seconds;
        RelaxSeconds = Math.Max(0, relaxSeconds);
        RelaxMargin = Math.Max(1f, relaxMargin);
    }

    /// <summary>The finest level that serves a speed: the first n with <c>extent(n) &gt;= speed * Seconds</c> (0 without a time).</summary>
    public int LevelFor(double speedMetresPerSecond, double margin = 1.0)
    {
        if (Seconds <= 0) return 0;
        double need = speedMetresPerSecond * Seconds * margin;
        int n = 0;
        double extent = _extent0;
        while (n < _levels - 1 && extent < need) { n++; extent *= 2; }
        return n;
    }

    /// <summary>Feeds one frame (speed in metres per second, frame time in seconds) and returns the finest level to use now.</summary>
    public int Update(double speedMetresPerSecond, float deltaSeconds)
    {
        int need = LevelFor(speedMetresPerSecond);
        if (need > Level) { Level = need; _relaxTimer = 0; return Level; }
        int low = LevelFor(speedMetresPerSecond, RelaxMargin);
        if (low < Level)
        {
            _relaxTimer += Math.Max(0, deltaSeconds);
            if (_relaxTimer >= RelaxSeconds) { Level = need; _relaxTimer = 0; }
        }
        else _relaxTimer = 0;
        return Level;
    }

    /// <summary>Forgets the history: level 0 again (a restart of the streamer).</summary>
    public void Reset() { Level = 0; _relaxTimer = 0; }
}
