namespace Veraxfer.Engine.Download;

/// <summary>
/// Smoothed throughput. The UI reads it twice a second, so the shown number moves
/// calmly instead of jittering with every packet.
/// </summary>
public sealed class SpeedMeter
{
    private readonly object _lock = new();
    private readonly double _alpha;
    private long _bytesSinceTick;
    private DateTime _lastTick = DateTime.UtcNow;
    private double _bytesPerSecond;

    public SpeedMeter(double alpha = 0.3) { _alpha = alpha; }

    public void Add(long bytes)
    {
        lock (_lock) _bytesSinceTick += bytes;
    }

    /// <summary>Call on a timer (about 2 Hz). Returns the smoothed bytes per second.</summary>
    public double Tick()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var seconds = (now - _lastTick).TotalSeconds;
            if (seconds < 0.05) return _bytesPerSecond;
            var instant = _bytesSinceTick / seconds;
            _bytesPerSecond = _bytesPerSecond == 0 ? instant : _alpha * instant + (1 - _alpha) * _bytesPerSecond;
            _bytesSinceTick = 0;
            _lastTick = now;
            return _bytesPerSecond;
        }
    }

    /// <summary>Back to zero: used when a transfer stops, so a finished job never shows speed.</summary>
    public void Reset()
    {
        lock (_lock) { _bytesPerSecond = 0; _bytesSinceTick = 0; _lastTick = DateTime.UtcNow; }
    }

    public double Current
    {
        get { lock (_lock) return _bytesPerSecond; }
    }
}
