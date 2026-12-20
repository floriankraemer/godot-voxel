namespace VoxelKit.Core.Tests;

public class FinestLevelPolicyTests
{
    // 8 cm voxels, radius 8: level 0's half extent is 20.48 m
    private static FinestLevelPolicy P(float seconds = 1.5f) => new(8 * 32 * 0.08, 9, seconds);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, 0)]
    [InlineData(13.6, 0)]
    [InlineData(14, 1)]
    [InlineData(50, 2)]
    [InlineData(54, 2)]
    [InlineData(60, 3)]
    [InlineData(300, 5)]
    [InlineData(100000, 8)]
    public void LevelFor_IsTheFirstLevelTheFocusNeedsAtLeastTheTimeToCross(double speed, int level) => Assert.Equal(level, P().LevelFor(speed));

    [Fact]
    public void ZeroSeconds_KeepsEveryLevel() => Assert.Equal(0, P(0).LevelFor(1000));

    [Fact]
    public void Rises_AtOnce_AndDropsOnlyAfterTheRelaxTime_WithAMargin()
    {
        var p = P();
        Assert.Equal(2, p.Update(50, 0.016f));          // at once
        Assert.Equal(5, p.Update(300, 0.016f));
        // slowing to 50 m/s: level 2 would do, but the drop waits 0.5 s
        for (int i = 0; i < 20; i++) Assert.Equal(5, p.Update(50, 0.016f));
        int frames = 0;
        while (p.Level == 5 && frames++ < 100) p.Update(50, 0.016f);
        Assert.Equal(2, p.Level);
        Assert.InRange(frames * 0.016, 0.1, 0.6);
        // a hover around a threshold does not flip the level: 54 m/s needs level 2, 20 m/s alone would allow level 1 but never for 0.5 s in a row
        for (int i = 0; i < 100; i++) Assert.Equal(2, p.Update(i % 2 == 0 ? 54 : 20, 0.016f));
    }

    [Fact]
    public void ASpeedBurstShorterThanTheRelaxTime_ResetsTheTimer()
    {
        var p = P();
        p.Update(300, 0.016f);
        for (int i = 0; i < 25; i++) p.Update(0, 0.016f);       // 0.4 s slow
        p.Update(300, 0.016f);                                     // fast again: timer reset
        for (int i = 0; i < 25; i++) p.Update(0, 0.016f);
        Assert.Equal(5, p.Level);
        for (int i = 0; i < 10; i++) p.Update(0, 0.016f);
        Assert.Equal(0, p.Level);
    }
}
