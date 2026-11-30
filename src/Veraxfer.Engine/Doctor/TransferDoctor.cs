namespace Veraxfer.Engine.Doctor;

/// <summary>
/// How sure a verdict is.
/// Tested: VeraXfer changed one thing (added a connection or a link) and measured the effect - a controlled test.
/// Inferred: measured values crossed a threshold (disk time share, link capacity); the cause is a strong reading of them.
/// Suspected: a weak or indirect signal (send-side retransmits, a flat total); it points this way, nothing more.
/// </summary>
public enum Confidence { Tested, Inferred, Suspected }

/// <summary>One plain line for the transfer row: what was seen, plus what was done.</summary>
public sealed record Verdict(string Text, Confidence Confidence)
{
    public override string ToString() => Confidence switch
    {
        Confidence.Suspected when !Text.Contains("(suspected)") => Text + " (suspected)",
        Confidence.Inferred when !Text.Contains("(inferred)") => Text + " (inferred)",
        _ => Text,
    };
}

public sealed record RampSample(DateTime At, int Connections, int Links, double BytesPerSecond);

/// <summary>Collects (connections, links, speed) samples while the downloader ramps up.</summary>
public sealed class RampRecorder
{
    private readonly List<RampSample> _samples = new();
    public void Record(int connections, int links, double bps)
    {
        lock (_samples)
        {
            _samples.Add(new RampSample(DateTime.UtcNow, connections, links, bps));
            /* Bounded for multi-day downloads: the first 100 (the ramp the Doctor compares) stay,
               and every other later sample is thinned out once the list reaches 2,000. */
            if (_samples.Count >= 2000)
                for (var i = _samples.Count - 2; i > 100; i -= 2) _samples.RemoveAt(i);
        }
    }
    public IReadOnlyList<RampSample> Samples
    {
        get { lock (_samples) return _samples.ToList(); }
    }
}

/// <summary>
/// Turns measurements into one line. It never claims a cause it cannot prove: only what the ramp actually tested is
/// marked Tested; readings of measurements are Inferred; weak signals are Suspected. Silent when the transfer is healthy.
/// </summary>
public static class TransferDoctor
{
    public static Verdict? Evaluate(IReadOnlyList<RampSample> ramp, double? linkCapacityBps, double diskShare, double retransmitRatio, int droppedLinks = 0)
    {
        if (diskShare > 0.5)
            return new Verdict("Disk writes are limiting speed", Confidence.Inferred);

        // A link that added nothing measurable was dropped by the ramp.
        if (droppedLinks > 0)
            return new Verdict(droppedLinks == 1 ? "Second link added nothing — dropped" : $"{droppedLinks} links added nothing — dropped", Confidence.Tested);

        if (ramp.Count < 3) return null;
        var first = ramp[0];
        var last = ramp[^1];

        if (retransmitRatio > 0.02 && last.Connections > first.Connections)
            return new Verdict("Loss on the path — fewer connections", Confidence.Suspected);

        if (linkCapacityBps is { } cap && cap > 0 && last.BytesPerSecond > cap * 0.85)
            return new Verdict("Your link appears full — a link with its own uplink would help", Confidence.Inferred);

        if (last.Connections > first.Connections && last.BytesPerSecond > first.BytesPerSecond * 1.25)
            return new Verdict($"More connections helped — now using {last.Connections}", Confidence.Tested);

        if (last.Connections > first.Connections && last.BytesPerSecond < first.BytesPerSecond * 1.10)
            return new Verdict("Probably a source-side limit — try a mirror if the source lists one", Confidence.Suspected);

        return null; /* healthy: the Doctor stays quiet */
    }

    /// <summary>"About 2.4× faster than one connection (estimated)" for History only.</summary>
    public static string? TimeSavedEstimate(IReadOnlyList<RampSample> ramp, double averageBps)
    {
        var single = ramp.FirstOrDefault(s => s.Connections == 1)?.BytesPerSecond;
        if (single is not > 0 || averageBps <= single) return null;
        return $"About {averageBps / single.Value:0.0}× faster than one connection (estimated)";
    }
}
