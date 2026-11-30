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
                _tokens = Math.Min(_tokens, _bytesPerSecond);
            }
        }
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
                if (_tokens >= bytes) { _tokens -= bytes; return; }
                delay = TimeSpan.FromSeconds(Math.Min(0.5, (bytes - _tokens) / _bytesPerSecond));
            }
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }
}
