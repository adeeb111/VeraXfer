namespace Veraxfer.Engine.Download;

/// <summary>
/// Shared token bucket for "leave X Mbps free". One instance per JobManager, so the cap
/// covers all transfers together. A null rate means unlimited and costs nothing.
/// </summary>
public sealed class RateLimiter
{
    private readonly object _lock = new();
    private double _bytesPerSecond;
    private double _tokens;
    /* Never the time of day: a clock set back an hour would stop a limited transfer for an hour. */
    private long _last = System.Diagnostics.Stopwatch.GetTimestamp();

    private double _userBytesPerSecond;
    private double _ceilingBytesPerSecond;

    /// <summary>The limit you set (null = none). Polite mode never changes it.</summary>
    public double? LimitMbps
    {
        get => _userBytesPerSecond <= 0 ? null : _userBytesPerSecond * 8 / 1_000_000;
        set
        {
            lock (_lock)
            {
                _userBytesPerSecond = value is > 0 ? value.Value * 1_000_000 / 8 : 0;
                Recompute(refill: true);
            }
        }
    }

    /// <summary>
    /// A temporary ceiling from polite mode, in bytes per second (null = none). The lower of this and your
    /// limit applies. Changing it doesn't refill the bucket, so lowering it takes effect at once.
    /// </summary>
    public double? CeilingBytesPerSecond
    {
        get => _ceilingBytesPerSecond <= 0 ? null : _ceilingBytesPerSecond;
        set
        {
            lock (_lock)
            {
                _ceilingBytesPerSecond = value is > 0 ? value.Value : 0;
                Recompute(refill: false);
            }
        }
    }

    /// <summary>The rate in force now, in bytes per second (0 = unlimited).</summary>
    public double EffectiveBytesPerSecond { get { lock (_lock) return _bytesPerSecond; } }

    private void Recompute(bool refill)
    {
        var rates = new[] { _userBytesPerSecond, _ceilingBytesPerSecond }.Where(r => r > 0).ToList();
        _bytesPerSecond = rates.Count == 0 ? 0 : rates.Min();
        /* A new limit you set starts full: it allows the first second's worth straight away. */
        if (refill) _tokens = _bytesPerSecond;
        else _tokens = Math.Min(_tokens, _bytesPerSecond);
        _last = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    /// <summary>Gives back tokens taken for bytes that never arrived (a short read).</summary>
    public void Refund(int bytes)
    {
        if (bytes <= 0) return;
        lock (_lock) if (_bytesPerSecond > 0) _tokens = Math.Min(_bytesPerSecond, _tokens + bytes);
    }

    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        while (true)
        {
            TimeSpan delay;
            lock (_lock)
            {
                if (_bytesPerSecond <= 0) return;
                /* Worked out without rounding: asked often enough, slices of time too small to count would add up to all of it. */
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                _tokens = Math.Min(_bytesPerSecond, _tokens + (now - _last) / (double)System.Diagnostics.Stopwatch.Frequency * _bytesPerSecond);
                _last = now;
                /* The bucket holds at most one second of tokens. A piece bigger than that
                   (128 KB under a limit below about 1 Mbps) could never fit, so it may go once
                   the bucket is full, borrowing the rest; the debt is repaid before the next piece. */
                var need = Math.Min(bytes, _bytesPerSecond);
                if (_tokens >= need) { _tokens -= bytes; return; }
                /* At least a millisecond: less than that is no pause at all, only a processor kept busy. */
                delay = TimeSpan.FromSeconds(Math.Clamp((need - _tokens) / _bytesPerSecond, 0.001, 0.5));
            }
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }
}
