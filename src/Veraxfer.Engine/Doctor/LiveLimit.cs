namespace Veraxfer.Engine.Doctor;

/// <summary>The stages a transfer passes through, in the order data flows for a download.</summary>
public enum Stage { None, Source, Link, Pc, Disk }

/// <summary>What is holding a transfer back right now, which stage it is, and how sure that is.</summary>
public sealed record LiveLimitResult(Stage Stage, string Text, Confidence Confidence);

/// <summary>
/// The live view's one sentence: which stage limits the speed now. Measured inputs only (speed, link
/// capacity, time spent writing to disk, VeraXfer's CPU, loss, round trip); every answer says whether it
/// was measured or worked out from those. Quiet (Stage.None) when nothing is holding the transfer back.
/// </summary>
public static class LiveLimit
{
    /// <param name="bps">Speed now, bytes per second.</param>
    /// <param name="linkCapacityBps">What the link can carry, when known.</param>
    /// <param name="diskShare">Share of time spent writing to disk, 0 to 1.</param>
    /// <param name="cpuOneCore">VeraXfer's CPU use as a share of one core, 0 to 1 or more.</param>
    /// <param name="retransmitRatio">Share of packets sent again, 0 to 1.</param>
    /// <param name="canSplit">False when the server sends the file in one piece only.</param>
    /// <param name="moreConnectionsHelped">The last ramp step: true if adding connections raised speed, false if not, null if untried.</param>
    public static LiveLimitResult Classify(double bps, double? linkCapacityBps, double diskShare, double cpuOneCore,
        double retransmitRatio, bool? canSplit, double? rttMs, bool? moreConnectionsHelped)
    {
        if (bps <= 0) return new(Stage.None, "", Confidence.Inferred);

        if (diskShare > 0.5)
            return new(Stage.Disk, "The disk is the limit: it is busy writing most of the time.", Confidence.Inferred);

        /* Hashing and encryption run on one core at a time per connection; a core near full holds the rest back. */
        if (cpuOneCore > 0.9)
            return new(Stage.Pc, "This PC's processor is the limit (hashing and encryption).", Confidence.Inferred);

        if (retransmitRatio > 0.02)
            return new(Stage.Link, $"Loss on the network path ({retransmitRatio * 100:0.#}% sent again).", Confidence.Suspected);

        var usage = linkCapacityBps is > 0 ? bps / linkCapacityBps.Value : (double?)null;
        if (usage > 0.85)
            return new(Stage.Link, "Your link is full.", Confidence.Inferred);

        if (canSplit == false && rttMs is >= 100)
            return new(Stage.Source, $"The server sends one piece only; at {rttMs.Value:0} ms one connection can't fill your link.", Confidence.Inferred);

        if (moreConnectionsHelped == false)
        {
            var room = usage is > 0 and < 0.6 ? $" Your link could carry about {Math.Floor(1 / usage.Value * 10) / 10:0.#}× this speed." : "";
            return new(Stage.Source, "The server is the limit: more connections didn't help." + room, Confidence.Tested);
        }

        if (usage is > 0 and < 0.5 && canSplit == false)
            return new(Stage.Source, "The server is the limit (one connection allowed).", Confidence.Suspected);

        return new(Stage.None, "", Confidence.Inferred);
    }

    /// <summary>
    /// Whether adding connections raised the speed, from the ramp's own samples: true when the newest
    /// samples use more connections and are 25% faster than the first ones, false when they use more and
    /// are under 10% faster, null when the ramp hasn't added any yet.
    /// </summary>
    public static bool? MoreConnectionsHelped(IReadOnlyList<RampSample> ramp)
    {
        if (ramp.Count < 3) return null;
        var window = Math.Max(1, Math.Min(5, ramp.Count / 3));
        var first = ramp.Take(window).ToList();
        var last = ramp.Skip(ramp.Count - window).ToList();
        if (last[^1].Connections <= first[0].Connections) return null;
        var a = first.Average(s => s.BytesPerSecond);
        var b = last.Average(s => s.BytesPerSecond);
        if (b > a * 1.25) return true;
        if (b < a * 1.10) return false;
        return null;
    }

    /// <summary>How full each stage is, 0 to 1, for the pipeline drawing. Unknown stays 0.</summary>
    public static (double Source, double Link, double Pc, double Disk) Loads(LiveLimitResult limit, double bps, double? linkCapacityBps,
        double diskShare, double cpuOneCore)
    {
        var link = linkCapacityBps is > 0 ? Math.Clamp(bps / linkCapacityBps.Value, 0, 1) : 0;
        var source = limit.Stage == Stage.Source ? 1 : 0;
        return (source, link, Math.Clamp(cpuOneCore, 0, 1), Math.Clamp(diskShare, 0, 1));
    }
}
