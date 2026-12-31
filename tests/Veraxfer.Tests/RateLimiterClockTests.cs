using System.Diagnostics;
using Veraxfer.Engine.Download;
using Xunit;

namespace Veraxfer.Tests;

public class RateLimiterClockTests
{
    /// <summary>On a fast processor, time rounded down at every question once slowed 25 MB/s to 1 MB/s.</summary>
    [Fact]
    public async Task A_limit_is_reached_and_not_far_undercut()
    {
        var l = new RateLimiter { LimitMbps = 400 };
        var t = Stopwatch.StartNew();
        /* The first second's worth goes at once; the other 50 MB take a second. */
        for (var sent = 0; sent < 100_000_000; sent += 65_536) await l.WaitAsync(65_536, default);
        Assert.InRange(t.Elapsed.TotalSeconds, 0.8, 4);
    }
}
