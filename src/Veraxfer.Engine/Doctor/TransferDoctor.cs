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
    /// <param name="canSplit">From the probe: false = the server sends the file in one piece (one connection only).</param>
    /// <param name="rttMs">Round trip of the main link, when measured.</param>
    /// <param name="diskBps">Rough write speed of the disk while busy, when measured.</param>
    public static Verdict? Evaluate(IReadOnlyList<RampSample> ramp, double? linkCapacityBps, double diskShare, double retransmitRatio, int droppedLinks = 0,
        bool? canSplit = null, double? rttMs = null, double? diskBps = null)
    {
        if (diskShare > 0.5)
            return new Verdict(diskBps is > 0 ? $"Disk writes are limiting speed (the disk takes about {diskBps.Value / 1e6:0} MB/s)" : "Disk writes are limiting speed",
                Confidence.Inferred);

        /* One piece only: the server decided, measured by the probe. On a far server one TCP
           connection is limited by the round trip, which is why splitting would have helped. */
        if (canSplit == false && rttMs is >= 100)
            return new Verdict($"The server sends the file in one piece, and at {rttMs.Value:0} ms round trip one connection can't fill your line", Confidence.Inferred);

        // A link that added nothing measurable was dropped by the ramp.
        if (droppedLinks > 0)
            return new Verdict(droppedLinks == 1 ? "An extra link added nothing — dropped" : $"{droppedLinks} extra links added nothing — dropped", Confidence.Tested);

        if (ramp.Count < 3) return null;
        /* Start and end are each a short average, not one sample: a start-up blip or one slow
           moment does not decide the verdict. */
        var window = Math.Max(1, Math.Min(5, ramp.Count / 3));
        var first = Typical(ramp.Take(window).ToList(), atStart: true);
        var last = Typical(ramp.Skip(ramp.Count - window).ToList(), atStart: false);

        if (retransmitRatio > 0.02)
            return new Verdict(last.Connections > first.Connections ? "Loss on the path — fewer connections may help" : "Loss on the path", Confidence.Suspected);

        if (linkCapacityBps is { } cap && cap > 0 && last.BytesPerSecond > cap * 0.85)
            return new Verdict("Your link appears full — a link with its own uplink would help", Confidence.Inferred);

        if (last.Connections > first.Connections && last.BytesPerSecond > first.BytesPerSecond * 1.25)
            return new Verdict($"More connections helped — now using {last.Connections}", Confidence.Tested);

        if (last.Connections > first.Connections && last.BytesPerSecond < first.BytesPerSecond * 1.10)
            return new Verdict("Probably a source-side limit — try a mirror if the source lists one", Confidence.Suspected);

        return null; /* healthy: the Doctor stays quiet */
    }

    /// <summary>Average speed of a window, with the connections of its outer end (the start, or the end).</summary>
    private static RampSample Typical(IReadOnlyList<RampSample> samples, bool atStart)
    {
        var edge = atStart ? samples[0] : samples[^1];
        return new RampSample(edge.At, edge.Connections, edge.Links, samples.Average(s => s.BytesPerSecond));
    }

    /// <summary>"About 2.4× faster than one connection (estimated)" for History only.</summary>
    public static string? TimeSavedEstimate(IReadOnlyList<RampSample> ramp, double averageBps)
    {
        /* The best one-connection speed seen, not the first sample (taken while it was still
           speeding up), so the claim is not inflated. */
        var single = ramp.Where(s => s.Connections == 1).Select(s => (double?)s.BytesPerSecond).Max();
        if (single is not > 0 || averageBps <= single) return null;
        return $"About {averageBps / single.Value:0.0}× faster than one connection (estimated)";
    }
}
