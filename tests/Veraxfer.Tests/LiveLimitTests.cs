using Veraxfer.Engine.Doctor;
using Xunit;

namespace Veraxfer.Tests;

public class LiveLimitTests
{
    [Fact]
    public void Nothing_is_said_when_nothing_moves_or_nothing_holds_it_back()
    {
        Assert.Equal(Stage.None, LiveLimit.Classify(0, 50e6, 0.9, 1, 0.1, false, 200, false).Stage);
        Assert.Equal(Stage.None, LiveLimit.Classify(20e6, 50e6, 0.1, 0.1, 0, true, 20, null).Stage);
    }

    [Fact]
    public void A_busy_disk_comes_first()
    {
        var r = LiveLimit.Classify(20e6, 25e6, 0.7, 0.95, 0.05, true, 20, false);
        Assert.Equal((Stage.Disk, Confidence.Inferred), (r.Stage, r.Confidence));
    }

    [Fact]
    public void A_full_link_and_loss_are_the_link()
    {
        Assert.Equal(Stage.Link, LiveLimit.Classify(48e6, 50e6, 0.1, 0.2, 0, true, 20, null).Stage);
        var loss = LiveLimit.Classify(10e6, 50e6, 0.1, 0.2, 0.05, true, 20, null);
        Assert.Equal((Stage.Link, Confidence.Suspected), (loss.Stage, loss.Confidence));
    }

    [Fact]
    public void Connections_that_did_not_help_point_at_the_server_with_the_headroom()
    {
        var r = LiveLimit.Classify(24e6, 55e6, 0.05, 0.1, 0, true, 18, false);
        Assert.Equal((Stage.Source, Confidence.Tested), (r.Stage, r.Confidence));
        Assert.Contains("2.2×", r.Text);
    }

    [Fact]
    public void One_piece_far_away_is_the_server()
    {
        Assert.Equal(Stage.Source, LiveLimit.Classify(5e6, 50e6, 0.05, 0.1, 0, false, 180, null).Stage);
    }

    [Fact]
    public void Ramp_effect_needs_more_connections_to_judge()
    {
        var t = DateTime.UtcNow;
        var flat = new[] { new RampSample(t, 1, 1, 10e6), new RampSample(t, 2, 1, 10.2e6), new RampSample(t, 4, 1, 10.5e6) };
        Assert.False(LiveLimit.MoreConnectionsHelped(flat));
        var up = new[] { new RampSample(t, 1, 1, 10e6), new RampSample(t, 2, 1, 15e6), new RampSample(t, 4, 1, 20e6) };
        Assert.True(LiveLimit.MoreConnectionsHelped(up));
        var same = new[] { new RampSample(t, 2, 1, 10e6), new RampSample(t, 2, 1, 30e6), new RampSample(t, 2, 1, 30e6) };
        Assert.Null(LiveLimit.MoreConnectionsHelped(same));
    }
}
