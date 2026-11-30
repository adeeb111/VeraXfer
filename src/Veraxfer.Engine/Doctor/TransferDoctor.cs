namespace Veraxfer.Engine.Doctor;

public enum Confidence { Measured, Suspected }

/// <summary>One plain line for the transfer row: what was seen, plus what was done.</summary>
public sealed record Verdict(string Text, Confidence Confidence)
{
    public override string ToString() => Confidence == Confidence.Suspected && !Text.Contains("(suspected)")
        ? Text + " (suspected)" : Text;
}

public sealed record RampSample(DateTime At, int Connections, int Links, double BytesPerSecond);

/// <summary>Collects (connections, links, speed) samples while the downloader ramps up.</summary>
public sealed class RampRecorder
{
    private readonly List<RampSample> _samples = new();
    public void Record(int connections, int links, double bps)
    {
        lock (_samples) _samples.Add(new RampSample(DateTime.UtcNow, connections, links, bps));
    }
    public IReadOnlyList<RampSample> Samples
    {
        get { lock (_samples) return _samples.ToList(); }
    }
}

/// <summary>
/// Turns measurements into one line. It never claims a cause it cannot prove;
/// anything inferred is marked suspected. Silent when the transfer is healthy.
/// </summary>
public static class TransferDoctor
{
    public static Verdict? Evaluate(IReadOnlyList<RampSample> ramp, double? linkCapacityBps, double diskShare, double retransmitRatio)
    {
        if (diskShare > 0.5)
            return new Verdict("Disk writes are limiting speed", Confidence.Measured);

        if (ramp.Count < 3) return null;
        var first = ramp[0];
        var last = ramp[^1];

        // A second link that adds nothing measurable.
        var beforeLink = ramp.LastOrDefault(s => s.Links < last.Links);
        if (beforeLink != null && last.Links > beforeLink.Links && last.BytesPerSecond < beforeLink.BytesPerSecond * 1.05)
            return new Verdict("Second link added nothing — dropped", Confidence.Measured);

        if (retransmitRatio > 0.02 && last.Connections > first.Connections)
            return new Verdict("Loss on the path — fewer connections", Confidence.Suspected);

        if (linkCapacityBps is { } cap && cap > 0 && last.BytesPerSecond > cap * 0.85)
            return new Verdict("Your link appears full — a link with its own uplink would help", Confidence.Measured);

        if (last.Connections > first.Connections && last.BytesPerSecond > first.BytesPerSecond * 1.25)
            return new Verdict($"More connections helped — now using {last.Connections}", Confidence.Measured);

        if (last.Connections > first.Connections && last.BytesPerSecond < first.BytesPerSecond * 1.10)
            return new Verdict("Probably a source-side limit — try a mirror if the source lists one", Confidence.Suspected);

        return null; // healthy: the Doctor stays quiet
    }

    /// <summary>"About 2.4× faster than one connection (estimated)" for History only.</summary>
    public static string? TimeSavedEstimate(IReadOnlyList<RampSample> ramp, double averageBps)
    {
        var single = ramp.FirstOrDefault(s => s.Connections == 1)?.BytesPerSecond;
        if (single is not > 0 || averageBps <= single) return null;
        return $"About {averageBps / single.Value:0.0}× faster than one connection (estimated)";
    }
}
