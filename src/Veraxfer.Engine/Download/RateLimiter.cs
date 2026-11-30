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
    private DateTime _last = DateTime.UtcNow;

    public double? LimitMbps
    {
        get => _bytesPerSecond <= 0 ? null : _bytesPerSecond * 8 / 1_000_000;
        set
        {
            lock (_lock)
            {
                _bytesPerSecond = value is > 0 ? value.Value * 1_000_000 / 8 : 0;
                /* Starts full: a new limit allows the first second's worth straight away. */
                _tokens = _bytesPerSecond;
            }
        }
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
                var now = DateTime.UtcNow;
                _tokens = Math.Min(_bytesPerSecond, _tokens + (now - _last).TotalSeconds * _bytesPerSecond);
                _last = now;
                /* The bucket holds at most one second of tokens. A piece bigger than that
                   (128 KB under a limit below about 1 Mbps) could never fit, so it may go once
                   the bucket is full, borrowing the rest; the debt is repaid before the next piece. */
                var need = Math.Min(bytes, _bytesPerSecond);
                if (_tokens >= need) { _tokens -= bytes; return; }
                delay = TimeSpan.FromSeconds(Math.Min(0.5, (need - _tokens) / _bytesPerSecond));
            }
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }
}
