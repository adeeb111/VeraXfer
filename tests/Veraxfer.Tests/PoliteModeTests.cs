using Veraxfer.Engine.Download;
using Xunit;

namespace Veraxfer.Tests;

public class PoliteModeTests
{
    private const double Mb = 1_000_000 / 8.0;

    [Fact]
    public void Alone_it_never_slows_down()
    {
        var p = new PoliteMode();
        for (var i = 0; i < 30; i++) Assert.Null(p.Update(100 * Mb, 99 * Mb));
    }

    [Fact]
    public void A_call_starting_makes_room_then_it_comes_back()
    {
        var p = new PoliteMode();
        for (var i = 0; i < 5; i++) p.Update(100 * Mb, 100 * Mb);
        /* A 10 Mbps call starts: one second isn't enough to react. */
        Assert.Null(p.Update(100 * Mb, 90 * Mb));
        var ceiling = p.Update(100 * Mb, 90 * Mb);
        Assert.NotNull(ceiling);
        Assert.InRange(ceiling!.Value, 60 * Mb, 75 * Mb);
        /* The call ends: it waits a few quiet seconds, then rises step by step until no ceiling. */
        var steps = 0;
        double? c = ceiling;
        for (; steps < 60 && c != null; steps++) c = p.Update(70 * Mb, 70 * Mb);
        Assert.Null(c);
        Assert.InRange(steps, 6, 20);
    }

    [Fact]
    public void Never_below_the_floor()
    {
        var p = new PoliteMode();
        for (var i = 0; i < 5; i++) p.Update(10 * Mb, 10 * Mb);
        double? c = null;
        for (var i = 0; i < 5; i++) c = p.Update(10 * Mb, 0.1 * Mb);
        Assert.Equal(PoliteMode.FloorBytesPerSecond, c);
    }

    [Fact]
    public void The_ceiling_never_changes_your_own_limit()
    {
        var r = new RateLimiter { LimitMbps = 50 };
        r.CeilingBytesPerSecond = 10 * Mb;
        Assert.Equal(50, r.LimitMbps);
        Assert.Equal(10 * Mb, r.EffectiveBytesPerSecond);
        r.CeilingBytesPerSecond = 80 * Mb;
        Assert.Equal(50 * Mb, r.EffectiveBytesPerSecond, 3);
        r.CeilingBytesPerSecond = null;
        r.LimitMbps = null;
        Assert.Equal(0, r.EffectiveBytesPerSecond);
    }
}

[Collection(AppDataCollection.Name)]
public class PoliteManagerTests
{
    private const double Mb = 1_000_000 / 8.0;

    [Fact]
    public void Manager_applies_and_clears_the_ceiling()
    {
        using var m = new Veraxfer.Engine.Jobs.JobManager(new Veraxfer.Engine.Store.Settings { PoliteNetwork = true });
        for (var i = 0; i < 4; i++) m.PoliteTick((long)(50 * Mb), 1);
        Assert.NotNull(m.Limiter.CeilingBytesPerSecond);
        Assert.Null(m.Limiter.LimitMbps);
        m.Settings.PoliteNetwork = false;
        m.PoliteTick((long)(50 * Mb), 1);
        Assert.Null(m.Limiter.CeilingBytesPerSecond);
        Assert.Null(m.UploadLimiter.CeilingBytesPerSecond);
    }
}
