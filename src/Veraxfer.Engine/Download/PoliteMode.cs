namespace Veraxfer.Engine.Download;

/// <summary>
/// Polite network mode: when other programs on this PC start using the network (a video call, a browser),
/// VeraXfer slows itself to leave them room, then speeds back up a little at a time once they go quiet.
/// Fed once a second with the adapter's total traffic and VeraXfer's own; returns the ceiling to apply
/// (bytes per second), or null for none. It only ever slows VeraXfer down; it never raises your own limit.
/// </summary>
public sealed class PoliteMode
{
    /// <summary>Never slower than this, so transfers keep moving.</summary>
    public const double FloorBytesPerSecond = 64 * 1024;
    private const double MinOthersBytesPerSecond = 48 * 1024;
    private const int BusySeconds = 2;
    private const int QuietSeconds = 5;

    private double _capacity;
    private double? _ceiling;
    private int _busyFor, _quietFor;

    /// <summary>The ceiling in force, or null.</summary>
    public double? Ceiling => _ceiling;
    /// <summary>What other programs used in the last second, in bytes per second.</summary>
    public double Others { get; private set; }
    /// <summary>The most the link has carried (decays slowly, so it follows a change of network).</summary>
    public double Capacity => _capacity;
    public bool Yielding => _ceiling != null;

    public double? Update(double totalBytesPerSecond, double oursBytesPerSecond)
    {
        var total = Math.Max(0, totalBytesPerSecond);
        var ours = Math.Max(0, oursBytesPerSecond);
        Others = Math.Max(0, total - ours);
        _capacity = Math.Max(_capacity * 0.998, total);
        if (_capacity <= 0) return _ceiling;

        var busy = Others > Math.Max(MinOthersBytesPerSecond, _capacity * 0.05);
        if (busy) { _busyFor++; _quietFor = 0; }
        else { _quietFor++; _busyFor = 0; }

        if (_busyFor >= BusySeconds)
        {
            /* Leave the others what they use plus a fifth of the link spare for them to grow into. */
            var target = Math.Max(FloorBytesPerSecond, _capacity * 0.8 - Others);
            _ceiling = _ceiling == null || target < _ceiling ? target : _ceiling * 0.7 + target * 0.3;
        }
        else if (_ceiling != null && _quietFor >= QuietSeconds)
        {
            /* Back up by a fifth each quiet second; once past the link's capacity, no ceiling. */
            _ceiling *= 1.2;
            if (_ceiling >= _capacity) _ceiling = null;
        }
        return _ceiling;
    }

    public void Reset()
    {
        _ceiling = null;
        _busyFor = _quietFor = 0;
        Others = 0;
    }
}
